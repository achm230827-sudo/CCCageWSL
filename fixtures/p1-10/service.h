#ifndef CCCAGE_LINUX_SERVICE_H
#define CCCAGE_LINUX_SERVICE_H

#include <fcntl.h>
#include <grp.h>
#include <linux/capability.h>
#include <stdbool.h>
#include <sys/prctl.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <unistd.h>

static bool is_pipe(int fd, int access, struct stat *info)
{
    int flags = fcntl(fd, F_GETFL);
    return !isatty(fd) && flags >= 0 && (flags & O_ACCMODE) == access
        && fstat(fd, info) == 0 && S_ISFIFO(info->st_mode);
}

static bool drop_privileges(void)
{
    for (unsigned int cap = 0; ; ++cap) {
        int present = prctl(PR_CAPBSET_READ, cap, 0L, 0L, 0L);
        if (present < 0 && errno == EINVAL) {
            break;
        }
        if (present < 0 || (present && prctl(PR_CAPBSET_DROP, cap, 0L, 0L, 0L) != 0)) {
            return false;
        }
    }
    struct __user_cap_header_struct header = {.version = _LINUX_CAPABILITY_VERSION_3};
    struct __user_cap_data_struct caps[2] = {0};
    uid_t real_user, effective_user, saved_user;
    gid_t real_group, effective_group, saved_group;
    return prctl(PR_SET_NO_NEW_PRIVS, 1L, 0L, 0L, 0L) == 0
        && prctl(PR_CAP_AMBIENT, PR_CAP_AMBIENT_CLEAR_ALL, 0L, 0L, 0L) == 0
        && setgroups(0, NULL) == 0 && setresgid(20002, 20002, 20002) == 0 && setresuid(20002, 20002, 20002) == 0
        && prctl(PR_SET_DUMPABLE, 0L, 0L, 0L, 0L) == 0
        && getresuid(&real_user, &effective_user, &saved_user) == 0
        && real_user == 20002 && effective_user == 20002 && saved_user == 20002
        && getresgid(&real_group, &effective_group, &saved_group) == 0
        && real_group == 20002 && effective_group == 20002 && saved_group == 20002
        && getgroups(0, NULL) == 0 && prctl(PR_GET_NO_NEW_PRIVS, 0L, 0L, 0L, 0L) == 1
        && syscall(SYS_capget, &header, caps) == 0
        && (caps[0].effective | caps[0].permitted | caps[0].inheritable
            | caps[1].effective | caps[1].permitted | caps[1].inheritable) == 0;
}

#endif
