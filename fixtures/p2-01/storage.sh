project_store=/var/lib/cccagewsl-projects

check_project_disk() {
    [ "$(readlink -f /var/lib)" = /var/lib ]
    [ "$(stat -c '%d' /var/lib)" = "$(stat -c '%d' /)" ]
    # Reject separate mounts, including bind mounts on the same device.
    awk -v store="$project_store" '
        $5 == "/" && / - ext4 / { root++ }
        $5 != "/" && ($5 == store || index(store, $5 "/") == 1 || index($5, store "/") == 1) { wrong++ }
        END { if (root != 1 || wrong) exit 1 }
    ' /proc/self/mountinfo
}

select_project() {
    project_id=$1
    case "$project_id" in ""|-*|*[!a-z0-9-]*) exit 2 ;; esac
    [ "${#project_id}" -le 63 ]
    project_tree="$project_store/$project_id"
    check_project_disk
    [ ! -L "$project_store" ]
}

check_project_store() {
    [ -d "$project_store" ]
    [ "$(stat -c '%u:%g:%a' "$project_store")" = '0:0:700' ]
    [ ! -L "$project_store/.owner" ]
    [ "$(stat -c '%u:%g:%a:%h' "$project_store/.owner")" = '0:0:400:1' ]
    [ "$(cat "$project_store/.owner")" = "$resource" ]
}

check_project_tree() {
    check_project_store
    if [ ! -d "$project_tree" ] || [ -L "$project_tree" ]; then
        printf 'The selected project is absent or has an invalid directory.\n' >&2
        exit 1
    fi
    [ "$(stat -c '%u:%g:%a' "$project_tree")" = '20001:20001:700' ]
}

transfer_project() {
    select_project "$1"
    if [ "$mode" = project-check ]; then
        check_project_tree
        return
    fi
    if [ "$mode" = project-export ]; then
        check_project_tree
        cd "$project_tree"
        unsupported=$(find . \( ! -type d ! -type f -o -type f -links +1 \) -print -quit)
        if [ -n "$unsupported" ]; then
            printf 'Project export requires ordinary directories and files with a single link.\n' >&2
            exit 1
        fi
        exec /bin/busybox su -s /bin/ash -c '
            [ "$(/bin/busybox id -u):$(/bin/busybox id -g):$(/bin/busybox id -G)" = 20001:20001:20001 ] || exit 1
            exec /bin/busybox tar -cf - .
        ' cccage-load
    fi

    if [ ! -e "$project_store" ]; then
        mkdir "$run/project-store"
        printf '%s\n' "$resource" > "$run/project-store/.owner"
        chmod 0400 "$run/project-store/.owner"
        mv -Tn "$run/project-store" "$project_store"
    fi
    check_project_store
    if [ -e "$project_tree" ] || [ -L "$project_tree" ]; then
        printf 'The selected Linux project already exists.\n' >&2
        exit 1
    fi

    stage="$run/project"
    mkdir "$stage"
    trap 'rm -rf -- "$stage"' EXIT
    if [ "$mode" = project-import ]; then
        # The host rewrites the input to ordinary USTAR files and directories.
        tar -xof - -C "$stage"
    fi
    chmod 0700 "$stage"
    chown -R 20001:20001 "$stage"
    sync -f "$stage"
    mv -Tn "$stage" "$project_tree"
    [ ! -e "$stage" ]
    sync -f "$project_tree"
    trap - EXIT
    printf 'PROJECT %s %s ext4 inode=%s\n' "$mode" "$project_id" "$(stat -c '%i' "$project_tree")"
}
