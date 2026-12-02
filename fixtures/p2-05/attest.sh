attest() {
    /bin/busybox awk '
        /^Uid:|^Gid:/ { if ($2 != 20001 || $3 != 20001 || $4 != 20001 || $5 != 20001) exit 1; checks++ }
        /^Groups:/ { if (NF != 1) exit 1; checks++ }
        /^Cap(Inh|Prm|Eff|Bnd|Amb):/ { if ($2 != "0000000000000000") exit 1; checks++ }
        /^NoNewPrivs:/ { if ($2 != 1) exit 1; checks++ }
        /^Seccomp:/ { if ($2 != 2) exit 1; checks++ }
        END { if (checks != 10) exit 1 }
    ' "/proc/$$/status"
    for ns in net mnt pid ipc; do
        [ "$(/bin/busybox readlink "/proc/$$/ns/$ns")" = "$(/bin/busybox readlink "/proc/1/ns/$ns")" ] || return 1
    done
    [ "$(/bin/busybox cat "/proc/$$/cgroup")" = "$(/bin/busybox cat /proc/1/cgroup)" ] || return 1
    printf 'P205_LINUX_IDENTITY %s uid=20001 gid=20001 caps=0 noNewPrivs=1 seccomp=2 namespaces=matched cgroup=matched\n' "$1"
}
