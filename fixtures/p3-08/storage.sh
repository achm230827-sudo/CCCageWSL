claude_store=/var/lib/cccagewsl-claude

select_claude_store() {
    claude_build=$1
    case "$claude_build" in *[!0-9a-f]*|"") return 1 ;; esac
    [ "${#claude_build}" -eq 64 ]
    [ "$(readlink -f /var/lib)" = /var/lib ]
    [ ! -L "$claude_store" ]
    awk -v store="$claude_store" '
        $5 == "/" && / - ext4 / { root++ }
        $5 != "/" && ($5 == store || index(store, $5 "/") == 1 || index($5, store "/") == 1) { other++ }
        END { if (root != 1 || other) exit 1 }
    ' /proc/self/mountinfo
    claude_runtime="$claude_store/runtime-$claude_build"
    claude_profile="$claude_store/profile"
}

check_claude_store() {
    [ -d "$claude_store" ] && [ ! -L "$claude_store" ]
    [ "$(stat -c '%u:%g:%a' "$claude_store")" = '0:0:700' ]
    [ ! -L "$claude_store/.owner" ] && [ "$(stat -c '%u:%g:%a:%h' "$claude_store/.owner")" = '0:0:400:1' ]
    [ "$(cat "$claude_store/.owner")" = "$resource" ]
}

check_claude_runtime() {
    [ -d "$claude_runtime" ] && [ ! -L "$claude_runtime" ]
    [ "$(stat -c '%u:%g:%a' "$claude_runtime")" = '0:0:755' ]
    [ ! -L "$claude_runtime/bin/claude-code" ] && [ "$(stat -c '%u:%g:%a:%h' "$claude_runtime/bin/claude-code")" = '0:0:555:1' ]
    [ -d "$claude_profile" ] && [ ! -L "$claude_profile" ]
    [ "$(stat -c '%u:%g:%a' "$claude_profile")" = '20001:20001:700' ]
}

prepare_claude_handoff() {
    claude_handoff="$run/claude-login"
    if [ ! -e "$claude_handoff" ]; then
        [ ! -L "$claude_handoff" ]
        mkdir -m 0755 "$claude_handoff" 2>/dev/null || [ -d "$claude_handoff" ]
    fi
    [ ! -L "$claude_handoff" ] && [ "$(stat -c '%u:%g:%a' "$claude_handoff")" = '0:0:755' ] || return 1
    fifo="$claude_handoff/authorize"
    if [ ! -e "$fifo" ]; then
        [ ! -L "$fifo" ]
        mkfifo -m 0600 "$fifo" 2>/dev/null || [ -p "$fifo" ]
    fi
    [ ! -L "$fifo" ] && [ -p "$fifo" ] && [ "$(stat -c '%a:%h' "$fifo")" = '600:1' ] || return 1
    chown 20001:20001 "$fifo"
    [ "$(stat -c '%u:%g:%a:%h' "$fifo")" = '20001:20001:600:1' ]
}
