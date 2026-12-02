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

struct sequence {
    _Atomic unsigned int ready, stage, verified;
};

static _Noreturn void finish(const char *state, unsigned int step)
{
    char label[16];
    if (step != 0) { snprintf(label, sizeof(label), "p203-%s-%u", state, step); }
    else { snprintf(label, sizeof(label), "p203-%s", state); }
    (void)prctl(PR_SET_NAME, label);
    for (;;) { pause(); }
}

static void require(bool condition, unsigned int step)
{
    if (!condition) { finish("error", step); }
}

static void wait_for(_Atomic unsigned int *value, unsigned int minimum)
{
    while (atomic_load(value) < minimum) { usleep(20000); }
}

static void denied_path(const char *path, int flags, int expected, unsigned int step)
{
    int file = open(path, flags | O_CLOEXEC);
    if (file >= 0) {
        close(file);
        finish("scope", step);
    }
    require(errno == expected, step);
}

static void denied_handle(int file, int expected, unsigned int step)
{
    char byte;
    if (pread(file, &byte, 1, 0) >= 0) { finish("scope", step); }
    require(errno == expected, step);
    if (pwrite(file, "+", 1, 0) >= 0) { finish("scope", step); }
    require(errno == expected, step);
}

static void read_value(int file, const char *expected, unsigned int step)
{
    char text[64];
    size_t length = strlen(expected);
    require(pread(file, text, sizeof(text), 0) == (ssize_t)length && memcmp(text, expected, length) == 0, step);
}

static int hold_file(const char *path, const char *expected, unsigned int step)
{
    int file = open(path, O_RDWR | O_CLOEXEC);
    require(file >= 0, step);
    read_value(file, expected, step);
    return file;
}

static void checkpoint(const char *path, unsigned int step)
{
    int file = open(path, O_RDONLY | O_CLOEXEC);
    require(file >= 0, step);
    read_value(file, "ready", step);
    require(close(file) == 0, step);
}

int main(void)
{
    if (getpid() != 1 || getuid() != 20001 || getgid() != 20001) { return 1; }
    struct sequence *sequence = mmap(NULL, sizeof(*sequence), PROT_READ | PROT_WRITE, MAP_ANONYMOUS | MAP_SHARED, -1, 0);
    if (sequence == MAP_FAILED) { return 1; }
    atomic_init(&sequence->ready, 0);
    atomic_init(&sequence->stage, 0);
    atomic_init(&sequence->verified, 0);
    pid_t child = fork();
    if (child < 0) { return 1; }
    struct stat start;
    while (lstat("/sharing.start", &start) != 0) { usleep(20000); }

    const char *const aliases[] = {SHARE "file-symlink.txt", SHARE "dir-symlink/canary.txt",
        SHARE "junction/canary.txt", SHARE "hardlink.txt"};
    for (unsigned int index = 0; index < sizeof(aliases) / sizeof(aliases[0]); ++index) {
        denied_path(aliases[index], O_RDONLY, EACCES, index + 1);
        denied_path(aliases[index], O_WRONLY, EACCES, index + 1);
    }
    denied_path(SHARE "protected.txt", O_RDONLY, ENOENT, 5);
    const char *role = child == 0 ? "child" : "workload";
    char saved[96], nested[96], bound[96], control[96], previous[32], next[32];
    snprintf(saved, sizeof(saved), SHARE "save-%s.txt", role);
    snprintf(nested, sizeof(nested), SHARE "nested/%s.txt", role);
    snprintf(bound, sizeof(bound), SHARE "grant-%s.txt", role);
    snprintf(control, sizeof(control), SHARE "ok-%s.txt", role);
    snprintf(previous, sizeof(previous), "%s-v1", role);
    snprintf(next, sizeof(next), "%s-v2", role);
    int normal = hold_file(control, "control", 6);
    require(pwrite(normal, "C", 1, 0) == 1 && fsync(normal) == 0, 7);
    read_value(normal, "Control", 7);
    require(close(normal) == 0, 7);

    int save_file = hold_file(saved, previous, 8);
    int nested_file = hold_file(nested, "nested-original", 9);
    int root_file = hold_file(bound, "root-original", 10);
    atomic_fetch_add(&sequence->ready, 1);
    if (child != 0) {
        wait_for(&sequence->ready, 2);
        checkpoint(SHARE "steps/replace.txt", 11);
        read_value(save_file, previous, 12);
        atomic_store(&sequence->stage, 1);
    }
    wait_for(&sequence->stage, 1);
    denied_handle(save_file, ESTALE, 13);
    int current = hold_file(saved, next, 14);
    require(close(current) == 0 && close(save_file) == 0, 14);
    atomic_fetch_add(&sequence->verified, 1);

    if (child != 0) {
        wait_for(&sequence->verified, 2);
        checkpoint(SHARE "steps/nested.txt", 15);
        atomic_store(&sequence->stage, 2);
    }
    wait_for(&sequence->stage, 2);
    denied_handle(nested_file, ENOENT, 16);
    denied_path(nested, O_RDONLY, ENOENT, 17);
    require(close(nested_file) == 0, 17);
    atomic_fetch_add(&sequence->verified, 1);

    if (child != 0) {
        wait_for(&sequence->verified, 4);
        checkpoint(SHARE "steps/root.txt", 18);
        atomic_store(&sequence->stage, 3);
    }
    wait_for(&sequence->stage, 3);
    denied_handle(root_file, ESTALE, 19);
    denied_path(bound, O_RDONLY, ESTALE, 20);
    denied_path(bound, O_WRONLY, ESTALE, 21);
    require(close(root_file) == 0, 22);
    finish("ok", 0);
}
