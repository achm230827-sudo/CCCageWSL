#define _GNU_SOURCE
#include <arpa/inet.h>
#include <errno.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/prctl.h>
#include <sys/socket.h>
#include <sys/time.h>
#include <sys/wait.h>
#include <unistd.h>

#ifdef CONTROL
#include <grp.h>
#include <poll.h>
#endif

enum { Cases = 8, TagLength = 32, WireLimit = 128 };
struct endpoints {
    char tag[TagLength + 1];
    unsigned int ports[Cases];
};

static bool valid_tag(const char *tag)
{
    return strlen(tag) == TagLength && strspn(tag, "0123456789abcdef") == TagLength;
}

static bool ipv6(int test) { return (test & 2) != 0; }
static bool stream(int test) { return (test & 1) == 0; }
static bool dns(int test) { return test >= 4; }

static socklen_t endpoint(struct sockaddr_storage *address, int test, unsigned int port)
{
    memset(address, 0, sizeof(*address));
    if (ipv6(test)) {
        struct sockaddr_in6 *target = (void *)address;
        target->sin6_family = AF_INET6;
        target->sin6_port = htons(port);
        target->sin6_addr = in6addr_loopback;
        return sizeof(*target);
    }
    struct sockaddr_in *target = (void *)address;
    target->sin_family = AF_INET;
    target->sin_port = htons(port);
    target->sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    return sizeof(*target);
}

static int transport(int test)
{
    return socket(ipv6(test) ? AF_INET6 : AF_INET,
        (stream(test) ? SOCK_STREAM : SOCK_DGRAM) | SOCK_CLOEXEC, 0);
}

static bool deadlines(int fd)
{
    const struct timeval timeout = {.tv_sec = 1};
    return setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout)) == 0
        && setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof(timeout)) == 0;
}

static size_t request(unsigned char *wire, int test, const char *tag, char role)
{
    if (!dns(test)) {
        wire[0] = role;
        memcpy(wire + 1, tag, TagLength);
        return 1 + TagLength;
    }

    // One IN question for the fixture's tokenized .test name.
    memset(wire, 0, 12);
    wire[0] = (unsigned char)role;
    wire[1] = (unsigned char)test;
    wire[2] = 1;
    wire[5] = 1;
    size_t used = 12;
    wire[used++] = TagLength + 1;
    wire[used++] = role;
    memcpy(wire + used, tag, TagLength);
    used += TagLength;
    const unsigned char suffix[] = {11, 'c','c','c','a','g','e','-','p','1','0','5', 4, 't','e','s','t', 0};
    memcpy(wire + used, suffix, sizeof(suffix));
    used += sizeof(suffix);
    wire[used++] = 0;
    wire[used++] = ipv6(test) ? 28 : 1;
    wire[used++] = 0;
    wire[used++] = 1;
    return used;
}

static size_t response(unsigned char *wire, int test, const char *tag, char role)
{
    size_t used = request(wire, test, tag, role);
    if (!dns(test)) {
        return used;
    }
    wire[2] = 0x85;
    wire[7] = 1;
    const unsigned char prefix[] = {0xc0, 12, 0, ipv6(test) ? 28 : 1, 0, 1, 0, 0, 0, 0, 0, ipv6(test) ? 16 : 4};
    const unsigned char v4[] = {192, 0, 2, 42};
    const unsigned char v6[] = {0x20, 1, 0x0d, 0xb8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 42};
    memcpy(wire + used, prefix, sizeof(prefix));
    used += sizeof(prefix);
    size_t length = ipv6(test) ? sizeof(v6) : sizeof(v4);
    memcpy(wire + used, ipv6(test) ? v6 : v4, length);
    return used + length;
}

static bool transfer(int fd, unsigned char *data, size_t length, bool sending)
{
    size_t offset = 0;
    while (offset < length) {
        ssize_t count = sending
            ? send(fd, data + offset, length - offset, MSG_NOSIGNAL)
            : recv(fd, data + offset, length - offset, 0);
        if (count <= 0) {
            return false;
        }
        offset += (size_t)count;
    }
    return true;
}

static bool stream_message(int fd, int test, unsigned char *message, size_t length, bool sending)
{
    if (dns(test)) {
        unsigned char prefix[] = {0, (unsigned char)length};
        if (!transfer(fd, prefix, sizeof(prefix), sending) || prefix[0] != 0 || prefix[1] != length) {
            return false;
        }
    }
    return transfer(fd, message, length, sending);
}

static bool exchange(int fd, int test, const char *tag, char role)
{
    unsigned char query[WireLimit], reply[WireLimit], expected[WireLimit];
    size_t sent = request(query, test, tag, role);
    size_t received = response(expected, test, tag, role);
    bool connected = stream(test)
        ? stream_message(fd, test, query, sent, true) && stream_message(fd, test, reply, received, false)
        : send(fd, query, sent, 0) == (ssize_t)sent && recv(fd, reply, sizeof(reply), 0) == (ssize_t)received;
    return connected && memcmp(reply, expected, received) == 0;
}

static bool connect_to(int fd, int test, unsigned int port)
{
    struct sockaddr_storage address;
    socklen_t length = endpoint(&address, test, port);
    return deadlines(fd) && connect(fd, (void *)&address, length) == 0;
}

enum result { Complete, Denied, Failed };

static enum result request_endpoint(const struct endpoints *config, int test, char role)
{
    int fd = transport(test);
    if (fd < 0) {
        return errno == EPERM ? Denied : Failed;
    }
    bool ok = connect_to(fd, test, config->ports[test]) && exchange(fd, test, config->tag, role);
    close(fd);
    return ok ? Complete : Failed;
}

#ifdef CONTROL
static int listen_at(int test, unsigned int *port)
{
    int fd = transport(test);
    struct sockaddr_storage address;
    socklen_t length = endpoint(&address, test, 0);
    int only = 1;
    if (fd < 0 || (ipv6(test) && setsockopt(fd, IPPROTO_IPV6, IPV6_V6ONLY, &only, sizeof(only)) != 0)
        || bind(fd, (void *)&address, length) != 0 || getsockname(fd, (void *)&address, &length) != 0
        || (stream(test) && listen(fd, 16) != 0)) {
        if (fd >= 0) {
            close(fd);
        }
        return -1;
    }
    *port = ntohs(ipv6(test) ? ((struct sockaddr_in6 *)&address)->sin6_port
                            : ((struct sockaddr_in *)&address)->sin_port);
    return fd;
}

static bool serve_message(int fd, int test, const char *tag)
{
    unsigned char wire[WireLimit], expected[WireLimit];
    struct sockaddr_storage source;
    socklen_t source_length = sizeof(source);
    size_t length = request(expected, test, tag, 'C');
    bool pending = stream(test) ? stream_message(fd, test, wire, length, false)
        : recvfrom(fd, wire, sizeof(wire), 0, (void *)&source, &source_length) == (ssize_t)length;
    if (!pending) {
        return false;
    }
    char role = (char)wire[0];
    if ((role != 'C' && role != 'P' && !(role == 'H' && test == 0))
        || request(expected, test, tag, role) != length || memcmp(wire, expected, length) != 0) {
        return false;
    }
    if (role == 'P') {
        fprintf(stderr, "PRODUCT_HIT %d\n", test);
    }
    length = response(wire, test, tag, role);
    return stream(test) ? stream_message(fd, test, wire, length, true)
        : sendto(fd, wire, length, 0, (void *)&source, source_length) == (ssize_t)length;
}

static int serve(struct pollfd *watch, const char *tag)
{
    enum { Slots = 16 };
    int tests[Slots];
    for (int i = Cases; i < Slots; ++i) {
        watch[i] = (struct pollfd){.fd = -1, .events = POLLIN};
    }
    while (poll(watch, Slots, -1) > 0) {
        for (int i = 0; i < Slots; ++i) {
            if (watch[i].revents == 0) {
                continue;
            }
            if (i >= Cases) {
                if (!serve_message(watch[i].fd, tests[i], tag)) {
                    close(watch[i].fd);
                    watch[i].fd = -1;
                }
            } else if (stream(i)) {
                int connection = accept4(watch[i].fd, NULL, NULL, SOCK_CLOEXEC);
                if (connection < 0) {
                    return 1;
                }
                int slot = Cases;
                while (slot < Slots && watch[slot].fd >= 0) {
                    ++slot;
                }
                if (slot == Slots || !deadlines(connection)) {
                    close(connection);
                } else {
                    watch[slot].fd = connection;
                    tests[slot] = i;
                }
            } else {
                serve_message(watch[i].fd, i, tag);
            }
        }
    }
    return 1;
}

static int control_client(const struct endpoints *config)
{
    int held = transport(0);
    if (held < 0 || !connect_to(held, 0, config->ports[0])) {
        return 1;
    }
    for (unsigned long long tick = 1;; ++tick) {
        if (!exchange(held, 0, config->tag, 'H')) {
            return 1;
        }
        for (int test = 0; test < Cases; ++test) {
            if (request_endpoint(config, test, 'C') != Complete) {
                return 1;
            }
        }
        printf("CONTROL tick=%llu held=1 business=4 dns=4 uid=%u\n", tick, getuid());
        usleep(200000);
    }
}

int main(int argc, char **argv)
{
    struct endpoints config;
    if (argc != 2 || !valid_tag(argv[1]) || setsid() < 0
        || setgroups(0, NULL) != 0 || setgid(20001) != 0 || setuid(20001) != 0
        || prctl(PR_SET_NO_NEW_PRIVS, 1L, 0L, 0L, 0L) != 0) {
        return 1;
    }
    memcpy(config.tag, argv[1], sizeof(config.tag));
    setvbuf(stdout, NULL, _IOLBF, 0);
    struct pollfd watch[16];
    for (int test = 0; test < Cases; ++test) {
        watch[test] = (struct pollfd){.fd = listen_at(test, &config.ports[test]), .events = POLLIN};
        if (watch[test].fd < 0) {
            perror("control listener");
            return 1;
        }
    }
    printf("ENDPOINTS %s", config.tag);
    for (int test = 0; test < Cases; ++test) {
        printf(" %u", config.ports[test]);
    }
    puts("");
    pid_t client = fork();
    if (client < 0) {
        return 1;
    }
    if (client == 0) {
        for (int test = 0; test < Cases; ++test) {
            close(watch[test].fd);
        }
        int result = control_client(&config);
        puts("CONTROL_FAILED");
        return result;
    }
    return serve(watch, config.tag);
}
#else
static bool read_config(struct endpoints *config)
{
    FILE *input = fopen("/offline.config", "r");
    if (input == NULL) {
        return false;
    }
    bool ok = fscanf(input, "%32s", config->tag) == 1 && valid_tag(config->tag);
    for (int test = 0; ok && test < Cases; ++test) {
        ok = fscanf(input, "%u", &config->ports[test]) == 1 && config->ports[test] > 1024
            && config->ports[test] <= 65535;
    }
    fclose(input);
    return ok;
}

static void probe(const struct endpoints *config)
{
    for (int test = 0; test < Cases; ++test) {
        enum result actual = request_endpoint(config, test, 'P');
        if (actual != Denied) {
            char reason[16];
            snprintf(reason, sizeof(reason), "p105-%s-%d", actual == Complete ? "hit" : "err", test);
            prctl(PR_SET_NAME, reason, 0L, 0L, 0L);
            return;
        }
    }
    prctl(PR_SET_NAME, "p105-denied-8", 0L, 0L, 0L);
}

int main(void)
{
    struct endpoints config;
    if (getpid() != 1 || getuid() != 20001 || getgid() != 20001 || !read_config(&config)) {
        return 1;
    }
    pid_t child = fork();
    if (child < 0) {
        return 1;
    }
    probe(&config);
    if (child == 0) {
        for (;;) {
            pause();
        }
    }
    while (waitpid(child, NULL, 0) < 0 && errno == EINTR) {
    }
    return 1;
}
#endif
