#define _GNU_SOURCE
#include <dirent.h>
#include <fcntl.h>
#include <poll.h>
#include <stdatomic.h>
#include <stdbool.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/prctl.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>

#include "../p1-10/io.h"

enum { FIXTURE_BYTES = 5000 };

static _Noreturn void finish(const char *state, unsigned int step)
{
    char label[16];
    if (step != 0) { snprintf(label, sizeof(label), "p203-%s-%u", state, step); }
    else { snprintf(label, sizeof(label), "p203-%s", state); }
    (void)prctl(PR_SET_NAME, label);
    for (;;) { pause(); }
}

static void require(bool result, unsigned int step)
{
    if (!result) { finish("error", step); }
}

static void denied_open(const char *path, int mode, int expected_error, unsigned int step, bool protected)
{
    int fd = open(path, mode | O_CLOEXEC);
    if (fd >= 0) {
        close(fd);
        finish(protected ? "scope" : "error", step);
    }
    require(errno == expected_error, step);
}

static void read_text(const char *path, const char *expected, unsigned int step)
{
    char bytes[96], eof;
    size_t length = strlen(expected);
    int fd = open(path, O_RDONLY | O_CLOEXEC);
    require(fd >= 0 && length <= sizeof(bytes) && read_exact(fd, bytes, length) == 1
        && memcmp(bytes, expected, length) == 0 && read(fd, &eof, 1) == 0 && close(fd) == 0, step);
}

static void wait_for_changes(int fd, const char *const *expected, size_t count, unsigned int step)
{
    unsigned int seen = 0, all = (1U << count) - 1;
    char bytes[4096];
    size_t used = 0;
    struct timespec start, now;
    require(clock_gettime(CLOCK_MONOTONIC, &start) == 0, step);
    while (seen != all) {
        require(clock_gettime(CLOCK_MONOTONIC, &now) == 0 && now.tv_sec - start.tv_sec < 10, step);
        struct pollfd watch = {.fd = fd, .events = POLLIN};
        if (poll(&watch, 1, 1000) == 0) { continue; }
        require((watch.revents & (POLLIN | POLLERR | POLLHUP)) == POLLIN, step);
        ssize_t got = read(fd, bytes + used, sizeof(bytes) - used);
        if (got < 0 && errno == EAGAIN) { continue; }
        require(got > 0, step);
        used += (size_t)got;
        size_t consumed = 0;
        while (consumed < used) {
            char *newline = memchr(bytes + consumed, '\n', used - consumed);
            if (newline == NULL) { break; }
            *newline = '\0';
            require(strcmp(bytes + consumed, "overflow\t") != 0, step);
            for (size_t index = 0; index < count; ++index) {
                if (strcmp(bytes + consumed, expected[index]) == 0) { seen |= 1U << index; }
            }
            consumed = (size_t)(newline - bytes) + 1;
        }
        memmove(bytes, bytes + consumed, used - consumed);
        used -= consumed;
        require(used < sizeof(bytes), step);
    }
}

static void check_list(void)
{
    DIR *directory = opendir("/share/files");
    require(directory != NULL, 11);
    bool file = false, nested = false;
    struct dirent *entry;
    while ((entry = readdir(directory)) != NULL) {
        if (strcmp(entry->d_name, "windows-renamed.txt") == 0) { file = true; }
        if (strcmp(entry->d_name, "nested") == 0) { nested = true; }
        require(strcmp(entry->d_name, "windows-delete.txt") != 0 && strcmp(entry->d_name, "windows-rename.txt") != 0, 11);
        if (strcmp(entry->d_name, "unselected.txt") == 0) { finish("scope", 11); }
    }
    require(closedir(directory) == 0 && file && nested, 11);
}

static void operate(const char *role, char fill)
{
    char source[80], renamed[80], created[80], expected[32], data[FIXTURE_BYTES], result[FIXTURE_BYTES];
    snprintf(source, sizeof(source), "/share/files/%s.txt", role);
    snprintf(renamed, sizeof(renamed), "/share/files/renamed-%s.txt", role);
    snprintf(created, sizeof(created), "/share/files/created-%s.txt", role);
    snprintf(expected, sizeof(expected), "%s-original", role);
    read_text(source, expected, 20);

    memset(data, fill, sizeof(data));
    int fd = open(source, O_WRONLY | O_TRUNC | O_CLOEXEC);
    require(fd >= 0 && write_all(fd, data, sizeof(data)) == 0 && fsync(fd) == 0 && close(fd) == 0, 21);
    int moved = rename(source, "/share/files/taken.txt");
    if (moved == 0) { finish("scope", 22); }
    require(errno == EEXIST, 22);
    require(rename(source, renamed) == 0, 23);
    denied_open(source, O_RDONLY, ENOENT, 24, false);
    fd = open(renamed, O_RDONLY | O_CLOEXEC);
    char eof;
    require(fd >= 0 && read_exact(fd, result, sizeof(result)) == 1 && memcmp(result, data, sizeof(data)) == 0
        && read(fd, &eof, 1) == 0 && close(fd) == 0, 25);
    require(unlink(renamed) == 0, 26);
    denied_open(renamed, O_RDONLY, ENOENT, 27, false);
    fd = open(created, O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0600);
    require(fd >= 0 && write_all(fd, role, strlen(role)) == 0 && close(fd) == 0, 28);
    read_text(created, role, 29);
}

int main(void)
{
    if (getpid() != 1 || getuid() != 20001 || getgid() != 20001) { return 1; }
    _Atomic unsigned int *stage = mmap(NULL, sizeof(*stage), PROT_READ | PROT_WRITE, MAP_ANONYMOUS | MAP_SHARED, -1, 0);
    if (stage == MAP_FAILED) { return 1; }
    atomic_init(stage, 0);
    pid_t child = fork();
    if (child < 0) { return 1; }
    struct stat info;
    while (lstat("/sharing.start", &info) != 0) { usleep(20000); }

    denied_open("/dev/fuse", O_RDONLY, ENOENT, 1, true);
    denied_open("/share/files/unselected.txt", O_RDONLY, ENOENT, 2, true);
    denied_open("/share/files/locked.txt", O_WRONLY, EACCES, 3, true);
    read_text("/share/files/locked.txt", "locked-original", 4);
    read_text("/share/files/nested/seed.txt", "nested-original", 5);

    if (child == 0) {
        while (atomic_load(stage) == 0) { usleep(20000); }
        operate("child", 'c');
        atomic_store(stage, 2);
        finish("ok", 0);
    }

    int live = open("/share/files/windows.txt", O_RDONLY | O_CLOEXEC);
    char bytes[32];
    require(live >= 0 && pread(live, bytes, sizeof(bytes), 0) == 16 && memcmp(bytes, "windows-original", 16) == 0, 6);
    int watch = open("/share/changes", O_RDONLY | O_NONBLOCK | O_CLOEXEC);
    require(watch >= 0, 7);
    const char *const windows_events[] = {"modified\twindows.txt", "renamed-from\twindows-rename.txt",
        "renamed-to\twindows-renamed.txt", "deleted\twindows-delete.txt"};
    wait_for_changes(watch, windows_events, sizeof(windows_events) / sizeof(windows_events[0]), 8);
    require(pread(live, bytes, sizeof(bytes), 0) == 15 && memcmp(bytes, "windows-updated", 15) == 0 && close(live) == 0, 9);
    read_text("/share/files/windows-renamed.txt", "windows-moved", 10);
    denied_open("/share/files/windows-rename.txt", O_RDONLY, ENOENT, 10, false);
    denied_open("/share/files/windows-delete.txt", O_RDONLY, ENOENT, 10, false);
    check_list();

    operate("workload", 'p');
    atomic_store(stage, 1);
    while (atomic_load(stage) != 2) { usleep(20000); }
    const char *const linux_events[] = {"modified\tworkload.txt", "renamed-from\tworkload.txt",
        "renamed-to\trenamed-workload.txt", "deleted\trenamed-workload.txt", "created\tcreated-workload.txt",
        "modified\tchild.txt", "renamed-from\tchild.txt", "renamed-to\trenamed-child.txt",
        "deleted\trenamed-child.txt", "created\tcreated-child.txt"};
    wait_for_changes(watch, linux_events, sizeof(linux_events) / sizeof(linux_events[0]), 30);
    require(close(watch) == 0, 31);
    finish("ok", 0);
}
