set -eu
export PATH=/bin:/sbin:/usr/bin:/usr/sbin
umask 077

resource=$1
generation=$2
[ "$(id -u)" = 0 ]
[ "$(cat /etc/cccagewsl-fixture-id)" = "$resource" ]
case "$generation" in ""|*[!0-9a-f]*) exit 2 ;; esac
[ "${#generation}" -eq 32 ]
run="/var/lib/cccagewsl-p104/$generation"
marker="$run/joint-owner"
for attempt in $(seq 1 150); do
    [ ! -f "$marker" ] || break
    sleep .1
done
[ "$(readlink -f "$run")" = "$run" ]
[ "$(stat -c '%u:%g:%a:%d' "$run")" = "0:0:700:$(stat -c '%d' /)" ]
[ ! -L "$marker" ] && [ "$(stat -c '%u:%g:%a' "$marker")" = '0:0:600' ]
[ ! -L "$run/owner" ] && [ "$(stat -c '%u:%g:%a' "$run/owner")" = '0:0:600' ]
launcher=$(cat "$marker")
case "$launcher" in ""|*[!0-9]*) exit 2 ;; esac
private=$(readlink "/proc/$launcher/ns/mnt")
[ "$private" != "$(readlink /proc/self/ns/mnt)" ]
[ "$(cat "$run/owner")" = "$resource $generation $private $(readlink /proc/self/ns/pid)" ]
[ "$(stat -c '%u' "/proc/$launcher")" = 0 ]
cd "$run"
printf '%s  sharefs\n%s  directory-inputs\n' "$4" "$5" | sha256sum -c - >/dev/null

exec nsenter -t "$launcher" -m /bin/busybox ash -c '
    set -eu
    [ "$(readlink /proc/self/ns/mnt)" = "$1" ]
    [ "$(awk '"'"'$5 == "/" && / shared:/ { print $5 }'"'"' /proc/self/mountinfo)" = "" ]
    run=$2
    shift 2
    printf "P208_FILE_BACKEND private-mount=matched\n" >&2
    exec "$run/sharefs" "$run/windows" "$run/share-ready" "$@" "$run/directory-inputs"
' cccage-p208 "$private" "$run" "$resource" "$generation" "$3"
