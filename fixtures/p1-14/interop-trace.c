#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ptrace.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <unistd.h>

struct tracee {
    pid_t pid;
    unsigned int executions;
    bool wsl_init;
    bool exit_seen;
    unsigned int handler_syscalls;
    unsigned int sockets;
    unsigned int spawns;
    int socket_family;
};

static pid_t wait_for(pid_t pid, int *status)
{
    pid_t observed;
    do {
        observed = waitpid(pid, status, __WALL);
    } while (observed < 0 && errno == EINTR);
    return observed;
}

static bool continue_syscalls(pid_t pid, int signal_number)
{
    return ptrace(PTRACE_SYSCALL, pid, NULL, (void *)(intptr_t)signal_number) == 0;
}

static bool attach(pid_t pid)
{
    const unsigned long flags = PTRACE_O_TRACEEXEC | PTRACE_O_TRACEEXIT | PTRACE_O_TRACESYSGOOD | PTRACE_O_EXITKILL;
    int status;
    return ptrace(PTRACE_SEIZE, pid, NULL, (void *)flags) == 0
        && ptrace(PTRACE_INTERRUPT, pid, NULL, NULL) == 0
        && wait_for(pid, &status) == pid && WIFSTOPPED(status)
        && (status >> 16) == PTRACE_EVENT_STOP && continue_syscalls(pid, 0);
}

static bool record_exec(struct tracee *trace, const struct stat *known_init)
{
    char proc[64];
    snprintf(proc, sizeof(proc), "/proc/%d/exe", trace->pid);
    struct stat image;
    if (stat(proc, &image) != 0) {
        return false;
    }
    ++trace->executions;
    trace->wsl_init = image.st_dev == known_init->st_dev && image.st_ino == known_init->st_ino;
    printf("P114_PE_EXEC pid=%d image=%s\n", trace->pid, trace->wsl_init ? "wsl-init" : "other");
    return true;
}

static bool record_syscall(struct tracee *trace)
{
    if (trace->executions == 0) {
        return true;
    }
    struct __ptrace_syscall_info info;
    if (ptrace(PTRACE_GET_SYSCALL_INFO, trace->pid, (void *)sizeof(info), &info) < 0) {
        return false;
    }
    if (info.op == PTRACE_SYSCALL_INFO_ENTRY) {
        ++trace->handler_syscalls;
        trace->socket_family = info.entry.nr == SYS_socket ? (int)info.entry.args[0] : -1;
        trace->sockets += info.entry.nr == SYS_socket || info.entry.nr == SYS_socketpair;
        trace->spawns += info.entry.nr == SYS_fork || info.entry.nr == SYS_vfork
            || info.entry.nr == SYS_clone || info.entry.nr == SYS_clone3;
    } else if (info.op == PTRACE_SYSCALL_INFO_EXIT && trace->socket_family >= 0) {
        int error = info.exit.is_error ? (int)-info.exit.rval : 0;
        printf("P114_PE_SOCKET pid=%d family=%d errno=%d\n", trace->pid, trace->socket_family, error);
        trace->socket_family = -1;
    }
    return true;
}

static bool record_exit(struct tracee *trace)
{
    unsigned long status;
    if (ptrace(PTRACE_GETEVENTMSG, trace->pid, NULL, &status) != 0 || !WIFEXITED((int)status)) {
        return false;
    }
    trace->exit_seen = true;
    int code = WEXITSTATUS((int)status);
    printf("P114_PE_EXIT pid=%d image=%s code=%d syscalls=%u sockets=%u spawns=%u\n", trace->pid,
        trace->wsl_init ? "wsl-init" : trace->executions > 0 ? "other" : "probe", code, trace->handler_syscalls,
        trace->sockets, trace->spawns);
    if (trace->executions == 0) {
        return code == 128 + ENOEXEC || code == 128 + ENOENT;
    }
    return trace->executions == 1 && trace->wsl_init && code == 1
        && trace->handler_syscalls > 0 && trace->sockets == 0 && trace->spawns == 0;
}

int main(int argc, char **argv)
{
    struct stat known_init;
    if (argc != 4 || getuid() != 0 || stat("/init", &known_init) != 0) {
        return 1;
    }
    const char *release_path;
    if (strcmp(argv[3], "offline") == 0) {
        release_path = "rootfs/interop-offline.release";
    } else if (strcmp(argv[3], "online") == 0) {
        release_path = "rootfs/interop-online.release";
    } else {
        return 1;
    }
    struct tracee traces[2] = {{.socket_family = -1}, {.socket_family = -1}};
    alarm(15);
    setvbuf(stdout, NULL, _IOLBF, 0);
    for (size_t i = 0; i < 2; ++i) {
        char *end;
        long requested = strtol(argv[i + 1], &end, 10);
        if (*end != '\0' || requested <= 1 || requested > 4194304 || requested == traces[0].pid) {
            return 1;
        }
        traces[i].pid = (pid_t)requested;
        if (!attach(traces[i].pid)) {
            perror("P114 fixture trace setup");
            return 1;
        }
    }
    int release = open(release_path, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC, 0444);
    if (release < 0 || close(release) != 0) {
        return 1;
    }

    for (unsigned int remaining = 2; remaining > 0;) {
        int status;
        pid_t pid = wait_for(-1, &status);
        struct tracee *trace = pid == traces[0].pid ? &traces[0] : pid == traces[1].pid ? &traces[1] : NULL;
        if (trace == NULL) {
            return 1;
        }
        if (WIFEXITED(status) && trace->exit_seen) {
            --remaining;
            continue;
        }
        if (!WIFSTOPPED(status)) {
            return 1;
        }
        int deliver = 0;
        bool recorded;
        switch (status >> 16) {
        case PTRACE_EVENT_EXEC:
            recorded = record_exec(trace, &known_init);
            break;
        case PTRACE_EVENT_EXIT:
            recorded = record_exit(trace);
            break;
        case 0:
            recorded = WSTOPSIG(status) != (SIGTRAP | 0x80) || record_syscall(trace);
            deliver = WSTOPSIG(status) == (SIGTRAP | 0x80) ? 0 : WSTOPSIG(status);
            break;
        default:
            recorded = false;
        }
        if (!recorded || !continue_syscalls(pid, deliver)) {
            perror("P114 fixture trace event");
            return 1;
        }
    }
    return 0;
}
