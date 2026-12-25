using System;
using System.Threading;
using System.Threading.Tasks;

namespace IdleWorkerHandoff
{
    // A continuation and a new item reach an idle pool together, and the continuation
    // blocks until the item has run. The filler items vary which idle worker suspended the
    // method, so in some rounds the worker woken for the item has the continuation as well.
    internal static class Program
    {
        private static async Task WaitForItem(Task gate, ManualResetEventSlim item, TaskCompletionSource done)
        {
            await gate;
            item.Wait();
            done.SetResult();
        }

        internal static void __GateEntry()
        {
            int positions = Environment.ProcessorCount + 1;
            for (int round = 0; round < positions * 8; round++)
            {
                var gate = new TaskCompletionSource();
                var done = new TaskCompletionSource();
                var item = new ManualResetEventSlim(false);
                Task.Run(() => { _ = WaitForItem(gate.Task, item, done); }).Wait();
                for (int filler = round % positions; filler > 0; filler--)
                    Task.Run(() => { }).Wait();
                _ = Task.Run(() => item.Set());
                gate.SetResult();
                done.Task.Wait();
            }
            Console.WriteLine("idle worker handoff");
        }
    }
}
