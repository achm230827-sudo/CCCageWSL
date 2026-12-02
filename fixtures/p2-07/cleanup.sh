is_coexistence_run() {
    [ "$1" = "/var/lib/cccagewsl-p104/$generation" ] || return 1
    [ "$(readlink -f "$1")" = "$1" ] || return 1
    [ "$(stat -c '%u:%g:%a:%d' "$1")" = "0:0:700:$(stat -c '%d' /)" ] || return 1
    for marker in owner p207-transient; do
        [ -f "$1/$marker" ] && [ ! -L "$1/$marker" ] || return 1
        [ "$(stat -c '%u:%g:%a:%h' "$1/$marker")" = '0:0:600:1' ] || return 1
    done
    [ "$(cat "$1/owner")" = "$owner" ] && [ "$(cat "$1/p207-transient")" = "$coexistence" ]
}

clean_coexistence() {
    is_coexistence_run "$run" || return 1
    if is_coexistence_run "$project_tree"; then return 1; fi
    [ ! -e "$group" ] && [ ! -e "$run/runc-state/$generation" ] || return 1
    [ ! -e "/proc/$share_pid" ] || return 1
    awk -v target="$run" '
        $5 == target || index($5, target "/") == 1 || ($5 != "/" && index(target, $5 "/") == 1) { mounted=1 }
        END { if (mounted) exit 1 }
    ' /proc/self/mountinfo || return 1
    sync -f "$project_tree" || return 1
    cd / || return 1
    rm -rf -- "$run" || return 1
    [ ! -e "$run" ] && [ ! -L "$run" ] || return 1
    printf 'P207_CLEANUP stage=%s generation=%s owned=1 backend=gone cgroup=gone mounts=gone run=gone persistent-target=refused\n' \
        "$coexistence" "$generation"
}

finish_coexistence() {
    result=$?
    retired=1
    retire_cgroup || retired=0
    retire_share || retired=0
    if [ "$retired" = 1 ]; then clean_coexistence || retired=0; fi
    if [ "$retired" = 0 ]; then
        printf 'P207_CLEANUP_FAILED stage=%s\n' "$coexistence" >&2
        result=1
    fi
    exit "$result"
}
