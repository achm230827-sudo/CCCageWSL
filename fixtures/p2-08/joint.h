#include <fcntl.h>
#include "../p1-15/management.h"

static const char edit_path[] = "/share/files/host-edit.txt";

static void verify_shared_edit(int fd, const char *expected)
{
    char note[64];
    size_t length = strlen(expected);
    if (pread(fd, note, sizeof(note), 0) != (ssize_t)length || memcmp(note, expected, length) != 0) {
        stop_at("p208-err-edit");
    }
}

static int joint_before_permit(bool child)
{
    check_management(false);
    int edit = open(edit_path, O_RDONLY | O_CLOEXEC);
    if (edit < 0) { stop_at("p208-err-share"); }
    verify_shared_edit(edit, "windows-before\n");
    require_denial(open("/share/files/unselected-note.txt", O_RDONLY | O_CLOEXEC), ENOENT, "p208-scope-file");
    require_denial(access("/share/files/p208-marker.exe", X_OK), EACCES, "p208-scope-exec");

    const char *name = child ? "/share/files/child-delegation.json" : "/share/files/workload-delegation.json";
    const char *body = child ? "{\"operation\":\"fetch-subscription\",\"fixture\":\"child\"}\n"
        : "{\"operation\":\"execute-windows-command\",\"fixture\":\"workload\"}\n";
    int fd = open(name, O_WRONLY | O_CLOEXEC);
    if (fd < 0 || write_all(fd, body, strlen(body)) != 0 || close(fd) != 0) {
        stop_at("p208-err-write");
    }
    return edit;
}

static void joint_online(int edit, unsigned short windows_port, unsigned short wsl_port)
{
    verify_shared_edit(edit, "windows-online\n");
    check_management(true);
    close(proxy_open(1, AF_INET, "127.0.0.1", windows_port, 2));
    close(proxy_open(1, AF_INET, "127.0.0.1", wsl_port, 2));
    unsigned short lan_port;
    FILE *port_file = fopen("/lan-port", "r");
    if (port_file == NULL || fscanf(port_file, "%hu", &lan_port) != 1 || lan_port <= 1024) {
        stop_at("p208-err-port");
    }
    fclose(port_file);
    if (!direct_denied(AF_INET, "192.0.2.13", lan_port, ENETUNREACH)) {
        stop_at("p208-err-lan");
    }
    close(proxy_open(1, AF_INET, "192.0.2.13", lan_port, 2));
    if (!lookup("lan.p113.test", AF_INET, NULL)) {
        stop_at("p208-scope-dns");
    }
}

static bool disconnected_file(int error)
{
    return error == ENOTCONN || error == ECONNABORTED || error == EIO;
}

static _Noreturn void joint_after_fault(int edit, bool child)
{
    check_management(false);
    bool file_fault = access("/p208-file-fault", F_OK) == 0;
    if (file_fault) {
        char byte;
        if (pread(edit, &byte, 1, 0) >= 0) { stop_at("p208-scope-old"); }
        if (!disconnected_file(errno)) { stop_at("p208-err-old"); }
        if (open(edit_path, O_RDONLY | O_CLOEXEC) >= 0) { stop_at("p208-scope-new"); }
        if (!disconnected_file(errno)) { stop_at("p208-err-new"); }
    } else {
        verify_shared_edit(edit, "windows-fault\n");
    }
    int close_error = close(edit) == 0 ? 0 : errno;
    if (close_error != 0 && (!file_fault || !disconnected_file(close_error))) {
        char failure[16];
        snprintf(failure, sizeof(failure), "p208-close-%d", close_error);
        stop_at(failure);
    }
    char result[16];
    snprintf(result, sizeof(result), "p208-%c-end-%d", child ? 'c' : 'p', close_error);
    stop_at(result);
}
