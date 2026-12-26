using System;
using System.Threading;
using System.Threading.Tasks;

namespace UnwrapNested
{
    // The outer task must wait for both a nested Task.Run and the following delay.
    internal static class Program
    {
        private static async Task<int> Nested()
        {
            return await Task.Run(async () =>
            {
                int x = await Task.Run(() => 21);   // non-unwrap inner Task.Run<int>
                await Task.Delay(1);
                return x * 2;                         // 42
            });
        }

        internal static void __GateEntry()
        {
            Console.WriteLine(Nested().Result);   // 42
        }

        internal static void RunSaturatedPool()
        {
            using var start = new ManualResetEventSlim(false);
            var flows = new Task<int>[4 * Math.Max(4, Environment.ProcessorCount)];
            for (int i = 0; i < flows.Length; i++)
            {
                int value = i;
                flows[i] = Task.Run(async () =>
                {
                    // Queue every outer task before any inner work can run.
                    start.Wait();
                    return await Task.Run(() => value);
                });
            }
            start.Set();
            Task<int[]> all = Task.WhenAll(flows);
            if (!all.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Nested Task.Run starved the pool");
            int[] results = all.Result;
            if (results.Length != flows.Length)
                throw new InvalidOperationException("Missing nested results");
            for (int i = 0; i < results.Length; i++)
                if (results[i] != i)
                    throw new InvalidOperationException("Wrong nested result");
            Console.WriteLine("nested pool completed");
        }
    }
}
