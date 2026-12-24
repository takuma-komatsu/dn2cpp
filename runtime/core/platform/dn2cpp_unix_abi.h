#pragma once

#include <cerrno>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <pwd.h>
#include <sys/types.h>
#include <sys/uio.h>

// Managed Interop.Sys layouts use the target pointer width, including wasm32.
#if !defined(__EMSCRIPTEN__)
static_assert(sizeof(void*) == 8, "The native Unix PAL requires 64-bit pointers");
#endif

struct Dn2CppIOVector
{
    uint8_t* base;
    uintptr_t count;
};
static_assert(sizeof(Dn2CppIOVector) == sizeof(struct iovec)
                  && offsetof(Dn2CppIOVector, base) == offsetof(struct iovec, iov_base)
                  && offsetof(Dn2CppIOVector, count) == offsetof(struct iovec, iov_len),
              "Interop.Sys.IOVector must match struct iovec");

struct Dn2CppPalDirectoryEntry
{
    const char* Name;
    int32_t NameLength;
    int32_t InodeType;
};
static_assert(offsetof(Dn2CppPalDirectoryEntry, NameLength) == sizeof(void*), "NameLength after Name");
static_assert(offsetof(Dn2CppPalDirectoryEntry, InodeType) == sizeof(void*) + 4, "InodeType after NameLength");
static_assert(sizeof(Dn2CppPalDirectoryEntry) == sizeof(void*) + 8, "DirectoryEntry has no tail padding");

// Both fields are managed Int64 even when the native long is narrower.
struct Dn2CppPalTimeSpec
{
    int64_t tv_sec;
    int64_t tv_nsec;
};
static_assert(sizeof(Dn2CppPalTimeSpec) == 16, "managed TimeSpec is 16 bytes");
static_assert(offsetof(Dn2CppPalTimeSpec, tv_nsec) == 8, "TvNsec at 8");

// Interop.libc.AttrList widens Darwin's two leading shorts to int32 fields.
// The Darwin bridge repacks them before passing the list to libc.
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

// The managed out parameter must be initialized even on lookup failure.
static inline int32_t dn2cpp_pal_convert_passwd(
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

// libc writes directly into the caller's buffer. The returned strings point
// into that buffer, so a temporary copy would leave dangling or stale pointers.
// The managed caller grows the buffer on ERANGE and treats -1 as missing.
static inline int32_t dn2cpp_pal_getpwuid_r(uint32_t uid, Dn2CppPalPasswd* pwd, char* buf, int32_t buflen)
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
