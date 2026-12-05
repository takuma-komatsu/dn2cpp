using System;
using System.Runtime.InteropServices;

// Marshal.OffsetOf reads the unmanaged layout with literal or runtime field names.
// The Type overload still needs a known owner. Size and copies below use a blittable
// value type, whose unmanaged layout equals its native representation.
namespace StructMarshalOffsetOfSubset;

struct Point3
{
    public int X;
    public int Y;
    public double Z;
}

unsafe class Program
{
    internal static void RuntimeFieldOffsets(string boolName, string pointerName)
    {
        Func<string, IntPtr> bound = Marshal.OffsetOf<SizeOfOffsetOfSubset.ByteThenBool>;
        Console.WriteLine("runtime offset: bool=" + (long)Marshal.OffsetOf<SizeOfOffsetOfSubset.ByteThenBool>(boolName)
            + " bound=" + (long)bound(boolName)
            + " pointer=" + (long)Marshal.OffsetOf(typeof(SizeOfOffsetOfSubset.PtrThenInt), pointerName));
        ReportOffsetFailure<SizeOfOffsetOfSubset.ByteThenBool>(null);
        ReportOffsetFailure<SizeOfOffsetOfSubset.ByteThenBool>(boolName + "\0");
        ReportOffsetFailure<SizeOfOffsetOfSubset.AutoLaidOut>("A");
    }

    private static void ReportOffsetFailure<T>(string name)
    {
        try
        {
            Console.WriteLine("runtime offset: unexpected value " + (long)Marshal.OffsetOf<T>(name));
        }
        catch (ArgumentException e)
        {
            Console.WriteLine("runtime offset: " + e.GetType().Name + ":" + (e.ParamName ?? "<none>"));
        }
    }

    internal static void __GateEntry()
    {
        // OffsetOf<T>(string): the field byte offsets of a blittable sequential struct.
        Console.WriteLine((long)Marshal.OffsetOf<Point3>("X"));        // 0
        Console.WriteLine((long)Marshal.OffsetOf<Point3>("Y"));        // 4
        Console.WriteLine((long)Marshal.OffsetOf<Point3>("Z"));        // 8
        // nameof lowers to the same ldstr literal as a quoted name.
        Console.WriteLine((long)Marshal.OffsetOf<Point3>(nameof(Point3.Y))); // 4

        // OffsetOf(Type, string): the non-generic form, type via typeof().
        Console.WriteLine((long)Marshal.OffsetOf(typeof(Point3), "Z")); // 8

        // SizeOf(Type): the non-generic form reads instanceSize at runtime.
        Console.WriteLine(Marshal.SizeOf(typeof(Point3)));             // 16
        Console.WriteLine(Marshal.SizeOf(typeof(int)));               // 4
        Console.WriteLine(Marshal.SizeOf(typeof(double)));            // 8

        // Non-generic PtrToStructure(IntPtr, Type) / StructureToPtr(object, IntPtr, bool):
        // round trip a boxed struct through a native buffer.
        Point3 src = new Point3 { X = 7, Y = 11, Z = 2.5 };
        IntPtr buf = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(Point3)));
        Marshal.StructureToPtr((object)src, buf, false);
        object boxed = Marshal.PtrToStructure(buf, typeof(Point3));
        Point3 dst = (Point3)boxed;
        Console.WriteLine(dst.X);                                     // 7
        Console.WriteLine(dst.Y);                                     // 11
        Console.WriteLine(dst.Z);                                     // 2.5

        // Mutate through the native buffer and re-read: confirms a real memcpy.
        Point3* p = (Point3*)buf;
        p->X = 100;
        Point3 dst2 = (Point3)Marshal.PtrToStructure(buf, typeof(Point3));
        Console.WriteLine(dst2.X);                                    // 100
        Console.WriteLine(dst2.Y);                                    // 11 (untouched)
        Console.WriteLine(src.X);                                     // 7  (source unchanged)
        Marshal.FreeHGlobal(buf);
    }
}
