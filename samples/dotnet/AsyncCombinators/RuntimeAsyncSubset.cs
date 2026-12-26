// Runtime-async methods (MethodImplAttributes.Async): Roslyn emits the body as
// synchronous IL around System.Runtime.CompilerServices.AsyncHelpers calls instead of a
// state machine. Each method here opts in by attribute, so the rest of the bucket keeps
// its compiler state machines. Covers the helpers these methods reach: Await over
// Task, Task<T>, ValueTask and ValueTask<T>; UnsafeAwaitAwaiter over Task.Yield; a
// value-type instance method, which works on a copy of its receiver; a generic
// method; and awaits inside a try with catch and finally handlers, one of them with
// a value on the evaluation stack. A configured Task or ValueTask await that declines
// the captured context resumes while its caller blocks with a timeout under a derived
// synchronization context. Task capture posts to a derived context; a forced
// await of a ready Task can finish after its submitting thread exits.

using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace System.Runtime.CompilerServices
{
    // Roslyn matches this attribute by name; the reference assemblies do not carry it.
    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class RuntimeAsyncMethodGenerationAttribute : Attribute
    {
        public RuntimeAsyncMethodGenerationAttribute(bool runtimeAsync) { }
    }
}

namespace RuntimeAsyncSubset
{
    internal struct Counter
    {
        public int N;

        [RuntimeAsyncMethodGeneration(true)]
        public async Task<int> AddAsync(int d)
        {
            N += d;
            await Task.Yield();
            N += d;
            return N;
        }
    }

    internal static class Program
    {
        [RuntimeAsyncMethodGeneration(true)]
        private static async Task<int> AwaitTasks(Task gate, Task<int> value)
        {
            await gate;
            return await value + 1;
        }

        [RuntimeAsyncMethodGeneration(true)]
        private static async ValueTask<int> AwaitValueTasks(ValueTask gate, ValueTask<int> value)
        {
            await gate;
            return await value * 2;
        }

        [RuntimeAsyncMethodGeneration(true)]
        private static async Task<T> Echo<T>(T value)
        {
            await Task.Yield();
            return value;
        }

        [RuntimeAsyncMethodGeneration(true)]
        private static async Task<int> AwaitInTry(Task<int> value, Task fault)
        {
            int total = 1;
            try
            {
                total += await value;
                await fault;
            }
            catch (InvalidOperationException)
            {
                total *= 10;
            }
            finally
            {
                total += 5;
            }
            return total;
        }

        internal static void Run()
        {
            Console.WriteLine("== runtime async ==");
            var gate = new TaskCompletionSource();
            var value = new TaskCompletionSource<int>();
            Task<int> tasks = AwaitTasks(gate.Task, value.Task);
            ValueTask<int> valueTasks = AwaitValueTasks(new ValueTask(gate.Task), new ValueTask<int>(value.Task));
            Console.WriteLine("pending: " + tasks.IsCompleted + "/" + valueTasks.IsCompleted);
            gate.SetResult();
            value.SetResult(20);
            Task<int> settled = AwaitTasks(Task.CompletedTask, Task.FromResult(1));
            Console.WriteLine("tasks: " + tasks.Result + "/" + valueTasks.AsTask().Result
                + " settled: " + settled.IsCompleted + "/" + settled.Result);

            var counter = new Counter { N = 1 };
            Console.WriteLine("struct: " + counter.AddAsync(2).Result + "/" + counter.N);
            Console.WriteLine("generic: " + Echo(7).Result + "/" + Echo("text").Result + "/" + Echo(long.MaxValue).Result);
            var tryValue = new TaskCompletionSource<int>();
            var tryFault = new TaskCompletionSource();
            Task<int> guarded = AwaitInTry(tryValue.Task, tryFault.Task);
            bool guardedBefore = guarded.IsCompleted;
            tryValue.SetResult(3);
            tryFault.SetException(new InvalidOperationException("fault"));
            Console.WriteLine("try: " + guardedBefore + "/" + guarded.Result);
            Console.WriteLine("runtime async end");
        }

        // Drops posts: only a resumption that declines the captured context can run.
        private sealed class DroppingContext : SynchronizationContext
        {
            public override void Post(SendOrPostCallback callback, object state) { }
        }

        [RuntimeAsyncMethodGeneration(true)]
        private static async Task<bool> ResumeTaskWithoutContext(Task input)
        {
            await input.ConfigureAwait(false);
            return SynchronizationContext.Current is null;
        }

        [RuntimeAsyncMethodGeneration(true)]
        private static async Task<bool> ResumeValueTaskWithoutContext(ValueTask input)
        {
            await input.ConfigureAwait(false);
            return SynchronizationContext.Current is null;
        }

        private sealed class PumpContext(ManualResetEventSlim posted) : SynchronizationContext
        {
            private SendOrPostCallback callback;
            private object state;

            public override void Post(SendOrPostCallback callback, object state)
            {
                this.state = state;
                this.callback = callback;
                posted.Set();
            }

            public bool PumpOne(TimeSpan timeout)
            {
                if (!posted.Wait(timeout))
                    return false;
                callback(state);
                return true;
            }
        }

        [RuntimeAsyncMethodGeneration(true)]
        private static async Task<int> AwaitPlainTask(Task<int> task) => await task;

        [RuntimeAsyncMethodGeneration(true)]
        private static async Task<int> AwaitCapturedTask(Task<int> task) =>
            await task.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext);

        [RuntimeAsyncMethodGeneration(true)]
        private static async Task<int> AwaitForcedReady()
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            return 17;
        }

        private static bool PostsToContext(bool configured, TimeSpan timeout)
        {
            using var posted = new ManualResetEventSlim();
            var context = new PumpContext(posted);
            var source = new TaskCompletionSource<int>();
            SynchronizationContext previous = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(context);
                Task<int> continuation = configured ? AwaitCapturedTask(source.Task) : AwaitPlainTask(source.Task);
                bool pending = !continuation.IsCompleted;
                SynchronizationContext.SetSynchronizationContext(null);
                source.SetResult(23);
                SynchronizationContext.SetSynchronizationContext(context);
                return pending && !continuation.IsCompleted && context.PumpOne(timeout)
                    && continuation.IsCompletedSuccessfully && continuation.Result == 23;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        }

        internal static void RunConfiguredContexts()
        {
            var timeout = TimeSpan.FromSeconds(8);
            SynchronizationContext previous = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DroppingContext());
                var source = new TaskCompletionSource();
                Task<bool> task = ResumeTaskWithoutContext(source.Task);
                Task<bool> valueTask = ResumeValueTaskWithoutContext(new ValueTask(source.Task));
                source.SetResult();
                Console.WriteLine("runtime async configured contexts: task=" + (task.Wait(timeout) && task.Result)
                    + " value task=" + (valueTask.Wait(timeout) && valueTask.Result));
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }

            Task<int> forced = null;
            var worker = new Thread(() => forced = AwaitForcedReady());
            worker.Start();
            worker.Join();
            Console.WriteLine("runtime async force after thread exit: " + (forced.Wait(timeout) && forced.Result == 17));
            Console.WriteLine("runtime async task Post: " + PostsToContext(false, timeout) + "/" + PostsToContext(true, timeout));
        }

        private static void Replace(ref NumberFormatInfo format) => format = NumberFormatInfo.InvariantInfo;

        [RuntimeAsyncMethodGeneration(true)]
        private static async Task<string> ReplaceBeforeYield(NumberFormatInfo format)
        {
            Replace(ref format);
            await Task.Yield();
            return format.NumberDecimalSeparator;
        }

        internal static void RunRefArgument()
        {
            var original = new NumberFormatInfo { NumberDecimalSeparator = "," };
            string resumed = ReplaceBeforeYield(original).Result;
            Console.WriteLine("runtime async ref argument: " + resumed + "/" + original.NumberDecimalSeparator);
        }
    }
}
