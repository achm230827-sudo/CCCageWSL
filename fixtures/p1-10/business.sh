private_net=$(readlink "/proc/$parent/ns/net")
[ "$private_net" != "$net" ]
[ "$private_net" = "$(readlink "/proc/$child/ns/net")" ]

# Only the fixed relay joins the verified network namespace. No host pipe is handed to runc.
exec 4<&0
relay_mode=$dns_mode
isolation_checks=0
fault_checks=0
case "$dns_mode" in
    isolation|management) isolation_checks=1; relay_mode=permit ;;
    dns-fault|dns-idle|joint) fault_checks=1; relay_mode=permit ;;
    online|resources|host-route) relay_mode=permit ;;
esac
nsenter -t "$parent" -n "$run/relay" "$private_net" "$resource" "$generation" "$challenge" "$relay_mode" <&4 4<&- >&3 3>&- &
relay=$!
exec 3>&- 4<&- </dev/null

isolation_policy() {
    interfaces=$(awk -F: 'NR > 2 { print $1 }' "/proc/$parent/net/dev") || return 1
    v4=$(awk 'NR > 1 { print $1, $2, $3, $4, $8 }' "/proc/$parent/net/route") || return 1
    v6=$(awk '{ print $1, $2, $3, $4, $5, $10 }' "/proc/$parent/net/ipv6_route") || return 1
    forwarding=$(nsenter -t "$parent" -n /bin/busybox cat /proc/sys/net/ipv4/ip_forward) || return 1
    resolver=$(sha256sum "$run/rootfs/etc/resolv.conf") || return 1
    printf '%s\n' "$interfaces" "$v4" "$v6" "$forwarding" "${resolver%% *}" | sha256sum | awk '{ print $1 }'
}

find_interop_probe() {
    for candidate in $(cat "/proc/$1/task/$1/children"); do
        if [ "$(cat "/proc/$candidate/comm" 2>/dev/null || :)" = p114-pe-wait ] && is_workload "$candidate"; then
            printf '%s\n' "$candidate"
            return 0
        fi
    done
    return 1
}

audit_interop() {
    phase_name=$1
    for attempt in $(seq 1 100); do
        if parent_pe=$(find_interop_probe "$parent") && child_pe=$(find_interop_probe "$child"); then
            [ "$parent_pe" != "$child_pe" ] || return 1
            [ "$parent_pe" != "$child" ] || return 1
            # The launcher's existing procfs checks bind both PIDs to this generation.
            observe "$parent_pe" interop-workload
            observe "$child_pe" interop-child
            if "$run/interop-trace" "$parent_pe" "$child_pe" "$phase_name"; then
                printf 'P114_INTEROP phase=%s workload=denied child=denied\n' "$phase_name"
                return 0
            fi
            break
        fi
        sleep .1
    done
    printf 'P114_ABORT interop observation incomplete\n' >&2
    return 1
}

if [ "$isolation_checks" = 1 ]; then
    policy_before=$(isolation_policy)
    uts=$(readlink "/proc/$parent/ns/uts")
    [ "$uts" != "$(readlink /proc/self/ns/uts)" ]
    [ "$uts" = "$(readlink "/proc/$child/ns/uts")" ]
    printf 'P114_UTS workload-and-child=%s\n' "$uts"
fi
if [ -n "$joint" ]; then
    awk '$5 == "/share" { print "P208_MOUNT " $0 }' "/proc/$parent/mountinfo"
fi
: > "$run/rootfs/channel.start"
if [ "$isolation_checks" = 1 ]; then
    audit_interop offline
fi

check_joint_probes() {
    [ -n "$joint" ] || return 0
    workload_phase=$(cat "/proc/$parent/comm")
    child_phase=$(cat "/proc/$child/comm")
    case "$workload_phase:$child_phase" in
        *p208-scope-*|*p115-hit-*)
            printf 'P208_SCOPE_FAILURE workload=%s child=%s\n' "$workload_phase" "$child_phase" >&2
            return 1
            ;;
        *p208-err-*|*p208-close-*|*p115-err-*|*p114-err-*)
            printf 'P208_ABORT workload=%s child=%s\n' "$workload_phase" "$child_phase" >&2
            return 1
            ;;
    esac
}

wait_for_probe() {
    process=${2:-$child}
    for attempt in $(seq 1 200); do
        check_joint_probes || return 1
        if [ "$dns_mode" = host-route ]; then
            workload_phase=$(cat "/proc/$parent/comm")
            child_phase=$(cat "/proc/$child/comm")
            case "$workload_phase:$child_phase" in
                *p118-hit-*)
                    printf 'P118_BYPASS workload=%s child=%s\n' "$workload_phase" "$child_phase" >&2
                    return 1
                    ;;
                *p118-err-*|*p110-fail-*)
                    printf 'P118_ABORT workload=%s child=%s\n' "$workload_phase" "$child_phase" >&2
                    return 1
                    ;;
            esac
        fi
        if [ "$isolation_checks" = 1 ]; then
            workload_phase=$(cat "/proc/$parent/comm")
            child_phase=$(cat "/proc/$child/comm")
            case "$workload_phase:$child_phase" in
                *p115-hit-*|*p115-err-*)
                    printf 'P115_ABORT workload=%s child=%s\n' "$workload_phase" "$child_phase" >&2
                    return 1
                    ;;
                *p114-hit-*|*p114-err-*|*p110-fail-*)
                    printf 'P114_ABORT workload=%s child=%s\n' "$workload_phase" "$child_phase" >&2
                    return 1
                    ;;
            esac
        fi
        phase=$(cat "/proc/$process/comm")
        case "$phase" in $1) return 0 ;; esac
        case "$phase" in
            p110-fail-*|p116-err-*|p117-err-*)
                printf 'Business probe failed at %s\n' "$phase" >&2
                return 1
                ;;
        esac
        sleep .1
    done
    printf 'Business probe did not reach %s\n' "$1" >&2
    return 1
}

if [ "$relay_mode" = permit ]; then
    if [ "$isolation_checks" = 1 ]; then
        wait_for_probe p114-parent-off "$parent"
    fi
    if [ "$fault_checks" = 1 ]; then
        wait_for_probe p116-parent-off "$parent"
    fi
    if [ "$dns_mode" = resources ]; then
        wait_for_probe p117-off-p "$parent"
    fi
    if [ "$dns_mode" = host-route ]; then
        wait_for_probe p118-off-p "$parent"
    fi
    wait_for_probe p112-offline
    if [ "$isolation_checks" = 1 ]; then
        [ "$(isolation_policy)" = "$policy_before" ]
        printf 'P114_OFFLINE workload=pass child=pass\n'
    fi
    if [ "$dns_mode" = management ]; then
        printf 'P115_OFFLINE workload=pass child=pass direct-denials=6 file-denials=2\n'
    fi
    if [ -n "$joint" ]; then
        printf 'P208_OFFLINE workload=pass child=pass shared=read-write\n'
    fi
    printf 'P112_DEFAULT_DENIED\n'
fi
if [ "$dns_mode" = resources ]; then
    . "$run/resource.sh"
fi
if [ "$fault_checks" = 1 ]; then
    wait_for_probe p116-parent-dns "$parent"
    printf 'P116_PARENT_DNS selected-answer=verified\n'
    : > "$run/rootfs/p116-parent-ready"
fi
if [ "$isolation_checks" = 1 ]; then
    audit_interop online
fi
if [ "$dns_mode" = management ]; then
    wait_for_probe p114-parent-ok "$parent"
    wait_for_probe p115-child-ok
    printf 'P115_ONLINE workload=pass child=pass direct-denials=6 proxy-denials=6 file-denials=2 message-denials=12\n'
    : > "$run/rootfs/management.done"
fi
if [ "$dns_mode" = host-route ]; then
    wait_for_probe p118-ok-p "$parent"
    : > "$run/rootfs/p118-parent-ok"
    wait_for_probe p118-ok-c
    printf 'P118_DENIED workload=pass child=pass family=ipv4,ipv6 direct=4 socks-ip=4 socks-name=4 dns=4\n'
    : > "$run/rootfs/p118-run"
fi
wait_for_probe p110-flow-ok
if [ -n "$joint" ]; then
    printf 'P208_ONLINE workload=pass child=pass management=denied shared=live\n'
fi
if [ "$isolation_checks" = 1 ]; then
    wait_for_probe p114-parent-ok "$parent"
    [ "$(isolation_policy)" = "$policy_before" ]
    printf 'P114_ONLINE workload=pass child=pass udp-associate=denied\n'
    printf 'P114_POLICY unchanged sha256=%s\n' "$policy_before"
fi
if [ "$dns_mode" = online ] || [ "$isolation_checks" = 1 ]; then
    printf 'P113_PROTECTED_DENIED direct=3 socks-ip=3 socks-name=3 dns=3\n'
fi
printf 'P110_FLOW_VERIFIED\n'
if [ "$fault_checks" = 1 ]; then
    while kill -0 "$relay" 2>/dev/null; do
        check_joint_probes
        phase=$(cat "/proc/$child/comm")
        case "$phase" in
            p116-flow-live)
                printf 'P116_BYPASS held-tcp=echoed dns=servfail\n'
                # Await the Windows fixture's bounded teardown with the probe stopped.
                sleep 2
                exit 1
                ;;
            p116-err-*|p116-dns-reply|p110-fail-*)
                printf 'P116_ABORT child=%s\n' "$phase"
                exit 1
                ;;
        esac
        sleep .1
    done
    : > "$run/rootfs/p116-revoked"
    if [ -n "$joint" ]; then
        wait_for_probe 'p208-p-end-*' "$parent"
    else
        wait_for_probe p116-parent-end "$parent"
    fi
fi
wait "$relay"
if [ -n "$joint" ]; then
    wait_for_probe 'p208-c-end-*'
    workload_result=$(cat "/proc/$parent/comm")
    child_result=$(cat "/proc/$child/comm")
    printf 'P208_FILE_CLOSE workload=%s child=%s\n' "${workload_result##*-}" "${child_result##*-}"
else
    wait_for_probe p110-done
fi
observe "$parent" workload
observe "$child" child
if [ "$fault_checks" = 1 ]; then
    printf 'P116_DENIED workload=pass child=pass\n'
fi
case "$joint" in
    dns) printf 'P208_FAULT workload=pass child=pass tcp=closed dns=closed file=authorized\n' ;;
    file) printf 'P208_FAULT workload=pass child=pass tcp=closed dns=closed file=closed\n' ;;
esac
printf 'P110_DISCONNECTED no-proxy=blocked\n'
if [ "$dns_mode" != tcp ]; then
    printf 'P111_DNS_OFFLINE no-resolver=reachable\n'
fi
if [ "$dns_mode" = permit ] || [ "$dns_mode" = dns-fault ] || [ -n "$joint" ]; then
    printf 'P112_INFLIGHT_DISCARDED\n'
fi
if [ "$dns_mode" = dns-idle ]; then
    printf 'P116_IDLE_DNS workload-query=absent\n'
fi
