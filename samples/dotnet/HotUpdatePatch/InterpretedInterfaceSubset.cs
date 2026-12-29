using System;
using HotUpdateBase;

namespace HotUpdatePatch;

// Compiled code calls each override through the interface of the compiled base class.
internal static class InterpretedInterfaceSubset
{
    internal static string Run()
    {
        Console.WriteLine("== interpreted interface overrides ==");
        Console.WriteLine(Counter.RenderVia(new OakStand()));
        Console.WriteLine(Counter.RenderVia(new TallStand()));
        Console.WriteLine(Counter.RenderVia(new OakRack()));
        Console.WriteLine(Counter.RenderVia(new TallRack()));
        Console.WriteLine(Counter.RenderVia(new RedPineStand()));
        return "interpreted interface overrides end";
    }
}

internal class OakStand : Stand
{
    public override string Describe() => "oak";
}

internal sealed class TallStand : OakStand
{
    public override int Weight() => 12;
}

internal class OakRack : Rack
{
    public override int Weight() => 21;
}

internal sealed class TallRack : OakRack
{
    public override string Describe() => "tall";
}

internal class PineStand : Stand, IDescribable
{
    public override string Describe() => "pine";
}

internal sealed class RedPineStand : PineStand
{
    public override string Describe() => "red pine";
}
