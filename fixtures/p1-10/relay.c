#define _GNU_SOURCE
#include <arpa/inet.h>
#include <fcntl.h>
#include <grp.h>
#include <linux/capability.h>
#include <net/if.h>
#include <poll.h>
#include <signal.h>
#include <stdbool.h>
#include <stdio.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/prctl.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/time.h>

#include "io.h"
#include "http-connect.h"
#include "service.h"

enum { OPEN = 1, DATA = 2, FIN = 3, ACCEPTED = 4, DENIED = 5, DNS_QUERY = 6, DNS_REPLY = 7, BEGIN = 8,
    DIRECTORY_REQUEST = 9, DIRECTORY_REPLY = 10, BLOCK = 4096 };
enum result { BROKEN = -1, KEEP_LISTENING, HOST_CLOSED };
struct pending_udp { struct sockaddr_in peer; socklen_t size; bool waiting; };

static bool private_loopback(const char *expected)
{
    char actual[64];
    ssize_t size = readlink("/proc/self/ns/net", actual, sizeof(actual) - 1);
    if (size <= 0 || (size_t)size >= sizeof(actual) - 1) {
        return false;
    }
    actual[size] = '\0';
    if (strcmp(actual, expected) != 0) {
        return false;
    }

    int fd = socket(AF_INET, SOCK_DGRAM | SOCK_CLOEXEC, 0);
    if (fd < 0) {
        return false;
    }
    struct ifreq loopback = {.ifr_name = "lo"};
    bool ok = ioctl(fd, SIOCGIFFLAGS, &loopback) == 0 && (loopback.ifr_flags & IFF_LOOPBACK);
    if (ok && !(loopback.ifr_flags & IFF_UP)) {
        loopback.ifr_flags |= IFF_UP;
        ok = ioctl(fd, SIOCSIFFLAGS, &loopback) == 0;
    }
    close(fd);
    return ok;
}

static int send_frame(unsigned char kind, const unsigned char *bytes, size_t length)
{
    unsigned char header[] = {kind, (unsigned char)(length >> 8), (unsigned char)length};
    return write_all(STDOUT_FILENO, header, sizeof(header)) || write_all(STDOUT_FILENO, bytes, length);
}

static int receive_frame(unsigned char *kind, unsigned char *bytes, size_t *length)
{
    unsigned char header[3];
    int result = read_exact(STDIN_FILENO, header, 1);
    if (result != 1) {
        return result;
    }
    if (read_exact(STDIN_FILENO, header + 1, 2) != 1) {
        return -1;
    }
    *kind = header[0];
    *length = ((size_t)header[1] << 8) | header[2];
    return *length <= BLOCK && read_exact(STDIN_FILENO, bytes, *length) == 1 ? 1 : -1;
}

static int socks_reply(int client, unsigned char status)
{
    unsigned char reply[] = {5, status, 0, 1, 0, 0, 0, 0, 0, 0};
    return write_all(client, reply, sizeof(reply));
}

static size_t socks_target(int client, unsigned char *target, bool dns)
{
    unsigned char greeting[2], methods[255];
    if (read_exact(client, greeting, sizeof(greeting)) != 1 || greeting[0] != 5 || greeting[1] == 0
        || read_exact(client, methods, greeting[1]) != 1) {
        return 0;
    }
    const bool no_auth = memchr(methods, 0, greeting[1]) != NULL;
    unsigned char method[] = {5, no_auth ? 0 : 255};
    if (write_all(client, method, sizeof(method)) != 0 || !no_auth) {
        return 0;
    }

    unsigned char request[4], address[257];
    if (read_exact(client, request, sizeof(request)) != 1 || request[0] != 5 || request[2] != 0) {
        return 0;
    }
    size_t length = request[3] == 1 ? 4 : request[3] == 4 ? 16 : 0;
    if (request[3] == 3) {
        unsigned char name_length;
        if (read_exact(client, &name_length, 1) != 1 || read_exact(client, address, (size_t)name_length + 2) != 1) {
            return 0;
        }
        if (!dns || name_length == 0 || name_length > 254) {
            socks_reply(client, 8);
            return 0;
        }
        if (request[1] != 1 || (address[name_length] == 0 && address[name_length + 1] == 0)) {
            socks_reply(client, 7);
            return 0;
        }
        target[0] = 3;
        target[1] = name_length;
        memcpy(target + 2, address, (size_t)name_length + 2);
        return (size_t)name_length + 4;
    }
    if (length == 0 || read_exact(client, address, length + 2) != 1) {
        return 0;
    }
    if (request[1] != 1 || (address[length] == 0 && address[length + 1] == 0)) {
        socks_reply(client, 7);
        return 0;
    }
    target[0] = request[3];
    memcpy(target + 1, address, length + 2);
    return length + 3;
}

static bool forward_udp(int fd, struct pending_udp *pending)
{
    unsigned char query[BLOCK + 1] = {0};
    pending->size = sizeof(pending->peer);
    ssize_t length = recvfrom(fd, query + 1, BLOCK, 0, (struct sockaddr *)&pending->peer, &pending->size);
    if (length < 12 || length >= BLOCK) {
        return true;
    }
    pending->waiting = true;
    return send_frame(DNS_QUERY, query, (size_t)length + 1) == 0;
}

static void return_udp(int fd, struct pending_udp *pending, const unsigned char *reply, size_t length)
{
    (void)sendto(fd, reply, length, 0, (struct sockaddr *)&pending->peer, pending->size);
    pending->waiting = false;
}

static enum result transfer(int client, int udp_dns)
{
    unsigned char bytes[BLOCK], kind;
    size_t length;
    bool upload = true, download = true;
    struct pending_udp pending = {0};
    while (upload || download || pending.waiting) {
        struct pollfd inputs[] = {
            {STDIN_FILENO, POLLIN, 0},
            {upload ? client : -1, POLLIN, 0},
            {pending.waiting || !(upload || download) ? -1 : udp_dns, POLLIN, 0}
        };
        int ready = poll(inputs, 3, -1);
        if (ready < 0 && errno == EINTR) {
            continue;
        }
        if (ready < 0) {
            return BROKEN;
        }
        if (inputs[0].revents) {
            int received = receive_frame(&kind, bytes, &length);
            if (received == 0) {
                return HOST_CLOSED;
            }
            if (received < 0) {
                return BROKEN;
            }
            if (kind == DNS_REPLY && pending.waiting && length >= 12) {
                return_udp(udp_dns, &pending, bytes, length);
            } else if (!download) {
                return BROKEN;
            } else if (kind == FIN && length == 0) {
                if (shutdown(client, SHUT_WR) != 0) {
                    return BROKEN;
                }
                download = false;
            } else if (kind != DATA || length == 0 || write_all(client, bytes, length) != 0) {
                return BROKEN;
            }
        }
        if (inputs[1].revents) {
            ssize_t count = read(client, bytes, sizeof(bytes));
            if (count < 0 && errno == EINTR) {
                continue;
            }
            if (count < 0 || send_frame(count == 0 ? FIN : DATA, bytes, (size_t)count) != 0) {
                return BROKEN;
            }
            upload = count != 0;
        }
        if (inputs[2].revents && !forward_udp(udp_dns, &pending)) {
            return BROKEN;
        }
    }
    return KEEP_LISTENING;
}

static bool set_timeouts(int client)
{
    struct timeval timeout = {.tv_sec = 5};
    return setsockopt(client, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout)) == 0
        && setsockopt(client, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof(timeout)) == 0;
}

static enum result handle_client(int client, int udp_dns, bool workbench)
{
    if (!set_timeouts(client)) {
        return BROKEN;
    }
    unsigned char target[258], kind, body[BLOCK];
    unsigned char first;
    if (recv(client, &first, 1, MSG_PEEK) != 1) return KEEP_LISTENING;
    bool http = workbench && first == 'C';
    size_t length = http ? http_connect_target(client, target) : socks_target(client, target, udp_dns >= 0);
    if (length == 0) {
        if (http) (void)http_connect_reply(client, false);
        return KEEP_LISTENING;
    }
    if (send_frame(OPEN, target, length) != 0) {
        return BROKEN;
    }
    int received = receive_frame(&kind, body, &length);
    if (received == 0) {
        return HOST_CLOSED;
    }
    if (received < 0 || length != 0 || (kind != ACCEPTED && kind != DENIED)) {
        return BROKEN;
    }
    int reply = http ? http_connect_reply(client, kind == ACCEPTED) : socks_reply(client, kind == ACCEPTED ? 0 : 2);
    if (reply != 0) {
        return kind == ACCEPTED ? BROKEN : KEEP_LISTENING;
    }
    return kind == ACCEPTED ? transfer(client, udp_dns) : KEEP_LISTENING;
}

static enum result exchange_dns(unsigned char *query, size_t length, unsigned char *reply, size_t *reply_length)
{
    unsigned char kind;
    if (send_frame(DNS_QUERY, query, length + 1) != 0) {
        return BROKEN;
    }
    int received = receive_frame(&kind, reply, reply_length);
    if (received == 0) {
        return HOST_CLOSED;
    }
    if (received != 1 || kind != DNS_REPLY || *reply_length < 12) {
        return BROKEN;
    }
    return KEEP_LISTENING;
}

static enum result handle_dns_udp(int fd)
{
    unsigned char reply[BLOCK], kind;
    struct pending_udp pending = {0};
    if (!forward_udp(fd, &pending)) {
        return BROKEN;
    }
    if (!pending.waiting) {
        return KEEP_LISTENING;
    }
    size_t reply_length;
    int received = receive_frame(&kind, reply, &reply_length);
    if (received != 1) {
        return received == 0 ? HOST_CLOSED : BROKEN;
    }
    if (kind != DNS_REPLY || reply_length < 12) {
        return BROKEN;
    }
    return_udp(fd, &pending, reply, reply_length);
    return KEEP_LISTENING;
}

static enum result handle_dns_tcp(int client)
{
    unsigned char prefix[2], query[BLOCK] = {1}, reply[BLOCK];
    if (!set_timeouts(client) || read_exact(client, prefix, sizeof(prefix)) != 1) {
        return KEEP_LISTENING;
    }
    size_t length = ((size_t)prefix[0] << 8) | prefix[1];
    if (length < 12 || length >= BLOCK || read_exact(client, query + 1, length) != 1) {
        return KEEP_LISTENING;
    }
    size_t reply_length;
    enum result status = exchange_dns(query, length, reply, &reply_length);
    if (status == KEEP_LISTENING) {
        prefix[0] = (unsigned char)(reply_length >> 8);
        prefix[1] = (unsigned char)reply_length;
        if (write_all(client, prefix, sizeof(prefix)) == 0) {
            (void)write_all(client, reply, reply_length);
        }
    }
    return status;
}

static enum result handle_directory(int client)
{
    unsigned char prefix[2], body[BLOCK], kind;
    if (!set_timeouts(client) || read_exact(client, prefix, sizeof(prefix)) != 1) {
        return KEEP_LISTENING;
    }
    size_t length = ((size_t)prefix[0] << 8) | prefix[1];
    if (length == 0 || length > BLOCK || read_exact(client, body, length) != 1) {
        return KEEP_LISTENING;
    }
    if (send_frame(DIRECTORY_REQUEST, body, length) != 0) {
        return BROKEN;
    }
    int received = receive_frame(&kind, body, &length);
    if (received == 0) {
        return HOST_CLOSED;
    }
    if (received != 1 || kind != DIRECTORY_REPLY || length == 0) {
        return BROKEN;
    }
    prefix[0] = (unsigned char)(length >> 8);
    prefix[1] = (unsigned char)length;
    if (write_all(client, prefix, sizeof(prefix)) == 0) {
        (void)write_all(client, body, length);
    }
    return KEEP_LISTENING;
}

static enum result serve(int listener, int udp_dns, int tcp_dns, bool directory, bool workbench)
{
    for (;;) {
        struct pollfd inputs[] = {
            {STDIN_FILENO, POLLIN, 0}, {udp_dns, POLLIN, 0}, {tcp_dns, POLLIN, 0}, {listener, POLLIN, 0}
        };
        int ready = poll(inputs, 4, -1);
        if (ready < 0 && errno == EINTR) {
            continue;
        }
        if (ready < 0) {
            return BROKEN;
        }
        if (inputs[0].revents) {
            unsigned char unexpected;
            return read_exact(STDIN_FILENO, &unexpected, 1) == 0 ? HOST_CLOSED : BROKEN;
        }
        enum result result;
        if (inputs[1].revents) {
            result = handle_dns_udp(udp_dns);
        } else {
            bool dns_tcp = inputs[2].revents != 0;
            int client = accept4(dns_tcp ? tcp_dns : listener, NULL, NULL, SOCK_CLOEXEC);
            if (client < 0) {
                return BROKEN;
            }
            if (directory) {
                result = handle_directory(client);
            } else {
                result = dns_tcp ? handle_dns_tcp(client) : handle_client(client, udp_dns, workbench);
            }
            close(client);
        }
        if (result != KEEP_LISTENING) {
            return result;
        }
    }
}

static int bind_local(unsigned short port, int type, bool reuse_address)
{
    const struct sockaddr_in local = {
        .sin_family = AF_INET, .sin_port = htons(port), .sin_addr = {.s_addr = htonl(INADDR_LOOPBACK)}
    };
    int fd = socket(AF_INET, type | SOCK_CLOEXEC, 0);
    const int reuse = 1;
    if (fd >= 0 && ((reuse_address && setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &reuse, sizeof(reuse)) != 0)
                    || bind(fd, (const struct sockaddr *)&local, sizeof(local)) != 0)) {
        close(fd);
        return -1;
    }
    return fd;
}

int main(int argc, char **argv)
{
    struct stat in, out;
    bool directory = argc == 6 && strcmp(argv[5], "directory") == 0;
    bool workbench = argc == 6 && strcmp(argv[5], "workbench") == 0;
    if (argc != 6 || (!directory && !workbench && strcmp(argv[5], "tcp") != 0 && strcmp(argv[5], "dns") != 0 && strcmp(argv[5], "permit") != 0)
        || geteuid() != 0 || syscall(SYS_close_range, 3U, ~0U, 0U) != 0
        || !is_pipe(STDIN_FILENO, O_RDONLY, &in) || !is_pipe(STDOUT_FILENO, O_WRONLY, &out)
        || (in.st_dev == out.st_dev && in.st_ino == out.st_ino)) {
        fputs("P110 relay refused standard streams\n", stderr);
        return 1;
    }
    if (!private_loopback(argv[1])) {
        fputs("P110 relay refused network namespace or loopback\n", stderr);
        return 1;
    }
    bool dns = !directory && strcmp(argv[5], "tcp") != 0;
    // A newly verified workbench relay uses the same loopback after retiring the old relay.
    int udp_dns = dns ? bind_local(53, SOCK_DGRAM, false) : -1;
    int tcp_dns = dns ? bind_local(53, SOCK_STREAM, workbench) : -1;
    if (dns && (udp_dns < 0 || tcp_dns < 0)) {
        fputs("P111 private DNS listener refused\n", stderr);
        return 1;
    }
    int listener = workbench ? bind_local(1080, SOCK_STREAM, true) : -1;
    if (workbench && listener < 0) {
        fputs("P110 private SOCKS listener refused\n", stderr);
        return 1;
    }
    if (!drop_privileges() || signal(SIGPIPE, SIG_IGN) == SIG_ERR) {
        fputs("P110 relay refused service identity\n", stderr);
        return 1;
    }
    if (dprintf(STDERR_FILENO, "RELAY uid=20002 gid=20002 nonTTY=1 stdin=fifo stdout=fifo %s\n", argv[1]) < 0
        || dprintf(STDOUT_FILENO, "%s %s %s %s\n", directory ? "P202" : "P110", argv[2], argv[3], argv[4]) < 0) {
        return 1;
    }
    unsigned char kind, handshake[BLOCK];
    size_t length;
    if (receive_frame(&kind, handshake, &length) != 1 || kind != BEGIN || length != 0) {
        fputs("P112 relay denied before host permission\n", stderr);
        return 1;
    }
    if (dns) {
        // Discard datagrams sent while the Windows host was still verifying the authorization.
        for (unsigned int count = 0; count < 64; ++count) {
            if (recv(udp_dns, handshake, sizeof(handshake), MSG_DONTWAIT) < 0 && errno == EAGAIN) {
                break;
            }
            if (count == 63) {
                return 1;
            }
        }
    }
    if (!workbench) listener = bind_local(directory ? 1082 : 1080, SOCK_STREAM, false);
    if (listener < 0 || listen(listener, 8) != 0 || (dns && listen(tcp_dns, 8) != 0)) {
        fputs("P110 relay listener refused\n", stderr);
        return 1;
    }
    if (dns) {
        fputs("P111 private DNS UDP/TCP 127.0.0.1:53\n", stderr);
    }
    if (workbench && fputs("P305_RELAY_READY\n", stderr) < 0) return 1;
    if (directory) {
        fputs("P202 private directory listener 127.0.0.1:1082\n", stderr);
    }
    enum result result = serve(listener, udp_dns, tcp_dns, directory, workbench);
    close(listener);
    if (dns) {
        close(udp_dns);
        close(tcp_dns);
    }
    fputs("P112_RELAY_EXITED\n", stderr);
    return result == HOST_CLOSED ? 0 : 1;
}
