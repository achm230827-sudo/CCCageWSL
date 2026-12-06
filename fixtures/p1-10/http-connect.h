#ifndef CCCAGE_HTTP_CONNECT_H
#define CCCAGE_HTTP_CONNECT_H

#include <ctype.h>
#include <time.h>

static int http_connect_reply(int client, bool accepted)
{
    const char *reply = accepted ? "HTTP/1.1 200 Connection Established\r\n\r\n"
        : "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\nContent-Length: 0\r\n\r\n";
    return write_all(client, reply, strlen(reply));
}

static size_t http_authority(char *authority, unsigned char *target)
{
    char *port_start = strrchr(authority, ':');
    if (port_start == NULL || port_start[1] == '\0') return 0;
    *port_start++ = '\0';
    unsigned int port = 0;
    for (const char *p = port_start; *p != '\0'; ++p) {
        if (*p < '0' || *p > '9' || port > 6553) return 0;
        port = port * 10 + (unsigned int)(*p - '0');
    }
    if (port == 0 || port > 65535) return 0;

    size_t size;
    size_t length = strlen(authority);
    if (length > 2 && authority[0] == '[' && authority[length - 1] == ']') {
        authority[length - 1] = '\0';
        if (inet_pton(AF_INET6, authority + 1, target + 1) != 1) return 0;
        target[0] = 4;
        size = 17;
    } else if (inet_pton(AF_INET, authority, target + 1) == 1) {
        target[0] = 1;
        size = 5;
    } else {
        if (length == 0 || length > 254) return 0;
        for (size_t i = 0; i < length; ++i) {
            unsigned char c = (unsigned char)authority[i];
            if (c >= 128 || !(isalnum(c) || c == '-' || c == '.')) return 0;
        }
        target[0] = 3;
        target[1] = (unsigned char)length;
        memcpy(target + 2, authority, length);
        size = length + 2;
    }
    target[size] = (unsigned char)(port >> 8);
    target[size + 1] = (unsigned char)port;
    return size + 2;
}

static size_t http_connect_target(int client, unsigned char *target)
{
    char headers[4096];
    struct timespec begin;
    if (clock_gettime(CLOCK_MONOTONIC, &begin) != 0) return 0;
    for (size_t length = 1; length < sizeof(headers); ++length) {
        struct timespec now;
        if (clock_gettime(CLOCK_MONOTONIC, &now) != 0 || now.tv_sec - begin.tv_sec >= 5
            || read_exact(client, headers + length - 1, 1) != 1) return 0;
        unsigned char last = (unsigned char)headers[length - 1];
        if ((last < 32 && last != '\r' && last != '\n' && last != '\t') || last > 126) return 0;
        if (length < 4 || memcmp(headers + length - 4, "\r\n\r\n", 4) != 0) continue;
        headers[length] = '\0';
        char *end = strstr(headers, "\r\n");
        if (end == NULL || strncmp(headers, "CONNECT ", 8) != 0) return 0;
        *end = '\0';
        char *version = strchr(headers + 8, ' ');
        if (version == NULL || (strcmp(version, " HTTP/1.1") != 0 && strcmp(version, " HTTP/1.0") != 0)) return 0;
        *version = '\0';
        return http_authority(headers + 8, target);
    }
    return 0;
}

#endif
