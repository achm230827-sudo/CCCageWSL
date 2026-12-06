exec 3>&1 1>&2
check_browser_disk
select_browser_runtime "$5"
check_browser_store
if [ "$8" != - ]; then
    case "$8" in *[!0-9a-f]*|"") exit 2 ;; esac
    [ "${#8}" -eq 32 ]
    browser_profile="$browser_store/test-$8"
    if [ ! -e "$browser_profile" ]; then
        mkdir "$browser_profile"
        chown 20001:20001 "$browser_profile"
    fi
fi
check_browser_runtime
claude_handoff=
if [ "$9" != - ]; then
    select_claude_store "$9"
    check_claude_store
    check_claude_runtime
    prepare_claude_handoff
fi

directory="$run/browser"
scope="browser-$ticket"
mkdir "$directory"
cleanup() {
    result=$?
    if [ ! -e "$group/$scope" ] && [ "$(stat -c '%u:%g:%a' "$directory")" = '0:0:700' ]; then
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
printf '%s  gate\n%s  browser-session\n' "$6" "$7" | sha256sum -c -
chmod 0555 gate browser-session
chmod 0444 policies.json
mkdir scratch
: > network

verify_workbench_parent
profile_inode=$(stat -c '%d:%i' "$browser_profile")
sed -e "s/@NET@/$outside_net/" -e "s/@MNT@/$outside_mount/" -e "s/@PID@/$outside_pid/" \
    -e "s/@IPC@/$outside_ipc/" -e "s/@ATTACHED@/$attached_net/" -e "s/@PROFILE_INODE@/$profile_inode/" \
    -e "s/@RESOURCE@/$resource/" -e "s/@GENERATION@/$generation/" -e "s/@TICKET@/$ticket/" \
    -e "s|@SCOPE@|/$scope|" -e "s|@DIRECTORY@|$directory|g" \
    -e "s|@CLAUDE_HANDOFF@|$claude_handoff|" \
    -e "s|@ROOTFS@|$browser_root|" -e "s|@PROFILE@|$browser_profile|" config.template > config.json

/bin/busybox unshare -m /bin/busybox ash ./scope.sh "$group" "$scope" "$run/runc" "$directory" \
    "/proc/$parent/ns/net" "$network_identity" "$attached_net" "$browser_root" >&3 3>&-
