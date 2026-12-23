using System.Globalization;

namespace MonotonicClock
{
    // Gate driver: each section keeps its own namespace so namespace-sensitive output
    // matches a standalone build.
    internal static class Program
    {
        internal static void Main(string[] args)
        {
            // Pin both cultures first: gate output must not depend on the host locale (see AGENTS.md).
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

            if (args.Length == 1 && args[0] == "threadless-no-pump")
                MonotonicClockCore.Program.ThreadlessNoPump();
            else if (args.Length == 0)
                MonotonicClockCore.Program.__GateEntry();
            else
                throw new System.ArgumentException("unknown monotonic clock mode");
        }
    }
}
