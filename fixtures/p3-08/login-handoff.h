#ifndef CCCAGE_LOGIN_HANDOFF_H
#define CCCAGE_LOGIN_HANDOFF_H

#include <fcntl.h>
#include <sys/stat.h>
#include <unistd.h>

#include "login-url.h"

static bool queue_login(const char *url, bool fixture)
{
    if (!login_url(url, fixture)) return false;
    int fd = open(LOGIN_PIPE, O_WRONLY | O_NONBLOCK | O_CLOEXEC | O_NOFOLLOW);
    if (fd < 0) return false;
    struct stat info;
    bool queued = false;
    if (fstat(fd, &info) == 0 && S_ISFIFO(info.st_mode) && info.st_uid == 20001
        && (info.st_mode & 0777) == 0600) {
        char line[LoginUrlMax + 1];
        size_t length = strlen(url);
        memcpy(line, url, length);
        line[length] = '\n';
        queued = write(fd, line, length + 1) == (ssize_t)(length + 1);
    }
    close(fd);
    return queued;
}

#endif
