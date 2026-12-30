using System;
using System.IO;

namespace HotUpdateCoreLibBase;

public delegate void ConsoleWrites();

public static class ConsoleCaptureProbe
{
    public static ConsoleWrites? PatchWrites;

    // The writer that holds the compiled lines must hold the interpreted ones between them.
    public static void Run(ConsoleWrites writes)
    {
        Console.WriteLine("== console writer ==");
        TextWriter original = Console.Out;
        var text = new StringWriter { NewLine = "|" };
        Console.SetOut(text);
        Console.WriteLine("compiled");
        writes();
        Console.WriteLine("compiled");
        Console.SetOut(original);
        Console.WriteLine("captured " + text);
        Console.WriteLine("console writer end");
    }
}
