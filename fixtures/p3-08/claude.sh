#!/bin/sh
set -eu
umask 077
test -x /claude-runtime/bin/claude-code || {
    printf '%s\n' 'Claude Code is not prepared for this product environment.' >&2
    exit 1
}
exec /bin/env -i \
    HOME=/claude PATH=/bin SHELL=/bin/bash TERM=xterm-256color LANG=C.UTF-8 \
    TERMINFO_DIRS=/claude-runtime/usr/share/terminfo \
    CLAUDE_CONFIG_DIR=/claude/config \
    BROWSER=/bin/cccage-claude-open \
    HTTPS_PROXY=http://127.0.0.1:1080 HTTP_PROXY=http://127.0.0.1:1080 \
    NO_PROXY=localhost,127.0.0.1,::1 \
    SSL_CERT_FILE=/claude-runtime/etc/ssl/cert.pem \
    DISABLE_AUTOUPDATER=1 CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1 \
    /claude-runtime/bin/claude-code "$@"
