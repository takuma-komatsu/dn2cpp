using System;
using System.Runtime;

namespace GcArraySettingsSubset;

internal static class Checks
{
    private struct Entry
    {
        public object Reference;
    }

    internal static bool TryRun(string mode)
    {
        switch (mode)
        {
            case "gc-array":
                CheckArray(false);
                CheckArray(true);
                CheckInvalidSettings();
                Console.WriteLine("GC array and setting validation end");
                return true;
            case "gc-settings-native":
                CheckNativeSettings();
                Console.WriteLine("GC settings Boehm contract end");
                return true;
            default:
                return false;
        }
    }

    private static void CheckArray(bool pinned)
    {
        var integers = GC.AllocateArray<int>(2, pinned);
        var entries = GC.AllocateArray<Entry>(2, pinned);
        var references = Allocate<string>(pinned);
        if (integers.Length != 2 || integers[0] != 0
            || entries.Length != 2 || entries[1].Reference is not null
            || references.Length != 2 || references[0] is not null
            || references.GetType() != typeof(string[]))
            throw new Exception("GC array length, initialization or type mismatch");
        entries[1].Reference = new object();
        GC.Collect();
        if (entries[1].Reference is null)
            throw new Exception("GC array lost a reference");
        try
        {
            GC.AllocateArray<int>(-1, pinned);
            throw new Exception("GC array accepted a negative length");
        }
        catch (OverflowException)
        {
            Console.WriteLine("gc-array:" + pinned + ":OverflowException");
        }
    }

    private static T[] Allocate<T>(bool pinned) => GC.AllocateArray<T>(2, pinned);

    private static void CheckInvalidSettings()
    {
        try
        {
            GCSettings.LatencyMode = GCLatencyMode.NoGCRegion;
            throw new Exception("GC accepted an invalid latency setting");
        }
        catch (ArgumentOutOfRangeException ex) when (ex.ParamName == "value")
        {
            Console.WriteLine("gc-latency-invalid:value");
        }
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = (GCLargeObjectHeapCompactionMode)0;
            throw new Exception("GC accepted an invalid LOH setting");
        }
        catch (ArgumentOutOfRangeException ex) when (ex.ParamName == "value")
        {
            Console.WriteLine("gc-loh-invalid:value");
        }
    }

    private static void CheckNativeSettings()
    {
        GCSettings.LatencyMode = GCLatencyMode.Batch;
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.Default;
        try
        {
            GCSettings.LatencyMode = GCLatencyMode.LowLatency;
            throw new Exception("Boehm reported a latency policy change");
        }
        catch (PlatformNotSupportedException)
        {
            Console.WriteLine("gc-latency-change:PlatformNotSupportedException");
        }
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            throw new Exception("Boehm reported a compacting LOH");
        }
        catch (PlatformNotSupportedException)
        {
            Console.WriteLine("gc-loh-compact:PlatformNotSupportedException");
        }
        if (GCSettings.IsServerGC || GCSettings.LatencyMode != GCLatencyMode.Batch
            || GCSettings.LargeObjectHeapCompactionMode != GCLargeObjectHeapCompactionMode.Default)
            throw new Exception("GC settings do not describe Boehm");
    }
}
