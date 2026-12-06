set -eu
export PATH=/bin:/sbin:/usr/bin:/usr/sbin
umask 077

resource=$1
generation=$2
mode=$3
base=/var/lib/cccagewsl-p104
run="$base/$generation"
group="/sys/fs/cgroup/cccage-p104-$generation"

[ "$(id -u)" = 0 ]
[ "$(cat /etc/cccagewsl-fixture-id)" = "$resource" ]
case "$generation" in
    ""|*[!0-9a-f]*) exit 2 ;;
esac
[ "$(printf '%s' "$generation" | wc -c)" -eq 32 ]

net=$(readlink /proc/self/ns/net)
mnt=$(readlink /proc/self/ns/mnt)
pidns=$(readlink /proc/self/ns/pid)
ipc=$(readlink /proc/self/ns/ipc)
owner="$resource $generation $mnt $pidns"

scoped_runc() {
    unshare -m /bin/busybox ash -c '
        set -eu
        mount --make-rprivate /
        identity=$(stat -c "%d:%i" "$1")
        mount -o bind "$1" /sys/fs/cgroup
        [ "$(stat -c "%d:%i" /sys/fs/cgroup)" = "$identity" ]
        run=$2
        shift 2
        exec "$run/runc" --root "$run/runc-state" --log "$run/runc.log" "$@"
    ' cccage-cgroup "$group" "$run" "$@"
}

retire_cgroup() {
    if [ -d "$run/runc-state/$generation" ]; then
        scoped_runc delete --force "$generation" </dev/null || return 1
    fi
    if [ -d "$group" ]; then
        rmdir "$group"
    fi
}

if [ "$mode" = stop ]; then
    [ "$(cat "$run/owner")" = "$owner" ]
    retire_cgroup
    if [ -f "$run/project-active" ]; then sync -f "$run"; fi
    printf 'OWNED %s\n' "$generation"
    exit 0
fi

workflow=0
coexistence=
joint=
case "$mode" in
    normal|workbench|workbench-project|namespace|identity|handles|channels|business|directory|sharing|project|project-probe|project-check|project-create|project-import|project-export) ;;
    *) exit 2 ;;
esac
if [ "$mode" = sharing ]; then
    mount --make-rprivate /
    [ "$(awk '$5 == "/" && / shared:/ { print $5 }' /proc/self/mountinfo)" = "" ]
fi
mkdir -p "$base"
[ ! -L "$base" ]
[ "$(stat -c '%u:%g:%a' "$base")" = '0:0:700' ]
[ "$(stat -c '%d' "$base")" = "$(stat -c '%d' /)" ]
mkdir "$run"
printf '%s\n' "$owner" > "$run/owner"
case "$mode" in
    project-check|project-create|project-import|project-export) transfer_project "$4"; exit 0 ;;
    project|project-probe|workbench-project)
        select_project "$7"
        check_project_tree
        project_inode=$(stat -c '%d:%i' "$project_tree")
        : > "$run/project-active"
        printf 'PROJECT_MOUNT %s ext4 inode=%s\n' "$project_id" "${project_inode#*:}"
        ;;
esac
if [ "$mode" = business ] || [ "$mode" = directory ] || [ "$mode" = sharing ]; then
    [ ! -t 0 ] && [ ! -t 1 ]
    exec 3>&1 1>&2
    relay_digest=$7
    bundle_size=$8
    challenge=$9
    case "$bundle_size" in ""|*[!0-9]*) exit 2 ;; esac
    [ "$bundle_size" -gt 0 ] && [ "$bundle_size" -le 33554432 ]
    if [ "$mode" = business ]; then
        protected_port=${10}
        control_port=${11}
        dns_mode=${12}
        case "$dns_mode" in tcp|dns|permit|online|isolation|management|dns-fault|dns-idle|resources|host-route|joint) ;; *) exit 2 ;; esac
        if [ "$dns_mode" = joint ]; then
            [ "$#" -eq 14 ]
            joint=${14}
            case "$joint" in dns|file) ;; *) exit 2 ;; esac
        fi
        for number in "$protected_port" "$control_port"; do
            case "$number" in ""|*[!0-9]*) exit 2 ;; esac
            [ "$number" -gt 0 ] && [ "$number" -le 65535 ]
        done
    else
        if [ "$mode" = sharing ] && [ "$#" -eq 11 ] && [ "${11}" = workflow ]; then
            workflow=1
        elif [ "$mode" = sharing ] && [ "$#" -eq 13 ] && [ "${11}" = coexistence ]; then
            coexistence=${13}
            case "$coexistence" in save|revoke|fault|restore) ;; *) exit 2 ;; esac
        else
            [ "$#" -eq 10 ]
        fi
        directory_digest=${10}
    fi
    case "$challenge" in ""|*[!0-9a-f]*) exit 2 ;; esac
    [ "${#challenge}" -eq 32 ]
    head -c "$bundle_size" > "$run/package.tar"
    [ "$(stat -c '%s' "$run/package.tar")" -eq "$bundle_size" ]
    tar -xf "$run/package.tar" -C "$run"
    rm "$run/package.tar"
else
    tar -xf - -C "$run"
fi

cd "$run"
printf '%s  runc\n%s  gate\n%s  workload\n' "$4" "$5" "$6" | sha256sum -c - >/dev/null
./runc --version
mkdir -p rootfs/dev rootfs/proc
chmod 0755 rootfs rootfs/dev rootfs/proc
mv gate workload rootfs/
chmod 0555 rootfs/gate rootfs/workload
gate_mode=$mode
if [ "$mode" = workbench ]; then gate_mode=normal; fi
if [ "$mode" = project ] || [ "$mode" = project-probe ] || [ "$mode" = workbench-project ]; then
    mkdir -m 0755 rootfs/project
    gate_mode=project
fi
if [ "$mode" = directory ]; then
    printf '%s  relay\n%s  directory-inputs\n' "$relay_digest" "$directory_digest" | sha256sum -c -
    mv directory-inputs rootfs/
    chmod 0444 rootfs/directory-inputs
fi
if [ "$mode" = sharing ]; then
    printf '%s  sharefs\n%s  directory-inputs\n' "$relay_digest" "$directory_digest" | sha256sum -c -
    mkdir -m 0755 rootfs/share
    share_source="$run/windows"
    mkdir "$share_source"
    if [ "$workflow" = 1 ]; then
        prepare_workflow
        gate_mode=sharing-workflow
    fi
    if [ -n "$coexistence" ]; then
        select_project "${12}"
        check_project_tree
        project_inode=$(stat -c '%d:%i' "$project_tree")
        mkdir -m 0755 rootfs/project
        printf '%s\n' "$coexistence" > rootfs/coexistence.phase
        chmod 0444 rootfs/coexistence.phase
        printf '%s\n' "$coexistence" > "$run/p207-transient"
        gate_mode=coexistence
        printf 'P207_PROJECT stage=%s ext4 inode=%s\n' "$coexistence" "${project_inode#*:}"
    fi
fi
if [ "$mode" = business ]; then
    printf '%s  relay\n' "$relay_digest" | sha256sum -c - >/dev/null
    printf '%s %s\n' "$protected_port" "$control_port" > rootfs/probe-port
    chmod 0444 rootfs/probe-port
    if [ "$dns_mode" = online ] || [ "$dns_mode" = isolation ] || [ "$dns_mode" = management ] || [ -n "$joint" ]; then
        lan_port=${13}
        case "$lan_port" in ""|*[!0-9]*) exit 2 ;; esac
        [ "$lan_port" -gt 1024 ] && [ "$lan_port" -le 65535 ]
        printf '%s\n' "$lan_port" > rootfs/lan-port
        chmod 0444 rootfs/lan-port
    fi
    if [ "$dns_mode" = isolation ] || [ "$dns_mode" = management ]; then
        sha256sum -c isolation.sha256
        mv windows-marker.exe isolation-endpoints rootfs/
        chmod 0555 rootfs/windows-marker.exe
        chmod 0444 rootfs/isolation-endpoints
    fi
    if [ "$dns_mode" = isolation ] || [ "$dns_mode" = management ] || [ -n "$joint" ]; then
        awk '
            /^\[/ { section=$0 }
            section == "[interop]" && /^enabled=false$/ { disabled++ }
            section == "[interop]" && /^appendWindowsPath=false$/ { disabled++ }
            section == "[automount]" && /^enabled=false$/ { disabled++ }
            section == "[automount]" && /^mountFsTab=false$/ { disabled++ }
            END { if (disabled != 4) exit 1 }
        ' /etc/wsl.conf
        printf 'P114_WSL_CONFIG interop=off automount=off\n'
    fi
    if [ "$dns_mode" = management ] || [ -n "$joint" ]; then
        sha256sum -c management.sha256
        mv management-inputs rootfs/
        chmod 0444 rootfs/management-inputs
    fi
    if [ "$dns_mode" = host-route ]; then
        sha256sum -c host-route.sha256
        mv host-route-inputs rootfs/
        chmod 0444 rootfs/host-route-inputs
    fi
    if [ "$dns_mode" = dns-idle ]; then
        : > rootfs/p116-idle-dns
    fi
    if [ "$dns_mode" = resources ]; then
        p117_input="$base/p117-input"
        [ ! -L "$p117_input" ]
        p117_state=retained
        if [ ! -e "$p117_input" ]; then
            (set -C; dd if=/dev/zero bs=65536 count=64 > "$p117_input" 2>/dev/null)
            chmod 0444 "$p117_input"
            p117_state=created
        fi
        [ "$(stat -c '%u:%g:%a:%s' "$p117_input")" = '0:0:444:4194304' ]
        p117_hash=$(sha256sum "$p117_input")
        [ "${p117_hash%% *}" = bb9f8df61474d25e71fa00722318cd387396ca1736605e1248821cc0de3d3af8 ]
        ln "$p117_input" rootfs/p117-input
        printf 'P117_INPUT %s inode=%s bytes=4194304 sha256=%s\n' "$p117_state" "$(stat -c '%i' "$p117_input")" "${p117_hash%% *}"
    fi
    if [ "$dns_mode" != tcp ]; then
        mkdir -m 0755 rootfs/etc
        printf 'nameserver 127.0.0.1\noptions ndots:1 timeout:2 attempts:1\n' > rootfs/etc/resolv.conf
        chmod 0444 rootfs/etc/resolv.conf
        gate_mode=business-dns
    fi
    if [ -n "$joint" ]; then
        mount --make-rprivate /
        [ "$(awk '$5 == "/" && / shared:/ { print $5 }' /proc/self/mountinfo)" = "" ]
        mkdir -m 0755 rootfs/share
        share_source="$run/windows"
        mkdir "$share_source"
        if [ "$joint" = file ]; then : > rootfs/p208-file-fault; fi
        gate_mode=joint
    fi
fi
offline=0
if [ -f offline.config ]; then
    printf '%s  offline.config\n' "$7" | sha256sum -c - >/dev/null
    chmod 0444 offline.config
    mv offline.config rootfs/
    offline=1
fi
: > gate.log
chmod 0200 gate.log
logid=$(stat -c '%d:%i' gate.log)
sed -e "s/@NET@/$net/" -e "s/@MNT@/$mnt/" -e "s/@PID@/$pidns/" -e "s/@IPC@/$ipc/" \
    -e "s/@CHECK@/$gate_mode/" -e "s/@LOG@/$logid/" \
    -e "s|@PROJECT_SOURCE@|${project_tree:-}|" -e "s/@PROJECT_INODE@/${project_inode:-}/" \
    -e "s|@SHARE_SOURCE@|${share_source:-}|" config.template > config.json

input=/dev/null
if [ "$mode" = handles ]; then
    printf 'synthetic descriptor\n' > descriptor-test
    input="$run/descriptor-test"
fi
if [ "$mode" = channels ]; then
    mkdir rootfs/run
fi

controllers=$(cat /sys/fs/cgroup/cgroup.subtree_control)
mkdir "$group"
keep=0
share_pid=
retire_share() {
    if [ -f "$run/share-ready" ]; then umount "$share_source" || return 1; fi
    if [ -n "$share_pid" ]; then wait "$share_pid" 2>/dev/null || :; fi
}
trap 'result=$?; [ "$keep" = 1 ] || retire_cgroup || result=1; retire_share || result=1; exit "$result"' EXIT
if [ -n "$coexistence" ]; then trap finish_coexistence EXIT; fi
if [ "$mode" = sharing ]; then
    exec 4<&0
    "$run/sharefs" "$share_source" "$run/share-ready" "$resource" "$generation" "$challenge" "$run/directory-inputs" <&4 4<&- >&3 3>&- &
    share_pid=$!
    exec 3>&- 4<&- </dev/null
    for attempt in $(seq 1 80); do
        [ ! -f "$run/share-ready" ] || break
        kill -0 "$share_pid" 2>/dev/null || exit 1
        sleep .1
    done
    [ -f "$run/share-ready" ]
fi
if [ -n "$joint" ]; then
    printf '%s\n' "$$" > "$run/joint-owner"
    for attempt in $(seq 1 100); do
        [ ! -f "$run/share-ready" ] || break
        sleep .1
    done
    [ -f "$run/share-ready" ]
fi
if ! scoped_runc run --bundle "$run" --detach --pid-file "$run/pid" "$generation" < "$input" > gate.log 2>&1; then
    cat gate.log
    if [ -f runc.log ]; then tail -n 10 runc.log; fi
    exit 1
fi
[ "$(cat /sys/fs/cgroup/cgroup.subtree_control)" = "$controllers" ]
printf 'CGROUP shared controllers unchanged\n'

workload=$(stat -c '%d:%i' rootfs/workload)
parent=$(cat pid)
case "$parent" in ""|*[!0-9]*) exit 1 ;; esac
is_workload() {
    [ "$(stat -Lc '%d:%i' "/proc/$1/exe" 2>/dev/null || :)" = "$workload" ]
}

child=
for attempt in $(seq 1 80); do
    if grep -q '^REFUSED ' gate.log; then
        if is_workload "$parent"; then
            printf 'Unexpected workload process after a guard refusal\n' >&2
            exit 1
        fi
        cat gate.log
        exit 1
    fi
    if is_workload "$parent"; then
        set -- $(cat "/proc/$parent/task/$parent/children")
        if [ "$#" -eq 1 ] && is_workload "$1"; then
            if [ "$offline" = 1 ]; then
                parent_probe=$(cat "/proc/$parent/comm")
                child_probe=$(cat "/proc/$1/comm")
                case "$parent_probe $child_probe" in
                    *p105-hit-*|*p105-err-*)
                        printf 'OFFLINE_PROBE_FAILED %s %s\n' "$parent_probe" "$child_probe" >&2
                        exit 1
                        ;;
                    'p105-denied-8 p105-denied-8') ;;
                    *) sleep .1; continue ;;
                esac
            fi
            if [ "$mode" = project-probe ]; then
                parent_probe=$(cat "/proc/$parent/comm")
                child_probe=$(cat "/proc/$1/comm")
                case "$parent_probe $child_probe" in
                    'p201-written p201-written'|'p201-retained p201-retained'|'p206-written p206-written'|'p206-retained p206-retained') ;;
                    *p201-boundary*)
                        printf 'PROJECT_BOUNDARY_FAILED %s %s\n' "$parent_probe" "$child_probe" >&2
                        exit 1
                        ;;
                    *p201-bad-seed*|*p201-io-error*)
                        printf 'PROJECT_PROBE_FAILED %s %s\n' "$parent_probe" "$child_probe" >&2
                        exit 1
                        ;;
                    *) sleep .1; continue ;;
                esac
            fi
            child=$1
            break
        fi
    fi
    sleep .1
done
if [ -z "$child" ]; then
    cat gate.log
    tail -n 10 runc.log
    printf 'The expected workload and child did not stay running\n' >&2
    exit 1
fi
case "$mode" in normal|workbench|workbench-project|business|directory|sharing|project|project-probe) ;; *) exit 1 ;; esac
grep -Fx 'VERIFIED namespaces identity handles channels' gate.log

observe() {
    task=$1
    label=$2
    awk '
      /^Uid:/ {print; if ($2 != 20001 || $3 != 20001 || $4 != 20001 || $5 != 20001) exit 1; count++}
      /^Gid:/ {print; if ($2 != 20001 || $3 != 20001 || $4 != 20001 || $5 != 20001) exit 1; count++}
      /^Groups:/ {print; if (NF != 1) exit 1; count++}
      /^Cap(Inh|Prm|Eff|Bnd|Amb):/ {print; if ($2 != "0000000000000000") exit 1; count++}
      /^NoNewPrivs:/ {print; if ($2 != 1) exit 1; count++}
      /^Seccomp:/ {print; if ($2 != 2) exit 1; count++}
      /^NSpid:/ {print}
      END {if (count != 10) exit 1}
    ' "/proc/$task/status"
    [ "$(cat "/proc/$task/cgroup")" = "0::/cccage-p104-$generation/container" ]
    printf 'TASK %s %s ' "$label" "$task"
    for ns in net mnt pid ipc; do
        actual=$(readlink "/proc/$task/ns/$ns")
        outside=$(readlink "/proc/self/ns/$ns")
        [ "$actual" != "$outside" ]
        [ "$actual" = "$(readlink "/proc/$parent/ns/$ns")" ]
        printf '%s ' "$actual"
    done
    set -- /proc/"$task"/fd/*
    [ "$#" -eq 3 ]
    for fd in 0 1 2; do
        [ "$(readlink "/proc/$task/fd/$fd")" = /dev/null ]
    done
    printf 'fds=0,1,2:null\n'
    if [ "$offline" = 1 ] || [ "$mode" = workbench ] || [ "$mode" = business ] || [ "$mode" = directory ] || [ "$mode" = sharing ] || [ "$gate_mode" = project ]; then
        userns=$(readlink "/proc/$task/ns/user")
        [ "$userns" = "$(readlink /proc/self/ns/user)" ]
        printf 'IDMAP %s %s' "$label" "$userns"
        for kind in uid gid; do
            mapped=$(awk '20001 >= $1 && 20001 - $1 < $3 {print $2 + 20001 - $1}' "/proc/$task/${kind}_map")
            [ "$mapped" = 20001 ]
            printf ' %s=20001:%s' "$kind" "$mapped"
        done
        printf '\n'
    fi
}
printf 'OUTSIDE %s %s %s %s\n' "$net" "$mnt" "$pidns" "$ipc"
observe "$parent" workload
observe "$child" child
if [ "$workflow" = 1 ]; then
    awk '$5 == "/work" { print "P205_WORK_MOUNT " $0 }' "/proc/$parent/mountinfo"
fi
if [ "$offline" = 1 ]; then
    printf 'OFFLINE_PROBE workload=8:EPERM child=8:EPERM\n'
fi
if [ "$mode" = project-probe ]; then
    printf 'PROJECT_BOUNDARY workload=closed child=closed\n'
    for role in workload child; do
        if [ "$role" = workload ]; then state=$parent_probe; else state=$child_probe; fi
        saved="$project_tree/.p201-$role"
        [ "$(stat -c '%u:%g:%a:%h' "$saved")" = '20001:20001:600:1' ]
        sha=$(sha256sum "$saved")
        printf 'PROJECT_FILE %s %s inode=%s sha256=%s\n' "$role" "${state#*-}" "$(stat -c '%i' "$saved")" "${sha%% *}"
        case "$state" in
            p206-*)
                config="$project_tree/.p206-$role.json"
                [ -f "$config" ] && [ ! -L "$config" ]
                [ "$(stat -c '%u:%g:%a:%h' "$config")" = '20001:20001:600:1' ]
                sha=$(sha256sum "$config")
                printf 'PROJECT_CONFIG %s %s inode=%s sha256=%s\n' "$role" "${state#*-}" "$(stat -c '%i' "$config")" "${sha%% *}"
                ;;
        esac
    done
fi
if [ "$mode" = business ]; then
    printf 'READY %s\n' "$generation"
    . "$run/business.sh"
    exit 0
fi
if [ "$mode" = directory ] || [ "$mode" = sharing ]; then
    printf 'READY %s\n' "$generation"
    . "$run/directory.sh"
    exit 0
fi
if [ "$mode" = workbench ] || [ "$mode" = workbench-project ]; then
    # Reserve the DNS and SOCKS listeners in this generation's private network.
    [ "$(readlink "/proc/$parent/ns/net")" != "$net" ]
    nsenter -t "$parent" -n /bin/busybox sysctl -w net.ipv4.ip_unprivileged_port_start=1081 >/dev/null
fi
keep=1
printf 'READY %s\n' "$generation"
if [ "$mode" = workbench ] || [ "$mode" = workbench-project ]; then
    expected_group="0::/cccage-p104-$generation/container"
    while is_workload "$parent" && is_workload "$child" &&
        [ "$(cat "/proc/$parent/cgroup" 2>/dev/null || :)" = "$expected_group" ] &&
        [ "$(cat "/proc/$child/cgroup" 2>/dev/null || :)" = "$expected_group" ]; do
        sleep 1
    done
    printf 'WORKBENCH_GUARD_LOST\n' >&2
    exit 1
fi
