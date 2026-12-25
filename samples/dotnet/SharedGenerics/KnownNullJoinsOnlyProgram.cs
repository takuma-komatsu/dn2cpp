#if KNOWN_NULL_JOINS_ONLY
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;

internal static class KnownNullJoinsOnlyProgram
{
    private static void Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        KnownNullJoinSubset.Program.Run();
        NullReceivers.Run();
    }
}

internal class Link
{
    internal readonly int Number = 5;
    internal Link Next;

    internal int Read() => Number;
    internal virtual int Slot() => Number;
    internal string HandedOn() => OnlyHandedOn();
    private string OnlyHandedOn() => this is null ? "null" : "link";
}

internal sealed class Maker<T>
{
    private readonly int _length = 2;

    // Shared by the two instantiations, so its generic context comes from the receiver.
    internal T[] Make() => new T[_length];
}

// The IL fixture turns every callvirt here into call, which enters the body with null.
internal static class PlainCalls
{
    internal static int Read(Link link) => link.Read();
    internal static string HandedOn(Link link) => link.HandedOn();
    internal static object Make(Maker<Link> maker) => maker.Make().Length;
}

// The IL fixture reads the slot off `sample` and calls its address with `link`.
internal static class SlotCalls
{
    internal static int Slot(Link sample, Link link) => link.Slot();
}

internal static class NullReceivers
{
    private static int Coalesced(Link first, Link second) => (first ?? second).Number;

    // The loop is entered with an untested receiver, though its own branch tests one.
    private static int LoopInFinally(Link link)
    {
        int count = 0;
        try
        {
            count = 1;
        }
        finally
        {
            do
            {
                link = link.Next;
                count++;
            }
            while (link is not null);
        }
        return count;
    }

    private static string Result(Func<object> call)
    {
        try
        {
            return call().ToString();
        }
        catch (NullReferenceException)
        {
            return "null reference";
        }
    }

    internal static void Run()
    {
        Console.WriteLine("== null receivers ==");
        foreach (Link link in new[] { new Link(), null })
        {
            Console.WriteLine("plain calls=" + Result(() => PlainCalls.Read(link)) + "/" + Result(() => PlainCalls.HandedOn(link))
                + "/" + Result(() => SlotCalls.Slot(new Link(), link)));
            Console.WriteLine("joins=" + Result(() => Coalesced(link, link)) + "/" + Result(() => LoopInFinally(link)));
        }
        Console.WriteLine("shared body=" + new Maker<string>().Make().Length + "/"
            + Result(() => PlainCalls.Make(new Maker<Link>())) + "/" + Result(() => PlainCalls.Make(null)));
        string text = null;
        Console.WriteLine("string enumerator=" + Result(() => text.GetEnumerator()));
        Console.WriteLine("list without an array=" + Result(() =>
            ((List<int>)RuntimeHelpers.GetUninitializedObject(typeof(List<int>))).Capacity));
        Console.WriteLine("null receivers end");
    }
}
#endif
