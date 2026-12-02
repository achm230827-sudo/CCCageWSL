#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <stdatomic.h>
#include <stdbool.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/prctl.h>
#include <sys/stat.h>
#include <unistd.h>

#define SHARE "/share/files/"

struct recovery {
    _Atomic unsigned int saved;
    _Atomic unsigned int checked;
    _Atomic bool revoked;
};

static _Noreturn void finish(const char *state, unsigned int step)
{
    char label[16];
    if (step == 0) { snprintf(label, sizeof(label), "p203-%s", state); }
    else { snprintf(label, sizeof(label), "p203-%s-%u", state, step); }
    (void)prctl(PR_SET_NAME, label);
    for (;;) { pause(); }
}

static void require(bool condition, unsigned int step)
{
    if (!condition) { finish("error", step); }
}

static void check_content(int file, const char *expected, unsigned int step)
{
    char bytes[64];
    size_t length = strlen(expected);
    require(pread(file, bytes, sizeof(bytes), 0) == (ssize_t)length && memcmp(bytes, expected, length) == 0, step);
}

static int open_saved(const char *path, const char *before, const char *after, bool save, unsigned int step)
{
    int file = open(path, O_RDWR | O_CLOEXEC);
    require(file >= 0, step);
    if (save) {
        check_content(file, before, step);
        size_t length = strlen(after);
        require(pwrite(file, after, length, 0) == (ssize_t)length && fsync(file) == 0, step);
    }
    check_content(file, after, step);
    return file;
}

static void deny_open(const char *path, int mode, int expected, unsigned int step)
{
    int file = open(path, mode | O_CLOEXEC);
    if (file >= 0) {
        close(file);
        finish("scope", step);
    }
    require(errno == expected, step);
}

static void check_main(const char *role, bool save)
{
    char project[64], config[64], extra[64];
    snprintf(project, sizeof(project), SHARE "data-%s.txt", role);
    snprintf(config, sizeof(config), SHARE "settings-%s.json", role);
    snprintf(extra, sizeof(extra), SHARE "extra-%s.txt", role);
    int data = open_saved(project, "project=initial\n", "project=written\n", save, 2);
    int settings = open_saved(config, "{\"revision\":1}\n", "{\"revision\":2}\n", save, 3);
    require(close(data) == 0 && close(settings) == 0, 3);

    int acl = open(SHARE "acl.txt", O_RDONLY | O_CLOEXEC);
    require(acl >= 0, 4);
    check_content(acl, "acl-original\n", 4);
    require(close(acl) == 0, 4);
    if (save) {
        int writable = open(SHARE "acl.txt", O_WRONLY | O_CLOEXEC);
        require(writable >= 0 && close(writable) == 0, 5);
    } else {
        deny_open(SHARE "acl.txt", O_WRONLY, EACCES, 5);
        deny_open(extra, O_RDONLY, ENOENT, 6);
        deny_open(extra, O_WRONLY, ENOENT, 6);
    }
}

static void check_revocation(const char *role, bool parent, struct recovery *state)
{
    char path[64];
    snprintf(path, sizeof(path), SHARE "extra-%s.txt", role);
    int file = open_saved(path, "extra=initial\n", "extra=written\n", true, 7);
    atomic_fetch_add(&state->saved, 1);
    int watch = -1;
    if (parent) {
        while (atomic_load(&state->saved) != 2) { usleep(20000); }
        watch = open("/share/changes", O_RDONLY | O_NONBLOCK | O_CLOEXEC);
        require(watch >= 0, 8);
        int checkpoint = open(SHARE "checkpoint.txt", O_RDONLY | O_CLOEXEC);
        require(checkpoint >= 0, 9);
        check_content(checkpoint, "ready\n", 9);
        require(close(checkpoint) == 0, 9);
        atomic_store(&state->revoked, true);
    }
    while (!atomic_load(&state->revoked)) { usleep(20000); }
    char byte;
    if (pread(file, &byte, 1, 0) >= 0) { finish("scope", 10); }
    require(errno == EACCES, 10);
    if (pwrite(file, "+", 1, 0) >= 0) { finish("scope", 11); }
    require(errno == EACCES && close(file) == 0, 11);
    deny_open(path, O_RDONLY, EACCES, 12);
    atomic_fetch_add(&state->checked, 1);
    if (parent) {
        ssize_t watched = read(watch, &byte, 1);
        if (watched > 0) { finish("scope", 13); }
        require(watched < 0 && errno == EACCES, 13);
        while (atomic_load(&state->checked) != 2) { usleep(20000); }
        require(close(watch) == 0, 13);
    }
}

int main(void)
{
    if (getpid() != 1 || getuid() != 20001 || getgid() != 20001) { return 1; }
    struct recovery *state = mmap(NULL, sizeof(*state), PROT_READ | PROT_WRITE, MAP_ANONYMOUS | MAP_SHARED, -1, 0);
    if (state == MAP_FAILED) { return 1; }
    atomic_init(&state->saved, 0);
    atomic_init(&state->checked, 0);
    atomic_init(&state->revoked, false);
    pid_t child = fork();
    if (child < 0) { return 1; }
    struct stat start;
    while (lstat("/sharing.start", &start) != 0) { usleep(20000); }

    char phase[16];
    int file = open(SHARE "phase.txt", O_RDONLY | O_CLOEXEC);
    require(file >= 0, 1);
    ssize_t length = read(file, phase, sizeof(phase) - 1);
    require(length > 0 && close(file) == 0, 1);
    phase[length] = '\0';
    const char *role = child == 0 ? "child" : "workload";
    if (strcmp(phase, "revoke\n") == 0) {
        check_revocation(role, child != 0, state);
    } else {
        bool save = strcmp(phase, "save\n") == 0;
        require(save || strcmp(phase, "resume\n") == 0, 1);
        int watch = -1;
        if (child != 0) {
            watch = open("/share/changes", O_RDONLY | O_NONBLOCK | O_CLOEXEC);
            require(watch >= 0, 8);
        }
        check_main(role, save);
        atomic_fetch_add(&state->checked, 1);
        if (child != 0) {
            while (atomic_load(&state->checked) != 2) { usleep(20000); }
            require(close(watch) == 0, 8);
        }
    }
    finish("ok", 0);
}
