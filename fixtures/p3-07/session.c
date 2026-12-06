#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <signal.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/prctl.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

#include "../p3-08/login-url.h"

#define RFB_SOCKET "/tmp/rfb.sock"
#define SCREEN_WIDTH 1024
#define SCREEN_HEIGHT 720

static char *const video[] = {"/usr/bin/Xvnc", ":57", "-geometry", "1024x720", "-depth", "24",
    "-nolisten", "tcp", "-nolisten", "local", "-rfbport", "-1", "-rfbunixpath", RFB_SOCKET,
    "-rfbunixmode", "0600", "-SecurityTypes", "None", "-noclipboard", "-AcceptCutText=0", "-SendCutText=0",
    "-SendPrimary=0", "-SetPrimary=0", "-AllowOverride", "", "-FrameRate", "12",
    "-AcceptSetDesktopSize=0", "-AlwaysShared", "-noreset", "-extension", "GLX", "-fp", "built-ins", NULL};
static char *const firefox[] = {"/usr/lib/firefox/firefox", "--no-remote", "--new-instance", "--profile", "/profile/firefox",
    "--width", "1024", "--height", "720", "file:///tmp/start.html", NULL};
static char *const place[] = {"/usr/bin/xdotool", "search", "--onlyvisible", "--class", "firefox",
    "windowmove", "%1", "0", "0", "windowsize", "%1", "1024", "720", "windowfocus", "%1", NULL};
static char *const quit[] = {"/usr/bin/xdotool", "search", "--onlyvisible", "--class", "firefox",
    "windowfocus", "%1", "key", "--clearmodifiers", "ctrl+q", NULL};

static void tick(void)
{
    const struct timespec delay = {.tv_nsec = 100000000};
    nanosleep(&delay, NULL);
}

static pid_t start(char *const argv[])
{
    pid_t child = fork();
    if (child != 0) return child;
    int null = open("/dev/null", O_RDWR | O_CLOEXEC);
    if (null < 0 || dup2(null, 0) < 0 || dup2(null, 1) < 0 || dup2(null, 2) < 0
        || syscall(SYS_close_range, 3U, ~0U, 0U) != 0) _exit(126);
    signal(SIGPIPE, SIG_DFL);
    execv(argv[0], argv);
    _exit(127);
}

static bool exited(pid_t child, int *status)
{
    return waitpid(child, status, WNOHANG) == child;
}

static int connect_display(pid_t video_process)
{
    const struct sockaddr_un local = {.sun_family = AF_UNIX, .sun_path = RFB_SOCKET};
    struct stat info;
    if (lstat(RFB_SOCKET, &info) != 0 || !S_ISSOCK(info.st_mode) || info.st_uid != 20001
        || (info.st_mode & 0777) != 0600) return -1;
    int fd = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    struct ucred peer;
    socklen_t size = sizeof(peer);
    if (fd >= 0 && (connect(fd, (const struct sockaddr *)&local, sizeof(local)) != 0
        || getsockopt(fd, SOL_SOCKET, SO_PEERCRED, &peer, &size) != 0
        || size != sizeof(peer) || peer.pid != video_process || peer.uid != 20001 || peer.gid != 20001)) {
        close(fd);
        fd = -1;
    }
    return fd;
}

static bool read_bytes(int fd, void *data, size_t remaining)
{
    unsigned char *next = data;
    while (remaining > 0) {
        ssize_t n = read(fd, next, remaining);
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) return false;
        next += n;
        remaining -= (size_t)n;
    }
    return true;
}

static bool write_bytes(int fd, const void *data, size_t remaining)
{
    const unsigned char *next = data;
    while (remaining > 0) {
        ssize_t n = write(fd, next, remaining);
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) return false;
        next += n;
        remaining -= (size_t)n;
    }
    return true;
}

static unsigned int u16(const unsigned char *bytes)
{
    return ((unsigned int)bytes[0] << 8) | bytes[1];
}

static bool handle_client_message(int socket, unsigned int *step)
{
    static const unsigned char setup[][20] = {
        "RFB 003.008\n", {1}, {0},
        {0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0},
        {2, 0, 0, 1, 0, 0, 0, 0}
    };
    const size_t lengths[] = {12, 1, 1, 20, 8};
    unsigned char packet[20];
    if (*step < sizeof(lengths) / sizeof(lengths[0])) {
        size_t length = lengths[*step];
        if (!read_bytes(0, packet, length) || memcmp(packet, setup[*step], length) != 0) return false;
        ++*step;
        return write_bytes(socket, packet, length);
    }
    if (!read_bytes(0, packet, 1)) return false;
    switch (packet[0]) {
        case 3:
            return read_bytes(0, packet + 1, 9) && packet[1] <= 1
                && u16(packet + 2) == 0 && u16(packet + 4) == 0
                && u16(packet + 6) == SCREEN_WIDTH && u16(packet + 8) == SCREEN_HEIGHT
                && write_bytes(socket, packet, 10);
        case 4:
            return read_bytes(0, packet + 1, 7) && packet[1] <= 1 && packet[2] == 0 && packet[3] == 0
                && write_bytes(socket, packet, 8);
        case 5:
            return read_bytes(0, packet + 1, 5) && packet[1] < 32 && u16(packet + 2) < SCREEN_WIDTH
                && u16(packet + 4) < SCREEN_HEIGHT && write_bytes(socket, packet, 6);
        default:
            return false;
    }
}

static void finish(pid_t child);

static bool run_keys(char *const args[])
{
    pid_t input = start(args);
    if (input <= 0) return false;
    int status;
    return waitpid(input, &status, 0) == input && WIFEXITED(status) && WEXITSTATUS(status) == 0;
}

static pid_t open_authorization(char *url)
{
    pid_t child = fork();
    if (child != 0) return child;
    // Keep the display and WSL stdio out of the input helpers. Their arguments stay inside this Linux scope.
    char *const focus[] = {"/usr/bin/xdotool", "key", "--clearmodifiers", "ctrl+t", "ctrl+l", NULL};
    char *const type[] = {"/usr/bin/xdotool", "type", "--clearmodifiers", "--delay", "5", url, NULL};
    char *const enter[] = {"/usr/bin/xdotool", "key", "--clearmodifiers", "Return", NULL};
    if (!run_keys(focus)) _exit(1);
    tick();
    _exit(run_keys(type) && run_keys(enter) ? 0 : 1);
}

static void read_authorization(int fd, pid_t *helper, char *line, size_t *used, bool fixture)
{
    char input[LoginUrlMax + 1];
    ssize_t count = read(fd, input, sizeof(input));
    for (ssize_t i = 0; i < count; ++i) {
        if (input[i] == '\n') {
            if (*helper <= 0 && *used > 0 && *used <= LoginUrlMax) {
                line[*used] = '\0';
                if (login_url(line, fixture)) *helper = open_authorization(line);
            }
            *used = 0;
        } else if (*used < LoginUrlMax + 1) {
            if (input[i] == '\0') *used = LoginUrlMax + 1;
            else line[(*used)++] = input[i];
        }
    }
}

static void show(int socket, pid_t browser, bool *browser_exited, int *status)
{
    unsigned int step = 0;
    char pixels[16384];
    int approval = open(LOGIN_PIPE, O_RDWR | O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC);
    struct stat info;
    if (approval >= 0 && (fstat(approval, &info) != 0 || !S_ISFIFO(info.st_mode) || info.st_uid != 20001
        || (info.st_mode & 0777) != 0600)) {
        close(approval);
        approval = -1;
    }
    char line[LoginUrlMax + 1];
    size_t used = 0;
    pid_t helper = -1;
    bool fixture = getenv("CCCAGE_CLAUDE_FIXTURE") != NULL;
    for (;;) {
        if (exited(browser, status)) {
            *browser_exited = true;
            break;
        }
        int opened;
        if (helper > 0 && exited(helper, &opened)) {
            if (WIFEXITED(opened) && WEXITSTATUS(opened) == 0) dprintf(2, "P308_BROWSER_HANDOFF\n");
            helper = -1;
        }
        struct pollfd inputs[] = {{0, POLLIN, 0}, {socket, POLLIN, 0}, {approval, POLLIN, 0}};
        int ready = poll(inputs, 3, 200);
        if (ready < 0 && errno == EINTR) continue;
        if (ready < 0) break;
        if (inputs[0].revents && !handle_client_message(socket, &step)) break;
        if (inputs[1].revents) {
            ssize_t n = read(socket, pixels, sizeof(pixels));
            if (n <= 0 || !write_bytes(1, pixels, (size_t)n)) break;
        }
        if (inputs[2].revents & POLLIN) read_authorization(approval, &helper, line, &used, fixture);
    }
    finish(helper);
    if (approval >= 0) close(approval);
}

static void finish(pid_t child)
{
    if (child <= 0) return;
    kill(child, SIGTERM);
    for (unsigned int attempt = 0; attempt < 10; ++attempt) {
        if (waitpid(child, NULL, WNOHANG) != 0) return;
        tick();
    }
    kill(child, SIGKILL);
    while (waitpid(child, NULL, 0) < 0 && errno == EINTR) { }
}

static bool place_window(void)
{
    pid_t helper = start(place);
    if (helper <= 0) return false;
    for (unsigned int attempt = 0; attempt < 5; ++attempt) {
        int status;
        if (exited(helper, &status)) return WIFEXITED(status) && WEXITSTATUS(status) == 0;
        tick();
    }
    finish(helper);
    return false;
}

int main(int argc, char **argv)
{
    if (argc != 4 || getpid() != 1 || getuid() != 20001 || prctl(PR_SET_DUMPABLE, 0, 0, 0, 0) != 0
        || signal(SIGPIPE, SIG_IGN) == SIG_ERR) { dprintf(2, "P307 session identity failed\n"); return 1; }
    umask(0077);
    if (mkdir("/tmp/runtime", 0700) != 0) { dprintf(2, "P307 session scratch errno=%d\n", errno); return 1; }
    int page = open("/tmp/start.html", O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0400);
    const char welcome[] = "<!doctype html><meta charset=utf-8><title>CCCageWSL</title>";
    if (page < 0 || !write_bytes(page, welcome, sizeof(welcome) - 1) || close(page) != 0) return 1;
    if (mkdir("/profile/firefox", 0700) != 0 && errno != EEXIST) { dprintf(2, "P307 session profile errno=%d\n", errno); return 1; }
    struct stat profile;
    if (lstat("/profile/firefox", &profile) != 0 || !S_ISDIR(profile.st_mode) || profile.st_uid != 20001
        || (profile.st_mode & 0777) != 0700) { dprintf(2, "P307 session profile did not verify\n"); return 1; }

    pid_t display = start(video);
    int socket = -1, status = 0;
    if (display <= 0) { dprintf(2, "P307 session display process did not start errno=%d\n", errno); return 1; }
    for (unsigned int attempt = 0; attempt < 80 && socket < 0; ++attempt) {
        if (exited(display, &status)) { dprintf(2, "P307 display exit status=%d\n", status); return 1; }
        socket = connect_display(display);
        if (socket < 0) tick();
    }
    if (socket < 0) { dprintf(2, "P307 RFB socket did not verify errno=%d\n", errno); finish(display); return 1; }

    pid_t browser = start(firefox);
    bool browser_exited = false;
    if (browser > 0) {
        bool visible = false;
        for (unsigned int attempt = 0; attempt < 100; ++attempt) {
            if (exited(browser, &status)) { browser_exited = true; break; }
            if (place_window()) { visible = true; break; }
        }
        if (visible && dprintf(1, "P307 %s %s %s\n", argv[1], argv[2], argv[3]) > 0) {
            show(socket, browser, &browser_exited, &status);
        }
        if (!browser_exited) {
            pid_t helper = start(quit);
            int closed;
            for (unsigned int attempt = 0; attempt < 50; ++attempt) {
                if (exited(browser, &status)) { browser_exited = true; break; }
                if (helper > 0 && exited(helper, &closed)) {
                    helper = -1;
                }
                tick();
            }
            finish(helper);
        }
        if (!browser_exited) finish(browser);
    }
    close(socket);
    finish(display);
    bool clean = browser_exited && WIFEXITED(status) && WEXITSTATUS(status) == 0;
    dprintf(2, "P307_BROWSER_EXIT graceful=%d\n", clean ? 1 : 0);
    return clean ? 0 : 1;
}
