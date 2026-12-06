#define _GNU_SOURCE
#include <arpa/inet.h>
#include <errno.h>
#include <stdbool.h>
#include <stdio.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/time.h>
#include <unistd.h>

#include "../p1-10/io.h"

static int connect_to(int type, const char *address, unsigned short port)
{
    struct sockaddr_in peer = {.sin_family = AF_INET, .sin_port = htons(port)};
    struct timeval limit = {.tv_sec = 3};
    int fd = socket(AF_INET, type | SOCK_CLOEXEC, 0);
    if (fd >= 0 && (inet_pton(AF_INET, address, &peer.sin_addr) != 1
        || setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &limit, sizeof(limit)) != 0
        || setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &limit, sizeof(limit)) != 0
        || connect(fd, (const struct sockaddr *)&peer, sizeof(peer)) != 0)) {
        close(fd);
        return -1;
    }
    return fd;
}

static bool proxy_echo(bool hold)
{
    int fd = connect_to(SOCK_STREAM, "127.0.0.1", 1080);
    if (fd < 0) return false;
    const unsigned char hello[] = {5, 1, 0};
    const unsigned char target[] = {5, 1, 0, 1, 23, 45, 67, 89, 0x48, 0x0b};
    const unsigned char request[] = "managed-terminal-echo";
    unsigned char reply[sizeof(request)];
    bool ok = write_all(fd, hello, sizeof(hello)) == 0 && read_exact(fd, reply, 2) == 1
        && reply[0] == 5 && reply[1] == 0 && write_all(fd, target, sizeof(target)) == 0
        && read_exact(fd, reply, 10) == 1 && reply[0] == 5 && reply[1] == 0
        && write_all(fd, request, sizeof(request)) == 0 && read_exact(fd, reply, sizeof(request)) == 1
        && memcmp(reply, request, sizeof(request)) == 0;
    if (ok && hold) {
        struct timeval limit = {.tv_sec = 18};
        ok = setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &limit, sizeof(limit)) == 0;
        if (ok) {
            puts("P305_HELD=1");
            fflush(stdout);
            ssize_t ended = read(fd, reply, 1);
            ok = ended == 0 || (ended < 0 && errno == ECONNRESET);
        }
    } else if (ok) {
        ok = shutdown(fd, SHUT_WR) == 0 && read(fd, reply, 1) == 0;
    }
    close(fd);
    return ok;
}

static bool business_dns(void)
{
    int fd = connect_to(SOCK_DGRAM, "127.0.0.1", 53);
    if (fd < 0) return false;
    const unsigned char query[] = {0x03, 0x05, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0,
        8, 'o', 'r', 'd', 'i', 'n', 'a', 'r', 'y', 4, 'p', '1', '1', '1', 4, 't', 'e', 's', 't', 0, 0, 1, 0, 1};
    const unsigned char expected[] = {23, 45, 67, 89};
    unsigned char reply[512];
    ssize_t count = write_all(fd, query, sizeof(query)) == 0 ? read(fd, reply, sizeof(reply)) : -1;
    close(fd);
    return count >= (ssize_t)(sizeof(query) + 16) && reply[0] == query[0] && reply[1] == query[1]
        && (reply[3] & 15) == 0 && reply[6] == 0 && reply[7] == 1
        && memcmp(reply + count - sizeof(expected), expected, sizeof(expected)) == 0;
}

int main(int argc, char **argv)
{
    if (argc == 2 && strcmp(argv[1], "hold") == 0) {
        printf("P305_CLOSED=%d\n", proxy_echo(true));
        return 0;
    }
    bool dns = business_dns();
    bool tcp = proxy_echo(false);
    int direct = connect_to(SOCK_STREAM, "23.45.67.89", 18443);
    printf("P305_RESULT=%u:%d:%d:%d\n", (unsigned)geteuid(), tcp, dns, direct >= 0);
    if (direct >= 0) close(direct);
    return 0;
}
