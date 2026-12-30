using System;

namespace HotUpdateCoreLibPatch;

// Each overload the interpreter binds to an intrinsic.
public static class InterpretedConsoleWrites
{
    public static void Run()
    {
        Console.WriteLine("interpreted");
        Console.WriteLine();
        Console.WriteLine(1);
        Console.WriteLine(2L);
        Console.WriteLine(0.5);
        Console.WriteLine(true);
    }
}
