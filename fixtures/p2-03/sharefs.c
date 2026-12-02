#define _GNU_SOURCE
#include <dirent.h>
#include <linux/fuse.h>
#include <poll.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mount.h>
#include <sys/uio.h>

#include "../p1-10/io.h"
#include "../p1-10/service.h"

enum { ROOT = FUSE_ROOT_ID, FILES = 2, CHANGES = 3, MAX_PATH = 1024, FRAME = 4096, CHUNK = 2048 };

struct node {
    struct node *next;
    uint64_t number, object, lookups;
    bool directory;
    char *path;
};

struct entry {
    uint64_t object, size, modified;
    bool directory;
};

struct watch {
    bool open;
    uint64_t poll_key;
    int error;
    size_t length;
    unsigned char bytes[FRAME];
};

static int device;
static char grant[32];
static struct node *nodes;
static uint64_t next_node = CHANGES + 1;
static struct watch watch;

static int host_error(unsigned char status)
{
    const int codes[] = {0, EINVAL, EACCES, EACCES, EACCES, EROFS, EACCES, ESTALE,
        EFBIG, ENOENT, EEXIST, EBUSY, EIO, ENOTDIR};
    return status < sizeof(codes) / sizeof(codes[0]) ? codes[status] : EIO;
}

static int exchange(char operation, const char *path, const void *data, size_t length, unsigned char *reply)
{
    unsigned char body[FRAME], header[3];
    size_t path_length = strlen(path), size = 35 + path_length + length;
    if (path_length > MAX_PATH || size > sizeof(body)) { return -ENAMETOOLONG; }
    body[0] = (unsigned char)operation;
    memcpy(body + 1, grant, sizeof(grant));
    body[33] = (unsigned char)(path_length >> 8);
    body[34] = (unsigned char)path_length;
    memcpy(body + 35, path, path_length);
    if (length != 0) { memcpy(body + 35 + path_length, data, length); }
    header[0] = 9;
    header[1] = (unsigned char)(size >> 8);
    header[2] = (unsigned char)size;
    if (write_all(1, header, sizeof(header)) || write_all(1, body, size)
        || read_exact(0, header, sizeof(header)) != 1 || header[0] != 10) { return -ENOTCONN; }
    size = ((size_t)header[1] << 8) | header[2];
    if (size == 0 || size > sizeof(body) || read_exact(0, body, size) != 1) { return -EIO; }
    if (body[0] != 0) { return -host_error(body[0]); }
    if (size > 1 && reply == NULL) { return -EIO; }
    if (size > 1) { memcpy(reply, body + 1, size - 1); }
    return (int)size - 1;
}

static int describe(char operation, const char *path, struct entry *entry)
{
    unsigned char bytes[FRAME];
    int length = exchange(operation, path, NULL, 0, bytes);
    if (length < 0) { return length; }
    if (length != 25 || (bytes[24] != 1 && bytes[24] != 2)) { return -EIO; }
    memcpy(&entry->object, bytes, 8);
    memcpy(&entry->size, bytes + 8, 8);
    memcpy(&entry->modified, bytes + 16, 8);
    entry->directory = bytes[24] == 2;
    return 0;
}

static struct node *find_node(uint64_t number)
{
    for (struct node *node = nodes; node != NULL; node = node->next) {
        if (node->number == number) { return node; }
    }
    return NULL;
}

static struct node *remember(const char *path, const struct entry *entry)
{
    for (struct node *node = nodes; node != NULL; node = node->next) {
        if (node->object == entry->object && strcmp(node->path, path) == 0) {
            ++node->lookups;
            return node;
        }
    }
    struct node *node = calloc(1, sizeof(*node));
    if (node == NULL) { return NULL; }
    node->path = strdup(path);
    if (node->path == NULL) { free(node); return NULL; }
    node->number = next_node++;
    node->object = entry->object;
    node->directory = entry->directory;
    node->lookups = 1;
    node->next = nodes;
    nodes = node;
    return node;
}

static void forget(uint64_t number, uint64_t count)
{
    for (struct node **link = &nodes; *link != NULL; link = &(*link)->next) {
        struct node *node = *link;
        if (node->number != number) { continue; }
        if (node->lookups > count) { node->lookups -= count; }
        else {
            *link = node->next;
            free(node->path);
            free(node);
        }
        break;
    }
}

static const char *directory_path(uint64_t number)
{
    if (number == FILES) { return ""; }
    struct node *node = find_node(number);
    return node != NULL && node->directory ? node->path : NULL;
}

static int join_path(uint64_t number, const char *name, char *path)
{
    const char *parent = directory_path(number);
    if (parent == NULL || *name == '\0' || strchr(name, '/') != NULL) { return -EACCES; }
    int length = snprintf(path, MAX_PATH + 1, "%s%s%s", parent, *parent == '\0' ? "" : "/", name);
    return length > 0 && length <= MAX_PATH ? 0 : -ENAMETOOLONG;
}

static struct fuse_attr attributes(uint64_t number, const struct entry *entry)
{
    return (struct fuse_attr) {
        .ino = number, .size = entry->size, .blocks = (entry->size + 511) / 512,
        .atime = entry->modified, .mtime = entry->modified, .ctime = entry->modified,
        .mode = entry->directory ? S_IFDIR | 0700 : S_IFREG | (number == CHANGES ? 0400 : 0600),
        .nlink = entry->directory ? 2 : 1, .uid = 20001, .gid = 20001, .blksize = 4096
    };
}

static bool send_fuse(uint64_t unique, int32_t status, const void *data, size_t size)
{
    struct fuse_out_header header = {.len = sizeof(header) + size, .error = status, .unique = unique};
    struct iovec parts[] = {{&header, sizeof(header)}, {(void *)data, size}};
    ssize_t written;
    do { written = writev(device, parts, size == 0 ? 1 : 2); } while (written < 0 && errno == EINTR);
    return written == (ssize_t)header.len || (written < 0 && errno == ENOENT);
}

static int lookup(uint64_t parent, const char *name, bool create, struct fuse_entry_out *result)
{
    uint64_t number;
    struct entry entry = {.directory = true};
    if (parent == ROOT && !create) {
        if (strcmp(name, "files") == 0) {
            number = FILES;
            int error = describe('S', "", &entry);
            if (error != 0) { return error; }
        } else if (strcmp(name, "changes") == 0) {
            number = CHANGES;
            entry.directory = false;
        } else { return -ENOENT; }
    } else {
        char path[MAX_PATH + 1];
        int error = join_path(parent, name, path);
        if (error != 0) { return error; }
        error = describe(create ? 'C' : 'S', path, &entry);
        if (error != 0) { return error; }
        struct node *node = remember(path, &entry);
        if (node == NULL) { return -ENOMEM; }
        number = node->number;
    }
    *result = (struct fuse_entry_out){.nodeid = number, .generation = 1, .attr = attributes(number, &entry)};
    return 0;
}

static int getattr(uint64_t number, struct fuse_attr_out *result)
{
    struct entry entry = {.directory = number != CHANGES};
    if (number != ROOT && number != CHANGES) {
        const struct node *node = find_node(number);
        if (number != FILES && node == NULL) { return -ESTALE; }
        int error = describe('S', number == FILES ? "" : node->path, &entry);
        if (error != 0) { return error; }
        if (node != NULL && node->object != entry.object) { return -ESTALE; }
    }
    *result = (struct fuse_attr_out){.attr = attributes(number, &entry)};
    return 0;
}

static int content(uint64_t number, char operation, uint64_t offset, size_t size, unsigned char *bytes)
{
    const struct node *node = find_node(number);
    if (node == NULL || node->directory) { return -ESTALE; }
    unsigned char packet[16 + CHUNK], reply[FRAME];
    size_t done = 0;
    do {
        size_t count = size - done > CHUNK ? CHUNK : size - done;
        uint64_t position = offset + done;
        if (position < offset) { return done == 0 ? -EFBIG : (int)done; }
        memcpy(packet, &node->object, 8);
        memcpy(packet + 8, &position, 8);
        size_t request_size = 16;
        if (operation == 'r') {
            uint32_t count32 = (uint32_t)count;
            memcpy(packet + 16, &count32, sizeof(count32));
            request_size += sizeof(count32);
        } else if (operation == 'w' && count != 0) {
            memcpy(packet + 16, bytes + done, count);
            request_size += count;
        }
        int result = exchange(operation, node->path, packet, request_size, reply);
        if (result < 0) { return done != 0 ? (int)done : result; }
        if (operation == 'r') {
            if ((size_t)result > count) { return -EIO; }
            if (result != 0) { memcpy(bytes + done, reply, (size_t)result); }
            if ((size_t)result < count) { return (int)done + result; }
        } else if (result != 0) { return -EIO; }
        done += count;
    } while (done < size);
    return (int)done;
}

static void read_watch(void)
{
    if (!watch.open || watch.length != 0 || watch.error != 0) { return; }
    int size = exchange('P', "", NULL, 0, watch.bytes);
    if (size < 0) { watch.error = size; }
    else { watch.length = (size_t)size; }
}

static bool wake_watch(void)
{
    if (watch.poll_key == 0) { return true; }
    read_watch();
    if (watch.length == 0 && watch.error == 0) { return true; }
    struct fuse_notify_poll_wakeup_out wake = {.kh = watch.poll_key};
    watch.poll_key = 0;
    return send_fuse(0, FUSE_NOTIFY_POLL, &wake, sizeof(wake));
}

static bool append_dirent(unsigned char *output, size_t cap, size_t *size, uint64_t offset,
    const char *name, size_t length, uint32_t type, uint64_t number)
{
    size_t aligned = FUSE_DIRENT_ALIGN(FUSE_NAME_OFFSET + length);
    if (aligned > cap - *size) { return false; }
    struct fuse_dirent *item = (void *)(output + *size);
    memset(item, 0, aligned);
    item->ino = number;
    item->off = offset + 1;
    item->namelen = (uint32_t)length;
    item->type = type;
    memcpy(item->name, name, length);
    *size += aligned;
    return true;
}

static int list(uint64_t number, uint64_t offset, unsigned char *output, size_t cap)
{
    size_t used = 0;
    const char *synthetic[] = {".", "..", "files", "changes"};
    for (; offset < (number == ROOT ? 4U : 2U); ++offset) {
        uint64_t inode = offset == 0 ? number : offset == 1 ? ROOT : offset;
        const char *name = synthetic[offset];
        if (!append_dirent(output, cap, &used, offset, name, strlen(name), offset == 3 ? DT_REG : DT_DIR, inode)) {
            return (int)used;
        }
    }
    if (number == ROOT) { return (int)used; }
    const char *path = directory_path(number);
    if (path == NULL || offset - 2 > UINT32_MAX) { return -EINVAL; }
    uint32_t start = (uint32_t)(offset - 2);
    unsigned char bytes[FRAME];
    int size = exchange('L', path, &start, sizeof(start), bytes);
    if (size < 0) { return size; }
    for (size_t index = 0; index < (size_t)size; ++offset) {
        if ((size_t)size - index < 3) { return -EIO; }
        uint32_t type = bytes[index] == 2 ? DT_DIR : DT_REG;
        size_t length = bytes[index + 1] | ((size_t)bytes[index + 2] << 8);
        index += 3;
        if (length == 0 || length > (size_t)size - index) { return -EIO; }
        if (!append_dirent(output, cap, &used, offset, (char *)bytes + index, length, type, UINT64_MAX)) { break; }
        index += length;
    }
    return (int)used;
}

static bool dispatch(const struct fuse_in_header *header, const void *body, size_t length)
{
    uint64_t id = header->nodeid, request = header->unique;
    int error = -ENOSYS;
    if (header->opcode == FUSE_INIT && length >= 16) {
        const struct fuse_init_in *input = body;
        struct fuse_init_out result = {.major = 7, .minor = 31, .max_background = 4,
            .congestion_threshold = 3, .max_write = 4096, .time_gran = 1000000000};
        return input->major == 7 && input->minor >= 31 && send_fuse(request, 0, &result, sizeof(result));
    }
    if (header->opcode == FUSE_FORGET) {
        if (length != sizeof(struct fuse_forget_in)) { return false; }
        forget(id, ((const struct fuse_forget_in *)body)->nlookup);
        return true;
    }
    if (header->opcode == FUSE_BATCH_FORGET) {
        const struct fuse_batch_forget_in *input = body;
        if (length < sizeof(*input) || input->count > (length - sizeof(*input)) / sizeof(struct fuse_forget_one)) { return false; }
        const struct fuse_forget_one *entry = (const void *)(input + 1);
        for (uint32_t index = 0; index < input->count; ++index) { forget(entry[index].nodeid, entry[index].nlookup); }
        return true;
    }
    // Release may run in a kernel worker after the closing task has returned.
    if (header->opcode == FUSE_RELEASE || header->opcode == FUSE_RELEASEDIR || header->opcode == FUSE_DESTROY) {
        if (header->opcode == FUSE_RELEASE && id == CHANGES && watch.open) {
            const struct fuse_release_in *input = body;
            if (length < sizeof(*input) || input->fh != CHANGES) {
                return send_fuse(request, -EINVAL, NULL, 0);
            }
            (void)exchange('U', "", NULL, 0, NULL);
            watch = (struct watch){0};
        }
        return send_fuse(request, 0, NULL, 0);
    }
    if (header->uid != 20001 || header->gid != 20001) {
        // The trusted launcher only needs metadata for the root bind target.
        bool root_metadata = id == ROOT && (header->opcode == FUSE_GETATTR || header->opcode == FUSE_STATFS);
        if (header->uid != 0 || !root_metadata) {
            return send_fuse(request, -EACCES, NULL, 0);
        }
    }
    switch (header->opcode) {
    case FUSE_LOOKUP:
    case FUSE_CREATE: {
        bool create = header->opcode == FUSE_CREATE;
        size_t start = create ? sizeof(struct fuse_create_in) : 0;
        struct { struct fuse_entry_out entry; struct fuse_open_out file; } reply = {0};
        if (length <= start || memchr((const char *)body + start, '\0', length - start) == NULL) { break; }
        error = lookup(id, (const char *)body + start, create, &reply.entry);
        if (error == 0) {
            reply.file.fh = reply.entry.nodeid;
            reply.file.open_flags = FOPEN_DIRECT_IO;
            return send_fuse(request, 0, &reply, create ? sizeof(reply) : sizeof(reply.entry));
        }
        break;
    }
    case FUSE_SETATTR:
    case FUSE_GETATTR: {
        if (header->opcode == FUSE_SETATTR) {
            const struct fuse_setattr_in *input = body;
            if (length < sizeof(*input) || !(input->valid & FATTR_SIZE)
                || (input->valid & ~(FATTR_SIZE | FATTR_FH | FATTR_LOCKOWNER | FATTR_KILL_SUIDGID))) {
                error = -EACCES;
                break;
            }
            error = content(id, 'T', input->size, 0, NULL);
            if (error != 0) { break; }
        }
        struct fuse_attr_out reply;
        error = getattr(id, &reply);
        if (error == 0) { return send_fuse(request, 0, &reply, sizeof(reply)); }
        break;
    }
    case FUSE_OPEN:
    case FUSE_OPENDIR: {
        const struct fuse_open_in *input = body;
        if (length < sizeof(*input)) { break; }
        struct fuse_open_out reply = {.fh = id, .open_flags = FOPEN_DIRECT_IO};
        if (header->opcode == FUSE_OPENDIR) { error = id == ROOT || directory_path(id) != NULL ? 0 : -ENOTDIR; }
        else if (id == CHANGES) {
            if ((input->flags & O_ACCMODE) != O_RDONLY) { error = -EACCES; }
            else if (watch.open) { error = -EBUSY; }
            else {
                error = exchange('B', "", NULL, 0, NULL);
                watch = (struct watch){.open = error == 0};
                reply.open_flags |= FOPEN_STREAM;
            }
        } else {
            error = content(id, (input->flags & O_ACCMODE) == O_RDONLY ? 'r' : 'w', 0, 0, NULL);
        }
        if (error == 0) { return send_fuse(request, 0, &reply, sizeof(reply)); }
        break;
    }
    case FUSE_READ:
    case FUSE_READDIR: {
        const struct fuse_read_in *input = body;
        _Alignas(uint64_t) unsigned char output[FRAME];
        if (length < sizeof(*input)) { break; }
        size_t size = input->size < FRAME ? input->size : FRAME;
        if (header->opcode == FUSE_READDIR) { error = list(id, input->offset, output, size); }
        else if (id == CHANGES) {
            read_watch();
            if (watch.error != 0) { error = watch.error; }
            else if (watch.length == 0) { error = -EAGAIN; }
            else {
                size_t count = size < watch.length ? size : watch.length;
                memcpy(output, watch.bytes, count);
                watch.length -= count;
                memmove(watch.bytes, watch.bytes + count, watch.length);
                error = (int)count;
            }
        } else { error = content(id, 'r', input->offset, size, output); }
        if (error >= 0) { return send_fuse(request, 0, output, (size_t)error); }
        break;
    }
    case FUSE_WRITE: {
        const struct fuse_write_in *input = body;
        if (length < sizeof(*input) || input->size > length - sizeof(*input) || input->size > FRAME) { break; }
        error = content(id, 'w', input->offset, input->size, (unsigned char *)(input + 1));
        if (error >= 0) {
            struct fuse_write_out reply = {.size = (uint32_t)error};
            return send_fuse(request, 0, &reply, sizeof(reply));
        }
        break;
    }
    case FUSE_RENAME:
    case FUSE_RENAME2: {
        bool extended = header->opcode == FUSE_RENAME2;
        size_t start = extended ? sizeof(struct fuse_rename2_in) : sizeof(struct fuse_rename_in);
        if (length <= start) { break; }
        const struct fuse_rename2_in *input = body;
        if (extended && input->flags > 1) { error = -EINVAL; break; }
        const char *first = (const char *)body + start;
        const char *end = memchr(first, '\0', length - start);
        if (end == NULL || end + 1 >= (const char *)body + length
            || memchr(end + 1, '\0', (size_t)((const char *)body + length - end - 1)) == NULL) { break; }
        char source[MAX_PATH + 1], target[MAX_PATH + 1];
        error = join_path(id, first, source);
        if (error == 0) { error = join_path(input->newdir, end + 1, target); }
        if (error == 0) { error = exchange('N', source, target, strlen(target), NULL); }
        break;
    }
    case FUSE_UNLINK: {
        if (memchr(body, '\0', length) == NULL) { break; }
        char path[MAX_PATH + 1];
        error = join_path(id, body, path);
        if (error == 0) { error = exchange('D', path, NULL, 0, NULL); }
        break;
    }
    case FUSE_POLL: {
        const struct fuse_poll_in *input = body;
        if (id != CHANGES || !watch.open || length < sizeof(*input)) { break; }
        read_watch();
        struct fuse_poll_out reply = {.revents = watch.error != 0 ? POLLERR : watch.length != 0 ? POLLIN : 0};
        if (reply.revents == 0 && input->flags & FUSE_POLL_SCHEDULE_NOTIFY) { watch.poll_key = input->kh; }
        return send_fuse(request, 0, &reply, sizeof(reply));
    }
    case FUSE_FLUSH:
    case FUSE_FSYNC:
        error = 0;
        break;
    case FUSE_STATFS: {
        struct fuse_statfs_out result = {.st = {.bsize = 4096, .frsize = 4096, .namelen = 255}};
        return send_fuse(request, 0, &result, sizeof(result));
    }
    }
    return send_fuse(request, error, NULL, 0);
}

static int serve(void)
{
    _Alignas(uint64_t) unsigned char input[65536];
    for (;;) {
        struct pollfd fds[] = {{0, POLLIN, 0}, {device, POLLIN, 0}};
        int ready = poll(fds, 2, watch.poll_key != 0 ? 35 : -1);
        if (ready < 0 && errno == EINTR) { continue; }
        if (ready < 0) { return 1; }
        if (fds[0].revents != 0) {
            unsigned char unexpected;
            return read_exact(0, &unexpected, 1) == 0 ? 0 : 1;
        }
        if (fds[1].revents != 0) {
            ssize_t bytes = read(device, input, sizeof(input));
            if (bytes < 0 && (errno == ENODEV || errno == ECONNABORTED)) { return 0; }
            if (bytes < 0 && errno == EINTR) { continue; }
            const struct fuse_in_header *header = (const void *)input;
            if (bytes < (ssize_t)sizeof(*header) || header->len != (uint32_t)bytes
                || !dispatch(header, input + sizeof(*header), (size_t)bytes - sizeof(*header))) { return 1; }
        }
        if (!wake_watch()) { return 1; }
    }
}

int main(int argc, char **argv)
{
    struct stat in, out, target, fuse;
    if (argc != 7 || geteuid() != 0 || syscall(SYS_close_range, 3U, ~0U, 0U) != 0
        || !is_pipe(0, O_RDONLY, &in) || !is_pipe(1, O_WRONLY, &out)
        || (in.st_dev == out.st_dev && in.st_ino == out.st_ino) || lstat(argv[1], &target) != 0
        || !S_ISDIR(target.st_mode) || target.st_uid != 0 || (target.st_mode & 0777) != 0700) {
        fputs("P203 refused mount inputs or standard streams\n", stderr);
        return 1;
    }
    int config = open(argv[6], O_RDONLY | O_NOFOLLOW | O_CLOEXEC);
    char newline;
    if (config < 0 || read_exact(config, grant, sizeof(grant)) != 1 || read_exact(config, &newline, 1) != 1
        || newline != '\n' || read_exact(config, &newline, 1) != 0 || close(config) != 0) { return 1; }
    device = open("/dev/fuse", O_RDWR | O_NOFOLLOW | O_CLOEXEC);
    if (device < 0 || fstat(device, &fuse) != 0 || !S_ISCHR(fuse.st_mode)) { return 1; }
    char options[192];
    snprintf(options, sizeof(options),
        "fd=%d,rootmode=40000,user_id=20001,group_id=20001,allow_other,default_permissions,max_read=4096", device);
    if (mount("cccage-share", argv[1], "fuse.cccage-share", MS_NOSUID | MS_NODEV | MS_NOEXEC, options) != 0) {
        perror("P203 FUSE mount");
        return 1;
    }
    int marker = open(argv[2], O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0600);
    if (marker < 0 || close(marker) != 0 || !drop_privileges() || signal(SIGPIPE, SIG_IGN) == SIG_ERR) { return 1; }
    fputs("P203_BACKEND uid=20002 gid=20002 noNewPrivs=1 nonTTY=1\n", stderr);
    if (dprintf(1, "P203 %s %s %s\n", argv[3], argv[4], argv[5]) < 0) { return 1; }
    unsigned char begin[3];
    if (read_exact(0, begin, sizeof(begin)) != 1 || begin[0] != 8 || begin[1] != 0 || begin[2] != 0) { return 1; }
    return serve();
}
