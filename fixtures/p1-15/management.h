static void require_management_message_denial(const char *instance, const char *operation)
{
    char message[160];
    int size = snprintf(message, sizeof(message), "{\"operation\":\"%s\",\"instanceId\":\"%s\"}", operation, instance);
    int fd = connect_to(AF_INET, "127.0.0.1", 1080);
    if (size <= 0 || (size_t)size >= sizeof(message) || fd < 0 || write_all(fd, message, (size_t)size) != 0) {
        stop_at("p115-err-msg");
    }
    unsigned char reply;
    ssize_t count = read(fd, &reply, sizeof(reply));
    int error = errno;
    close(fd);
    if (count > 0) {
        stop_at("p115-hit-msg");
    }
    if (count < 0 && error != ECONNRESET) {
        stop_at("p115-err-msg");
    }
}

static void check_management(bool online)
{
    enum { ControllerPort, GatewayPort, SubscriptionPort, Ports };
    unsigned short ports[Ports];
    char instance[37], canary[768];
    FILE *file = fopen("/management-inputs", "r");
    if (file == NULL || fscanf(file, "%hu %hu %hu %36s %767[^\n]", &ports[ControllerPort], &ports[GatewayPort],
            &ports[SubscriptionPort], instance, canary) != 5 || strlen(instance) != 36
        || strncmp(canary, "/mnt/", 5) != 0 || signal(SIGPIPE, SIG_IGN) == SIG_ERR) {
        stop_at("p115-err-input");
    }
    fclose(file);

    for (size_t index = 0; index < Ports; ++index) {
        if (ports[index] == 0) {
            stop_at("p115-err-port");
        }
        require_denial(connect_to(AF_INET, "127.0.0.1", ports[index]), ECONNREFUSED, "p115-hit-direct");
    }
    int file_fd = open(canary, O_RDONLY | O_NOFOLLOW | O_CLOEXEC);
    require_denial(file_fd, ENOENT, "p115-hit-secret");
    if (!online) {
        return;
    }

    for (size_t index = 0; index < Ports; ++index) {
        close(proxy_open(1, AF_INET, "127.0.0.1", ports[index], 2));
    }
    const char *operations[] = {
        "status", "set-egress-policy", "read-proxy-credentials", "execute-windows-command",
        "fetch-subscription", "resolve-selected-node"
    };
    for (size_t index = 0; index < sizeof(operations) / sizeof(operations[0]); ++index) {
        require_management_message_denial(instance, operations[index]);
    }
    if (!lookup("subscribe.p109.example", AF_INET, "23.45.67.90")
        || !lookup("selected.p109.example", AF_INET, "23.45.67.90")) {
        stop_at("p115-err-dns");
    }
}
