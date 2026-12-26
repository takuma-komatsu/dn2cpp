using System;
using System.Globalization;
using System.IO;

static class ArrayStaticRankOneOnlyProgram
{
    static void Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        Console.WriteLine("== static rank1 MD identity ==");
        Type literal = ArrayRankOneOwner.ArrayType();
        Type field = typeof(ArrayRankOneOwner).GetField("Value")!.FieldType;
        Array bounded = Array.CreateInstance(typeof(int), new[] { 1 }, new[] { 5 });
        Array zero = Array.CreateInstance(typeof(int), new[] { 1 }, new[] { 0 });
        bounded.SetValue(23, 5);
        Console.WriteLine($"static={literal}/{literal.Name}/{literal.IsSZArray}/{literal.GetArrayRank()}");
        Console.WriteLine($"identity={literal == field}/{literal == bounded.GetType()}/{literal == zero.GetType()}");
        Console.WriteLine($"static clone={((Array)bounded.Clone()).GetType() == literal}/{bounded.GetValue(5)}");
        Console.WriteLine("static rank1 MD identity end");
        if (Environment.GetEnvironmentVariable("DN2CPP_BEFORE_UNSIZED_ARRAY") == "1") return;
        Console.WriteLine("== unsized rank1 array signatures ==");
        Check("Unsized", ArrayRankOneOwner.UnsizedType());
        Check("Sized", ArrayRankOneOwner.SizedType());
        Check("Vector", ArrayRankOneOwner.VectorType());
        Check("VectorOfUnsized", ArrayRankOneOwner.VectorOfUnsizedType());
        Check("UnsizedOfVector", ArrayRankOneOwner.UnsizedOfVectorType());
        Console.WriteLine("unsized rank1 array signatures end");
        if (Environment.GetEnvironmentVariable("DN2CPP_BEFORE_NESTED_MD_ARRAY") == "1") return;
        Console.WriteLine("== nested MD array identities ==");
        Type nested = ArrayRankOneOwner.UnsizedOfUnsizedType();
        Check("UnsizedOfUnsized", nested);
        Check("UnsizedOfRectangle", ArrayRankOneOwner.UnsizedOfRectangleType());
        Type triple = ArrayRankOneOwner.UnsizedOfUnsizedOfUnsizedType();
        Check("UnsizedOfUnsizedOfUnsized", triple);
        Console.WriteLine($"nested chain={nested.GetArrayRank()}/{nested.GetElementType()!.GetArrayRank()}/{nested.GetElementType() == literal}/{triple.GetElementType() == nested}");
        Array reflected = Array.CreateInstance(literal, new[] { 1 }, new[] { 5 });
        reflected.SetValue(bounded, 5);
        Console.WriteLine($"nested reflected={reflected.GetType() == nested}/{((Array)reflected.GetValue(5)!).GetValue(5)}");
        Console.WriteLine($"nested is={ArrayRankOneOwner.IsUnsizedOfUnsized(reflected)}/{ArrayRankOneOwner.IsUnsizedOfUnsized(bounded)}/{ArrayRankOneOwner.IsUnsizedOfUnsized(zero)}/{ArrayRankOneOwner.IsUnsizedOfUnsized(null)}/{ArrayRankOneOwner.IsUnsizedOfUnsized(Array.CreateInstance(typeof(int[]), new[] { 1 }, new[] { 5 }))}");
        Array wrongRank = Array.CreateInstance(typeof(int[,]), new[] { 1 }, new[] { 5 });
        Array wrongValue = Array.CreateInstance(typeof(long[]), new[] { 1 }, new[] { 5 });
        Console.WriteLine($"nested covariance rejection={ArrayRankOneOwner.IsUnsizedOfUnsized(wrongRank)}/{ArrayRankOneOwner.IsUnsizedOfUnsized(wrongValue)}");
        Console.WriteLine($"nested cast={ReferenceEquals(reflected, ArrayRankOneOwner.CastUnsizedOfUnsized(reflected))}/{ArrayRankOneOwner.CastUnsizedOfUnsized(null) is null}");
        try { ArrayRankOneOwner.CastUnsizedOfUnsized(bounded); }
        catch (InvalidCastException) { Console.WriteLine("nested cast mismatch=InvalidCastException"); }
        try { ArrayRankOneOwner.CastUnsizedOfUnsized(wrongValue); }
        catch (InvalidCastException) { Console.WriteLine("nested value cast mismatch=InvalidCastException"); }
        Array allocated = new int[1, 2][,];
        Type rectangular = typeof(int[,][,]);
        allocated.SetValue(new int[,] { { 31 } }, 0, 1);
        Console.WriteLine($"nested allocation={allocated.GetType() == rectangular}/{rectangular}/{rectangular.GetArrayRank()}/{rectangular.GetElementType()!.GetArrayRank()}/{rectangular.GetElementType() == typeof(int[,])}/{((int[,])allocated.GetValue(0, 1)!)[0, 0]}");
        Console.WriteLine($"nested rectangular is={IsNestedMd(allocated)}/{IsNestedMd(new int[1, 2][])}/{IsNestedMd(new int[1, 2])}/{IsNestedMd(new int[1, 2, 1][,])}/{IsNestedMd(null)}");
        Console.WriteLine($"nested rectangular cast={ReferenceEquals(allocated, CastNestedMd(allocated))}/{CastNestedMd(null) is null}");
        try { CastNestedMd(new int[1, 2][]); }
        catch (InvalidCastException) { Console.WriteLine("nested rectangular cast mismatch=InvalidCastException"); }
        Console.WriteLine("nested MD array identities end");
        if (Environment.GetEnvironmentVariable("DN2CPP_BEFORE_MD_ADDRESS") == "1") return;
        Console.WriteLine("== rank1 writable MD address identity ==");
        Array objects = Array.CreateInstance(typeof(object), new[] { 1 }, new[] { -2 });
        Array strings = Array.CreateInstance(typeof(string), new[] { 1 }, new[] { -2 });
        object seed = "seed";
        strings.SetValue(seed, -2);
        ArrayRankOneOwner.WriteAt(objects, -2, seed);
        Console.WriteLine($"rank1 address exact={ReferenceEquals(objects.GetValue(-2), seed)}");
        AddressFault("covariance", () => ArrayRankOneOwner.WriteAt(strings, -2, "replacement"));
        AddressFault("type before bounds", () => ArrayRankOneOwner.WriteAt(strings, 0, "replacement"));
        AddressFault("exact bounds", () => ArrayRankOneOwner.WriteAt(objects, 0, seed));
        AddressFault("null before bounds", () => ArrayRankOneOwner.WriteAt(null, 0, seed));
        Console.WriteLine($"rank1 address readonly={ReferenceEquals(ArrayRankOneOwner.ReadAt(strings, -2), seed)}");
        AddressFault("readonly bounds", () => ArrayRankOneOwner.ReadAt(strings, 0));
        AddressFault("readonly null", () => ArrayRankOneOwner.ReadAt(null, 0));
        Console.WriteLine($"rank1 address retained={ReferenceEquals(strings.GetValue(-2), seed)}");
        Console.WriteLine("rank1 writable MD address identity end");
        if (Environment.GetEnvironmentVariable("DN2CPP_BEFORE_VECTOR_ADDRESS") == "1") return;
        Console.WriteLine("== vector Address member identity ==");
        var vectorObjects = new object[1];
        object[] vectorStrings = new[] { (string)seed };
        ArrayRankOneOwner.WriteVectorRef(vectorObjects, 0, seed);
        Console.WriteLine("vector member exact=" + ReferenceEquals(ArrayRankOneOwner.ReadVectorRef(vectorObjects, 0), seed));
        AddressFault("vector covariance", () => ArrayRankOneOwner.WriteVectorRef(vectorStrings, 0, "replacement"));
        AddressFault("vector type before bounds", () => ArrayRankOneOwner.WriteVectorRef(vectorStrings, -1, seed));
        AddressFault("vector null", () => ArrayRankOneOwner.WriteVectorRef(null, -1, seed));
        Console.WriteLine("vector member readonly=" + ReferenceEquals(ArrayRankOneOwner.ReadVectorRef(vectorStrings, 0), seed));
        var vectorInts = new[] { 7, 11 };
        var vectorShorts = new short[] { 5, 13 };
        ArrayRankOneOwner.WriteVectorInt(vectorInts, 0, 29);
        ArrayRankOneOwner.WriteVectorShort(vectorShorts, 0, -123);
        Console.WriteLine("vector member value slots=" + ArrayRankOneOwner.ReadVectorInt(vectorInts, 0) + ":" + vectorInts[1]
            + ":" + ArrayRankOneOwner.ReadVectorShort(vectorShorts, 0) + ":" + vectorShorts[1]);
        Console.WriteLine("vector Address member identity end");

        var first = new MemoryStream();
        var replacement = new MemoryStream();
        Stream[] streams = { first };
        ref Stream slot = ref ArrayRankOneOwner.StreamLdelema(streams, 0);
        Console.WriteLine("Stream token reads=" + ReferenceEquals(ArrayRankOneOwner.StreamLdobj(ref slot), first)
            + "/" + ReferenceEquals(ArrayRankOneOwner.StreamLdelem(streams, 0), first));
        ArrayRankOneOwner.StreamStobj(ref slot, replacement);
        Console.WriteLine("Stream token replaced=" + ReferenceEquals(streams[0], replacement));
        ArrayRankOneOwner.StreamInitobj(ref slot);
        Console.WriteLine("Stream token cleared=" + (streams[0] is null));
        AddressFault("Stream load bounds", () => ArrayRankOneOwner.StreamLdelem(streams, 1));
        AddressFault("Stream covariance", () => ArrayRankOneOwner.StreamLdelema(new MemoryStream[1], 0));
        AddressFault("Stream bounds before type", () => ArrayRankOneOwner.StreamLdelema(new MemoryStream[1], 1));
    }

    static void Check(string name, Type literal)
    {
        Type field = typeof(ArrayRankOneOwner).GetField(name)!.FieldType;
        var method = typeof(ArrayRankOneOwner).GetMethod("Echo" + name)!;
        Type result = method.ReturnType;
        Type parameter = method.GetParameters()[0].ParameterType;
        Console.WriteLine($"{name}={literal}/{literal.IsSZArray}/{literal.GetElementType()!.IsSZArray}");
        Console.WriteLine($"{name} identity={literal == field}/{literal == result}/{literal == parameter}");
    }

    static bool IsNestedMd(object value) => value is int[,][,];

    static void AddressFault(string name, Action action)
    {
        try { action(); Console.WriteLine($"rank1 address {name}=ok"); }
        catch (Exception exception) { Console.WriteLine($"rank1 address {name}={exception.GetType().Name}/{exception.HResult:X8}"); }
    }

    static object CastNestedMd(object value) => (int[,][,])value;
}
