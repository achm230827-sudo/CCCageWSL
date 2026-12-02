private_net=$(readlink "/proc/$parent/ns/net")
[ "$private_net" != "$net" ]
[ "$private_net" = "$(readlink "/proc/$child/ns/net")" ]
: > "$run/rootfs/directory.start"

exec 4<&0
nsenter -t "$parent" -n "$run/relay" "$private_net" "$resource" "$generation" "$challenge" directory <&4 4<&- >&3 3>&- &
relay=$!
exec 3>&- 4<&- </dev/null
trap 'result=$?; if [ -n "$relay" ]; then kill "$relay" 2>/dev/null || :; wait "$relay" 2>/dev/null || :; fi; retire_cgroup || result=1; exit "$result"' EXIT

while kill -0 "$relay" 2>/dev/null; do
    parent_result=$(cat "/proc/$parent/comm")
    child_result=$(cat "/proc/$child/comm")
    case "$parent_result $child_result" in
        *p202-scope*)
            printf 'P202_SCOPE_FAILURE workload=%s child=%s\n' "$parent_result" "$child_result" >&2
            exit 1
            ;;
        *p202-error*)
            printf 'P202_PROBE_FAILURE workload=%s child=%s\n' "$parent_result" "$child_result" >&2
            exit 1
            ;;
        'p202-ok p202-ok')
            printf 'P202_WORKLOAD_OK\n'
            status=0
            wait "$relay" || status=$?
            relay=
            exit "$status"
            ;;
    esac
    sleep .1
done
relay=
exit 1
