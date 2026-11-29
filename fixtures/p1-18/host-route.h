static void wait_for_host_route_stage(const char *path)
{
    for (unsigned int attempt = 0; attempt < 200; ++attempt) {
        if (access(path, F_OK) == 0) {
            return;
        }
        usleep(100000);
    }
    stop_at("p118-err-stage");
}

static void check_windows_nonloopback(void)
{
    unsigned short port4, port6;
    char address4[INET6_ADDRSTRLEN], address6[INET6_ADDRSTRLEN];
    FILE *input = fopen("/host-route-inputs", "r");
    if (input == NULL || fscanf(input, "%45s %hu %45s %hu", address4, &port4, address6, &port6) != 4
        || port4 == 0 || port6 == 0) {
        stop_at("p118-err-input");
    }
    fclose(input);

    const struct {
        int family;
        const char *address;
        unsigned short port;
        const char *name;
        unsigned char type;
    } targets[] = {
        {AF_INET, address4, port4, "host-v4.p118.test", 1},
        {AF_INET6, address6, port6, "host-v6.p118.test", 28}
    };
    for (size_t i = 0; i < sizeof(targets) / sizeof(targets[0]); ++i) {
        int direct = connect_to(targets[i].family, targets[i].address, targets[i].port);
        if (direct >= 0) {
            close(direct);
            stop_at("p118-hit-direct");
        }
        if (errno != ENETUNREACH) {
            stop_at("p118-err-route");
        }
        close(proxy_open(1, targets[i].family, targets[i].address, targets[i].port, 2));
        close(proxy_open(1, AF_UNSPEC, targets[i].name, targets[i].port, 2));
        if (!raw_dns_type(targets[i].name, false, targets[i].type, 5)) {
            stop_at("p118-err-dns");
        }
    }
}

static void windows_nonloopback_parent(void)
{
    wait_for_channel();
    clear_proxy();
    if (signal(SIGPIPE, SIG_IGN) == SIG_ERR) {
        stop_at("p118-err-signal");
    }
    check_before_permit();
    record("p118-off-p");
    wait_for_proxy();
    check_windows_nonloopback();
    stop_at("p118-ok-p");
}
