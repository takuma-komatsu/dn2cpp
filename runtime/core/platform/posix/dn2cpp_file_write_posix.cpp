#include "dn2cpp_file_write_posix.h"

#include <cerrno>
#include <sys/socket.h>
#include <sys/stat.h>
#include <unistd.h>

#ifdef F_SETNOSIGPIPE
#include "dn2cpp_core.h" // dn2cpp_never_destroyed
#include <condition_variable>
#include <map>
#include <mutex>
#include <utility>

// Darwin sends SIGPIPE to the process. /dev/fd aliases share F_SETNOSIGPIPE,
// so restore the flag only after an exclusive write to this pipe.
class Dn2CppPipeWriteGuard
{
    using Pipe = std::pair<dev_t, ino_t>;
    struct Writers
    {
        std::mutex mutex;
        std::condition_variable changed;
        std::map<Pipe, Dn2CppPipeWriteGuard*> active;
    };
    static Writers& registry()
    {
        static Writers& writers = dn2cpp_never_destroyed<Writers>();
        return writers;
    }
    Writers& writers = registry();
    Pipe pipe;
    int fd;
    bool restore = false;
    unsigned int consoleAliases = 0;

    static int pipe_flag(int fd, int command, int value = 0)
    {
        int result;
        do { result = fcntl(fd, command, value); } while (result < 0 && errno == EINTR);
        return result;
    }

    static unsigned int standard_streams_with_flag(int value)
    {
        unsigned int streams = 0;
        for (int stream = STDIN_FILENO; stream <= STDERR_FILENO; ++stream)
            if (pipe_flag(stream, F_GETNOSIGPIPE) == value)
                streams |= 1u << stream;
        return streams;
    }

public:
    Dn2CppPipeWriteGuard(int fd, const struct stat& st) : pipe(st.st_dev, st.st_ino), fd(fd)
    {
        std::unique_lock<std::mutex> lock(writers.mutex);
        writers.changed.wait(lock, [&] { return writers.active.emplace(pipe, this).second; });
    }

    bool enable()
    {
        std::lock_guard<std::mutex> lock(writers.mutex);
        int previous = pipe_flag(fd, F_GETNOSIGPIPE);
        if (previous != 0) return previous > 0;
        // Only aliases of this open description change with our flag. Separate
        // opens of a named FIFO have the same inode and independent flags.
        unsigned int clear = standard_streams_with_flag(0);
        if (pipe_flag(fd, F_SETNOSIGPIPE, 1) < 0) return false;
        restore = true;
        consoleAliases = clear & standard_streams_with_flag(1);
        return true;
    }

    static int protect_console(int stream, int handle)
    {
        Writers& writers = registry();
        std::lock_guard<std::mutex> lock(writers.mutex);
        Dn2CppPipeWriteGuard* owner = nullptr;
        if (stream >= STDIN_FILENO && stream <= STDERR_FILENO && !writers.active.empty())
        {
            struct stat st;
            if (fstat(handle, &st) < 0) return -1;
            auto it = writers.active.find(Pipe(st.st_dev, st.st_ino));
            if (it != writers.active.end() && (it->second->consoleAliases & (1u << stream)) != 0)
            {
                int previous = pipe_flag(handle, F_GETNOSIGPIPE);
                if (previous < 0) return -1;
                if (previous != 0)
                    owner = it->second;
            }
        }
        int result = pipe_flag(handle, F_SETNOSIGPIPE, 1);
        if (result == 0 && owner != nullptr)
            owner->restore = false;
        return result;
    }

    ~Dn2CppPipeWriteGuard()
    {
        int error = errno;
        {
            std::lock_guard<std::mutex> lock(writers.mutex);
            if (restore) pipe_flag(fd, F_SETNOSIGPIPE, 0);
            writers.active.erase(pipe);
        }
        writers.changed.notify_all();
        errno = error;
    }
};

int dn2cpp_console_set_no_sigpipe(int stream, int fd)
{
    return Dn2CppPipeWriteGuard::protect_console(stream, fd);
}
#else
#include <pthread.h>
#include <signal.h>
#include <time.h>
#endif

static ssize_t dn2cpp_write_no_sigpipe(int fd, const void* data, size_t count)
{
    struct stat st;
    if (fstat(fd, &st) < 0) return -1;
#ifdef MSG_NOSIGNAL
    if (S_ISSOCK(st.st_mode))
        return send(fd, data, count, MSG_NOSIGNAL);
#endif
    if (!S_ISFIFO(st.st_mode) && !S_ISSOCK(st.st_mode))
        return write(fd, data, count);
#ifdef F_SETNOSIGPIPE
    Dn2CppPipeWriteGuard guard(fd, st);
    if (!guard.enable()) return -1;
    return write(fd, data, count);
#else
    sigset_t pipe, previous, pending;
    sigemptyset(&pipe);
    sigaddset(&pipe, SIGPIPE);
    int error = pthread_sigmask(SIG_BLOCK, &pipe, &previous);
    if (error != 0)
    {
        errno = error;
        return -1;
    }
    ssize_t written = -1;
    if (sigpending(&pending) == 0)
    {
        written = write(fd, data, count);
        error = errno;
        // Linux can return a partial count and raise SIGPIPE if the reader
        // closes mid-write. A pre-existing pending signal belongs to the caller.
        if (((written < 0 && error == EPIPE) || (written > 0 && static_cast<size_t>(written) < count))
            && !sigismember(&pending, SIGPIPE))
        {
#if defined(_POSIX_REALTIME_SIGNALS) && _POSIX_REALTIME_SIGNALS >= 0
            struct timespec zero{};
            while (sigtimedwait(&pipe, nullptr, &zero) < 0 && errno == EINTR) {}
#else
            sigset_t current;
            if (sigpending(&current) == 0 && sigismember(&current, SIGPIPE))
            {
                int signal;
                while (sigwait(&pipe, &signal) == EINTR) {}
            }
#endif
        }
    }
    else
        error = errno;
    pthread_sigmask(SIG_SETMASK, &previous, nullptr);
    errno = error;
    return written;
#endif
}

int dn2cpp_file_write_bytes(std::FILE* fp, const void* data, size_t count)
{
    // A process-wide fflush must never write our bytes on an unprotected thread.
    int fd = fileno(fp);
    const char* next = static_cast<const char*>(data);
    while (count != 0)
    {
        ssize_t written = dn2cpp_write_no_sigpipe(fd, next, count);
        if (written < 0)
        {
            if (errno == EINTR) continue;
            return errno;
        }
        if (written == 0) return EIO;
        next += written;
        count -= static_cast<size_t>(written);
    }
    return 0;
}
