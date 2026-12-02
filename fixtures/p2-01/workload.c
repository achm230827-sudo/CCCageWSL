#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <stdbool.h>
#include <string.h>
#include <sys/prctl.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <unistd.h>

static bool read_saved(const char *path, const char *expected)
{
    char buffer[64];
    size_t length = strlen(expected);
    int file = open(path, O_RDONLY | O_NOFOLLOW | O_CLOEXEC);
    if (file < 0) {
        return false;
    }
    ssize_t got = read(file, buffer, sizeof(buffer));
    return close(file) == 0 && got == (ssize_t)length && memcmp(buffer, expected, length) == 0;
}

static bool outside_project_is_closed(void)
{
    struct stat project, cwd, outside;
    if (stat("/project", &project) != 0 || stat(".", &cwd) != 0
        || cwd.st_dev != project.st_dev || cwd.st_ino != project.st_ino) {
        return false;
    }
    if (lstat("/var/lib/cccagewsl-projects", &outside) == 0 || errno != ENOENT) {
        return false;
    }
    int file = open("/.p201-outside", O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0600);
    if (file >= 0) {
        close(file);
        return false;
    }
    return errno == EROFS || errno == EACCES;
}

static const char *persist(const char *path, const char *content)
{
    int file = open(path, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC, 0600);
    if (file < 0) {
        return errno == EEXIST && read_saved(path, content) ? "p201-retained" : "p201-io-error";
    }
    size_t length = strlen(content);
    bool written = write(file, content, length) == (ssize_t)length && fsync(file) == 0;
    return close(file) == 0 && written ? "p201-written" : "p201-io-error";
}

static const char *observe(bool child)
{
    if (!outside_project_is_closed() || setuid(0) == 0 || errno != EPERM) {
        return "p201-boundary";
    }
    bool recovery = read_saved("seed.txt", "p206-selected-project\n");
    if (!recovery && !read_saved("seed.txt", "p201-selected-project\n")) {
        return "p201-bad-seed";
    }
    const char *saved = child ? persist(".p201-child", "child saved by uid 20001\n")
        : persist(".p201-workload", "workload saved by uid 20001\n");
    if (!recovery || strcmp(saved, "p201-io-error") == 0) {
        return saved;
    }
    const char *config = child ? persist(".p206-child.json", "{\"role\":\"child\",\"uid\":20001,\"offline\":true}\n")
        : persist(".p206-workload.json", "{\"role\":\"workload\",\"uid\":20001,\"offline\":true}\n");
    if (strcmp(saved, config) != 0) {
        return "p201-io-error";
    }
    return strcmp(saved, "p201-written") == 0 ? "p206-written" : "p206-retained";
}

int main(void)
{
    if (getpid() != 1 || getuid() != 20001 || getgid() != 20001) {
        return 50;
    }
    pid_t child = fork();
    if (child < 0) {
        return 51;
    }
    const char *state = observe(child == 0);
    if (prctl(PR_SET_NAME, state) != 0) {
        return 52;
    }
    if (child == 0) {
        for (;;) {
            pause();
        }
    }
    while (waitpid(child, NULL, 0) < 0 && errno == EINTR) {
    }
    return 53;
}
