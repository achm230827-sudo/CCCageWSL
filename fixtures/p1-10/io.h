#ifndef CCCAGE_P110_IO_H
#define CCCAGE_P110_IO_H

#include <errno.h>
#include <stddef.h>
#include <unistd.h>

static int read_exact(int fd, void *data, size_t length)
{
    unsigned char *bytes = data;
    size_t received = 0;
    while (received < length) {
        ssize_t count = read(fd, bytes + received, length - received);
        if (count < 0 && errno == EINTR) {
            continue;
        }
        if (count <= 0) {
            return count == 0 && received == 0 ? 0 : -1;
        }
        received += (size_t)count;
    }
    return 1;
}

static int write_all(int fd, const void *data, size_t length)
{
    const unsigned char *bytes = data;
    size_t sent = 0;
    while (sent < length) {
        ssize_t count = write(fd, bytes + sent, length - sent);
        if (count < 0 && errno == EINTR) {
            continue;
        }
        if (count <= 0) {
            return -1;
        }
        sent += (size_t)count;
    }
    return 0;
}

#endif
