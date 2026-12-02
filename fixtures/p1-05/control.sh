set -eu
export PATH=/bin:/sbin:/usr/bin:/usr/sbin
umask 077

resource=$1
generation=$2
mode=$3
base=/var/lib/cccagewsl-p105-control
run="$base/$generation"

[ "$(id -u)" = 0 ]
[ "$(cat /etc/cccagewsl-fixture-id)" = "$resource" ]
case "$generation" in
    ""|*[!0-9a-f]*) exit 2 ;;
esac
[ "$(printf '%s' "$generation" | wc -c)" -eq 32 ]
owner="$resource $generation $(readlink /proc/self/ns/mnt) $(readlink /proc/self/ns/pid)"

sample() {
    pid=$(cat "$run/pid")
    case "$pid" in ""|*[!0-9]*) exit 1 ;; esac
    set -- $(cat "/proc/$pid/task/$pid/children")
    [ "$#" -eq 1 ]
    executable=$(stat -c '%d:%i' "$run/control")
    for task in "$pid" "$1"; do
        [ "$(stat -Lc '%d:%i' "/proc/$task/exe")" = "$executable" ]
        awk '
            /^(Uid|Gid):/ { if ($2 != 20001 || $3 != 20001 || $4 != 20001 || $5 != 20001) exit 1; checked++ }
            /^NoNewPrivs:/ { if ($2 != 1) exit 1; checked++ }
            END { if (checked != 3) exit 1 }
        ' "/proc/$task/status"
        [ "$(readlink "/proc/$task/ns/net")" = "$(readlink /proc/self/ns/net)" ]
    done
    if grep -q '^CONTROL_FAILED$' "$run/events"; then
        printf 'Control connection or DNS failed\n' >&2
        exit 1
    fi
    grep -m 1 "^ENDPOINTS $generation " "$run/events"
    grep '^CONTROL tick=' "$run/events" | tail -n 1
    printf 'CONTROL_NET %s\n' "$(readlink "/proc/$pid/ns/net")"
    settings=$(sha256sum /etc/wsl.conf /etc/resolv.conf /etc/hosts)
    signature=$(printf '%s\n' "$settings" | sha256sum)
    printf 'CONTROL_CONFIG sha256=%s\n' "${signature%% *}"
    printf 'PRODUCT_HITS %s\n' "$(grep -c '^PRODUCT_HIT ' "$run/events" || :)"
    if [ -f "$run/protected.sh" ]; then
        . "$run/protected.sh"
        sample_protected
    fi
}

case "$mode" in
    start|start-online)
        mkdir -p "$base"
        [ ! -L "$base" ]
        [ "$(stat -c '%u:%g:%a' "$base")" = '0:0:700' ]
        [ "$(stat -c '%d' "$base")" = "$(stat -c '%d' /)" ]
        mkdir "$run"
        printf '%s\n' "$owner" > "$run/owner"
        tar -xf - -C "$run"
        cd "$run"
        printf '%s  control\n' "$4" | sha256sum -c - >/dev/null
        ./control "$generation" < /dev/null > events 2>&1 &
        printf '%s\n' "$!" > pid
        if [ "$mode" = start-online ]; then
            . "$run/protected.sh"
            start_protected "$5"
        fi
        for attempt in $(seq 1 60); do
            if grep -q '^CONTROL tick=' events; then
                sample
                exit 0
            fi
            if ! kill -0 "$(cat pid)" 2>/dev/null; then
                cat events >&2
                exit 1
            fi
            sleep .1
        done
        cat events >&2
        exit 1
        ;;
    sample)
        [ "$(cat "$run/owner")" = "$owner" ]
        sample
        ;;
    stop)
        [ "$(cat "$run/owner")" = "$owner" ]
        printf 'OWNED %s\n' "$generation"
        ;;
    *) exit 2 ;;
esac
