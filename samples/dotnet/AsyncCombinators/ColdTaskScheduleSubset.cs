using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace ColdTaskScheduleSubset;

internal static class Program
{
    private static void Fault(string label, Action action)
    {
        try
        {
            action();
            Console.WriteLine(label + " -> returned");
        }
        catch (Exception ex)
        {
            string param = ex is ArgumentException arg ? " [" + arg.ParamName + "]" : "";
            Console.WriteLine(label + " -> " + ex.GetType().Name + ": " + ex.Message + param);
        }
    }

    private sealed class ProbeScheduler : TaskScheduler
    {
        internal Task Pending;
        internal Exception Refusal;
        internal Action BeforeQueue;
        internal CancellationTokenSource CancelBeforeRefusal;
        internal bool ExecuteOnQueue;
        internal bool ExecuteQueuedInline;
        internal bool PreviouslyQueued;
        internal int Queued;
        internal int InlineAttempts;
        private int _calls;
        private bool _current;
        internal bool BaseDequeue(Task task) => base.TryDequeue(task);
        internal bool Dequeue(Task task) => TryDequeue(task);
        internal bool Execute(Task task) => TryExecuteTask(task);
        protected override bool TryDequeue(Task task)
        {
            if (Pending is null || Pending != task) return false;
            Pending = null;
            return true;
        }
        protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
        protected override void QueueTask(Task task)
        {
            Interlocked.Increment(ref Queued);
            BeforeQueue?.Invoke();
            if (CancelBeforeRefusal is not null)
            {
                Pending = task;
                CancelBeforeRefusal.Cancel();
            }
            if (Refusal is not null) throw Refusal;
            if (ExecuteOnQueue)
                TryExecuteTask(task);
            else Pending = task;
        }
        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued)
        {
            Interlocked.Increment(ref InlineAttempts);
            PreviouslyQueued = taskWasPreviouslyQueued;
            return ExecuteQueuedInline && taskWasPreviouslyQueued && TryDequeue(task) && TryExecuteTask(task);
        }

        internal int Observe()
        {
            Interlocked.Increment(ref _calls);
            _current = TaskScheduler.Current == this;
            return 17;
        }

        internal void Report(string name, Task task)
        {
            bool done = task.Wait(TimeSpan.FromSeconds(3));
            string result = done && task is Task<int> value ? " result=" + value.Result : "";
            Console.WriteLine(name + ": complete=" + done + " queue=" + Queued + " inline=" + InlineAttempts
                + " calls=" + _calls + " current=" + _current + result);
        }
    }

    private sealed class CompletionContext : SynchronizationContext
    {
        internal bool Cleared;
        internal int Posts;
        public override void Post(SendOrPostCallback callback, object state)
        {
            Interlocked.Increment(ref Posts);
            Cleared = Task.CurrentId is null && TaskScheduler.Current == TaskScheduler.Default;
            callback(state);
        }
    }

    // Post/QueueTask are user code: either override can run this continuation
    // immediately, and that continuation can synchronously await another deadline.
    private static async Task<bool> NestedDeadlines(SemaphoreSlim outer, SemaphoreSlim inner,
        ManualResetEventSlim started, ManualResetEventSlim finished)
    {
        bool first = await outer.WaitAsync(150);
        var next = inner.WaitAsync(80);
        started.Set();
        bool second = next.Result;
        finished.Set();
        return !first && !second;
    }

    private static async Task<bool> AwaitRelease(SemaphoreSlim semaphore, ManualResetEventSlim released,
        TaskScheduler expected)
    {
        bool acquired = await semaphore.WaitAsync(int.MaxValue);
        // Bound the deadlock if a synchronous override resumes us inside Release.
        return acquired && released.Wait(2000) && TaskScheduler.Current == expected;
    }

    private static void Capture(CompletionContext context, ProbeScheduler scheduler, Action register)
    {
        if (scheduler is not null)
        {
            var entry = new Task(register);
            entry.Start(scheduler);
            entry.Wait();
        }
        else
        {
            var previous = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(context);
                register();
            }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
        }
    }

    internal static void RunDeadlineDispatch(bool customScheduler, bool release = false)
    {
        var outer = new SemaphoreSlim(0);
        var inner = new SemaphoreSlim(0);
        var started = new ManualResetEventSlim(false);
        var finished = new ManualResetEventSlim(false);
        var context = new CompletionContext();
        var scheduler = customScheduler ? new ProbeScheduler { ExecuteOnQueue = true } : null;
        Task<bool> chain = null;
        Capture(context, scheduler, () => chain = release
            ? AwaitRelease(outer, finished, scheduler ?? TaskScheduler.Default)
            : NestedDeadlines(outer, inner, started, finished));
        if (release)
        {
            outer.Release();
            finished.Set();
            bool resumed = chain.Result;
            bool posted = customScheduler ? scheduler.Queued >= 2 : context.Posts > 0 && context.Cleared;
            Console.WriteLine($"release {(customScheduler ? "QueueTask" : "Post")}: {resumed}/{posted}");
            return;
        }
        // Bound an incorrect implementation: report the rescue even if Release
        // correctly observes that the timeout has expired and returns false.
        int rescued = 0;
        var watchdog = new Thread(() =>
        {
            if (!started.Wait(5000) || !finished.Wait(2000))
            {
                Interlocked.Exchange(ref rescued, 1);
                inner.Release();
            }
        });
        watchdog.Start();
        bool result = chain.Result;
        watchdog.Join();
        bool dispatched = customScheduler ? scheduler.Queued >= 2 : context.Posts > 0;
        Console.WriteLine($"deadline {(customScheduler ? "QueueTask" : "Post")}: {result}/{dispatched}/{rescued}");
    }

    private static async Task SignalAfter(Task task, ManualResetEventSlim signal)
    {
        await task;
        signal.Set();
    }

    internal static void RunDeadlineJoins(bool customScheduler)
    {
        var context = new CompletionContext();
        var scheduler = customScheduler ? new ProbeScheduler { ExecuteOnQueue = true } : null;
        int caller = Environment.CurrentManagedThreadId;
        int Submissions() => customScheduler ? scheduler.Queued : context.Posts;

        async Task<bool> WaitForSignal(Task task, ManualResetEventSlim signal, bool direct)
        {
            await task;
            // Bound an inline deadlock. Only the direct indefinite await stays on the caller.
            return signal.Wait(2000) && (Environment.CurrentManagedThreadId == caller) == direct
                && TaskScheduler.Current == (scheduler ?? TaskScheduler.Default);
        }

        bool Mixed(bool finiteFirst)
        {
            var semaphore = new SemaphoreSlim(0);
            var released = new ManualResetEventSlim(false);
            var first = semaphore.WaitAsync(finiteFirst ? 60000 : -1);
            var second = semaphore.WaitAsync(finiteFirst ? -1 : 60000);
            var joined = Task.WhenAll(new Task[] { first, second });
            Task<bool> resumed = null;
            Capture(context, scheduler, () => resumed = WaitForSignal(joined, released, false));
            int before = Submissions();
            semaphore.Release(2);
            released.Set();
            return resumed.Result && first.Result && second.Result
                && Submissions() == before + 1 && semaphore.CurrentCount == 0;
        }

        bool Dependent()
        {
            var semaphore = new SemaphoreSlim(0);
            var signal = new ManualResetEventSlim(false);
            var joined = Task.WhenAll(new Task[] { semaphore.WaitAsync(60000), semaphore.WaitAsync(60000) });
            var indefinite = semaphore.WaitAsync(-1);
            Task producer = null;
            Task<bool> consumer = null;
            Capture(context, scheduler, () =>
            {
                producer = SignalAfter(joined, signal);
                consumer = WaitForSignal(indefinite, signal, true);
            });
            int before = Submissions();
            semaphore.Release(3);
            producer.Wait();
            return consumer.Result && indefinite.Result
                && Submissions() == before + 2 && semaphore.CurrentCount == 0;
        }

        string route = customScheduler ? "QueueTask" : "Post";
        Console.WriteLine($"mixed WhenAll {route}: {Mixed(true)}/{Mixed(false)}");
        Console.WriteLine($"dependent WhenAll {route}: {Dependent()}");
    }

    private static async Task RelayJoin(Task joined)
    {
        await joined.ConfigureAwait(false);
        await Task.Yield();
        await Task.Delay(5).ConfigureAwait(false);
    }

    internal static void RunUncapturedJoins(bool customScheduler, bool unwrap = false)
    {
        var context = new CompletionContext();
        var scheduler = customScheduler ? new ProbeScheduler { ExecuteOnQueue = true } : null;
        int owner = Environment.CurrentManagedThreadId;
        int Submissions() => customScheduler ? scheduler.Queued : context.Posts;

        bool Probe(bool mixed, bool remote, bool late = false)
        {
            var semaphore = new SemaphoreSlim(0);
            var signal = new ManualResetEventSlim(false);
            var released = late ? new ManualResetEventSlim(false) : null;
            var joined = Task.WhenAll(new Task[] { semaphore.WaitAsync(60000), semaphore.WaitAsync(mixed ? -1 : 60000) });
            var indefinite = semaphore.WaitAsync(-1);
            int releaser = owner;
            async Task<bool> Produce()
            {
                Task input = remote ? RelayJoin(Task.WhenAll(new Task[] { joined, Task.CompletedTask })) : joined;
                if (late)
                {
                    // Force the async delegate down the already-completed await path.
                    input = Task.Run(async () =>
                    {
                        if (!released.Wait(5000)) throw new TimeoutException();
                        await joined.ConfigureAwait(false);
                    });
                }
                else if (unwrap)
                    input = Task.Run(() => joined);
                await input.ConfigureAwait(false);
                signal.Set();
                return Environment.CurrentManagedThreadId != owner && Environment.CurrentManagedThreadId != releaser
                    && TaskScheduler.Current == TaskScheduler.Default && SynchronizationContext.Current is null;
            }
            async Task<bool> Consume()
            {
                bool granted = await indefinite;
                released?.Set();
                // Neither the releasing thread nor an owner joining it can pump local work.
                return granted && signal.Wait(2000) && Environment.CurrentManagedThreadId == releaser
                    && TaskScheduler.Current == (scheduler ?? TaskScheduler.Default);
            }
            Task<bool> producer = null;
            Task<bool> consumer = null;
            Capture(context, scheduler, () =>
            {
                producer = Produce();
                consumer = Consume();
            });
            int before = Submissions();
            if (remote)
            {
                var thread = new Thread(() =>
                {
                    releaser = Environment.CurrentManagedThreadId;
                    semaphore.Release(3);
                });
                thread.Start();
                thread.Join();
            }
            else semaphore.Release(3);
            return producer.Result && consumer.Result && Submissions() == before + 1 && semaphore.CurrentCount == 0;
        }

        string route = customScheduler ? "QueueTask" : "Post";
        if (unwrap)
        {
            Console.WriteLine($"unwrapped WhenAll {route}: {Probe(false, false)}/{Probe(true, false, late: true)}");
            return;
        }
        Console.WriteLine($"uncaptured WhenAll {route}: {Probe(false, false)}/{Probe(true, false)}");
        Console.WriteLine($"uncaptured nested remote {route}: {Probe(false, true)}/{Probe(true, true)}");
    }

    internal static bool DeadlineTimerProgress()
    {
        var semaphore = new SemaphoreSlim(0);
        using var armed = new ManualResetEventSlim();
        using var signal = new ManualResetEventSlim();
        async Task Producer()
        {
            await semaphore.WaitAsync(60000).ConfigureAwait(false);
            var delay = Task.Delay(400);
            armed.Set();
            await delay.ConfigureAwait(false);
            signal.Set();
        }
        async Task<bool> Consumer()
        {
            await semaphore.WaitAsync(60000).ConfigureAwait(false);
            return signal.Wait(2000);
        }

        var producer = Producer();
        var consumer = Consumer();
        semaphore.Release();
        if (!armed.Wait(5000)) return false;
        // Let the producer suspend before the blocking callback can reuse its worker.
        Thread.Sleep(60);
        semaphore.Release();
        return consumer.Wait(TimeSpan.FromSeconds(5)) && producer.Wait(TimeSpan.FromSeconds(5))
            && consumer.Result;
    }

    internal static void RunDeadlineDelays()
    {
        bool Probe(bool expire)
        {
            using var cancellation = new CancellationTokenSource();
            using var entered = new ManualResetEventSlim(false);
            var semaphore = new SemaphoreSlim(0);
            async Task<bool> After()
            {
                bool granted = await semaphore.WaitAsync(expire ? 50 : 60000).ConfigureAwait(expire);
                var delay = Task.Delay(60000, cancellation.Token);
                entered.Set();
                try { await delay.ConfigureAwait(false); }
                catch (OperationCanceledException) { return granted != expire; }
                return false;
            }
            Task<bool> task = null;
            if (expire) Capture(new CompletionContext(), null, () => task = After());
            else
            {
                task = After();
                semaphore.Release();
            }
            // A delayed start cannot stand in for observing a live timer.
            bool started = entered.Wait(5000);
            bool early = task.Wait(TimeSpan.FromMilliseconds(150));
            cancellation.Cancel();
            return started && !early && task.Wait(TimeSpan.FromSeconds(5)) && task.Result;
        }
        Console.WriteLine($"deadline delay: {Probe(false)}/{Probe(true)}");
    }

    private static async Task<bool> ResumeAfterFirstPost(bool skipCapture)
    {
        var empty = new SemaphoreSlim(0);
        bool first = await empty.WaitAsync(100);
        // Inline Post did not install a context on its worker. Both forms here
        // must resume without anybody pumping the thread that registered them.
        var secondWait = empty.WaitAsync(60);
        bool second = skipCapture ? await secondWait.ConfigureAwait(false) : await secondWait;
        await Task.Yield();
        await Task.Delay(20);
        return !first && !second;
    }

    internal static void RunDeadlineResumption(bool skipCapture)
    {
        var previous = SynchronizationContext.Current;
        var context = new CompletionContext();
        Task<bool> chain;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            chain = ResumeAfterFirstPost(skipCapture);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        // A blocking .Result on this thread could pump an incorrectly assigned
        // owner. Poll only; a lost continuation is a bounded, observable failure.
        for (int i = 0; i < 500 && !chain.IsCompleted; i++) Thread.Sleep(10);
        Console.WriteLine($"deadline resume {skipCapture}: {context.Posts > 0}/{chain.IsCompleted && chain.Result}");
    }

    internal static void RunSchedulerDequeue()
    {
        var task = new Task(() => { });
        var scheduler = new ProbeScheduler { Pending = task };
        var method = typeof(TaskScheduler).GetMethod("TryDequeue", BindingFlags.Instance | BindingFlags.NonPublic);
        var closedNull = (Func<Task, bool>)method.CreateDelegate(typeof(Func<Task, bool>), null);
        Console.WriteLine("scheduler dequeue: " + scheduler.BaseDequeue(task) + "/"
            + scheduler.Dequeue(task) + "/" + scheduler.Dequeue(task) + " closed-null=" + closedNull(task));
    }

    internal static void RunCustomStart()
    {
        using var source = new CancellationTokenSource();
        int calls = 0;
        var task = new Task(() => calls++, source.Token);
        var scheduler = new ProbeScheduler();
        task.Start(scheduler);
        bool handedOff = scheduler.Pending == task && task.Status == TaskStatus.WaitingToRun;
        source.Cancel();
        bool canceled = scheduler.Pending is null && task.IsCanceled;

        scheduler.Refusal = new FormatException("queue refused");
        var refused = new Task(() => calls++);
        bool faulted = false;
        try { refused.Start(scheduler); }
        catch (TaskSchedulerException e)
        {
            faulted = ReferenceEquals(e.InnerException, scheduler.Refusal)
                && ReferenceEquals(refused.Exception.InnerException, e);
        }
        Console.WriteLine("custom Start: handoff=" + handedOff + " canceled=" + canceled + " faulted=" + faulted + " calls=" + calls);

        using var duringQueue = new CancellationTokenSource();
        scheduler.CancelBeforeRefusal = duringQueue;
        var removed = new Task(() => calls++, duringQueue.Token);
        bool storedAfterCancellation = false;
        try { removed.Start(scheduler); }
        catch (Exception e)
        {
            storedAfterCancellation = e is InvalidCastException && removed.IsFaulted
                && ReferenceEquals(removed.Exception?.InnerException?.InnerException, scheduler.Refusal);
        }
        Console.WriteLine("custom Start: rejected after cancellation=" + storedAfterCancellation);

        var owner = new ProbeScheduler();
        Task<int> outer = null;
        Task inner = null;
        bool hidden = false;
        inner = new Task(() => hidden = TaskScheduler.Current == TaskScheduler.Default && Task.CurrentId == inner.Id,
            TaskCreationOptions.HideScheduler);
        outer = new Task<int>(() =>
        {
            inner.Start();
            bool nested = owner.Pending == inner && owner.Execute(inner);
            return nested && hidden && TaskScheduler.Current == owner && Task.CurrentId == outer.Id ? 42 : 0;
        });
        outer.Start(owner);
        var context = new CompletionContext();
        var previous = SynchronizationContext.Current;
        Task observed;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            observed = ObserveCompletion(outer);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        bool ran = owner.Execute(outer);
        observed.Wait();
        Console.WriteLine("custom execute: first=" + ran + " repeat=" + owner.Execute(outer)
            + " result=" + outer.Result + " restored=" + (TaskScheduler.Current == TaskScheduler.Default && Task.CurrentId is null)
            + " canceled before rejection=" + scheduler.Execute(removed));
        Fault("foreign execute", () => scheduler.Execute(outer));
        Console.WriteLine("custom execute: completion post=" + context.Cleared + " racing refusal=" + RejectRunningTask());
    }

    private static async Task ObserveCompletion(Task task) => await task;

    internal static void RunManagedDispatch()
    {
        Console.WriteLine("== managed scheduler dispatch ==");
        var factoryAction = new ProbeScheduler { ExecuteOnQueue = true };
        factoryAction.Report("StartNew(Action)", Task.Factory.StartNew(() => { factoryAction.Observe(); },
            CancellationToken.None, TaskCreationOptions.None, factoryAction));
        var factoryFunc = new ProbeScheduler { ExecuteOnQueue = true };
        factoryFunc.Report("StartNew(Func)", Task.Factory.StartNew(factoryFunc.Observe,
            CancellationToken.None, TaskCreationOptions.None, factoryFunc));

        var source = new TaskCompletionSource<int>();
        var actionScheduler = new ProbeScheduler { ExecuteOnQueue = true };
        var funcScheduler = new ProbeScheduler { ExecuteOnQueue = true };
        Task action = source.Task.ContinueWith(_ => { actionScheduler.Observe(); }, actionScheduler);
        Task<int> func = source.Task.ContinueWith(t => t.Result + funcScheduler.Observe(), funcScheduler);
        Console.WriteLine("continuations pending=" + (!action.IsCompleted && !func.IsCompleted
            && actionScheduler.Queued == 0 && funcScheduler.Queued == 0));
        source.SetResult(25);
        actionScheduler.Report("ContinueWith(Action)", action);
        funcScheduler.Report("ContinueWith(Func)", func);

        var sync = new ProbeScheduler { ExecuteOnQueue = true };
        bool inlineFirst = false;
        sync.BeforeQueue = () => inlineFirst = sync.InlineAttempts == 1;
        var cold = new Task(() => sync.Observe());
        cold.RunSynchronously(sync);
        sync.Report("RunSynchronously inline first=" + inlineFirst, cold);
    }

    internal static void RunQueuedWait()
    {
        var scheduler = new ProbeScheduler { ExecuteQueuedInline = true };
        int bodyThread = 0;
        var held = new Task(() =>
        {
            bodyThread = Environment.CurrentManagedThreadId;
            scheduler.Observe();
        });
        held.Start(scheduler);
        if (scheduler.Pending != held || held.IsCompleted)
            throw new InvalidOperationException("The scheduler did not hold the task");

        using var entering = new ManualResetEventSlim();
        Exception waitError = null;
        var waiter = new Thread(() =>
        {
            entering.Set();
            try { held.Wait(); }
            catch (Exception e) { waitError = e; }
        }) { IsBackground = true };
        waiter.Start();
        var limit = TimeSpan.FromSeconds(3);
        bool unaided = entering.Wait(limit) && waiter.Join(limit);
        if (!unaided)
        {
            try { scheduler.Execute(held); }
            finally
            {
                if (!waiter.Join(limit))
                    throw new TimeoutException("Wait did not return after releasing the task");
            }
        }
        if (waitError is not null) throw new InvalidOperationException("Queued task wait failed", waitError);
        scheduler.Report("queued Wait unaided=" + unaided + " previously queued=" + scheduler.PreviouslyQueued
            + " on waiter=" + (bodyThread == waiter.ManagedThreadId), held);
    }

    private static async Task<bool> ResumeOn(Task pending, TaskScheduler expected, bool yield = false, bool capture = true)
    {
        if (yield) await Task.Yield();
        else if (capture) await pending;
        else await pending.ConfigureAwait(false);
        return TaskScheduler.Current == expected;
    }

    internal static void RunAwaitScheduler()
    {
        var scheduler = new ProbeScheduler { ExecuteOnQueue = true };
        var posted = new CompletionContext();
        var bypassed = new CompletionContext();
        var source = new TaskCompletionSource<int>();
        Task<bool> pending = null, yielded = null, preferred = null, uncaptured = null;
        bool entered = false;
        var entry = new Task(() =>
        {
            var previous = SynchronizationContext.Current;
            entered = previous is null && TaskScheduler.Current == scheduler;
            pending = ResumeOn(source.Task, scheduler);
            yielded = ResumeOn(source.Task, scheduler, yield: true);
            try
            {
                SynchronizationContext.SetSynchronizationContext(posted);
                preferred = ResumeOn(source.Task, TaskScheduler.Default);
                SynchronizationContext.SetSynchronizationContext(bypassed);
                uncaptured = ResumeOn(source.Task, TaskScheduler.Default, capture: false);
            }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
        });
        entry.Start(scheduler);
        var limit = TimeSpan.FromSeconds(3);
        if (!entry.Wait(limit) || pending.IsCompleted || preferred.IsCompleted || uncaptured.IsCompleted)
            throw new InvalidOperationException("The awaits did not suspend on the pending task");
        source.SetResult(1);
        if (!Task.WhenAll(new Task[] { pending, yielded, preferred, uncaptured }).Wait(limit))
            throw new TimeoutException("The await continuations did not finish");
        Console.WriteLine("await scheduler: entered=" + entered + " pending=" + pending.Result + " yield=" + yielded.Result
            + " queues=" + scheduler.Queued);
        Console.WriteLine("await context preference: posts=" + posted.Posts + "/" + bypassed.Posts
            + " default scheduler=" + preferred.Result + "/" + uncaptured.Result);
    }

    private static bool RejectRunningTask()
    {
        using var entered = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var owner = new ProbeScheduler { Refusal = new ApplicationException("queue") };
        var failure = new FormatException("body");
        var task = new Task(() => { entered.Set(); finish.Wait(); throw failure; });
        bool rejectedFinish = false;
        var worker = new Thread(() =>
        {
            try { owner.Execute(task); }
            catch (InvalidCastException) { rejectedFinish = true; }
        });
        owner.BeforeQueue = () => { worker.Start(); entered.Wait(); };
        try { task.Start(owner); }
        catch (TaskSchedulerException) { }
        finally { finish.Set(); }
        worker.Join();
        var errors = task.Exception.InnerExceptions;
        return rejectedFinish && errors.Count == 2 && ReferenceEquals(errors[0].InnerException, owner.Refusal)
            && ReferenceEquals(errors[1], failure);
    }

    internal static void RunSchedulerIds()
    {
        Console.WriteLine("== scheduler ids ==");
        var defaultScheduler = TaskScheduler.Default;
        int defaultId = defaultScheduler.Id;
        var property = typeof(TaskScheduler).GetProperty(nameof(TaskScheduler.Id));
        Console.WriteLine("default/current/reflected: " + (defaultId > 0) + "/" +
            (defaultScheduler.Id == defaultId) + "/" + (TaskScheduler.Current.Id == defaultId) + "/" +
            ((int)property.GetValue(defaultScheduler) == defaultId));

        TaskScheduler first = new ProbeScheduler();
        TaskScheduler second = new ProbeScheduler();
        int secondId = second.Id;
        int taskId = new Task(() => { }).Id;
        int firstId = first.Id;
        Console.WriteLine("read order and independent task counter: " + (secondId > defaultId) + "/" +
            (firstId == secondId + 1) + "/" + (taskId > 0) + "/" + (first.Id == firstId));

        var shared = (TaskScheduler)RuntimeHelpers.GetUninitializedObject(typeof(ProbeScheduler));
        using var start = new ManualResetEventSlim();
        int left = 0;
        int right = 0;
        var reader1 = new Thread(() => { start.Wait(); left = shared.Id; });
        var reader2 = new Thread(() => { start.Wait(); right = shared.Id; });
        reader1.Start();
        reader2.Start();
        start.Set();
        reader1.Join();
        reader2.Join();
        Console.WriteLine("shared first read: " + (left > firstId) + "/" + (left == right) + "/" +
            (left == shared.Id));
    }

    internal static void __GateEntry()
    {
        Console.WriteLine("== cold task scheduler ==");
        Console.WriteLine("scheduler: " + (TaskScheduler.Default is not null) + "," +
            (TaskScheduler.Current is not null) + "," +
            ReferenceEquals(TaskScheduler.Default, TaskScheduler.Current));

        var cold = new Task(() => { });
        Fault("cold Start(null)", () => cold.Start(null!));
        Fault("cold RunSynchronously(null)", () => cold.RunSynchronously(null!));
        cold.RunSynchronously();
        Fault("completed Start(null)", () => cold.Start(null!));
        Fault("completed RunSynchronously(null)", () => cold.RunSynchronously(null!));

        var promise = new TaskCompletionSource();
        Fault("promise Start(null)", () => promise.Task.Start(null!));
        Fault("promise Start(default)", () => promise.Task.Start(TaskScheduler.Default));
        Fault("promise RunSynchronously(default)", () => promise.Task.RunSynchronously(TaskScheduler.Default));

        var continuation = promise.Task.ContinueWith(_ => { });
        Fault("continuation Start(default)", () => continuation.Start(TaskScheduler.Default));
        Fault("continuation RunSynchronously(default)", () => continuation.RunSynchronously(TaskScheduler.Default));
        promise.SetResult();
        continuation.Wait();

        var pending = new TaskCompletionSource();
        Task started = Task.Run(() => pending.Task.Wait());
        Fault("started Start(default)", () => started.Start(TaskScheduler.Default));
        Fault("started RunSynchronously(default)", () => started.RunSynchronously(TaskScheduler.Default));
        pending.SetResult();
        started.Wait();

        var inner = new TaskCompletionSource();
        Task unwrap = Task.Run((Func<Task>)(() => inner.Task));
        Fault("unwrap Start(default)", () => unwrap.Start(TaskScheduler.Default));
        Fault("unwrap RunSynchronously(default)", () => unwrap.RunSynchronously(TaskScheduler.Default));
        inner.SetResult();
        unwrap.Wait();

        Fault("StartNew(action, null)", () => Task.Factory.StartNew(
            () => { }, CancellationToken.None, TaskCreationOptions.None, null!));
        Fault("StartNew(null action, null)", () => Task.Factory.StartNew(
            (Action)null!, CancellationToken.None, TaskCreationOptions.None, null!));
        Fault("StartNew<int>(null)", () => Task.Factory.StartNew(
            () => 1, CancellationToken.None, TaskCreationOptions.None, null!));
        Fault("StartNew<int>(null function, null scheduler)", () => Task.Factory.StartNew<int>(
            (Func<int>)null!, CancellationToken.None, TaskCreationOptions.None, null!));
        Fault("StartNew<int>(null function, state, null scheduler)", () => Task.Factory.StartNew<int>(
            (Func<object?, int>)null!, null, CancellationToken.None, TaskCreationOptions.None, null!));
        Fault("ContinueWith(action, null)", () => Task.CompletedTask.ContinueWith(
            _ => { }, CancellationToken.None, TaskContinuationOptions.None, null!));
        Fault("ContinueWith(null action, null)", () => Task.CompletedTask.ContinueWith(
            (Action<Task>)null!, CancellationToken.None, TaskContinuationOptions.None, null!));
        Fault("ContinueWith<int>(function, null)", () => Task.CompletedTask.ContinueWith(
            _ => 1, CancellationToken.None, TaskContinuationOptions.None, null!));
        Console.WriteLine("cold task scheduler end");
    }
}
