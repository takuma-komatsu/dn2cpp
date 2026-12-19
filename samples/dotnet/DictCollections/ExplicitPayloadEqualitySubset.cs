#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ExplicitPayloadEqualitySubset;

internal static class Program
{
    public static void __GateEntry()
    {
        // An ordinary value wrapper around interop storage and a managed owner.
        // Distinct NaN payloads and signed zero must use CLR field equality, not memcmp.
        var owner = new object();
        float nan1 = BitConverter.Int32BitsToSingle(0x7fc00001);
        float nan2 = BitConverter.Int32BitsToSingle(0x7fc00002);
        var value = MakeEntry(1, 0.0f, nan1, owner);
        var match = MakeEntry(1, -0.0f, nan2, owner);
        var wrongOwner = MakeEntry(1, -0.0f, nan2, new object());
        var wrongTag = MakeEntry(2, -0.0f, nan2, owner);
        var wrongPayload = MakeEntry(1, 1.0f, nan2, owner);
        IList<Entry> entries = new[] { wrongOwner, wrongTag, wrongPayload, value };
        if (entries.IndexOf(match) != 3 || entries.IndexOf(default) != -1)
            throw new InvalidOperationException("explicit payload array equality");

        var dictionary = new Dictionary<Entry, int> { [value] = 7 };
        if (!dictionary.TryGetValue(match, out int result) || result != 7
            || dictionary.ContainsKey(wrongOwner) || dictionary.ContainsKey(wrongTag)
            || dictionary.ContainsKey(wrongPayload))
            throw new InvalidOperationException("explicit payload dictionary equality and hash");

        Console.WriteLine("explicit-payload-equality:True");
        RunDefaultValueEquality();
    }

    private static void RunDefaultValueEquality()
    {
        var negativeZero = new Aliased(-0.0f);
        Check("float-alias", CompareMouths(new Aliased(0.0f), negativeZero, equal: false)
            && CompareMouths(negativeZero, negativeZero, equal: true));
        Check("packed", CompareMouths(new Packed(0.0), new Packed(-0.0), equal: true));

        var owner = new Owner(1);
        var left = new Mixed(new Part(3), new Part(4), owner);
        var right = new Mixed(new Part(9), new Part(10), new Owner(1));
        Check("multiple-fields", CompareMouths(left, right, equal: true)
            && CompareMouths(left, new Mixed(new Part(9), new Part(11), owner), equal: false)
            && CompareMouths(left, new Mixed(new Part(9), new Part(10), new Owner(2)), equal: false));
        object boxed = left;
        var sameOwner = new Mixed(new Part(9), new Part(10), owner);
        owner.Visits = 0;
        Check("boxed-field-copies", boxed.Equals(sameOwner) && boxed.Equals(sameOwner)
            && ((Mixed)boxed).FirstValue == 3 && ((Mixed)boxed).SecondValue == 4
            && owner.Visits == 2);

        object changing = new Mixed(new Part(9), new Part(10), owner);
        Owner.Target = (ITag)changing;
        object alreadySet = new Mixed(new Part(3), new Part(4), owner, tag: 1);
        Check("live-boxed-right", alreadySet.Equals(changing) && ((Mixed)changing).Tag == 1);

        var present = new Optional { Value = new NullAware() };
        var absent = new Optional();
        Check("nullable-null-operand", present.Equals(absent) && !absent.Equals(present));
        var nullableHash = new HashSelection(null);
        _ = nullableHash.GetHashCode();
        Check("nullable-empty-hash-selection", FirstHash.Calls == 0 && NextHash.Calls == 0);
        nullableHash = new HashSelection(new FirstHash());
        _ = nullableHash.GetHashCode();
        Check("nullable-filled-hash-selection", FirstHash.Calls == 1 && NextHash.Calls == 0);

        Check("boxed-native-int", CompareMouths(new NativeIntField((nint)(-1)), new NativeIntField((nint)(-1)), equal: true)
            && CompareMouths(new NativeIntField((nuint)7), new NativeIntField((nuint)7), equal: true)
            && CompareMouths(new NativeIntField((nuint)7), new NativeIntField((nuint)8), equal: false)
            && CompareMouths(new NativeIntField((nint)7), new NativeIntField((nuint)7), equal: false));

        object inline = new Inline();
        var envelope = new InlineAfterTag(1);
        Check("inline-array-entries", !inline.Equals(null) && !inline.Equals(1)
            && ThrowsNotSupported(() => inline.Equals(inline))
            && ThrowsNotSupported(() => inline.GetHashCode())
            && !envelope.Equals(new InlineAfterTag(2))
            && ThrowsNotSupported(() => envelope.Equals(new InlineAfterTag(1)))
            && envelope.GetHashCode() == envelope.GetHashCode());
        Console.WriteLine("default-structural-equality:True");
    }

    private static bool CompareMouths<T>(T left, T right, bool equal) where T : struct
    {
        object leftBox = left, rightBox = right;
        IList<T> list = new[] { left };
        var dictionary = new Dictionary<T, int> { [left] = 1 };
        return left.Equals(rightBox) == equal && leftBox.Equals(rightBox) == equal
            && object.Equals(leftBox, rightBox) == equal
            && EqualityComparer<T>.Default.Equals(left, right) == equal
            && list.IndexOf(right) == (equal ? 0 : -1)
            && dictionary.ContainsKey(right) == equal
            && !leftBox.Equals(null) && !leftBox.Equals(0);
    }

    private static void Check(string name, bool ok)
    {
        if (!ok)
            throw new InvalidOperationException(name);
    }

    private static bool ThrowsNotSupported<T>(Func<T> call)
    {
        try { _ = call(); }
        catch (NotSupportedException) { return true; }
        return false;
    }

    private static Entry MakeEntry(int tag, float first, float second, object owner) =>
        new(new Storage { Tag = tag, Payload = new Payload { First = first, Second = second } }, owner);

    private readonly struct Entry(Storage storage, object owner)
    {
        public readonly Storage Storage = storage;
        public readonly object Owner = owner;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct Storage
    {
        [FieldOffset(0)] public int Tag;
        [FieldOffset(8)] public Payload Payload;
    }

    private struct Payload
    {
        public float First;
        public float Second;
    }
}


[StructLayout(LayoutKind.Explicit)]
internal struct Aliased
{
    [FieldOffset(0)] private float _value;
    [FieldOffset(0)] private uint _bits;

    public Aliased(float value)
    {
        this = default;
        _value = value;
    }
}

[StructLayout(LayoutKind.Explicit, Pack = 1)]
internal struct Packed
{
    // CoreCLR on Arm64 can fault reading an unaligned double via reflection.
    // ValueType.Equals boxes the nested struct before reading its double.
    [FieldOffset(1)] private DoubleField _value;

    public Packed(double value) => _value = new(value);

    private readonly struct DoubleField(double value)
    {
        public readonly double Value = value;
    }
}

internal struct Part(int value) : IEquatable<Part>
{
    public int Value = value;

    public bool Equals(Part other) => false;

    public override bool Equals(object? other)
    {
        int before = Value++;
        return other is Part part && (before & 1) == (part.Value & 1);
    }

    public override int GetHashCode() => Value & 1;
}

internal sealed class Owner(int key)
{
    private readonly int _key = key;
    public int Visits;
    public static ITag? Target;

    public override bool Equals(object? other)
    {
        Visits++;
        if (Target is { } target)
        {
            Target = null;
            target.SetTag(1);
            GC.Collect();
        }
        return other is Owner owner && _key == owner._key;
    }

    public override int GetHashCode() => _key;
}

internal interface ITag
{
    void SetTag(int tag);
}

[StructLayout(LayoutKind.Explicit)]
internal struct Mixed : ITag
{
    [FieldOffset(0)] private Part _first;
    [FieldOffset(4)] private Part _second;
    [FieldOffset(8)] private Owner _owner;
    [FieldOffset(16)] private int _tag;

    public Mixed(Part first, Part second, Owner owner, int tag = 0)
    {
        _first = first;
        _second = second;
        _owner = owner;
        _tag = tag;
    }

    public int Tag => _tag;
    public void SetTag(int tag) => _tag = tag;

    public int FirstValue => _first.Value;
    public int SecondValue => _second.Value;
}

internal struct NullAware
{
    public override bool Equals(object? other) => other is null || other is NullAware;
    public override int GetHashCode() => 0;
}

internal struct Optional
{
    public NullAware? Value;
}

internal struct FirstHash
{
    public static int Calls;
    public override int GetHashCode() => ++Calls;
}

internal struct NextHash
{
    public static int Calls;
    public override int GetHashCode() => ++Calls;
}

internal struct HashSelection(FirstHash? first)
{
    private FirstHash? _first = first;
    private NextHash _next = default;
}

[StructLayout(LayoutKind.Explicit)]
internal struct NativeIntField
{
    [FieldOffset(0)] private object _value;
    public NativeIntField(object value) => _value = value;
}

[InlineArray(2)]
internal struct Inline
{
    private int _element0;
}

internal struct InlineAfterTag(int tag)
{
    public int Tag = tag;
    public Inline Data = default;
}
