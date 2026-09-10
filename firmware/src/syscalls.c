/**
 * @file    syscalls.c
 * @brief   Newlib system call stubs.
 *
 * The firmware has no filesystem and no console, so the file oriented calls
 * simply fail. Providing them here rather than linking nosys keeps the heap
 * under our control and stops the linker warning about stubs it pulls in from
 * crt0 and then garbage collects.
 */

#include <errno.h>
#include <sys/stat.h>
#include <sys/types.h>

/* First free byte after .bss, provided by the linker script. */
extern char _end;

/**
 * Grows the heap towards the stack.
 *
 * The linker script already reserves _Min_Heap_Size and _Min_Stack_Size, so
 * this only guards against a runaway allocation at run time. Nothing in the
 * firmware calls malloc on a normal path.
 */
void *_sbrk(ptrdiff_t incr)
{
    static char *heap = NULL;
    char *prev;
    char *stack = (char *)__builtin_frame_address(0);

    if (heap == NULL) {
        heap = &_end;
    }

    if ((heap + incr) > stack) {
        errno = ENOMEM;
        return (void *)-1;
    }

    prev = heap;
    heap += incr;
    return prev;
}

int _close(int file)
{
    (void)file;
    return -1;
}

int _fstat(int file, struct stat *st)
{
    (void)file;
    st->st_mode = S_IFCHR;
    return 0;
}

int _isatty(int file)
{
    (void)file;
    return 1;
}

off_t _lseek(int file, off_t ptr, int dir)
{
    (void)file;
    (void)ptr;
    (void)dir;
    return 0;
}

ssize_t _read(int file, char *ptr, size_t len)
{
    (void)file;
    (void)ptr;
    (void)len;
    return 0;
}

ssize_t _write(int file, const char *ptr, size_t len)
{
    (void)file;
    (void)ptr;
    /* Pretend everything was consumed so a stray printf cannot block. */
    return (ssize_t)len;
}

int _getpid(void)
{
    return 1;
}

int _kill(int pid, int sig)
{
    (void)pid;
    (void)sig;
    errno = EINVAL;
    return -1;
}

void _exit(int status)
{
    (void)status;
    for (;;) { }
}
