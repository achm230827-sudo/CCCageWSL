set -eu
. /tools/attest.sh
attest pre-commit
git cat-file blob :main.lua > /work/staged.lua
if stylua --config-path /tools/stylua.toml --check /work/staged.lua >/dev/null; then
    printf 'P205_HOOK accept formatted-index\n'
    exit 0
fi
printf 'P205_HOOK reject unformatted-index\n'
exit 1
