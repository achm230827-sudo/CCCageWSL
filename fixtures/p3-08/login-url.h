#ifndef CCCAGE_LOGIN_URL_H
#define CCCAGE_LOGIN_URL_H

#include <stdbool.h>
#include <stddef.h>
#include <string.h>

enum { LoginUrlMax = 2047 };
#define LOGIN_PIPE "/claude-login/authorize"

static int login_hex(unsigned char c)
{
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    return -1;
}

static bool login_decode(const char *value, size_t length, char *out, size_t capacity)
{
    size_t written = 0;
    for (size_t i = 0; i < length; ++i) {
        unsigned char c = (unsigned char)value[i];
        if (c == '%') {
            if (i + 2 >= length) return false;
            int a = login_hex(value[i + 1]), b = login_hex(value[i + 2]);
            if (a < 0 || b < 0) return false;
            c = (unsigned char)(a * 16 + b);
            i += 2;
        }
        if (c < 32 || c > 126 || written + 1 >= capacity) return false;
        out[written++] = (char)c;
    }
    out[written] = '\0';
    return true;
}

static bool login_callback(const char *callback)
{
    static const char *const prefixes[] = {"http://localhost:", "http://127.0.0.1:", "http://[::1]:"};
    for (size_t i = 0; i < sizeof(prefixes) / sizeof(prefixes[0]); ++i) {
        size_t length = strlen(prefixes[i]);
        if (strncmp(callback, prefixes[i], length) != 0) continue;
        const char *p = callback + length;
        unsigned int port = 0;
        for (; *p >= '0' && *p <= '9'; ++p) {
            if (port > 6553) return false;
            port = port * 10 + (unsigned int)(*p - '0');
        }
        return port > 1080 && port <= 65535 && strcmp(p, "/callback") == 0;
    }
    return false;
}

static bool login_base64url(const char *value, size_t length)
{
    if (length < 32 || length > 128) return false;
    for (size_t i = 0; i < length; ++i) {
        unsigned char c = (unsigned char)value[i];
        if (!(c >= 'a' && c <= 'z') && !(c >= 'A' && c <= 'Z') && !(c >= '0' && c <= '9') && c != '_' && c != '-') {
            return false;
        }
    }
    return true;
}

static bool login_url(const char *url, bool allow_fixture)
{
    size_t total = strlen(url);
    if (total == 0 || total > LoginUrlMax) return false;
    const char *query = strchr(url, '?');
    if (query == NULL) return false;
    size_t prefix = (size_t)(query - url);
    static const char *const approved[] = {"https://claude.com/cai/oauth/authorize", "https://claude.com/oauth/authorize",
        "https://claude.ai/oauth/authorize", "https://platform.claude.com/oauth/authorize", "https://signin.p308.test/authorize"};
    bool matches = false;
    size_t count = sizeof(approved) / sizeof(approved[0]);
    for (size_t i = 0; i < (allow_fixture ? count : count - 1); ++i) {
        if (prefix == strlen(approved[i]) && strncmp(url, approved[i], prefix) == 0) matches = true;
    }
    if (!matches) return false;
    for (const unsigned char *p = (const unsigned char *)query; *p != 0; ++p) {
        if (*p < 33 || *p > 126 || *p == '#' || *p == '\\') return false;
    }

    unsigned int seen = 0;
    for (const char *part = query + 1; *part != '\0';) {
        const char *end = strchr(part, '&');
        if (end == NULL) end = part + strlen(part);
        const char *equal = memchr(part, '=', (size_t)(end - part));
        if (equal == NULL || equal == part) return false;
        char key[48], value[512];
        if (!login_decode(part, (size_t)(equal - part), key, sizeof(key))
            || !login_decode(equal + 1, (size_t)(end - equal - 1), value, sizeof(value))) return false;
        unsigned int bit = 0;
        if (strcmp(key, "redirect_uri") == 0) {
            if (!login_callback(value)) return false;
            bit = 1;
        } else if (strcmp(key, "state") == 0 || strcmp(key, "code_challenge") == 0) {
            if (!login_base64url(value, strlen(value))) return false;
            bit = *key == 's' ? 2 : 4;
        } else if (strcmp(key, "code_challenge_method") == 0) {
            if (strcmp(value, "S256") != 0) return false;
            bit = 8;
        } else if (strcmp(key, "response_type") == 0) {
            if (strcmp(value, "code") != 0) return false;
            bit = 16;
        } else if (strcmp(key, "code") == 0) {
            if (strcmp(value, "true") != 0) return false;
            bit = 32;
        } else if (strcmp(key, "client_id") != 0 && strcmp(key, "scope") != 0 && strcmp(key, "login_hint") != 0
            && strcmp(key, "orgUUID") != 0 && strcmp(key, "login_method") != 0 && strcmp(key, "prompt") != 0) {
            return false;
        }
        if ((seen & bit) != 0) return false;
        seen |= bit;
        part = *end == '\0' ? end : end + 1;
    }
    return (seen & 31U) == 31U;
}

#endif
