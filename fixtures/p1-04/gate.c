#define _GNU_SOURCE
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <inttypes.h>
#include <sched.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/prctl.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/sysmacros.h>
#include <unistd.h>

static bool private_namespaces(char **baseline, bool reject)
{
    const char *names[] = {"net", "mnt", "pid", "ipc"};
    for (size_t i = 0; i < sizeof(names) / sizeof(names[0]); ++i) {
        char path[32], actual[64];
        snprintf(path, sizeof(path), "/proc/self/ns/%s", names[i]);
        ssize_t length = readlink(path, actual, sizeof(actual) - 1);
        if (length <= 0 || (size_t)length == sizeof(actual) - 1) {
            dprintf(1, "Namespace read %s failed, errno=%d\n", names[i], errno);
            return false;
        }
        actual[length] = '\0';
        size_t prefix = strlen(names[i]);
        const char *outside = i == 0 && reject ? actual : baseline[i];
        if (strncmp(outside, names[i], prefix) != 0 || outside[prefix] != ':'
            || strcmp(actual, outside) == 0) {
            dprintf(1, "Namespace %s assertion failed, current=%s baseline=%s\n", names[i], actual, outside);
            return false;
        }
    }
    return getpid() == 1;
}

static bool only_loopback(void)
{
    FILE *devices = fopen("/proc/self/net/dev", "r");
    if (devices == NULL) {
        dprintf(1, "Network interface inventory unavailable, errno=%d\n", errno);
        return false;
    }
    char line[512];
    bool ok = fgets(line, sizeof(line), devices) != NULL && fgets(line, sizeof(line), devices) != NULL;
    unsigned int count = 0;
    while (ok && fgets(line, sizeof(line), devices) != NULL) {
        char interface[32];
        ok = sscanf(line, " %31[^:]:", interface) == 1 && strcmp(interface, "lo") == 0;
        ++count;
    }
    if (ferror(devices)) {
        dprintf(1, "Network interface inventory read failed, errno=%d\n", errno);
    }
    ok = ok && !ferror(devices) && count == 1;
    fclose(devices);
    return ok;
}

static bool routes_are_local(const char *path, bool ipv6)
{
    FILE *routes = fopen(path, "r");
    if (routes == NULL) {
        dprintf(1, "Route table %s unavailable, errno=%d\n", path, errno);
        return false;
    }
    char line[512];
    bool ok = ipv6 || fgets(line, sizeof(line), routes) != NULL;
    while (ok && fgets(line, sizeof(line), routes) != NULL) {
        char interface[32];
        int parsed = ipv6
            ? sscanf(line, "%*s %*s %*s %*s %*s %*s %*s %*s %*s %31s", interface)
            : sscanf(line, "%31s", interface);
        ok = parsed == 1 && strcmp(interface, "lo") == 0;
        if (!ok) {
            dprintf(1, "Non-loopback route in %s: %s", path, line);
        }
    }
    ok = ok && !ferror(routes);
    fclose(routes);
    return ok;
}

static bool restricted_identity(uid_t expected)
{
    uid_t real_user, effective_user, saved_user;
    gid_t real_group, effective_group, saved_group;
    if (getresuid(&real_user, &effective_user, &saved_user) != 0
        || getresgid(&real_group, &effective_group, &saved_group) != 0
        || real_user != expected || effective_user != expected || saved_user != expected
        || real_group != 20001 || effective_group != 20001 || saved_group != 20001 || getgroups(0, NULL) != 0
        || prctl(PR_GET_NO_NEW_PRIVS, 0L, 0L, 0L, 0L) != 1
        || prctl(PR_GET_SECCOMP, 0L, 0L, 0L, 0L) != 2) {
        return false;
    }
    FILE *status = fopen("/proc/self/status", "r");
    if (status == NULL) {
        return false;
    }
    char line[512];
    const char *fields[] = {"CapInh:", "CapPrm:", "CapEff:", "CapBnd:", "CapAmb:"};
    unsigned int seen = 0;
    bool ok = true;
    while (ok && fgets(line, sizeof(line), status) != NULL) {
        for (size_t i = 0; i < sizeof(fields) / sizeof(fields[0]); ++i) {
            size_t length = strlen(fields[i]);
            if (strncmp(line, fields[i], length) == 0) {
                char value[32];
                ok = sscanf(line + length, "%31s", value) == 1 && strcmp(value, "0000000000000000") == 0;
                seen |= 1U << i;
                break;
            }
        }
    }
    ok = ok && !ferror(status) && seen == 31;
    fclose(status);
    return ok;
}

static bool null_descriptor(int fd)
{
    struct stat info = {0};
    int flags = fcntl(fd, F_GETFL);
    int result = fstat(fd, &info);
    int access = flags & O_ACCMODE;
    bool ok = flags >= 0 && (access == O_RDONLY || access == O_RDWR) && result == 0
        && S_ISCHR(info.st_mode) && major(info.st_rdev) == 1 && minor(info.st_rdev) == 3;
    if (!ok && fd == 0) {
        dprintf(1, "Input flags=%d stat=%d errno=%d type=%o device=%u:%u\n", flags, result, errno,
            (unsigned int)(info.st_mode & S_IFMT), major(info.st_rdev), minor(info.st_rdev));
    }
    return ok;
}

static bool marked_output(const char *expected)
{
    struct stat output, error;
    int flags = fcntl(1, F_GETFL);
    int error_flags = fcntl(2, F_GETFL);
    bool ok = flags >= 0 && error_flags >= 0 && (flags & O_ACCMODE) == O_WRONLY
        && (error_flags & O_ACCMODE) == O_WRONLY && fstat(1, &output) == 0 && fstat(2, &error) == 0
        && S_ISREG(output.st_mode) && output.st_uid == 20001 && (output.st_mode & 0777) == 0200
        && output.st_dev == error.st_dev && output.st_ino == error.st_ino;
    if (!ok) {
        struct stat log;
        if (fstat(1, &log) == 0) {
            dprintf(1, "Guard log check failed: uid=%u mode=%o output=%d error=%d\n",
                log.st_uid, (unsigned int)(log.st_mode & 0777), flags, error_flags);
        }
        return false;
    }
    char actual[64];
    snprintf(actual, sizeof(actual), "%ju:%ju", (uintmax_t)output.st_dev, (uintmax_t)output.st_ino);
    return strcmp(actual, expected) == 0;
}

static bool expected_descriptors(int report, int terminal)
{
    DIR *directory = opendir("/proc/self/fd");
    if (directory == NULL) {
        return false;
    }
    bool ok = true;
    for (;;) {
        errno = 0;
        struct dirent *entry = readdir(directory);
        if (entry == NULL) {
            ok = errno == 0;
            break;
        }
        if (strcmp(entry->d_name, ".") == 0 || strcmp(entry->d_name, "..") == 0) {
            continue;
        }
        char *end;
        long fd = strtol(entry->d_name, &end, 10);
        if (end == entry->d_name || *end != '\0' || fd < 0
            || (fd > 2 && fd != dirfd(directory) && fd != report && fd != terminal)) {
            dprintf(report >= 0 ? report : 1, "Unexpected descriptor: %s\n", entry->d_name);
            ok = false;
            break;
        }
    }
    closedir(directory);
    return ok;
}

static bool directory_is(const char *path, uid_t owner, mode_t mode, const char *inode)
{
    struct stat info;
    if (lstat(path, &info) != 0 || !S_ISDIR(info.st_mode) || info.st_uid != owner || info.st_gid != owner
        || (info.st_mode & 0777) != mode) return false;
    if (inode == NULL) return true;
    char actual[64];
    snprintf(actual, sizeof(actual), "%ju:%ju", (uintmax_t)info.st_dev, (uintmax_t)info.st_ino);
    return strcmp(actual, inode) == 0;
}

static bool login_fifo(void)
{
    struct stat fifo;
    return directory_is("/claude-login", 0, 0755, NULL) && lstat("/claude-login/authorize", &fifo) == 0
        && S_ISFIFO(fifo.st_mode) && fifo.st_uid == 20001 && fifo.st_gid == 20001 && fifo.st_nlink == 1
        && (fifo.st_mode & 0777) == 0600;
}

static bool expected_mounts(const char *project_inode, bool sharing, bool workflow, bool terminal, bool browser,
                            bool claude, const char *claude_inode)
{
    FILE *mounts = fopen("/proc/self/mountinfo", "r");
    if (mounts == NULL) {
        return false;
    }
    char line[2048];
    unsigned int seen = 0;
    bool ok = true;
    while (ok && fgets(line, sizeof(line), mounts) != NULL) {
        char destination[128], options[128];
        if (strchr(line, '\n') == NULL || strstr(line, " shared:") != NULL
            || sscanf(line, "%*s %*s %*s %*s %127s %127s", destination, options) != 2) {
            ok = false;
        } else if (strcmp(destination, "/") == 0 && strncmp(options, "ro", 2) == 0) {
            seen |= 1;
        } else if (strcmp(destination, "/proc") == 0 && strncmp(options, "ro", 2) == 0
                   && strstr(line, " - proc ") != NULL) {
            seen |= 2;
        } else if (strcmp(destination, "/dev") == 0 && strstr(line, " - tmpfs ") != NULL) {
            seen |= 4;
        } else if (project_inode != NULL && strcmp(destination, browser ? "/profile" : "/project") == 0
                   && (seen & 8) == 0 && strncmp(options, "rw,", 3) == 0
                   && strstr(options, ",nosuid") != NULL && strstr(options, ",nodev") != NULL
                   && (!browser || strstr(options, ",noexec") != NULL)
                   && strstr(line, " - ext4 ") != NULL) {
            seen |= 8;
        } else if (sharing && strcmp(destination, "/share") == 0 && (seen & 16) == 0
                   && strncmp(options, "rw,", 3) == 0 && strstr(options, ",nosuid") != NULL
                   && strstr(options, ",nodev") != NULL && strstr(options, ",noexec") != NULL
                   && strstr(line, " - fuse.cccage-share ") != NULL) {
            seen |= 16;
        } else if (workflow && strcmp(destination, "/work") == 0 && (seen & 32) == 0
                   && strncmp(options, "rw,", 3) == 0 && strstr(options, ",nosuid") != NULL
                   && strstr(options, ",nodev") != NULL && strstr(options, ",noexec") != NULL
                   && strstr(line, " - tmpfs ") != NULL) {
            seen |= 32;
        } else if (terminal && strcmp(destination, "/dev/pts") == 0 && (seen & 64) == 0
                   && strstr(options, ",nosuid") != NULL && strstr(options, ",noexec") != NULL
                   && strstr(line, " - devpts ") != NULL) {
            seen |= 64;
        } else if (terminal && strcmp(destination, "/tmp") == 0 && (seen & 128) == 0
                   && strstr(options, ",nosuid") != NULL && strstr(options, ",nodev") != NULL
                   && strstr(options, ",noexec") != NULL && strstr(line, " - tmpfs ") != NULL) {
            seen |= 128;
        } else if (browser && (strcmp(destination, "/tmp") == 0 || strcmp(destination, "/dev/shm") == 0)
                   && strstr(options, ",nosuid") != NULL && strstr(options, ",nodev") != NULL
                   && strstr(options, ",noexec") != NULL && strstr(line, " - tmpfs ") != NULL) {
            seen |= strcmp(destination, "/tmp") == 0 ? 128 : 256;
        } else if (claude && strcmp(destination, "/claude-login") == 0 && (seen & 4096) == 0
                   && strncmp(options, "ro,", 3) == 0 && strstr(options, ",nosuid") != NULL
                   && strstr(options, ",nodev") != NULL && strstr(options, ",noexec") != NULL
                   && strstr(line, " - ext4 ") != NULL) {
            seen |= 4096;
        } else if (claude && terminal && strcmp(destination, "/claude-runtime") == 0 && (seen & 8192) == 0
                   && strncmp(options, "ro,", 3) == 0 && strstr(options, ",nosuid") != NULL
                   && strstr(options, ",nodev") != NULL && strstr(line, " - ext4 ") != NULL) {
            seen |= 8192;
        } else if (claude && terminal && strcmp(destination, "/claude") == 0 && (seen & 16384) == 0
                   && strncmp(options, "rw,", 3) == 0 && strstr(options, ",nosuid") != NULL
                   && strstr(options, ",nodev") != NULL && strstr(options, ",noexec") != NULL
                   && strstr(line, " - ext4 ") != NULL) {
            seen |= 16384;
        } else if (browser && strncmp(options, "ro,", 3) == 0 && strstr(options, ",nosuid") != NULL
                   && strstr(options, ",nodev") != NULL) {
            if (strcmp(destination, "/gate") == 0) seen |= 512;
            else if (strcmp(destination, "/browser-session") == 0) seen |= 1024;
            else if (strcmp(destination, "/usr/lib/firefox/distribution/policies.json") == 0) seen |= 2048;
            else ok = false;
        } else {
            ok = false;
        }
    }
    unsigned int expected = 7U | (project_inode == NULL ? 0U : 8U) | (sharing ? 16U : 0U) | (workflow ? 32U : 0U)
        | (terminal ? 192U : 0U) | (browser ? 3968U : 0U) | (claude ? 4096U : 0U)
        | (claude && terminal ? 24576U : 0U);
    ok = ok && !ferror(mounts) && seen == expected;
    fclose(mounts);
    if (ok && workflow) {
        struct stat work;
        ok = lstat("/work", &work) == 0 && S_ISDIR(work.st_mode) && work.st_uid == 20001
            && work.st_gid == 20001 && (work.st_mode & 0777) == 0700;
    }
    if (!ok || (claude && !login_fifo()) || (claude && terminal && (claude_inode == NULL
        || !directory_is("/claude", 20001, 0700, claude_inode) || !directory_is("/claude-runtime", 0, 0755, NULL)))) {
        return false;
    }
    return project_inode == NULL || directory_is(browser ? "/profile" : "/project", 20001, 0700, project_inode);
}

static bool expected_sockets(bool business, bool dns, bool directory, bool browser, bool local_pair)
{
    const int families[] = {AF_INET, AF_INET6, AF_UNIX, AF_VSOCK, AF_NETLINK, AF_PACKET};
    const int kinds[] = {SOCK_STREAM, SOCK_DGRAM};
    for (size_t i = 0; i < sizeof(families) / sizeof(families[0]); ++i) {
        for (size_t j = 0; j < sizeof(kinds) / sizeof(kinds[0]); ++j) {
            bool allowed = (business && i <= 1 && j == 0) || (dns && i == 0 && j == 1)
                || (directory && i == 0 && j == 0) || (browser && i == 2);
            int fd = socket(families[i], kinds[j] | SOCK_CLOEXEC, 0);
            if (fd >= 0) {
                close(fd);
                if (!allowed) {
                    return false;
                }
            } else if (allowed || errno != EPERM) {
                return false;
            }
        }
    }
    int pair[2];
    if (socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, pair) == 0) {
        close(pair[0]);
        close(pair[1]);
        return local_pair;
    }
    return !local_pair && errno == EPERM;
}

static bool private_resolver_port(unsigned int minimum)
{
    const char expected[] = "nameserver 127.0.0.1\noptions ndots:1 timeout:2 attempts:1\n";
    char observed[sizeof(expected)];
    struct stat info;
    int fd = open("/etc/resolv.conf", O_RDONLY | O_NOFOLLOW | O_CLOEXEC);
    if (fd < 0) {
        if (minimum > 53) dprintf(2, "P307 resolver file open error=%d\n", errno);
        return false;
    }
    bool valid = fstat(fd, &info) == 0 && S_ISREG(info.st_mode) && info.st_uid == 0 && (info.st_mode & 0777) == 0444
        && read(fd, observed, sizeof(observed)) == (ssize_t)sizeof(expected) - 1
        && memcmp(expected, observed, sizeof(expected) - 1) == 0;
    close(fd);
    if (!valid || lstat("/etc/hosts", &info) == 0 || errno != ENOENT) {
        if (minimum > 53) dprintf(2, "P307 resolver file verified=%d hosts-check errno=%d\n", valid, errno);
        return false;
    }
    // libc binds an ephemeral UDP port, but the relay's port must remain privileged.
    FILE *policy = fopen("/proc/sys/net/ipv4/ip_unprivileged_port_start", "r");
    unsigned int unprivileged;
    if (policy == NULL) {
        if (minimum > 53) dprintf(2, "P307 resolver port policy error=%d\n", errno);
        return false;
    }
    bool protected_port = fscanf(policy, "%u", &unprivileged) == 1 && unprivileged > minimum;
    fclose(policy);
    return protected_port;
}

static bool private_resolver(void)
{
    return private_resolver_port(53);
}

static bool host_channels_are_absent(void)
{
    const char *paths[] = {"/run", "/mnt", "/init", "/sys", "/dev/vsock", "/dev/net/tun", "/dev/dxg", "/dev/fuse"};
    struct stat info;
    for (size_t i = 0; i < sizeof(paths) / sizeof(paths[0]); ++i) {
        if (lstat(paths[i], &info) == 0 || errno != ENOENT) {
            return false;
        }
    }
    int terminal = open("/dev/tty", O_RDONLY | O_NOCTTY | O_CLOEXEC);
    if (terminal >= 0) {
        close(terminal);
        return false;
    }
    return errno == ENXIO || errno == ENODEV || errno == ENOENT || errno == EACCES || errno == EPERM;
}

static int refuse(const char *check)
{
    dprintf(1, "REFUSED %s\n", check);
    return 41;
}

static int start_terminal(const char *network, const char *storage, const char *inode, const char *claude_inode)
{
    char net[64];
    ssize_t length = readlink("/proc/self/ns/net", net, sizeof(net) - 1);
    struct stat slave, assigned, report, scratch, master;
    if (length <= 0 || (size_t)length == sizeof(net) - 1) {
        return refuse("terminal-network");
    }
    net[length] = '\0';
    bool linux_project = strcmp(storage, "Linux") == 0;
    bool windows_share = strcmp(storage, "Windows") == 0;
    if ((!linux_project && !windows_share && strcmp(storage, "None") != 0)
        || (linux_project ? strcmp(inode, "-") == 0 : strcmp(inode, "-") != 0)) {
        return refuse("terminal-project");
    }
    if (strcmp(net, network) != 0 || !expected_mounts(linux_project ? inode : NULL, windows_share, false, true, false,
            claude_inode != NULL, claude_inode) ||
        !host_channels_are_absent() || !expected_sockets(true, true, false, false, claude_inode != NULL) || !private_resolver() ||
        stat("/tmp", &scratch) != 0 || !S_ISDIR(scratch.st_mode) || scratch.st_uid != 20001 ||
        scratch.st_gid != 20001 || (scratch.st_mode & 0777) != 0700 ||
        lstat("/dev/pts/ptmx", &master) != 0 || !S_ISCHR(master.st_mode) || master.st_uid != 0 ||
        (master.st_mode & 0777) != 0600) {
        return refuse("terminal-boundary");
    }
    if (fstat(3, &slave) != 0 || !S_ISCHR(slave.st_mode) || slave.st_uid != 20001
        || slave.st_gid != 20001 || (slave.st_mode & 0777) != 0600 ||
        stat("/dev/pts/0", &assigned) != 0 || slave.st_dev != assigned.st_dev
        || slave.st_ino != assigned.st_ino || slave.st_rdev != assigned.st_rdev || !isatty(3)
        || (fcntl(3, F_GETFL) & O_ACCMODE) != O_RDWR ||
        fstat(4, &report) != 0 || !S_ISFIFO(report.st_mode)
        || (fcntl(4, F_GETFL) & O_ACCMODE) != O_WRONLY || !expected_descriptors(4, 3)) {
        return refuse("terminal-descriptors");
    }
    if (chdir(linux_project ? "/project" : windows_share ? "/share/files/main" : "/tmp") != 0) {
        return refuse("terminal-project");
    }
    // Reopen the already verified inode through the namespace-local devpts mount.
    int attached = open("/dev/pts/0", O_RDWR | O_NOCTTY | O_NOFOLLOW | O_CLOEXEC);
    if (attached < 0 || fstat(attached, &assigned) != 0 || slave.st_dev != assigned.st_dev
        || slave.st_ino != assigned.st_ino || slave.st_rdev != assigned.st_rdev
        || (getsid(0) != getpid() && setsid() == -1) || ioctl(attached, TIOCSCTTY, 0) != 0
        || dup2(attached, 0) != 0 || dup2(attached, 1) != 1 || dup2(attached, 2) != 2
        || close(attached) != 0 || close(3) != 0
        || !expected_descriptors(4, -1) || write(4, "R", 1) != 1 || close(4) != 0) {
        return refuse("terminal-attachment");
    }
    char *const shell[] = {"/bin/sh", "-i", NULL};
    char *const environment[] = {"PATH=/bin", "HOME=/tmp", "TERM=xterm-256color", "PS1=cccage$ ",
        "ALL_PROXY=socks5h://127.0.0.1:1080", "TERMINFO_DIRS=/claude-runtime/usr/share/terminfo:/claude-runtime/etc/terminfo", NULL};
    execve(shell[0], shell, environment);
    return 42;
}

static bool browser_pipe(int fd, int direction, struct stat *info)
{
    int flags = fcntl(fd, F_GETFL);
    return flags >= 0 && (flags & O_ACCMODE) == direction && !isatty(fd)
        && fstat(fd, info) == 0 && S_ISFIFO(info->st_mode);
}

static int start_browser(char *network, char *inode, char *resource, char *generation, char *ticket, bool claude)
{
    char net[64] = {0};
    ssize_t count = readlink("/proc/self/ns/net", net, sizeof(net) - 1);
    struct stat input, output, error;
    if (count <= 0 || strcmp(net, network) != 0) return refuse("browser-network");
    if (!expected_mounts(inode, false, false, false, true, claude, NULL)) {
        dprintf(2, "P307 browser mount check failed\n");
        return refuse("browser-mounts");
    }
    bool paths = host_channels_are_absent(), resolver = private_resolver_port(1080), sockets = expected_sockets(true, true, false, true, true);
    if (!paths || !resolver || !sockets) {
        dprintf(2, "P307 browser channel check failed paths=%d resolver=%d sockets=%d\n", paths, resolver, sockets);
        return refuse("browser-channels");
    }
    if (!expected_descriptors(-1, -1) || !browser_pipe(0, O_RDONLY, &input)
        || !browser_pipe(1, O_WRONLY, &output) || !browser_pipe(2, O_WRONLY, &error)
        || (input.st_dev == output.st_dev && input.st_ino == output.st_ino)
        || (error.st_dev == output.st_dev && error.st_ino == output.st_ino)
        || unshare(0) == 0 || errno != EPERM) {
        dprintf(2, "P307 browser descriptors or syscall check failed\n");
        return refuse("browser-descriptors");
    }
    char *const args[] = {"/browser-session", resource, generation, ticket, NULL};
    execv(args[0], args);
    return 42;
}

int main(int argc, char **argv)
{
    if (argc < 7 || !private_namespaces(argv + 1, strcmp(argv[5], "namespace") == 0)) {
        return refuse("namespace");
    }
    if (!only_loopback()) {
        dprintf(1, "The network interface inventory did not contain only loopback\n");
        return refuse("namespace");
    }
    if (!routes_are_local("/proc/self/net/route", false)
        || !routes_are_local("/proc/self/net/ipv6_route", true)) {
        return refuse("namespace");
    }
    if (!restricted_identity(strcmp(argv[5], "identity") == 0 ? 20002 : 20001)) {
        return refuse("identity");
    }
    if (strcmp(argv[5], "terminal") == 0) {
        return argc == 9 ? start_terminal(argv[7], argv[6], argv[8], NULL) : refuse("terminal-arguments");
    }
    if (strcmp(argv[5], "terminal-claude") == 0) {
        return argc == 10 ? start_terminal(argv[7], argv[6], argv[8], argv[9]) : refuse("terminal-arguments");
    }
    if (strcmp(argv[5], "browser") == 0 || strcmp(argv[5], "browser-claude") == 0) {
        return argc == 11 ? start_browser(argv[6], argv[7], argv[8], argv[9], argv[10], strcmp(argv[5], "browser") != 0)
            : refuse("browser-arguments");
    }
    if (!null_descriptor(0)) {
        dprintf(1, "Input descriptor is not the null device\n");
        return refuse("handles");
    }
    if (!marked_output(argv[6]) || !expected_descriptors(-1, -1)) {
        return refuse("handles");
    }
    bool joint = strcmp(argv[5], "joint") == 0;
    bool dns = joint || strcmp(argv[5], "business-dns") == 0;
    bool business = dns || strcmp(argv[5], "business") == 0;
    bool directory = strcmp(argv[5], "directory") == 0;
    bool coexistence = strcmp(argv[5], "coexistence") == 0;
    bool project = coexistence || strcmp(argv[5], "project") == 0;
    bool workflow = strcmp(argv[5], "sharing-workflow") == 0;
    bool sharing = joint || coexistence || workflow || strcmp(argv[5], "sharing") == 0;
    if (argc != (project ? 8 : 7) || !expected_mounts(project ? argv[7] : NULL, sharing, workflow, false, false, false, NULL)
        || !host_channels_are_absent() || !expected_sockets(business, dns, directory, false, false) || (dns && !private_resolver())) {
        return refuse("channels");
    }

    int report = fcntl(1, F_DUPFD_CLOEXEC, 3);
    if (report < 0 || dup2(0, 1) != 1 || dup2(0, 2) != 2
        || !null_descriptor(1) || !null_descriptor(2) || !expected_descriptors(report, -1)) {
        if (report >= 0) {
            dprintf(report, "REFUSED handles\n");
        }
        return 41;
    }
    if (dprintf(report, "VERIFIED namespaces identity handles channels\n") < 0
        || close(report) != 0 || !expected_descriptors(-1, -1)) {
        return 41;
    }

    char *const command[] = {"/workload", NULL};
    char *const environment[] = {NULL};
    char *const with_proxy[] = {dns ? "ALL_PROXY=socks5h://127.0.0.1:1080" : "ALL_PROXY=socks5://127.0.0.1:1080", NULL};
    execve(command[0], command, business ? with_proxy : environment);
    return 42;
}
