#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <stdatomic.h>
#include <stdbool.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/prctl.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <unistd.h>

#define SHARE "/share/files/"

static _Noreturn void finish(unsigned int step)
{
    char label[16] = "p203-ok";
    if (step != 0) { snprintf(label, sizeof(label), "p203-error-%u", step); }
    (void)prctl(PR_SET_NAME, label);
    for (;;) { pause(); }
}

static void require(bool condition, unsigned int step)
{
    if (!condition) { finish(step); }
}

static void wait_for_save(int watch)
{
    for (unsigned int attempt = 0; attempt < 15; ++attempt) {
        struct pollfd event = {.fd = watch, .events = POLLIN};
        if (poll(&event, 1, 1000) == 0) { continue; }
        require((event.revents & (POLLIN | POLLERR | POLLHUP)) == POLLIN, 3);
        char buffer[4096];
        ssize_t length = read(watch, buffer, sizeof(buffer) - 1);
        if (length < 0 && errno == EAGAIN) { continue; }
        require(length > 0, 3);
        buffer[length] = '\0';
        require(strstr(buffer, "overflow\t") == NULL, 3);
        if (strstr(buffer, "modified\tmain.lua\n") != NULL) { return; }
    }
    finish(3);
}

static void wait_for_run(void)
{
    int file = open(SHARE "run.txt", O_RDONLY | O_CLOEXEC);
    require(file >= 0, 5);
    for (unsigned int attempt = 0; attempt < 200; ++attempt) {
        char command[8];
        ssize_t length = pread(file, command, sizeof(command), 0);
        if (length == 5 && memcmp(command, "ready", 5) == 0) {
            require(close(file) == 0, 5);
            return;
        }
        require(length == 4 && memcmp(command, "wait", 4) == 0, 5);
        usleep(50000);
    }
    finish(5);
}

static void run_workflow(void)
{
    pid_t tool = fork();
    require(tool >= 0, 6);
    if (tool == 0) {
        int log = open(SHARE "workflow.log", O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0600);
        if (log < 0 || dup2(log, STDOUT_FILENO) < 0 || dup2(log, STDERR_FILENO) < 0 || close(log) != 0) { _exit(1); }
        execl("/bin/sh", "sh", "/tools/workflow.sh", (char *)NULL);
        _exit(2);
    }
    int status;
    require(waitpid(tool, &status, 0) == tool && WIFEXITED(status) && WEXITSTATUS(status) == 0, 7);
}

int main(void)
{
    if (getpid() != 1 || getuid() != 20001 || getgid() != 20001) { return 1; }
    _Atomic unsigned int *stage = mmap(NULL, sizeof(*stage), PROT_READ | PROT_WRITE, MAP_ANONYMOUS | MAP_SHARED, -1, 0);
    if (stage == MAP_FAILED) { return 1; }
    atomic_init(stage, 0);
    pid_t child = fork();
    if (child < 0) { return 1; }
    struct stat start;
    while (lstat("/sharing.start", &start) != 0) { usleep(20000); }
    if (child == 0) {
        while (atomic_load(stage) == 0) { usleep(20000); }
        run_workflow();
        atomic_store(stage, 2);
        finish(0);
    }
    int source = open(SHARE "main.lua", O_RDONLY | O_CLOEXEC);
    char bytes[128];
    require(source >= 0 && pread(source, bytes, sizeof(bytes), 0) == 9 && memcmp(bytes, "return 7\n", 9) == 0, 1);
    int watch = open("/share/changes", O_RDONLY | O_NONBLOCK | O_CLOEXEC);
    require(watch >= 0, 2);
    wait_for_save(watch);
    ssize_t length = pread(source, bytes, sizeof(bytes) - 1, 0);
    require(length > 0, 4);
    bytes[length] = '\0';
    require(strstr(bytes, "project(21)") != NULL && close(source) == 0, 4);
    wait_for_run();
    atomic_store(stage, 1);
    while (atomic_load(stage) != 2) { usleep(20000); }
    require(close(watch) == 0, 8);
    finish(0);
}
