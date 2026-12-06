#define _GNU_SOURCE
#include <signal.h>
#include <stdio.h>

#include "login-handoff.h"

int main(int argc, char **argv)
{
    if (argc != 2 || !login_url(argv[1], false)) {
        fputs("The managed browser accepts the Claude loopback authorization link only.\n", stderr);
        return 2;
    }
    // Keep authorization metadata inside the generation's private pipe.
    if (signal(SIGPIPE, SIG_IGN) == SIG_ERR) return 1;
    if (!queue_login(argv[1], false)) {
        fputs("Open the isolated browser in the workbench before running Claude sign-in.\n", stderr);
        return 1;
    }
    return 0;
}
