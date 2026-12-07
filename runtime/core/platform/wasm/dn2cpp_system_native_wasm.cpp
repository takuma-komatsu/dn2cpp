// dn2cpp_system_native_wasm.cpp — the Emscripten/MEMFS slice of the .NET PAL
// (libSystem.Native) plus the Darwin libc fallback entry points reached when
// a Web build is transpiled on a macOS host against the OSX CoreLib.
//
// platform/posix/dn2cpp_system_native.cpp is excluded from the wasm build
// (process/signal/monitor/uname/Darwin-Foundation surfaces have no Emscripten
// counterpart). The ABI is managed Interop.Sys in System.Private.CoreLib, so
// every struct layout, PAL flag and PAL error code here must equal its POSIX
// twin exactly; ILP32-sensitive layouts are asserted against sizeof(void*).
//
// The complete MEMFS filesystem closure is shipped: FileStream, SafeFileHandle,
// RandomAccess, File.*, FileInfo, Directory.*, DirectoryInfo, symlinks,
// temp directories, metadata/timestamps, vectored I/O, region locking, and
// special-folder lookup use Emscripten's virtual filesystem and its host mounts.
//
// Non-file entries present for their own reach paths:
//   * GetCryptographicallySecureRandomBytes: called directly by the portable
//     crypto digest/random adapters as well as Guid.NewGuid / RNG.
//   * GetTimestamp / GetLowResolutionTimestamp: Stopwatch.GetTimestamp and
//     user MemberReference calls to Environment.TickCount64. Stopwatch.Frequency
//     is a constant on this CoreLib, so GetTimestampResolution is omitted.
//   * InterfaceNameToIndex: named IPv6 scope parser; returns 0 (not found)
//     because a browser exposes no host network-interface namespace.
//   * SysLog / Write: DebugProvider.WriteCore's debugger and stderr sinks.
//   * Malloc / Free: C heap for BSTR allocators and in-CoreLib marshaller stubs.
//   * Errno accessors, PAL/platform error tables, and StrErrorR.
//
// No GC bounce buffer is needed on read-like fills: Boehm on Emscripten runs
// with GC_DISABLE_INCREMENTAL and no page-protection VDB, so nothing mprotects
// heap pages.
//
// On a wasm side module, an undefined PAL symbol becomes a wasm IMPORT rather
// than a link error and throws `TypeError: resolved is not a function` at its
// first call. The wasm-console executable gate and Web export import-closure
// check keep this file's definitions bound to every emitted caller.

#include "dn2cpp_wasm_fs.h"

#include <algorithm> // min
#include <cerrno>    // EINTR, EINVAL, EIO, ENAMETOOLONG, ENOMEM, ENOSYS, ENOTSUP, EWOULDBLOCK
#include <climits>   // IOV_MAX
#include <cstddef>   // offsetof, ptrdiff_t
#include <cstdint>
#include <cstdio>    // fprintf — the SysLog stand-in
#include <cstdlib>   // malloc / free / realpath
#include <cstring>   // memcpy / memset / strerror_r
#include <ctime>     // clock_gettime
#include <dirent.h>  // DIR, opendir / readdir / closedir
#include <fcntl.h>   // open, O_*, fcntl, posix_fadvise, AT_*
#include <new>       // nothrow
#include <pwd.h>     // passwd, getpwuid_r
#include <string>
#include <sys/file.h>   // flock, LOCK_*
#include <sys/stat.h>   // stat / lstat / fstat / mkdir / chmod / fchmod / utimensat / futimens
#include <sys/uio.h>    // iovec, readv / writev
#include <unistd.h>  // getentropy, read, write, pread, pwrite, link, symlink, readlink, rmdir, unlink, access, geteuid, getegid, getgroups, getcwd
#include <vector>

// Managed Interop.Sys.TimeSpec: two int64 fields regardless of target word size.
struct Dn2CppPalTimeSpec
{
    int64_t tv_sec;
    int64_t tv_nsec;
};
static_assert(sizeof(Dn2CppPalTimeSpec) == 16, "managed TimeSpec is 16 bytes");
static_assert(offsetof(Dn2CppPalTimeSpec, tv_nsec) == 8, "TvNsec at 8");

// ======================= Emscripten MEMFS bookkeeping ======================
// Kept outside extern "C" because the helpers use C++ containers. All state is
// process-lifetime (allocated once, never torn down at exit) so module unload
// has no destructor ordering hazard on SIDE_MODULE=2.
namespace
{

static_assert(sizeof(static_cast<struct dirent*>(nullptr)->d_name) - 1 == 255,
              "dirent::d_name holds 255 bytes plus NUL");

// Enforce POSIX NAME_MAX (255 bytes per path component) so directory enumeration
// cannot truncate created names inside struct dirent::d_name.
int dn2cpp_pal_check_name_max(const char* path)
{
    if (path == nullptr)
        return 0;
    const char* p = path;
    while (*p != '\0')
    {
        while (*p == '/')
            p++;
        const char* start = p;
        while (*p != '\0' && *p != '/')
            p++;
        if (static_cast<size_t>(p - start) > 255)
        {
            errno = ENAMETOOLONG;
            return -1;
        }
    }
    return 0;
}

// Emscripten's writeStat computes tv_sec = Math.floor(ms / 1000) and
// tv_nsec = (ms % 1000) * 1e6, producing a negative tv_nsec for pre-1970
// sub-second timestamps while tv_sec is already floored.
void dn2cpp_pal_normalize_timespec(const struct timespec& ts, int64_t* secOut, int64_t* nsecOut)
{
    int64_t sec = static_cast<int64_t>(ts.tv_sec);
    int64_t nsec = static_cast<int64_t>(ts.tv_nsec);
    if (nsec < 0)
        nsec += 1000000000LL;
    *secOut = sec;
    *nsecOut = nsec;
}

bool dn2cpp_pal_valid_timespec(const Dn2CppPalTimeSpec& ts)
{
    return (ts.tv_nsec >= 0 && ts.tv_nsec <= 999999999LL)
        || ts.tv_nsec == UTIME_NOW
        || ts.tv_nsec == UTIME_OMIT;
}

// Read the full UTF-8 symlink target. Grow while close to capacity so Emscripten's
// UTF-8 boundary truncation in readlinkat cannot be mistaken for a complete read.
int dn2cpp_pal_readlink_full(const char* path, std::string& out)
{
    if (path == nullptr)
    {
        errno = EFAULT;
        return -1;
    }
    size_t cap = 256;
    constexpr size_t kMaxCap = 1u << 20;
    for (;;)
    {
        out.resize(cap);
        ssize_t n = ::readlink(path, &out[0], cap);
        if (n < 0)
            return -1;
        if (static_cast<size_t>(n) + 8 < cap || cap >= kMaxCap)
        {
            out.resize(static_cast<size_t>(n));
            return 0;
        }
        cap *= 2;
    }
}

struct Dn2CppPalFileLock
{
    int fd;
    dev_t dev;
    ino_t ino;
    bool exclusive;
};

std::vector<Dn2CppPalFileLock>& dn2cpp_pal_file_locks()
{
    static auto* locks = new std::vector<Dn2CppPalFileLock>();
    return *locks;
}

void dn2cpp_pal_release_lock_for_fd(int fd)
{
    auto& locks = dn2cpp_pal_file_locks();
    for (size_t i = 0; i < locks.size(); )
    {
        if (locks[i].fd == fd)
            locks.erase(locks.begin() + static_cast<std::ptrdiff_t>(i));
        else
            i++;
    }
}

struct Dn2CppPalOpenFd
{
    int fd;
    dev_t dev;
    ino_t ino;
    std::string absPath;
    bool unlinked;
};

std::vector<Dn2CppPalOpenFd>& dn2cpp_pal_open_fds()
{
    static auto* fds = new std::vector<Dn2CppPalOpenFd>();
    return *fds;
}

struct Dn2CppPalTimeOverlay
{
    dev_t dev;
    ino_t ino;
    bool hasAtime;
    Dn2CppPalTimeSpec atime;
    struct timespec baseAtime;
    bool hasMtime;
    Dn2CppPalTimeSpec mtime;
    struct timespec baseMtime;
};

std::vector<Dn2CppPalTimeOverlay>& dn2cpp_pal_time_overlays()
{
    static auto* overlays = new std::vector<Dn2CppPalTimeOverlay>();
    return *overlays;
}

void dn2cpp_pal_erase_time_overlay(dev_t dev, ino_t ino)
{
    auto& overlays = dn2cpp_pal_time_overlays();
    for (size_t i = 0; i < overlays.size(); )
    {
        if (overlays[i].dev == dev && overlays[i].ino == ino)
            overlays.erase(overlays.begin() + static_cast<std::ptrdiff_t>(i));
        else
            i++;
    }
}

void dn2cpp_pal_invalidate_mtime_overlay_for_fd(int fd)
{
    auto& overlays = dn2cpp_pal_time_overlays();
    if (overlays.empty())
        return;
    int savedErrno = errno;
    struct stat st;
    if (::fstat(fd, &st) == 0)
    {
        for (size_t i = 0; i < overlays.size(); i++)
        {
            auto& ov = overlays[i];
            if (ov.dev != st.st_dev || ov.ino != st.st_ino)
                continue;
            ov.hasMtime = false;
            if (!ov.hasAtime && !ov.hasMtime)
                overlays.erase(overlays.begin() + static_cast<std::ptrdiff_t>(i));
            break;
        }
    }
    errno = savedErrno;
}

bool dn2cpp_pal_canonical_existing(const char* path, std::string& out)
{
    if (path == nullptr || path[0] == '\0')
        return false;
    char* resolved = ::realpath(path, nullptr);
    if (resolved == nullptr)
        return false;
    // musl preserves an initial "//", which MEMFS resolves to the same root as "/".
    out.assign(resolved[1] == '/' ? resolved + 1 : resolved);
    std::free(resolved);
    return true;
}

// Resolve a directory entry path by canonicalizing only its parent directory
// so a symlink leaf is not followed.
bool dn2cpp_pal_canonical_entry(const char* path, std::string& out)
{
    if (path == nullptr || path[0] == '\0')
    {
        errno = path == nullptr ? EFAULT : ENOENT;
        return false;
    }
    std::string s(path);
    while (s.size() > 1 && s.back() == '/')
        s.pop_back();
    if (s == "/")
    {
        out = "/";
        return true;
    }
    size_t slash = s.rfind('/');
    std::string parent;
    std::string leaf;
    if (slash == std::string::npos)
    {
        parent = ".";
        leaf = s;
    }
    else if (slash == 0)
    {
        parent = "/";
        leaf = s.substr(1);
    }
    else
    {
        parent = s.substr(0, slash);
        leaf = s.substr(slash + 1);
    }
    if (!dn2cpp_pal_canonical_existing(parent.c_str(), out))
        return false;
    if (leaf == ".")
        return true;
    if (out.empty() || out.back() != '/')
        out.push_back('/');
    out.append(leaf);
    return true;
}

bool dn2cpp_pal_is_descendant(const std::string& path, const std::string& parent)
{
    return path.size() > parent.size() && path.compare(0, parent.size(), parent) == 0
        && (parent == "/" || path[parent.size()] == '/');
}

std::string s_watched_directory;
bool s_directory_changed = false;

bool dn2cpp_pal_names_inode(const std::string& path, const struct stat& fdStat)
{
    struct stat st;
    return ::lstat(path.c_str(), &st) == 0 && st.st_dev == fdStat.st_dev && st.st_ino == fdStat.st_ino;
}

bool dn2cpp_pal_refresh_fd_path(std::string& path, const struct stat& fdStat)
{
    if (dn2cpp_pal_names_inode(path, fdStat))
        return true;
    if (s_watched_directory.empty())
        return false;

    // An embedder's rename bypasses our fd table. MEMFS also keeps the old name
    // in /proc/self/fd. Search the watched tree only when that name is stale.
    std::vector<std::string> directories{ s_watched_directory };
    while (!directories.empty())
    {
        std::string parent = std::move(directories.back());
        directories.pop_back();
        DIR* dir = ::opendir(parent.c_str());
        if (dir == nullptr)
            continue;
        if (parent.back() != '/')
            parent.push_back('/');
        while (struct dirent* entry = ::readdir(dir))
        {
            if (std::strcmp(entry->d_name, ".") == 0 || std::strcmp(entry->d_name, "..") == 0)
                continue;
            if (entry->d_ino == fdStat.st_ino)
            {
                std::string candidate = parent + entry->d_name;
                if (dn2cpp_pal_names_inode(candidate, fdStat))
                {
                    path = std::move(candidate);
                    ::closedir(dir);
                    return true;
                }
            }
            if (entry->d_type == DT_DIR)
                directories.push_back(parent + entry->d_name);
        }
        ::closedir(dir);
    }
    return false;
}

void dn2cpp_pal_changed_canonical(const std::string& path, bool truncated = false)
{
    if ((s_directory_changed && !truncated) || s_watched_directory.empty())
        return;
    if (path != s_watched_directory && !dn2cpp_pal_is_descendant(path, s_watched_directory))
        return;
    s_directory_changed = true;
    if (truncated)
    {
        // MEMFS changes the length without updating mtime. IDBFS compares mtimes
        // to decide which contents to store.
        const struct timespec times[] = { { 0, UTIME_OMIT }, { 0, UTIME_NOW } };
        ::utimensat(AT_FDCWD, path.c_str(), times, AT_SYMLINK_NOFOLLOW);
    }
}

void dn2cpp_pal_changed_path(const char* path, bool followLeaf)
{
    if (s_directory_changed || s_watched_directory.empty())
        return;
    int savedErrno = errno;
    std::string canonical;
    if (followLeaf ? dn2cpp_pal_canonical_existing(path, canonical) : dn2cpp_pal_canonical_entry(path, canonical))
        dn2cpp_pal_changed_canonical(canonical);
    errno = savedErrno;
}

bool dn2cpp_pal_fd_path(int fd, const struct stat& fdStat, std::string& path)
{
    for (auto& entry : dn2cpp_pal_open_fds())
    {
        if (entry.fd == fd && entry.dev == fdStat.st_dev && entry.ino == fdStat.st_ino)
        {
            if (entry.unlinked || !dn2cpp_pal_refresh_fd_path(entry.absPath, fdStat))
                return false;
            path = entry.absPath;
            return true;
        }
    }
    // stdio and externally supplied SafeFileHandles bypass SystemNative_Open.
    if (s_watched_directory.empty())
        return false;
    char descriptor[40];
    std::snprintf(descriptor, sizeof(descriptor), "/proc/self/fd/%d", fd);
    if (dn2cpp_pal_readlink_full(descriptor, path) != 0)
        path.clear();
    return dn2cpp_pal_refresh_fd_path(path, fdStat);
}

void dn2cpp_pal_changed_fd(int fd, bool truncated = false)
{
    if ((s_directory_changed && !truncated) || s_watched_directory.empty())
        return;
    int savedErrno = errno;
    struct stat fdStat;
    std::string path;
    if (::fstat(fd, &fdStat) == 0 && (S_ISREG(fdStat.st_mode) || S_ISDIR(fdStat.st_mode))
        && dn2cpp_pal_fd_path(fd, fdStat, path))
        dn2cpp_pal_changed_canonical(path, truncated);
    errno = savedErrno;
}

void dn2cpp_pal_file_written(int fd)
{
    dn2cpp_pal_invalidate_mtime_overlay_for_fd(fd);
    dn2cpp_pal_changed_fd(fd);
}

void dn2cpp_pal_forget_open_fd(int fd, bool retireUnlinkedOverlay)
{
    auto& fds = dn2cpp_pal_open_fds();
    bool found = false;
    bool wasUnlinked = false;
    dev_t closedDev = 0;
    ino_t closedIno = 0;
    std::string closedPath;
    for (size_t i = 0; i < fds.size(); )
    {
        if (fds[i].fd == fd)
        {
            found = true;
            wasUnlinked = wasUnlinked || fds[i].unlinked;
            closedDev = fds[i].dev;
            closedIno = fds[i].ino;
            closedPath = std::move(fds[i].absPath);
            fds.erase(fds.begin() + static_cast<std::ptrdiff_t>(i));
        }
        else
        {
            i++;
        }
    }
    if (retireUnlinkedOverlay && found && !dn2cpp_pal_time_overlays().empty())
    {
        bool gone = wasUnlinked;
        if (!gone)
        {
            struct stat st;
            gone = (::lstat(closedPath.c_str(), &st) != 0
                || st.st_dev != closedDev
                || st.st_ino != closedIno);
        }
        if (gone)
        {
            bool stillOpen = false;
            for (const auto& entry : fds)
            {
                if (entry.dev == closedDev && entry.ino == closedIno)
                {
                    stillOpen = true;
                    break;
                }
            }
            if (!stillOpen)
                dn2cpp_pal_erase_time_overlay(closedDev, closedIno);
        }
    }
}

void dn2cpp_pal_track_open_fd(int fd, const char* path, bool created, bool truncated)
{
    dn2cpp_pal_forget_open_fd(fd, false);
    struct stat st;
    if (::fstat(fd, &st) != 0)
        return;
    std::string absPath;
    if (!dn2cpp_pal_canonical_existing(path, absPath))
        return;
    if (created || (truncated && S_ISREG(st.st_mode)))
        dn2cpp_pal_changed_canonical(absPath, truncated);
    dn2cpp_pal_open_fds().push_back(Dn2CppPalOpenFd{ fd, st.st_dev, st.st_ino, std::move(absPath), false });
}

struct Dn2CppWasmDirEntry
{
    std::string name;
    int32_t inodeType;
};

// Snapshot directory entries at OpenDir time so enumeration survives both
// directory renames and deletion of pending entries during iteration.
struct Dn2CppWasmDir
{
    std::vector<Dn2CppWasmDirEntry> entries;
    size_t index = 0;
    int readErr = 0;
};

} // namespace

void dn2cpp_wasm_watch_directory(const char* path)
{
    s_watched_directory = path;
    s_directory_changed = false;
}

bool dn2cpp_wasm_take_directory_changes()
{
    bool changed = s_directory_changed;
    s_directory_changed = false;
    return changed;
}

void dn2cpp_wasm_file_truncated(int fd)
{
    dn2cpp_pal_changed_fd(fd, true);
}

extern "C" {

// pal_networking.c SystemNative_InterfaceNameToIndex. Emscripten applications
// have no host interface namespace to query: browser networking is mediated by
// the host and does not expose interface indexes. Zero is if_nametoindex(3)'s
// documented not-found result and is the answer the managed parser already handles.
uint32_t SystemNative_InterfaceNameToIndex(char* interfaceName)
{
    if (interfaceName == nullptr)
        errno = EINVAL;
    return 0;
}

// pal_random.c SystemNative_GetCryptographicallySecureRandomBytes: the entropy
// source behind Guid.NewGuid / RandomNumberGenerator. The portable
// dn2cpp_apple_crypto_random.cpp adapter also consumes this ABI when the real
// BCL reaches RandomNumberGenerator through AppleCryptoNative_GetRandomBytes.
// Returns 0 on success, -1 on failure — the managed forwarder
// (Interop.GetCryptographicallySecureRandomBytes) throws CryptographicException
// on nonzero. The contract is the POSIX one, verbatim; only the backend differs.
//
// Real randomness is required, and Emscripten supplies it: its musl getentropy
// is backed by the host CSPRNG (crypto.getRandomValues in a browser,
// crypto.randomBytes under node), not by a seeded PRNG. Two NewGuid() results
// must differ across calls AND across runs, which a deterministic fill would
// quietly break — that is the failure the non-secure hash-seed source
// (dn2cpp_fill_nonsecure_random) is allowed and this one is not.
//
// No GC bounce buffer here, unlike the POSIX twin. That bounce exists because
// Boehm's incremental mode mprotects heap pages, so a kernel write through to
// one faults with EFAULT instead of trapping into the collector's handler. The
// Boehm GC is built on this axis, but incremental mode is not — there is no
// page-protection VDB under Emscripten, so the collector is compiled with
// GC_DISABLE_INCREMENTAL and dn2cpp_gc.cpp forces the mode off. Nothing
// mprotects anything, so there is no hazard to bounce around.
int32_t SystemNative_GetCryptographicallySecureRandomBytes(uint8_t* buffer, int32_t bufferLength)
{
    if (buffer == nullptr || bufferLength < 0)
        return -1;

    // getentropy caps each request at 256 bytes; loop for larger fills.
    size_t remaining = static_cast<size_t>(bufferLength);
    uint8_t* cursor = buffer;
    while (remaining > 0)
    {
        size_t chunk = remaining > 256 ? 256 : remaining;
        if (::getentropy(cursor, chunk) != 0)
            return -1;
        cursor += chunk;
        remaining -= chunk;
    }
    return 0;
}

// pal_time.c's monotonic clocks, the POSIX twins' bodies verbatim. Emscripten's
// musl supplies clock_gettime, and a side module resolves it from the main module
// the same way it resolves the rest of libc.
uint64_t SystemNative_GetTimestamp(void)
{
    struct timespec ts;
    if (::clock_gettime(CLOCK_MONOTONIC, &ts) != 0)
        return 0;
    return (uint64_t)ts.tv_sec * 1000000000ULL + (uint64_t)ts.tv_nsec;
}

int64_t SystemNative_GetLowResolutionTimestamp(void)
{
    struct timespec ts;
    if (::clock_gettime(CLOCK_MONOTONIC, &ts) != 0)
        return 0;
    return (int64_t)ts.tv_sec * 1000 + (int64_t)(ts.tv_nsec / 1000000);
}

// pal_io.c SystemNative_SysLog, the sink DebugProvider.WriteToDebugger falls to
// once Debugger.IsLogging const-folds false — a Trace/Debug write reaches it from
// any game that logs, and on a side module an undefined one throws at the first
// call. A browser has no syslog, so this writes stderr (the browser console);
// `message` is the format ("%s") and `arg1` its argument, as on the POSIX twin.
void SystemNative_SysLog(int32_t priority, const char* message, const char* arg1)
{
    (void)priority;
#if defined(__clang__)
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wformat-nonliteral"
#endif
    ::fprintf(stderr, message, arg1);
#if defined(__clang__)
#pragma clang diagnostic pop
#endif
    ::fputc('\n', stderr);
}

// pal_io.c SystemNative_Write, the other half of DebugProvider.WriteCore. Takes an
// already-open fd, so it needs nothing from the file-I/O closure: under Emscripten
// 1 and 2 reach the JS console and any other fd is MEMFS. Contract is the POSIX
// twin's — bytes written, or -1 with errno set.
//
// No GC bounce buffer here, for the same reason the CSPRNG needs none: nothing
// mprotects the heap on this axis.
int32_t SystemNative_Write(intptr_t fd, const void* buffer, int32_t bufferSize)
{
    ssize_t n;
    while ((n = ::write((int)fd, buffer, (size_t)bufferSize)) < 0 && errno == EINTR)
    {
    }
    if (n > 0)
        dn2cpp_pal_file_written((int)fd);
    return (int32_t)n;
}

// The PAL's C-heap pair, the POSIX twins verbatim. Emscripten's dlmalloc backs it.
// This is not the GC heap: a block from here is invisible to the collector and must
// be freed through Free.
void* SystemNative_Malloc(uintptr_t size)
{
    return std::malloc(size == 0 ? 1 : size); // malloc(0) may return NULL; .NET expects a pointer
}

void SystemNative_Free(void* ptr)
{
    std::free(ptr);
}

// The errno slot, reached by every managed retry loop over a PAL call that can fail —
// DebugProvider's stderr loop is the one here. Emscripten's musl gives each of them a
// real errno; the managed side maps the value itself.
int32_t SystemNative_GetErrNo(void)
{
    return errno;
}

void SystemNative_SetErrNo(int32_t error)
{
    errno = error;
}

// ============================ PAL error codes ==============================
// Interop.Error (managed) values: 0x1XXXX per errno, ENONSTANDARD for an errno
// with no PAL equivalent. These two tables ARE the ABI, so they are the POSIX
// twin's verbatim, host guards and all — musl defines every errno they name, and
// a value that differs between the two files is a silently mis-mapped exception.

#define DN2CPP_PAL_ENONSTANDARD 0x1FFFF

int32_t SystemNative_ConvertErrorPlatformToPal(int32_t platformErrno)
{
    switch (platformErrno)
    {
        case 0: return 0x0;
        case E2BIG: return 0x10001;
        case EACCES: return 0x10002;
        case EADDRINUSE: return 0x10003;
        case EADDRNOTAVAIL: return 0x10004;
        case EAFNOSUPPORT: return 0x10005;
        case EWOULDBLOCK: return 0x10006; // == EAGAIN
        case EALREADY: return 0x10007;
        case EBADF: return 0x10008;
        case EBADMSG: return 0x10009;
        case EBUSY: return 0x1000A;
        case ECANCELED: return 0x1000B;
        case ECHILD: return 0x1000C;
        case ECONNABORTED: return 0x1000D;
        case ECONNREFUSED: return 0x1000E;
        case ECONNRESET: return 0x1000F;
        case EDEADLK: return 0x10010;
        case EDESTADDRREQ: return 0x10011;
        case EDOM: return 0x10012;
        case EDQUOT: return 0x10013;
        case EEXIST: return 0x10014;
        case EFAULT: return 0x10015;
        case EFBIG: return 0x10016;
        case EHOSTUNREACH: return 0x10017;
        case EIDRM: return 0x10018;
        case EILSEQ: return 0x10019;
        case EINPROGRESS: return 0x1001A;
        case EINTR: return 0x1001B;
        case EINVAL: return 0x1001C;
        case EIO: return 0x1001D;
        case EISCONN: return 0x1001E;
        case EISDIR: return 0x1001F;
        case ELOOP: return 0x10020;
        case EMFILE: return 0x10021;
        case EMLINK: return 0x10022;
        case EMSGSIZE: return 0x10023;
        case EMULTIHOP: return 0x10024;
        case ENAMETOOLONG: return 0x10025;
        case ENETDOWN: return 0x10026;
        case ENETRESET: return 0x10027;
        case ENETUNREACH: return 0x10028;
        case ENFILE: return 0x10029;
        case ENOBUFS: return 0x1002A;
        case ENODEV: return 0x1002C;
        case ENOENT: return 0x1002D;
        case ENOEXEC: return 0x1002E;
        case ENOLCK: return 0x1002F;
        case ENOLINK: return 0x10030;
        case ENOMEM: return 0x10031;
        case ENOMSG: return 0x10032;
        case ENOPROTOOPT: return 0x10033;
        case ENOSPC: return 0x10034;
        case ENOSYS: return 0x10037;
        case ENOTCONN: return 0x10038;
        case ENOTDIR: return 0x10039;
#if ENOTEMPTY != EEXIST // identical on some SysV-descended platforms
        case ENOTEMPTY: return 0x1003A;
#endif
#ifdef ENOTRECOVERABLE
        case ENOTRECOVERABLE: return 0x1003B;
#endif
        case ENOTSOCK: return 0x1003C;
        case ENOTSUP: return 0x1003D; // == EOPNOTSUPP
        case ENOTTY: return 0x1003E;
        case ENXIO: return 0x1003F;
        case EOVERFLOW: return 0x10040;
#ifdef EOWNERDEAD
        case EOWNERDEAD: return 0x10041;
#endif
        case EPERM: return 0x10042;
        case EPIPE: return 0x10043;
        case EPROTO: return 0x10044;
        case EPROTONOSUPPORT: return 0x10045;
        case EPROTOTYPE: return 0x10046;
        case ERANGE: return 0x10047;
        case EROFS: return 0x10048;
        case ESPIPE: return 0x10049;
        case ESRCH: return 0x1004A;
        case ESTALE: return 0x1004B;
        case ETIMEDOUT: return 0x1004D;
        case ETXTBSY: return 0x1004E;
        case EXDEV: return 0x1004F;
#ifdef ESOCKTNOSUPPORT
        case ESOCKTNOSUPPORT: return 0x1005E;
#endif
        case EPFNOSUPPORT: return 0x10060;
        case ESHUTDOWN: return 0x1006C;
        case EHOSTDOWN: return 0x10070;
#ifdef ENODATA
        case ENODATA: return 0x10071;
#endif
        default: return DN2CPP_PAL_ENONSTANDARD;
    }
}

int32_t SystemNative_ConvertErrorPalToPlatform(int32_t palError)
{
    switch (palError)
    {
        case 0x0: return 0;
        case 0x10001: return E2BIG;
        case 0x10002: return EACCES;
        case 0x10003: return EADDRINUSE;
        case 0x10004: return EADDRNOTAVAIL;
        case 0x10005: return EAFNOSUPPORT;
        case 0x10006: return EWOULDBLOCK;
        case 0x10007: return EALREADY;
        case 0x10008: return EBADF;
        case 0x10009: return EBADMSG;
        case 0x1000A: return EBUSY;
        case 0x1000B: return ECANCELED;
        case 0x1000C: return ECHILD;
        case 0x1000D: return ECONNABORTED;
        case 0x1000E: return ECONNREFUSED;
        case 0x1000F: return ECONNRESET;
        case 0x10010: return EDEADLK;
        case 0x10011: return EDESTADDRREQ;
        case 0x10012: return EDOM;
        case 0x10013: return EDQUOT;
        case 0x10014: return EEXIST;
        case 0x10015: return EFAULT;
        case 0x10016: return EFBIG;
        case 0x10017: return EHOSTUNREACH;
        case 0x10018: return EIDRM;
        case 0x10019: return EILSEQ;
        case 0x1001A: return EINPROGRESS;
        case 0x1001B: return EINTR;
        case 0x1001C: return EINVAL;
        case 0x1001D: return EIO;
        case 0x1001E: return EISCONN;
        case 0x1001F: return EISDIR;
        case 0x10020: return ELOOP;
        case 0x10021: return EMFILE;
        case 0x10022: return EMLINK;
        case 0x10023: return EMSGSIZE;
        case 0x10024: return EMULTIHOP;
        case 0x10025: return ENAMETOOLONG;
        case 0x10026: return ENETDOWN;
        case 0x10027: return ENETRESET;
        case 0x10028: return ENETUNREACH;
        case 0x10029: return ENFILE;
        case 0x1002A: return ENOBUFS;
        case 0x1002C: return ENODEV;
        case 0x1002D: return ENOENT;
        case 0x1002E: return ENOEXEC;
        case 0x1002F: return ENOLCK;
        case 0x10030: return ENOLINK;
        case 0x10031: return ENOMEM;
        case 0x10032: return ENOMSG;
        case 0x10033: return ENOPROTOOPT;
        case 0x10034: return ENOSPC;
        case 0x10037: return ENOSYS;
        case 0x10038: return ENOTCONN;
        case 0x10039: return ENOTDIR;
        case 0x1003A: return ENOTEMPTY;
#ifdef ENOTRECOVERABLE
        case 0x1003B: return ENOTRECOVERABLE;
#endif
        case 0x1003C: return ENOTSOCK;
        case 0x1003D: return ENOTSUP;
        case 0x1003E: return ENOTTY;
        case 0x1003F: return ENXIO;
        case 0x10040: return EOVERFLOW;
#ifdef EOWNERDEAD
        case 0x10041: return EOWNERDEAD;
#endif
        case 0x10042: return EPERM;
        case 0x10043: return EPIPE;
        case 0x10044: return EPROTO;
        case 0x10045: return EPROTONOSUPPORT;
        case 0x10046: return EPROTOTYPE;
        case 0x10047: return ERANGE;
        case 0x10048: return EROFS;
        case 0x10049: return ESPIPE;
        case 0x1004A: return ESRCH;
        case 0x1004B: return ESTALE;
        case 0x1004D: return ETIMEDOUT;
        case 0x1004E: return ETXTBSY;
        case 0x1004F: return EXDEV;
        default: return -1; // ENONSTANDARD / unknown: no platform equivalent
    }
}

// StrErrorR(platform errno, buffer, size) → the message. The managed caller treats
// a null return as "buffer too small" and retries with a larger one.
//
// Unconditionally the XSI form: musl has no GNU strerror_r, so unlike the POSIX
// twin there is nothing here to select between.
const char* SystemNative_StrErrorR(int32_t platformErrno, char* buffer, int32_t bufferSize)
{
    int r = ::strerror_r(platformErrno, buffer, (size_t)bufferSize);
    if (r == 0 || r == ERANGE)
        return buffer; // ERANGE = truncated, still NUL-terminated
    std::snprintf(buffer, (size_t)bufferSize, "Unknown error %d", platformErrno);
    return buffer;
}

// ======================= file I/O against MEMFS ============================

// PAL OpenFlags (managed Interop.Sys.OpenFlags) → host O_* bits. Undefined bits
// and access mode 3 are rejected with EINVAL.
intptr_t SystemNative_Open(const char* path, int32_t flags, int32_t mode)
{
    if ((flags & ~0x13F3) != 0 || (flags & 0x3) == 0x3)
    {
        errno = EINVAL;
        return -1;
    }
    if (dn2cpp_pal_check_name_max(path) < 0)
        return -1;
    int f;
    switch (flags & 0x3)
    {
        case 0: f = O_RDONLY; break;
        case 1: f = O_WRONLY; break;
        default: f = O_RDWR; break;
    }
    if (flags & 0x10) f |= O_CLOEXEC;
    if (flags & 0x20) f |= O_CREAT;
    if (flags & 0x40) f |= O_EXCL;
    if (flags & 0x80) f |= O_TRUNC;
    if (flags & 0x100) f |= O_SYNC;
    if (flags & 0x200) f |= O_NOFOLLOW;
    if ((flags & 0x60) == 0x60) f |= O_NOFOLLOW; // O_CREAT | O_EXCL must not follow a dangling symlink
    if (flags & 0x1000) f |= O_DIRECTORY;
    bool created = (f & (O_CREAT | O_EXCL)) == (O_CREAT | O_EXCL);
    if ((f & (O_CREAT | O_EXCL | O_TRUNC)) == O_CREAT && !s_watched_directory.empty() && !s_directory_changed)
    {
        // OpenOrCreate and Append also request O_CREAT on existing files.
        // The page is single-threaded across this lookup and open.
        int savedErrno = errno;
        struct stat st;
        created = ::stat(path, &st) < 0 && errno == ENOENT;
        errno = savedErrno;
    }
    int fd;
    while ((fd = ::open(path, f, (mode_t)mode)) < 0 && errno == EINTR)
    {
    }
    if (fd >= 0)
    {
        int savedErrno = errno;
        dn2cpp_pal_track_open_fd(fd, path, created, (f & O_TRUNC) != 0);
        errno = savedErrno;
    }
    return fd;
}

int32_t SystemNative_Close(intptr_t fd)
{
    // No EINTR retry: POSIX leaves the fd state unspecified after EINTR and
    // retrying can close a recycled descriptor (the real PAL doesn't retry either).
    int r = ::close((int)fd);
    int savedErrno = errno;
    dn2cpp_pal_release_lock_for_fd((int)fd);
    dn2cpp_pal_forget_open_fd((int)fd, true);
    errno = savedErrno;
    return r;
}

// How SafeFileHandle.IsAsync learns the mode of a descriptor it did not open itself.
// A null out-pointer answers the PAL's EFAULT code directly, like the real PAL.
int32_t SystemNative_FcntlGetIsNonBlocking(intptr_t fd, int32_t* isNonBlocking)
{
    if (isNonBlocking == nullptr)
        return SystemNative_ConvertErrorPlatformToPal(EFAULT);
    int flags = ::fcntl((int)fd, F_GETFL);
    if (flags == -1)
    {
        *isNonBlocking = 0;
        return -1;
    }
    *isNonBlocking = (flags & O_NONBLOCK) != 0 ? 1 : 0;
    return 0;
}

intptr_t SystemNative_MksTemps(char* pathTemplate, int32_t suffixLength)
{
    if (dn2cpp_pal_check_name_max(pathTemplate) < 0)
        return -1;
    int descriptor;
    do { descriptor = ::mkstemps(pathTemplate, suffixLength); } while (descriptor < 0 && errno == EINTR);
    if (descriptor >= 0)
    {
        int savedErrno = errno;
        dn2cpp_pal_track_open_fd(descriptor, pathTemplate, true, false);
        errno = savedErrno;
    }
    return descriptor;
}

int32_t SystemNative_Read(intptr_t fd, void* buffer, int32_t bufferSize)
{
    if (bufferSize < 0)
        bufferSize = 0;
    ssize_t n;
    while ((n = ::read((int)fd, buffer, (size_t)bufferSize)) < 0 && errno == EINTR)
    {
    }
    return (int32_t)n;
}

int32_t SystemNative_PRead(intptr_t fd, void* buffer, int32_t bufferSize, int64_t fileOffset)
{
    if (bufferSize < 0)
        bufferSize = 0;
    ssize_t n;
    while ((n = ::pread((int)fd, buffer, (size_t)bufferSize, (off_t)fileOffset)) < 0
           && errno == EINTR)
    {
    }
    return (int32_t)n;
}

int32_t SystemNative_PWrite(intptr_t fd, const void* buffer, int32_t bufferSize, int64_t fileOffset)
{
    ssize_t n;
    while ((n = ::pwrite((int)fd, buffer, (size_t)bufferSize, (off_t)fileOffset)) < 0
           && errno == EINTR)
    {
    }
    if (n > 0)
        dn2cpp_pal_file_written((int)fd);
    return (int32_t)n;
}

// RandomAccess's transfers for a descriptor in O_NONBLOCK mode. The POSIX twin waits
// in poll(2) when the descriptor is not ready. The page's one thread cannot wait for
// readiness nothing else can produce, so EAGAIN is reported to the managed caller.
int32_t SystemNative_ReadFromNonblocking(intptr_t fd, void* buffer, int32_t bufferSize)
{
    return SystemNative_Read(fd, buffer, bufferSize);
}

int32_t SystemNative_WriteToNonblocking(intptr_t fd, const void* buffer, int32_t bufferSize)
{
    return SystemNative_Write(fd, buffer, bufferSize);
}

// PAL SeekWhence values equal the host SEEK_SET/SEEK_CUR/SEEK_END (0/1/2).
int64_t SystemNative_LSeek(intptr_t fd, int64_t offset, int32_t whence)
{
    return (int64_t)::lseek((int)fd, (off_t)offset, whence);
}

int32_t SystemNative_FSync(intptr_t fd)
{
    int r;
    while ((r = ::fsync((int)fd)) < 0 && errno == EINTR)
    {
    }
    return r;
}

int32_t SystemNative_FTruncate(intptr_t fd, int64_t length)
{
    int r;
    while ((r = ::ftruncate((int)fd, (off_t)length)) < 0 && errno == EINTR)
    {
    }
    // Emscripten's ftruncate checks current mode bits rather than open flags; a newly
    // created writable fd with read-only mode (e.g. File.Copy from a read-only source)
    // already at `length` should treat the no-op truncate as success.
    if (r < 0 && errno == EACCES)
    {
        int fl = ::fcntl((int)fd, F_GETFL);
        struct stat st;
        if (fl != -1 && (fl & O_ACCMODE) != O_RDONLY
            && ::fstat((int)fd, &st) == 0
            && S_ISREG(st.st_mode)
            && st.st_size == (off_t)length)
        {
            r = 0;
        }
        else
        {
            errno = EACCES;
        }
    }
    if (r == 0)
    {
        dn2cpp_pal_invalidate_mtime_overlay_for_fd((int)fd);
        dn2cpp_wasm_file_truncated((int)fd);
    }
    return r;
}

// In-process per-inode advisory lock table. Emscripten's ::flock is a no-op, so
// enforcing BSD LOCK_SH/LOCK_EX/LOCK_UN here makes FileShare work and stops
// File.Copy(path, samePath, overwrite: true) from truncating the source before copy.
// On single-threaded wasm every conflict returns EWOULDBLOCK immediately.
int32_t SystemNative_FLock(intptr_t fd, int32_t operation)
{
    static_assert(LOCK_SH == 1 && LOCK_EX == 2 && LOCK_NB == 4 && LOCK_UN == 8,
                  "PAL LockOperations must match host LOCK_* constants");
    int baseOp = operation & ~LOCK_NB;
    if (baseOp != LOCK_SH && baseOp != LOCK_EX && baseOp != LOCK_UN)
    {
        errno = EINVAL;
        return -1;
    }

    struct stat st;
    int r;
    while ((r = ::fstat((int)fd, &st)) < 0 && errno == EINTR)
    {
    }
    if (r != 0)
        return -1;

    if (baseOp == LOCK_UN)
    {
        dn2cpp_pal_release_lock_for_fd((int)fd);
        return 0;
    }

    // Prune locks whose fd was closed directly via libc ::close.
    auto& locks = dn2cpp_pal_file_locks();
    int savedErrno = errno;
    for (size_t i = 0; i < locks.size(); )
    {
        if (locks[i].fd != (int)fd)
        {
            struct stat otherSt;
            if (::fstat(locks[i].fd, &otherSt) != 0
                || otherSt.st_dev != locks[i].dev
                || otherSt.st_ino != locks[i].ino)
            {
                locks.erase(locks.begin() + static_cast<std::ptrdiff_t>(i));
                continue;
            }
        }
        i++;
    }
    errno = savedErrno;

    bool wantExclusive = (baseOp == LOCK_EX);
    for (const auto& entry : locks)
    {
        if (entry.fd == (int)fd)
            continue;
        if (entry.dev == st.st_dev && entry.ino == st.st_ino)
        {
            if (wantExclusive || entry.exclusive)
            {
                errno = EWOULDBLOCK;
                return -1;
            }
        }
    }

    for (auto& entry : locks)
    {
        if (entry.fd == (int)fd)
        {
            entry.dev = st.st_dev;
            entry.ino = st.st_ino;
            entry.exclusive = wantExclusive;
            return 0;
        }
    }
    locks.push_back(Dn2CppPalFileLock{ (int)fd, st.st_dev, st.st_ino, wantExclusive });
    return 0;
}

// Report locking support so SafeFileHandle.Open takes SystemNative_FLock above
// (and defers O_TRUNC until the exclusive lock succeeds).
uint32_t SystemNative_FileSystemSupportsLocking(intptr_t fd, int32_t lockOperation, int32_t accessWrite)
{
    (void)fd;
    (void)lockOperation;
    (void)accessWrite;
    return 1;
}

// Advisory readahead hint; the managed caller only debug-asserts success. Returns
// the error number directly (posix_fadvise convention).
int32_t SystemNative_PosixFAdvise(intptr_t fd, int64_t offset, int64_t length, int32_t advice)
{
    int r;
    while ((r = ::posix_fadvise((int)fd, (off_t)offset, (off_t)length, advice)) == EINTR)
    {
    }
    return r;
}

// Preallocation for FileStream(preallocationSize:). **It reserves BLOCKS and must
// not change the file's LENGTH** — an arm that extends the size makes the file read
// back as zeros nobody wrote, which every length-driven reader then sees.
//
// MEMFS has no size-preserving primitive: posix_fallocate is specified to grow the
// file to offset+len, and Emscripten has no fallocate(FALLOC_FL_KEEP_SIZE). So do
// nothing and report success, like the POSIX twin's fallback arm — a hint that is
// not honored is a hint; a hint that corrupts the length is a bug. The managed
// caller only surfaces ENOSPC/EFBIG and ignores any other outcome.
int32_t SystemNative_FAllocate(intptr_t fd, int64_t offset, int64_t length)
{
    (void)fd;
    (void)offset;
    (void)length;
    return 0;
}

// Managed Interop.Sys.FileStatus, sequential layout (120 bytes on .NET 11.0.0).
// Mode is the raw st_mode — the managed FileTypes constants match POSIX octal values.
struct Dn2CppPalFileStatus
{
    int32_t Flags; // 1 = HasBirthTime
    int32_t Mode;
    uint32_t Uid;
    uint32_t Gid;
    int64_t Size;
    int64_t ATime;
    int64_t ATimeNsec;
    int64_t MTime;
    int64_t MTimeNsec;
    int64_t CTime;
    int64_t CTimeNsec;
    int64_t BirthTime;
    int64_t BirthTimeNsec;
    int64_t Dev;
    int64_t RDev;
    int64_t Ino;
    uint32_t UserFlags; // 0x8000 = hidden; MEMFS has no such attribute
    int32_t HardLinkCount;
};
static_assert(offsetof(Dn2CppPalFileStatus, HardLinkCount) == 116, "HardLinkCount at 116");
static_assert(sizeof(Dn2CppPalFileStatus) == 120, "managed FileStatus is 120 bytes");

static void dn2cpp_pal_fill_status(const struct stat& st, Dn2CppPalFileStatus* out)
{
    out->Mode = (int32_t)st.st_mode;
    out->Uid = st.st_uid;
    out->Gid = st.st_gid;
    out->Size = (int64_t)st.st_size;
    out->Dev = (int64_t)st.st_dev;
    out->RDev = (int64_t)st.st_rdev;
    out->Ino = (int64_t)st.st_ino;
    dn2cpp_pal_normalize_timespec(st.st_atim, &out->ATime, &out->ATimeNsec);
    dn2cpp_pal_normalize_timespec(st.st_mtim, &out->MTime, &out->MTimeNsec);
    dn2cpp_pal_normalize_timespec(st.st_ctim, &out->CTime, &out->CTimeNsec);
    out->BirthTime = 0;
    out->BirthTimeNsec = 0;
    out->Flags = 0; // no birth time
    out->UserFlags = 0;
    out->HardLinkCount = (int32_t)st.st_nlink;

    auto& overlays = dn2cpp_pal_time_overlays();
    for (size_t i = 0; i < overlays.size(); i++)
    {
        auto& ov = overlays[i];
        if (ov.dev != st.st_dev || ov.ino != st.st_ino)
            continue;
        if (ov.hasAtime)
        {
            if (st.st_atim.tv_sec == ov.baseAtime.tv_sec && st.st_atim.tv_nsec == ov.baseAtime.tv_nsec)
            {
                out->ATime = ov.atime.tv_sec;
                out->ATimeNsec = ov.atime.tv_nsec;
            }
            else
            {
                ov.hasAtime = false;
            }
        }
        if (ov.hasMtime)
        {
            if (st.st_mtim.tv_sec == ov.baseMtime.tv_sec && st.st_mtim.tv_nsec == ov.baseMtime.tv_nsec)
            {
                out->MTime = ov.mtime.tv_sec;
                out->MTimeNsec = ov.mtime.tv_nsec;
            }
            else
            {
                ov.hasMtime = false;
            }
        }
        if (!ov.hasAtime && !ov.hasMtime)
            overlays.erase(overlays.begin() + static_cast<std::ptrdiff_t>(i));
        break;
    }
}

int32_t SystemNative_Stat(const char* path, Dn2CppPalFileStatus* output)
{
    struct stat st;
    int r;
    while ((r = ::stat(path, &st)) < 0 && errno == EINTR)
    {
    }
    if (r == 0)
        dn2cpp_pal_fill_status(st, output);
    return r;
}

int32_t SystemNative_FStat(intptr_t fd, Dn2CppPalFileStatus* output)
{
    struct stat st;
    int r;
    while ((r = ::fstat((int)fd, &st)) < 0 && errno == EINTR)
    {
    }
    if (r == 0)
        dn2cpp_pal_fill_status(st, output);
    return r;
}

int32_t SystemNative_Unlink(const char* path)
{
    struct stat targetSt;
    bool hasTargetSt = false;
    std::string targetCanon;
    bool hasTargetCanon = false;
    {
        int savedErrno = errno;
        if (path != nullptr && ::lstat(path, &targetSt) == 0)
            hasTargetSt = true;
        hasTargetCanon = dn2cpp_pal_canonical_entry(path, targetCanon);
        errno = savedErrno;
    }
    int r;
    while ((r = ::unlink(path)) < 0 && errno == EINTR)
    {
    }
    if (r == 0)
    {
        int savedErrno = errno;
        if (hasTargetCanon)
            dn2cpp_pal_changed_canonical(targetCanon);
        auto& fds = dn2cpp_pal_open_fds();
        for (auto& entry : fds)
        {
            // The embedder can reuse a tracked name after moving its inode.
            bool isTarget = hasTargetSt
                ? entry.dev == targetSt.st_dev && entry.ino == targetSt.st_ino
                : hasTargetCanon && entry.absPath == targetCanon;
            if (isTarget)
                entry.unlinked = true;
        }
        errno = savedErrno;
    }
    return r;
}

char* SystemNative_GetCwd(char* buffer, int32_t bufferSize)
{
    return ::getcwd(buffer, (size_t)bufferSize);
}

int32_t SystemNative_LStat(const char* path, Dn2CppPalFileStatus* output)
{
    struct stat st;
    int r;
    while ((r = ::lstat(path, &st)) < 0 && errno == EINTR)
    {
    }
    if (r == 0)
    {
        dn2cpp_pal_fill_status(st, output);
        // Emscripten reports JS UTF-16 code-unit length for symlink st_size; report
        // the real UTF-8 byte length so CoreLib's ReadLink sizing and FileInfo.Length match.
        if (S_ISLNK(st.st_mode))
        {
            int savedErrno = errno;
            std::string target;
            if (dn2cpp_pal_readlink_full(path, target) == 0)
                output->Size = static_cast<int64_t>(target.size());
            errno = savedErrno;
        }
    }
    return r;
}

int32_t SystemNative_Rename(const char* oldPath, const char* newPath)
{
    if (dn2cpp_pal_check_name_max(oldPath) < 0 || dn2cpp_pal_check_name_max(newPath) < 0)
        return -1;
    std::string oldCanon;
    std::string newCanon;
    bool haveEntryPaths;
    struct stat replacedSt;
    bool hasReplaced = false;
    {
        int savedErrno = errno;
        haveEntryPaths = dn2cpp_pal_canonical_entry(oldPath, oldCanon)
            && dn2cpp_pal_canonical_entry(newPath, newCanon);
        if (!haveEntryPaths)
        {
            int pathError = errno;
            struct stat sourceSt;
            if (oldPath == nullptr || ::lstat(oldPath, &sourceSt) != 0)
                return -1;
            if (S_ISDIR(sourceSt.st_mode))
            {
                errno = pathError;
                return -1;
            }
        }
        else if (dn2cpp_pal_is_descendant(newCanon, oldCanon))
        {
            // MEMFS's lexical check misses dot-prefixed descendants and symlinked parents.
            // Reparenting the source below itself would detach the entire directory tree.
            errno = EINVAL;
            return -1;
        }
        if (newPath != nullptr && ::lstat(newPath, &replacedSt) == 0)
            hasReplaced = true;
        errno = savedErrno;
    }
    int32_t r = ::rename(oldPath, newPath);
    if (r == 0)
    {
        int savedErrno = errno;
        auto& fds = dn2cpp_pal_open_fds();
        if (hasReplaced)
        {
            struct stat newSt;
            bool sameInode = (newPath != nullptr && ::lstat(newPath, &newSt) == 0
                && newSt.st_dev == replacedSt.st_dev && newSt.st_ino == replacedSt.st_ino);
            if (!sameInode)
            {
                for (auto& entry : fds)
                {
                    if (entry.dev == replacedSt.st_dev && entry.ino == replacedSt.st_ino)
                        entry.unlinked = true;
                }
            }
        }
        if (haveEntryPaths && oldCanon != newCanon)
        {
            dn2cpp_pal_changed_canonical(oldCanon);
            dn2cpp_pal_changed_canonical(newCanon);
            for (auto& entry : fds)
            {
                if (entry.unlinked)
                    continue;
                if (entry.absPath == oldCanon)
                {
                    entry.absPath = newCanon;
                }
                else if (dn2cpp_pal_is_descendant(entry.absPath, oldCanon))
                {
                    std::string updated = (newCanon == "/")
                        ? entry.absPath.substr(oldCanon.size())
                        : newCanon + entry.absPath.substr(oldCanon.size());
                    entry.absPath = std::move(updated);
                }
            }
        }
        errno = savedErrno;
    }
    return r;
}

// On MEMFS ::link returns -1 with EMLINK, from which CoreLib LinkOrCopyFile falls back to CopyFile.
int32_t SystemNative_Link(const char* source, const char* linkTarget)
{
    if (dn2cpp_pal_check_name_max(linkTarget) < 0)
        return -1;
    int r;
    while ((r = ::link(source, linkTarget)) < 0 && errno == EINTR)
    {
    }
    if (r == 0)
        dn2cpp_pal_changed_path(linkTarget, false);
    return r;
}

int32_t SystemNative_SymLink(const char* target, const char* linkPath)
{
    if (dn2cpp_pal_check_name_max(linkPath) < 0)
        return -1;
    int r;
    while ((r = ::symlink(target, linkPath)) < 0 && errno == EINTR)
    {
    }
    if (r == 0)
        dn2cpp_pal_changed_path(linkPath, false);
    return r;
}

int32_t SystemNative_ReadLink(const char* path, char* buffer, int32_t bufferSize)
{
    if (bufferSize < 0)
    {
        errno = EINVAL;
        return -1;
    }
    if (bufferSize > 0 && buffer == nullptr)
    {
        errno = EFAULT;
        return -1;
    }
    std::string target;
    if (dn2cpp_pal_readlink_full(path, target) < 0)
        return -1;
    size_t copyLen = std::min(target.size(), static_cast<size_t>(bufferSize));
    if (copyLen > 0)
        std::memcpy(buffer, target.data(), copyLen);
    return static_cast<int32_t>(copyLen);
}

int32_t SystemNative_UTimensat(const char* path, Dn2CppPalTimeSpec* times)
{
    struct timespec updatedTimes[2];
    if (times != nullptr)
    {
        if (!dn2cpp_pal_valid_timespec(times[0]) || !dn2cpp_pal_valid_timespec(times[1]))
        {
            errno = EINVAL;
            return -1;
        }
        updatedTimes[0].tv_sec = static_cast<time_t>(times[0].tv_sec);
        updatedTimes[0].tv_nsec = static_cast<long>(times[0].tv_nsec);
        updatedTimes[1].tv_sec = static_cast<time_t>(times[1].tv_sec);
        updatedTimes[1].tv_nsec = static_cast<long>(times[1].tv_nsec);
    }
    int32_t result;
    while ((result = ::utimensat(AT_FDCWD, path,
                                 times == nullptr ? nullptr : updatedTimes,
                                 AT_SYMLINK_NOFOLLOW)) < 0
           && errno == EINTR)
    {
    }
    if (result == 0)
    {
        int savedErrno = errno;
        dn2cpp_pal_changed_path(path, false);
        struct stat st;
        if (path != nullptr && ::lstat(path, &st) == 0)
            dn2cpp_pal_erase_time_overlay(st.st_dev, st.st_ino);
        errno = savedErrno;
    }
    return result;
}

// Emscripten's ::futimens resolves stream.path (cached at open time), so calling it
// after a rename or unlink would touch an unrelated replacement file or fail ENOENT.
// Route handles with a verified path through ::utimensat. Other descriptors
// keep an in-process per-inode timestamp overlay.
int32_t SystemNative_FUTimens(intptr_t fd, Dn2CppPalTimeSpec* times)
{
    struct stat fdSt;
    int r;
    while ((r = ::fstat((int)fd, &fdSt)) < 0 && errno == EINTR)
    {
    }
    if (r < 0)
        return -1;

    struct timespec updatedTimes[2];
    if (times != nullptr)
    {
        if (!dn2cpp_pal_valid_timespec(times[0]) || !dn2cpp_pal_valid_timespec(times[1]))
        {
            errno = EINVAL;
            return -1;
        }
        updatedTimes[0].tv_sec = static_cast<time_t>(times[0].tv_sec);
        updatedTimes[0].tv_nsec = static_cast<long>(times[0].tv_nsec);
        updatedTimes[1].tv_sec = static_cast<time_t>(times[1].tv_sec);
        updatedTimes[1].tv_nsec = static_cast<long>(times[1].tv_nsec);
    }

    std::string path;
    if (dn2cpp_pal_fd_path((int)fd, fdSt, path))
    {
        int32_t res;
        while ((res = ::utimensat(AT_FDCWD, path.c_str(), times == nullptr ? nullptr : updatedTimes,
                                  AT_SYMLINK_NOFOLLOW)) < 0 && errno == EINTR)
        {
        }
        if (res == 0)
        {
            dn2cpp_pal_changed_canonical(path);
            dn2cpp_pal_erase_time_overlay(fdSt.st_dev, fdSt.st_ino);
        }
        return res;
    }

    Dn2CppPalTimeSpec nowSpec = {};
    bool haveNow = false;
    auto getNow = [&]() -> Dn2CppPalTimeSpec {
        if (!haveNow)
        {
            struct timespec rt = {};
            if (::clock_gettime(CLOCK_REALTIME, &rt) == 0)
                dn2cpp_pal_normalize_timespec(rt, &nowSpec.tv_sec, &nowSpec.tv_nsec);
            haveNow = true;
        }
        return nowSpec;
    };

    auto& overlays = dn2cpp_pal_time_overlays();
    Dn2CppPalTimeOverlay* ov = nullptr;
    for (auto& existing : overlays)
    {
        if (existing.dev == fdSt.st_dev && existing.ino == fdSt.st_ino)
        {
            ov = &existing;
            break;
        }
    }
    if (ov == nullptr)
    {
        overlays.push_back(Dn2CppPalTimeOverlay{
            fdSt.st_dev, fdSt.st_ino, false, {}, {}, false, {}, {} });
        ov = &overlays.back();
    }

    if (times == nullptr || times[0].tv_nsec == UTIME_NOW)
    {
        ov->hasAtime = true;
        ov->atime = getNow();
        ov->baseAtime = fdSt.st_atim;
    }
    else if (times[0].tv_nsec != UTIME_OMIT)
    {
        ov->hasAtime = true;
        ov->atime = times[0];
        ov->baseAtime = fdSt.st_atim;
    }

    if (times == nullptr || times[1].tv_nsec == UTIME_NOW)
    {
        ov->hasMtime = true;
        ov->mtime = getNow();
        ov->baseMtime = fdSt.st_mtim;
    }
    else if (times[1].tv_nsec != UTIME_OMIT)
    {
        ov->hasMtime = true;
        ov->mtime = times[1];
        ov->baseMtime = fdSt.st_mtim;
    }

    if (!ov->hasAtime && !ov->hasMtime)
        dn2cpp_pal_erase_time_overlay(fdSt.st_dev, fdSt.st_ino);

    return 0;
}

// Emscripten provides neither sendfile nor fcopyfile, and runtime targets enforce
// -Werror=frame-larger-than=4096 (DN2CPP_MAX_STACK_FRAME). Prefer a 64 KiB heap
// buffer and fall back to a small stack buffer if malloc fails so the copy never throws.
int32_t SystemNative_CopyFile(intptr_t sourceFd, intptr_t destinationFd, int64_t sourceLength)
{
    int inFd = (int)sourceFd;
    int outFd = (int)destinationFd;
    (void)sourceLength;

    struct stat inSt;
    struct stat outSt;
    int r;
    while ((r = ::fstat(inFd, &inSt)) < 0 && errno == EINTR)
    {
    }
    if (r != 0)
        return -1;
    while ((r = ::fstat(outFd, &outSt)) < 0 && errno == EINTR)
    {
    }
    if (r != 0)
        return -1;
    if (inSt.st_dev == outSt.st_dev && inSt.st_ino == outSt.st_ino)
    {
        errno = EINVAL;
        return -1;
    }

    constexpr size_t kHeapBufSize = 65536;
    uint8_t stackBuf[1024];
    uint8_t* heapBuf = static_cast<uint8_t*>(std::malloc(kHeapBufSize));
    uint8_t* buf = heapBuf != nullptr ? heapBuf : stackBuf;
    size_t bufSize = heapBuf != nullptr ? kHeapBufSize : sizeof(stackBuf);

    for (;;)
    {
        ssize_t n;
        while ((n = ::read(inFd, buf, bufSize)) < 0 && errno == EINTR)
        {
        }
        if (n < 0)
        {
            int saved = errno;
            std::free(heapBuf);
            errno = saved;
            return -1;
        }
        if (n == 0)
            break;

        size_t off = 0;
        while (off < (size_t)n)
        {
            ssize_t written;
            while ((written = ::write(outFd, buf + off, (size_t)n - off)) < 0 && errno == EINTR)
            {
            }
            if (written <= 0)
            {
                int saved = written == 0 ? EIO : errno;
                std::free(heapBuf);
                errno = saved;
                return -1;
            }
            dn2cpp_pal_changed_fd(outFd);
            off += (size_t)written;
        }
    }
    std::free(heapBuf);

    Dn2CppPalFileStatus srcStatus = {};
    dn2cpp_pal_fill_status(inSt, &srcStatus);
    Dn2CppPalTimeSpec copyTimes[2];
    copyTimes[0].tv_sec = srcStatus.ATime;
    copyTimes[0].tv_nsec = srcStatus.ATimeNsec;
    copyTimes[1].tv_sec = srcStatus.MTime;
    copyTimes[1].tv_nsec = srcStatus.MTimeNsec;
    if (SystemNative_FUTimens(destinationFd, copyTimes) != 0)
        return -1;

    while ((r = ::fchmod(outFd, inSt.st_mode & 0777)) < 0 && errno == EINTR)
    {
    }
    if (r != 0)
        return -1;

    return 0;
}

// ======================= directories / metadata ============================

// Managed Interop.Sys.DirectoryEntry (LayoutKind.Sequential). Asserted against
// sizeof(void*) so the layout holds on ILP32 wasm32 (12 bytes) as well as LP64.
struct Dn2CppPalDirectoryEntry
{
    const char* Name;
    int32_t NameLength;
    int32_t InodeType;
};
static_assert(offsetof(Dn2CppPalDirectoryEntry, NameLength) == sizeof(void*), "NameLength after Name");
static_assert(offsetof(Dn2CppPalDirectoryEntry, InodeType) == sizeof(void*) + 4, "InodeType after NameLength");
static_assert(sizeof(Dn2CppPalDirectoryEntry) == sizeof(void*) + 8, "DirectoryEntry has no tail padding");

DIR* SystemNative_OpenDir(const char* path)
{
    if (dn2cpp_pal_check_name_max(path) < 0)
        return nullptr;
    DIR* raw;
    while ((raw = ::opendir(path)) == nullptr && errno == EINTR)
    {
    }
    if (raw == nullptr)
        return nullptr;
    auto* wd = new (std::nothrow) Dn2CppWasmDir();
    if (wd == nullptr)
    {
        ::closedir(raw);
        errno = ENOMEM;
        return nullptr;
    }
    for (;;)
    {
        errno = 0;
        struct dirent* entry = ::readdir(raw);
        if (entry == nullptr)
        {
            wd->readErr = errno;
            break;
        }
        wd->entries.push_back(Dn2CppWasmDirEntry{ entry->d_name, (int32_t)entry->d_type });
    }
    ::closedir(raw);
    return reinterpret_cast<DIR*>(wd);
}

int32_t SystemNative_ReadDir(DIR* dir, Dn2CppPalDirectoryEntry* outputEntry)
{
    if (dir == nullptr)
    {
        std::memset(outputEntry, 0, sizeof(*outputEntry));
        return EBADF;
    }
    auto* wd = reinterpret_cast<Dn2CppWasmDir*>(dir);
    if (wd->index < wd->entries.size())
    {
        const auto& e = wd->entries[wd->index++];
        outputEntry->Name = e.name.c_str();
        outputEntry->NameLength = -1; // Emscripten musl has no d_namlen; managed side scans to NUL
        outputEntry->InodeType = e.inodeType;
        return 0;
    }
    std::memset(outputEntry, 0, sizeof(*outputEntry));
    return wd->readErr != 0 ? wd->readErr : -1;
}

int32_t SystemNative_CloseDir(DIR* dir)
{
    if (dir == nullptr)
    {
        errno = EBADF;
        return -1;
    }
    delete reinterpret_cast<Dn2CppWasmDir*>(dir);
    return 0;
}

int32_t SystemNative_MkDir(const char* path, int32_t mode)
{
    if (dn2cpp_pal_check_name_max(path) < 0)
        return -1;
    int32_t result;
    while ((result = ::mkdir(path, (mode_t)mode)) < 0 && errno == EINTR)
    {
    }
    if (result == 0)
        dn2cpp_pal_changed_path(path, false);
    return result;
}

int32_t SystemNative_RmDir(const char* path)
{
    int32_t result;
    while ((result = ::rmdir(path)) < 0 && errno == EINTR)
    {
    }
    if (result == 0)
        dn2cpp_pal_changed_path(path, false);
    return result;
}

char* SystemNative_MkdTemp(char* pathTemplate)
{
    if (dn2cpp_pal_check_name_max(pathTemplate) < 0)
        return nullptr;
    char* directory = ::mkdtemp(pathTemplate);
    if (directory != nullptr)
        dn2cpp_pal_changed_path(directory, false);
    return directory;
}

int32_t SystemNative_ChMod(const char* path, int32_t mode)
{
    int32_t result;
    while ((result = ::chmod(path, (mode_t)mode)) < 0 && errno == EINTR)
    {
    }
    if (result == 0)
        dn2cpp_pal_changed_path(path, true);
    return result;
}

int32_t SystemNative_FChMod(intptr_t fd, int32_t mode)
{
    int32_t result;
    while ((result = ::fchmod((int)fd, (mode_t)mode)) < 0 && errno == EINTR)
    {
    }
    if (result == 0)
        dn2cpp_pal_changed_fd((int)fd);
    return result;
}

int32_t SystemNative_CanGetHiddenFlag(void)
{
    return 0;
}

int32_t SystemNative_LChflagsCanSetHiddenFlag(void)
{
    return 0;
}

int32_t SystemNative_LChflags(const char* path, uint32_t flags)
{
    (void)path;
    (void)flags;
    errno = ENOTSUP;
    return -1;
}

int32_t SystemNative_FChflags(intptr_t fd, uint32_t flags)
{
    (void)fd;
    (void)flags;
    errno = ENOTSUP;
    return -1;
}

uint32_t SystemNative_GetEUid(void)
{
    return ::geteuid();
}

uint32_t SystemNative_GetEGid(void)
{
    return ::getegid();
}

int32_t SystemNative_GetGroups(int32_t ngroups, uint32_t* groups)
{
    if (ngroups < 0)
    {
        errno = EINVAL;
        return -1;
    }
    if (ngroups == 0)
    {
        int32_t r = ::getgroups(0, nullptr);
        if (r >= 0)
            return r;
        // Emscripten's __syscall_getgroups32 rejects count < 1 with EINVAL while
        // returning 1 for count >= 1; probe with a 1-element buffer to answer accurately.
        if (errno == EINVAL)
        {
            gid_t single = 0;
            r = ::getgroups(1, &single);
            return r >= 0 ? r : 0;
        }
        if (errno == ENOSYS)
            return 0;
        return r;
    }
    if (groups == nullptr)
    {
        errno = EFAULT;
        return -1;
    }
    int32_t r = ::getgroups(ngroups, reinterpret_cast<gid_t*>(groups));
    if (r < 0 && errno == ENOSYS)
        return 0;
    return r;
}

// ======================= vectored I/O / region locking =====================

// Layout-compatible with Interop.Sys.IOVector and struct iovec.
struct Dn2CppIOVector
{
    uint8_t* base;
    uintptr_t count;
};
static_assert(sizeof(Dn2CppIOVector) == sizeof(struct iovec)
                  && offsetof(Dn2CppIOVector, base) == offsetof(struct iovec, iov_base)
                  && offsetof(Dn2CppIOVector, count) == offsetof(struct iovec, iov_len),
              "Interop.Sys.IOVector must match struct iovec");

// Cap vector count at IOV_MAX and total byte length at INT32_MAX (SSIZE_MAX on wasm32)
// so readv/writev cannot overflow ssize_t into a negative return value.
static int dn2cpp_pal_allowed_vector_count(const Dn2CppIOVector* vs, int32_t vectorCount)
{
#if defined(IOV_MAX)
    const int iovMax = IOV_MAX;
#else
    const int iovMax = 16;
#endif
    int allowed = vectorCount < iovMax ? static_cast<int>(vectorCount) : iovMax;
    uint64_t total = 0;
    for (int i = 0; i < allowed; i++)
    {
        uint64_t next = total + static_cast<uint64_t>(vs[i].count);
        if (next > static_cast<uint64_t>(INT32_MAX))
            return i;
        total = next;
    }
    return allowed;
}

int64_t SystemNative_PReadV(intptr_t fd, void* vectors, int32_t vectorCount, int64_t fileOffset)
{
    if (vectorCount < 0)
    {
        errno = EINVAL;
        return -1;
    }
    auto* vs = static_cast<Dn2CppIOVector*>(vectors);
    int64_t total = 0;
    for (int32_t i = 0; i < vectorCount; i++)
    {
        size_t chunk = vs[i].count > static_cast<uintptr_t>(INT32_MAX)
            ? static_cast<size_t>(INT32_MAX)
            : static_cast<size_t>(vs[i].count);
        ssize_t n;
        while ((n = ::pread((int)fd, vs[i].base, chunk,
                            (off_t)(fileOffset + total))) < 0
               && errno == EINTR)
        {
        }
        if (n < 0)
            return total > 0 ? total : (int64_t)n;
        total += (int64_t)n;
        if ((uintptr_t)n != vs[i].count)
            break;
    }
    return total;
}

int64_t SystemNative_PWriteV(intptr_t fd, void* vectors, int32_t vectorCount, int64_t fileOffset)
{
    if (vectorCount < 0)
    {
        errno = EINVAL;
        return -1;
    }
    auto* vs = static_cast<Dn2CppIOVector*>(vectors);
    int64_t total = 0;
    for (int32_t i = 0; i < vectorCount; i++)
    {
        size_t chunk = vs[i].count > static_cast<uintptr_t>(INT32_MAX)
            ? static_cast<size_t>(INT32_MAX)
            : static_cast<size_t>(vs[i].count);
        ssize_t n;
        while ((n = ::pwrite((int)fd, vs[i].base, chunk,
                             (off_t)(fileOffset + total))) < 0
               && errno == EINTR)
        {
        }
        if (n < 0)
        {
            if (total > 0)
            {
                dn2cpp_pal_file_written((int)fd);
                return total;
            }
            return (int64_t)n;
        }
        total += (int64_t)n;
        if ((uintptr_t)n != vs[i].count)
            break;
    }
    if (total > 0)
        dn2cpp_pal_file_written((int)fd);
    return total;
}

int64_t SystemNative_ReadV(intptr_t fd, void* vectors, int32_t vectorCount)
{
    if (vectorCount < 0)
    {
        errno = EINVAL;
        return -1;
    }
    if (vectorCount == 0)
        return 0;
    auto* vs = static_cast<Dn2CppIOVector*>(vectors);
    int allowed = dn2cpp_pal_allowed_vector_count(vs, vectorCount);
    ssize_t n;
    if (allowed == 0)
    {
        struct iovec single = { vs[0].base, static_cast<size_t>(INT32_MAX) };
        while ((n = ::readv((int)fd, &single, 1)) < 0 && errno == EINTR)
        {
        }
        return (int64_t)n;
    }
    while ((n = ::readv((int)fd, static_cast<struct iovec*>(vectors), allowed)) < 0
           && errno == EINTR)
    {
    }
    return (int64_t)n;
}

int64_t SystemNative_WriteV(intptr_t fd, void* vectors, int32_t vectorCount)
{
    if (vectorCount < 0)
    {
        errno = EINVAL;
        return -1;
    }
    if (vectorCount == 0)
        return 0;
    auto* vs = static_cast<Dn2CppIOVector*>(vectors);
    int allowed = dn2cpp_pal_allowed_vector_count(vs, vectorCount);
    ssize_t n;
    if (allowed == 0)
    {
        struct iovec single = { vs[0].base, static_cast<size_t>(INT32_MAX) };
        while ((n = ::writev((int)fd, &single, 1)) < 0 && errno == EINTR)
        {
        }
        if (n > 0)
            dn2cpp_pal_file_written((int)fd);
        return (int64_t)n;
    }
    while ((n = ::writev((int)fd, static_cast<struct iovec*>(vectors), allowed)) < 0
           && errno == EINTR)
    {
    }
    if (n > 0)
        dn2cpp_pal_file_written((int)fd);
    return (int64_t)n;
}

// PAL LockType (0 = F_RDLCK, 1 = F_WRLCK, 2 = F_UNLCK) -> host fcntl(F_SETLK).
// Reached by Linux-CoreLib builds; macOS-CoreLib throws PlatformNotSupportedException
// in managed code before calling here.
int32_t SystemNative_LockFileRegion(intptr_t fd, int64_t offset, int64_t length, int16_t lockType)
{
    if (offset < 0 || length < 0)
    {
        errno = EINVAL;
        return -1;
    }
    struct flock lockArgs = {};
    switch (lockType)
    {
        case 0: lockArgs.l_type = F_RDLCK; break;
        case 1: lockArgs.l_type = F_WRLCK; break;
        case 2: lockArgs.l_type = F_UNLCK; break;
        default:
            errno = EINVAL;
            return -1;
    }
    lockArgs.l_whence = SEEK_SET;
    lockArgs.l_start = (off_t)offset;
    lockArgs.l_len = (off_t)length;
    int32_t result;
    while ((result = ::fcntl((int)fd, F_SETLK, &lockArgs)) < 0 && errno == EINTR)
    {
    }
    return result;
}

// ======================= access / user / special folders ===================

int32_t SystemNative_Access(const char* path, int32_t mode)
{
    static_assert(F_OK == 0, "PAL F_OK must equal the host value");
    static_assert(X_OK == 1, "PAL X_OK must equal the host value");
    static_assert(W_OK == 2, "PAL W_OK must equal the host value");
    static_assert(R_OK == 4, "PAL R_OK must equal the host value");
    return ::access(path, mode);
}

// Managed Interop.Sys.Passwd (LayoutKind.Sequential). Asserted against sizeof(void*)
// so the layout holds on ILP32 wasm32 (28 bytes) as well as LP64 (48 bytes).
struct Dn2CppPalPasswd
{
    const char* Name;
    const char* Password;
    uint32_t UserId;
    uint32_t GroupId;
    const char* UserInfo;
    const char* HomeDirectory;
    const char* Shell;
};
static_assert(offsetof(Dn2CppPalPasswd, Name) == 0, "Name first");
static_assert(offsetof(Dn2CppPalPasswd, Password) == sizeof(void*), "Password after Name");
static_assert(offsetof(Dn2CppPalPasswd, UserId) == 2 * sizeof(void*), "UserId after Password");
static_assert(offsetof(Dn2CppPalPasswd, GroupId) == 2 * sizeof(void*) + 4, "GroupId packs beside UserId");
static_assert(offsetof(Dn2CppPalPasswd, UserInfo) == 2 * sizeof(void*) + 8, "UserInfo after the two uints");
static_assert(offsetof(Dn2CppPalPasswd, HomeDirectory) == 3 * sizeof(void*) + 8, "HomeDirectory after UserInfo");
static_assert(offsetof(Dn2CppPalPasswd, Shell) == 4 * sizeof(void*) + 8, "Shell last");
static_assert(sizeof(Dn2CppPalPasswd) == 5 * sizeof(void*) + 8, "no tail padding");

static int32_t dn2cpp_pal_convert_passwd(
    int error, const struct passwd* nativePwd, const struct passwd* result, Dn2CppPalPasswd* pwd)
{
    if (error != 0)
    {
        std::memset(pwd, 0, sizeof(*pwd));
        return error;
    }
    if (result == nullptr)
    {
        std::memset(pwd, 0, sizeof(*pwd));
        return -1;
    }
    pwd->Name = nativePwd->pw_name;
    pwd->Password = nativePwd->pw_passwd;
    pwd->UserId = (uint32_t)nativePwd->pw_uid;
    pwd->GroupId = (uint32_t)nativePwd->pw_gid;
    pwd->UserInfo = nativePwd->pw_gecos;
    pwd->HomeDirectory = nativePwd->pw_dir;
    pwd->Shell = nativePwd->pw_shell;
    return 0;
}

int32_t SystemNative_GetPwUidR(uint32_t uid, Dn2CppPalPasswd* pwd, char* buf, int32_t buflen)
{
    if (pwd == nullptr || buf == nullptr || buflen < 0)
        return EINVAL;

    struct passwd nativePwd;
    struct passwd* result = nullptr;
    int error;
    while ((error = ::getpwuid_r((uid_t)uid, &nativePwd, buf, (size_t)buflen, &result)) == EINTR)
    {
    }
    return dn2cpp_pal_convert_passwd(error, &nativePwd, result, pwd);
}

// macOS CoreLib soft-miss for Environment.GetSpecialFolder.
const char* SystemNative_SearchPath(int32_t folderId)
{
    (void)folderId;
    return nullptr;
}

// Emscripten MEMFS is rooted at "/"; report that single mount point so
// Directory.GetLogicalDrives() links and resolves without an undefined import.
int32_t SystemNative_GetAllMountPoints(void (*onFound)(void*, const char*), void* context)
{
    if (onFound != nullptr)
        onFound(context, "/");
    return 0;
}

// ======================= Darwin libc fallbacks =============================
// Reached when a Web build is transpiled on macOS against the OSX CoreLib.
// Returning ENOTSUP routes FileSystem.TryCloneFile to SystemNative_CopyFile
// and FileStatus.SetCreationTime to UTimensat / FUTimens.

int32_t clonefile(const char* src, const char* dst, int32_t flags)
{
    (void)src;
    (void)dst;
    (void)flags;
    errno = ENOTSUP;
    return -1;
}

struct Dn2CppLibcAttrList
{
    int32_t bitmapCount;
    int32_t reserved;
    uint32_t commonAttr;
    uint32_t volAttr;
    uint32_t dirAttr;
    uint32_t fileAttr;
    uint32_t forkAttr;
};

int32_t dn2cpp_setattrlist(
    const char* path, Dn2CppLibcAttrList* attrList, void* attrBuf,
    intptr_t attrBufSize, unsigned long options)
{
    (void)path;
    (void)attrList;
    (void)attrBuf;
    (void)attrBufSize;
    (void)options;
    errno = ENOTSUP;
    return -1;
}

int32_t dn2cpp_fsetattrlist(
    int32_t fd, Dn2CppLibcAttrList* attrList, void* attrBuf,
    intptr_t attrBufSize, unsigned long options)
{
    (void)fd;
    (void)attrList;
    (void)attrBuf;
    (void)attrBufSize;
    (void)options;
    errno = ENOTSUP;
    return -1;
}

} // extern "C"
