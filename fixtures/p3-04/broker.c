#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <inttypes.h>
#include <limits.h>
#include <poll.h>
#include <sched.h>
#include <signal.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mount.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <termios.h>
#include <unistd.h>

enum { Input = 1, Resize, Ready, Output, Exit, BrokerReady, Limit = 4096 };

static bool read_all(int fd, void *target, size_t length)
{
    unsigned char *bytes = target;
    while (length != 0) {
        ssize_t count = read(fd, bytes, length);
        if (count < 0 && errno == EINTR) continue;
        if (count <= 0) return false;
        bytes += count;
        length -= (size_t)count;
    }
    return true;
}

static bool write_all(int fd, const void *source, size_t length)
{
    const unsigned char *bytes = source;
    while (length != 0) {
        ssize_t count = write(fd, bytes, length);
        if (count < 0 && errno == EINTR) continue;
        if (count <= 0) return false;
        bytes += count;
        length -= (size_t)count;
    }
    return true;
}

static bool send_frame(unsigned char type, const void *data, size_t size)
{
    const unsigned char header[] = {type, (unsigned char)size, (unsigned char)(size >> 8)};
    return write_all(STDOUT_FILENO, header, sizeof(header)) && write_all(STDOUT_FILENO, data, size);
}

static unsigned int u16(const unsigned char *source)
{
    return source[0] | ((unsigned int)source[1] << 8);
}

static bool write_input(int fd, const unsigned char *input, size_t length)
{
    while (length != 0) {
        ssize_t count = write(fd, input, length);
        if (count < 0 && errno == EINTR) continue;
        if (count < 0 && errno == EAGAIN) {
            struct pollfd watched[] = {{fd, POLLOUT, 0}, {STDIN_FILENO, 0, 0}};
            if (poll(watched, 2, 1000) <= 0 || !(watched[0].revents & POLLOUT) || watched[1].revents) return false;
            continue;
        }
        if (count <= 0) return false;
        input += count;
        length -= (size_t)count;
    }
    return true;
}

static bool receive_frame(int master, bool first)
{
    unsigned char header[3], bytes[Limit];
    if (!read_all(STDIN_FILENO, header, sizeof(header))) return false;
    unsigned int length = u16(header + 1);
    if (header[0] == Resize && length == 4 && read_all(STDIN_FILENO, bytes, length)) {
        unsigned int cols = u16(bytes), rows = u16(bytes + 2);
        if (cols == 0 || rows == 0) return false;
        struct winsize size = {.ws_col = (unsigned short)cols, .ws_row = (unsigned short)rows};
        return ioctl(master, TIOCSWINSZ, &size) == 0;
    }
    return !first && header[0] == Input && length > 0 && length <= Limit
        && read_all(STDIN_FILENO, bytes, length) && write_input(master, bytes, length);
}

static bool safe_stream(int fd, int direction)
{
    struct stat info;
    int mode = fcntl(fd, F_GETFL);
    return mode >= 0 && (mode & O_ACCMODE) == direction && fstat(fd, &info) == 0 && S_ISFIFO(info.st_mode);
}

static bool bind_scope(const char *group, const char *source, const char *identity)
{
    struct stat before, after, net;
    char pinned[72];
    if (unshare(CLONE_NEWNS) != 0 || mount(NULL, "/", NULL, MS_REC | MS_PRIVATE, NULL) != 0 ||
        mount(source, "network", NULL, MS_BIND, NULL) != 0 || stat("network", &net) != 0) {
        return false;
    }
    snprintf(pinned, sizeof(pinned), "%ju:%ju", (uintmax_t)net.st_dev, (uintmax_t)net.st_ino);
    return strcmp(pinned, identity) == 0 && stat(group, &before) == 0 &&
        mount(group, "/sys/fs/cgroup", NULL, MS_BIND, NULL) == 0 && stat("/sys/fs/cgroup", &after) == 0 &&
        before.st_ino == after.st_ino && before.st_dev == after.st_dev &&
        mount("devpts", "pts", "devpts", MS_NOSUID | MS_NOEXEC,
              "newinstance,ptmxmode=0600,mode=0600,uid=20001,gid=20001") == 0;
}

static int open_slave(int master)
{
    unsigned int number;
    int unlocked = 0;
    if (ioctl(master, TIOCGPTN, &number) != 0 || number != 0 || ioctl(master, TIOCSPTLCK, &unlocked) != 0) {
        return -1;
    }
    int slave = open("pts/0", O_RDWR | O_NOCTTY | O_CLOEXEC | O_NOFOLLOW);
    struct termios attr;
    if (slave < 0 || fchown(slave, 20001, 20001) != 0 || fchmod(slave, 0600) != 0 ||
        tcgetattr(slave, &attr) != 0) {
        if (slave >= 0) close(slave);
        return -1;
    }
    attr.c_lflag |= ISIG | ICANON | ECHO;
    attr.c_iflag |= ICRNL | IUTF8;
    attr.c_oflag |= OPOST | ONLCR;
    attr.c_cc[VINTR] = 3;
    if (tcsetattr(slave, TCSANOW, &attr) != 0) {
        close(slave);
        return -1;
    }
    return slave;
}

static pid_t start_runc(char *runc, char *directory, char *state, char *ticket, int slave, int ready)
{
    pid_t child = fork();
    if (child != 0) return child;

    int tty_fd = fcntl(slave, F_DUPFD_CLOEXEC, 10);
    int ready_fd = fcntl(ready, F_DUPFD_CLOEXEC, 10);
    int null_fd = open("/dev/null", O_RDONLY | O_CLOEXEC);
    signal(SIGPIPE, SIG_DFL);
    if (tty_fd < 0 || ready_fd < 0 || null_fd < 0 || dup2(null_fd, 0) != 0 || dup2(2, 1) != 1 ||
        dup2(tty_fd, 3) != 3 || dup2(ready_fd, 4) != 4) {
        _exit(121);
    }
    char *args[] = {runc, "--root", state, "run", "--preserve-fds", "2", "--bundle", directory, ticket, NULL};
    execv(runc, args);
    _exit(122);
}

static bool verified_gate(int report)
{
    struct pollfd watched[] = {{report, POLLIN, 0}, {STDIN_FILENO, 0, 0}};
    int count = poll(watched, 2, 12000);
    unsigned char ready;
    return count > 0 && !watched[1].revents && (watched[0].revents & POLLIN) &&
        read_all(report, &ready, 1) && ready == 'R';
}

static int exit_code(int status)
{
    if (WIFEXITED(status)) return WEXITSTATUS(status);
    return WIFSIGNALED(status) ? 128 + WTERMSIG(status) : 125;
}

static int relay(int master, pid_t *child)
{
    bool pty_open = true;
    int result = -1;
    for (;;) {
        struct pollfd watched[] = {{STDIN_FILENO, POLLIN, 0}, {pty_open ? master : -1, POLLIN, 0}};
        int events = poll(watched, 2, 100);
        if (events < 0 && errno != EINTR) return -1;
        if (watched[0].revents && !receive_frame(master, false)) return -1;
        if (watched[1].revents) {
            unsigned char output[Limit];
            ssize_t count = read(master, output, sizeof(output));
            if (count > 0) {
                if (!send_frame(Output, output, (size_t)count)) return -1;
            } else if (count == 0 || errno == EIO) {
                pty_open = false;
            } else if (errno != EINTR && errno != EAGAIN) {
                return -1;
            }
        }
        if (*child > 0) {
            int status;
            pid_t ended = waitpid(*child, &status, WNOHANG);
            if (ended == *child) {
                *child = 0;
                result = exit_code(status);
            } else if (ended < 0 && errno != EINTR) {
                return -1;
            }
        }
        if (*child == 0 && !pty_open) return result;
    }
}

static void reap(pid_t child)
{
    while (waitpid(child, NULL, 0) < 0 && errno == EINTR) { }
}

static bool retire_scope(char *runc, char *state, char *ticket, pid_t child)
{
    if (child > 0) {
        kill(child, SIGKILL);
        reap(child);
    }
    char group[96], kill_path[120];
    snprintf(group, sizeof(group), "/sys/fs/cgroup/terminal-%s", ticket);
    snprintf(kill_path, sizeof(kill_path), "%s/cgroup.kill", group);
    int fd = open(kill_path, O_WRONLY | O_CLOEXEC | O_NOFOLLOW);
    if (fd >= 0) {
        bool killed = write_all(fd, "1", 1);
        close(fd);
        if (!killed) return false;
    } else if (errno != ENOENT) {
        return false;
    }
    if (access(group, F_OK) != 0 && errno == ENOENT) return true;

    pid_t deletion = fork();
    if (deletion == 0) {
        if (dup2(2, 1) != 1) _exit(123);
        char *args[] = {runc, "--root", state, "delete", "--force", ticket, NULL};
        execv(runc, args);
        _exit(124);
    }
    if (deletion < 0) return false;
    reap(deletion);
    return access(group, F_OK) != 0 && errno == ENOENT;
}

int main(int argc, char **argv)
{
    signal(SIGPIPE, SIG_IGN);
    if (argc != 7 || geteuid() != 0 || !safe_stream(0, O_RDONLY) || !safe_stream(1, O_WRONLY) ||
        !bind_scope(argv[2], argv[4], argv[5])) {
        perror("terminal scope");
        return 1;
    }
    char state[PATH_MAX];
    if (snprintf(state, sizeof(state), "%s/state", argv[3]) >= (int)sizeof(state)) return 1;
    int master = open("pts/ptmx", O_RDWR | O_NOCTTY | O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK);
    int slave = master < 0 ? -1 : open_slave(master);
    int report[2];
    if (slave < 0 || pipe2(report, O_CLOEXEC) != 0) {
        perror("terminal private PTY");
        return 1;
    }
    if (!send_frame(BrokerReady, NULL, 0) || !receive_frame(master, true)) {
        fprintf(stderr, "The terminal broker did not receive its initial size.\n");
        return 1;
    }

    pid_t child = start_runc(argv[1], argv[3], state, argv[6], slave, report[1]);
    close(slave);
    close(report[1]);
    bool verified = child > 0 && verified_gate(report[0]);
    close(report[0]);
    int result = -1;
    if (!verified) fprintf(stderr, "The terminal gate did not verify the slave and workload.\n");
    if (verified && send_frame(Ready, NULL, 0)) {
        fprintf(stderr, "P304_GUARD private-pty=verified identity=20001 capabilities=0 no-new-privs=1 seccomp=2\n");
        result = relay(master, &child);
    }
    close(master);
    if (!retire_scope(argv[1], state, argv[6], child)) return 1;
    if (result >= 0) {
        unsigned char status = (unsigned char)result;
        return send_frame(Exit, &status, 1) ? 0 : 1;
    }
    return verified ? 0 : 1;
}
