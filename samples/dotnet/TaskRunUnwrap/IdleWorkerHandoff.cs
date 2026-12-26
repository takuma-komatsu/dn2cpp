using System;
using System.Threading;
using System.Threading.Tasks;

namespace IdleWorkerHandoff
{
    // A continuation and a new item reach an idle pool together, and the continuation
    // blocks until the item has run. Filler items vary which workers wake for the pair.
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

        private static async Task<int> Open(Task gate, ManualResetEventSlim ready)
        {
            await gate;
            ready.Set();
            return Environment.CurrentManagedThreadId;
        }

        private static bool TryBlockedOwner()
        {
            using var registered = new ManualResetEventSlim(false);
            using var ready = new ManualResetEventSlim(false);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<int> opener = null;
            bool spareWorker = Environment.ProcessorCount > 1;
            Task<bool> waiter = Task.Run(() =>
            {
                // Keep the worker that registered the await inside this delegate
                // until another worker resumes Open. A single worker must stay free.
                opener = Open(gate.Task, ready);
                registered.Set();
                return !spareWorker || ready.Wait(5000);
            });
            if (!registered.Wait(5000))
                throw new TimeoutException("Open did not suspend");
            gate.SetResult();
            bool signaled = waiter.Result;
            if (!spareWorker)
                signaled = ready.Wait(5000);
            if (!opener.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Open did not resume");
            return signaled && opener.Result != Environment.CurrentManagedThreadId;
        }

        internal static void RunBlockedOwner()
        {
            bool passed = true;
            for (int i = 0; i < 8 && passed; i++)
                passed = TryBlockedOwner();
            Console.WriteLine("blocked worker handoff: " + passed);
        }

        private sealed class WaitingContext : SynchronizationContext
        {
            public readonly ManualResetEventSlim Posted = new ManualResetEventSlim(false);
            public Task Later;

            public override void Post(SendOrPostCallback callback, object state)
            {
                Posted.Set();
                // A timed Task.Wait could drive the other worker's timers itself.
                Later.Wait();
                callback(state);
            }
        }

        private static void RunMixedDelayWait()
        {
            var context = new WaitingContext();
            using var done = new ManualResetEventSlim(false);
            // StartNew exposes the pending delay owned by the worker. The finite
            // wait observes that queue while the earlier local timer enters Post.
            context.Later = Task.Factory.StartNew(() => Task.Delay(400)).Result;
            var previous = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(context);
                Task.Delay(20).GetAwaiter().OnCompleted(() => done.Set());
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
            if (!context.Later.Wait(TimeSpan.FromSeconds(5)) || !done.Wait(5000) || !context.Posted.IsSet)
                throw new TimeoutException("Local Post did not finish waiting for the worker's delay");
            context.Posted.Dispose();
        }

        internal static void RunBlockedDelay()
        {
            var context = new WaitingContext();
            using var done = new ManualResetEventSlim(false);
            Task<bool> owner = Task.Run(() =>
            {
                var previous = SynchronizationContext.Current;
                try
                {
                    SynchronizationContext.SetSynchronizationContext(context);
                    Task first = Task.Delay(20);
                    context.Later = Task.Delay(200);
                    first.GetAwaiter().OnCompleted(() => done.Set());
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(previous);
                }
                // Keep the registering worker busy until a peer enters Post.
                // Then even a two-worker pool has a worker free for the later timer.
                return Environment.ProcessorCount == 1 || context.Posted.Wait(5000);
            });
            if (!owner.Wait(TimeSpan.FromSeconds(6)) || !owner.Result)
                throw new TimeoutException("A blocked worker's delay did not reach Post");
            if (!done.Wait(5000) || !context.Posted.IsSet)
                throw new TimeoutException("Synchronous Post did not finish waiting for the later delay");
            context.Posted.Dispose();
            RunMixedDelayWait();
            Console.WriteLine("blocked worker delay handoff");
        }
    }
}
