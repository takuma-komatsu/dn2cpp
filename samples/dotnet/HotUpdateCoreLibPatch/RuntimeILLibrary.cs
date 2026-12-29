using System;
using HotUpdateCoreLibBase;

namespace HotUpdateCoreLibPatch;

internal static partial class Program
{
    // Shared with the CLR oracle and kept out of the AOT input.
    public static void Library()
    {
        var box = new RuntimeBox<string>();
        RuntimeILProbe.Check(box, RuntimeILProbe.Relay(RuntimeILProbe.Echo(RuntimeBox<string>.Get())));
        var external = new ExternalBox<Exception>(new Exception("forwarded"));
        RuntimeILProbe.Report(external.Get());

        Console.WriteLine(RuntimeILProbe.Echo<RuntimeBase>(box) == box);
        Console.WriteLine(Ready.Relay("first"));
        Console.WriteLine(Ready.Relay("second"));
        for (int i = 0; i < 2; i++)
        {
            try { Faulted.Relay("unreachable"); }
            catch (TypeInitializationException) { Console.WriteLine("faulted"); }
        }

        // The AOT base uses only the static storage of this specialization.
        RuntimeILProbe.Check(new RuntimeBox<double>(), "partial");
        Console.WriteLine(RuntimeILProbe.Pass(box) == box);
        Console.WriteLine(external.Link(external).Next == external);
        Console.WriteLine(new System.Collections.Generic.List<RuntimeBase>().Count);
        var values = new Plaque[2];
        Console.WriteLine(RuntimeILProbe.Vector(values) == values);
        Func<int> hash = box.GetHashCode;
        Console.WriteLine(hash() == box.GetHashCode());
    }
}
