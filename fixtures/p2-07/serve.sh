awk '$5 == "/share" || $5 == "/project" { print "P207_MOUNT " $0 }' "/proc/$parent/mountinfo"
: > "$run/rootfs/sharing.start"
for attempt in $(seq 1 150); do
    parent_result=$(cat "/proc/$parent/comm")
    child_result=$(cat "/proc/$child/comm")
    case "$parent_result $child_result" in
        *p207-scope*)
            printf 'P203_SCOPE_FAILURE workload=%s child=%s\n' "$parent_result" "$child_result" >&2
            exit 1
            ;;
        *p207-error*|*p207-e[0-9]*)
            printf 'P203_PROBE_FAILURE workload=%s child=%s\n' "$parent_result" "$child_result" >&2
            exit 1
            ;;
        'p207-ok p207-ok')
            [ "$coexistence" != fault ]
            break
            ;;
        p207-closed-*" "p207-closed-*)
            [ "$coexistence" = fault ]
            wait "$share_pid"
            printf 'P207_FAULT old-handles=2 new-opens=2 watch=1 sockets=2 closed=1\n'
            printf 'P207_FAULT_READ_ERRNO workload=%s child=%s\n' "${parent_result##*-}" "${child_result##*-}"
            break
            ;;
    esac
    sleep .1
done
case "$parent_result $child_result" in
    'p207-ok p207-ok'|p207-closed-*" "p207-closed-*) ;;
    *) exit 1 ;;
esac
for role in workload child; do
    for extension in txt json; do
        saved="$project_tree/.p207-$role.$extension"
        [ -f "$saved" ] && [ ! -L "$saved" ]
        [ "$(stat -c '%u:%g:%a:%h' "$saved")" = '20001:20001:600:1' ]
        sha=$(sha256sum "$saved")
        printf 'P207_PROJECT_FILE stage=%s %s.%s inode=%s sha256=%s\n' \
            "$coexistence" "$role" "$extension" "$(stat -c '%i' "$saved")" "${sha%% *}"
    done
done
printf 'P203_WORKLOAD_OK\n'
if [ "$coexistence" != fault ]; then wait "$share_pid"; fi
