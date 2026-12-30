using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// A store through an unbox pointer writes only the bytes of the type. Every reader of the
// box must see that value, whichever sign the box held before.
namespace UnboxPointerStoreSubset
{
    internal enum Depth : short { Floor = -5, Surface = 7 }
    internal enum Tilt : sbyte { Left = -5, Right = 7 }

    internal static class Program
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Store<T>(ref T target, T value) => target = value;

        private static object Written<T>(T before, T after) where T : struct
        {
            object box = before;
            Store(ref Unsafe.Unbox<T>(box), after);
            return box;
        }

        private static void Integer<T>(T before, T after) where T : struct, IConvertible, IEquatable<T>
        {
            object box = Written(before, after), same = after;
            var longs = new long[1];
            ((Array)longs).SetValue(box, 0);
            Console.WriteLine(typeof(T).Name + " " + ((T)box).ToInt32(null) + " " + ((T?)box).Value.ToInt32(null)
                + " " + (int)box.ToString()[0] + "/" + box.ToString().Length + " " + Convert.ToInt64(box) + " " + longs[0]
                + " equals=" + box.Equals(same) + "/" + same.Equals(box) + "/" + after.Equals(box)
                + "/" + ((IEquatable<T>)box).Equals(after)
                + " hash=" + (box.GetHashCode() == after.GetHashCode())
                + " key=" + new Dictionary<object, int> { [same] = 1 }.ContainsKey(box));
        }

        private static void Enumeration<T>(T before, T after) where T : struct, Enum
        {
            object box = Written(before, after), same = after;
            Console.WriteLine(typeof(T).Name + " " + (T)box + " " + box + " " + ((Enum)box).ToString("D")
                + " " + Convert.ToInt32(box) + " " + Convert.ToDouble(box) + " " + Convert.ToString(box)
                + " " + Enum.GetName(typeof(T), box) + " " + typeof(T).GetField("value__").GetValue(box)
                + " equals=" + box.Equals(same) + " hash=" + (box.GetHashCode() == same.GetHashCode())
                + " flag=" + ((Enum)box).HasFlag(after));
        }

        internal static void Run()
        {
            Console.WriteLine("== stores through unbox pointers ==");
            Integer<short>(7, -5);
            Integer<short>(-5, 7);
            Integer<sbyte>(7, -5);
            Integer<sbyte>(-5, 7);
            Integer<ushort>(7, 65531);
            Integer<ushort>(65531, 7);
            Integer('A', '\uFFFB');
            Integer('\uFFFB', 'A');
            Enumeration(Depth.Surface, Depth.Floor);
            Enumeration(Depth.Floor, Depth.Surface);
            Enumeration(Tilt.Right, Tilt.Left);
            Enumeration(Tilt.Left, Tilt.Right);
            // The library boxes a converted value at the width of its type too.
            object converted = Convert.ChangeType(-5, typeof(short));
            Console.WriteLine("converted " + (int)(short)converted + " " + converted + " " + converted.Equals((short)-5));
            // Native memory next to the value belongs to somebody else.
            IntPtr memory = Marshal.AllocHGlobal(8);
            Marshal.WriteInt64(memory, 0);
            Marshal.StructureToPtr((object)(short)-5, memory, false);
            Console.WriteLine("marshalled " + Marshal.ReadInt64(memory) + " " + Marshal.PtrToStructure(memory, typeof(short)));
            Marshal.FreeHGlobal(memory);
            Console.WriteLine("invoked " + typeof(Math).GetMethod("Sign", new[] { typeof(short) })
                .Invoke(null, new[] { Written<short>(7, -5) }));
            Console.WriteLine("invoked " + typeof(Depth).GetMethod("HasFlag")
                .Invoke(Written(Depth.Surface, Depth.Floor), new object[] { Depth.Floor }));
            Console.WriteLine("stores through unbox pointers end");
        }
    }
}
