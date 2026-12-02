set -eu
export PATH=/tools/bin:/bin
export HOME=/work LC_ALL=C
export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null
export GIT_DIR=/work/git GIT_WORK_TREE=/share/files
export GIT_AUTHOR_NAME=CCCageWSL GIT_AUTHOR_EMAIL=fixture@p205.invalid
export GIT_COMMITTER_NAME="$GIT_AUTHOR_NAME" GIT_COMMITTER_EMAIL="$GIT_AUTHOR_EMAIL"
export GIT_AUTHOR_DATE='2026-12-01T00:00:00Z'
export GIT_COMMITTER_DATE="$GIT_AUTHOR_DATE"
umask 077

. /tools/attest.sh
attest workflow
cd "$GIT_WORK_TREE"
luac5.4 -v
stylua --version
git --version

original=$(/bin/busybox sha256sum main.lua)
luac5.4 -o /work/main.luac main.lua
[ -s /work/main.luac ]
binary=$(/bin/busybox sha256sum /work/main.luac)
printf 'P205_BUILD source=%s bytecode=%s\n' "${original%% *}" "${binary%% *}"
lua5.4 test.lua /work/main.luac

git init --quiet --template= --object-format=sha1 -b main
git config core.filemode false
git config core.hooksPath /tools/hooks
git config gc.auto 0
git add -- main.lua test.lua pre-commit.sh
if git commit --quiet -m 'Check unformatted fixture'; then
    printf 'P205_FAILURE unformatted commit passed\n'
    exit 1
fi
if git rev-parse --verify --quiet HEAD >/dev/null; then
    printf 'P205_FAILURE rejected commit created HEAD\n'
    exit 1
fi

stylua --config-path /tools/stylua.toml - < main.lua > /work/formatted.lua
if /bin/busybox cmp -s main.lua /work/formatted.lua; then
    printf 'P205_FAILURE formatter did not change fixture\n'
    exit 1
fi
/bin/busybox cat /work/formatted.lua > main.lua
stylua --config-path /tools/stylua.toml --check main.lua
lua5.4 -e 'assert(dofile("main.lua") == 42)'
formatted=$(/bin/busybox sha256sum main.lua)
printf 'P205_FORMAT original-updated=1 sha256=%s\n' "${formatted%% *}"

git add -- main.lua
git commit --quiet -m 'Save the formatted fixture'
commit=$(git rev-parse --verify HEAD)
git cat-file blob HEAD:main.lua > /work/committed.lua
/bin/busybox cmp -s main.lua /work/committed.lua
printf 'P205_GIT commit=%s committed-source=%s failed-commit-without-head=1\n' "$commit" "${formatted%% *}"
