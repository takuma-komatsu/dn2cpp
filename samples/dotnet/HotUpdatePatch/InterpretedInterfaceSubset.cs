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

    // Delegates name the method they run, not the slot they were taken through or the
    // binding that made them.
    internal static string RunBindings()
    {
        Console.WriteLine("== delegates over interpreted methods ==");
        Console.WriteLine("one method " + Counter.CompareInterfaceBindings(new Label()));
        Console.WriteLine("two methods " + Counter.CompareInterfaceBindings(new TwoLabels()));
        Console.WriteLine("class slot " + Counter.CompareClassBindings(new OakLabel()));
        Console.WriteLine("override below " + Counter.CompareClassBindings(new RedOakLabel()) + " reflected " + Counter.CompareReflectedBindings(new OakRack()));
        var label = new Label();
        Describer plain = label.Plain;
        Console.WriteLine("made here " + Counter.CompareBindings(plain, label.Plain) + " other method "
            + Counter.CompareBindings(plain, label.Other) + " other target " + Counter.CompareBindings(plain, new Label().Plain)
            + " target " + Counter.BindsTarget(plain, label));
        return "delegates over interpreted methods end";
    }
}

internal sealed class Label : IDescribable, ILabeled
{
    public string Describe() => "label";
    public int Weight() => 1;
    internal string Plain() => "plain";
    internal string Other() => "other";
}

internal sealed class TwoLabels : IDescribable, ILabeled
{
    string IDescribable.Describe() => "described";
    string ILabeled.Describe() => "labeled";
    public int Weight() => 2;
}

internal class OakLabel : LabeledStand, ILabeled
{
    public override string Describe() => "oak label";
}

internal sealed class RedOakLabel : OakLabel
{
    public override string Describe() => "red oak label";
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
