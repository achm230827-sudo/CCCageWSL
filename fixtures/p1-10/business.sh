private_net=$(readlink "/proc/$parent/ns/net")
[ "$private_net" != "$net" ]
[ "$private_net" = "$(readlink "/proc/$child/ns/net")" ]

# Only the fixed relay joins the verified network namespace. No host pipe is handed to runc.
exec 4<&0
relay_mode=$dns_mode
if [ "$dns_mode" = online ]; then relay_mode=permit; fi
nsenter -t "$parent" -n "$run/relay" "$private_net" "$resource" "$generation" "$challenge" "$relay_mode" <&4 4<&- >&3 3>&- &
relay=$!
exec 3>&- 4<&- </dev/null
: > "$run/rootfs/channel.start"

wait_for_probe() {
    for attempt in $(seq 1 200); do
        phase=$(cat "/proc/$child/comm")
        if [ "$phase" = "$1" ]; then
            return 0
        fi
        case "$phase" in
            p110-fail-*)
                printf 'Business probe failed at %s\n' "$phase" >&2
                return 1
                ;;
        esac
        sleep .1
    done
    printf 'Business probe did not reach %s\n' "$1" >&2
    return 1
}

if [ "$dns_mode" = permit ] || [ "$dns_mode" = online ]; then
    wait_for_probe p112-offline
    printf 'P112_DEFAULT_DENIED\n'
fi
wait_for_probe p110-flow-ok
if [ "$dns_mode" = online ]; then
    printf 'P113_PROTECTED_DENIED direct=3 socks-ip=3 socks-name=3 dns=3\n'
fi
printf 'P110_FLOW_VERIFIED\n'
wait "$relay"
wait_for_probe p110-done
observe "$parent" workload
observe "$child" child
printf 'P110_DISCONNECTED no-proxy=blocked\n'
if [ "$dns_mode" != tcp ]; then
    printf 'P111_DNS_OFFLINE no-resolver=reachable\n'
fi
if [ "$dns_mode" = permit ]; then
    printf 'P112_INFLIGHT_DISCARDED\n'
fi
