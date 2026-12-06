exec 3>&1 1>&2
directory="$run/egress"
mkdir "$directory"
trap 'cd /; rm -f -- "$directory/bundle.tar" "$directory/relay"; rmdir -- "$directory"' EXIT
cd "$directory"

head -c "$bundle_size" > bundle.tar
[ "$(stat -c '%s' bundle.tar)" -eq "$bundle_size" ]
tar -xf bundle.tar
rm bundle.tar
printf '%s  relay\n' "$5" | sha256sum -c - >/dev/null
chmod 0500 relay

verify_workbench_parent
nsenter -t "$parent" -n "$directory/relay" "$attached_net" "$resource" "$generation" "$ticket" workbench >&3 3>&-
