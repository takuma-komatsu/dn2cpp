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

        private static bool Propagated(Task task, Exception fault = null, CancellationToken token = default)
        {
            try
            {
                task.GetAwaiter().GetResult();
                return false;
            }
            catch (Exception ex)
            {
                if (fault is not null)
                    return task.IsFaulted && ReferenceEquals(ex, fault);
                return task.IsCanceled && ex is OperationCanceledException canceled
                    && (!token.CanBeCanceled || canceled.CancellationToken == token);
            }
        }

        internal static async Task RunTaskExtensions()
        {
            bool ran = false;
            await Task.Factory.StartNew(async () => { await Task.Yield(); ran = true; }).Unwrap();
            int n = await Task.CompletedTask.ContinueWith(async t => { await Task.Yield(); return 5; }).Unwrap();
            Console.WriteLine("unwrap async: " + ran + "/" + n);

            var outer = new TaskCompletionSource<Task<int>>();
            var inner = new TaskCompletionSource<int>();
            Task<int> result = outer.Task.Unwrap();
            bool waiting = !result.IsCompleted;
            outer.SetResult(inner.Task);
            bool linked = !result.IsCompleted;
            inner.SetResult(42);
            Console.WriteLine("unwrap pending: " + waiting + "/" + linked + "/" + await result);

            var source = new TaskCompletionSource<Task>();
            Task flat = source.Task.Unwrap();
            var innerError = new InvalidOperationException("inner");
            source.SetResult(Task.FromException(innerError));
            // Unlike Task.Run, Unwrap preserves an outer fault even when it is a cancellation exception.
            var outerError = new OperationCanceledException();
            Console.WriteLine("unwrap faults: " + Propagated(flat, innerError)
                + "/" + Propagated(Task.FromException<Task<int>>(outerError).Unwrap(), outerError));

            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            var token = cancellation.Token;
            Console.WriteLine("unwrap canceled: " + Propagated(Task.FromCanceled<Task>(token).Unwrap(), token: token)
                + "/" + Propagated(Task.FromResult(Task.FromCanceled<int>(token)).Unwrap(), token: token));
            Console.WriteLine("unwrap null: " + Propagated(Task.FromResult<Task>(null).Unwrap())
                + "/" + Propagated(Task.FromResult<Task<int>>(null).Unwrap()));

            Task run = Task.Run((Func<Task>)(() => throw new OperationCanceledException(token)));
            Console.WriteLine("run outer cancellation: " + Propagated(run, token: token));

            // Instantiate Task<int[]> before Unwrap decodes the same array result again.
            int[] values = { 17 };
            Task<int[]> arrayTask = Task.FromResult(values);
            var arrayOuter = new TaskCompletionSource<Task<int[]>>();
            Task<int[]> arrayResult = arrayOuter.Task.Unwrap();
            arrayOuter.SetResult(arrayTask);
            Console.WriteLine("unwrap array: " + ReferenceEquals(values, await arrayResult));
        }
    }
}
