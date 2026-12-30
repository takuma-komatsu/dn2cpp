#include "dn2cpp_metadata_native.h"
// dn2cpp_system_datetime.cpp — System.DateTime / TimeSpan / DateTimeOffset /
// DateOnly / TimeOnly intrinsics: tick-based (1 tick = 100ns) construction,
// arithmetic, wall-clock reads, host-local time-zone conversion (DST included),
// and InvariantCulture formatting/parsing, emitted in place of the BCL IL.
#include "dn2cpp_core.h"
#include "platform/dn2cpp_pal.h" // localtime_r / mktime via the PAL seam
#if defined(_WIN32)
#include "platform/windows/dn2cpp_windows_timezone.h"
#endif

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <cstdlib>
#include <ctime>   // std::tm / std::time_t (broken-down time types)
#include <chrono>
#include <mutex>
#include <unordered_map>
#include <string>
#include <string_view>
#include <type_traits> // make_unsigned, for the width-templated flags formatter

// ===== System.TimeSpan / System.DateTime =====
// Tick scale (1 tick = 100ns). DateTime ticks are 0..MAX (year 0001..9999).
static const int64_t DN2CPP_TPUS = 10LL;             // ticks per microsecond
static const int64_t DN2CPP_TPMS = 10000LL;          // ticks per millisecond
static const int64_t DN2CPP_TPS  = 10000000LL;       // ticks per second
static const int64_t DN2CPP_TPM  = 600000000LL;      // ticks per minute
static const int64_t DN2CPP_TPH  = 36000000000LL;    // ticks per hour
static const int64_t DN2CPP_TPD  = 864000000000LL;   // ticks per day

// Cumulative days at the start of each month (index 1..12; [0]=0, [12]=365/366).
static const int s_daysToMonth365[13] = { 0,31,59,90,120,151,181,212,243,273,304,334,365 };
static const int s_daysToMonth366[13] = { 0,31,60,91,121,152,182,213,244,274,305,335,366 };

static bool dn2cpp_dt_isleap(int y) { return (y % 4 == 0 && y % 100 != 0) || (y % 400 == 0); }

// Days in a month of a year every caller has range-checked. The cumulative tables
// are 13 entries, so the month bound is what keeps `days[mo]` inside them.
static int dn2cpp_dt_days_in_month_checked(int y, int mo)
{
    if (mo < 1 || mo > 12)
        dn2cpp_throw_sr0(&dn2cpp_argument_out_of_range_exception_type, DN2CPP_SR_BAD_YEAR_MONTH_DAY);
    const int* days = dn2cpp_dt_isleap(y) ? s_daysToMonth366 : s_daysToMonth365;
    return days[mo] - days[mo - 1];
}

// Proleptic-Gregorian year/month/day -> ticks at midnight (matches .NET DateToTicks):
// any component out of range is the one ArgumentOutOfRangeException .NET raises for
// the whole date, naming no parameter.
static int64_t dn2cpp_dt_date_to_ticks(int y, int mo, int d)
{
    if (y < 1 || y > 9999 || mo < 1 || mo > 12 || d < 1 || d > dn2cpp_dt_days_in_month_checked(y, mo))
        dn2cpp_throw_sr0(&dn2cpp_argument_out_of_range_exception_type, DN2CPP_SR_BAD_YEAR_MONTH_DAY);
    const int* days = dn2cpp_dt_isleap(y) ? s_daysToMonth366 : s_daysToMonth365;
    int yy = y - 1;
    int64_t n = (int64_t)yy * 365 + yy / 4 - yy / 100 + yy / 400 + days[mo - 1] + (d - 1);
    return n * DN2CPP_TPD;
}
// The caller has validated the clock fields or obtained them from a trusted clock.
static int64_t dn2cpp_dt_time_to_ticks(int h, int mi, int s, int ms)
{
    return ((int64_t)h * 3600 + (int64_t)mi * 60 + s) * DN2CPP_TPS + (int64_t)ms * DN2CPP_TPMS;
}
static void dn2cpp_dt_check_subsecond(int32_t value, const char* paramName)
{
    if (value < 0 || value > 999)
    {
        Dn2CppString* range[2] = { dn2cpp_format_int(0, 4, nullptr), dn2cpp_format_int(999, 4, nullptr) };
        dn2cpp_throw_argument_sr(&dn2cpp_argument_out_of_range_exception_type, DN2CPP_SR_RANGE,
            paramName, range, 2);
    }
}
void dn2cpp_datetime_check_millisecond(int32_t ms)
{ dn2cpp_dt_check_subsecond(ms, "millisecond"); }
// A time OF DAY: the components of `new DateTime(y, mo, d, h, mi, s[, ms])` and
// `new TimeOnly(...)`, which real .NET bounds to a real wall-clock reading.
static int64_t dn2cpp_dt_time_of_day_to_ticks(int h, int mi, int s, int ms)
{
    // .NET rejects the clock fields first and names only the millisecond.
    if (h < 0 || h > 23 || mi < 0 || mi > 59 || s < 0 || s > 59)
        dn2cpp_throw_sr0(&dn2cpp_argument_out_of_range_exception_type, DN2CPP_SR_BAD_HOUR_MINUTE_SECOND);
    dn2cpp_datetime_check_millisecond(ms);
    return dn2cpp_dt_time_to_ticks(h, mi, s, ms);
}

// ticks -> year/month/day/day-of-year (matches .NET GetDatePart). Any of the out
// pointers may be null. DateTime ticks are non-negative, so `n` fits an int.
static void dn2cpp_dt_datepart(int64_t ticks, int* py, int* pmo, int* pd, int* pdoy)
{
    int n = (int)(ticks / DN2CPP_TPD);
    int y400 = n / 146097; n -= y400 * 146097;
    int y100 = n / 36524; if (y100 == 4) y100 = 3; n -= y100 * 36524;
    int y4 = n / 1461; n -= y4 * 1461;
    int y1 = n / 365; if (y1 == 4) y1 = 3; n -= y1 * 365;
    if (py) *py = y400 * 400 + y100 * 100 + y4 * 4 + y1 + 1;
    if (pdoy) *pdoy = n + 1;
    bool leap = (y1 == 3) && (y4 != 24 || y100 == 3);
    const int* days = leap ? s_daysToMonth366 : s_daysToMonth365;
    int m = (n >> 5) + 1;
    while (n >= days[m]) m++;
    if (pmo) *pmo = m;
    if (pd) *pd = n - days[m - 1] + 1;
}

// ---- TimeSpan ----
Dn2CppTimeSpan dn2cpp_timespan_from_ticks(int64_t ticks) { return Dn2CppTimeSpan{ ticks }; }
Dn2CppTimeSpan dn2cpp_timespan_from_integer(int64_t value, int64_t ticksPerUnit)
{
    int64_t ticks;
    if (__builtin_mul_overflow(value, ticksPerUnit, &ticks))
        dn2cpp_throw_sr0(&dn2cpp_argument_out_of_range_exception_type, DN2CPP_SR_TIMESPAN_TOO_LONG);
    return Dn2CppTimeSpan{ ticks };
}
Dn2CppTimeSpan dn2cpp_timespan_from_hms(int32_t h, int32_t m, int32_t s)
{ return dn2cpp_timespan_from_integer(h * 3600LL + m * 60LL + s, DN2CPP_TPS); }
Dn2CppTimeSpan dn2cpp_timespan_from_dhms(int32_t d, int32_t h, int32_t m, int32_t s)
{ return dn2cpp_timespan_from_dhmsms(d, h, m, s, 0); }
Dn2CppTimeSpan dn2cpp_timespan_from_dhmsms(int32_t d, int32_t h, int32_t m, int32_t s, int32_t ms, int32_t us)
{
    // The constructor checks the result of an unchecked Int64 microsecond sum.
    int64_t seconds = ((d * 24LL + h) * 60 + m) * 60 + s;
    uint64_t total = static_cast<uint64_t>(seconds) * 1000000 + static_cast<uint64_t>(ms * 1000LL + us);
    return dn2cpp_timespan_from_integer(static_cast<int64_t>(total), DN2CPP_TPUS);
}
Dn2CppTimeSpan dn2cpp_timespan_from_parts(int32_t d, int32_t h, int64_t m, int64_t s, int64_t ms, int64_t us)
{
    // The factories sum in Int128. Split at whole minutes so even extreme
    // components can cancel before scaling. The residue is under three minutes,
    // too small to bring an Int64 microsecond overflow into the tick range.
    constexpr int64_t usPerMinute = DN2CPP_TPM / DN2CPP_TPUS;
    int64_t minutes = d * 1440LL + h * 60LL + s / 60 + ms / 60000 + us / usPerMinute;
    int64_t remainder = s % 60 * 1000000 + ms % 60000 * 1000 + us % usPerMinute;
    int64_t total;
    if (__builtin_add_overflow(minutes, m, &minutes)
        || __builtin_mul_overflow(minutes, usPerMinute, &total)
        || __builtin_add_overflow(total, remainder, &total))
        dn2cpp_throw_sr0(&dn2cpp_argument_out_of_range_exception_type, DN2CPP_SR_TIMESPAN_TOO_LONG);
    return dn2cpp_timespan_from_integer(total, DN2CPP_TPUS);
}
static Dn2CppTimeSpan dn2cpp_timespan_double_ticks(double ticks)
{
    // Int64.MaxValue rounds to 2^63 as a double. Map that endpoint back
    // explicitly before converting the remaining in-range values.
    constexpr double limit = 0x1p63;
    if (!(ticks >= -limit && ticks <= limit))
        dn2cpp_throw_sr0(&dn2cpp_overflow_exception_type, DN2CPP_SR_TIMESPAN_TOO_LONG);
    return Dn2CppTimeSpan{ ticks == limit ? INT64_MAX : static_cast<int64_t>(ticks) };
}
Dn2CppTimeSpan dn2cpp_timespan_from_unit(double value, int64_t ticksPerUnit)
{
    if (std::isnan(value))
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_CANNOT_BE_NAN);
    return dn2cpp_timespan_double_ticks(value * static_cast<double>(ticksPerUnit));
}
Dn2CppTimeSpan dn2cpp_timespan_add(Dn2CppTimeSpan a, Dn2CppTimeSpan b)
{
    int64_t ticks;
    if (__builtin_add_overflow(a.ticks, b.ticks, &ticks))
        dn2cpp_throw_sr0(&dn2cpp_overflow_exception_type, DN2CPP_SR_TIMESPAN_TOO_LONG);
    return Dn2CppTimeSpan{ ticks };
}
Dn2CppTimeSpan dn2cpp_timespan_sub(Dn2CppTimeSpan a, Dn2CppTimeSpan b)
{
    int64_t ticks;
    if (__builtin_sub_overflow(a.ticks, b.ticks, &ticks))
        dn2cpp_throw_sr0(&dn2cpp_overflow_exception_type, DN2CPP_SR_TIMESPAN_TOO_LONG);
    return Dn2CppTimeSpan{ ticks };
}
Dn2CppTimeSpan dn2cpp_timespan_mul(Dn2CppTimeSpan a, double factor)
{
    if (std::isnan(factor))
        dn2cpp_throw_argument_param(DN2CPP_SR_CANNOT_BE_NAN, "factor");
    return dn2cpp_timespan_double_ticks(std::nearbyint(static_cast<double>(a.ticks) * factor));
}
Dn2CppTimeSpan dn2cpp_timespan_div(Dn2CppTimeSpan a, double divisor)
{
    if (std::isnan(divisor))
        dn2cpp_throw_argument_param(DN2CPP_SR_CANNOT_BE_NAN, "divisor");
    return dn2cpp_timespan_double_ticks(std::nearbyint(static_cast<double>(a.ticks) / divisor));
}
double dn2cpp_timespan_ratio(Dn2CppTimeSpan a, Dn2CppTimeSpan b)
{ return static_cast<double>(a.ticks) / static_cast<double>(b.ticks); }
Dn2CppTimeSpan dn2cpp_timespan_neg(Dn2CppTimeSpan a)
{
    if (a.ticks == INT64_MIN)
        dn2cpp_throw_sr0(&dn2cpp_overflow_exception_type, DN2CPP_SR_NEGATE_MIN);
    return Dn2CppTimeSpan{ -a.ticks };
}
Dn2CppTimeSpan dn2cpp_timespan_duration(Dn2CppTimeSpan a)
{
    if (a.ticks == INT64_MIN)
        dn2cpp_throw_sr0(&dn2cpp_overflow_exception_type, DN2CPP_SR_OVERFLOW_DURATION);
    return Dn2CppTimeSpan{ a.ticks < 0 ? -a.ticks : a.ticks };
}
int32_t dn2cpp_timespan_cmp(Dn2CppTimeSpan a, Dn2CppTimeSpan b)
{ return a.ticks < b.ticks ? -1 : (a.ticks > b.ticks ? 1 : 0); }
int32_t dn2cpp_timespan_days(Dn2CppTimeSpan a) { return (int32_t)(a.ticks / DN2CPP_TPD); }
int32_t dn2cpp_timespan_hours(Dn2CppTimeSpan a) { return (int32_t)((a.ticks / DN2CPP_TPH) % 24); }
int32_t dn2cpp_timespan_minutes(Dn2CppTimeSpan a) { return (int32_t)((a.ticks / DN2CPP_TPM) % 60); }
int32_t dn2cpp_timespan_seconds(Dn2CppTimeSpan a) { return (int32_t)((a.ticks / DN2CPP_TPS) % 60); }
int32_t dn2cpp_timespan_milliseconds(Dn2CppTimeSpan a) { return (int32_t)((a.ticks / DN2CPP_TPMS) % 1000); }
double dn2cpp_timespan_total(Dn2CppTimeSpan a, int64_t ticksPerUnit)
{
    double total = static_cast<double>(a.ticks) / static_cast<double>(ticksPerUnit);
    // Only TotalMilliseconds clamps to the largest whole unit count.
    constexpr double maxMilliseconds = INT64_MAX / DN2CPP_TPMS;
    return ticksPerUnit == DN2CPP_TPMS ? std::clamp(total, -maxMilliseconds, maxMilliseconds) : total;
}
int32_t dn2cpp_timespan_hash(Dn2CppTimeSpan a) { return (int32_t)a.ticks ^ (int32_t)(a.ticks >> 32); }

Dn2CppString* dn2cpp_timespan_to_string(Dn2CppTimeSpan a)
{
    int64_t ticks = a.ticks;
    // Split on the signed value, then take the magnitude of each component (avoids
    // overflowing on TimeSpan.MinValue, where abs(ticks) would not fit int64).
    int64_t days = ticks / DN2CPP_TPD;
    int64_t rem = ticks % DN2CPP_TPD;
    int hours = (int)(rem / DN2CPP_TPH); rem %= DN2CPP_TPH;
    int mins = (int)(rem / DN2CPP_TPM); rem %= DN2CPP_TPM;
    int secs = (int)(rem / DN2CPP_TPS);
    int64_t frac = rem % DN2CPP_TPS;
    if (days < 0) days = -days;
    if (hours < 0) hours = -hours;
    if (mins < 0) mins = -mins;
    if (secs < 0) secs = -secs;
    if (frac < 0) frac = -frac;
    // "[-][d.]hh:mm:ss[.fffffff]", from its end.
    char16_t buf[40];
    char16_t* const end = buf + 40;
    char16_t* p = end;
    auto field = [&p](int64_t value, int width) {
        char16_t* const stop = p - width;
        for (p = dn2cpp_write_decimal(p, static_cast<uint64_t>(value)); p > stop;) *--p = u'0';
    };
    if (frac != 0) { field(frac, 7); *--p = u'.'; }
    field(secs, 2); *--p = u':';
    field(mins, 2); *--p = u':';
    field(hours, 2);
    if (days != 0) { *--p = u'.'; field(days, 1); }
    if (ticks < 0) *--p = u'-';
    return dn2cpp_string_from_chars(p, static_cast<int32_t>(end - p));
}

// ---- DateTime ----
// A DateTimeKind argument other than Unspecified, Utc or Local, which .NET refuses
// naming `kind` rather than letting it into the flag bits.
static void dn2cpp_dt_check_kind(int32_t kind)
{
    if (static_cast<uint32_t>(kind) > 2u)
        dn2cpp_throw_argument_param(DN2CPP_SR_INVALID_DATE_TIME_KIND, "kind");
}
// new DateTime(long ticks[, kind]) names "ticks", then "kind"; every other caller
// passes a valid count, so at most its kind is refused.
Dn2CppDateTime dn2cpp_datetime_from_ticks(int64_t ticks, int32_t kind)
{
    if (static_cast<uint64_t>(ticks) > static_cast<uint64_t>(DN2CPP_DT_MAX_TICKS))
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_DATE_TIME_BAD_TICKS, "ticks");
    dn2cpp_dt_check_kind(kind);
    return dn2cpp_datetime_pack(ticks, kind);
}
// Windows FILETIME (100ns intervals since 1601-01-01 UTC) <-> DateTime/DateTimeOffset ticks.
// 504911232000000000 = ticks from 0001-01-01 to 1601-01-01 (DateTime.FileTimeOffset in the
// real BCL); MaxTicks (DateTime.MaxValue.Ticks, 3155378975999999999) bounds FromFileTimeUtc's
// valid input range. Pure arithmetic — no OS call, no leap-second table (dn2cpp does not model
// SystemSupportsLeapSeconds, matching every other DateTime intrinsic here).
static const int64_t DN2CPP_FILETIME_OFFSET = 504911232000000000LL;
static const int64_t DN2CPP_MAX_TICKS = 3155378975999999999LL;
// DateTime.FromFileTimeUtc: real .NET throws ArgumentOutOfRangeException when
// (ulong)fileTime > MaxTicks - FileTimeOffset — this also rejects any negative fileTime (its
// ulong reinterpretation is huge). Kind=Utc (1).
Dn2CppDateTime dn2cpp_datetime_from_file_time_utc(int64_t fileTime)
{
    if ((uint64_t)fileTime > (uint64_t)(DN2CPP_MAX_TICKS - DN2CPP_FILETIME_OFFSET))
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_FILE_TIME_INVALID, "fileTime");
    return dn2cpp_datetime_pack(fileTime + DN2CPP_FILETIME_OFFSET, 1);
}
// DateTime.ToFileTimeUtc: only Kind=Local (2) is converted to universal first (Unspecified's
// ticks are used as-is, treated as already-UTC — a deliberate real-BCL asymmetry vs.
// ToUniversalTime(), which treats Unspecified as Local; see DateTime.ToFileTime below, which
// composes the two correctly). Throws ArgumentOutOfRangeException for a result before the
// FILETIME epoch (ticks < FileTimeOffset).
int64_t dn2cpp_datetime_to_file_time_utc(Dn2CppDateTime a)
{
    int64_t ticks = (a.kind() == 2) ? dn2cpp_datetime_to_universal(a).ticks() : a.ticks();
    ticks -= DN2CPP_FILETIME_OFFSET;
    if (ticks < 0)
        dn2cpp_throw_sr0(&dn2cpp_argument_out_of_range_exception_type, DN2CPP_SR_FILE_TIME_INVALID);
    return ticks;
}
Dn2CppDateTime dn2cpp_datetime_ymd(int32_t y, int32_t mo, int32_t d, int32_t kind)
{
    dn2cpp_dt_check_kind(kind);
    return dn2cpp_datetime_pack(dn2cpp_dt_date_to_ticks(y, mo, d), kind);
}
// The kind is refused before the date and the date before the clock, as .NET does.
// The date is its own statement because the operands of one `+` are unsequenced, and
// MSVC evaluates the clock first.
Dn2CppDateTime dn2cpp_datetime_ymdhms(int32_t y, int32_t mo, int32_t d, int32_t h, int32_t mi, int32_t s, int32_t kind)
{
    dn2cpp_dt_check_kind(kind);
    int64_t date = dn2cpp_dt_date_to_ticks(y, mo, d);
    return dn2cpp_datetime_pack(date + dn2cpp_dt_time_of_day_to_ticks(h, mi, s, 0), kind);
}
Dn2CppDateTime dn2cpp_datetime_ymdhmsms(int32_t y, int32_t mo, int32_t d, int32_t h, int32_t mi, int32_t s, int32_t ms, int32_t kind)
{
    dn2cpp_dt_check_kind(kind);
    int64_t date = dn2cpp_dt_date_to_ticks(y, mo, d);
    return dn2cpp_datetime_pack(date + dn2cpp_dt_time_of_day_to_ticks(h, mi, s, ms), kind);
}
Dn2CppDateTime dn2cpp_datetime_ymdhmsmsus(int32_t y, int32_t mo, int32_t d, int32_t h,
    int32_t mi, int32_t s, int32_t ms, int32_t us, int32_t kind)
{
    Dn2CppDateTime base = dn2cpp_datetime_ymdhmsms(y, mo, d, h, mi, s, ms, kind);
    return dn2cpp_datetime_add_constructor_microseconds(base, us, kind);
}

// Add the sub-millisecond part only after the basic constructor succeeds.
Dn2CppDateTime dn2cpp_datetime_add_constructor_microseconds(Dn2CppDateTime a, int32_t us, int32_t kind)
{
    if (static_cast<uint32_t>(us) >= 1000u)
    {
        Dn2CppString* range[2] = { dn2cpp_format_int(0, 4, nullptr), dn2cpp_format_int(999, 4, nullptr) };
        dn2cpp_throw_argument_sr(&dn2cpp_argument_out_of_range_exception_type, DN2CPP_SR_RANGE,
            "microsecond", range, 2);
    }
    return dn2cpp_dt_word(a.ticks() + static_cast<int64_t>(us) * 10, kind);
}

static constexpr int64_t DN2CPP_OA_EPOCH_TICKS = 599264352000000000LL;
static constexpr int64_t DN2CPP_OA_DAY_MS = 86400000;

Dn2CppDateTime dn2cpp_datetime_from_oadate(double value)
{
    if (!(value < 2958466.0 && value > -657435.0))
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_OA_INVALID);
    int64_t ms = static_cast<int64_t>(value * DN2CPP_OA_DAY_MS + (value >= 0 ? 0.5 : -0.5));
    // OLE Automation encodes the time of day as the absolute fractional part.
    if (ms < 0) ms -= (ms % DN2CPP_OA_DAY_MS) * 2;
    ms += DN2CPP_OA_EPOCH_TICKS / DN2CPP_TPMS;
    if (ms < 0 || ms > DN2CPP_DT_MAX_TICKS / DN2CPP_TPMS)
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_OA_SCALE);
    return dn2cpp_datetime_pack(ms * DN2CPP_TPMS, 0);
}

double dn2cpp_datetime_to_oadate(Dn2CppDateTime a)
{
    int64_t ticks = a.ticks();
    if (ticks == 0) return 0;
    // VB compatibility: values in the first day represent a time only.
    if (ticks < DN2CPP_TPD) ticks += DN2CPP_OA_EPOCH_TICKS;
    if (ticks < 31241376000000000LL) // 0100-01-01
        dn2cpp_throw_sr0(&dn2cpp_overflow_exception_type, DN2CPP_SR_OA_INVALID);
    int64_t ms = (ticks - DN2CPP_OA_EPOCH_TICKS) / DN2CPP_TPMS;
    int64_t remainder = ms % DN2CPP_OA_DAY_MS;
    if (ms < 0 && remainder != 0) ms -= (DN2CPP_OA_DAY_MS + remainder) * 2;
    return static_cast<double>(ms) / DN2CPP_OA_DAY_MS;
}

int32_t dn2cpp_datetime_year(Dn2CppDateTime a) { int y; dn2cpp_dt_datepart(a.ticks(), &y, nullptr, nullptr, nullptr); return y; }
int32_t dn2cpp_datetime_month(Dn2CppDateTime a) { int m; dn2cpp_dt_datepart(a.ticks(), nullptr, &m, nullptr, nullptr); return m; }
int32_t dn2cpp_datetime_day(Dn2CppDateTime a) { int d; dn2cpp_dt_datepart(a.ticks(), nullptr, nullptr, &d, nullptr); return d; }
int32_t dn2cpp_datetime_hour(Dn2CppDateTime a) { return (int32_t)((a.ticks() / DN2CPP_TPH) % 24); }
int32_t dn2cpp_datetime_minute(Dn2CppDateTime a) { return (int32_t)((a.ticks() / DN2CPP_TPM) % 60); }
int32_t dn2cpp_datetime_second(Dn2CppDateTime a) { return (int32_t)((a.ticks() / DN2CPP_TPS) % 60); }
int32_t dn2cpp_datetime_millisecond(Dn2CppDateTime a) { return (int32_t)((a.ticks() / DN2CPP_TPMS) % 1000); }
int32_t dn2cpp_datetime_dayofweek(Dn2CppDateTime a) { return (int32_t)((a.ticks() / DN2CPP_TPD + 1) % 7); }
int32_t dn2cpp_datetime_dayofyear(Dn2CppDateTime a) { int doy; dn2cpp_dt_datepart(a.ticks(), nullptr, nullptr, nullptr, &doy); return doy; }
void dn2cpp_datetime_get_date(Dn2CppDateTime a, int32_t* year, int32_t* month, int32_t* day)
{
    int y, m, d;
    dn2cpp_dt_datepart(a.ticks(), &y, &m, &d, nullptr);
    if (year) *year = y;
    if (month) *month = m;
    if (day) *day = d;
}
void dn2cpp_datetime_get_time(Dn2CppDateTime a, int32_t* hour, int32_t* minute, int32_t* second)
{
    int64_t ticks = a.ticks();
    if (hour) *hour = (int32_t)((ticks / DN2CPP_TPH) % 24);
    if (minute) *minute = (int32_t)((ticks / DN2CPP_TPM) % 60);
    if (second) *second = (int32_t)((ticks / DN2CPP_TPS) % 60);
}
void dn2cpp_datetime_get_time_ms(Dn2CppDateTime a, int32_t* hour, int32_t* minute, int32_t* second, int32_t* millisecond)
{
    int64_t ticks = a.ticks();
    if (hour) *hour = (int32_t)((ticks / DN2CPP_TPH) % 24);
    if (minute) *minute = (int32_t)((ticks / DN2CPP_TPM) % 60);
    if (second) *second = (int32_t)((ticks / DN2CPP_TPS) % 60);
    if (millisecond) *millisecond = (int32_t)((ticks / DN2CPP_TPMS) % 1000);
}
void dn2cpp_datetime_get_time_precise(Dn2CppDateTime a, int32_t* hour, int32_t* minute, int32_t* second, int32_t* tick)
{
    int64_t ticks = a.ticks();
    if (hour) *hour = (int32_t)((ticks / DN2CPP_TPH) % 24);
    if (minute) *minute = (int32_t)((ticks / DN2CPP_TPM) % 60);
    if (second) *second = (int32_t)((ticks / DN2CPP_TPS) % 60);
    if (tick) *tick = (int32_t)(ticks % DN2CPP_TPS);
}
// AddTicks/Add/Subtract name "value", the +/- operators "t". The sum wraps as .NET's
// unchecked one does, so an overflow reads as out of range.
Dn2CppDateTime dn2cpp_datetime_add_ticks(Dn2CppDateTime a, int64_t ticks, const char* paramName)
{
    uint64_t sum = static_cast<uint64_t>(a.ticks()) + static_cast<uint64_t>(ticks);
    if (sum > static_cast<uint64_t>(DN2CPP_DT_MAX_TICKS))
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_DATE_ARITHMETIC, paramName);
    return dn2cpp_dt_word(static_cast<int64_t>(sum), static_cast<uint64_t>(a._dateData) >> 62);
}
// Negating TimeSpan.MinValue must raise a range fault before signed arithmetic.
Dn2CppDateTime dn2cpp_datetime_subtract_ticks(Dn2CppDateTime a, int64_t ticks, const char* paramName)
{
    if (ticks == INT64_MIN)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_DATE_ARITHMETIC, paramName);
    return dn2cpp_datetime_add_ticks(a, -ticks, paramName);
}
// AddDays..AddMilliseconds (.NET's AddUnits): more whole units than the range holds is
// "Value to add was out of range"; the integral and fractional parts convert separately,
// which is the tick .NET lands on. NaN adds nothing (.NET's conversions saturate NaN to 0).
Dn2CppDateTime dn2cpp_datetime_add_unit(Dn2CppDateTime a, double value, int64_t ticksPerUnit)
{
    if (std::fabs(value) > static_cast<double>(DN2CPP_DT_MAX_TICKS / ticksPerUnit))
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_ADD_VALUE, "value");
    if (std::isnan(value))
        return a;
    double integral = std::trunc(value);
    int64_t ticks = static_cast<int64_t>(integral) * ticksPerUnit
        + static_cast<int64_t>((value - integral) * static_cast<double>(ticksPerUnit));
    return dn2cpp_datetime_add_ticks(a, ticks, "value");
}
static int64_t dn2cpp_dt_calendar_ticks(Dn2CppDateTime dt) { return dt.ticks(); }
static int64_t dn2cpp_dt_calendar_ticks(Dn2CppDateOnly dd) { return static_cast<int64_t>(dd.dayNumber) * DN2CPP_TPD; }

// Validate the offset before decomposing either representation. The caller
// restores the time and Kind or converts midnight back to a day number.
template <typename Date>
static DN2CPP_FORCE_INLINE int64_t dn2cpp_dt_add_months_at_midnight(Date date, int32_t months)
{
    if (months < -120000 || months > 120000)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_DATE_TIME_BAD_MONTHS, "months");
    int y, mo, d;
    dn2cpp_dt_datepart(dn2cpp_dt_calendar_ticks(date), &y, &mo, &d, nullptr);
    int i = mo - 1 + months;
    if (i >= 0) { mo = i % 12 + 1; y += i / 12; }
    else { mo = 12 + (i + 1) % 12; y += (i - 11) / 12; }
    if (y < 1 || y > 9999)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_DATE_ARITHMETIC, "months");
    const int* days = dn2cpp_dt_isleap(y) ? s_daysToMonth366 : s_daysToMonth365;
    int dim = days[mo] - days[mo - 1];
    if (d > dim) d = dim; // clamp (e.g. Jan 31 + 1 month -> Feb 28)
    return dn2cpp_dt_date_to_ticks(y, mo, d);
}

// AddYears names "value" for both of its rejections, so they precede the month walk.
template <typename Date>
static DN2CPP_FORCE_INLINE int32_t dn2cpp_dt_years_to_months(Date date, int32_t years)
{
    if (years < -10000 || years > 10000)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_DATE_TIME_BAD_YEARS, "value");
    int y;
    dn2cpp_dt_datepart(dn2cpp_dt_calendar_ticks(date), &y, nullptr, nullptr, nullptr);
    if (y + years < 1 || y + years > 9999)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_DATE_ARITHMETIC, "value");
    return years * 12;
}

Dn2CppDateTime dn2cpp_datetime_add_months(Dn2CppDateTime a, int32_t months)
{
    int64_t midnight = dn2cpp_dt_add_months_at_midnight(a, months);
    return dn2cpp_dt_word(midnight + a.ticks() % DN2CPP_TPD, static_cast<uint64_t>(a._dateData) >> 62);
}
Dn2CppDateTime dn2cpp_datetime_add_years(Dn2CppDateTime a, int32_t years)
{
    return dn2cpp_datetime_add_months(a, dn2cpp_dt_years_to_months(a, years));
}
int32_t dn2cpp_datetime_cmp(Dn2CppDateTime a, Dn2CppDateTime b)
{ return a.ticks() < b.ticks() ? -1 : (a.ticks() > b.ticks() ? 1 : 0); }
int32_t dn2cpp_datetime_compare_object(Dn2CppDateTime a, Dn2CppObject* b)
{
    if (!b) return 1;
    if (!dn2cpp_isinst(b, &dn2cpp_datetime_type))
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_MUST_BE_DATETIME);
    return dn2cpp_datetime_cmp(a, *dn2cpp_boxed<Dn2CppDateTime>(b));
}

int32_t dn2cpp_datetime_equals_object(Dn2CppDateTime a, Dn2CppObject* b)
{
    return dn2cpp_isinst(b, &dn2cpp_datetime_type)
        && dn2cpp_datetime_cmp(a, *dn2cpp_boxed<Dn2CppDateTime>(b)) == 0;
}

// IsLeapYear checks the year; DaysInMonth checks the month and then asks it.
int32_t dn2cpp_datetime_is_leap_year(int32_t y)
{
    if (y < 1 || y > 9999)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_YEAR, "year");
    return dn2cpp_dt_isleap(y) ? 1 : 0;
}

int32_t dn2cpp_datetime_days_in_month(int32_t y, int32_t mo)
{
    if (mo < 1 || mo > 12)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MONTH, "month", mo);
    dn2cpp_datetime_is_leap_year(y);
    return dn2cpp_dt_days_in_month_checked(y, mo);
}
int32_t dn2cpp_datetime_hash(Dn2CppDateTime a) { return (int32_t)a.ticks() ^ (int32_t)(a.ticks() >> 32); }

Dn2CppString* dn2cpp_datetime_to_string(Dn2CppDateTime a)
{
    int y, mo, d; dn2cpp_dt_datepart(a.ticks(), &y, &mo, &d, nullptr);
    int64_t tod = a.ticks() % DN2CPP_TPD;
    int h = (int)(tod / DN2CPP_TPH);
    int mi = (int)((tod / DN2CPP_TPM) % 60);
    int s = (int)((tod / DN2CPP_TPS) % 60);
    char buf[32];
    int n = std::snprintf(buf, sizeof(buf), "%02d/%02d/%04d %02d:%02d:%02d", mo, d, y, h, mi, s);
    return dn2cpp_string_from_utf8(buf, n);
}

// ---- DateTime wall clock ----
// Ticks at the Unix epoch (1970-01-01) measured from the .NET epoch (0001-01-01).
static const int64_t DN2CPP_UNIX_EPOCH_TICKS = 621355968000000000LL;

// UtcNow: 100ns ticks since 0001-01-01, in UTC (Kind=Utc=1). Full sub-second precision.
Dn2CppDateTime dn2cpp_datetime_utc_now()
{
    using namespace std::chrono;
    using tick_dur = duration<int64_t, std::ratio<1, 10000000>>; // 1 tick = 100ns
    int64_t unix_ticks = duration_cast<tick_dur>(system_clock::now().time_since_epoch()).count();
    return dn2cpp_datetime_pack(DN2CPP_UNIX_EPOCH_TICKS + unix_ticks, 1);
}
// Now: the same instant expressed in local wall-clock components (Kind=Local=2). The
// broken-down local time (incl. DST) comes from localtime_r; ticks are then rebuilt from
// the local Y/M/D/H:M:S so no time-zone-offset arithmetic is needed. The sub-second
// fraction (whole-second remainder of the UTC instant) is added back.
Dn2CppDateTime dn2cpp_datetime_now()
{
    return dn2cpp_datetime_to_local(dn2cpp_datetime_utc_now());
}
// Today: local midnight (Now with the time-of-day stripped), Kind=Local.
Dn2CppDateTime dn2cpp_datetime_today()
{
    Dn2CppDateTime n = dn2cpp_datetime_now();
    return dn2cpp_dt_word(n.ticks() - (n.ticks() % DN2CPP_TPD), static_cast<uint64_t>(n._dateData) >> 62);
}

// ---- DateTime time-zone conversion (host local zone, DST included) ----
// The real corelib path (TimeZoneInfo / ICU / TZif) is untranspilable, so these
// lean on the same libc clock primitives as the wall-clock helpers: localtime_r
// (UTC instant -> broken-down local) and mktime (broken-down local -> UTC instant),
// both of which fold in the host zone's offset and DST automatically. Only whole-
// second offsets are applied; the sub-second tick fraction passes through intact.

#if defined(_WIN32)
static int64_t dn2cpp_dt_windows_binary_offset(int64_t ticks, bool utc, bool daylight,
                                               bool* ambiguousDaylight);
#else
static bool dn2cpp_dt_same_clock(const std::tm& left, const std::tm& right);
static int64_t dn2cpp_dt_tm_ticks(const std::tm& clock);
static int64_t dn2cpp_dt_binary_zone_offset(int64_t offset);
static int64_t dn2cpp_dt_range_end_utc_offset(int64_t utcTicks, int64_t seconds, int64_t offset,
                                              bool* ambiguousDaylight);
#endif
static int64_t dn2cpp_dt_binary_local_ticks(Dn2CppDateTime value);

// Select the offset before projecting the clock: two UTC instants in a
// fall-back overlap can have the same local clock with different offsets.
static int64_t dn2cpp_dt_local_offset_from_utc(int64_t utcTicks, bool* ambiguousDaylight)
{
#if defined(_WIN32)
    bool unused;
    return dn2cpp_dt_windows_binary_offset(utcTicks, true, false,
        ambiguousDaylight != nullptr ? ambiguousDaylight : &unused);
#else
    int64_t whole = utcTicks - utcTicks % DN2CPP_TPS;
    std::time_t secs = (std::time_t)((whole - DN2CPP_UNIX_EPOCH_TICKS) / DN2CPP_TPS);
    std::tm lt{};
    dn2cpp_pal_localtime((int64_t)secs, &lt);
    int64_t zone = dn2cpp_dt_binary_zone_offset(dn2cpp_dt_tm_ticks(lt) - whole);
    bool ambiguous = false;
    int64_t offset = dn2cpp_dt_range_end_utc_offset(utcTicks, secs, zone, &ambiguous);
    int64_t ticks = utcTicks + offset;
    if (ambiguousDaylight != nullptr && lt.tm_isdst > 0 && offset == zone && !ambiguous
        && ticks >= 0 && ticks <= DN2CPP_DT_MAX_TICKS)
    {
        auto standard = lt;
        standard.tm_isdst = 0;
        int64_t otherSeconds = dn2cpp_pal_mktime_local(&standard);
        std::tm otherClock{};
        dn2cpp_pal_localtime(otherSeconds, &otherClock);
        ambiguous = otherSeconds != secs && dn2cpp_dt_same_clock(lt, otherClock);
    }
    if (ambiguousDaylight != nullptr)
        *ambiguousDaylight = ambiguous;
    return offset;
#endif
}

// Utc/Unspecified project onto the local wall clock; an already-Local value is unchanged.
Dn2CppDateTime dn2cpp_datetime_to_local(Dn2CppDateTime a)
{
    if (a.kind() == 2) return a;
    bool ambiguousDaylight = false;
    int64_t ticks = a.ticks() + dn2cpp_dt_local_offset_from_utc(a.ticks(), &ambiguousDaylight);
    if (ticks < 0 || ticks > DN2CPP_DT_MAX_TICKS)
        return dn2cpp_datetime_pack_clamped(ticks, 2);
    return dn2cpp_dt_word(ticks, ambiguousDaylight ? 3 : 2);
}
// ToUniversalTime: Local/Unspecified are treated as local wall clock and folded
// back to the UTC instant (Kind=Utc). An already-Utc value is returned unchanged.
Dn2CppDateTime dn2cpp_datetime_to_universal(Dn2CppDateTime a)
{
    if (a.kind() == 1) return a; // already Utc
    return dn2cpp_datetime_pack_clamped(dn2cpp_dt_binary_local_ticks(a), 1);
}
// The host's UTC offset (whole minutes) for a local wall-clock instant. mktime maps the
// local components to the UTC instant; the offset is the (clock - UTC) difference. Whole-
// second remainder is dropped from both sides so the result is exact whole minutes (every
// real zone is a whole-minute offset for current dates).
int32_t dn2cpp_local_offset_minutes(Dn2CppDateTime localClock)
{
    int64_t whole = localClock.ticks() - (localClock.ticks() % DN2CPP_TPS);
    // The offset stays the zone's own where the UTC instant leaves the DateTime range,
    // and a repeated clock keeps the reading its daylight flag selects.
    int32_t kind = (static_cast<uint64_t>(localClock._dateData) >> 62) == 3 ? 3 : 0;
    int64_t utc = dn2cpp_dt_binary_local_ticks(dn2cpp_dt_word(whole, kind));
    return (int32_t)((whole - utc) / DN2CPP_TPM);
}

// Local binary payloads hold UTC ticks even when that instant is outside the
// DateTime range; the clamping public time-zone conversion cannot serve them.
#if defined(_WIN32)
static int64_t dn2cpp_dt_windows_transition(int year, const Dn2CppWindowsZoneTransition& value)
{
    int day = value.day;
    if (value.week != 0)
    {
        int firstWeekday = static_cast<int>((dn2cpp_dt_date_to_ticks(year, value.month, 1) / DN2CPP_TPD + 1) % 7);
        day = 1 + (value.dayOfWeek - firstWeekday + 7) % 7 + (value.week - 1) * 7;
        int days = dn2cpp_dt_days_in_month_checked(year, value.month);
        if (day > days)
            day -= 7;
    }
    return dn2cpp_dt_date_to_ticks(year, value.month, day)
        + dn2cpp_dt_time_to_ticks(value.hour, value.minute, value.second, value.millisecond);
}

static int64_t dn2cpp_dt_windows_binary_offset(int64_t ticks, bool utc, bool daylight,
                                               bool* ambiguousDaylight)
{
    int year;
    dn2cpp_dt_datepart(ticks, &year, nullptr, nullptr, nullptr);
    Dn2CppWindowsZoneRule rule{};
    if (!dn2cpp_windows_zone_rule(year, &rule))
        dn2cpp_throw_invalid_operation();
    if (utc)
    {
        // The OS query takes a local year, which can differ near New Year's Day.
        int64_t standardTicks = ticks + static_cast<int64_t>(rule.standardMinutes) * DN2CPP_TPM;
        int localYear;
        dn2cpp_dt_datepart(standardTicks < 0 ? 0 : standardTicks > DN2CPP_DT_MAX_TICKS
            ? DN2CPP_DT_MAX_TICKS : standardTicks, &localYear, nullptr, nullptr, nullptr);
        if (localYear != year)
        {
            year = localYear;
            if (!dn2cpp_windows_zone_rule(year, &rule))
                dn2cpp_throw_invalid_operation();
        }
    }
    int64_t standard = static_cast<int64_t>(rule.standardMinutes) * DN2CPP_TPM;
    int64_t summer = static_cast<int64_t>(rule.daylightMinutes) * DN2CPP_TPM;
    *ambiguousDaylight = false;
    if (rule.daylightStart.month == 0 || rule.standardStart.month == 0 || standard == summer)
        return standard;
    int64_t start = dn2cpp_dt_windows_transition(year, rule.daylightStart) - standard;
    int64_t end = dn2cpp_dt_windows_transition(year, rule.standardStart) - summer;
    auto inDaylight = [start, end](int64_t instant) {
        return start < end ? instant >= start && instant < end : instant >= start || instant < end;
    };
    if (utc)
    {
        bool isDaylight = inDaylight(ticks);
        *ambiguousDaylight = isDaylight && !inDaylight(ticks + summer - standard);
        return isDaylight ? summer : standard;
    }
    bool daylightCandidate = inDaylight(ticks - summer);
    bool standardCandidate = !inDaylight(ticks - standard);
    // Both candidates are valid in a repeated hour; neither is valid in a gap.
    return daylightCandidate && (!standardCandidate || daylight) ? summer : standard;
}
#else
static bool dn2cpp_dt_same_clock(const std::tm& left, const std::tm& right)
{
    return left.tm_year == right.tm_year && left.tm_mon == right.tm_mon
        && left.tm_mday == right.tm_mday && left.tm_hour == right.tm_hour
        && left.tm_min == right.tm_min && left.tm_sec == right.tm_sec;
}

static int64_t dn2cpp_dt_tm_ticks(const std::tm& clock)
{
    int year = clock.tm_year + 1900;
    int64_t cycle = 0;
    if (year < 1) { year += 400; cycle = -146097LL * DN2CPP_TPD; }
    if (year > 9999) { year -= 400; cycle = 146097LL * DN2CPP_TPD; }
    return dn2cpp_dt_date_to_ticks(year, clock.tm_mon + 1, clock.tm_mday) + cycle
        + dn2cpp_dt_time_to_ticks(clock.tm_hour, clock.tm_min, clock.tm_sec, 0);
}

static int64_t dn2cpp_dt_binary_zone_offset(int64_t offset)
{
    if (offset % DN2CPP_TPM != 0)
    {
        // TimeZoneInfo rebuilds the adjustment from Hours/Minutes, omitting days.
        std::tm standard{};
        dn2cpp_pal_localtime((dn2cpp_datetime_utc_now().ticks() - DN2CPP_UNIX_EPOCH_TICKS) / DN2CPP_TPS, &standard);
        int64_t wall = dn2cpp_dt_tm_ticks(standard);
        standard.tm_isdst = 0;
        int64_t seconds = dn2cpp_pal_mktime_local(&standard);
        int64_t base = wall - DN2CPP_UNIX_EPOCH_TICKS - seconds * DN2CPP_TPS;
        base = base / DN2CPP_TPM * DN2CPP_TPM;
        offset = base + ((offset - base) % DN2CPP_TPD) / DN2CPP_TPM * DN2CPP_TPM;
    }
    // TZif history can exceed the adjustment-rule range accepted by TimeZoneInfo.
    constexpr int64_t limit = 14 * DN2CPP_TPH;
    return offset < -limit ? -limit : offset > limit ? limit : offset;
}

// TimeZoneInfo ends a daylight period that is still running at the top of the
// DateTime range when its wall clock reaches the range end, and standard time
// covers the remaining instants. libc keeps daylight time there. Reports whether
// `seconds`, whose wall clock `clockTicks` reads with the east-of-UTC `offset`, is
// in such a period, and the zone's standard offset.
static bool dn2cpp_dt_range_end_daylight(int64_t clockTicks, int64_t seconds, int64_t offset,
                                         int64_t* standardOffset)
{
    if (offset <= 0 || clockTicks <= DN2CPP_DT_MAX_TICKS - DN2CPP_TPD)
        return false;
    std::tm clock{};
    dn2cpp_pal_localtime(seconds, &clock);
    if (clock.tm_isdst <= 0)
        return false;
    for (int month = 1; month < 12; month++)
    {
        int64_t earlier = seconds - month * 30LL * 86400;
        dn2cpp_pal_localtime(earlier, &clock);
        if (clock.tm_isdst > 0)
            continue;
        *standardOffset = dn2cpp_dt_binary_zone_offset(
            dn2cpp_dt_tm_ticks(clock) - (DN2CPP_UNIX_EPOCH_TICKS + earlier * DN2CPP_TPS));
        return true;
    }
    return false;
}

// The offset for a UTC instant given libc's `offset`. Local clocks within the
// daylight delta of the range end occur under both offsets, so the daylight
// reading is flagged ambiguous.
static int64_t dn2cpp_dt_range_end_utc_offset(int64_t utcTicks, int64_t seconds, int64_t offset,
                                              bool* ambiguousDaylight)
{
    int64_t local = utcTicks + offset;
    int64_t standardOffset;
    if (!dn2cpp_dt_range_end_daylight(local, seconds, offset, &standardOffset))
        return offset;
    if (local > DN2CPP_DT_MAX_TICKS)
        return standardOffset;
    *ambiguousDaylight = local + offset - standardOffset > DN2CPP_DT_MAX_TICKS
        && local - standardOffset <= DN2CPP_DT_MAX_TICKS;
    return offset;
}

static int64_t dn2cpp_dt_local_binary_ticks(Dn2CppDateTime value)
{
    int y, mo, d;
    dn2cpp_dt_datepart(value.ticks(), &y, &mo, &d, nullptr);
    int64_t tod = value.ticks() % DN2CPP_TPD;
    std::tm local{};
    local.tm_year = y - 1900;
    local.tm_mon = mo - 1;
    local.tm_mday = d;
    local.tm_hour = static_cast<int>(tod / DN2CPP_TPH);
    local.tm_min = static_cast<int>((tod / DN2CPP_TPM) % 60);
    local.tm_sec = static_cast<int>((tod / DN2CPP_TPS) % 60);
    local.tm_isdst = -1;
    auto standard = local;
    auto daylight = local;
    auto clock = local;
    int64_t seconds = dn2cpp_pal_mktime_local(&local);
    standard.tm_isdst = 0;
    daylight.tm_isdst = 1;
    int64_t standardSeconds = dn2cpp_pal_mktime_local(&standard);
    int64_t daylightSeconds = dn2cpp_pal_mktime_local(&daylight);
    std::tm standardClock{}, daylightClock{};
    dn2cpp_pal_localtime(standardSeconds, &standardClock);
    dn2cpp_pal_localtime(daylightSeconds, &daylightClock);
    bool standardValid = dn2cpp_dt_same_clock(clock, standardClock);
    bool daylightValid = dn2cpp_dt_same_clock(clock, daylightClock);
    if (standardSeconds != daylightSeconds && standardValid && daylightValid)
        seconds = (static_cast<uint64_t>(value._dateData) >> 62) == 3 ? daylightSeconds : standardSeconds;
    else if (!standardValid && !daylightValid)
        // Invalid spring clocks use the standard offset, independent of mktime's gap policy.
        seconds = standardSeconds;
    int64_t wall = value.ticks() - value.ticks() % DN2CPP_TPS;
    int64_t offset;
    bool projectedOffset = seconds == -1 && y != 1970;
    if (projectedOffset)
    {
        // Some CRTs reject early years in mktime while localtime still admits them.
        int64_t naive = (wall - DN2CPP_UNIX_EPOCH_TICKS) / DN2CPP_TPS;
        std::tm projected{};
        dn2cpp_pal_localtime(naive, &projected);
        offset = dn2cpp_dt_tm_ticks(projected) - wall;
    }
    else
        offset = wall - DN2CPP_UNIX_EPOCH_TICKS - seconds * DN2CPP_TPS;
    int64_t zone = dn2cpp_dt_binary_zone_offset(offset);
    int64_t standardOffset;
    if (!projectedOffset && (static_cast<uint64_t>(value._dateData) >> 62) != 3
        && dn2cpp_dt_range_end_daylight(value.ticks(), seconds, zone, &standardOffset)
        && value.ticks() + zone - standardOffset > DN2CPP_DT_MAX_TICKS
        && value.ticks() - standardOffset <= DN2CPP_DT_MAX_TICKS)
        // The repeated clock reads as standard time unless it carries the daylight flag.
        zone = standardOffset;
    return value.ticks() - zone;
}
#endif

static int64_t dn2cpp_dt_binary_local_ticks(Dn2CppDateTime value)
{
#if defined(_WIN32)
    bool ambiguous;
    return value.ticks() - dn2cpp_dt_windows_binary_offset(value.ticks(), false,
        (static_cast<uint64_t>(value._dateData) >> 62) == 3, &ambiguous);
#else
    return dn2cpp_dt_local_binary_ticks(value);
#endif
}

int64_t dn2cpp_datetime_to_binary(Dn2CppDateTime value)
{
    if (value.kind() != 2)
        return value._dateData;
    int64_t ticks = dn2cpp_dt_binary_local_ticks(value);
    return static_cast<int64_t>((static_cast<uint64_t>(ticks) & 0x3FFFFFFFFFFFFFFFULL)
        | 0x8000000000000000ULL);
}

Dn2CppDateTime dn2cpp_datetime_from_binary(int64_t data)
{
    uint64_t word = static_cast<uint64_t>(data);
    int64_t ticks = static_cast<int64_t>(word & 0x3FFFFFFFFFFFFFFFULL);
    if ((word & 0x8000000000000000ULL) == 0)
    {
        if (ticks > DN2CPP_DT_MAX_TICKS)
            dn2cpp_throw_argument_param(DN2CPP_SR_DATE_TIME_BAD_BINARY, "dateData");
        return Dn2CppDateTime{data};
    }
    constexpr int64_t ceiling = 0x4000000000000000LL;
    bool ambiguousDaylight = false;
    if (ticks > ceiling - DN2CPP_TPD)
        ticks -= ceiling;
    if (ticks < 0 || ticks > DN2CPP_DT_MAX_TICKS)
    {
        auto boundary = dn2cpp_datetime_pack(ticks < 0 ? 0 : DN2CPP_DT_MAX_TICKS, 2);
        ticks += boundary.ticks() - dn2cpp_dt_binary_local_ticks(boundary);
    }
    else
    {
#if defined(_WIN32)
        ticks += dn2cpp_dt_windows_binary_offset(ticks, true, false, &ambiguousDaylight);
#else
        int64_t secs = (ticks - DN2CPP_UNIX_EPOCH_TICKS) / DN2CPP_TPS;
        if (ticks < DN2CPP_UNIX_EPOCH_TICKS && (ticks - DN2CPP_UNIX_EPOCH_TICKS) % DN2CPP_TPS != 0)
            secs--;
        std::tm local{};
        dn2cpp_pal_localtime(secs, &local);
        if (local.tm_isdst > 0)
        {
            auto standard = local;
            standard.tm_isdst = 0;
            int64_t otherSeconds = dn2cpp_pal_mktime_local(&standard);
            std::tm otherClock{};
            dn2cpp_pal_localtime(otherSeconds, &otherClock);
            ambiguousDaylight = otherSeconds != secs && dn2cpp_dt_same_clock(local, otherClock);
        }
        int64_t offset = dn2cpp_dt_tm_ticks(local) - (DN2CPP_UNIX_EPOCH_TICKS + secs * DN2CPP_TPS);
        ticks += dn2cpp_dt_range_end_utc_offset(ticks, secs, dn2cpp_dt_binary_zone_offset(offset),
            &ambiguousDaylight);
#endif
    }
    if (ticks < 0)
        ticks += DN2CPP_TPD;
    if (static_cast<uint64_t>(ticks) > static_cast<uint64_t>(DN2CPP_DT_MAX_TICKS))
        dn2cpp_throw_argument_param(DN2CPP_SR_DATE_TIME_BAD_BINARY, "dateData");
    return dn2cpp_dt_word(ticks, ambiguousDaylight ? 3 : 2);
}

// ---- System.DateTimeOffset ----
// Ticks at the Unix epoch in *seconds* / *milliseconds* (from the .NET epoch), used by the
// Unix-time conversions (matches DateTimeOffset.UnixEpochSeconds / UnixEpochMilliseconds).
static const int64_t DN2CPP_UNIX_EPOCH_SECONDS = DN2CPP_UNIX_EPOCH_TICKS / DN2CPP_TPS; // 62135596800
static const int64_t DN2CPP_UNIX_EPOCH_MILLIS  = DN2CPP_UNIX_EPOCH_TICKS / DN2CPP_TPMS; // 62135596800000

Dn2CppDateTimeOffset dn2cpp_datetimeoffset_make(int64_t clockTicks, int32_t offsetMinutes)
{ return Dn2CppDateTimeOffset{ clockTicks, offsetMinutes }; }
int32_t dn2cpp_datetimeoffset_validate_offset(Dn2CppTimeSpan offset)
{
    int64_t minutes = offset.ticks / DN2CPP_TPM;
    if (offset.ticks != minutes * DN2CPP_TPM)
        dn2cpp_throw_argument_param(DN2CPP_SR_OFFSET_PRECISION, "offset");
    if (minutes < -840 || minutes > 840)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_OFFSET_OUT_OF_RANGE, "offset");
    return static_cast<int32_t>(minutes);
}
static int64_t dn2cpp_dto_validate_utc_ticks(int64_t clockTicks, int64_t offsetTicks)
{
    uint64_t utcTicks = static_cast<uint64_t>(clockTicks) - static_cast<uint64_t>(offsetTicks);
    if (utcTicks > static_cast<uint64_t>(DN2CPP_DT_MAX_TICKS))
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_UTC_OUT_OF_RANGE, "offset");
    return static_cast<int64_t>(utcTicks);
}
Dn2CppDateTime dn2cpp_datetimeoffset_validate_date(Dn2CppDateTime clock, Dn2CppTimeSpan offset)
{
    return dn2cpp_datetime_pack(dn2cpp_dto_validate_utc_ticks(clock.ticks(), offset.ticks), 0);
}
static Dn2CppDateTimeOffset dn2cpp_dto_validate_date(int64_t clockTicks, int32_t offsetMinutes)
{
    dn2cpp_dto_validate_utc_ticks(clockTicks, static_cast<int64_t>(offsetMinutes) * DN2CPP_TPM);
    return Dn2CppDateTimeOffset{ clockTicks, offsetMinutes };
}
Dn2CppDateTimeOffset dn2cpp_datetimeoffset_from_ticks(int64_t clockTicks, Dn2CppTimeSpan offset)
{
    int32_t minutes = dn2cpp_datetimeoffset_validate_offset(offset);
    Dn2CppDateTime clock = dn2cpp_datetime_from_ticks(clockTicks, 0);
    return dn2cpp_dto_validate_date(clock.ticks(), minutes);
}
Dn2CppDateTimeOffset dn2cpp_datetimeoffset_from_parts(int32_t y, int32_t mo, int32_t d,
    int32_t h, int32_t mi, int32_t s, int32_t ms, int32_t hasMs, Dn2CppTimeSpan offset)
{
    int32_t minutes = dn2cpp_datetimeoffset_validate_offset(offset);
    Dn2CppDateTime clock = dn2cpp_datetime_ymdhms(y, mo, d, h, mi, s, 0);
    Dn2CppDateTimeOffset result = dn2cpp_dto_validate_date(clock.ticks(), minutes);
    if (hasMs != 0)
    {
        if (static_cast<uint32_t>(ms) >= 1000u)
        {
            Dn2CppString* range[2] = { dn2cpp_format_int(0, 4, nullptr), dn2cpp_format_int(999, 4, nullptr) };
            dn2cpp_throw_argument_sr(&dn2cpp_argument_out_of_range_exception_type, DN2CPP_SR_RANGE,
                "millisecond", range, 2);
        }
        result.ticks += static_cast<int64_t>(ms) * DN2CPP_TPMS;
    }
    return result;
}
// new DateTimeOffset(DateTime) / implicit operator: the offset comes from the Kind. Utc -> 0;
// Local/Unspecified -> the host offset for that wall-clock instant. The clock ticks are the
// DateTime's ticks as-is.
Dn2CppDateTimeOffset dn2cpp_datetimeoffset_from_datetime(Dn2CppDateTime dt)
{
    int32_t off = dt.kind() == 1 ? 0 : dn2cpp_local_offset_minutes(dt);
    return dn2cpp_dto_validate_date(dt.ticks(), off);
}
// new DateTimeOffset(DateTime, TimeSpan): Kind consistency precedes offset precision and
// range checks, then the UTC instant is validated against the DateTime tick range.
Dn2CppDateTimeOffset dn2cpp_datetimeoffset_from_dt_offset(Dn2CppDateTime dt, Dn2CppTimeSpan offset)
{
    if (dt.kind() == 1 && offset.ticks != 0)
        dn2cpp_throw_argument_param(DN2CPP_SR_OFFSET_UTC_MISMATCH, "offset");
    if (dt.kind() == 2
        && offset.ticks != static_cast<int64_t>(dn2cpp_local_offset_minutes(dt)) * DN2CPP_TPM)
        dn2cpp_throw_argument_param(DN2CPP_SR_OFFSET_LOCAL_MISMATCH, "offset");
    int32_t minutes = dn2cpp_datetimeoffset_validate_offset(offset);
    return dn2cpp_dto_validate_date(dt.ticks(), minutes);
}
// ToOffset(TimeSpan): same instant, a new offset. The new clock is the UTC instant shifted
// by the new offset.
Dn2CppDateTimeOffset dn2cpp_datetimeoffset_to_offset(Dn2CppDateTimeOffset d, Dn2CppTimeSpan offset)
{
    int64_t utc = d.ticks - (int64_t)d.offsetMinutes * DN2CPP_TPM;
    Dn2CppDateTime clock = dn2cpp_datetime_add_ticks(dn2cpp_datetime_pack(utc, 0), offset.ticks, "t");
    int32_t newOff = dn2cpp_datetimeoffset_validate_offset(offset);
    return dn2cpp_dto_validate_date(clock.ticks(), newOff);
}
Dn2CppDateTimeOffset dn2cpp_datetimeoffset_to_local(Dn2CppDateTimeOffset d)
{
    int64_t utc = dn2cpp_datetimeoffset_utc_ticks(d);
    int64_t offset = dn2cpp_dt_local_offset_from_utc(utc, nullptr);
    // Clamp the clock, not the instant or offset, before validating the pair.
    Dn2CppDateTime clock = dn2cpp_datetime_pack_clamped(utc + offset, 0);
    return dn2cpp_datetimeoffset_from_ticks(clock.ticks(), Dn2CppTimeSpan{offset});
}
Dn2CppDateTime dn2cpp_datetimeoffset_clock(Dn2CppDateTimeOffset d) { return dn2cpp_datetime_pack(d.ticks, 0); }
Dn2CppDateTime dn2cpp_datetimeoffset_utc(Dn2CppDateTimeOffset d)
{ return dn2cpp_datetime_pack(d.ticks - (int64_t)d.offsetMinutes * DN2CPP_TPM, 1); }
Dn2CppTimeSpan dn2cpp_datetimeoffset_offset(Dn2CppDateTimeOffset d)
{ return Dn2CppTimeSpan{ (int64_t)d.offsetMinutes * DN2CPP_TPM }; }
int64_t dn2cpp_datetimeoffset_utc_ticks(Dn2CppDateTimeOffset d)
{ return d.ticks - (int64_t)d.offsetMinutes * DN2CPP_TPM; }
// Ordering / equality are by the UTC instant, so two values for the same instant at
// different offsets compare equal (matches DateTimeOffset.CompareTo / == / Equals).
int32_t dn2cpp_datetimeoffset_cmp(Dn2CppDateTimeOffset a, Dn2CppDateTimeOffset b)
{
    int64_t ua = dn2cpp_datetimeoffset_utc_ticks(a), ub = dn2cpp_datetimeoffset_utc_ticks(b);
    return ua < ub ? -1 : (ua > ub ? 1 : 0);
}
int32_t dn2cpp_datetimeoffset_equals(Dn2CppDateTimeOffset a, Dn2CppDateTimeOffset b)
{ return dn2cpp_datetimeoffset_utc_ticks(a) == dn2cpp_datetimeoffset_utc_ticks(b) ? 1 : 0; }
// GetHashCode == UtcDateTime.GetHashCode(), so it agrees with the instant-based equality.
int32_t dn2cpp_datetimeoffset_hash(Dn2CppDateTimeOffset d)
{ return dn2cpp_datetime_hash(dn2cpp_datetimeoffset_utc(d)); }
int64_t dn2cpp_datetimeoffset_to_unix_seconds(Dn2CppDateTimeOffset d)
{ return dn2cpp_datetimeoffset_utc_ticks(d) / DN2CPP_TPS - DN2CPP_UNIX_EPOCH_SECONDS; }
int64_t dn2cpp_datetimeoffset_to_unix_millis(Dn2CppDateTimeOffset d)
{ return dn2cpp_datetimeoffset_utc_ticks(d) / DN2CPP_TPMS - DN2CPP_UNIX_EPOCH_MILLIS; }
// FromUnixTime* build a UTC value (offset 0): the clock equals the UTC instant.
Dn2CppDateTimeOffset dn2cpp_datetimeoffset_from_unix_seconds(int64_t s)
{ return Dn2CppDateTimeOffset{ s * DN2CPP_TPS + DN2CPP_UNIX_EPOCH_TICKS, 0 }; }
Dn2CppDateTimeOffset dn2cpp_datetimeoffset_from_unix_millis(int64_t ms)
{ return Dn2CppDateTimeOffset{ ms * DN2CPP_TPMS + DN2CPP_UNIX_EPOCH_TICKS, 0 }; }
// Default ToString(): invariant "MM/dd/yyyy HH:mm:ss zzz" (clock components + signed offset).
Dn2CppString* dn2cpp_datetimeoffset_to_string(Dn2CppDateTimeOffset d)
{
    int y, mo, dd; dn2cpp_dt_datepart(d.ticks, &y, &mo, &dd, nullptr);
    int64_t tod = d.ticks % DN2CPP_TPD;
    int h = (int)(tod / DN2CPP_TPH);
    int mi = (int)((tod / DN2CPP_TPM) % 60);
    int s = (int)((tod / DN2CPP_TPS) % 60);
    int32_t off = d.offsetMinutes;
    char sign = off < 0 ? '-' : '+';
    int32_t ao = off < 0 ? -off : off;
    char buf[48];
    int n = std::snprintf(buf, sizeof(buf), "%02d/%02d/%04d %02d:%02d:%02d %c%02d:%02d",
        mo, dd, y, h, mi, s, sign, ao / 60, ao % 60);
    return dn2cpp_string_from_utf8(buf, n);
}

// Invariant CalendarData aliases full ordinary/genitive/leap names, and aliases
// abbreviated ordinary/genitive names separately. Name setters remain unsupported.
// Pool by precise String[] identity, as Array.Empty does. Map nodes are not GC
// roots: pinned scanned cells own the arrays, including on Wasm.
namespace
{
struct Dn2CppDateTimeFormatPool
{
    std::mutex mutex;
    std::unordered_map<const Dn2CppTypeInfo*, Dn2CppArrayRef**> entries;
};

void dn2cpp_dtfi_init_literal_array(Dn2CppArrayRef** root, const Dn2CppTypeInfo* arrType,
    const char16_t* const* values, int32_t count)
{
    dn2cpp_gc_store_ref(root, dn2cpp_newarr_ref_t(count, arrType));
    for (int32_t i = 0; i < count; ++i)
        dn2cpp_gc_store_ref(&(*root)->data[i], reinterpret_cast<Dn2CppObject*>(
            dn2cpp_string_literal(values[i], static_cast<int32_t>(std::char_traits<char16_t>::length(values[i])))));
}

template <size_t Variants, size_t Width>
DN2CPP_FORCE_INLINE Dn2CppArrayRef* dn2cpp_dtfi_get_literal_array(Dn2CppDateTimeFormatPool& pool,
    const Dn2CppTypeInfo* arrType, int32_t index, const char16_t* const (&values)[Variants][Width],
    const int32_t* counts = nullptr)
{
    std::lock_guard<std::mutex> lock(pool.mutex);
    auto found = pool.entries.find(arrType);
    if (found != pool.entries.end())
        return found->second[index];

    auto** roots = static_cast<Dn2CppArrayRef**>(dn2cpp_alloc_pinned(Variants * sizeof(Dn2CppArrayRef*)));
    for (size_t variant = 0; variant < Variants; ++variant)
    {
        int32_t count = counts ? counts[variant] : static_cast<int32_t>(Width);
        dn2cpp_dtfi_init_literal_array(&roots[variant], arrType, values[variant], count);
    }
    pool.entries.emplace(arrType, roots);
    return roots[index];
}
}

Dn2CppArrayRef* dn2cpp_dtfi_invariant_month_names(const Dn2CppTypeInfo* arrType, bool abbreviated)
{
    static Dn2CppDateTimeFormatPool& pool = dn2cpp_never_destroyed<Dn2CppDateTimeFormatPool>();
    static const char16_t* const names[2][13] = {
        {u"January",u"February",u"March",u"April",u"May",u"June",u"July",u"August",u"September",u"October",u"November",u"December",u""},
        {u"Jan",u"Feb",u"Mar",u"Apr",u"May",u"Jun",u"Jul",u"Aug",u"Sep",u"Oct",u"Nov",u"Dec",u""}};
    return dn2cpp_dtfi_get_literal_array(pool, arrType, abbreviated ? 1 : 0, names);
}

Dn2CppArrayRef* dn2cpp_dtfi_invariant_day_names(const Dn2CppTypeInfo* arrType, int32_t width)
{
    if (static_cast<uint32_t>(width) >= 3)
        dn2cpp_throw_invalid_operation_msg("Invalid invariant day-name table");
    static Dn2CppDateTimeFormatPool& pool = dn2cpp_never_destroyed<Dn2CppDateTimeFormatPool>();
    static const char16_t* const names[3][7] = {
        {u"Sunday",u"Monday",u"Tuesday",u"Wednesday",u"Thursday",u"Friday",u"Saturday"},
        {u"Sun",u"Mon",u"Tue",u"Wed",u"Thu",u"Fri",u"Sat"},
        {u"Su",u"Mo",u"Tu",u"We",u"Th",u"Fr",u"Sa"}};
    return dn2cpp_dtfi_get_literal_array(pool, arrType, width, names);
}

static const char16_t* const s_dtInvariantPatterns[5][4] = {
    {u"yyyy MMMM"},
    {u"MM/dd/yyyy",u"yyyy-MM-dd"},
    {u"dddd, dd MMMM yyyy"},
    {u"HH:mm",u"hh:mm tt",u"H:mm",u"h:mm tt"},
    {u"HH:mm:ss"}};
static constexpr int32_t s_dtInvariantPatternCounts[5] = {1, 2, 1, 4, 1};

Dn2CppArrayRef* dn2cpp_dtfi_invariant_patterns(const Dn2CppTypeInfo* arrType, int32_t kind)
{
    if (static_cast<uint32_t>(kind) >= 5)
        dn2cpp_throw_invalid_operation_msg("Invalid invariant date/time pattern table");
    static Dn2CppDateTimeFormatPool& pool = dn2cpp_never_destroyed<Dn2CppDateTimeFormatPool>();
    return dn2cpp_dtfi_get_literal_array(pool, arrType, kind, s_dtInvariantPatterns, s_dtInvariantPatternCounts);
}

Dn2CppArrayRef* dn2cpp_dtfi_invariant_abbrev_day_names(const Dn2CppTypeInfo* arrType)
{
    static const char* const names[7] = {"Sun","Mon","Tue","Wed","Thu","Fri","Sat"};
    Dn2CppArrayRef* a = dn2cpp_newarr_ref_t(7, arrType);
    for (int32_t i = 0; i < 7; i++)
        dn2cpp_gc_store_ref(&a->data[i], reinterpret_cast<Dn2CppObject*>(
            dn2cpp_string_from_utf8(names[i], static_cast<int32_t>(std::strlen(names[i])))));
    return a;
}

// ISpanFormattable write of an already-formatted string into a char span: fits ->
// copy + set *written + return 1; too short -> leave the span untouched, *written = 0,
// return 0 (the .NET TryFormat contract). Backs DateTimeOffset.TryFormat's span overload.
int32_t dn2cpp_string_try_copy_to_span(Dn2CppString* s, char16_t* dest, int32_t destLen, int32_t* written)
{
    int32_t n = (s != nullptr) ? s->length : 0;
    if (n > destLen)
    {
        if (written != nullptr) *written = 0;
        return 0;
    }
    for (int32_t i = 0; i < n; i++)
        dest[i] = s->chars[i];
    if (written != nullptr) *written = n;
    return 1;
}

// The IUtf8SpanFormattable sibling of the above: the same TryFormat contract over a
// UTF-8 destination. Transcoding goes through dn2cpp_utf16_to_utf8 — sized first, then
// written — because a per-code-unit encode would emit a surrogate PAIR as two 3-byte
// sequences (CESU-8, not UTF-8) and would also over-estimate the size, refusing spans
// .NET fills. That helper folds a lone surrogate to U+FFFD, as Encoding.UTF8 does.
int32_t dn2cpp_string_try_copy_to_utf8_span(Dn2CppString* s, uint8_t* dest, int32_t destLen, int32_t* written)
{
    if (s == nullptr)
    {
        if (written != nullptr) *written = 0;
        return 1;
    }
    int32_t utf8Len = dn2cpp_utf16_to_utf8(s->chars, s->length, nullptr, 0);
    if (utf8Len > destLen)
    {
        if (written != nullptr) *written = 0;
        return 0;
    }
    dn2cpp_utf16_to_utf8(s->chars, s->length, reinterpret_cast<char*>(dest), utf8Len);
    if (written != nullptr) *written = utf8Len;
    return 1;
}

// ---- DateTime / TimeSpan custom formatting (InvariantCulture only) ----
// Names indexed as the runtime exposes them: month 1-based, day-of-week 0=Sunday
// (matches dn2cpp_datetime_dayofweek).
static const char* const s_dtMonthFull[12] = {
    "January", "February", "March", "April", "May", "June",
    "July", "August", "September", "October", "November", "December" };
static const char* const s_dtMonthAbbr[12] = {
    "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" };
static const char* const s_dtDayFull[7] = {
    "Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday" };
static const char* const s_dtDayAbbr[7] = { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };

// Append an ASCII C-string into a char16_t output buffer at index o.
static void dn2cpp_fmt_puts(char16_t* out, int32_t& o, const char* s)
{
    while (*s != '\0') out[o++] = static_cast<char16_t>(static_cast<unsigned char>(*s++));
}
// Append `val` (>= 0) as decimal, zero-padded to at least `width` digits.
static void dn2cpp_fmt_putnum(char16_t* out, int32_t& o, int64_t val, int width)
{
    char tmp[24]; int t = 0;
    if (val == 0) tmp[t++] = '0';
    else { while (val > 0) { tmp[t++] = static_cast<char>('0' + (int)(val % 10)); val /= 10; } }
    for (int i = t; i < width; i++) out[o++] = u'0';
    for (int i = t - 1; i >= 0; i--) out[o++] = static_cast<char16_t>(tmp[i]);
}
// Append the first `k` digits (k in 1..7) of the 7-digit second fraction `frac7`.
// `trim` (the 'F' specifier) drops trailing zeros and emits nothing when all zero;
// when it emits nothing it also removes an immediately preceding '.' (a .NET quirk:
// "HH:mm:ss.FFF" on a whole second yields "...:ss", not "...:ss.").
static void dn2cpp_fmt_putfrac(char16_t* out, int32_t& o, int frac7, int k, bool trim)
{
    if (k > 7) k = 7;
    int div = 1; for (int e = 0; e < 7 - k; e++) div *= 10;
    int val = frac7 / div;
    char buf[8];
    for (int j = k - 1; j >= 0; j--) { buf[j] = static_cast<char>('0' + val % 10); val /= 10; }
    int last = k;
    if (trim) while (last > 0 && buf[last - 1] == '0') last--;
    if (trim && last == 0)
    {
        if (o > 0 && out[o - 1] == u'.') o--; // drop the now-orphaned decimal separator
        return;
    }
    for (int j = 0; j < last; j++) out[o++] = static_cast<char16_t>(buf[j]);
}

// Render a signed UTC offset for the z/zz/zzz/K specifiers (DateTimeOffset).
// width: 1='z' (sign + minimal hours), 2='zz' (sign + 2-digit hours), 3='zzz'/'K'
// (sign + HH:mm). Minutes are shown only for width 3 (matches .NET: -05:30 -> "-5"/"-05"/"-05:30").
static void dn2cpp_fmt_put_offset(char16_t* out, int32_t& o, int32_t offMin, int width)
{
    out[o++] = offMin < 0 ? u'-' : u'+';
    int32_t ao = offMin < 0 ? -offMin : offMin;
    if (width == 1) dn2cpp_fmt_putnum(out, o, ao / 60, 1);
    else if (width == 2) dn2cpp_fmt_putnum(out, o, ao / 60, 2);
    else { dn2cpp_fmt_putnum(out, o, ao / 60, 2); out[o++] = u':'; dn2cpp_fmt_putnum(out, o, ao % 60, 2); }
}

// Render a DateTime custom format pattern. Fields are pre-decomposed; `kind` is the
// DateTimeKind int (0=Unspecified, 1=Utc, 2=Local). When `hasOffset` (a DateTimeOffset
// value), z/zz/zzz/K render `offMin`; otherwise z renders the no-tz-model zero and
// K renders the Kind tag (DateTime, no time-zone offset to apply).
static void dn2cpp_dt_format_custom(const char16_t* p, int32_t n,
    int y, int mo, int d, int dow, int h24, int mi, int s, int frac7, int kind,
    int32_t offMin, bool hasOffset,
    char16_t* out, int32_t& o)
{
    int i = 0;
    while (i < n)
    {
        char16_t c = p[i];
        if (c == u'\'' || c == u'"') // quoted literal run
        {
            char16_t q = c; i++;
            while (i < n && p[i] != q) out[o++] = p[i++];
            if (i < n) i++; // closing quote
            continue;
        }
        if (c == u'\\') { i++; if (i < n) out[o++] = p[i++]; continue; } // escape next char
        if (c == u'%') { i++; continue; } // force single custom specifier (no-op here)
        int cnt = 1;
        while (i + cnt < n && p[i + cnt] == c) cnt++;
        bool handled = true;
        switch (c)
        {
            case u'd':
                if (cnt == 1) dn2cpp_fmt_putnum(out, o, d, 1);
                else if (cnt == 2) dn2cpp_fmt_putnum(out, o, d, 2);
                else if (cnt == 3) dn2cpp_fmt_puts(out, o, s_dtDayAbbr[dow]);
                else dn2cpp_fmt_puts(out, o, s_dtDayFull[dow]);
                break;
            case u'M':
                if (cnt == 1) dn2cpp_fmt_putnum(out, o, mo, 1);
                else if (cnt == 2) dn2cpp_fmt_putnum(out, o, mo, 2);
                else if (cnt == 3) dn2cpp_fmt_puts(out, o, s_dtMonthAbbr[mo - 1]);
                else dn2cpp_fmt_puts(out, o, s_dtMonthFull[mo - 1]);
                break;
            case u'y':
                dn2cpp_fmt_putnum(out, o, cnt <= 2 ? y % 100 : y, cnt == 1 ? 1 : cnt);
                break;
            case u'H': dn2cpp_fmt_putnum(out, o, h24, cnt >= 2 ? 2 : 1); break;
            case u'h': { int h12 = h24 % 12; if (h12 == 0) h12 = 12; dn2cpp_fmt_putnum(out, o, h12, cnt >= 2 ? 2 : 1); break; }
            case u'm': dn2cpp_fmt_putnum(out, o, mi, cnt >= 2 ? 2 : 1); break;
            case u's': dn2cpp_fmt_putnum(out, o, s, cnt >= 2 ? 2 : 1); break;
            case u'f': dn2cpp_fmt_putfrac(out, o, frac7, cnt, false); break;
            case u'F': dn2cpp_fmt_putfrac(out, o, frac7, cnt, true); break;
            case u't':
                if (cnt == 1) out[o++] = (h24 < 12) ? u'A' : u'P';
                else dn2cpp_fmt_puts(out, o, (h24 < 12) ? "AM" : "PM");
                break;
            case u'g': dn2cpp_fmt_puts(out, o, "A.D."); break;
            case u'K': // DateTimeOffset: the offset as +HH:mm. DateTime: the Kind tag.
                if (hasOffset) dn2cpp_fmt_put_offset(out, o, offMin, 3);
                else if (kind == 1) out[o++] = u'Z';
                else if (kind == 2) dn2cpp_fmt_puts(out, o, "+00:00");
                break;
            case u'z': // DateTimeOffset: the value's offset. DateTime: zero (no tz model).
                if (hasOffset) dn2cpp_fmt_put_offset(out, o, offMin, cnt == 1 ? 1 : (cnt == 2 ? 2 : 3));
                else if (cnt == 1) dn2cpp_fmt_puts(out, o, "+0");
                else if (cnt == 2) dn2cpp_fmt_puts(out, o, "+00");
                else dn2cpp_fmt_puts(out, o, "+00:00");
                break;
            case u':': out[o++] = u':'; break; // invariant time separator
            case u'/': out[o++] = u'/'; break; // invariant date separator
            default: handled = false; break;
        }
        if (handled) i += cnt;
        else { out[o++] = c; i++; } // literal pass-through
    }
}

// Standard single-char specifier -> its InvariantCulture pattern, or nullptr if the
// char is not a recognized standard specifier (caller throws FormatException).
static const char* dn2cpp_dt_standard_pattern(char16_t c)
{
    switch (c)
    {
        case u'd': return "MM/dd/yyyy";
        case u'D': return "dddd, dd MMMM yyyy";
        case u'f': return "dddd, dd MMMM yyyy HH:mm";
        case u'F': return "dddd, dd MMMM yyyy HH:mm:ss";
        case u'g': return "MM/dd/yyyy HH:mm";
        case u'G': return "MM/dd/yyyy HH:mm:ss";
        case u'M': case u'm': return "MMMM dd";
        case u'O': case u'o': return "yyyy-MM-ddTHH:mm:ss.fffffffK";
        case u'R': case u'r': return "ddd, dd MMM yyyy HH:mm:ss 'GMT'";
        case u's': return "yyyy-MM-ddTHH:mm:ss";
        case u't': return "HH:mm";
        case u'T': return "HH:mm:ss";
        case u'u': return "yyyy-MM-dd HH:mm:ssZ";
        case u'Y': case u'y': return "yyyy MMMM";
        default: return nullptr; // 'U' (UTC conversion) is a carve-out -> FormatException
    }
}

static Dn2CppString* dn2cpp_datetime_format_pattern(Dn2CppDateTime a, const char16_t* pat, int32_t plen,
                                                   bool localRoundtrip = false)
{
    int y, mo, d; dn2cpp_dt_datepart(a.ticks(), &y, &mo, &d, nullptr);
    int dow = (int)((a.ticks() / DN2CPP_TPD + 1) % 7);
    int64_t tod = a.ticks() % DN2CPP_TPD;
    int h = (int)(tod / DN2CPP_TPH);
    int mi = (int)((tod / DN2CPP_TPM) % 60);
    int s = (int)((tod / DN2CPP_TPS) % 60);
    int frac7 = (int)(a.ticks() % DN2CPP_TPS);

    // Each pattern char expands to at most 9 output chars (full month/day names);
    // 12x + a slack constant is a safe upper bound, then we trim length to o.
    int32_t cap = plen * 12 + 64;
    char16_t* out; Dn2CppString* res = dn2cpp_string_alloc(&out, cap);
    int32_t o = 0;
    int32_t offset = localRoundtrip ? dn2cpp_local_offset_minutes(a) : 0;
    dn2cpp_dt_format_custom(pat, plen, y, mo, d, dow, h, mi, s, frac7, a.kind(), offset, localRoundtrip, out, o);
    res->length = static_cast<Dn2CppLength>(o); out[o] = u'\0';
    return res;
}

Dn2CppString* dn2cpp_datetime_format(Dn2CppDateTime a, Dn2CppString* fmt)
{
    // null/empty -> the "G" pattern; a single char -> its standard pattern; otherwise
    // the string is a custom format. Standard patterns are short ASCII, copied to a
    // char16_t buffer so the one custom renderer serves every case.
    const char16_t* pat; int32_t plen;
    char16_t patbuf[48];
    if (fmt == nullptr || fmt->length <= 1)
    {
        const char* sp;
        if (fmt == nullptr || fmt->length == 0) sp = "MM/dd/yyyy HH:mm:ss";
        else
        {
            sp = dn2cpp_dt_standard_pattern(fmt->chars[0]);
            if (sp == nullptr) dn2cpp_throw_format();
        }
        int32_t j = 0;
        while (sp[j] != '\0') { patbuf[j] = static_cast<char16_t>(static_cast<unsigned char>(sp[j])); j++; }
        pat = patbuf; plen = j;
    }
    else { pat = fmt->chars; plen = fmt->length; }

    return dn2cpp_datetime_format_pattern(a, pat, plen);
}

// Visit the invariant patterns in the same order as DateTimeFormatInfo.
template <class EmitPattern>
static void dn2cpp_datetime_visit_formats(char16_t format, EmitPattern emit)
{
    int date = -1, time = -1;
    switch (format)
    {
        case u'd': date = 1; break;
        case u'D': date = 2; break;
        case u'f': date = 2; time = 3; break;
        case u'F': case u'U': date = 2; time = 4; break;
        case u'g': date = 1; time = 3; break;
        case u'G': date = 1; time = 4; break;
        case u't': time = 3; break;
        case u'T': time = 4; break;
        case u'y': case u'Y': date = 0; break;
        default:
            if (!format || !dn2cpp_dt_standard_pattern(format))
                dn2cpp_throw_sr0(&dn2cpp_format_exception_type, DN2CPP_SR_FORMAT_INVALID_STRING);
            emit(format, nullptr, nullptr);
            return;
    }
    for (int d = 0; d < (date < 0 ? 1 : s_dtInvariantPatternCounts[date]); ++d)
        for (int t = 0; t < (time < 0 ? 1 : s_dtInvariantPatternCounts[time]); ++t)
            emit(format, date < 0 ? nullptr : s_dtInvariantPatterns[date][d],
                         time < 0 ? nullptr : s_dtInvariantPatterns[time][t]);
}

Dn2CppArrayRef* dn2cpp_datetime_get_formats(Dn2CppDateTime a, int32_t format, const Dn2CppTypeInfo* arrType)
{
    static constexpr char16_t all[] = u"dDfFgGmMoOrRstTuUyY";
    auto visit = [&](auto emit) {
        if (format >= 0) dn2cpp_datetime_visit_formats(static_cast<char16_t>(format), emit);
        else for (char16_t f : all) if (f) dn2cpp_datetime_visit_formats(f, emit);
    };

    int32_t count = 0;
    visit([&](char16_t, const char16_t*, const char16_t*) { ++count; });
    auto* result = dn2cpp_newarr_ref_t(count, arrType);
    int32_t i = 0;
    visit([&](char16_t f, const char16_t* date, const char16_t* time) {
        char16_t pattern[64]; // All patterns come from the bounded invariant tables above.
        int32_t len = 0;
        if (!date && !time)
        {
            for (auto* p = dn2cpp_dt_standard_pattern(f); *p; ++p)
                pattern[len++] = static_cast<unsigned char>(*p);
        }
        else
        {
            for (auto* p = date; p && *p; ++p) pattern[len++] = *p;
            if (date && time) pattern[len++] = u' ';
            for (auto* p = time; p && *p; ++p) pattern[len++] = *p;
        }
        auto* value = dn2cpp_datetime_format_pattern(f == u'U' ? dn2cpp_datetime_to_universal(a) : a,
            pattern, len, (f == u'O' || f == u'o') && a.kind() == 2);
        dn2cpp_gc_store_ref(&result->data[i++], reinterpret_cast<Dn2CppObject*>(value));
    });
    return result;
}

// DateTimeOffset ToString(format). Every standard specifier and custom format
// renders the *clock* components (with the value's offset shown by z/zz/zzz/K); the
// universal specifiers 'R'/'r'/'u' render the *UTC* instant (their patterns carry a
// literal 'GMT'/'Z'). null/empty -> the default invariant ToString.
Dn2CppString* dn2cpp_datetimeoffset_format(Dn2CppDateTimeOffset d, Dn2CppString* fmt)
{
    if (fmt == nullptr || fmt->length == 0)
        return dn2cpp_datetimeoffset_to_string(d);

    Dn2CppDateTime src = dn2cpp_datetimeoffset_clock(d); // clock (Kind=Unspecified) by default
    bool universal = false;
    const char16_t* pat; int32_t plen; char16_t patbuf[48];
    if (fmt->length == 1)
    {
        char16_t fc = fmt->chars[0];
        if (fc == u'R' || fc == u'r' || fc == u'u') { src = dn2cpp_datetimeoffset_utc(d); universal = true; }
        const char* sp = dn2cpp_dt_standard_pattern(fc);
        if (sp == nullptr) dn2cpp_throw_format();
        int32_t j = 0;
        while (sp[j] != '\0') { patbuf[j] = static_cast<char16_t>(static_cast<unsigned char>(sp[j])); j++; }
        pat = patbuf; plen = j;
    }
    else { pat = fmt->chars; plen = fmt->length; }

    int y, mo, dd; dn2cpp_dt_datepart(src.ticks(), &y, &mo, &dd, nullptr);
    int dow = (int)((src.ticks() / DN2CPP_TPD + 1) % 7);
    int64_t tod = src.ticks() % DN2CPP_TPD;
    int h = (int)(tod / DN2CPP_TPH);
    int mi = (int)((tod / DN2CPP_TPM) % 60);
    int s = (int)((tod / DN2CPP_TPS) % 60);
    int frac7 = (int)(src.ticks() % DN2CPP_TPS);
    int32_t cap = plen * 12 + 64;
    char16_t* out; Dn2CppString* res = dn2cpp_string_alloc(&out, cap);
    int32_t o = 0;
    // For the universal specifiers the pattern uses a literal 'Z'/'GMT', so no z/K offset
    // is rendered (hasOffset=false); every other case shows the value's offset.
    dn2cpp_dt_format_custom(pat, plen, y, mo, dd, dow, h, mi, s, frac7, 0, d.offsetMinutes, !universal, out, o);
    res->length = static_cast<Dn2CppLength>(o); out[o] = u'\0';
    return res;
}

// TimeSpan "g"/"G": split the signed value, take each component's magnitude (avoids
// overflow at MinValue), then render. "g" = [-][d:]h:mm:ss[.FFFFFFF] (minimal hours,
// days/fraction omitted when zero); "G" = [-]d:hh:mm:ss.fffffff (always shown).
static Dn2CppString* dn2cpp_ts_format_general(Dn2CppTimeSpan a, bool longForm)
{
    int64_t ticks = a.ticks;
    bool neg = ticks < 0;
    int64_t days = ticks / DN2CPP_TPD; int64_t rem = ticks % DN2CPP_TPD;
    int h = (int)(rem / DN2CPP_TPH); rem %= DN2CPP_TPH;
    int mi = (int)(rem / DN2CPP_TPM); rem %= DN2CPP_TPM;
    int s = (int)(rem / DN2CPP_TPS);
    int frac = (int)(rem % DN2CPP_TPS);
    if (days < 0) days = -days;
    if (h < 0) h = -h; if (mi < 0) mi = -mi; if (s < 0) s = -s; if (frac < 0) frac = -frac;
    char16_t out[48]; int32_t o = 0;
    if (neg) out[o++] = u'-';
    if (longForm)
    {
        dn2cpp_fmt_putnum(out, o, days, 1); out[o++] = u':';
        dn2cpp_fmt_putnum(out, o, h, 2); out[o++] = u':';
        dn2cpp_fmt_putnum(out, o, mi, 2); out[o++] = u':';
        dn2cpp_fmt_putnum(out, o, s, 2);
        out[o++] = u'.'; dn2cpp_fmt_putfrac(out, o, frac, 7, false);
    }
    else
    {
        if (days != 0) { dn2cpp_fmt_putnum(out, o, days, 1); out[o++] = u':'; }
        dn2cpp_fmt_putnum(out, o, h, 1); out[o++] = u':';
        dn2cpp_fmt_putnum(out, o, mi, 2); out[o++] = u':';
        dn2cpp_fmt_putnum(out, o, s, 2);
        if (frac != 0) { out[o++] = u'.'; dn2cpp_fmt_putfrac(out, o, frac, 7, true); }
    }
    return dn2cpp_string_from_chars(out, o);
}

// TimeSpan custom format. Components are magnitudes (no automatic sign, matching
// .NET): d (days, dd.. zero-padded), h/hh, m/mm, s/ss, f/F (fraction), ' " quotes,
// \ escape, % single-specifier, : separator.
static Dn2CppString* dn2cpp_ts_format_custom(Dn2CppTimeSpan a, const char16_t* p, int32_t n)
{
    int64_t ticks = a.ticks;
    int64_t days = ticks / DN2CPP_TPD; int64_t rem = ticks % DN2CPP_TPD;
    int h = (int)(rem / DN2CPP_TPH); rem %= DN2CPP_TPH;
    int mi = (int)(rem / DN2CPP_TPM); rem %= DN2CPP_TPM;
    int s = (int)(rem / DN2CPP_TPS);
    int frac = (int)(rem % DN2CPP_TPS);
    if (days < 0) days = -days;
    if (h < 0) h = -h; if (mi < 0) mi = -mi; if (s < 0) s = -s; if (frac < 0) frac = -frac;
    int32_t cap = n * 12 + 32;
    char16_t* out; Dn2CppString* res = dn2cpp_string_alloc(&out, cap);
    int32_t o = 0, i = 0;
    while (i < n)
    {
        char16_t c = p[i];
        if (c == u'\'' || c == u'"') { char16_t q = c; i++; while (i < n && p[i] != q) out[o++] = p[i++]; if (i < n) i++; continue; }
        if (c == u'\\') { i++; if (i < n) out[o++] = p[i++]; continue; }
        if (c == u'%') { i++; continue; }
        int cnt = 1;
        while (i + cnt < n && p[i + cnt] == c) cnt++;
        bool handled = true;
        switch (c)
        {
            case u'd': dn2cpp_fmt_putnum(out, o, days, cnt > 8 ? 8 : cnt); break;
            case u'h': dn2cpp_fmt_putnum(out, o, h, cnt >= 2 ? 2 : 1); break;
            case u'm': dn2cpp_fmt_putnum(out, o, mi, cnt >= 2 ? 2 : 1); break;
            case u's': dn2cpp_fmt_putnum(out, o, s, cnt >= 2 ? 2 : 1); break;
            case u'f': dn2cpp_fmt_putfrac(out, o, frac, cnt, false); break;
            case u'F': dn2cpp_fmt_putfrac(out, o, frac, cnt, true); break;
            case u':': out[o++] = u':'; break;
            default: handled = false; break;
        }
        if (handled) i += cnt;
        else { out[o++] = c; i++; }
    }
    res->length = static_cast<Dn2CppLength>(o); out[o] = u'\0';
    return res;
}

Dn2CppString* dn2cpp_timespan_format(Dn2CppTimeSpan a, Dn2CppString* fmt)
{
    if (fmt == nullptr || fmt->length == 0)
        return dn2cpp_timespan_to_string(a); // null/empty == "c"
    if (fmt->length == 1)
    {
        char16_t c = fmt->chars[0];
        if (c == u'c' || c == u't' || c == u'T') return dn2cpp_timespan_to_string(a);
        if (c == u'g') return dn2cpp_ts_format_general(a, false);
        if (c == u'G') return dn2cpp_ts_format_general(a, true);
        dn2cpp_throw_format();
    }
    return dn2cpp_ts_format_custom(a, fmt->chars, fmt->length);
}

// ---- DateTime / TimeSpan parsing (InvariantCulture only) ----
// Read up to `maxDigits` consecutive ASCII digits from p[i..n); advance i; return the
// value and the digit count via *count (0 = no digit at i).
static int64_t dn2cpp_parse_digits(const char16_t* p, int n, int& i, int maxDigits, int& count)
{
    int64_t v = 0; count = 0;
    while (i < n && count < maxDigits && p[i] >= u'0' && p[i] <= u'9')
    { v = v * 10 + (p[i] - u'0'); i++; count++; }
    return v;
}
// Case-insensitive (ASCII) match of `name` at in[ii..]; on success advance ii.
static bool dn2cpp_ci_match(const char16_t* in, int inLen, int& ii, const char* name)
{
    int k = ii, j = 0;
    while (name[j] != '\0')
    {
        if (k >= inLen) return false;
        char16_t a = in[k];
        char16_t au = (a >= u'a' && a <= u'z') ? (char16_t)(a - 32) : a;
        char nc = name[j];
        char16_t ncu = (char16_t)(unsigned char)((nc >= 'a' && nc <= 'z') ? nc - 32 : nc);
        if (au != ncu) return false;
        k++; j++;
    }
    ii = k;
    return true;
}
static int dn2cpp_match_month(const char16_t* in, int inLen, int& ii, bool full)
{
    const char* const* tab = full ? s_dtMonthFull : s_dtMonthAbbr;
    for (int m = 0; m < 12; m++) { int k = ii; if (dn2cpp_ci_match(in, inLen, k, tab[m])) { ii = k; return m + 1; } }
    return 0;
}
static int dn2cpp_match_day(const char16_t* in, int inLen, int& ii, bool full)
{
    const char* const* tab = full ? s_dtDayFull : s_dtDayAbbr;
    for (int w = 0; w < 7; w++) { int k = ii; if (dn2cpp_ci_match(in, inLen, k, tab[w])) { ii = k; return w; } }
    return -1;
}
// Parse a numeric UTC offset [+-]HH[[:]mm] at in[ii..) into signed minutes; on
// success advance ii and set *offMin. Does NOT handle 'Z' (the caller checks that first).
// Returns false if there's no leading +/- or the hour digits are missing/out of range.
static bool dn2cpp_parse_offset_token(const char16_t* in, int n, int& ii, int32_t* offMin)
{
    if (ii >= n || (in[ii] != u'+' && in[ii] != u'-')) return false;
    int sign = (in[ii] == u'-') ? -1 : 1; ii++;
    int c; int hh = (int)dn2cpp_parse_digits(in, n, ii, 2, c); if (c == 0) return false;
    int mm = 0;
    if (ii < n && in[ii] == u':') { ii++; mm = (int)dn2cpp_parse_digits(in, n, ii, 2, c); if (c == 0) return false; }
    else if (ii < n && in[ii] >= u'0' && in[ii] <= u'9') { mm = (int)dn2cpp_parse_digits(in, n, ii, 2, c); if (c == 0) return false; }
    if (hh > 14 || mm > 59) return false;
    *offMin = sign * (hh * 60 + mm);
    return true;
}

// TimeSpan general invariant parse: [ws][-]{ d | [d.]hh:mm[:ss[.fffffff]] }[ws].
bool dn2cpp_timespan_try_parse(Dn2CppString* s, Dn2CppTimeSpan* out)
{
    if (s == nullptr) return false;
    const char16_t* p = s->chars;
    int i = 0, e = s->length;
    while (i < e && (p[i] == u' ' || p[i] == u'\t')) i++;
    while (e > i && (p[e - 1] == u' ' || p[e - 1] == u'\t')) e--;
    if (i >= e) return false;
    bool neg = false;
    if (p[i] == u'-') { neg = true; i++; } else if (p[i] == u'+') i++;
    if (i >= e) return false;
    int colon = -1;
    for (int k = i; k < e; k++) if (p[k] == u':') { colon = k; break; }
    int64_t days = 0, hh = 0, mm = 0, ss = 0, frac = 0;
    int c;
    if (colon == -1)
    {
        days = dn2cpp_parse_digits(p, e, i, 8, c);
        if (c == 0 || i != e) return false;
    }
    else
    {
        int dot = -1;
        for (int k = i; k < colon; k++) if (p[k] == u'.') { dot = k; break; }
        if (dot != -1)
        {
            days = dn2cpp_parse_digits(p, dot, i, 8, c);
            if (c == 0 || i != dot) return false;
            i = dot + 1;
        }
        hh = dn2cpp_parse_digits(p, e, i, 2, c); if (c == 0) return false;
        if (i >= e || p[i] != u':') return false; i++;
        mm = dn2cpp_parse_digits(p, e, i, 2, c); if (c == 0) return false;
        if (i < e && p[i] == u':')
        {
            i++;
            ss = dn2cpp_parse_digits(p, e, i, 2, c); if (c == 0) return false;
            if (i < e && p[i] == u'.')
            {
                i++;
                int fc; int64_t fv = dn2cpp_parse_digits(p, e, i, 7, fc); if (fc == 0) return false;
                for (int z = fc; z < 7; z++) fv *= 10;
                frac = fv;
            }
        }
        if (i != e) return false;
        if (hh > 23 || mm > 59 || ss > 59) return false;
    }
    int64_t ticks = days * DN2CPP_TPD + hh * DN2CPP_TPH + mm * DN2CPP_TPM + ss * DN2CPP_TPS + frac;
    out->ticks = neg ? -ticks : ticks;
    return true;
}

// TimeSpan custom-format parse (inverse of dn2cpp_ts_format_custom): d/h/m/s/f/F,
// ' " quotes, \ escape, % single-specifier, literals.
static bool dn2cpp_ts_parse_custom(const char16_t* p, int pn, const char16_t* in, int inLen, Dn2CppTimeSpan* out)
{
    int fi = 0, ii = 0, c;
    int64_t days = 0, hh = 0, mm = 0, ss = 0, frac = 0;
    while (fi < pn)
    {
        char16_t ch = p[fi];
        if (ch == u'\'' || ch == u'"') { char16_t q = ch; fi++; while (fi < pn && p[fi] != q) { if (ii >= inLen || in[ii] != p[fi]) return false; ii++; fi++; } if (fi < pn) fi++; continue; }
        if (ch == u'\\') { fi++; if (fi < pn) { if (ii >= inLen || in[ii] != p[fi]) return false; ii++; fi++; } continue; }
        if (ch == u'%') { fi++; continue; }
        int cnt = 1; while (fi + cnt < pn && p[fi + cnt] == ch) cnt++;
        switch (ch)
        {
            case u'd': days = dn2cpp_parse_digits(in, inLen, ii, 8, c); if (c == 0) return false; break;
            case u'h': hh = dn2cpp_parse_digits(in, inLen, ii, 2, c); if (c == 0) return false; break;
            case u'm': mm = dn2cpp_parse_digits(in, inLen, ii, 2, c); if (c == 0) return false; break;
            case u's': ss = dn2cpp_parse_digits(in, inLen, ii, 2, c); if (c == 0) return false; break;
            case u'f': case u'F':
            {
                int fc; int64_t fv = dn2cpp_parse_digits(in, inLen, ii, cnt > 7 ? 7 : cnt, fc);
                if (ch == u'f' && fc == 0) return false;
                for (int z = fc; z < 7; z++) fv *= 10;
                frac = fv;
                break;
            }
            case u'.':
                // A '.' whose fraction is absent from the input is elided together
                // with its 'F' run: one format char after the '.' skips
                // unconditionally, then an 'F' must stand right there, so ".FF" /
                // "..FFF" elide while ".F" / "...FFF" fail. Dots match 1:1.
                if (ii < inLen && in[ii] == u'.') { ii++; fi++; continue; }
                if (fi + 2 < pn && p[fi + 2] == u'F')
                { fi += 2; while (fi < pn && p[fi] == u'F') fi++; continue; }
                return false;
            default:
                if (ii >= inLen || in[ii] != ch) return false; ii++; fi += cnt; continue;
        }
        fi += cnt;
    }
    if (ii != inLen) return false;
    if (hh > 23 || mm > 59 || ss > 59) return false;
    out->ticks = days * DN2CPP_TPD + hh * DN2CPP_TPH + mm * DN2CPP_TPM + ss * DN2CPP_TPS + frac;
    return true;
}

bool dn2cpp_timespan_try_parse_exact(Dn2CppString* s, Dn2CppString* fmt, Dn2CppTimeSpan* out)
{
    if (s == nullptr || fmt == nullptr) return false;
    if (fmt->length == 1)
    {
        char16_t c = fmt->chars[0];
        // c/t/T (constant) and g/G general all read the general invariant form here.
        if (c == u'c' || c == u't' || c == u'T' || c == u'g' || c == u'G')
            return dn2cpp_timespan_try_parse(s, out);
        return false;
    }
    return dn2cpp_ts_parse_custom(fmt->chars, fmt->length, s->chars, s->length, out);
}

// .NET answers a null input and a malformed one with DIFFERENT exception types --
// ArgumentNullException for null, FormatException for a string that does not
// parse -- and try_parse reports only that it failed, so the two are told apart
// here rather than through it.
Dn2CppTimeSpan dn2cpp_timespan_parse(Dn2CppString* s)
{
    if (s == nullptr) dn2cpp_throw_argument_null_param("input");
    Dn2CppTimeSpan r;
    if (!dn2cpp_timespan_try_parse(s, &r))
        dn2cpp_throw_sr1(&dn2cpp_format_exception_type, DN2CPP_SR_BAD_TIMESPAN, s);
    return r;
}
Dn2CppTimeSpan dn2cpp_timespan_parse_exact(Dn2CppString* s, Dn2CppString* fmt)
{
    if (s == nullptr) dn2cpp_throw_argument_null_param("input");
    if (fmt == nullptr) dn2cpp_throw_argument_null_param("format");
    Dn2CppTimeSpan r;
    if (!dn2cpp_timespan_try_parse_exact(s, fmt, &r))
        dn2cpp_throw_sr1(&dn2cpp_format_exception_type, DN2CPP_SR_BAD_TIMESPAN, s);
    return r;
}

// DateTimeStyles used by the invariant parse subset.
static constexpr int32_t DN2CPP_DT_ALLOW_LEADING_WHITE = 1;
static constexpr int32_t DN2CPP_DT_ALLOW_TRAILING_WHITE = 2;
static constexpr int32_t DN2CPP_DT_ALLOW_INNER_WHITE = 4;
static constexpr int32_t DN2CPP_DT_NO_CURRENT_DATE_DEFAULT = 0x08;
static constexpr int32_t DN2CPP_DT_ADJUST_TO_UNIVERSAL = 0x10;
static constexpr int32_t DN2CPP_DT_ASSUME_LOCAL = 0x20;
static constexpr int32_t DN2CPP_DT_ASSUME_UNIVERSAL = 0x40;
static constexpr int32_t DN2CPP_DT_ROUNDTRIP_KIND = 0x80;
enum class Dn2CppDateDefaults { Current, CurrentAtOffset, MinimumForTimeOnly, LegacyMinimum };

static Dn2CppDateDefaults dn2cpp_date_defaults(int32_t styles)
{
    return (styles & DN2CPP_DT_NO_CURRENT_DATE_DEFAULT)
        ? Dn2CppDateDefaults::MinimumForTimeOnly : Dn2CppDateDefaults::Current;
}

struct Dn2CppParsedDateTimeZone
{
    int32_t minutes = 0;
    bool present = false;
    bool utcMarker = false;
    bool timeOnly = false;
    bool incompleteDate = false;
};

// z reads one or two hour digits, zz reads two, and zzz/K read two
// minute digits as well (the colon is optional).
static bool dn2cpp_dt_parse_exact_offset(const char16_t* in, int n, int& i, int width, int32_t& minutes,
                                         bool standardRoundtrip)
{
    if (i >= n || (in[i] != u'+' && in[i] != u'-')) return false;
    bool negative = in[i++] == u'-';
    int digits;
    int h = (int)dn2cpp_parse_digits(in, n, i, 2, digits);
    if (digits < (width == 2 ? 2 : 1)) return false;
    int m = 0;
    if (width >= 3)
    {
        if (i < n && in[i] == u':') i++;
        else if (standardRoundtrip) return false;
        m = (int)dn2cpp_parse_digits(in, n, i, 2, digits);
        // The CLR's standard O parser normalizes the minute component before
        // checking the complete offset; custom zzz validates the minutes here.
        if (digits != 2 || (!standardRoundtrip && m >= 60)) return false;
    }
    minutes = (negative ? -1 : 1) * (h * 60 + m);
    return true;
}

// DateTime records an explicit zone separately: its normal date defaults do
// not depend on the parsed offset. DateTimeOffset captures the offset before
// defaulting the missing fields; DateOnly/TimeOnly keep their existing parser.
static bool dn2cpp_dt_parse_custom(const char16_t* p, int pn, const char16_t* in, int inLen,
    Dn2CppDateTime* out, Dn2CppDateDefaults defaults, Dn2CppParsedDateTimeZone* dateZone,
    int32_t arrayStyles = -1, bool standardRoundtrip = false)
{
    const bool exactArray = arrayStyles >= 0;
    const bool captureOffset = defaults == Dn2CppDateDefaults::CurrentAtOffset;
    const int32_t whitespace = exactArray ? arrayStyles : 0;
    if (whitespace & DN2CPP_DT_ALLOW_LEADING_WHITE)
    {
        while (inLen > 0 && dn2cpp_char_is_whitespace(in[0])) { ++in; --inLen; }
        while (pn > 0 && dn2cpp_char_is_whitespace(p[0])) { ++p; --pn; }
    }
    if (whitespace & DN2CPP_DT_ALLOW_TRAILING_WHITE)
    {
        while (inLen > 0 && dn2cpp_char_is_whitespace(in[inLen - 1])) --inLen;
        while (pn > 0 && dn2cpp_char_is_whitespace(p[pn - 1])) --pn;
    }
    if (exactArray && (pn == 0 || inLen == 0)) return false;
    // Whitespace immediately inside a leading or trailing quote participates
    // in edge trimming, just like whitespace outside the quote.
    int trailingPadding = pn;
    if ((whitespace & DN2CPP_DT_ALLOW_TRAILING_WHITE) && pn > 2 && (p[pn - 1] == u'\'' || p[pn - 1] == u'"')
        && dn2cpp_char_is_whitespace(p[pn - 2]))
    {
        trailingPadding = pn - 1;
        while (trailingPadding > 0 && dn2cpp_char_is_whitespace(p[trailingPadding - 1])) --trailingPadding;
    }
    int fi = 0, ii = 0, c;
    int y = -1, mo = -1, d = -1, h = -1, mi = -1, ss = -1, frac = -1;
    int dayOfWeek = -1, timeMark = -1, kind = 0;
    bool h12 = false, twoDigitYear = false;
    auto setField = [&](int& field, int value) {
        if (exactArray && field >= 0 && field != value) return false;
        field = value;
        return true;
    };
    while (fi < pn)
    {
        char16_t ch = p[fi];
        if (whitespace & DN2CPP_DT_ALLOW_INNER_WHITE)
        {
            while (ii < inLen && dn2cpp_char_is_whitespace(in[ii])) ++ii;
            if (dn2cpp_char_is_whitespace(ch)) { ++fi; continue; }
        }
        if (ch == u'\'' || ch == u'"')
        {
            char16_t quote = ch;
            ++fi;
            if (fi == 1 && (whitespace & DN2CPP_DT_ALLOW_LEADING_WHITE))
                while (fi < pn && dn2cpp_char_is_whitespace(p[fi])) ++fi;
            while (fi < pn && p[fi] != quote)
            {
                if (fi == trailingPadding && p[pn - 1] == quote) { fi = pn - 1; break; }
                if (exactArray && p[fi] == u'\\' && (++fi == pn || (fi == trailingPadding && p[pn - 1] == quote)))
                    return false;
                if ((whitespace & DN2CPP_DT_ALLOW_INNER_WHITE) && dn2cpp_char_is_whitespace(p[fi]))
                {
                    while (ii < inLen && dn2cpp_char_is_whitespace(in[ii])) ++ii;
                }
                else
                {
                    if (ii >= inLen || in[ii] != p[fi]) return false;
                    ++ii;
                }
                ++fi;
            }
            if (fi < pn) ++fi;
            else if (exactArray) return false;
            continue;
        }
        if (ch == u'\\')
        {
            ++fi;
            if (fi < pn)
            {
                if (ii >= inLen || in[ii] != p[fi]) return false;
                ++ii;
                ++fi;
            }
            else if (exactArray) return false;
            continue;
        }
        if (ch == u'%')
        {
            ++fi;
            if (exactArray && (fi == pn || p[fi] == u'%')) return false;
            continue;
        }
        static constexpr std::u16string_view repeatedFields = u"yMdHhmsfFtgz";
        int cnt = 1;
        if (!exactArray || repeatedFields.find(ch) != std::u16string_view::npos)
            while (cnt < pn - fi && p[fi + cnt] == ch) ++cnt;
        auto readNumber = [&](int& field, int width, int maxDigits) {
            int value = static_cast<int>(dn2cpp_parse_digits(in, inLen, ii, maxDigits, c));
            return c != 0 && (!exactArray || width == 1 || c == width) && setField(field, value);
        };
        const int clockWidth = cnt == 1 ? 1 : 2;
        switch (ch)
        {
            case u'y':
            {
                // Invariant Calendar.TwoDigitYearMax is 2049 in the pinned BCL.
                int width = cnt;
                if (exactArray && width > 4)
                {
                    while (width > 4)
                    {
                        if (ii >= inLen || in[ii++] != u'0') return false;
                        --width;
                    }
                }
                if (!readNumber(y, width, width >= 2 ? width : (exactArray ? 2 : 4))) return false;
                twoDigitYear |= exactArray && cnt <= 2;
                break;
            }
            case u'M':
                if (cnt >= 3)
                {
                    int month = dn2cpp_match_month(in, inLen, ii, cnt >= 4);
                    if (!month || !setField(mo, month)) return false;
                }
                else if (!readNumber(mo, cnt, 2)) return false;
                break;
            case u'd':
                if (cnt >= 3)
                {
                    int weekday = dn2cpp_match_day(in, inLen, ii, cnt >= 4);
                    if (weekday < 0 || !setField(dayOfWeek, weekday)) return false;
                }
                else if (!readNumber(d, cnt, 2)) return false;
                break;
            case u'H': if (!readNumber(h, clockWidth, 2)) return false; break;
            case u'h': if (!readNumber(h, clockWidth, 2)) return false; h12 = true; break;
            case u'm': if (!readNumber(mi, clockWidth, 2)) return false; break;
            case u's': if (!readNumber(ss, clockWidth, 2)) return false; break;
            case u'f': case u'F':
            {
                int fc; int64_t fv = dn2cpp_parse_digits(in, inLen, ii, cnt > 7 ? 7 : cnt, fc);
                if (exactArray && cnt > 7) return false;
                if (ch == u'f' && (fc == 0 || (exactArray && fc != cnt))) return false;
                for (int z = fc; z < 7; z++) fv *= 10;
                if (!setField(frac, (int)fv)) return false;
                break;
            }
            case u't':
            {
                int mark;
                if (exactArray && cnt == 1)
                {
                    if (ii >= inLen || (in[ii] != u'A' && in[ii] != u'P')) return false;
                    mark = in[ii++] == u'P';
                }
                else if (dn2cpp_ci_match(in, inLen, ii, "AM")) mark = 0;
                else if (dn2cpp_ci_match(in, inLen, ii, "PM")) mark = 1;
                else if (!exactArray && cnt == 1 && dn2cpp_ci_match(in, inLen, ii, "A")) mark = 0;
                else if (!exactArray && cnt == 1 && dn2cpp_ci_match(in, inLen, ii, "P")) mark = 1;
                else return false;
                if (!setField(timeMark, mark)) return false;
                break;
            }
            case u'Z':
                if (!exactArray)
                {
                    if (ii >= inLen || in[ii] != ch) return false;
                    ++ii;
                    break;
                }
                [[fallthrough]];
            case u'z': case u'K':
                if (dateZone && (!captureOffset || exactArray))
                {
                    const bool optional = ch == u'K';
                    if (optional || ch == u'Z') cnt = 1;
                    char16_t next = ii < inLen ? in[ii] : u'\0';
                    const bool utcMarker = (optional && next == u'Z') || ch == u'Z';
                    if (optional && !utcMarker && next != u'+' && next != u'-')
                        break; // Empty K consumes nothing, including any following literal.
                    int32_t offset = 0;
                    if (utcMarker)
                    {
                        if (optional) ++ii;
                        else
                        {
                            if (!dn2cpp_ci_match(in, inLen, ii, "Z") && !dn2cpp_ci_match(in, inLen, ii, "GMT"))
                                return false;
                            // A timezone name must end before another Unicode letter.
                            if (ii < inLen && dn2cpp_char_unicode_category(in[ii]) <= 4) return false;
                        }
                    }
                    else if (!dn2cpp_dt_parse_exact_offset(in, inLen, ii, optional ? 3 : cnt, offset, standardRoundtrip))
                        return false;
                    if (dateZone->present && dateZone->minutes != offset) return false;
                    dateZone->present = true;
                    dateZone->minutes = offset;
                    dateZone->utcMarker |= utcMarker;
                }
                else if (captureOffset) // Legacy single-format DateTimeOffset offset syntax.
                {
                    if (ii < inLen && in[ii] == u'Z') { dateZone->minutes = 0; ++ii; }
                    else if (!dn2cpp_parse_offset_token(in, inLen, ii, &dateZone->minutes)) return false;
                    dateZone->present = true;
                }
                else // DateOnly/TimeOnly: preserve the legacy format scanner.
                {
                    if (ii < inLen && in[ii] == u'Z') { kind = 1; ii++; }
                    else while (ii < inLen && (in[ii] == u'+' || in[ii] == u'-' || in[ii] == u':' || (in[ii] >= u'0' && in[ii] <= u'9'))) ii++;
                }
                break;
            case u'.':
                // A '.' whose fraction is absent from the input is elided together
                // with its 'F' run, and only when the 'F' stands immediately after
                // it: ".F" / ".FFF" elide while "..FFF" / ".fff" fail. Dots match 1:1.
                if (ii < inLen && in[ii] == u'.') { ii++; fi++; continue; }
                if (fi + 1 < pn && p[fi + 1] == u'F')
                { fi++; while (fi < pn && p[fi] == u'F') fi++; continue; }
                return false;
            case u'g':
                if (exactArray)
                {
                    if (!dn2cpp_ci_match(in, inLen, ii, "A.D.") && !dn2cpp_ci_match(in, inLen, ii, "AD"))
                        return false;
                    break;
                }
                [[fallthrough]];
            default:
                if (exactArray && ch == u'G')
                {
                    int end = fi;
                    if (dn2cpp_ci_match(p, pn, end, "GMT"))
                    {
                        if (inLen - ii < 3 || in[ii] != u'G' || in[ii + 1] != u'M' || in[ii + 2] != u'T')
                            return false;
                        dateZone->present = true;
                        dateZone->minutes = 0;
                        fi = end;
                        ii += 3;
                        continue;
                    }
                }
                if (ii < inLen && in[ii] == ch) ++ii;
                else if (!(whitespace & DN2CPP_DT_ALLOW_TRAILING_WHITE) || !dn2cpp_char_is_whitespace(ch))
                    return false;
                fi += cnt;
                continue;
        }
        fi += cnt;
    }
    if (ii != inLen) return false;
    if (twoDigitYear)
    {
        if (y >= 100) return false;
        y += y < 50 ? 2000 : 1900;
    }
    if (h12)
    {
        if (exactArray && h > 12) return false;
        if (timeMark == 1) { if (h != 12) h += 12; } else if (h == 12) h = 0;
    }
    else if (exactArray && ((timeMark == 0 && h >= 12) || (timeMark == 1 && h < 12)))
        return false;
    bool hasYear = y >= 0;
    bool hasMonthOrDay = mo >= 0 || d >= 0;
    if (y < 0) y = 1;
    if (mo < 0) mo = 1;
    if (d < 0) d = 1;
    if (h < 0) h = 0;
    if (mi < 0) mi = 0;
    if (ss < 0) ss = 0;
    if (frac < 0) frac = 0;
    if (!hasYear && defaults != Dn2CppDateDefaults::LegacyMinimum)
    {
        const bool hasOffset = captureOffset && dateZone->present;
        // A captured offset with a partial date requires an explicit year.
        if (hasMonthOrDay && hasOffset)
        {
            dateZone->incompleteDate = true;
            return false;
        }
        if (hasMonthOrDay || defaults != Dn2CppDateDefaults::MinimumForTimeOnly)
        {
            // Time-only DateTimeOffset uses today's date at the parsed offset, not
            // at the host's local offset. Partial dates fill only the year.
            bool assumeUtc = exactArray && (arrayStyles & DN2CPP_DT_ASSUME_UNIVERSAL);
            int64_t now = (hasOffset || assumeUtc)
                ? dn2cpp_datetime_utc_now().ticks() + (hasOffset ? static_cast<int64_t>(dateZone->minutes) * DN2CPP_TPM : 0)
                : dn2cpp_datetime_now().ticks();
            dn2cpp_dt_datepart(now, &y, hasMonthOrDay ? nullptr : &mo, hasMonthOrDay ? nullptr : &d, nullptr);
        }
    }
    bool endOfDay = exactArray && h == 24 && mi == 0 && ss == 0 && frac == 0;
    if (mo < 1 || mo > 12 || (h > 23 && !endOfDay) || mi > 59 || ss > 59 || y < 1 || y > 9999) return false;
    if (d < 1 || d > dn2cpp_datetime_days_in_month(y, mo)) return false;
    if (dateZone)
        dateZone->timeOnly = !hasYear && !hasMonthOrDay;
    int64_t dateTicks = dn2cpp_dt_date_to_ticks(y, mo, d);
    int64_t ticks = dateTicks + dn2cpp_dt_time_to_ticks(h, mi, ss, 0) + frac;
    if (ticks > DN2CPP_DT_MAX_TICKS) return false;
    if (exactArray && dayOfWeek >= 0 && (ticks / DN2CPP_TPD + 1) % 7 != dayOfWeek) return false;
    *out = dn2cpp_datetime_pack(ticks, kind);
    return true;
}

static bool dn2cpp_datetime_try_parse_exact_core(Dn2CppString* s, Dn2CppString* fmt,
    Dn2CppDateTime* out, Dn2CppDateDefaults defaults, Dn2CppParsedDateTimeZone* dateZone = nullptr,
    int32_t arrayStyles = -1)
{
    *out = Dn2CppDateTime{0};
    if (s == nullptr || s->length == 0 || fmt == nullptr || fmt->length == 0) return false;
    const char16_t* pat; int plen; char16_t patbuf[48];
    bool standardRoundtrip = false;
    if (fmt->length == 1)
    {
        char16_t format = fmt->chars[0];
        const char* sp = dn2cpp_dt_standard_pattern(format);
        if (arrayStyles >= 0)
        {
            bool captureOffset = defaults == Dn2CppDateDefaults::CurrentAtOffset;
            if (format == u'U' && !captureOffset)
            {
                sp = dn2cpp_dt_standard_pattern(u'F');
                dateZone->present = dateZone->utcMarker = true;
            }
            if (format == u'u') sp = "yyyy-MM-dd HH:mm:ss'Z'";
            if (captureOffset && (format == u'r' || format == u'R' || format == u'u'))
                dateZone->present = true;
            standardRoundtrip = arrayStyles == 0 && (format == u'o' || format == u'O');
        }
        if (sp == nullptr) return false;
        int j = 0; while (sp[j] != '\0') { patbuf[j] = (char16_t)(unsigned char)sp[j]; j++; }
        pat = patbuf; plen = j;
    }
    else { pat = fmt->chars; plen = fmt->length; }
    return dn2cpp_dt_parse_custom(pat, plen, s->chars, s->length, out, defaults, dateZone, arrayStyles, standardRoundtrip);
}

static const char* dn2cpp_dt_apply_parsed_zone(Dn2CppDateTime wall, const Dn2CppParsedDateTimeZone& zone,
    int32_t styles, Dn2CppDateTime* out)
{
    if (!zone.present)
    {
        *out = wall;
        return nullptr;
    }
    if (zone.minutes < -840 || zone.minutes > 840)
        return DN2CPP_SR_FORMAT_OFFSET_OUT_OF_RANGE;

    const int64_t wallTicks = wall.ticks();
    if (zone.utcMarker && (styles & DN2CPP_DT_ROUNDTRIP_KIND) != 0)
    {
        *out = dn2cpp_datetime_pack(wallTicks, 1);
        return nullptr;
    }

    int64_t ticks = wallTicks - static_cast<int64_t>(zone.minutes) * DN2CPP_TPM;
    const bool universal = (styles & DN2CPP_DT_ADJUST_TO_UNIVERSAL) != 0;
    bool ambiguousDaylight = false;
    if (!universal)
    {
        // On the first day, and when the intermediate UTC date is out of
        // range, the parser uses a wall-clock offset instead of clamping.
        if (wallTicks < DN2CPP_TPD && zone.timeOnly)
            ticks += dn2cpp_dt_local_offset_from_utc(dn2cpp_datetime_utc_now().ticks(), nullptr);
        else if (wallTicks < DN2CPP_TPD || ticks < 0 || ticks > DN2CPP_DT_MAX_TICKS)
            ticks += wallTicks - dn2cpp_dt_binary_local_ticks(wall);
        else
            ticks += dn2cpp_dt_local_offset_from_utc(ticks, &ambiguousDaylight);
    }
    if (ticks < 0 && (universal || wallTicks < DN2CPP_TPD))
        ticks += DN2CPP_TPD;
    if (ticks < 0 || ticks > DN2CPP_DT_MAX_TICKS)
        return DN2CPP_SR_FORMAT_DATE_OUT_OF_RANGE;
    *out = dn2cpp_dt_word(ticks, universal ? 1 : (ambiguousDaylight ? 3 : 2));
    return nullptr;
}

static const char* dn2cpp_datetime_parse_exact_result(Dn2CppString* s, Dn2CppString* fmt,
    Dn2CppDateTime* out, int32_t styles, bool formatArray = false)
{
    *out = Dn2CppDateTime{0};
    Dn2CppDateTime wall;
    Dn2CppParsedDateTimeZone zone;
    if (!dn2cpp_datetime_try_parse_exact_core(s, fmt, &wall, dn2cpp_date_defaults(styles), &zone,
            formatArray ? styles : -1))
        return DN2CPP_SR_BAD_DATETIME;
    if (formatArray && !zone.present)
    {
        const bool universal = (styles & DN2CPP_DT_ADJUST_TO_UNIVERSAL) != 0;
        if (styles & DN2CPP_DT_ASSUME_LOCAL)
        {
            if (!universal) { *out = dn2cpp_datetime_pack(wall.ticks(), 2); return nullptr; }
            zone.present = true;
            zone.minutes = dn2cpp_local_offset_minutes(wall);
        }
        else if (styles & DN2CPP_DT_ASSUME_UNIVERSAL)
        {
            if (universal) { *out = dn2cpp_datetime_pack(wall.ticks(), 1); return nullptr; }
            zone.present = true;
        }
    }
    return dn2cpp_dt_apply_parsed_zone(wall, zone, styles, out);
}

bool dn2cpp_datetime_try_parse_exact(Dn2CppString* s, Dn2CppString* fmt, Dn2CppDateTime* out, int32_t styles)
{ return dn2cpp_datetime_parse_exact_result(s, fmt, out, styles) == nullptr; }

// Numeric HH:mm[:ss[.fffffff]] shared by date-and-time and bare-time input.
static bool dn2cpp_dt_parse_clock(const char16_t* p, int k, int e, int64_t* ticksOut, bool iso = false)
{
    int c, ss = 0, frac = 0;
    int h = (int)dn2cpp_parse_digits(p, e, k, 2, c); if (c == 0 || (iso && c != 2)) return false;
    if (k >= e || p[k] != u':') return false; k++;
    int mi = (int)dn2cpp_parse_digits(p, e, k, 2, c); if (c == 0 || (iso && c != 2)) return false;
    if (k < e && p[k] == u':')
    {
        k++;
        ss = (int)dn2cpp_parse_digits(p, e, k, 2, c); if (c == 0 || (iso && c != 2)) return false;
        if (k < e && p[k] == u'.')
        {
            k++;
            int fc; int64_t fv = dn2cpp_parse_digits(p, e, k, 7, fc); if (fc == 0) return false;
            for (int z = fc; z < 7; z++) fv *= 10;
            frac = (int)fv;
        }
    }
    if (k != e || h > 23 || mi > 59 || ss > 59) return false;
    *ticksOut = dn2cpp_dt_time_to_ticks(h, mi, ss, 0) + frac;
    return true;
}

// DateTime general invariant parse over range p[i..e): ISO
// yyyy-MM-dd[(T| )HH:mm[:ss[.fffffff]]] and the US-invariant M/d/yyyy[ HH:mm[:ss[.fffffff]]].
// Date separator picks the field order ('-' = y-M-d, '/' = M/d/y). Only the
// DateTime entry points allow a bare time; DateOnly and DateTimeOffset general parsing
// retain the dated range they used before.
static bool dn2cpp_dt_parse_general_range(const char16_t* p, int i, int e, int64_t* ticksOut,
    Dn2CppDateDefaults defaults = Dn2CppDateDefaults::LegacyMinimum, Dn2CppParsedDateTimeZone* zone = nullptr)
{
    int c;
    while (i < e && (p[i] == u' ' || p[i] == u'\t')) i++;
    while (e > i && (p[e - 1] == u' ' || p[e - 1] == u'\t')) e--;
    if (i >= e) return false;
    // Split date / time on the first 'T' or ' '.
    int split = -1;
    for (int k = i; k < e; k++) if (p[k] == u'T' || p[k] == u' ') { split = k; break; }
    int dateEnd = (split == -1) ? e : split;
    int timeStart = (split == -1) ? e : split + 1;
    // Date field separator.
    char16_t sep = 0;
    for (int k = i; k < dateEnd; k++) { if (p[k] == u'-') { sep = u'-'; break; } if (p[k] == u'/') { sep = u'/'; break; } }
    if (sep == 0)
    {
        if (defaults == Dn2CppDateDefaults::LegacyMinimum || !dn2cpp_dt_parse_clock(p, i, e, ticksOut))
            return false;
        if (zone)
            zone->timeOnly = true;
        else if (defaults == Dn2CppDateDefaults::Current)
            *ticksOut += dn2cpp_datetime_today().ticks();
        return true;
    }
    int parts[3] = { 0, 0, 0 }, np = 0, k = i;
    while (k < dateEnd && np < 3)
    {
        int64_t v = dn2cpp_parse_digits(p, dateEnd, k, 4, c);
        if (c == 0) return false;
        if (zone)
        {
            bool isYear = np == (sep == u'-' ? 0 : 2);
            if ((isYear ? c != 4 : c > 2) || (np == 2 && k != dateEnd)) return false;
        }
        parts[np++] = (int)v;
        if (k < dateEnd && p[k] == sep) k++;
        else break;
    }
    if (np != 3 || k != dateEnd) return false;
    int y, mo, d;
    if (sep == u'-') { y = parts[0]; mo = parts[1]; d = parts[2]; }
    else { mo = parts[0]; d = parts[1]; y = parts[2]; }
    int64_t timeTicks = 0;
    bool iso = zone && split >= 0 && p[split] == u'T';
    if (iso && sep != u'-') return false;
    if (timeStart < e && !dn2cpp_dt_parse_clock(p, timeStart, e, &timeTicks, iso)) return false;
    if (y < 1 || y > 9999 || mo < 1 || mo > 12) return false;
    if (d < 1 || d > dn2cpp_datetime_days_in_month(y, mo)) return false;
    *ticksOut = dn2cpp_dt_date_to_ticks(y, mo, d) + timeTicks;
    return true;
}

// A general offset accepts H, HH, HMM, HHMM or H[H]:M[M]. With no colon
// the last two of three or four digits are minutes.
static bool dn2cpp_dt_general_offset(const char16_t* p, int sign, int end, int32_t& minutes)
{
    int k = sign + 1, digits;
    int hours = (int)dn2cpp_parse_digits(p, end, k, 4, digits);
    if (digits == 0) return false;
    int m = 0;
    if (digits > 2) { m = hours % 100; hours /= 100; }
    else if (k < end && p[k] == u':')
    {
        ++k;
        m = (int)dn2cpp_parse_digits(p, end, k, 2, digits);
        if (digits == 0) return false;
    }
    if (k != end || m >= 60) return false;
    minutes = (p[sign] == u'-' ? -1 : 1) * (hours * 60 + m);
    return true;
}

static const char* dn2cpp_datetime_parse_result(Dn2CppString* s, Dn2CppDateTime* out, int32_t styles)
{
    *out = Dn2CppDateTime{0};
    if (!s) return DN2CPP_SR_BAD_DATETIME;
    const char16_t* p = s->chars;
    auto defaults = dn2cpp_date_defaults(styles);
    int64_t ticks;
    // A complete date takes precedence over reading its final "-dd" as an offset.
    if (dn2cpp_dt_parse_general_range(p, 0, s->length, &ticks, defaults))
    {
        *out = dn2cpp_datetime_pack(ticks, 0);
        return nullptr;
    }
    int end = s->length;
    while (end > 0 && (p[end - 1] == u' ' || p[end - 1] == u'\t')) --end;
    for (int sign = end - 1; sign > 0 && sign >= end - 6; --sign)
    {
        if (p[sign] != u'+' && p[sign] != u'-') continue;
        Dn2CppParsedDateTimeZone zone;
        if (!dn2cpp_dt_general_offset(p, sign, end, zone.minutes)) break;
        int wallEnd = sign;
        while (wallEnd > 0 && (p[wallEnd - 1] == u' ' || p[wallEnd - 1] == u'\t')) --wallEnd;
        if (wallEnd == 0 || p[wallEnd - 1] < u'0' || p[wallEnd - 1] > u'9'
            || !dn2cpp_dt_parse_general_range(p, 0, wallEnd, &ticks, defaults, &zone))
            break;
        if (zone.timeOnly && defaults == Dn2CppDateDefaults::Current)
        {
            int64_t now = ((styles & DN2CPP_DT_ASSUME_UNIVERSAL)
                ? dn2cpp_datetime_utc_now() : dn2cpp_datetime_now()).ticks();
            ticks += now - now % DN2CPP_TPD;
        }
        zone.present = true;
        return dn2cpp_dt_apply_parsed_zone(dn2cpp_datetime_pack(ticks, 0), zone, styles, out);
    }
    return DN2CPP_SR_BAD_DATETIME;
}

bool dn2cpp_datetime_try_parse(Dn2CppString* s, Dn2CppDateTime* out, int32_t styles)
{ return dn2cpp_datetime_parse_result(s, out, styles) == nullptr; }

Dn2CppDateTime dn2cpp_datetime_parse(Dn2CppString* s, int32_t styles)
{
    if (s == nullptr) dn2cpp_throw_argument_null_param("s");
    Dn2CppDateTime r;
    if (const char* failure = dn2cpp_datetime_parse_result(s, &r, styles))
        dn2cpp_throw_sr1(&dn2cpp_format_exception_type, failure, s);
    return r;
}
Dn2CppDateTime dn2cpp_datetime_parse_exact(Dn2CppString* s, Dn2CppString* fmt, int32_t styles)
{
    if (s == nullptr) dn2cpp_throw_argument_null_param("s");
    if (fmt == nullptr) dn2cpp_throw_argument_null_param("format");
    if (s->length != 0 && fmt->length == 0)
        dn2cpp_throw_sr1(&dn2cpp_format_exception_type, DN2CPP_SR_BAD_FORMAT_SPECIFIER, fmt);
    Dn2CppDateTime r;
    if (const char* failure = dn2cpp_datetime_parse_exact_result(s, fmt, &r, styles))
        dn2cpp_throw_sr1(&dn2cpp_format_exception_type, failure, s);
    return r;
}

enum class Dn2CppExactFormatsResult { Match, NullFormats, EmptyFormats, BadFormat, BadDate };

template <typename TryFormat>
static Dn2CppExactFormatsResult dn2cpp_parse_exact_formats(Dn2CppString* s, Dn2CppArrayRef* formats,
                                                          TryFormat tryFormat)
{
    if (!formats) return Dn2CppExactFormatsResult::NullFormats;
    if (!s || s->length == 0) return Dn2CppExactFormatsResult::BadDate;
    if (formats->length == 0) return Dn2CppExactFormatsResult::EmptyFormats;
    for (int32_t i = 0; i < formats->length; ++i)
    {
        auto* fmt = reinterpret_cast<Dn2CppString*>(formats->data[i]);
        if (!fmt || fmt->length == 0) return Dn2CppExactFormatsResult::BadFormat;
        if (tryFormat(fmt)) return Dn2CppExactFormatsResult::Match;
    }
    // Failure details for individual non-empty candidates are not surfaced.
    return Dn2CppExactFormatsResult::BadDate;
}

static void dn2cpp_check_exact_formats_result(Dn2CppExactFormatsResult result, Dn2CppString* input)
{
    switch (result)
    {
        case Dn2CppExactFormatsResult::Match: return;
        case Dn2CppExactFormatsResult::NullFormats: dn2cpp_throw_argument_null_param("formats");
        case Dn2CppExactFormatsResult::EmptyFormats:
            dn2cpp_throw_sr0(&dn2cpp_format_exception_type, DN2CPP_SR_NO_FORMAT_SPECIFIER);
        case Dn2CppExactFormatsResult::BadFormat:
            dn2cpp_throw_sr1(&dn2cpp_format_exception_type, DN2CPP_SR_BAD_FORMAT_SPECIFIER, nullptr);
        case Dn2CppExactFormatsResult::BadDate:
            dn2cpp_throw_sr1(&dn2cpp_format_exception_type, DN2CPP_SR_BAD_DATETIME, input);
    }
}

static int32_t dn2cpp_validate_parse_styles(int32_t styles, bool offset)
{
    const char* param = offset ? "styles" : "style";
    constexpr int32_t assume = DN2CPP_DT_ASSUME_LOCAL | DN2CPP_DT_ASSUME_UNIVERSAL;
    if (styles & ~0xff)
        dn2cpp_throw_argument_param(DN2CPP_SR_DATE_TIME_INVALID_STYLES, param);
    if ((styles & assume) == assume)
        dn2cpp_throw_argument_param(DN2CPP_SR_DATE_TIME_CONFLICTING_STYLES, param);
    if (offset && (styles & DN2CPP_DT_NO_CURRENT_DATE_DEFAULT))
        dn2cpp_throw_argument_param(DN2CPP_SR_DATE_TIME_OFFSET_INVALID_STYLES, param);
    if (!offset && (styles & DN2CPP_DT_ROUNDTRIP_KIND)
        && (styles & (assume | DN2CPP_DT_ADJUST_TO_UNIVERSAL)))
        dn2cpp_throw_argument_param(DN2CPP_SR_DATE_TIME_ROUNDTRIP_STYLES, param);
    return offset ? styles & ~(DN2CPP_DT_ASSUME_LOCAL | DN2CPP_DT_ROUNDTRIP_KIND) : styles;
}

Dn2CppDateTime dn2cpp_datetime_parse_exact_multi(Dn2CppString* s, Dn2CppArrayRef* formats, int32_t styles)
{
    dn2cpp_validate_parse_styles(styles, false);
    if (!s) dn2cpp_throw_argument_null_param("s");
    Dn2CppDateTime result{0};
    auto parsed = dn2cpp_parse_exact_formats(s, formats, [&](Dn2CppString* fmt) {
        return dn2cpp_datetime_parse_exact_result(s, fmt, &result, styles, true) == nullptr;
    });
    dn2cpp_check_exact_formats_result(parsed, s);
    return result;
}

bool dn2cpp_datetime_try_parse_exact_multi(Dn2CppString* s, Dn2CppArrayRef* formats,
                                           Dn2CppDateTime* out, int32_t styles)
{
    dn2cpp_validate_parse_styles(styles, false);
    Dn2CppDateTime result{0};
    auto parsed = dn2cpp_parse_exact_formats(s, formats, [&](Dn2CppString* fmt) {
        return dn2cpp_datetime_parse_exact_result(s, fmt, &result, styles, true) == nullptr;
    });
    bool success = parsed == Dn2CppExactFormatsResult::Match;
    *out = success ? result : Dn2CppDateTime{0};
    return success;
}

// ---- DateTimeOffset parsing / arithmetic / wall clock ----
// General invariant parse: the DateTime general form plus an optional trailing UTC offset
// ('Z' = UTC, or [+-]HH[:]mm). A missing offset falls back to the host local offset (like
// DateTimeOffset.Parse on a no-offset string — non-deterministic, host zone only).
static bool dn2cpp_dto_parsed_valid(int64_t ticks, int32_t offsetMinutes, int* failure)
{
    int64_t utcTicks = ticks - static_cast<int64_t>(offsetMinutes) * DN2CPP_TPM;
    if (static_cast<uint64_t>(utcTicks) > static_cast<uint64_t>(DN2CPP_DT_MAX_TICKS))
    {
        if (failure) *failure = 1;
        return false;
    }
    if (offsetMinutes < -840 || offsetMinutes > 840)
    {
        if (failure) *failure = 2;
        return false;
    }
    return true;
}
static bool dn2cpp_datetimeoffset_try_parse_core(Dn2CppString* s, Dn2CppDateTimeOffset* out, int* failure, int32_t styles)
{
    if (out) *out = Dn2CppDateTimeOffset{ 0, 0 };
    if (failure) *failure = 0;
    if (s == nullptr) return false;
    const char16_t* p = s->chars;
    int i = 0, e = s->length;
    while (i < e && (p[i] == u' ' || p[i] == u'\t')) i++;
    while (e > i && (p[e - 1] == u' ' || p[e - 1] == u'\t')) e--;
    if (i >= e) return false;

    int64_t ticks;
    int32_t off = 0;
    // A complete ISO date takes precedence over interpreting its day as -HH.
    if (dn2cpp_dt_parse_general_range(p, i, e, &ticks))
    {
        if (!(styles & DN2CPP_DT_ASSUME_UNIVERSAL))
            off = dn2cpp_local_offset_minutes(dn2cpp_datetime_pack(ticks, 0));
    }
    else
    {
        if (p[e - 1] == u'Z')
            --e;
        else
        {
            int sign = e - 1;
            while (sign >= i && sign >= e - 6 && p[sign] != u'+' && p[sign] != u'-') --sign;
            if (sign < i || sign < e - 6) return false;
            int end = sign;
            if (!dn2cpp_parse_offset_token(p, e, end, &off) || end != e) return false;
            e = sign;
        }
        if (!dn2cpp_dt_parse_general_range(p, i, e, &ticks)) return false;
    }
    if (!dn2cpp_dto_parsed_valid(ticks, off, failure)) return false;
    if (styles & DN2CPP_DT_ADJUST_TO_UNIVERSAL)
    {
        ticks -= static_cast<int64_t>(off) * DN2CPP_TPM;
        off = 0;
    }
    out->ticks = ticks; out->offsetMinutes = off;
    return true;
}
bool dn2cpp_datetimeoffset_try_parse(Dn2CppString* s, Dn2CppDateTimeOffset* out, int32_t styles)
{ return dn2cpp_datetimeoffset_try_parse_core(s, out, nullptr, dn2cpp_validate_parse_styles(styles, true)); }
static bool dn2cpp_datetimeoffset_try_parse_exact_core(Dn2CppString* s, Dn2CppString* fmt,
    Dn2CppDateTimeOffset* out, int* failure, int32_t arrayStyles = -1)
{
    if (out) *out = Dn2CppDateTimeOffset{ 0, 0 };
    if (failure) *failure = 0;
    Dn2CppDateTime dt;
    Dn2CppParsedDateTimeZone zone;
    if (!dn2cpp_datetime_try_parse_exact_core(s, fmt, &dt, Dn2CppDateDefaults::CurrentAtOffset, &zone, arrayStyles))
    {
        if (failure && zone.incompleteDate) *failure = 3;
        return false;
    }
    int32_t off = zone.minutes;
    if (!zone.present && (arrayStyles < 0 || !(arrayStyles & DN2CPP_DT_ASSUME_UNIVERSAL)))
        off = dn2cpp_local_offset_minutes(dt);
    if (!dn2cpp_dto_parsed_valid(dt.ticks(), off, failure)) return false;
    if (arrayStyles >= 0 && (arrayStyles & DN2CPP_DT_ADJUST_TO_UNIVERSAL))
    {
        out->ticks = dt.ticks() - static_cast<int64_t>(off) * DN2CPP_TPM;
        out->offsetMinutes = 0;
    }
    else { out->ticks = dt.ticks(); out->offsetMinutes = off; }
    return true;
}
static void dn2cpp_datetimeoffset_validate_parse_styles(int32_t styles)
{
    if (styles & DN2CPP_DT_NO_CURRENT_DATE_DEFAULT)
        dn2cpp_throw_argument_param(DN2CPP_SR_DATE_TIME_OFFSET_INVALID_STYLES, "styles");
}
bool dn2cpp_datetimeoffset_try_parse_exact(Dn2CppString* s, Dn2CppString* fmt,
    Dn2CppDateTimeOffset* out, int32_t styles)
{
    dn2cpp_datetimeoffset_validate_parse_styles(styles);
    return dn2cpp_datetimeoffset_try_parse_exact_core(s, fmt, out, nullptr);
}
// TryParseExact(input, string[] formats, ...): try each format in turn, first match wins —
// the multi-format shape HttpDateParser.TryParse uses (RFC1123 / RFC850 / asctime).
bool dn2cpp_datetimeoffset_try_parse_exact_multi(Dn2CppString* s, Dn2CppArrayRef* formats,
    Dn2CppDateTimeOffset* out, int32_t styles)
{
    styles = dn2cpp_validate_parse_styles(styles, true);
    if (out) *out = Dn2CppDateTimeOffset{ 0, 0 };
    return dn2cpp_parse_exact_formats(s, formats, [&](Dn2CppString* fmt) {
        return dn2cpp_datetimeoffset_try_parse_exact_core(s, fmt, out, nullptr, styles);
    }) == Dn2CppExactFormatsResult::Match;
}
Dn2CppDateTimeOffset dn2cpp_datetimeoffset_parse_exact_multi(Dn2CppString* s, Dn2CppArrayRef* formats, int32_t styles)
{
    styles = dn2cpp_validate_parse_styles(styles, true);
    if (!s) dn2cpp_throw_argument_null_param("input");
    Dn2CppDateTimeOffset result{0, 0};
    auto parsed = dn2cpp_parse_exact_formats(s, formats, [&](Dn2CppString* fmt) {
        return dn2cpp_datetimeoffset_try_parse_exact_core(s, fmt, &result, nullptr, styles);
    });
    dn2cpp_check_exact_formats_result(parsed, s);
    return result;
}
Dn2CppDateTimeOffset dn2cpp_datetimeoffset_parse(Dn2CppString* s, int32_t styles)
{
    styles = dn2cpp_validate_parse_styles(styles, true);
    if (s == nullptr) dn2cpp_throw_argument_null_param("input");
    Dn2CppDateTimeOffset r;
    int failure;
    if (!dn2cpp_datetimeoffset_try_parse_core(s, &r, &failure, styles))
    {
        if (failure == 1)
            dn2cpp_throw_sr1(&dn2cpp_format_exception_type, DN2CPP_SR_FORMAT_UTC_OUT_OF_RANGE, s);
        if (failure == 2)
            dn2cpp_throw_sr1(&dn2cpp_format_exception_type, DN2CPP_SR_FORMAT_OFFSET_OUT_OF_RANGE, s);
        dn2cpp_throw_sr1(&dn2cpp_format_exception_type, DN2CPP_SR_BAD_DATETIME, s);
    }
    return r;
}
Dn2CppDateTimeOffset dn2cpp_datetimeoffset_parse_exact(Dn2CppString* s, Dn2CppString* fmt, int32_t styles)
{
    dn2cpp_datetimeoffset_validate_parse_styles(styles);
    if (s == nullptr) dn2cpp_throw_argument_null_param("input");
    if (fmt == nullptr) dn2cpp_throw_argument_null_param("format");
    if (s->length == 0)
        dn2cpp_throw_sr1(&dn2cpp_format_exception_type, DN2CPP_SR_BAD_DATETIME, s);
    if (fmt->length == 0)
        dn2cpp_throw_sr1(&dn2cpp_format_exception_type, DN2CPP_SR_BAD_FORMAT_SPECIFIER, fmt);
    Dn2CppDateTimeOffset r;
    int failure;
    if (!dn2cpp_datetimeoffset_try_parse_exact_core(s, fmt, &r, &failure))
    {
        if (failure == 1)
            dn2cpp_throw_sr1(&dn2cpp_format_exception_type, DN2CPP_SR_FORMAT_UTC_OUT_OF_RANGE, s);
        if (failure == 2)
            dn2cpp_throw_sr1(&dn2cpp_format_exception_type, DN2CPP_SR_FORMAT_OFFSET_OUT_OF_RANGE, s);
        if (failure == 3)
            dn2cpp_throw_sr1(&dn2cpp_format_exception_type, DN2CPP_SR_FORMAT_MISSING_INCOMPLETE_DATE, s);
        dn2cpp_throw_sr1(&dn2cpp_format_exception_type, DN2CPP_SR_BAD_DATETIME, s);
    }
    return r;
}
// Arithmetic keeps the offset and acts on the clock value (= new DateTimeOffset(ClockDateTime
// +/- delta, Offset)). The UTC instant therefore shifts by the same delta.
Dn2CppDateTimeOffset dn2cpp_datetimeoffset_add_ticks(Dn2CppDateTimeOffset d, int64_t ticks, const char* paramName)
{ Dn2CppDateTime c = dn2cpp_datetime_add_ticks(dn2cpp_datetime_pack(d.ticks, 0), ticks, paramName); return dn2cpp_dto_validate_date(c.ticks(), d.offsetMinutes); }
Dn2CppDateTimeOffset dn2cpp_datetimeoffset_subtract_ticks(Dn2CppDateTimeOffset d, int64_t ticks, const char* paramName)
{
    Dn2CppDateTime c = dn2cpp_datetime_subtract_ticks(dn2cpp_datetime_pack(d.ticks, 0), ticks, paramName);
    return dn2cpp_dto_validate_date(c.ticks(), d.offsetMinutes);
}
Dn2CppDateTimeOffset dn2cpp_datetimeoffset_add_unit(Dn2CppDateTimeOffset d, double value, int64_t ticksPerUnit)
{ Dn2CppDateTime c = dn2cpp_datetime_add_unit(dn2cpp_datetime_pack(d.ticks, 0), value, ticksPerUnit); return dn2cpp_dto_validate_date(c.ticks(), d.offsetMinutes); }
Dn2CppDateTimeOffset dn2cpp_datetimeoffset_add_months(Dn2CppDateTimeOffset d, int32_t months)
{ Dn2CppDateTime c = dn2cpp_datetime_add_months(dn2cpp_datetime_pack(d.ticks, 0), months); return dn2cpp_dto_validate_date(c.ticks(), d.offsetMinutes); }
Dn2CppDateTimeOffset dn2cpp_datetimeoffset_add_years(Dn2CppDateTimeOffset d, int32_t years)
{ Dn2CppDateTime c = dn2cpp_datetime_add_years(dn2cpp_datetime_pack(d.ticks, 0), years); return dn2cpp_dto_validate_date(c.ticks(), d.offsetMinutes); }
// Now: local clock + the host local offset. UtcNow: the UTC instant at offset 0. Both are
// non-deterministic (host clock + zone) — gates assert invariants only.
Dn2CppDateTimeOffset dn2cpp_datetimeoffset_now()
{
    Dn2CppDateTime n = dn2cpp_datetime_now(); // local wall clock (Kind=Local)
    return Dn2CppDateTimeOffset{ n.ticks(), dn2cpp_local_offset_minutes(n) };
}
Dn2CppDateTimeOffset dn2cpp_datetimeoffset_utc_now()
{
    Dn2CppDateTime u = dn2cpp_datetime_utc_now();
    return Dn2CppDateTimeOffset{ u.ticks(), 0 };
}

// ===== System.DateOnly =====
// A date with no time, stored as a day number (days since 0001-01-01). The calendar
// helpers above operate on ticks, so a DateOnly maps to a midnight DateTime via
// ticks = dayNumber * DN2CPP_TPD; the day number itself is ticks / DN2CPP_TPD.
Dn2CppDateOnly dn2cpp_dateonly_from_daynum(int32_t n) { return Dn2CppDateOnly{ n }; }
Dn2CppDateOnly dn2cpp_dateonly_ymd(int32_t y, int32_t mo, int32_t d)
{ return Dn2CppDateOnly{ (int32_t)(dn2cpp_dt_date_to_ticks(y, mo, d) / DN2CPP_TPD) }; }
Dn2CppDateOnly dn2cpp_dateonly_from_datetime(Dn2CppDateTime dt)
{ return Dn2CppDateOnly{ (int32_t)(dt.ticks() / DN2CPP_TPD) }; }
int32_t dn2cpp_dateonly_year(Dn2CppDateOnly dd) { int y; dn2cpp_dt_datepart((int64_t)dd.dayNumber * DN2CPP_TPD, &y, nullptr, nullptr, nullptr); return y; }
int32_t dn2cpp_dateonly_month(Dn2CppDateOnly dd) { int m; dn2cpp_dt_datepart((int64_t)dd.dayNumber * DN2CPP_TPD, nullptr, &m, nullptr, nullptr); return m; }
int32_t dn2cpp_dateonly_day(Dn2CppDateOnly dd) { int d; dn2cpp_dt_datepart((int64_t)dd.dayNumber * DN2CPP_TPD, nullptr, nullptr, &d, nullptr); return d; }
// 0=Sunday..6=Saturday. 0001-01-01 (dayNumber 0) is a Monday, matching dn2cpp_datetime_dayofweek.
int32_t dn2cpp_dateonly_dayofweek(Dn2CppDateOnly dd) { return (int32_t)((dd.dayNumber + 1) % 7); }
int32_t dn2cpp_dateonly_dayofyear(Dn2CppDateOnly dd) { int doy; dn2cpp_dt_datepart((int64_t)dd.dayNumber * DN2CPP_TPD, nullptr, nullptr, nullptr, &doy); return doy; }
// The DateOnly adds reject what DateTime's reject, under the same parameter names.
Dn2CppDateOnly dn2cpp_dateonly_add_days(Dn2CppDateOnly dd, int32_t days)
{
    int64_t n = static_cast<int64_t>(dd.dayNumber) + days;
    if (n < 0 || n > DN2CPP_DT_MAX_TICKS / DN2CPP_TPD)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_ADD_VALUE, "value");
    return Dn2CppDateOnly{ static_cast<int32_t>(n) };
}
Dn2CppDateOnly dn2cpp_dateonly_add_months(Dn2CppDateOnly dd, int32_t months)
{
    int64_t midnight = dn2cpp_dt_add_months_at_midnight(dd, months);
    return Dn2CppDateOnly{ static_cast<int32_t>(midnight / DN2CPP_TPD) };
}
Dn2CppDateOnly dn2cpp_dateonly_add_years(Dn2CppDateOnly dd, int32_t years)
{
    return dn2cpp_dateonly_add_months(dd, dn2cpp_dt_years_to_months(dd, years));
}
int32_t dn2cpp_dateonly_cmp(Dn2CppDateOnly a, Dn2CppDateOnly b)
{ return a.dayNumber < b.dayNumber ? -1 : (a.dayNumber > b.dayNumber ? 1 : 0); }
int32_t dn2cpp_dateonly_hash(Dn2CppDateOnly dd) { return dd.dayNumber; }

Dn2CppString* dn2cpp_dateonly_to_string(Dn2CppDateOnly dd)
{
    int y, mo, d; dn2cpp_dt_datepart((int64_t)dd.dayNumber * DN2CPP_TPD, &y, &mo, &d, nullptr);
    char buf[16];
    int n = std::snprintf(buf, sizeof(buf), "%02d/%02d/%04d", mo, d, y);
    return dn2cpp_string_from_utf8(buf, n);
}

// Standard single-char specifier -> its InvariantCulture *date-only* pattern. Unlike
// dn2cpp_dt_standard_pattern, O/o and R/r carry no time component (DateOnly is date-only).
static const char* dn2cpp_dateonly_standard_pattern(char16_t c)
{
    switch (c)
    {
        case u'd': return "MM/dd/yyyy";
        case u'D': return "dddd, dd MMMM yyyy";
        case u'M': case u'm': return "MMMM dd";
        case u'O': case u'o': return "yyyy-MM-dd";
        case u'R': case u'r': return "ddd, dd MMM yyyy";
        case u'Y': case u'y': return "yyyy MMMM";
        default: return nullptr;
    }
}
Dn2CppString* dn2cpp_dateonly_format(Dn2CppDateOnly dd, Dn2CppString* fmt)
{
    int y, mo, d; dn2cpp_dt_datepart((int64_t)dd.dayNumber * DN2CPP_TPD, &y, &mo, &d, nullptr);
    int dow = (int)((dd.dayNumber + 1) % 7);
    const char16_t* pat; int32_t plen; char16_t patbuf[48];
    if (fmt == nullptr || fmt->length <= 1)
    {
        const char* sp;
        if (fmt == nullptr || fmt->length == 0) sp = "MM/dd/yyyy"; // default == "d"
        else
        {
            sp = dn2cpp_dateonly_standard_pattern(fmt->chars[0]);
            if (sp == nullptr) dn2cpp_throw_format();
        }
        int32_t j = 0;
        while (sp[j] != '\0') { patbuf[j] = static_cast<char16_t>(static_cast<unsigned char>(sp[j])); j++; }
        pat = patbuf; plen = j;
    }
    else { pat = fmt->chars; plen = fmt->length; }
    int32_t cap = plen * 12 + 64;
    char16_t* out; Dn2CppString* res = dn2cpp_string_alloc(&out, cap);
    int32_t o = 0;
    // Date-only: zero the time components (a time specifier in a custom format renders 0).
    dn2cpp_dt_format_custom(pat, plen, y, mo, d, dow, 0, 0, 0, 0, 0, 0, false, out, o);
    res->length = static_cast<Dn2CppLength>(o); out[o] = u'\0';
    return res;
}
// Parse reuses the DateTime parser and keeps the date part (a time component is dropped —
// a carve-out vs .NET, which throws FormatException on a time in DateOnly.Parse).
bool dn2cpp_dateonly_try_parse(Dn2CppString* s, Dn2CppDateOnly* out)
{
    int64_t ticks;
    if (!s || !dn2cpp_dt_parse_general_range(s->chars, 0, s->length, &ticks)) { out->dayNumber = 0; return false; }
    out->dayNumber = (int32_t)(ticks / DN2CPP_TPD);
    return true;
}
bool dn2cpp_dateonly_try_parse_exact(Dn2CppString* s, Dn2CppString* fmt, Dn2CppDateOnly* out)
{
    Dn2CppDateTime dt;
    if (!dn2cpp_datetime_try_parse_exact_core(s, fmt, &dt, Dn2CppDateDefaults::LegacyMinimum)) { out->dayNumber = 0; return false; }
    out->dayNumber = (int32_t)(dt.ticks() / DN2CPP_TPD);
    return true;
}
// Not dn2cpp_datetime_parse: DateOnly's refusal names DateOnly, so the failure has to
// be raised here rather than inherited from the DateTime parser it borrows.
Dn2CppDateOnly dn2cpp_dateonly_parse(Dn2CppString* s)
{
    if (s == nullptr) dn2cpp_throw_argument_null_param("s");
    Dn2CppDateOnly r;
    if (!dn2cpp_dateonly_try_parse(s, &r))
        dn2cpp_throw_sr1(&dn2cpp_format_exception_type, DN2CPP_SR_BAD_DATEONLY, s);
    return r;
}
Dn2CppDateOnly dn2cpp_dateonly_parse_exact(Dn2CppString* s, Dn2CppString* fmt)
{
    if (s == nullptr) dn2cpp_throw_argument_null_param("s");
    if (fmt == nullptr) dn2cpp_throw_argument_null_param("format");
    Dn2CppDateOnly r;
    if (!dn2cpp_dateonly_try_parse_exact(s, fmt, &r))
        dn2cpp_throw_sr1(&dn2cpp_format_exception_type, DN2CPP_SR_BAD_DATEONLY, s);
    return r;
}

// ===== System.TimeOnly =====
// A time within a day, stored as a tick count since midnight (0..863999999999 = TPD-1).
Dn2CppTimeOnly dn2cpp_timeonly_from_ticks(int64_t ticks) { return Dn2CppTimeOnly{ ticks }; }
Dn2CppTimeOnly dn2cpp_timeonly_hms(int32_t h, int32_t m, int32_t s)
{ return Dn2CppTimeOnly{ dn2cpp_dt_time_of_day_to_ticks(h, m, s, 0) }; }
Dn2CppTimeOnly dn2cpp_timeonly_hmsms(int32_t h, int32_t m, int32_t s, int32_t ms, int32_t us)
{
    int64_t ticks = dn2cpp_dt_time_of_day_to_ticks(h, m, s, ms);
    dn2cpp_dt_check_subsecond(us, "microsecond");
    return Dn2CppTimeOnly{ ticks + us * DN2CPP_TPUS };
}
Dn2CppTimeOnly dn2cpp_timeonly_from_timespan(Dn2CppTimeSpan ts) { return Dn2CppTimeOnly{ ts.ticks }; }
Dn2CppTimeOnly dn2cpp_timeonly_from_datetime(Dn2CppDateTime dt) { return Dn2CppTimeOnly{ dt.ticks() % DN2CPP_TPD }; }
int32_t dn2cpp_timeonly_hour(Dn2CppTimeOnly t) { return (int32_t)((t.ticks / DN2CPP_TPH) % 24); }
int32_t dn2cpp_timeonly_minute(Dn2CppTimeOnly t) { return (int32_t)((t.ticks / DN2CPP_TPM) % 60); }
int32_t dn2cpp_timeonly_second(Dn2CppTimeOnly t) { return (int32_t)((t.ticks / DN2CPP_TPS) % 60); }
int32_t dn2cpp_timeonly_millisecond(Dn2CppTimeOnly t) { return (int32_t)((t.ticks / DN2CPP_TPMS) % 1000); }
Dn2CppTimeOnly dn2cpp_timeonly_add(Dn2CppTimeOnly t, int64_t deltaTicks, int32_t* wrappedDays)
{
    // Split before adding, since the delta can cover the full Int64 range.
    int64_t days = deltaTicks / DN2CPP_TPD;
    int64_t ticks = t.ticks + deltaTicks % DN2CPP_TPD;
    if (ticks < 0)
    {
        ticks += DN2CPP_TPD;
        --days;
    }
    else if (ticks >= DN2CPP_TPD)
    {
        ticks -= DN2CPP_TPD;
        ++days;
    }
    if (wrappedDays != nullptr)
        *wrappedDays = static_cast<int32_t>(days);
    return Dn2CppTimeOnly{ ticks };
}
Dn2CppTimeOnly dn2cpp_timeonly_add_unit(Dn2CppTimeOnly t, double value, int64_t ticksPerUnit, int32_t* wrappedDays)
{
    int64_t delta = dn2cpp_convert_to_integer_native<int64_t>(value * static_cast<double>(ticksPerUnit));
    return dn2cpp_timeonly_add(t, delta, wrappedDays);
}
int32_t dn2cpp_timeonly_is_between(Dn2CppTimeOnly t, Dn2CppTimeOnly start, Dn2CppTimeOnly end)
{
    if (start.ticks > end.ticks)
        return t.ticks >= start.ticks || t.ticks < end.ticks;
    return t.ticks >= start.ticks && t.ticks < end.ticks;
}
// TimeOnly - TimeOnly = the wrapped elapsed TimeSpan: ((a-b)+day)%day, always in [0, 24h).
Dn2CppTimeSpan dn2cpp_timeonly_diff(Dn2CppTimeOnly a, Dn2CppTimeOnly b)
{ return Dn2CppTimeSpan{ (a.ticks - b.ticks + DN2CPP_TPD) % DN2CPP_TPD }; }
int32_t dn2cpp_timeonly_cmp(Dn2CppTimeOnly a, Dn2CppTimeOnly b)
{ return a.ticks < b.ticks ? -1 : (a.ticks > b.ticks ? 1 : 0); }
int32_t dn2cpp_timeonly_hash(Dn2CppTimeOnly t) { return (int32_t)t.ticks ^ (int32_t)(t.ticks >> 32); }

Dn2CppString* dn2cpp_timeonly_to_string(Dn2CppTimeOnly t)
{
    int h = (int)(t.ticks / DN2CPP_TPH), mi = (int)((t.ticks / DN2CPP_TPM) % 60);
    char buf[8];
    int n = std::snprintf(buf, sizeof(buf), "%02d:%02d", h, mi);
    return dn2cpp_string_from_utf8(buf, n);
}

// Standard single-char specifier -> its InvariantCulture time pattern (no date component).
static const char* dn2cpp_timeonly_standard_pattern(char16_t c)
{
    switch (c)
    {
        case u't': return "HH:mm";
        case u'T': return "HH:mm:ss";
        case u'O': case u'o': return "HH:mm:ss.fffffff";
        case u'R': case u'r': return "HH:mm:ss";
        default: return nullptr;
    }
}
Dn2CppString* dn2cpp_timeonly_format(Dn2CppTimeOnly t, Dn2CppString* fmt)
{
    int h = (int)(t.ticks / DN2CPP_TPH);
    int mi = (int)((t.ticks / DN2CPP_TPM) % 60);
    int s = (int)((t.ticks / DN2CPP_TPS) % 60);
    int frac7 = (int)(t.ticks % DN2CPP_TPS);
    const char16_t* pat; int32_t plen; char16_t patbuf[48];
    if (fmt == nullptr || fmt->length <= 1)
    {
        const char* sp;
        if (fmt == nullptr || fmt->length == 0) sp = "HH:mm"; // default == "t"
        else
        {
            sp = dn2cpp_timeonly_standard_pattern(fmt->chars[0]);
            if (sp == nullptr) dn2cpp_throw_format();
        }
        int32_t j = 0;
        while (sp[j] != '\0') { patbuf[j] = static_cast<char16_t>(static_cast<unsigned char>(sp[j])); j++; }
        pat = patbuf; plen = j;
    }
    else { pat = fmt->chars; plen = fmt->length; }
    int32_t cap = plen * 12 + 64;
    char16_t* out; Dn2CppString* res = dn2cpp_string_alloc(&out, cap);
    int32_t o = 0;
    // Time-only: placeholder date (0001-01-01, Monday); a date specifier in a custom format
    // renders that placeholder (a carve-out; .NET TimeOnly throws on date specifiers).
    dn2cpp_dt_format_custom(pat, plen, 1, 1, 1, 1, h, mi, s, frac7, 0, 0, false, out, o);
    res->length = static_cast<Dn2CppLength>(o); out[o] = u'\0';
    return res;
}
// Parse the invariant time forms [H]H:mm[:ss[.fffffff]] with an optional trailing AM/PM. The
// DateTime general parser rejects a bare time (no date), so this is a dedicated parser.
bool dn2cpp_timeonly_try_parse(Dn2CppString* s, Dn2CppTimeOnly* out)
{
    out->ticks = 0;
    if (s == nullptr) return false;
    const char16_t* p = s->chars; int i = 0, e = s->length;
    while (i < e && (p[i] == u' ' || p[i] == u'\t')) i++;
    while (e > i && (p[e - 1] == u' ' || p[e - 1] == u'\t')) e--;
    if (i >= e) return false;
    bool h12 = false, pm = false;
    if (e - i >= 2)
    {
        char16_t a = p[e - 2], b = p[e - 1];
        char16_t au = (a >= u'a' && a <= u'z') ? (char16_t)(a - 32) : a;
        char16_t bu = (b >= u'a' && b <= u'z') ? (char16_t)(b - 32) : b;
        if (bu == u'M' && (au == u'A' || au == u'P'))
        { h12 = true; pm = (au == u'P'); e -= 2; while (e > i && (p[e - 1] == u' ' || p[e - 1] == u'\t')) e--; }
    }
    int c, k = i;
    int h = (int)dn2cpp_parse_digits(p, e, k, 2, c); if (c == 0) return false;
    if (k >= e || p[k] != u':') return false; k++;
    int mi = (int)dn2cpp_parse_digits(p, e, k, 2, c); if (c == 0) return false;
    int ss = 0, frac = 0;
    if (k < e && p[k] == u':')
    {
        k++;
        ss = (int)dn2cpp_parse_digits(p, e, k, 2, c); if (c == 0) return false;
        if (k < e && p[k] == u'.')
        {
            k++;
            int fc; int64_t fv = dn2cpp_parse_digits(p, e, k, 7, fc); if (fc == 0) return false;
            for (int z = fc; z < 7; z++) fv *= 10;
            frac = (int)fv;
        }
    }
    if (k != e) return false;
    if (h12) { if (pm) { if (h != 12) h += 12; } else if (h == 12) h = 0; }
    if (h > 23 || mi > 59 || ss > 59) return false;
    out->ticks = dn2cpp_dt_time_to_ticks(h, mi, ss, 0) + frac;
    return true;
}
// ParseExact reuses the DateTime custom parser by prefixing a fixed date to both the format
// and the input (the custom parser requires a valid date part), then keeps the time-of-day.
bool dn2cpp_timeonly_try_parse_exact(Dn2CppString* s, Dn2CppString* fmt, Dn2CppTimeOnly* out)
{
    out->ticks = 0;
    if (s == nullptr || fmt == nullptr) return false;
    char16_t tpat[48]; int tlen;
    if (fmt->length == 1)
    {
        const char* sp = dn2cpp_timeonly_standard_pattern(fmt->chars[0]);
        if (sp == nullptr) return false;
        tlen = 0; while (sp[tlen] != '\0') { tpat[tlen] = (char16_t)(unsigned char)sp[tlen]; tlen++; }
    }
    else
    {
        if (fmt->length > 40) return false;
        tlen = fmt->length; for (int z = 0; z < tlen; z++) tpat[z] = fmt->chars[z];
    }
    char16_t pat[64]; int pl = 0; const char* dp = "yyyy-MM-dd ";
    for (int z = 0; dp[z]; z++) pat[pl++] = (char16_t)dp[z];
    for (int z = 0; z < tlen; z++) pat[pl++] = tpat[z];
    char16_t inb[80]; int il = 0; const char* ip = "0001-01-01 ";
    for (int z = 0; ip[z]; z++) inb[il++] = (char16_t)ip[z];
    if (s->length > 60) return false;
    for (int z = 0; z < s->length; z++) inb[il++] = s->chars[z];
    Dn2CppDateTime dt;
    if (!dn2cpp_dt_parse_custom(pat, pl, inb, il, &dt, Dn2CppDateDefaults::LegacyMinimum, nullptr)) return false;
    out->ticks = dt.ticks() % DN2CPP_TPD;
    return true;
}
Dn2CppTimeOnly dn2cpp_timeonly_parse(Dn2CppString* s)
{
    if (s == nullptr) dn2cpp_throw_argument_null_param("s");
    Dn2CppTimeOnly r;
    if (!dn2cpp_timeonly_try_parse(s, &r))
        dn2cpp_throw_sr1(&dn2cpp_format_exception_type, DN2CPP_SR_BAD_TIMEONLY, s);
    return r;
}
Dn2CppTimeOnly dn2cpp_timeonly_parse_exact(Dn2CppString* s, Dn2CppString* fmt)
{
    if (s == nullptr) dn2cpp_throw_argument_null_param("s");
    if (fmt == nullptr) dn2cpp_throw_argument_null_param("format");
    Dn2CppTimeOnly r;
    if (!dn2cpp_timeonly_try_parse_exact(s, fmt, &r))
        dn2cpp_throw_sr1(&dn2cpp_format_exception_type, DN2CPP_SR_BAD_TIMEONLY, s);
    return r;
}

bool dn2cpp_fmt_numeric(Dn2CppString* fmt)
{
    if (fmt == nullptr || fmt->length == 0)
        return false;
    char16_t c = fmt->chars[0];
    return c == u'D' || c == u'd' || c == u'X' || c == u'x';
}

// Templated on the member table's width: the int32 instantiation is what every
// sub-64-bit enum emits, the int64 one what a long/ulong-underlying [Flags] enum
// needs — its members do not survive the int32 model.
template <typename T>
static Dn2CppString* dn2cpp_enum_flags_to_string_t(T value, const T* vals,
                                                   Dn2CppString* const* names, int32_t count)
{
    using U = typename std::make_unsigned<T>::type;
    constexpr int32_t kBits = static_cast<int32_t>(sizeof(T) * 8);
    U rem = static_cast<U>(value);
    if (rem == 0)
    {
        // A zero value renders the zero-named member ("None"), else "0".
        for (int32_t i = 0; i < count; i++)
            if (vals[i] == 0)
                return names[i];
        return nullptr;
    }
    // Greedy decomposition: vals are sorted by descending unsigned value, so the
    // largest covered flags are consumed first.
    int32_t idx[kBits];
    int n = 0;
    for (int32_t i = 0; i < count && n < kBits; i++)
    {
        U v = static_cast<U>(vals[i]);
        if (v != 0 && (rem & v) == v)
        {
            idx[n++] = i;
            rem &= ~v;
        }
    }
    if (rem != 0)
        return nullptr; // leftover bits -> caller renders the decimal value
    int32_t total = (n - 1) * 2; // ", " separators
    for (int k = 0; k < n; k++)
        total += names[idx[k]]->length;
    char16_t* dst;
    Dn2CppString* s = dn2cpp_string_alloc(&dst, total);
    int32_t o = 0;
    // idx is in descending-value order; emit in reverse for .NET's ascending list.
    for (int k = n - 1; k >= 0; k--)
    {
        Dn2CppString* nm = names[idx[k]];
        std::memcpy(dst + o, nm->chars, static_cast<size_t>(nm->length) * sizeof(char16_t));
        o += nm->length;
        if (k > 0)
        {
            dst[o++] = u',';
            dst[o++] = u' ';
        }
    }
    return s;
}

Dn2CppString* dn2cpp_enum_flags_to_string(int32_t value, const int32_t* vals,
                                          Dn2CppString* const* names, int32_t count)
{
    return dn2cpp_enum_flags_to_string_t(value, vals, names, count);
}

Dn2CppString* dn2cpp_enum_flags_to_string64(int64_t value, const int64_t* vals,
                                            Dn2CppString* const* names, int32_t count)
{
    return dn2cpp_enum_flags_to_string_t(value, vals, names, count);
}

Dn2CppString* dn2cpp_char_to_string(char16_t c)
{
    char16_t* dst;
    Dn2CppString* s = dn2cpp_string_alloc(&dst, 1);
    dst[0] = c;
    return s;
}

Dn2CppString* dn2cpp_string_from_utf32(int32_t cp)
{
    char16_t* dst;
    if (cp <= 0xFFFF)
    {
        Dn2CppString* s = dn2cpp_string_alloc(&dst, 1);
        dst[0] = (char16_t)cp;
        return s;
    }
    Dn2CppString* s = dn2cpp_string_alloc(&dst, 2);
    dst[0] = (char16_t)(((cp - 0x10000) >> 10) + 0xD800);
    dst[1] = (char16_t)(((cp - 0x10000) & 0x3FF) + 0xDC00);
    return s;
}

// ── Boxed type-infos for this namespace's value types ────────────────────────
// These live here, not with the other primitives in dn2cpp_typeinfo.cpp, and they
// spell their tostring/gethashcode/equals slots rather than leaving them null for
// a dispatcher if-chain to sort out. Both serve one end: a program that never
// mentions a date type must not link this translation unit. Static archives link
// at .o granularity, so one naming reference from the always-linked
// dn2cpp_typeinfo.cpp.o would drag all of it into a hello world.

static Dn2CppString* dn2cpp_timespan_box_tostring(Dn2CppObject* o)
{ return dn2cpp_timespan_to_string(*dn2cpp_boxed<Dn2CppTimeSpan>(o)); }
static int32_t dn2cpp_timespan_box_hash(Dn2CppObject* o)
{ return dn2cpp_timespan_hash(*dn2cpp_boxed<Dn2CppTimeSpan>(o)); }
static int32_t dn2cpp_timespan_box_equals(Dn2CppObject* a, Dn2CppObject* b)
{
    return (b != nullptr && b->type == &dn2cpp_timespan_type
            && dn2cpp_boxed<Dn2CppTimeSpan>(a)->ticks == dn2cpp_boxed<Dn2CppTimeSpan>(b)->ticks) ? 1 : 0;
}
// $"{ts:c}" / string.Format("{0:g}", ts). The date formatters are culture-invariant,
// so the NumberFormatInfo the numeric holes thread through is unused here.

// DateTime formats as the invariant "G" (current culture is not modeled), and
// Equals compares ticks only — Kind is ignored, matching .NET.
static Dn2CppString* dn2cpp_datetime_box_tostring(Dn2CppObject* o)
{ return dn2cpp_datetime_to_string(*dn2cpp_boxed<Dn2CppDateTime>(o)); }
static int32_t dn2cpp_datetime_box_hash(Dn2CppObject* o)
{ return dn2cpp_datetime_hash(*dn2cpp_boxed<Dn2CppDateTime>(o)); }
static int32_t dn2cpp_datetime_box_equals(Dn2CppObject* a, Dn2CppObject* b)
{
    return (b != nullptr && b->type == &dn2cpp_datetime_type
            && dn2cpp_boxed<Dn2CppDateTime>(a)->ticks() == dn2cpp_boxed<Dn2CppDateTime>(b)->ticks()) ? 1 : 0;
}

// DateTimeOffset hashes and compares by its UTC instant, not its offset:
// 12:00+00:00 equals 13:00+01:00.
static Dn2CppString* dn2cpp_datetimeoffset_box_tostring(Dn2CppObject* o)
{ return dn2cpp_datetimeoffset_to_string(*dn2cpp_boxed<Dn2CppDateTimeOffset>(o)); }
static int32_t dn2cpp_datetimeoffset_box_hash(Dn2CppObject* o)
{ return dn2cpp_datetimeoffset_hash(*dn2cpp_boxed<Dn2CppDateTimeOffset>(o)); }
static int32_t dn2cpp_datetimeoffset_box_equals(Dn2CppObject* a, Dn2CppObject* b)
{
    return (b != nullptr && b->type == &dn2cpp_datetimeoffset_type
            && dn2cpp_datetimeoffset_equals(*dn2cpp_boxed<Dn2CppDateTimeOffset>(a),
                                            *dn2cpp_boxed<Dn2CppDateTimeOffset>(b))) ? 1 : 0;
}

static Dn2CppString* dn2cpp_dateonly_box_tostring(Dn2CppObject* o)
{ return dn2cpp_dateonly_to_string(*dn2cpp_boxed<Dn2CppDateOnly>(o)); }
static int32_t dn2cpp_dateonly_box_hash(Dn2CppObject* o)
{ return dn2cpp_dateonly_hash(*dn2cpp_boxed<Dn2CppDateOnly>(o)); }
static int32_t dn2cpp_dateonly_box_equals(Dn2CppObject* a, Dn2CppObject* b)
{
    return (b != nullptr && b->type == &dn2cpp_dateonly_type
            && dn2cpp_boxed<Dn2CppDateOnly>(a)->dayNumber
                   == dn2cpp_boxed<Dn2CppDateOnly>(b)->dayNumber) ? 1 : 0;
}

static Dn2CppString* dn2cpp_timeonly_box_tostring(Dn2CppObject* o)
{ return dn2cpp_timeonly_to_string(*dn2cpp_boxed<Dn2CppTimeOnly>(o)); }
static int32_t dn2cpp_timeonly_box_hash(Dn2CppObject* o)
{ return dn2cpp_timeonly_hash(*dn2cpp_boxed<Dn2CppTimeOnly>(o)); }
static int32_t dn2cpp_timeonly_box_equals(Dn2CppObject* a, Dn2CppObject* b)
{
    return (b != nullptr && b->type == &dn2cpp_timeonly_type
            && dn2cpp_boxed<Dn2CppTimeOnly>(a)->ticks == dn2cpp_boxed<Dn2CppTimeOnly>(b)->ticks) ? 1 : 0;
}

Dn2CppString* dn2cpp_format_boxed_datetime(Dn2CppObject* box, Dn2CppString* fmt, int32_t kind)
{
    switch (kind)
    {
        case DN2CPP_DATE_FORMAT_DATETIME:
            return dn2cpp_datetime_format(*dn2cpp_boxed<Dn2CppDateTime>(box), fmt);
        case DN2CPP_DATE_FORMAT_TIMESPAN:
            return dn2cpp_timespan_format(*dn2cpp_boxed<Dn2CppTimeSpan>(box), fmt);
        case DN2CPP_DATE_FORMAT_DATETIMEOFFSET:
            return dn2cpp_datetimeoffset_format(*dn2cpp_boxed<Dn2CppDateTimeOffset>(box), fmt);
        case DN2CPP_DATE_FORMAT_DATEONLY:
            return dn2cpp_dateonly_format(*dn2cpp_boxed<Dn2CppDateOnly>(box), fmt);
        case DN2CPP_DATE_FORMAT_TIMEONLY:
            return dn2cpp_timeonly_format(*dn2cpp_boxed<Dn2CppTimeOnly>(box), fmt);
        default:
            return nullptr;
    }
}

// Constant-initialized (dn2cpp_ti_with_typeobject is constexpr and a static
// function's address is a constant expression), so the mutual type/type_obj
// reference across this and dn2cpp_typeinfo.cpp needs no dynamic initializer and
// has no order dependency.
//
// DN2CPP_TF_NOT_MARSHALABLE on DateTime and DateTimeOffset, and on neither of the
// other four. These type-infos are hand-written, so the emitter's marshalling
// classifier never sees them and the flag has to be stated here: DateTime and
// DateTimeOffset carry TypeAttributes.AutoLayout, so Marshal.SizeOf raises
// ArgumentException for both, while TimeSpan (8), DateOnly (4), TimeOnly (8) and
// Decimal are sequential and answer at exactly the sizes these structs stamp as
// instanceSize. The flag is about AutoLayout, not width (see CppEmitter's
// s_intrinsicStructExtents).
//
// ---- The date/time handles' reflection field tables ----
//
// Runtime-OWNED handles carry only what is written here, so an absent table answers
// "this type has no fields" — a wrong answer that reads like a true one. These rows
// are real .NET's exact public field surface for the three types that have one;
// DateOnly and TimeOnly have none, so their absent tables are already right. The
// argument for hand-writing rather than binding emitted metadata is at
// dn2cpp_primflds_bool in dn2cpp_typeinfo.cpp.
#define DN2CPP_TSFLD_I8(nm, val) \
    static Dn2CppObject* dn2cpp_ownfld_timespan_##nm(Dn2CppObject*) \
    { int64_t v = (val); return dn2cpp_box(&dn2cpp_int64_type, &v, sizeof(v)); }
#define DN2CPP_TSFLD_I8_ROW(nm) \
    { #nm, &dn2cpp_timespan_type, &dn2cpp_int64_type, \
      DN2CPP_FLDA_STATIC | DN2CPP_FLDA_PUBLIC | DN2CPP_FLDA_LITERAL, \
      dn2cpp_ownfld_timespan_##nm, nullptr, nullptr, 0, 0x8056, 0 }
#define DN2CPP_TSFLD_TS(nm, ticksVal) \
    static Dn2CppObject* dn2cpp_ownfld_timespan_##nm(Dn2CppObject*) \
    { Dn2CppTimeSpan v = { (ticksVal) }; return dn2cpp_box(&dn2cpp_timespan_type, &v, sizeof(v)); }
#define DN2CPP_TSFLD_TS_ROW(nm) \
    { #nm, &dn2cpp_timespan_type, &dn2cpp_timespan_type, \
      DN2CPP_FLDA_STATIC | DN2CPP_FLDA_PUBLIC | DN2CPP_FLDA_INITONLY, \
      dn2cpp_ownfld_timespan_##nm, nullptr, nullptr, 0, 0x36, 0 }
DN2CPP_TSFLD_TS(Zero, 0)
DN2CPP_TSFLD_TS(MaxValue, 9223372036854775807LL)
DN2CPP_TSFLD_TS(MinValue, (-9223372036854775807LL - 1))
DN2CPP_TSFLD_I8(NanosecondsPerTick, 100)
DN2CPP_TSFLD_I8(TicksPerMicrosecond, 10)
DN2CPP_TSFLD_I8(TicksPerMillisecond, 10000)
DN2CPP_TSFLD_I8(TicksPerSecond, 10000000)
DN2CPP_TSFLD_I8(TicksPerMinute, 600000000)
DN2CPP_TSFLD_I8(TicksPerHour, 36000000000LL)
DN2CPP_TSFLD_I8(TicksPerDay, 864000000000LL)
DN2CPP_TSFLD_I8(MicrosecondsPerMillisecond, 1000)
DN2CPP_TSFLD_I8(MicrosecondsPerSecond, 1000000)
DN2CPP_TSFLD_I8(MicrosecondsPerMinute, 60000000)
DN2CPP_TSFLD_I8(MicrosecondsPerHour, 3600000000LL)
DN2CPP_TSFLD_I8(MicrosecondsPerDay, 86400000000LL)
DN2CPP_TSFLD_I8(MillisecondsPerSecond, 1000)
DN2CPP_TSFLD_I8(MillisecondsPerMinute, 60000)
DN2CPP_TSFLD_I8(MillisecondsPerHour, 3600000)
DN2CPP_TSFLD_I8(MillisecondsPerDay, 86400000)
DN2CPP_TSFLD_I8(SecondsPerMinute, 60)
DN2CPP_TSFLD_I8(SecondsPerHour, 3600)
DN2CPP_TSFLD_I8(SecondsPerDay, 86400)
DN2CPP_TSFLD_I8(MinutesPerHour, 60)
DN2CPP_TSFLD_I8(MinutesPerDay, 1440)
// The one Int32 among them, and the one row a copy-paste would get wrong.
static Dn2CppObject* dn2cpp_ownfld_timespan_HoursPerDay(Dn2CppObject*)
{ int32_t v = 24; return dn2cpp_box(&dn2cpp_int32_type, &v, sizeof(v)); }
DN2CPP_NATIVE_FIELDS(dn2cpp_ownflds_timespan,
    DN2CPP_TSFLD_TS_ROW(Zero), DN2CPP_TSFLD_TS_ROW(MaxValue), DN2CPP_TSFLD_TS_ROW(MinValue),
    DN2CPP_TSFLD_I8_ROW(NanosecondsPerTick),
    DN2CPP_TSFLD_I8_ROW(TicksPerMicrosecond), DN2CPP_TSFLD_I8_ROW(TicksPerMillisecond),
    DN2CPP_TSFLD_I8_ROW(TicksPerSecond), DN2CPP_TSFLD_I8_ROW(TicksPerMinute),
    DN2CPP_TSFLD_I8_ROW(TicksPerHour), DN2CPP_TSFLD_I8_ROW(TicksPerDay),
    DN2CPP_TSFLD_I8_ROW(MicrosecondsPerMillisecond), DN2CPP_TSFLD_I8_ROW(MicrosecondsPerSecond),
    DN2CPP_TSFLD_I8_ROW(MicrosecondsPerMinute), DN2CPP_TSFLD_I8_ROW(MicrosecondsPerHour),
    DN2CPP_TSFLD_I8_ROW(MicrosecondsPerDay),
    DN2CPP_TSFLD_I8_ROW(MillisecondsPerSecond), DN2CPP_TSFLD_I8_ROW(MillisecondsPerMinute),
    DN2CPP_TSFLD_I8_ROW(MillisecondsPerHour), DN2CPP_TSFLD_I8_ROW(MillisecondsPerDay),
    DN2CPP_TSFLD_I8_ROW(SecondsPerMinute), DN2CPP_TSFLD_I8_ROW(SecondsPerHour),
    DN2CPP_TSFLD_I8_ROW(SecondsPerDay),
    DN2CPP_TSFLD_I8_ROW(MinutesPerHour), DN2CPP_TSFLD_I8_ROW(MinutesPerDay),
    { "HoursPerDay", &dn2cpp_timespan_type, &dn2cpp_int32_type,
      DN2CPP_FLDA_STATIC | DN2CPP_FLDA_PUBLIC | DN2CPP_FLDA_LITERAL,
      dn2cpp_ownfld_timespan_HoursPerDay, nullptr, nullptr, 0, 0x8056, 0 },
);
#undef DN2CPP_TSFLD_I8
#undef DN2CPP_TSFLD_I8_ROW
#undef DN2CPP_TSFLD_TS
#undef DN2CPP_TSFLD_TS_ROW

#define DN2CPP_DTFLD(nm, ticksVal, kindVal) \
    static Dn2CppObject* dn2cpp_ownfld_datetime_##nm(Dn2CppObject*) \
    { Dn2CppDateTime v = dn2cpp_dt_word((ticksVal), (kindVal)); \
      return dn2cpp_box(&dn2cpp_datetime_type, &v, sizeof(v)); }
#define DN2CPP_DTFLD_ROW(nm) \
    { #nm, &dn2cpp_datetime_type, &dn2cpp_datetime_type, \
      DN2CPP_FLDA_STATIC | DN2CPP_FLDA_PUBLIC | DN2CPP_FLDA_INITONLY, \
      dn2cpp_ownfld_datetime_##nm, nullptr, nullptr, 0, 0x36, 0 }
DN2CPP_DTFLD(MinValue, 0, 0)
DN2CPP_DTFLD(MaxValue, DN2CPP_DT_MAX_TICKS, 0)
// UnixEpoch is the one of the three that is Utc-kinded, which its ToString shows.
DN2CPP_DTFLD(UnixEpoch, 621355968000000000LL, 1)
DN2CPP_NATIVE_FIELDS(dn2cpp_ownflds_datetime,
    DN2CPP_DTFLD_ROW(MinValue), DN2CPP_DTFLD_ROW(MaxValue), DN2CPP_DTFLD_ROW(UnixEpoch),
);
#undef DN2CPP_DTFLD
#undef DN2CPP_DTFLD_ROW

#define DN2CPP_DTOFLD(nm, ticksVal) \
    static Dn2CppObject* dn2cpp_ownfld_dto_##nm(Dn2CppObject*) \
    { Dn2CppDateTimeOffset v = { (ticksVal), 0 }; \
      return dn2cpp_box(&dn2cpp_datetimeoffset_type, &v, sizeof(v)); }
#define DN2CPP_DTOFLD_ROW(nm) \
    { #nm, &dn2cpp_datetimeoffset_type, &dn2cpp_datetimeoffset_type, \
      DN2CPP_FLDA_STATIC | DN2CPP_FLDA_PUBLIC | DN2CPP_FLDA_INITONLY, \
      dn2cpp_ownfld_dto_##nm, nullptr, nullptr, 0, 0x36, 0 }
DN2CPP_DTOFLD(MinValue, 0)
DN2CPP_DTOFLD(MaxValue, DN2CPP_DT_MAX_TICKS)
DN2CPP_DTOFLD(UnixEpoch, 621355968000000000LL)
DN2CPP_NATIVE_FIELDS(dn2cpp_ownflds_dto,
    DN2CPP_DTOFLD_ROW(MinValue), DN2CPP_DTOFLD_ROW(MaxValue), DN2CPP_DTOFLD_ROW(UnixEpoch),
);
#undef DN2CPP_DTOFLD
#undef DN2CPP_DTOFLD_ROW

extern const Dn2CppType dn2cpp_timespan_type_obj;
DN2CPP_NATIVE_TYPE_REFLECTION_ATTRS(dn2cpp_timespan_type_reflection, DN2CPP_TA_SEQUENTIAL_SERIALIZABLE_VALUETYPE, dn2cpp_ownflds_timespan, 25, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, nullptr, nullptr, {}, 0, DN2CPP_TA_DECLARED_NONPUBLIC_CCTOR);
static_assert(dn2cpp_timespan_type_reflection_rows[0].ilAttrs == DN2CPP_TA_SEQUENTIAL_SERIALIZABLE_VALUETYPE
    && dn2cpp_timespan_type_reflection_rows[0].eventCount == 0
    && dn2cpp_timespan_type_reflection_rows[0].activation == DN2CPP_TA_DECLARED_NONPUBLIC_CCTOR);
const Dn2CppTypeInfo dn2cpp_timespan_type = dn2cpp_ti_with_typeobject({ "System.TimeSpan", nullptr, nullptr, nullptr, &dn2cpp_timespan_box_tostring, &dn2cpp_timespan_box_hash, &dn2cpp_timespan_box_equals, 0, 0, 0, 0, 0, 0, (int32_t)sizeof(Dn2CppTimeSpan), 0, (DN2CPP_TF_VALUETYPE | DN2CPP_TF_SEALED), 0, 0, DN2CPP_DATE_FORMAT_TIMESPAN, dn2cpp_timespan_type_reflection }, &dn2cpp_timespan_type_obj);
const Dn2CppType dn2cpp_timespan_type_obj = { { &dn2cpp_type_type }, &dn2cpp_timespan_type };
extern const Dn2CppType dn2cpp_datetime_type_obj;
DN2CPP_NATIVE_TYPE_REFLECTION_ATTRS(dn2cpp_datetime_type_reflection, DN2CPP_TA_SEALED_SERIALIZABLE, dn2cpp_ownflds_datetime, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, nullptr, nullptr, {}, 0, DN2CPP_TA_DECLARED_NONPUBLIC_CCTOR);
const Dn2CppTypeInfo dn2cpp_datetime_type = dn2cpp_ti_with_typeobject({ "System.DateTime", nullptr, nullptr, nullptr, &dn2cpp_datetime_box_tostring, &dn2cpp_datetime_box_hash, &dn2cpp_datetime_box_equals, 0, 0, 0, 0, 0, 0, (int32_t)sizeof(Dn2CppDateTime), 0, (DN2CPP_TF_VALUETYPE | DN2CPP_TF_SEALED | DN2CPP_TF_NOT_MARSHALABLE), 0, 0, DN2CPP_DATE_FORMAT_DATETIME, dn2cpp_datetime_type_reflection }, &dn2cpp_datetime_type_obj);
const Dn2CppType dn2cpp_datetime_type_obj = { { &dn2cpp_type_type }, &dn2cpp_datetime_type };
extern const Dn2CppType dn2cpp_datetimeoffset_type_obj;
DN2CPP_NATIVE_TYPE_REFLECTION_ATTRS(dn2cpp_datetimeoffset_type_reflection, DN2CPP_TA_SEALED_SERIALIZABLE, dn2cpp_ownflds_dto, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, nullptr, nullptr, {}, 0, DN2CPP_TA_DECLARED_NONPUBLIC_CCTOR);
const Dn2CppTypeInfo dn2cpp_datetimeoffset_type = dn2cpp_ti_with_typeobject({ "System.DateTimeOffset", nullptr, nullptr, nullptr, &dn2cpp_datetimeoffset_box_tostring, &dn2cpp_datetimeoffset_box_hash, &dn2cpp_datetimeoffset_box_equals, 0, 0, 0, 0, 0, 0, (int32_t)sizeof(Dn2CppDateTimeOffset), 0, (DN2CPP_TF_VALUETYPE | DN2CPP_TF_SEALED | DN2CPP_TF_NOT_MARSHALABLE), 0, 0, DN2CPP_DATE_FORMAT_DATETIMEOFFSET, dn2cpp_datetimeoffset_type_reflection }, &dn2cpp_datetimeoffset_type_obj);
const Dn2CppType dn2cpp_datetimeoffset_type_obj = { { &dn2cpp_type_type }, &dn2cpp_datetimeoffset_type };
extern const Dn2CppType dn2cpp_dateonly_type_obj;
const Dn2CppTypeInfo dn2cpp_dateonly_type = dn2cpp_ti_with_typeobject({ "System.DateOnly", nullptr, nullptr, nullptr, &dn2cpp_dateonly_box_tostring, &dn2cpp_dateonly_box_hash, &dn2cpp_dateonly_box_equals, 0, 0, 0, 0, 0, 0, (int32_t)sizeof(Dn2CppDateOnly), 0, (DN2CPP_TF_VALUETYPE | DN2CPP_TF_SEALED), 0, 0, DN2CPP_DATE_FORMAT_DATEONLY, dn2cpp_sequential_valuetype_reflection }, &dn2cpp_dateonly_type_obj);
const Dn2CppType dn2cpp_dateonly_type_obj = { { &dn2cpp_type_type }, &dn2cpp_dateonly_type };
extern const Dn2CppType dn2cpp_timeonly_type_obj;
const Dn2CppTypeInfo dn2cpp_timeonly_type = dn2cpp_ti_with_typeobject({ "System.TimeOnly", nullptr, nullptr, nullptr, &dn2cpp_timeonly_box_tostring, &dn2cpp_timeonly_box_hash, &dn2cpp_timeonly_box_equals, 0, 0, 0, 0, 0, 0, (int32_t)sizeof(Dn2CppTimeOnly), 0, (DN2CPP_TF_VALUETYPE | DN2CPP_TF_SEALED), 0, 0, DN2CPP_DATE_FORMAT_TIMEONLY, dn2cpp_sequential_valuetype_reflection }, &dn2cpp_timeonly_type_obj);
const Dn2CppType dn2cpp_timeonly_type_obj = { { &dn2cpp_type_type }, &dn2cpp_timeonly_type };
