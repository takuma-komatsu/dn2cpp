using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace System.Runtime.CompilerServices
{
    // Roslyn matches this attribute by name; the reference assemblies do not carry it.
    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class RuntimeAsyncMethodGenerationAttribute : Attribute
    {
        public RuntimeAsyncMethodGenerationAttribute(bool runtimeAsync) { }
    }
}

// AsyncLocal<T> and the execution context that carries its values. An async method keeps its
// value across every kind of await and leaves its caller's alone. A callback sees the value of
// the call that handed it over, and none through an Unsafe twin or a suppressed flow. A change
// callback runs on an assignment and on a switch between contexts.
namespace AsyncLocalSubset
{
    static class Program
    {
        static readonly AsyncLocal<string?> s_name = new();
        static readonly AsyncLocal<int[]?> s_data = new();
        static readonly List<string> s_changes = new();
        static readonly AsyncLocal<int> s_watched = new(static e =>
            s_changes.Add($"{e.PreviousValue}->{e.CurrentValue}{(e.ThreadContextChanged ? "*" : "")}"));
        static Timer? s_timer;

        static string Now => s_name.Value ?? "none";

        static void Report(string what) => Console.WriteLine(what + ": " + Now);

        // Resumes through a pool item that brings no context along.
        readonly struct ByHand : INotifyCompletion
        {
            public ByHand GetAwaiter() => this;
            public bool IsCompleted => false;
            public void OnCompleted(Action continuation) =>
                ThreadPool.UnsafeQueueUserWorkItem(_ => continuation(), null);
            public void GetResult() { }
        }

        static async Task<string> Keeps<T>(T value)
        {
            s_name.Value = typeof(T).Name + value;
            await Task.Yield();
            return Now;
        }

        [RuntimeAsyncMethodGeneration(true)]
        static async Task<string> RuntimeAsync()
        {
            s_name.Value = "runtime async";
            await Task.Delay(1);
            return Now;
        }

        static async Task Throws()
        {
            s_name.Value = "thrower";
            await Task.Yield();
            throw new InvalidOperationException();
        }

        static async IAsyncEnumerable<string> Items()
        {
            s_name.Value = "iterator";
            await Task.Delay(1);
            yield return Now;
        }

        static async Task Awaits()
        {
            s_name.Value = "own";
            await Task.CompletedTask;
            Report("completed task");
            await Task.Delay(1);
            Report("pending task");
            await Task.Delay(1).ConfigureAwait(false);
            Report("configured task");
            await Task.Yield();
            Report("yield");
            await new ValueTask<int>(Task.Run(() => 1));
            Report("value task");
            await new ByHand();
            Report("custom awaiter");
            await foreach (string item in Items())
                Report(item);
            try { await Throws(); }
            catch (InvalidOperationException) { Report("caught"); }
            Console.WriteLine(string.Join(", ",
                await Task.WhenAll(Keeps("a"), Keeps((object)"b"), Keeps(3), RuntimeAsync())));
            Report("after its callees");
        }

        static async Task Hop(string what, Action<Action> start)
        {
            var seen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            s_name.Value = "caller";
            start(() => seen.TrySetResult(Now));
            s_name.Value = "later";
            Console.WriteLine(what + ": " + await seen.Task);
        }

        static async Task Hops()
        {
            await Hop("Task.Run", see => Task.Run(see));
            await Hop("Task.Run<T>", see => Task.Run(() => { see(); return 1; }));
            await Hop("StartNew", see => Task.Factory.StartNew(see));
            await Hop("new Task", see => { var task = new Task(see); s_name.Value = "starter"; task.Start(); });
            await Hop("ContinueWith", see => Task.Delay(1).ContinueWith(_ => see()));
            await Hop("Thread.Start", see => new Thread(() => see()).Start());
            await Hop("Thread.UnsafeStart", see => new Thread(() => see()).UnsafeStart());
            await Hop("QueueUserWorkItem", see => ThreadPool.QueueUserWorkItem(_ => see()));
            await Hop("QueueUserWorkItem<T>", see => ThreadPool.QueueUserWorkItem(static s => s(), see, true));
            await Hop("UnsafeQueueUserWorkItem", see => ThreadPool.UnsafeQueueUserWorkItem(_ => see(), null));
            await Hop("Timer", see => s_timer = new Timer(_ => see(), null, 1, Timeout.Infinite));
            await Hop("Register", see => Cancel(token => token.Register(see)));
            await Hop("UnsafeRegister", see => Cancel(token => token.UnsafeRegister(_ => see(), null)));
            await Hop("Parallel.For", see => Parallel.For(0, 1, _ => see()));
            await Hop("OnCompleted", see => Task.Delay(1).GetAwaiter().OnCompleted(see));
            await Hop("UnsafeOnCompleted", see =>
                Task.Delay(1).GetAwaiter().UnsafeOnCompleted(() => { see(); s_name.Value = "callback"; }));
            await Hop("IValueTaskSource", see =>
            {
                var source = new ManualResetValueTaskSourceCore<int>();
                source.OnCompleted(static s => ((Action)s!)(), see, source.Version,
                    ValueTaskSourceOnCompletedFlags.FlowExecutionContext);
                s_name.Value = "completer";
                source.SetResult(0);
            });
            await Hop("SuppressFlow", see => { using (ExecutionContext.SuppressFlow()) Task.Run(see); });
            await Hop("ExecutionContext.Run", see =>
            {
                ExecutionContext captured = ExecutionContext.Capture()!;
                s_name.Value = "runner";
                ExecutionContext.Run(captured, _ => see(), null);
            });
        }

        static void Cancel(Action<CancellationToken> register)
        {
            var source = new CancellationTokenSource();
            register(source.Token);
            s_name.Value = "canceller";
            source.Cancel();
        }

        static async Task Assigns(int value)
        {
            s_watched.Value = value;
            await Task.CompletedTask;
        }

        // Nothing here suspends, so the changes come in one order.
        static void Changes()
        {
            s_watched.Value = 1;
            ExecutionContext captured = ExecutionContext.Capture()!;
            s_watched.Value = 2;
            ExecutionContext.Run(captured, static _ => s_watched.Value = 3, null);
            Assigns(4).Wait();
            var task = new Task(static () => s_watched.Value = 5);
            s_watched.Value = 6;
            task.RunSynchronously();
            var thread = new Thread(static () => s_watched.Value = 7);
            thread.Start();
            thread.Join();
            Console.WriteLine(string.Join(" ", s_changes));
        }

        // Only the context of its thread keeps an assigned array alive.
        static void Threads()
        {
            int wrong = 0;
            var threads = new Thread[4];
            for (int i = 0; i < threads.Length; i++)
            {
                int id = i;
                threads[i] = new Thread(() =>
                {
                    for (int n = 0; n < 2000; n++)
                    {
                        s_data.Value = new[] { id, n };
                        s_name.Value = "t" + n;
                        if (n % 500 == 0)
                            GC.Collect();
                        if (s_data.Value[0] != id || s_data.Value[1] != n || Now != "t" + n)
                            Interlocked.Increment(ref wrong);
                    }
                });
                threads[i].Start();
            }
            foreach (Thread thread in threads)
                thread.Join();
            Console.WriteLine("lost in " + threads.Length + " threads: " + wrong);
        }

        public static void __GateEntry()
        {
            Console.WriteLine("-- AsyncLocal --");
            Report("unset");
            s_name.Value = "main";
            Awaits().GetAwaiter().GetResult();
            Hops().GetAwaiter().GetResult();
            Report("after the async methods");
            Threads();
            Changes();
        }
    }
}
