set -eu
export PATH=/bin:/sbin:/usr/bin:/usr/sbin
umask 077
resource=$1
generation=$2
build=$3
[ "$(id -u)" -eq 0 ] && [ "$(cat /etc/cccagewsl-fixture-id)" = "$resource" ]
case "$generation" in *[!0-9a-f]*|"") exit 2 ;; esac
[ "${#generation}" -eq 32 ]
select_claude_store "$build"
if [ ! -e "$claude_store" ]; then
    mkdir "$claude_store"
    printf '%s\n' "$resource" > "$claude_store/.owner"
    chmod 0400 "$claude_store/.owner"
fi
check_claude_store

stage="$claude_store/install-$generation"
mkdir "$stage"
trap 'cd /; rm -rf -- "$stage"' EXIT
cd "$stage"
mkdir incoming rootfs
tar -xf - -C incoming
[ "$(stat -c '%s' incoming/claude-code)" -eq "$4" ]
printf '%s  incoming/claude-code\n' "$5" | sha256sum -c - >/dev/null
if [ -d "$claude_runtime" ]; then
    check_claude_runtime
    printf '%s  %s\n' "$5" "$claude_runtime/bin/claude-code" | sha256sum -c - >/dev/null
    printf 'P308_RUNTIME_PRESENT pinned=verified\n'
    exit 0
fi
mkdir -p rootfs/etc/apk/keys
cp /etc/apk/keys/*.pub rootfs/etc/apk/keys/
: > rootfs/etc/apk/repositories
mount --make-rprivate /
unshare -n apk --root "$stage/rootfs" --arch x86_64 --initdb --no-network --no-scripts add "$stage"/incoming/*.apk
test -x rootfs/bin/bash
mv incoming/claude-code rootfs/bin/claude-code
chmod 0555 rootfs/bin/claude-code
chmod 0755 rootfs rootfs/etc rootfs/bin
if [ ! -e "$claude_profile" ]; then
    mkdir "$claude_profile"
    chown 20001:20001 "$claude_profile"
fi
mv -Tn rootfs "$claude_runtime"
[ ! -e rootfs ]
check_claude_runtime
sync -f "$claude_runtime"
printf 'P308_RUNTIME_INSTALLED pinned=verified signed-apk=offline profile=ext4\n'
