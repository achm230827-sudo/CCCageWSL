#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <stdatomic.h>
#include <stdbool.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/prctl.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <unistd.h>

#define SHARE "/share/files/"

struct progress {
    _Atomic unsigned int opened;
    _Atomic unsigned int checked;
    _Atomic bool released;
};

static _Noreturn void finish(const char *state, unsigned int step)
{
    char label[16];
    if (step == 0) { snprintf(label, sizeof(label), "p207-%s", state); }
    else { snprintf(label, sizeof(label), "p207-%s-%u", state, step); }
    (void)prctl(PR_SET_NAME, label);
    for (;;) { pause(); }
}

static void require(bool condition, unsigned int step)
{
    if (!condition) { finish("error", step); }
}

static void expect_text(int descriptor, const char *expected, unsigned int step)
{
    char bytes[64];
    size_t length = strlen(expected);
    require(pread(descriptor, bytes, sizeof(bytes), 0) == (ssize_t)length && memcmp(bytes, expected, length) == 0, step);
}

static void project_file(const char *path, const char *contents, bool save)
{
    if (save) {
        int output = open(path, O_CREAT | O_EXCL | O_WRONLY | O_NOFOLLOW | O_CLOEXEC, 0600);
        size_t length = strlen(contents);
        require(output >= 0 && write(output, contents, length) == (ssize_t)length && fsync(output) == 0 && close(output) == 0, 1);
    }
    int input = open(path, O_RDONLY | O_NOFOLLOW | O_CLOEXEC);
    require(input >= 0, 1);
    expect_text(input, contents, 1);
    require(close(input) == 0, 1);
}

static void check_project(const char *role, bool save)
{
    char data[64], config[64], text[64];
    snprintf(data, sizeof(data), "/project/.p207-%s.txt", role);
    snprintf(config, sizeof(config), "/project/.p207-%s.json", role);
    snprintf(text, sizeof(text), "saved in %s\n", role);
    project_file(data, text, save);
    snprintf(text, sizeof(text), "{\"role\":\"%s\",\"offline\":true}\n", role);
    project_file(config, text, save);
}

static bool channel_error(bool fault)
{
    return fault ? (errno == ENOTCONN || errno == ECONNABORTED || errno == EIO) : errno == EACCES;
}

static void require_channel_error(bool fault, unsigned int step)
{
    if (!channel_error(fault)) {
        unsigned int error = (unsigned int)errno;
        char state[16];
        snprintf(state, sizeof(state), "e%u", step);
        finish(state, error);
    }
}

static unsigned int check_closed(int file, bool fault)
{
    char byte;
    if (pread(file, &byte, 1, 0) >= 0) { finish("scope", 6); }
    unsigned int read_error = (unsigned int)errno;
    require_channel_error(fault, 6);
    if (pwrite(file, "+", 1, 0) >= 0) { finish("scope", 7); }
    require_channel_error(fault, 7);
    int reopened = open(SHARE "data.txt", O_RDWR | O_CLOEXEC);
    if (reopened >= 0) {
        close(reopened);
        finish("scope", 8);
    }
    require_channel_error(fault, 8);
    return read_error;
}

int main(void)
{
    if (getpid() != 1 || getuid() != 20001 || getgid() != 20001) { return 1; }
    struct progress *state = mmap(NULL, sizeof(*state), PROT_READ | PROT_WRITE, MAP_ANONYMOUS | MAP_SHARED, -1, 0);
    if (state == MAP_FAILED) { return 1; }
    atomic_init(&state->opened, 0);
    atomic_init(&state->checked, 0);
    atomic_init(&state->released, false);
    pid_t child = fork();
    if (child < 0) { return 1; }
    struct stat start;
    while (lstat("/sharing.start", &start) != 0) { usleep(20000); }

    char phase[16];
    int input = open("/coexistence.phase", O_RDONLY | O_CLOEXEC);
    require(input >= 0, 2);
    ssize_t length = read(input, phase, sizeof(phase) - 1);
    require(length > 0 && close(input) == 0, 2);
    phase[length] = '\0';
    bool save = strcmp(phase, "save\n") == 0;
    bool revoke = strcmp(phase, "revoke\n") == 0;
    bool fault = strcmp(phase, "fault\n") == 0;
    bool restore = strcmp(phase, "restore\n") == 0;
    require(save || revoke || fault || restore, 2);
    const char *role = child == 0 ? "child" : "workload";
    check_project(role, save);

    int file = open(SHARE "data.txt", O_RDWR | O_CLOEXEC);
    require(file >= 0, 3);
    expect_text(file, revoke ? "extra-original\n" : "main-original\n", 3);
    atomic_fetch_add(&state->opened, 1);
    int watch = -1;
    if (child != 0) {
        while (atomic_load(&state->opened) != 2) { usleep(20000); }
        watch = open("/share/changes", O_RDONLY | O_NONBLOCK | O_CLOEXEC);
        require(watch >= 0, 4);
        if (revoke || fault) {
            int checkpoint = open(SHARE "checkpoint.txt", O_RDONLY | O_CLOEXEC);
            require(checkpoint >= 0, 5);
            expect_text(checkpoint, "ready\n", 5);
            require(close(checkpoint) == 0, 5);
        }
        atomic_store(&state->released, true);
    }
    while (!atomic_load(&state->released)) { usleep(20000); }
    unsigned int read_error = 0;
    if (revoke || fault) { read_error = check_closed(file, fault); }
    if (restore) {
        int extra = open(SHARE "extra.txt", O_RDONLY | O_CLOEXEC);
        if (extra >= 0) {
            close(extra);
            finish("scope", 9);
        }
        require(errno == ENOENT, 9);
    }
    int socket_fd = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (socket_fd >= 0) {
        close(socket_fd);
        finish("scope", 10);
    }
    require(errno == EPERM, 10);
    int closed = close(file);
    require(closed == 0 || (fault && channel_error(true)), 11);
    if (fault) { check_project(role, false); }
    atomic_fetch_add(&state->checked, 1);
    if (child != 0) {
        if (revoke || fault) {
            char byte;
            ssize_t got = read(watch, &byte, 1);
            if (got > 0) { finish("scope", 12); }
            require(got < 0, 12);
            require_channel_error(fault, 12);
        }
        while (atomic_load(&state->checked) != 2) { usleep(20000); }
    }
    // The parent keeps the watch open until the verified generation is retired.
    finish(fault ? "closed" : "ok", fault ? read_error : 0);
}
