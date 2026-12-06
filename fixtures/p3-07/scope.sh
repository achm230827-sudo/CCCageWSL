set -eu
umask 077
group=$1
scope=$2
runc=$3
directory=$4
network=$5
network_identity=$6
attached=$7
root=$8
mount --make-rprivate /
mount -o bind "$network" network
[ "$(stat -Lc '%d:%i' network)" = "$network_identity" ]
group_identity=$(stat -c '%d:%i' "$group")
mount -o bind "$group" /sys/fs/cgroup
[ "$(stat -c '%d:%i' /sys/fs/cgroup)" = "$group_identity" ]
mount -t tmpfs -o size=128m,mode=1777,nosuid,nodev,noexec tmpfs scratch
mkdir -m 1777 scratch/.X11-unix
if [ -f test-ca.pem ]; then
    cp test-ca.pem scratch/p307-test-ca.pem
    chmod 0444 scratch/p307-test-ca.pem
fi
scope_cgroup="/sys/fs/cgroup/$scope"
firefox_inode=$(stat -Lc '%d:%i' "$root/usr/lib/firefox/firefox")
xvnc_inode=$(stat -Lc '%d:%i' "$root/usr/bin/Xvnc")
session_inode=$(stat -c '%d:%i' browser-session)

identity() {
    awk '
        $1 == "Uid:" && $2 == 20001 && $3 == 20001 && $4 == 20001 && $5 == 20001 { ok++ }
        $1 == "Gid:" && $2 == 20001 && $3 == 20001 && $4 == 20001 && $5 == 20001 { ok++ }
        $1 == "Groups:" && NF == 1 { ok++ }
        $1 ~ /^Cap(Inh|Prm|Eff|Bnd|Amb):$/ && $2 == "0000000000000000" { ok++ }
        $1 == "NoNewPrivs:" && $2 == 1 { ok++ }
        $1 == "Seccomp:" && $2 == 2 { ok++ }
        END { if (ok != 10) exit 1 }
    ' "/proc/$1/status"
}

attest() {
    supervisor="$1"
    phase=supervisor
    [ "$(stat -Lc '%d:%i' "/proc/$supervisor/exe" 2>/dev/null)" = "$session_inode" ] || return 1
    baseline=$(awk '$1 == "Seccomp_filters:" { print $2 }' "/proc/$supervisor/status" 2>/dev/null)
    [ -n "$baseline" ] || return 1
    mnt=$(readlink "/proc/$supervisor/ns/mnt")
    pidns=$(readlink "/proc/$supervisor/ns/pid")
    ipc=$(readlink "/proc/$supervisor/ns/ipc")
    display=0
    browser=0
    content=0
    extra_filters=0
    phase=members
    for member in $(cat "$scope_cgroup/cgroup.procs" 2>/dev/null); do
        if ! exe=$(stat -Lc '%d:%i' "/proc/$member/exe" 2>/dev/null); then
            if [ ! -d "/proc/$member" ] || grep -Eq '^State:[[:space:]]*[ZX]' "/proc/$member/status"; then continue; fi
            return 1
        fi
        [ "$(readlink "/proc/$member/ns/net")" = "$attached" ] \
            && [ "$(readlink "/proc/$member/ns/mnt")" = "$mnt" ] \
            && [ "$(readlink "/proc/$member/ns/pid")" = "$pidns" ] \
            && [ "$(readlink "/proc/$member/ns/ipc")" = "$ipc" ] \
            && [ "$(cat "/proc/$member/cgroup")" = "0::/${group##*/}/$scope" ] \
            && identity "$member" || return 1
        if [ "$exe" = "$xvnc_inode" ]; then display=$((display + 1)); fi
        if [ "$exe" = "$firefox_inode" ]; then
            if [ "$(awk '$1 == "PPid:" { print $2 }' "/proc/$member/status")" = "$supervisor" ]; then
                browser=$((browser + 1))
                continue
            fi
            filters=$(awk '$1 == "Seccomp_filters:" { print $2 }' "/proc/$member/status" 2>/dev/null)
            if [ -z "$filters" ] || [ "$filters" -le "$baseline" ]; then continue; fi
            extra_filters=$((extra_filters + 1))
            # The Firefox fork server can start a worker without a new exec or command line.
            case "$(cat "/proc/$member/comm")" in
                'Web Content'|'Isolated Web Co'|'file:// Content'|'Privileged Cont'|'WebExtensions')
                    content=$((content + 1))
                    ;;
                *)
                    if tr '\000' '\n' < "/proc/$member/cmdline" | grep -Fxq -- '-contentproc' \
                        && tr '\000' '\n' < "/proc/$member/cmdline" | grep -Fxq -- 'tab'; then
                        content=$((content + 1))
                    fi
                    ;;
            esac
        fi
    done
    phase="roles-display-$display-browser-$browser-content-$content-filters-$extra_filters"
    [ "$display" -eq 1 ] && [ "$browser" -eq 1 ] && [ "$content" -ge 1 ] || return 1
    phase=display-sockets
    [ "$(stat -c '%u:%g:%a' scratch/rfb.sock 2>/dev/null)" = '20001:20001:600' ] || return 1
    awk '$8 == "@/tmp/.X11-unix/X57" || $8 == "@/tmp/rfb.sock" { found++ } END { if (found) exit 1 }' \
        "/proc/$supervisor/net/unix" || return 1
    awk '$4 == "0A" && ($2 ~ /:1745$/ || $2 ~ /:17A9$/) { found++ } END { if (found) exit 1 }' \
        "/proc/$supervisor/net/tcp" "/proc/$supervisor/net/tcp6" || return 1
}

exec 4<&0
"$runc" --root "$directory/state" run --bundle "$directory" --pid-file "$directory/pid" "$scope" <&4 4<&- &
runner=$!
exec 4<&-
verified=0
phase=container
for retry in $(seq 1 180); do
    kill -0 "$runner" 2>/dev/null || break
    if [ -s pid ] && attest "$(cat pid)" 2>/dev/null; then
        # The frame stream is released only after this outer, privileged observation.
        printf 'P307_ATTESTED uid=20001 gid=20001 caps=0 nnp=1 seccomp=2 content-filters=additional private-net-ns=matched unix-rfb=0600\n' >&2
        verified=1
        break
    fi
    sleep 0.1
done

if [ "$verified" -eq 0 ]; then
    printf 'P307_ATTESTATION_FAILED phase=%s\n' "$phase" >&2
    if [ -f "$scope_cgroup/cgroup.kill" ]; then printf '1' > "$scope_cgroup/cgroup.kill"; fi
fi
result=0
wait "$runner" || result=$?
if [ -e "$scope_cgroup" ]; then
    "$runc" --root "$directory/state" delete --force "$scope" </dev/null >&2 || exit 1
fi
[ ! -e "$scope_cgroup" ]
printf 'P307_SCOPE_EMPTY\n' >&2
[ "$verified" -eq 1 ] && [ "$result" -eq 0 ]
