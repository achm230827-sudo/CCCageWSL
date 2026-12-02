: > "$run/rootfs/sharing.start"
awk '$5 == "/share" { print "P203_MOUNT " $0 }' "/proc/$parent/mountinfo"
while kill -0 "$share_pid" 2>/dev/null; do
    parent_result=$(cat "/proc/$parent/comm")
    child_result=$(cat "/proc/$child/comm")
    case "$parent_result $child_result" in
        *p203-scope*)
            printf 'P203_SCOPE_FAILURE workload=%s child=%s\n' "$parent_result" "$child_result" >&2
            exit 1
            ;;
        *p203-error*)
            printf 'P203_PROBE_FAILURE workload=%s child=%s\n' "$parent_result" "$child_result" >&2
            exit 1
            ;;
        'p203-ok p203-ok')
            printf 'P203_WORKLOAD_OK\n'
            wait "$share_pid"
            exit 0
            ;;
    esac
    sleep .1
done
exit 1
