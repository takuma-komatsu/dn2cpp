extern alias runtimeHints;
using System;
using System.Diagnostics.CodeAnalysis;
using runtimeHints::Dn2Cpp.Runtime;

namespace HotPathConstSubset;

internal static class Program
{
    [ConstExpr]
    private static uint Hash(string text)
    {
        uint hash = 2166136261u;
        foreach (char c in text)
            hash = unchecked((hash ^ c) * 16777619u);
        return hash;
    }

    [ConstEval]
    private static ulong RequiredHash(string text, ulong seed)
    {
        // Stored, the null test stays a reference comparison in optimized IL.
        bool present = text is not null;
        for (int i = 0; present && i < text.Length; i++)
            seed = Mix(seed, text[i]);
        return seed;
    }

    [ConstExpr, DynamicDependency(nameof(DependencyWitness) + "()")]
    private static ulong Mix(ulong seed, char unit) => unchecked((seed ^ unit) * 1099511628211UL);

    private static int DependencyWitness() => 17;

    private static uint LiteralHash() => Hash("jump/跳🚀");
    private static ulong LiteralWideHash() => RequiredHash("jump/跳🚀", 14695981039346656037UL);

    // Both branches produce literals, but neither one alone determines the argument.
    private static uint RuntimeHash(bool jump) => Hash(jump ? "jump" : "run");

    // Rooted only by the link.xml rejection check.
    private static ulong RequiredDynamic(string text) => RequiredHash(text, 14695981039346656037UL);

    private static object SweptOrdinary(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] Type type)
        => type.GetMethod(nameof(SweptIds.Ordinary)).Invoke(null, null);

    internal static void __GateEntry()
    {
        Console.WriteLine("literal hashes " + LiteralHash() + " " + LiteralWideHash()
            + " runtime " + RuntimeHash(true) + " " + RuntimeHash(false));
        Console.WriteLine("swept " + SweptIds.Id("swept") + " " + SweptOrdinary(typeof(SweptIds)));
    }
}

// A reflection sweep over every public method and the gate's link.xml type rule keep
// only the [ConstEval] declaration.
internal static class SweptIds
{
    [ConstEval]
    public static int Id(string text) => text.Length;

    public static int Ordinary() => 23;
}
