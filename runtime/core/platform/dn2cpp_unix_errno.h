#pragma once

#include <cerrno>
#include <cstdint>

// Interop.ErrorInfo keeps the raw errno alongside the PAL code for unknown values.
// The maps are asymmetric. EPFNOSUPPORT, for example, has no reverse entry.
constexpr int32_t DN2CPP_PAL_ENONSTANDARD = 0x1FFFF;

static inline int32_t dn2cpp_pal_error_from_platform(int32_t platformErrno)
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

static inline int32_t dn2cpp_pal_error_to_platform(int32_t palError)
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
