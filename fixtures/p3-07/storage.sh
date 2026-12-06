browser_store=/var/lib/cccagewsl-browser

check_browser_disk() {
    [ "$(readlink -f /var/lib)" = /var/lib ]
    awk -v store="$browser_store" '
        $5 == "/" && / - ext4 / { root++ }
        $5 != "/" && ($5 == store || index(store, $5 "/") == 1 || index($5, store "/") == 1) { wrong++ }
        END { if (root != 1 || wrong) exit 1 }
    ' /proc/self/mountinfo
    [ ! -L "$browser_store" ]
}

check_browser_store() {
    [ "$(stat -c '%u:%g:%a' "$browser_store")" = '0:0:700' ]
    [ -f "$browser_store/.owner" ] && [ ! -L "$browser_store/.owner" ]
    [ "$(stat -c '%u:%g:%a:%h' "$browser_store/.owner")" = '0:0:400:1' ]
    [ "$(cat "$browser_store/.owner")" = "$resource" ]
}

select_browser_runtime() {
    case "$1" in *[!0-9a-f]*|"") exit 2 ;; esac
    [ "${#1}" -eq 64 ]
    browser_root="$browser_store/runtime-$1"
    browser_profile="$browser_store/profile"
}

check_browser_runtime() {
    [ -d "$browser_root" ] && [ ! -L "$browser_root" ]
    [ "$(stat -c '%u:%g:%a' "$browser_root")" = '0:0:755' ]
    [ -d "$browser_profile" ] && [ ! -L "$browser_profile" ]
    [ "$(stat -c '%u:%g:%a' "$browser_profile")" = '20001:20001:700' ]
}
