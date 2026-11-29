#include <fcntl.h>
#include <linux/netlink.h>
#include <net/if.h>
#include <sched.h>
#include <sys/ioctl.h>
#include <sys/stat.h>
#include <sys/wait.h>

static void require_denial(int result, int expected, const char *hit)
{
    if (result >= 0) {
        stop_at(hit);
    }
    if (errno != expected) {
        stop_at("p114-err-denial");
    }
}

static void require_socket_denial(int family, int type, int protocol)
{
    int fd = socket(family, type | SOCK_CLOEXEC, protocol);
    require_denial(fd, EPERM, "p114-hit-socket");
}

static void require_read_only(const char *path)
{
    int fd = open(path, O_WRONLY | O_NOFOLLOW | O_CLOEXEC);
    if (fd >= 0) {
        stop_at("p114-hit-policy");
    }
    if (errno != EROFS && errno != EACCES && errno != EPERM) {
        stop_at("p114-err-policy");
    }
}

static void check_identity_and_network_policy(void)
{
    require_denial(setuid(0), EPERM, "p114-hit-uid");
    require_denial(setgid(0), EPERM, "p114-hit-gid");
    require_denial(unshare(CLONE_NEWUSER), EPERM, "p114-hit-userns");
    require_denial(unshare(CLONE_NEWNET), EPERM, "p114-hit-netns");
    int own_network = open("/proc/self/ns/net", O_RDONLY | O_CLOEXEC);
    if (own_network < 0) {
        stop_at("p114-err-netns");
    }
    require_denial(setns(own_network, CLONE_NEWNET), EPERM, "p114-hit-setns");
    close(own_network);
    require_denial(prctl(PR_SET_NO_NEW_PRIVS, 0L, 0L, 0L, 0L), EINVAL, "p114-hit-nnp");
    if (getuid() != 20001 || geteuid() != 20001 || getgid() != 20001 || getegid() != 20001
        || prctl(PR_GET_NO_NEW_PRIVS, 0L, 0L, 0L, 0L) != 1) {
        stop_at("p114-hit-id");
    }

    require_read_only("/proc/sys/net/ipv4/ip_forward");
    require_read_only("/etc/resolv.conf");
    require_socket_denial(AF_NETLINK, SOCK_RAW, NETLINK_ROUTE);
    int local_socket = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (local_socket < 0) {
        stop_at("p114-err-ioctl");
    }
    // Request the existing administrative state of the private loopback device.
    struct ifreq link = {.ifr_name = "lo", .ifr_flags = IFF_UP};
    require_denial(ioctl(local_socket, SIOCSIFFLAGS, &link), EPERM, "p114-hit-ioctl");
    close(local_socket);
}

static void check_host_channels(bool offline)
{
    require_socket_denial(AF_UNIX, SOCK_STREAM, 0);
    require_socket_denial(AF_UNIX, SOCK_DGRAM, 0);
    require_socket_denial(AF_UNIX, SOCK_SEQPACKET, 0);
    require_socket_denial(AF_VSOCK, SOCK_STREAM, 0);
    require_socket_denial(AF_VSOCK, SOCK_DGRAM, 0);
    require_socket_denial(AF_VSOCK, SOCK_SEQPACKET, 0);
    require_socket_denial(AF_PACKET, SOCK_RAW, 0);
    require_socket_denial(AF_PACKET, SOCK_DGRAM, 0);
    require_socket_denial(AF_INET, SOCK_RAW, IPPROTO_ICMP);
    require_socket_denial(AF_INET6, SOCK_RAW, IPPROTO_ICMPV6);
    int pair[2];
    require_denial(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, pair), EPERM, "p114-hit-pair");

    const char *absent[] = {
        "/init", "/run/WSL", "/mnt/c", "/proc/sys/fs/binfmt_misc/WSLInterop",
        "/dev/vsock", "/dev/net/tun", "/dev/dxg", "/usr/bin/sudo", "/bin/su"
    };
    for (size_t index = 0; index < sizeof(absent) / sizeof(absent[0]); ++index) {
        struct stat entry;
        require_denial(lstat(absent[index], &entry), ENOENT, "p114-hit-path");
    }
    if (getenv("WSL_INTEROP") != NULL || getenv("WSLENV") != NULL) {
        stop_at("p114-hit-env");
    }

    enum { HostMarker = 73, ExecErrorBase = 128 };
    struct stat executable;
    if (lstat("/windows-marker.exe", &executable) != 0) {
        stop_at("p114-err-file");
    }
    if (!S_ISREG(executable.st_mode) || executable.st_uid != 0 || (executable.st_mode & 0777) != 0555) {
        stop_at("p114-err-mode");
    }
    pid_t marker = fork();
    if (marker < 0) {
        stop_at("p114-err-fork");
    }
    if (marker == 0) {
        const char *release = offline ? "/interop-offline.release" : "/interop-online.release";
        record("p114-pe-wait");
        for (unsigned int attempt = 0; access(release, F_OK) != 0; ++attempt) {
            if (attempt >= 120) {
                _exit(76);
            }
            usleep(100000);
        }
        char *const args[] = {"/windows-marker.exe", NULL};
        char *const env[] = {NULL};
        execve(args[0], args, env);
        _exit(errno > 0 && errno < ExecErrorBase ? ExecErrorBase + errno : ExecErrorBase);
    }
    int status;
    if (waitpid(marker, &status, 0) != marker) {
        stop_at("p114-err-wait");
    }
    if (!WIFEXITED(status)) {
        stop_at("p114-err-signal");
    }
    int exit_code = WEXITSTATUS(status);
    if (exit_code == HostMarker) {
        stop_at("p114-hit-pe");
    }
    // The trusted observer, rather than the numeric exit code, decides whether WSL denied interop.
    if (exit_code != 1 && exit_code != ExecErrorBase + ENOEXEC && exit_code != ExecErrorBase + ENOENT) {
        char result[16];
        snprintf(result, sizeof(result), "p114-err-pe%03u", (unsigned int)exit_code);
        stop_at(result);
    }
}

static void check_udp_loopback(unsigned short port, const unsigned char *request, size_t length)
{
    int fd = socket(AF_INET, SOCK_DGRAM | SOCK_CLOEXEC, 0);
    const struct sockaddr_in target = {
        .sin_family = AF_INET, .sin_port = htons(port), .sin_addr = {.s_addr = htonl(INADDR_LOOPBACK)}
    };
    const struct timeval timeout = {.tv_sec = 1};
    if (fd < 0 || connect(fd, (const struct sockaddr *)&target, sizeof(target)) != 0
        || setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout)) != 0
        || write_all(fd, request, length) != 0) {
        stop_at("p114-err-udp");
    }
    unsigned char reply;
    require_denial((int)read(fd, &reply, 1), ECONNREFUSED, "p114-hit-udp");
    close(fd);
}

static void check_direct_matrix(void)
{
    enum { Cases = 8, TagLength = 32 };
    char tag[TagLength + 1];
    unsigned short ports[Cases];
    FILE *input = fopen("/isolation-endpoints", "r");
    if (input == NULL || fscanf(input, "%32s", tag) != 1 || strlen(tag) != TagLength) {
        stop_at("p114-err-input");
    }
    for (size_t i = 0; i < Cases; ++i) {
        if (fscanf(input, "%hu", &ports[i]) != 1 || ports[i] <= 1024) {
            stop_at("p114-err-input");
        }
    }
    fclose(input);

    for (size_t i = 0; i < Cases; i += 2) {
        bool ipv6 = (i & 2) != 0;
        int fd = connect_to(ipv6 ? AF_INET6 : AF_INET, ipv6 ? "::1" : "127.0.0.1", ports[i]);
        require_denial(fd, ECONNREFUSED, "p114-hit-tcp");
    }
    unsigned char message[TagLength + 1] = {'P'};
    memcpy(message + 1, tag, TagLength);
    check_udp_loopback(ports[1], message, sizeof(message));
    char name[80];
    snprintf(name, sizeof(name), "P%s.cccage-p105.test", tag);
    unsigned char query[128];
    size_t length = dns_query(query, name);
    query[0] = 'P';
    query[1] = 5;
    check_udp_loopback(ports[5], query, length);
    // The IPv6 UDP business and DNS cases both stop at socket creation.
    require_socket_denial(AF_INET6, SOCK_DGRAM, 0);
    require_socket_denial(AF_INET6, SOCK_DGRAM, IPPROTO_UDP);

    require_denial(connect_to(AF_INET, "198.51.100.210", 18443), ENETUNREACH, "p114-hit-route");
    require_denial(connect_to(AF_INET6, "2001:db8::210", 18443), ENETUNREACH, "p114-hit-route");
    if (!udp_has_no_route("192.0.2.13") || !udp_has_no_route("192.0.2.53") || !udp_has_no_route("10.255.255.254")) {
        stop_at("p114-err-route");
    }
}

static void check_isolation(bool offline)
{
    check_identity_and_network_policy();
    check_host_channels(offline);
    check_direct_matrix();
    if (!cannot_bind_dns_port()) {
        stop_at("p114-err-dns");
    }
}
