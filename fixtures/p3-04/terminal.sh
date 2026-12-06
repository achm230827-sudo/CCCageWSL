exec 3>&1 1>&2
directory="$run/terminal"
storage=$5
selection=$6
claude_build=$7
claude_fixture=$8
claude_handoff=
claude_runtime=
claude_profile=
claude_inode=-
project_tree=
project_inode=-
share_source=
case "$storage" in
    None) [ "$selection" = - ] ;;
    Linux)
        select_project "$selection"
        check_project_tree
        project_inode=$(stat -c '%d:%i' "$project_tree")
        ;;
    Windows)
        case "$selection" in *[!0-9a-f]*|"") exit 2 ;; esac
        [ "${#selection}" -eq 32 ]
        share_source="$run/workbench-share/windows"
        ;;
    *) exit 2 ;;
esac

mkdir "$directory"
cleanup() {
    result=$?
    if [ ! -e "$group/terminal-$ticket" ] && [ "$(stat -c '%u:%g:%a' "$directory")" = '0:0:700' ]; then
        cd /
        rm -rf -- "$directory" || result=1
    else
        result=1
    fi
    exit "$result"
}
trap cleanup EXIT
cd "$directory"
head -c "$bundle_size" > bundle.tar
[ "$(stat -c '%s' bundle.tar)" -eq "$bundle_size" ]
tar -xf bundle.tar
rm bundle.tar
sha256sum -c checksums
chmod 0500 broker
mkdir -p rootfs/bin rootfs/lib rootfs/etc rootfs/proc rootfs/dev rootfs/tmp pts
chmod 0755 rootfs rootfs/bin rootfs/lib rootfs/etc rootfs/proc rootfs/dev rootfs/tmp
if [ "$storage" = Linux ]; then mkdir -m 0755 rootfs/project; fi
if [ "$storage" = Windows ]; then mkdir -m 0755 rootfs/share; fi
mv gate rootfs/gate
cp /bin/busybox rootfs/bin/
cp -L /lib/ld-musl-x86_64.so.1 rootfs/lib/ld-musl-x86_64.so.1
ln -s ld-musl-x86_64.so.1 rootfs/lib/libc.musl-x86_64.so.1
chmod 0555 rootfs/gate rootfs/bin/busybox rootfs/lib/ld-musl-x86_64.so.1
printf 'nameserver 127.0.0.1\noptions ndots:1 timeout:2 attempts:1\n' > rootfs/etc/resolv.conf
chmod 0444 rootfs/etc/resolv.conf
for applet in sh id tty stty sleep printf cat pwd ls uname ps env true false mkdir rmdir touch head tail grep sort wc cut tr date clear seq rm mv readlink stat nc nslookup wget; do
    ln -s busybox "rootfs/bin/$applet"
done
for probe in proxy-probe preview-probe p308-oauth-fixture; do
    if [ -f "$probe" ]; then
        mv "$probe" rootfs/bin/
        chmod 0555 "rootfs/bin/$probe"
    fi
done
if [ "$claude_build" != - ]; then
    select_claude_store "$claude_build"
    check_claude_store
    if [ "$claude_fixture" != - ]; then
        case "$claude_fixture" in *[!0-9a-f]*|"") exit 2 ;; esac
        [ "${#claude_fixture}" -eq 32 ]
        claude_profile="$claude_store/test-$claude_fixture"
        if [ ! -e "$claude_profile" ]; then
            mkdir "$claude_profile"
            chown 20001:20001 "$claude_profile"
        fi
    fi
    check_claude_runtime
    prepare_claude_handoff
    claude_inode=$(stat -c '%d:%i' "$claude_profile")
    mkdir -m 0755 rootfs/claude rootfs/claude-runtime rootfs/claude-login
    mv claude cccage-claude-open rootfs/bin/
    chmod 0555 rootfs/bin/claude rootfs/bin/cccage-claude-open
    ln -s cccage-claude-open rootfs/bin/xdg-open
    ln -s /claude-runtime/bin/bash rootfs/bin/bash
    printf '%s\n' '/lib:/claude-runtime/lib:/claude-runtime/usr/lib' > rootfs/etc/ld-musl-x86_64.path
    chmod 0444 rootfs/etc/ld-musl-x86_64.path
fi
: > network
sed -e "s/@NET@/$outside_net/" -e "s/@MNT@/$outside_mount/" \
    -e "s/@PID@/$outside_pid/" -e "s/@IPC@/$outside_ipc/" -e "s/@ATTACHED@/$attached_net/" \
    -e "s|@SCOPE@|/terminal-$ticket|" -e "s|@DIRECTORY@|$directory|g" \
    -e "s|@PROJECT_SOURCE@|$project_tree|" -e "s|@PROJECT_INODE@|$project_inode|" \
    -e "s|@CLAUDE_PROFILE@|$claude_profile|" -e "s|@CLAUDE_RUNTIME@|$claude_runtime|" \
    -e "s|@CLAUDE_HANDOFF@|$claude_handoff|" -e "s|@CLAUDE_INODE@|$claude_inode|" \
    -e "s|@SHARE_SOURCE@|$share_source|" -e "s|@STORAGE@|$storage|" config.template > config.json

verify_workbench_parent
set -- "$directory/broker" "$run/runc" "$group" "$directory" "/proc/$parent/ns/net" "$network_identity" "$ticket"
if [ "$storage" = Windows ]; then
    share_owner="$run/workbench-share/owner"
    if [ -L "$share_owner" ] || [ "$(stat -c '%u:%g:%a' "$share_owner")" != '0:0:600' ]; then
        printf 'P306_TERMINAL refused share owner record\n' >&2
        exit 1
    fi
    read -r share_ticket share_pid share_namespace < "$share_owner"
    if [ "$share_ticket" != "$selection" ] || [ ! -f "$run/workbench-share/ready" ]; then
        printf 'P306_TERMINAL refused unverified file generation\n' >&2
        exit 1
    fi
    case "$share_pid" in *[!0-9]*|"") exit 2 ;; esac
    if [ "$(stat -c '%u' "/proc/$share_pid")" != 0 ] || [ "$share_namespace" = "$outside_mount" ] ||
        [ "$(readlink "/proc/$share_pid/ns/mnt")" != "$share_namespace" ]; then
        printf 'P306_TERMINAL refused share namespace identity\n' >&2
        exit 1
    fi
    nsenter -t "$share_pid" -m -r /bin/busybox ash -c '
        set -eu
        [ "$(readlink /proc/self/ns/mnt)" = "$1" ]
        awk -v target="$2" '"'"'$5 == target && / - fuse\.cccage-share / { found++ } END { if (found != 1) exit 1 }'"'"' /proc/self/mountinfo
        cd "$3"
        printf "P306_TERMINAL file mount namespace matched\n" >&2
        shift 3
        exec "$@"
    ' cccage-p306-terminal "$share_namespace" "$share_source" "$directory" "$@" >&3 3>&-
else
    "$@" >&3 3>&-
fi
