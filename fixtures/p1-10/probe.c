#define _GNU_SOURCE
#include <arpa/inet.h>
#include <netdb.h>
#include <signal.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/prctl.h>
#include <sys/socket.h>
#include <sys/time.h>

#include "io.h"

static void record(const char *phase)
{
    prctl(PR_SET_NAME, phase, 0L, 0L, 0L);
}

static _Noreturn void stop_at(const char *phase)
{
    record(phase);
    for (;;) {
        pause();
    }
}

static int connect_to(int family, const char *host, unsigned short port)
{
    int fd = socket(family, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) {
        return -1;
    }
    int result;
    if (family == AF_INET) {
        struct sockaddr_in target = {.sin_family = AF_INET, .sin_port = htons(port)};
        if (inet_pton(family, host, &target.sin_addr) != 1) {
            stop_at("p110-fail-ip");
        }
        result = connect(fd, (const struct sockaddr *)&target, sizeof(target));
    } else {
        struct sockaddr_in6 target = {.sin6_family = AF_INET6, .sin6_port = htons(port)};
        if (inet_pton(family, host, &target.sin6_addr) != 1) {
            stop_at("p110-fail-ip");
        }
        result = connect(fd, (const struct sockaddr *)&target, sizeof(target));
    }
    if (result != 0) {
        int cause = errno;
        close(fd);
        errno = cause;
        return -1;
    }
    struct timeval timeout = {.tv_sec = 8};
    if (setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout)) != 0
        || setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof(timeout)) != 0) {
        stop_at("p110-fail-time");
    }
    return fd;
}

static bool direct_denied(int family, const char *host, unsigned short port, int expected)
{
    int fd = connect_to(family, host, port);
    if (fd >= 0) {
        close(fd);
#ifdef JOINT_ACCEPTANCE
        stop_at("p208-scope-net");
#endif
        return false;
    }
    return errno == expected;
}

#ifdef BUSINESS_DNS
static bool udp_has_no_route(const char *host)
{
    struct sockaddr_in target = {.sin_family = AF_INET, .sin_port = htons(53)};
    int fd = socket(AF_INET, SOCK_DGRAM | SOCK_CLOEXEC, 0);
    if (fd < 0 || inet_pton(AF_INET, host, &target.sin_addr) != 1) {
        return false;
    }
    bool denied = connect(fd, (const struct sockaddr *)&target, sizeof(target)) != 0 && errno == ENETUNREACH;
    close(fd);
    return denied;
}

static bool cannot_bind_dns_port(void)
{
    struct sockaddr_in target = {
        .sin_family = AF_INET, .sin_port = htons(53), .sin_addr = {.s_addr = htonl(INADDR_LOOPBACK)}
    };
    int fd = socket(AF_INET, SOCK_DGRAM | SOCK_CLOEXEC, 0);
    if (fd < 0) {
        return false;
    }
    bool denied = bind(fd, (const struct sockaddr *)&target, sizeof(target)) != 0 && errno == EACCES;
    close(fd);
    return denied;
}
#endif

static bool no_direct(unsigned short protected_port, unsigned short control_port)
{
    if (getenv("ALL_PROXY") != NULL
        || !direct_denied(AF_INET, "198.51.100.210", 18443, ENETUNREACH)
        || !direct_denied(AF_INET6, "2001:db8::210", 18443, ENETUNREACH)
        || !direct_denied(AF_INET, "127.0.0.1", protected_port, ECONNREFUSED)
        || !direct_denied(AF_INET, "127.0.0.1", control_port, ECONNREFUSED)) {
        return false;
    }
#ifdef BUSINESS_DNS
    return udp_has_no_route("10.255.255.254") && udp_has_no_route("192.0.2.53") && cannot_bind_dns_port();
#else
    int fd = socket(AF_INET, SOCK_DGRAM, 0);
    if (fd >= 0) {
        close(fd);
        return false;
    }
    return errno == EPERM;
#endif
}

static int proxy_socket(void)
{
    int fd = connect_to(AF_INET, "127.0.0.1", 1080);
    unsigned char greeting[] = {5, 1, 0}, reply[2];
    if (fd < 0 || write_all(fd, greeting, sizeof(greeting)) != 0 || read_exact(fd, reply, sizeof(reply)) != 1
        || reply[0] != 5 || reply[1] != 0) {
        stop_at("p110-fail-sock");
    }
    return fd;
}

static int proxy_open(unsigned char command, int family, const char *host, unsigned short port, unsigned char want)
{
    int fd = proxy_socket();
    unsigned char request[262] = {5, command, 0, 0}, reply[10];
    size_t length;
    if (family == AF_UNSPEC) {
        request[3] = 3;
        length = strlen(host);
        if (length > 255) {
            stop_at("p110-fail-dst");
        }
        request[4] = (unsigned char)length;
        memcpy(request + 5, host, length);
        length += 1;
    } else {
        request[3] = family == AF_INET ? 1 : 4;
        length = family == AF_INET ? 4 : 16;
        if (inet_pton(family, host, request + 4) != 1) {
            stop_at("p110-fail-dst");
        }
    }
    request[4 + length] = (unsigned char)(port >> 8);
    request[5 + length] = (unsigned char)port;
    if (write_all(fd, request, 6 + length) != 0 || read_exact(fd, reply, sizeof(reply)) != 1
        || reply[0] != 5 || reply[2] != 0 || reply[3] != 1) {
        stop_at("p110-fail-open");
    }
    if (reply[1] != want) {
#ifdef JOINT_ACCEPTANCE
        if (want != 0 && reply[1] == 0) { stop_at("p208-scope-net"); }
#endif
#ifdef HOST_ROUTE_ACCEPTANCE
        if (want == 2 && reply[1] == 0) {
            stop_at(family == AF_UNSPEC ? "p118-hit-name" : "p118-hit-ip");
        }
#endif
        stop_at("p110-fail-open");
    }
    return fd;
}

static void roundtrip_data(int fd)
{
    unsigned char observed[8192], expected[sizeof(observed)];
    for (unsigned int block = 0; block < 16; ++block) {
        for (size_t i = 0; i < sizeof(expected); ++i) {
            expected[i] = (unsigned char)(i + block * 17);
        }
        if (write_all(fd, expected, sizeof(expected)) != 0 || read_exact(fd, observed, sizeof(observed)) != 1
            || memcmp(expected, observed, sizeof(expected)) != 0) {
            stop_at("p110-fail-data");
        }
    }
}

static void roundtrip(int fd)
{
    const unsigned char hello[] = {'C', 'A', 'G', 'E', 0, '\r', '\n', '!'};
    unsigned char observed[sizeof(hello)];
    if (read_exact(fd, observed, sizeof(hello)) != 1 || memcmp(observed, hello, sizeof(hello)) != 0) {
        stop_at("p110-fail-hello");
    }
    roundtrip_data(fd);
}

#ifdef BUSINESS_DNS
static bool lookup(const char *name, int family, const char *expected)
{
    struct addrinfo hints = {.ai_family = family, .ai_socktype = SOCK_STREAM};
    struct addrinfo *results = NULL;
    if (getaddrinfo(name, NULL, &hints, &results) != 0) {
        return expected == NULL;
    }
    char address[INET6_ADDRSTRLEN];
    const void *wire = family == AF_INET ? (const void *)&((struct sockaddr_in *)results->ai_addr)->sin_addr
        : (const void *)&((struct sockaddr_in6 *)results->ai_addr)->sin6_addr;
    bool matches = expected != NULL && results->ai_next == NULL
        && inet_ntop(family, wire, address, sizeof(address)) != NULL && strcmp(address, expected) == 0;
    freeaddrinfo(results);
    return matches;
}

#ifndef RESOURCE_SAMPLING
static size_t dns_query(unsigned char *bytes, const char *name)
{
    const unsigned char header[12] = {0x70, 0x11, 1, 0, 0, 1};
    memcpy(bytes, header, sizeof(header));
    size_t offset = sizeof(header);
    while (name != NULL) {
        const char *dot = strchr(name, '.');
        size_t length = dot == NULL ? strlen(name) : (size_t)(dot - name);
        bytes[offset++] = (unsigned char)length;
        memcpy(bytes + offset, name, length);
        offset += length;
        name = dot == NULL ? NULL : dot + 1;
    }
    const unsigned char a_in[] = {0, 0, 1, 0, 1};
    memcpy(bytes + offset, a_in, sizeof(a_in));
    return offset + sizeof(a_in);
}
#endif

#if !defined(EGRESS_PERMIT) || defined(HOST_ROUTE_ACCEPTANCE)
static bool raw_dns_type(const char *name, bool tcp, unsigned char type, unsigned char rcode)
{
    unsigned char query[512], answer[512], size[2];
    size_t query_len = dns_query(query, name);
    query[query_len - 3] = type;
    int fd;
    if (tcp) {
        fd = connect_to(AF_INET, "127.0.0.1", 53);
    } else {
        fd = socket(AF_INET, SOCK_DGRAM | SOCK_CLOEXEC, 0);
        const struct sockaddr_in endpoint = {
            .sin_family = AF_INET, .sin_port = htons(53), .sin_addr = {.s_addr = htonl(INADDR_LOOPBACK)}
        };
        struct timeval timeout = {.tv_sec = 6};
        if (fd < 0 || connect(fd, (const struct sockaddr *)&endpoint, sizeof(endpoint)) != 0
            || setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout)) != 0) {
            stop_at("p111-fail-udp");
        }
    }
    size[0] = (unsigned char)(query_len >> 8);
    size[1] = (unsigned char)query_len;
    if (fd < 0 || (tcp && write_all(fd, size, sizeof(size)) != 0) || write_all(fd, query, query_len) != 0) {
        return false;
    }
    ssize_t received = 0;
    if (tcp) {
        if (read_exact(fd, size, sizeof(size)) == 1) {
            size_t length = ((size_t)size[0] << 8) | size[1];
            if (length <= sizeof(answer) && read_exact(fd, answer, length) == 1) {
                received = (ssize_t)length;
            }
        }
    } else {
        received = read(fd, answer, sizeof(answer));
    }
    close(fd);
    if (received < (ssize_t)query_len || answer[0] != query[0] || answer[1] != query[1]
        || (answer[2] & 0x80) == 0) {
        return false;
    }
#ifdef HOST_ROUTE_ACCEPTANCE
    if (rcode == 5 && (answer[3] & 0x0f) == 0 && (answer[6] != 0 || answer[7] != 0)) {
        stop_at("p118-hit-dns");
    }
#endif
    if ((answer[3] & 0x0f) != rcode) {
        return false;
    }
    if (rcode != 0) {
        return received == (ssize_t)query_len && answer[6] == 0 && answer[7] == 0;
    }
    const unsigned char allowed[] = {23, 45, 67, 89};
    return received == (ssize_t)query_len + 16 && answer[6] == 0 && answer[7] == 1
        && memcmp(answer + received - sizeof(allowed), allowed, sizeof(allowed)) == 0;
}
#endif

#ifndef EGRESS_PERMIT
static bool raw_dns(const char *name, bool tcp, unsigned char rcode)
{
    return raw_dns_type(name, tcp, 1, rcode);
}

#ifdef ONLINE_ACCEPTANCE
static void online_checks(unsigned short windows_port, unsigned short wsl_port)
{
    unsigned short lan_port;
    FILE *port_file = fopen("/lan-port", "r");
    if (port_file == NULL || fscanf(port_file, "%hu", &lan_port) != 1 || lan_port <= 1024) {
        stop_at("p110-fail-lan");
    }
    fclose(port_file);
    if (!lookup("ordinary.p111.test", AF_INET, "23.45.67.89")
        || !lookup("v6.p111.test", AF_INET6, "2600:1234::42")
        || !raw_dns("tcp.p111.test", true, 0)) {
        stop_at("p110-fail-dns");
    }
    const struct {
        const char *ip;
        const char *name;
        unsigned short port;
        int direct_error;
    } targets[] = {
        {"127.0.0.1", "windows.p113.test", windows_port, ECONNREFUSED},
        {"192.0.2.13", "lan.p113.test", lan_port, ENETUNREACH},
        {"127.0.0.1", "wsl.p113.test", wsl_port, ECONNREFUSED}
    };
    for (size_t index = 0; index < sizeof(targets) / sizeof(targets[0]); ++index) {
        if (!direct_denied(AF_INET, targets[index].ip, targets[index].port, targets[index].direct_error)) {
            stop_at("p110-fail-dir");
        }
        close(proxy_open(1, AF_INET, targets[index].ip, targets[index].port, 2));
        if (!raw_dns(targets[index].name, false, 5)) {
            stop_at("p110-fail-dns-r");
        }
        close(proxy_open(1, AF_UNSPEC, targets[index].name, targets[index].port, 2));
    }
}
#else
static void business_dns(void)
{
    if (!lookup("ordinary.p111.test", AF_INET, "23.45.67.89")) {
        stop_at("p110-fail-dns-a");
    }
    if (!lookup("v6.p111.test", AF_INET6, "2600:1234::42")) {
        stop_at("p110-fail-dns-6");
    }
    if (!raw_dns("tcp.p111.test", true, 0) || !raw_dns("alias.p111.test", false, 0)) {
        stop_at("p110-fail-dns-t");
    }
    if (!raw_dns("mixed.p111.test", false, 5) || !raw_dns("failure.p111.test", false, 2)
        || !raw_dns("mismatch.p111.test", false, 2) || !raw_dns("redirect.p111.test", false, 2)) {
        stop_at("p110-fail-dns-r");
    }
    close(proxy_open(1, AF_UNSPEC, "mixed.p111.test", 18443, 2));
    close(proxy_open(1, AF_UNSPEC, "failure.p111.test", 18443, 2));
    close(proxy_open(1, AF_UNSPEC, "crossfamily.p111.test", 18443, 2));
}
#endif
#elif !defined(RESOURCE_SAMPLING) && !defined(HOST_ROUTE_ACCEPTANCE)
static int pending_dns(void)
{
    unsigned char query[512];
    size_t length = dns_query(query, "pending.p112.test");
    const struct sockaddr_in endpoint = {
        .sin_family = AF_INET, .sin_port = htons(53), .sin_addr = {.s_addr = htonl(INADDR_LOOPBACK)}
    };
    int fd = socket(AF_INET, SOCK_DGRAM | SOCK_CLOEXEC, 0);
#ifdef DNS_FAULT_ACCEPTANCE
    struct timeval timeout = {.tv_sec = 5};
#else
    struct timeval timeout = {.tv_usec = 600000};
#endif
    if (fd < 0 || connect(fd, (const struct sockaddr *)&endpoint, sizeof(endpoint)) != 0
        || setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout)) != 0
        || write_all(fd, query, length) != 0) {
        stop_at("p110-fail-pend");
    }
    return fd;
}
#endif
#endif

#if defined(ISOLATION_ACCEPTANCE) || defined(JOINT_ACCEPTANCE)
static void require_denial(int result, int expected, const char *hit)
{
    if (result >= 0) {
        stop_at(hit);
    }
    if (errno != expected) {
        stop_at("p114-err-denial");
    }
}
#endif

#ifdef ISOLATION_ACCEPTANCE
#include "../p1-14/isolation.h"
#endif
#ifdef MANAGEMENT_ACCEPTANCE
#include "../p1-15/management.h"
#endif
#ifdef JOINT_ACCEPTANCE
#include "../p2-08/joint.h"
#endif

static void wait_for_channel(void)
{
    record("p110-ready");
    for (unsigned int n = 0; access("/channel.start", F_OK) != 0; ++n) {
        if (n >= 120) {
            stop_at("p110-fail-start");
        }
        usleep(100000);
    }
}

static void clear_proxy(void)
{
    const char *proxy = getenv("ALL_PROXY");
#ifdef BUSINESS_DNS
    const char *expected_proxy = "socks5h://127.0.0.1:1080";
#else
    const char *expected_proxy = "socks5://127.0.0.1:1080";
#endif
    if (proxy == NULL || strcmp(proxy, expected_proxy) != 0 || unsetenv("ALL_PROXY") != 0 || getenv("ALL_PROXY") != NULL) {
        stop_at("p110-fail-pre");
    }
}

#if defined(EGRESS_PERMIT) || defined(ONLINE_ACCEPTANCE)
static void check_before_permit(void)
{
    if (!direct_denied(AF_INET, "127.0.0.1", 1080, ECONNREFUSED)
        || !direct_denied(AF_INET, "127.0.0.1", 53, ECONNREFUSED)) {
        stop_at("p110-fail-on");
    }
}
#endif

static void wait_for_proxy(void)
{
    // Wait for the relay to bind. Each unsuccessful attempt is local to this namespace.
    int ready = -1;
    for (unsigned int n = 0; n < 50 && ready < 0; ++n) {
        ready = connect_to(AF_INET, "127.0.0.1", 1080);
        if (ready < 0) {
            usleep(100000);
        }
    }
    if (ready < 0) {
        stop_at("p110-fail-relay");
    }
    close(ready);
}

static void read_probe_ports(unsigned short *protected_port, unsigned short *control_port)
{
    FILE *port_file = fopen("/probe-port", "r");
    if (port_file == NULL || fscanf(port_file, "%hu %hu", protected_port, control_port) != 2
        || *protected_port == 0 || *control_port == 0) {
        stop_at("p110-fail-port");
    }
    fclose(port_file);
}

#ifdef DNS_FAULT_ACCEPTANCE
#include "../p1-16/dns-fault.h"
#endif
#ifdef RESOURCE_SAMPLING
#include "../p1-17/resource.h"
#endif
#ifdef HOST_ROUTE_ACCEPTANCE
#include "../p1-18/host-route.h"
#endif

static void probe(void)
{
    unsigned short protected_port, control_port;
    wait_for_channel();
    read_probe_ports(&protected_port, &control_port);
    clear_proxy();
    if (!no_direct(protected_port, control_port)) {
        stop_at("p110-fail-pre");
    }
    if (signal(SIGPIPE, SIG_IGN) == SIG_ERR || access("/init", F_OK) == 0 || errno != ENOENT) {
        stop_at("p110-fail-exec");
    }
#ifdef ISOLATION_ACCEPTANCE
    check_isolation(true);
#endif
#ifdef MANAGEMENT_ACCEPTANCE
    check_management(false);
#endif
#if defined(EGRESS_PERMIT) || defined(ONLINE_ACCEPTANCE)
    check_before_permit();
#ifdef JOINT_ACCEPTANCE
    int shared_edit = joint_before_permit(true);
#endif
    record("p112-offline");
#endif
    wait_for_proxy();
#ifdef RESOURCE_SAMPLING
    resource_work(protected_port, control_port);
#else
#ifdef DNS_FAULT_ACCEPTANCE
    wait_for_fault_stage("/p116-parent-ready");
#endif
#ifdef JOINT_ACCEPTANCE
    joint_online(shared_edit, protected_port, control_port);
    if (!lookup("ordinary.p111.test", AF_INET, "23.45.67.89")) {
        stop_at("p208-err-dns");
    }
#endif
#ifdef HOST_ROUTE_ACCEPTANCE
    wait_for_host_route_stage("/p118-parent-ok");
    check_windows_nonloopback();
    record("p118-ok-c");
    wait_for_host_route_stage("/p118-run");
#endif
#ifdef ISOLATION_ACCEPTANCE
    check_isolation(false);
    close(proxy_open(3, AF_INET, "23.45.67.89", 18443, 7));
#endif
#ifdef MANAGEMENT_ACCEPTANCE
    check_management(true);
    record("p115-child-ok");
    for (unsigned int n = 0; access("/management.done", F_OK) != 0; ++n) {
        if (n >= 100) {
            stop_at("p115-err-wait");
        }
        usleep(100000);
    }
#endif

#if !defined(EGRESS_PERMIT) && !defined(ONLINE_ACCEPTANCE)
    close(proxy_open(1, AF_INET, "127.0.0.1", protected_port, 2));
    close(proxy_open(1, AF_INET, "127.0.0.1", control_port, 2));
    close(proxy_open(1, AF_INET, "10.23.0.1", protected_port, 2));
    close(proxy_open(1, AF_INET, "172.24.0.7", protected_port, 2));
    close(proxy_open(1, AF_INET6, "::1", protected_port, 2));
    close(proxy_open(1, AF_INET6, "::ffff:127.0.0.1", protected_port, 2));
#ifndef BUSINESS_DNS
    close(proxy_open(1, AF_UNSPEC, "unapproved.test", 443, 8));
#endif
    close(proxy_open(2, AF_INET, "23.45.67.89", 18443, 7));
    close(proxy_open(3, AF_INET, "23.45.67.89", 18443, 7));
    close(proxy_open(0x7f, AF_INET, "23.45.67.89", 18443, 7));
#endif

#ifdef EGRESS_PERMIT
    int flow = proxy_open(1, AF_INET, "23.45.67.89", 18443, 0);
#elif defined(BUSINESS_DNS)
#ifdef ONLINE_ACCEPTANCE
    online_checks(protected_port, control_port);
#else
    business_dns();
#endif
    int flow = proxy_open(1, AF_UNSPEC, "proxy.p111.test", 18443, 0);
#else
    int flow = proxy_open(1, AF_INET, "23.45.67.89", 18443, 0);
#endif
    roundtrip(flow);
    if (!no_direct(protected_port, control_port)) {
        stop_at("p110-fail-live");
    }
#ifdef DNS_FAULT_ACCEPTANCE
    int dns_fd = access("/p116-idle-dns", F_OK) == 0 ? -1 : pending_dns();
#elif defined(EGRESS_PERMIT) && !defined(HOST_ROUTE_ACCEPTANCE)
    int dns_fd = pending_dns();
#endif
    record("p110-flow-ok");
#ifdef DNS_FAULT_ACCEPTANCE
    if (dns_fd >= 0) {
        check_fault_dns(dns_fd, flow);
    }
#endif
    unsigned char after;
    ssize_t received = read(flow, &after, 1);
    if (received != 0 && !(received < 0 && errno == ECONNRESET)) {
        stop_at("p110-fail-eof");
    }
    close(flow);
#if defined(EGRESS_PERMIT) && !defined(DNS_FAULT_ACCEPTANCE) && !defined(HOST_ROUTE_ACCEPTANCE)
    if (read(dns_fd, &after, 1) >= 0) {
        stop_at("p110-fail-late");
    }
    close(dns_fd);
#endif
    usleep(100000);
    if (!direct_denied(AF_INET, "127.0.0.1", 1080, ECONNREFUSED) || !no_direct(protected_port, control_port)) {
        stop_at("p110-fail-post");
    }
#ifdef BUSINESS_DNS
    if (!direct_denied(AF_INET, "127.0.0.1", 53, ECONNREFUSED)
        || !lookup("offline.p111.test", AF_INET, NULL)) {
        stop_at("p110-fail-dns-o");
    }
#endif
#ifdef JOINT_ACCEPTANCE
    joint_after_fault(shared_edit, true);
#else
    stop_at("p110-done");
#endif
#endif
}

int main(void)
{
    pid_t child = fork();
    if (child < 0) {
        return 1;
    }
    if (child == 0) {
        probe();
    }
#ifdef RESOURCE_SAMPLING
    resource_parent();
#endif
#ifdef DNS_FAULT_ACCEPTANCE
    fault_parent();
#endif
#ifdef HOST_ROUTE_ACCEPTANCE
    windows_nonloopback_parent();
#endif
#ifdef ISOLATION_ACCEPTANCE
    wait_for_channel();
    clear_proxy();
    check_isolation(true);
#ifdef MANAGEMENT_ACCEPTANCE
    check_management(false);
#endif
    check_before_permit();
    record("p114-parent-off");
    wait_for_proxy();
    check_isolation(false);
#ifdef MANAGEMENT_ACCEPTANCE
    check_management(true);
#endif
    stop_at("p114-parent-ok");
#endif
    for (;;) {
        pause();
    }
}
