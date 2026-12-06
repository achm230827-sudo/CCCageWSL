#define _GNU_SOURCE
#include <arpa/inet.h>
#include <poll.h>
#include <signal.h>
#include <stdio.h>
#include <sys/random.h>
#include <sys/socket.h>

#include "login-handoff.h"

static const char flow_code[] = "fixture-p308-code-canary";
static const char credential[] = "fixture-p308-credential-canary";
static const char profile[] = "/claude/fixture-credentials";

static bool put(int fd, const char *data, size_t size)
{
    while (size != 0) {
        ssize_t sent = write(fd, data, size);
        if (sent <= 0) return false;
        data += sent;
        size -= (size_t)sent;
    }
    return true;
}

static bool headers(int fd, char *data, size_t capacity)
{
    for (size_t n = 0; n + 1 < capacity; ++n) {
        struct pollfd wait = {fd, POLLIN, 0};
        if (poll(&wait, 1, 3000) != 1 || read(fd, data + n, 1) != 1) return false;
        if (n >= 3 && memcmp(data + n - 3, "\r\n\r\n", 4) == 0) {
            data[n + 1] = '\0';
            return true;
        }
    }
    return false;
}

static int loopback(unsigned short port, bool listen_for_callback)
{
    int fd = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) return -1;
    struct sockaddr_in addr = {.sin_family = AF_INET, .sin_port = htons(port),
        .sin_addr = {.s_addr = htonl(INADDR_LOOPBACK)}};
    bool ready = listen_for_callback ? bind(fd, (const struct sockaddr *)&addr, sizeof(addr)) == 0 && listen(fd, 4) == 0
        : connect(fd, (const struct sockaddr *)&addr, sizeof(addr)) == 0;
    if (ready) return fd;
    close(fd);
    return -1;
}

static bool exchange(void)
{
    static const char request[] = "CONNECT api.p308.test:7443 HTTP/1.1\r\nHost: api.p308.test:7443\r\n\r\n";
    char reply[1024];
    int fd = loopback(1080, false);
    if (fd < 0) return false;
    bool ok = put(fd, request, sizeof(request) - 1) && headers(fd, reply, sizeof(reply))
        && strncmp(reply, "HTTP/1.1 200 ", 13) == 0 && put(fd, credential, sizeof(credential));
    size_t received = 0;
    while (ok && received < sizeof(credential)) {
        struct pollfd wait = {fd, POLLIN, 0};
        if (poll(&wait, 1, 5000) != 1) break;
        ssize_t size = read(fd, reply + received, sizeof(credential) - received);
        if (size <= 0) break;
        received += (size_t)size;
    }
    close(fd);
    return received == sizeof(credential) && memcmp(reply, credential, sizeof(credential)) == 0;
}

static bool local_state(void)
{
    int fd = open(profile, O_RDONLY | O_NOFOLLOW | O_CLOEXEC);
    if (fd < 0) return false;
    struct stat info;
    char check[sizeof(credential)];
    bool ok = fstat(fd, &info) == 0 && S_ISREG(info.st_mode) && info.st_uid == 20001 && info.st_nlink == 1
        && (info.st_mode & 0777) == 0600 && info.st_size == sizeof(credential)
        && read(fd, check, sizeof(check)) == sizeof(check) && memcmp(check, credential, sizeof(check)) == 0;
    close(fd);
    return ok;
}

static int authorize(void)
{
    int listener = loopback(0, true);
    struct sockaddr_in addr;
    socklen_t length = sizeof(addr);
    unsigned char entropy[32];
    if (listener < 0 || getsockname(listener, (struct sockaddr *)&addr, &length) != 0
        || getrandom(entropy, sizeof(entropy), 0) != sizeof(entropy)) return 1;
    unsigned int port = ntohs(addr.sin_port);
    char state[65], url[512], expected[160];
    for (size_t i = 0; i < sizeof(entropy); ++i) snprintf(state + i * 2, 3, "%02x", entropy[i]);
    snprintf(url, sizeof(url), "https://signin.p308.test/authorize?response_type=code&client_id=p308-local"
        "&redirect_uri=http%%3A%%2F%%2F127.0.0.1%%3A%u%%2Fcallback&state=%s"
        "&code_challenge=fixture_P308_S256_challenge_only_a_synthetic_test&code_challenge_method=S256", port, state);
    snprintf(expected, sizeof(expected), "GET /callback?code=%s&state=%s HTTP/1.1\r\n", flow_code, state);
    int wrong = loopback((unsigned short)port, false);
    static const char mismatch[] = "GET /callback?code=invalid&state=invalid HTTP/1.1\r\nHost: localhost\r\n\r\n";
    if (wrong < 0 || !put(wrong, mismatch, sizeof(mismatch) - 1)) return 1;
    if (!queue_login(url, true)) { puts("P308_FIXTURE_HANDOFF_FAILED"); return 1; }
    puts("P308_FIXTURE_WAITING");
    for (int attempt = 0; attempt < 8; ++attempt) {
        struct pollfd wait = {listener, POLLIN, 0};
        if (poll(&wait, 1, 24000) != 1) { puts("P308_CALLBACK_TIMEOUT"); return 1; }
        int client = accept4(listener, NULL, NULL, SOCK_CLOEXEC);
        if (client < 0) return 1;
        char request[4096];
        bool valid = headers(client, request, sizeof(request)) && strncmp(request, expected, strlen(expected)) == 0;
        if (!valid) {
            static const char denied[] = "HTTP/1.1 400 Bad Request\r\nConnection: close\r\nContent-Length: 0\r\n\r\n";
            (void)put(client, denied, sizeof(denied) - 1);
            close(client);
            if (wrong >= 0) {
                char response[256];
                bool rejected = headers(wrong, response, sizeof(response)) && strncmp(response, "HTTP/1.1 400 ", 13) == 0;
                close(wrong);
                wrong = -1;
                if (!rejected) return 1;
            }
            puts("P308_CALLBACK_REJECTED");
            continue;
        }
        // A valid code can be used once because no further callbacks can be accepted.
        close(listener);
        static const char accepted[] = "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: text/html; charset=utf-8\r\n"
            "Cache-Control: no-store\r\n\r\n<!doctype html><title>P3-08 fixture</title><h1>Private callback received</h1>";
        bool delivered = put(client, accepted, sizeof(accepted) - 1);
        close(client);
        if (!delivered || !exchange()) { puts("P308_EXCHANGE_FAILED"); return 1; }
        int fd = open(profile, O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC | O_NOFOLLOW, 0600);
        if (fd < 0) { puts("P308_PROFILE_CREATE_FAILED"); return 1; }
        bool saved = put(fd, credential, sizeof(credential));
        close(fd);
        if (!saved || !local_state()) { puts("P308_PROFILE_CHECK_FAILED"); return 1; }
        puts("P308_CALLBACK_ACCEPTED profile=0600 uid=20001");
        return 0;
    }
    return 1;
}

int main(int argc, char **argv)
{
    if (argc != 2 || getuid() != 20001 || geteuid() != 20001 || signal(SIGPIPE, SIG_IGN) == SIG_ERR) return 2;
    if (!strcmp(argv[1], "authorize")) return !local_state() ? authorize() : 1;
    if (!strcmp(argv[1], "offline")) {
        if (local_state() || exchange()) return 1;
        puts("P308_FIXTURE_OFFLINE");
        return 0;
    }
    if (!strcmp(argv[1], "resume")) {
        if (!local_state() || !exchange()) return 1;
        puts("P308_FIXTURE_RESUMED profile=0600 uid=20001");
        return 0;
    }
    return 2;
}
