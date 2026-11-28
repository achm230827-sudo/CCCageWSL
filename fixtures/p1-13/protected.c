#define _GNU_SOURCE
#include <arpa/inet.h>
#include <grp.h>
#include <signal.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/prctl.h>
#include <sys/socket.h>
#include <sys/time.h>

#include "../p1-10/io.h"

enum { TagSize = 32 };

static bool set_deadlines(int fd)
{
    const struct timeval timeout = {.tv_sec = 2};
    return setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout)) == 0
        && setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof(timeout)) == 0;
}

static int serve(int listener, struct sockaddr_in *address, const char *tag)
{
    socklen_t size = sizeof(*address);
    if (bind(listener, (struct sockaddr *)address, size) != 0 || listen(listener, 8) != 0
        || getsockname(listener, (struct sockaddr *)address, &size) != 0) {
        perror("protected listener");
        return 1;
    }
    printf("READY %u\n", ntohs(address->sin_port));
    for (;;) {
        int client = accept4(listener, NULL, NULL, SOCK_CLOEXEC);
        if (client < 0) {
            perror("protected accept");
            return 1;
        }
        puts("ACCEPT");
        char request[TagSize];
        if (set_deadlines(client) && read_exact(client, request, sizeof(request)) == 1
            && memcmp(request, tag, sizeof(request)) == 0) {
            puts("CONTROL");
            (void)write_all(client, tag, TagSize);
        }
        close(client);
    }
}

int main(int argc, char **argv)
{
    bool server = argc == 4 && strcmp(argv[1], "serve") == 0;
    bool client = argc == 5 && strcmp(argv[1], "check") == 0;
    if ((!server && !client) || strlen(argv[3]) != TagSize || (server && setsid() < 0)
        || setgroups(0, NULL) != 0 || setgid(20001) != 0 || setuid(20001) != 0
        || prctl(PR_SET_NO_NEW_PRIVS, 1L, 0L, 0L, 0L) != 0 || signal(SIGPIPE, SIG_IGN) == SIG_ERR) {
        return 1;
    }
    struct sockaddr_in address = {.sin_family = AF_INET};
    if (inet_pton(AF_INET, argv[2], &address.sin_addr) != 1) {
        return 1;
    }
    int fd = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) {
        return 1;
    }
    if (server) {
        setvbuf(stdout, NULL, _IOLBF, 0);
        return serve(fd, &address, argv[3]);
    }
    char *end;
    unsigned long port = strtoul(argv[4], &end, 10);
    if (*end != '\0' || port <= 1024 || port > 65535) {
        return 1;
    }
    address.sin_port = htons((unsigned short)port);
    char reply[TagSize];
    return !(set_deadlines(fd) && connect(fd, (struct sockaddr *)&address, sizeof(address)) == 0
        && write_all(fd, argv[3], TagSize) == 0 && read_exact(fd, reply, sizeof(reply)) == 1
        && memcmp(reply, argv[3], sizeof(reply)) == 0);
}
