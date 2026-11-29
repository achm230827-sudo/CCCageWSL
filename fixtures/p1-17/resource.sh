resource_process() {
    task_id=$1
    awk -v pid="$task_id" '
        $1 == "Rss:" { rss = $2 }
        $1 == "Pss:" { pss = $2 }
        FILENAME ~ /\/schedstat$/ { cpu = $1 }
        $1 == "read_bytes:" { rd = $2 }
        $1 == "write_bytes:" { wr = $2 }
        END {
            if (rss == "" || pss == "" || cpu == "" || rd == "" || wr == "") exit 1
            printf "%s,%s,%s,%s,%s,%s", pid, rss, pss, cpu, rd, wr
        }
    ' "/proc/$task_id/smaps_rollup" "/proc/$task_id/schedstat" "/proc/$task_id/io"
}

resource_window() {
    sample_phase=$1
    sleep 2
    for sample_index in 1 2 3 4 5 6; do
        read -r sample_start _ < /proc/uptime
        workload_sample=$(resource_process "$parent")
        child_sample=$(resource_process "$child")
        relay_sample=$(resource_process "$relay")
        supervisor_sample=$(resource_process "$$")
        disk_sample=$(awk 'NF >= 11 {print $3, $7; found++} END {if (found != 1) exit 1}' "$disk_stats")
        read -r sample_end _ < /proc/uptime
        printf 'P117_SAMPLE %s %s %s %s %s %s %s %s %s\n' "$sample_phase" "$sample_index" "$sample_start" "$sample_end" \
            "$disk_sample" "$workload_sample" "$child_sample" "$relay_sample" "$supervisor_sample"
        if [ "$sample_index" -lt 6 ]; then sleep 1; fi
    done
}

read -r guest_boot < /proc/sys/kernel/random/boot_id
project_disk=$(awk '$5 == "/" { print $3; exit }' /proc/self/mountinfo)
case "$project_disk" in ''|*[!0-9:]*) exit 1 ;; esac
disk_stats="/sys/dev/block/$project_disk/stat"
[ -r "$disk_stats" ]
printf 'P117_GUEST %s %s\n' "$guest_boot" "$project_disk"
wait_for_probe p117-idle-p "$parent"
wait_for_probe p117-idle-c
resource_window idle

read -r resource_start _ < /proc/uptime
: > "$run/rootfs/p117-run"
wait_for_probe p117-run-c
resource_window running
wait_for_probe p110-flow-ok
wait_for_probe p117-done-p "$parent"
read -r resource_finished _ < /proc/uptime
printf 'P117_DONE %s %s rounds=9 bytes=1179648 dns=10 digest=b01c9dc5\n' "$resource_start" "$resource_finished"
