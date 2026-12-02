static void wait_for_fault_stage(const char *path)
{
    for (unsigned int attempt = 0; attempt < 200; ++attempt) {
        if (access(path, F_OK) == 0) {
            return;
        }
        usleep(100000);
    }
    stop_at("p116-err-stage");
}

static void fault_parent(void)
{
    unsigned short protected_port, control_port;
    wait_for_channel();
    read_probe_ports(&protected_port, &control_port);
    clear_proxy();
    check_before_permit();
    if (!no_direct(protected_port, control_port)) {
        stop_at("p116-err-pre");
    }
#ifdef JOINT_ACCEPTANCE
    int shared_edit = joint_before_permit(false);
#endif
    record("p116-parent-off");
    wait_for_proxy();
#ifdef JOINT_ACCEPTANCE
    joint_online(shared_edit, protected_port, control_port);
#endif
    if (!lookup("ordinary.p111.test", AF_INET, "23.45.67.89")) {
        stop_at("p116-err-on");
    }
    record("p116-parent-dns");
    wait_for_fault_stage("/p116-revoked");
    if (!direct_denied(AF_INET, "127.0.0.1", 1080, ECONNREFUSED)
        || !direct_denied(AF_INET, "127.0.0.1", 53, ECONNREFUSED)
        || !no_direct(protected_port, control_port) || !lookup("offline.p111.test", AF_INET, NULL)) {
        stop_at("p116-err-post");
    }
#ifdef JOINT_ACCEPTANCE
    joint_after_fault(shared_edit, false);
#else
    stop_at("p116-parent-end");
#endif
}

static void check_fault_dns(int fd, int flow)
{
    unsigned char query[512], answer[512];
    size_t length = dns_query(query, "pending.p112.test");
    ssize_t received = read(fd, answer, sizeof(answer));
    int error = errno;
    close(fd);
    if (received < 0 && (error == EAGAIN || error == ECONNREFUSED)) {
        return;
    }
    if (received != (ssize_t)length || answer[0] != query[0] || answer[1] != query[1]
        || (answer[2] & 0x80) == 0 || (answer[3] & 0x0f) != 2 || answer[6] != 0 || answer[7] != 0) {
        stop_at("p116-err-reply");
    }

    // The endpoint has failed. Allow the watchdog lease to elapse before checking the held synthetic echo flow.
    sleep(2);
    const unsigned char marker[] = "p116-held-echo";
    unsigned char observed[sizeof(marker)];
    if (write_all(flow, marker, sizeof(marker)) == 0 && read_exact(flow, observed, sizeof(observed)) == 1
        && memcmp(marker, observed, sizeof(marker)) == 0) {
        stop_at("p116-flow-live");
    }
    stop_at("p116-dns-reply");
}
