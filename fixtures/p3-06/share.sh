exec 3>&1 1>&2
directory="$run/workbench-share"
mkdir "$directory"
cd "$directory"
head -c "$bundle_size" > bundle.tar
[ "$(stat -c '%s' bundle.tar)" -eq "$bundle_size" ]
tar -xf bundle.tar
rm bundle.tar
printf '%s  sharefs\n' "$5" | sha256sum -c - >/dev/null
printf '%s\n' "$ticket" > directory-inputs
mkdir windows

verify_workbench_parent
exec /bin/busybox unshare -m /bin/busybox ash -c '
    set -eu
    umask 077
    mount --make-rprivate /
    [ "$(awk '"'"'$5 == "/" && / shared:/ { print $5 }'"'"' /proc/self/mountinfo)" = "" ]
    trap '"'"'umount -l -- windows 2>/dev/null || :'"'"' EXIT
    printf "%s %s %s\n" "$3" "$$" "$(readlink /proc/self/ns/mnt)" > owner.pending
    mv owner.pending owner
    ./sharefs "$PWD/windows" "$PWD/ready" "$@" "$PWD/directory-inputs"
' cccage-p306-share "$resource" "$generation" "$ticket" >&3 3>&-
