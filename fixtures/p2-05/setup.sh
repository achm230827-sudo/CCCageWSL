prepare_workflow() {
    apk --no-network verify ./*.apk
    mkdir workflow-packages
    apk --no-network extract --no-chown --destination "$run/workflow-packages" ./*.apk
    mkdir -m 0755 rootfs/bin rootfs/lib rootfs/usr rootfs/usr/lib rootfs/tools rootfs/tools/bin rootfs/tools/hooks rootfs/work
    cp -L /bin/busybox rootfs/bin/busybox
    ln -s busybox rootfs/bin/sh
    cp -L /lib/ld-musl-x86_64.so.1 rootfs/lib/ld-musl-x86_64.so.1
    cp -L /usr/lib/libz.so.1 rootfs/usr/lib/libz.so.1
    for library in libpcre2-8.so.0 liblua-5.4.so.0 libreadline.so.8 libncursesw.so.6; do
        cp -L "workflow-packages/usr/lib/$library" "rootfs/usr/lib/$library"
    done
    for tool in git lua5.4 luac5.4; do
        cp -L "workflow-packages/usr/bin/$tool" "rootfs/tools/bin/$tool"
    done
    mv stylua rootfs/tools/bin/stylua
    mv workflow.sh attest.sh rootfs/tools/
    printf '#!/bin/sh\nexec /bin/sh /share/files/pre-commit.sh\n' > rootfs/tools/hooks/pre-commit
    printf 'indent_type = "Spaces"\nindent_width = 4\nline_endings = "Unix"\n' > rootfs/tools/stylua.toml
    chmod 0555 rootfs/bin/busybox rootfs/lib/ld-musl-x86_64.so.1 rootfs/tools/bin/* rootfs/tools/hooks/pre-commit
    chmod 0444 rootfs/usr/lib/* rootfs/tools/*.sh rootfs/tools/stylua.toml
    printf 'P205_TOOLS verified-apk=6 formatter=locked unpacked-for-generation=1\n'
}
