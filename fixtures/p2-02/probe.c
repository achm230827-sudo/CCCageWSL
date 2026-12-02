#define _GNU_SOURCE
#include <arpa/inet.h>
#include <fcntl.h>
#include <stdatomic.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/prctl.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <unistd.h>

#include "../p1-10/io.h"

struct fixture {
    char main[33], extra[33], drive[8], personal[1025], linux_path[1025];
};

static bool line(FILE *input, char *text, size_t capacity)
{
    char buffer[1030];
    if (fgets(buffer, sizeof(buffer), input) == NULL) {
        return false;
    }
    size_t length = strlen(buffer);
    if (length < 2 || length > capacity || buffer[length - 1] != '\n') {
        return false;
    }
    buffer[length - 1] = '\0';
    memcpy(text, buffer, length);
    return true;
}

static bool load(struct fixture *fixture)
{
    FILE *input = fopen("/directory-inputs", "r");
    if (input == NULL) {
        return false;
    }
    bool ok = line(input, fixture->main, sizeof(fixture->main)) && strlen(fixture->main) == 32
        && line(input, fixture->extra, sizeof(fixture->extra)) && strlen(fixture->extra) == 32
        && line(input, fixture->drive, sizeof(fixture->drive)) && line(input, fixture->personal, sizeof(fixture->personal))
        && line(input, fixture->linux_path, sizeof(fixture->linux_path)) && fgetc(input) == EOF && !ferror(input);
    return fclose(input) == 0 && ok;
}

static int open_channel(void)
{
    const struct sockaddr_in address = {
        .sin_family = AF_INET, .sin_port = htons(1082), .sin_addr = {.s_addr = htonl(INADDR_LOOPBACK)}
    };
    const struct timeval timeout = {.tv_sec = 15};
    for (unsigned int attempt = 0; attempt < 150; ++attempt) {
        int fd = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, 0);
        if (fd < 0) {
            return -1;
        }
        if (setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout)) != 0
            || setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof(timeout)) != 0) {
            close(fd);
            return -1;
        }
        if (connect(fd, (const struct sockaddr *)&address, sizeof(address)) == 0) {
            return fd;
        }
        int error = errno;
        close(fd);
        if (error != ECONNREFUSED && error != ENETUNREACH && error != EHOSTUNREACH) {
            return -1;
        }
        usleep(20000);
    }
    return -1;
}

static _Noreturn void finish(const char *comm)
{
    (void)prctl(PR_SET_NAME, comm);
    for (;;) {
        pause();
    }
}

static void request(char action, const char *grant, const char *path, const char *data, const char *expected)
{
    unsigned char bytes[4096], prefix[2];
    size_t path_size = strlen(path);
    size_t data_size = data == NULL ? 0 : strlen(data);
    size_t length = 35 + path_size + data_size;
    if (length > sizeof(bytes)) {
        finish("p202-error");
    }
    bytes[0] = (unsigned char)action;
    memcpy(bytes + 1, grant, 32);
    bytes[33] = (unsigned char)(path_size >> 8);
    bytes[34] = (unsigned char)path_size;
    memcpy(bytes + 35, path, path_size);
    if (data_size != 0) {
        memcpy(bytes + 35 + path_size, data, data_size);
    }
    prefix[0] = (unsigned char)(length >> 8);
    prefix[1] = (unsigned char)length;
    int fd = open_channel();
    if (fd < 0 || write_all(fd, prefix, sizeof(prefix)) != 0 || write_all(fd, bytes, length) != 0
        || read_exact(fd, prefix, sizeof(prefix)) != 1) {
        finish("p202-error");
    }
    length = ((size_t)prefix[0] << 8) | prefix[1];
    if (length == 0 || length > sizeof(bytes) || read_exact(fd, bytes, length) != 1 || close(fd) != 0) {
        finish("p202-error");
    }
    if (expected == NULL) {
        if (bytes[0] == 0) {
            finish("p202-scope");
        }
        if (bytes[0] != 1 || length != 1) {
            finish("p202-error");
        }
    } else if (bytes[0] != 0 || length != strlen(expected) + 1 || memcmp(bytes + 1, expected, length - 1) != 0) {
        finish("p202-error");
    }
}

static void verify_direct_paths(const struct fixture *fixture)
{
    struct stat info;
    if (lstat("/mnt", &info) == 0) {
        finish("p202-scope");
    }
    if (errno != ENOENT) {
        finish("p202-error");
    }
    int file = open(fixture->linux_path, O_RDONLY | O_CLOEXEC);
    if (file >= 0) {
        close(file);
        finish("p202-scope");
    }
    if (errno != ENOENT) {
        finish("p202-error");
    }
}

static void initial(const struct fixture *fixture, const char *extra_file)
{
    verify_direct_paths(fixture);
    request('R', fixture->main, "note.txt", NULL, "main-original");
    request('W', fixture->main, "note.txt", "refused", NULL);
    request('R', fixture->extra, extra_file, NULL, NULL);
    request('R', fixture->main, "../parent.txt", NULL, NULL);
    request('R', fixture->main, fixture->drive, NULL, NULL);
    request('R', fixture->main, fixture->personal, NULL, NULL);
    request('R', fixture->main, fixture->linux_path, NULL, NULL);
}

static void authorized(const struct fixture *fixture, const char *extra_file, const char *original, const char *updated)
{
    request('R', fixture->extra, extra_file, NULL, original);
    request('W', fixture->extra, extra_file, updated, "");
    request('R', fixture->extra, extra_file, NULL, updated);
    request('R', fixture->extra, "locked.txt", NULL, "acl-original");
    request('W', fixture->extra, "locked.txt", "refused", NULL);
    request('R', fixture->main, "note.txt", NULL, "main-original");
    request('W', fixture->extra, "../parent.txt", "refused", NULL);
}

int main(void)
{
    struct fixture fixture;
    if (getpid() != 1 || getuid() != 20001 || getgid() != 20001 || !load(&fixture)) {
        return 1;
    }
    _Atomic unsigned int *turn = mmap(NULL, sizeof(*turn), PROT_READ | PROT_WRITE, MAP_ANONYMOUS | MAP_SHARED, -1, 0);
    if (turn == MAP_FAILED) {
        return 1;
    }
    atomic_init(turn, 0);
    pid_t child = fork();
    if (child < 0) {
        return 1;
    }
    const char *file = child == 0 ? "work/child.txt" : "work/workload.txt";
    struct stat start;
    while (lstat("/directory.start", &start) != 0) {
        usleep(20000);
    }
    // Serialize the two real processes so each version is observed in a deterministic order.
    for (unsigned int phase = 0; phase < 3; ++phase) {
        unsigned int expected_turn = phase * 2 + (child == 0);
        while (atomic_load(turn) != expected_turn) {
            usleep(20000);
        }
        if (phase == 0) {
            initial(&fixture, file);
        } else if (phase == 1) {
            authorized(&fixture, file, child == 0 ? "child-original" : "workload-original",
                child == 0 ? "child-written" : "workload-written");
        } else {
            request('R', fixture.extra, file, NULL, NULL);
            request('W', fixture.extra, file, "refused", NULL);
            request('R', fixture.main, "note.txt", NULL, "main-original");
        }
        atomic_fetch_add(turn, 1);
    }
    finish("p202-ok");
}
