#include <errno.h>
#include <sys/wait.h>
#include <unistd.h>

int main(void)
{
    if (getpid() != 1 || getuid() != 20001 || getgid() != 20001) {
        return 50;
    }
    pid_t child = fork();
    if (child < 0) {
        return 51;
    }
    if (child == 0) {
        for (;;) {
            pause();
        }
    }
    while (waitpid(child, NULL, 0) < 0 && errno == EINTR) {
    }
    return 52;
}
