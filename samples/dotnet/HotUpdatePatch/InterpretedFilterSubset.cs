using System;
using HotUpdateBase;

namespace HotUpdatePatch;

internal static class InterpretedFilterSubset
{
    internal static string Run()
    {
        Console.WriteLine("== interpreted filters ==");
        Select("null", 0);
        Select("call", 1);
        Select("true", 2);
        Select("false", 3);
        Divide(0);
        Select("load", 4);
        return "interpreted filters end";
    }

    internal static bool ThrowInFilter() => throw new NotSupportedException("condition");

    private static void Select(string label, int mode)
    {
        var first = new InvalidOperationException("first");
        var probe = new FilterObservation();
        bool unwound = false;
        try
        {
            try { throw first; }
            finally { unwound = true; }
        }
        catch (InvalidOperationException e) when (!unwound && probe.Record(e)
            && (mode == 0 ? e.InnerException!.Message is not null
                : mode == 1 ? ThrowInFilter()
                : mode == 4 ? probe.LoadMissingPatch() : mode == 2))
        {
            Console.WriteLine(label + " match " + probe.Describe(first, e));
        }
        catch (InvalidOperationException e)
        {
            Console.WriteLine(label + " next " + probe.Describe(first, e));
        }
        if (!unwound)
            throw new Exception("finally did not run");
    }

    private static void Divide(int divisor)
    {
        var first = new InvalidOperationException("first");
        var probe = new FilterObservation();
        try
        {
            try { throw first; }
            catch (InvalidOperationException e) when (probe.Record(e) && 1 / divisor > 0)
            {
                Console.WriteLine("unexpected divide filter match");
            }
        }
        catch (Exception e)
        {
            Console.WriteLine("divide outer " + probe.Describe(first, e));
        }
    }
}
