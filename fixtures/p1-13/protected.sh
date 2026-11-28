lan_address=192.0.2.13

serve_lan() {
    parent_net=$1
    generation=$2
    server_net=$(readlink /proc/self/ns/net)
    [ "$server_net" != "$parent_net" ]
    ip link add p113server type veth
    # BusyBox assigns a peer name. Find it within this freshly created namespace.
    peer=$(ip -o link show | awk -F': ' '$2 !~ /^lo(@|$)/ && $2 !~ /^p113server(@|$)/ { sub(/@.*/, "", $2); print $2 }')
    case "$peer" in ""|*[!a-zA-Z0-9_-]*) exit 1 ;; esac
    ip link set "$peer" name p113client

    unshare -n setsid sleep 600 &
    client=$!
    for attempt in $(seq 1 50); do
        client_net=$(readlink "/proc/$client/ns/net" || :)
        [ -z "$client_net" ] || [ "$client_net" = "$server_net" ] || break
        sleep .1
    done
    [ -n "$client_net" ]
    [ "$client_net" != "$parent_net" ]
    [ "$client_net" != "$server_net" ]
    ip link set p113client netns "$client"
    ip addr add "$lan_address/30" dev p113server
    ip link set p113server up
    nsenter -t "$client" -n ip addr add 192.0.2.14/30 dev p113client
    nsenter -t "$client" -n ip link set p113client up
    server_default=$(ip -4 route show default)
    client_default=$(nsenter -t "$client" -n ip -4 route show default)
    [ -z "$server_default" ]
    [ -z "$client_default" ]
    printf '%s\n' "$client" > protected-lan-client.pid
    exec ./protected serve "$lan_address" "$generation"
}

start_protected() {
    cd "$run"
    printf '%s  protected\n' "$1" | sha256sum -c - >/dev/null
    ./protected serve 127.0.0.1 "$generation" < /dev/null > protected-wsl.events 2>&1 &
    printf '%s\n' "$!" > protected-wsl.pid
    unshare -n /bin/busybox ash -euc '. ./protected.sh; serve_lan "$@"' cccage-p113 \
        "$(readlink /proc/self/ns/net)" "$generation" < /dev/null > protected-lan.events 2>&1 &
    printf '%s\n' "$!" > protected-lan.pid
    for attempt in $(seq 1 80); do
        if grep -q '^READY ' protected-wsl.events && grep -q '^READY ' protected-lan.events; then
            return 0
        fi
        if ! kill -0 "$(cat protected-lan.pid)" 2>/dev/null || ! kill -0 "$(cat protected-wsl.pid)" 2>/dev/null; then
            cat protected-wsl.events protected-lan.events >&2
            return 1
        fi
        sleep .1
    done
    cat protected-wsl.events protected-lan.events >&2
    return 1
}

sample_protected() {
    wsl_pid=$(cat "$run/protected-wsl.pid")
    lan_pid=$(cat "$run/protected-lan.pid")
    client_pid=$(cat "$run/protected-lan-client.pid")
    ordinary_net=$(readlink /proc/self/ns/net)
    lan_net=$(readlink "/proc/$lan_pid/ns/net") || { echo 'The protected LAN listener exited.' >&2; return 1; }
    client_net=$(readlink "/proc/$client_pid/ns/net") || { echo 'The protected LAN client namespace exited.' >&2; return 1; }
    [ "$(readlink "/proc/$wsl_pid/ns/net")" = "$ordinary_net" ]
    [ "$lan_net" != "$ordinary_net" ]
    [ "$client_net" != "$ordinary_net" ]
    [ "$client_net" != "$lan_net" ]
    executable=$(stat -c '%d:%i' "$run/protected")
    for task in "$wsl_pid" "$lan_pid"; do
        [ "$(stat -Lc '%d:%i' "/proc/$task/exe")" = "$executable" ]
    done
    wsl_port=$(sed -n 's/^READY //p' "$run/protected-wsl.events")
    lan_port=$(sed -n 's/^READY //p' "$run/protected-lan.events")
    timeout 4 "$run/protected" check 127.0.0.1 "$generation" "$wsl_port" \
        || { echo 'The protected WSL listener did not return its control marker.' >&2; return 1; }
    timeout 4 nsenter -t "$client_pid" -n "$run/protected" check "$lan_address" "$generation" "$lan_port" \
        || { echo 'The protected LAN listener did not return its control marker.' >&2; return 1; }
    printf 'P113_ENDPOINTS %s %s\n' "$wsl_port" "$lan_port"
    printf 'P113_NAMESPACES wsl=%s lan=%s lanClient=%s\n' "$ordinary_net" "$lan_net" "$client_net"
    for endpoint in wsl lan; do
        events="$run/protected-$endpoint.events"
        accepted=$(grep -c '^ACCEPT$' "$events")
        controls=$(grep -c '^CONTROL$' "$events")
        printf 'P113_PROTECTED %s accepted=%s control=%s\n' "$endpoint" "$accepted" "$controls"
        [ "$accepted" -eq "$controls" ]
    done
}
