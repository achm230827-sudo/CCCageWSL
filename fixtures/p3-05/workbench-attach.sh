set -eu
export PATH=/bin:/sbin:/usr/bin:/usr/sbin
umask 077

resource=$1
generation=$2
ticket=$3
bundle_size=$4
run="/var/lib/cccagewsl-p104/$generation"
group="/sys/fs/cgroup/cccage-p104-$generation"

[ "$(id -u)" = 0 ]
[ "$(cat /etc/cccagewsl-fixture-id)" = "$resource" ]
for identifier in "$generation" "$ticket"; do
    case "$identifier" in *[!0-9a-f]*|"") exit 2 ;; esac
    [ "$(printf '%s' "$identifier" | wc -c)" -eq 32 ]
done
case "$bundle_size" in *[!0-9]*|"") exit 2 ;; esac
[ "$bundle_size" -gt 0 ] && [ "$bundle_size" -le 16777216 ]

outside_net=$(readlink /proc/self/ns/net)
outside_mount=$(readlink /proc/self/ns/mnt)
outside_pid=$(readlink /proc/self/ns/pid)
outside_ipc=$(readlink /proc/self/ns/ipc)
[ "$(cat "$run/owner")" = "$resource $generation $outside_mount $outside_pid" ]
parent=$(cat "$run/pid")
case "$parent" in *[!0-9]*|"") exit 2 ;; esac
attached_net=$(readlink "/proc/$parent/ns/net")
[ "$attached_net" != "$outside_net" ]
network_identity=$(stat -Lc '%d:%i' "/proc/$parent/ns/net")

verify_workbench_parent() {
    [ "$(cat "/proc/$parent/cgroup")" = "0::/cccage-p104-$generation/container" ] &&
    [ "$(stat -Lc '%d:%i' "/proc/$parent/exe")" = "$(stat -c '%d:%i' "$run/rootfs/workload")" ] &&
    [ "$(readlink "/proc/$parent/ns/net")" = "$attached_net" ] &&
    [ "$(stat -Lc '%d:%i' "/proc/$parent/ns/net")" = "$network_identity" ]
}
verify_workbench_parent
