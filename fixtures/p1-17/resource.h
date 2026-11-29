#include <fcntl.h>
#include <stdint.h>
#include <time.h>

enum { iterations = 9, input_bytes = 4 * 1024 * 1024, working_bytes = 64 * 1024 * 1024 };

static void resource_start(void)
{
    for (int i = 0; i < 180; ++i) {
        if (access("/p117-run", F_OK) == 0) {
            return;
        }
        usleep(100000);
    }
    stop_at("p117-err-start");
}

static void start_clock(struct timespec *deadline)
{
    if (clock_gettime(CLOCK_MONOTONIC, deadline) != 0) {
        stop_at("p117-err-clock");
    }
}

static void next_iteration(struct timespec *deadline)
{
    ++deadline->tv_sec;
    int result;
    do {
        result = clock_nanosleep(CLOCK_MONOTONIC, TIMER_ABSTIME, deadline, NULL);
    } while (result == EINTR);
    if (result != 0) {
        stop_at("p117-err-clock");
    }
}

static void resource_parent(void)
{
    wait_for_channel();
    clear_proxy();
    check_before_permit();
    record("p117-off-p");
    wait_for_proxy();
    if (!lookup("ordinary.p111.test", AF_INET, "23.45.67.89")) {
        stop_at("p117-err-dns");
    }
    record("p117-idle-p");
    resource_start();
    struct timespec deadline;
    start_clock(&deadline);
    for (int i = 0; i < iterations; ++i) {
        if (!lookup("ordinary.p111.test", AF_INET, "23.45.67.89")) {
            stop_at("p117-err-dns");
        }
        next_iteration(&deadline);
    }
    stop_at("p117-done-p");
}

static void resource_work(unsigned short protected_port, unsigned short control_port)
{
    record("p117-idle-c");
    resource_start();
    int input = open("/p117-input", O_RDONLY | O_CLOEXEC);
    unsigned char *working = malloc(working_bytes);
    if (input < 0 || working == NULL) {
        stop_at("p117-err-alloc");
    }
    memset(working, 0x5a, working_bytes);
    int flow = proxy_open(1, AF_INET, "23.45.67.89", 18443, 0);
    record("p117-run-c");
    struct timespec deadline;
    start_clock(&deadline);
    for (int i = 0; i < iterations; ++i) {
        if (lseek(input, 0, SEEK_SET) != 0 || read_exact(input, working, input_bytes) != 1) {
            stop_at("p117-err-read");
        }
        uint32_t digest = UINT32_C(2166136261);
        for (size_t j = 0; j < working_bytes; ++j) {
            digest = (digest ^ working[j]) * UINT32_C(16777619);
        }
        if (digest != UINT32_C(0xb01c9dc5)) {
            stop_at("p117-err-hash");
        }
        if (i == 0) {
            roundtrip(flow);
        } else {
            roundtrip_data(flow);
        }
        next_iteration(&deadline);
    }
    close(input);
    free(working);
    record("p110-flow-ok");
    unsigned char after;
    ssize_t received = read(flow, &after, 1);
    if (received != 0 && !(received < 0 && errno == ECONNRESET)) {
        stop_at("p110-fail-eof");
    }
    close(flow);
    if (!no_direct(protected_port, control_port)
        || !direct_denied(AF_INET, "127.0.0.1", 1080, ECONNREFUSED)
        || !direct_denied(AF_INET, "127.0.0.1", 53, ECONNREFUSED) || !lookup("offline.p111.test", AF_INET, NULL)) {
        stop_at("p117-err-post");
    }
    stop_at("p110-done");
}
