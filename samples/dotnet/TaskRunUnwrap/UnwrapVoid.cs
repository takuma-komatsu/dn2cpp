using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace UnwrapVoid
{
    // Task.Run(Func<Task>): the outer Task completes only after the inner async lambda
    // finishes, so the lambda's side effect is visible once the outer Task is awaited.
    internal static class Program
    {
        private static int s_sink;

        private static async Task CheckDelay(string owner)
        {
            long start = Stopwatch.GetTimestamp();
            await Task.Delay(50);
            // Allow for coarse system timers. Late wakeups under load are valid.
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 30)
                Console.WriteLine(owner + " delay completed too early");
        }

        private static async Task VoidSideEffect()
        {
            s_sink = 0;
            await CheckDelay("console");
            await Task.Run(async () =>
            {
                await CheckDelay("worker");
                s_sink = 7;
            });
        }

        internal static void __GateEntry()
        {
            VoidSideEffect().Wait();
            Console.WriteLine(s_sink);   // 7
        }
    }
}
