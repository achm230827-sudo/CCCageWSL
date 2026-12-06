set -eu
export PATH=/bin:/sbin:/usr/bin:/usr/sbin
umask 077
resource=$1
generation=$2
build=$3
[ "$(id -u)" -eq 0 ] && [ "$(cat /etc/cccagewsl-fixture-id)" = "$resource" ]
case "$generation" in *[!0-9a-f]*|"") exit 2 ;; esac
[ "${#generation}" -eq 32 ]
check_browser_disk
select_browser_runtime "$build"
if [ ! -e "$browser_store" ]; then
    mkdir "$browser_store"
    printf '%s\n' "$resource" > "$browser_store/.owner"
    chmod 0400 "$browser_store/.owner"
fi
check_browser_store

stage="$browser_store/install-$generation"
mkdir "$stage"
trap 'cd /; rm -rf -- "$stage"' EXIT
cd "$stage"
mkdir packages rootfs
tar -xf - -C packages
if [ -d "$browser_root" ]; then
    check_browser_runtime
    [ -d "$browser_root/etc" ] && [ ! -L "$browser_root/etc" ]
    [ "$(stat -c '%u:%g' "$browser_root/etc")" = '0:0' ]
    chmod 0755 "$browser_root/etc"
    printf 'P307_RUNTIME_PRESENT packages=verified-on-install\n'
    exit 0
fi

mkdir -p rootfs/etc/apk/keys
cp /etc/apk/keys/*.pub rootfs/etc/apk/keys/
: > rootfs/etc/apk/repositories
mount --make-rprivate /
# The package solver uses only signed archives already verified by the Windows host.
unshare -n apk --root "$stage/rootfs" --arch x86_64 --initdb --no-network --no-scripts add "$stage"/packages/*.apk
test -x rootfs/usr/lib/firefox/firefox
test -x rootfs/usr/bin/Xvnc
test -x rootfs/usr/bin/xdotool

rm -rf -- "$stage/rootfs/mnt" "$stage/rootfs/sys" "$stage/rootfs/run"
rm -f rootfs/etc/hosts rootfs/etc/resolv.conf
printf 'nameserver 127.0.0.1\noptions ndots:1 timeout:2 attempts:1\n' > rootfs/etc/resolv.conf
chmod 0444 rootfs/etc/resolv.conf
chmod 0755 rootfs/etc
printf 'cccage-load:x:20001:20001:CCCageWSL:/profile:/bin/sh\n' >> rootfs/etc/passwd
printf 'cccage-load:x:20001:\n' >> rootfs/etc/group
mkdir -p rootfs/profile rootfs/tmp/.X11-unix rootfs/usr/lib/firefox/distribution
chmod 0755 rootfs rootfs/profile
chmod 1777 rootfs/tmp rootfs/tmp/.X11-unix
: > rootfs/gate
: > rootfs/browser-session
: > rootfs/usr/lib/firefox/distribution/policies.json
chmod 0555 rootfs/gate rootfs/browser-session
chmod 0444 rootfs/usr/lib/firefox/distribution/policies.json

if [ ! -e "$browser_profile" ]; then
    mkdir "$browser_profile"
    chown 20001:20001 "$browser_profile"
fi
mv -Tn rootfs "$browser_root"
[ ! -e rootfs ]
check_browser_runtime
sync -f "$browser_root"
printf 'P307_RUNTIME_INSTALLED signed-apk offline-profile=ext4\n'
