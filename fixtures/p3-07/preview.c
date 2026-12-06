#define _GNU_SOURCE
#include <arpa/inet.h>
#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/socket.h>
#include <sys/time.h>
#include <unistd.h>

static int send_all(int fd, const char *data, size_t length)
{
    while (length) {
        ssize_t sent = write(fd, data, length);
        if (sent < 0 && errno == EINTR) continue;
        if (sent <= 0) return -1;
        data += sent;
        length -= (size_t)sent;
    }
    return 0;
}

int main(int argc, char **argv)
{
    if (argc != 2 || getuid() != 20001 || signal(SIGPIPE, SIG_IGN) == SIG_ERR) return 1;
    char *end;
    long port = strtol(argv[1], &end, 10);
    if (*end != '\0' || port < 1081 || port > 65535) return 1;
    char page[4096], header[256];
    int file = open("/tmp/p307/index.html", O_RDONLY | O_CLOEXEC | O_NOFOLLOW);
    if (file < 0) return 1;
    ssize_t length = read(file, page, sizeof(page));
    close(file);
    if (length <= 0 || length >= (ssize_t)sizeof(page)) return 1;
    int header_size = snprintf(header, sizeof(header), "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\n"
        "Content-Length: %zd\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n", length);
    struct sockaddr_in address = {.sin_family = AF_INET, .sin_port = htons((unsigned short)port),
        .sin_addr = {.s_addr = htonl(INADDR_LOOPBACK)}};
    int server = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (server < 0 || bind(server, (struct sockaddr *)&address, sizeof(address)) != 0 || listen(server, 4) != 0) return 1;
    for (;;) {
        int client = accept4(server, NULL, NULL, SOCK_CLOEXEC);
        if (client < 0 && errno == EINTR) continue;
        if (client < 0) return 1;
        const struct timeval deadline = {.tv_sec = 2};
        char request[2048];
        if (setsockopt(client, SOL_SOCKET, SO_RCVTIMEO, &deadline, sizeof(deadline)) == 0
            && read(client, request, sizeof(request)) > 0 && send_all(client, header, (size_t)header_size) == 0) {
            (void)send_all(client, page, (size_t)length);
        }
        close(client);
    }
}
