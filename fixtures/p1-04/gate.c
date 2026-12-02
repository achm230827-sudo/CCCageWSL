#define _GNU_SOURCE
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <inttypes.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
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

static bool expected_descriptors(int report)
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
            || (fd > 2 && fd != dirfd(directory) && fd != report)) {
            dprintf(report >= 0 ? report : 1, "Unexpected descriptor: %s\n", entry->d_name);
            ok = false;
            break;
        }
    }
    closedir(directory);
    return ok;
}

static bool expected_mounts(const char *project_inode, bool sharing, bool workflow)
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
        } else if (project_inode != NULL && strcmp(destination, "/project") == 0
                   && (seen & 8) == 0 && strncmp(options, "rw,", 3) == 0
                   && strstr(options, ",nosuid") != NULL && strstr(options, ",nodev") != NULL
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
        } else {
            ok = false;
        }
    }
    unsigned int expected = 7U | (project_inode == NULL ? 0U : 8U) | (sharing ? 16U : 0U) | (workflow ? 32U : 0U);
    ok = ok && !ferror(mounts) && seen == expected;
    fclose(mounts);
    if (ok && workflow) {
        struct stat work;
        ok = lstat("/work", &work) == 0 && S_ISDIR(work.st_mode) && work.st_uid == 20001
            && work.st_gid == 20001 && (work.st_mode & 0777) == 0700;
    }
    if (!ok || project_inode == NULL) {
        return ok;
    }
    struct stat project;
    if (lstat("/project", &project) != 0 || !S_ISDIR(project.st_mode) || project.st_uid != 20001
        || project.st_gid != 20001 || (project.st_mode & 0777) != 0700) {
        return false;
    }
    char actual[64];
    snprintf(actual, sizeof(actual), "%ju:%ju", (uintmax_t)project.st_dev, (uintmax_t)project.st_ino);
    return strcmp(actual, project_inode) == 0;
}

static bool expected_sockets(bool business, bool dns, bool directory)
{
    const int families[] = {AF_INET, AF_INET6, AF_UNIX, AF_VSOCK, AF_NETLINK, AF_PACKET};
    const int kinds[] = {SOCK_STREAM, SOCK_DGRAM};
    for (size_t i = 0; i < sizeof(families) / sizeof(families[0]); ++i) {
        for (size_t j = 0; j < sizeof(kinds) / sizeof(kinds[0]); ++j) {
            bool allowed = (business && i <= 1 && j == 0) || (dns && i == 0 && j == 1)
                || (directory && i == 0 && j == 0);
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
        return false;
    }
    return errno == EPERM;
}

static bool private_resolver(void)
{
    const char expected[] = "nameserver 127.0.0.1\noptions ndots:1 timeout:2 attempts:1\n";
    char observed[sizeof(expected)];
    struct stat info;
    int fd = open("/etc/resolv.conf", O_RDONLY | O_NOFOLLOW | O_CLOEXEC);
    if (fd < 0) {
        return false;
    }
    bool valid = fstat(fd, &info) == 0 && S_ISREG(info.st_mode) && info.st_uid == 0 && (info.st_mode & 0777) == 0444
        && read(fd, observed, sizeof(observed)) == (ssize_t)sizeof(expected) - 1
        && memcmp(expected, observed, sizeof(expected) - 1) == 0;
    close(fd);
    if (!valid || lstat("/etc/hosts", &info) == 0 || errno != ENOENT) {
        return false;
    }
    // libc binds an ephemeral UDP port, but the relay's port must remain privileged.
    FILE *policy = fopen("/proc/sys/net/ipv4/ip_unprivileged_port_start", "r");
    unsigned int unprivileged;
    if (policy == NULL) {
        return false;
    }
    bool protected_port = fscanf(policy, "%u", &unprivileged) == 1 && unprivileged > 53;
    fclose(policy);
    return protected_port;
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
    if (!null_descriptor(0)) {
        dprintf(1, "Input descriptor is not the null device\n");
        return refuse("handles");
    }
    if (!marked_output(argv[6]) || !expected_descriptors(-1)) {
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
    if (argc != (project ? 8 : 7) || !expected_mounts(project ? argv[7] : NULL, sharing, workflow)
        || !host_channels_are_absent() || !expected_sockets(business, dns, directory) || (dns && !private_resolver())) {
        return refuse("channels");
    }

    int report = fcntl(1, F_DUPFD_CLOEXEC, 3);
    if (report < 0 || dup2(0, 1) != 1 || dup2(0, 2) != 2
        || !null_descriptor(1) || !null_descriptor(2) || !expected_descriptors(report)) {
        if (report >= 0) {
            dprintf(report, "REFUSED handles\n");
        }
        return 41;
    }
    if (dprintf(report, "VERIFIED namespaces identity handles channels\n") < 0
        || close(report) != 0 || !expected_descriptors(-1)) {
        return 41;
    }

    char *const command[] = {"/workload", NULL};
    char *const environment[] = {NULL};
    char *const with_proxy[] = {dns ? "ALL_PROXY=socks5h://127.0.0.1:1080" : "ALL_PROXY=socks5://127.0.0.1:1080", NULL};
    execve(command[0], command, business ? with_proxy : environment);
    return 42;
}
