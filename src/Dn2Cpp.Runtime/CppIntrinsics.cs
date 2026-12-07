namespace Dn2Cpp.Runtime;

/// <summary>Optional optimization hints for the native C++ compiler.</summary>
public static class CppIntrinsics
{
    /// <summary>Whether the native compiler can prove <paramref name="value"/> constant
    /// at this call site. Returns false on the CLR or when the compiler cannot tell.
    /// Both paths must produce the same result.</summary>
    public static bool IsKnownConstant(int value) => false;
}
