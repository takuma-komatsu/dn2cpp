#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

// A blocking wait must service delays on its own scheduler and wake for work
// completed on another thread. The frame loop checks for stalls across repeated waits.
namespace UserThreadDelay;

static class Program
{
    // Workers that never exit: a task handed over is run inline on one of them.
    sealed class Executor
    {
        private readonly Queue<Task> queue = new Queue<Task>();
        private readonly object gate = new object();
        private readonly List<Thread> threads = new List<Thread>();
        private bool stop;

        public Executor(int n)
        {
            for (int i = 0; i < n; i++)
            {
                var t = new Thread(Loop);
                t.IsBackground = true;
                threads.Add(t);
                t.Start();
            }
        }

        public void Submit(Task t)
        {
            lock (gate)
                queue.Enqueue(t);
        }

        public void Stop()
        {
            lock (gate)
                stop = true;
            foreach (var t in threads)
                t.Join();
        }

        private void Loop()
        {
            while (true)
            {
                Task? t = null;
                bool quit;
                lock (gate)
                {
                    quit = stop;
                    if (queue.Count > 0)
                        t = queue.Dequeue();
                }
                if (t is null)
                {
                    if (quit)
                        return;
                    Thread.Sleep(1);
                    continue;
                }
                t.RunSynchronously();
            }
        }
    }

    static async Task<int> DelayChain(int steps, int ms)
    {
        int acc = 0;
        for (int i = 1; i <= steps; i++)
        {
            await Task.Delay(ms);
            acc += i;
        }

        return acc;
    }

    // Delays on either side of a handoff to a user thread.
    static async Task<int> DelayThenHandOff(Executor ex, int ms)
    {
        await Task.Delay(ms);
        var handed = new Task<int>(() => 7);
        ex.Submit(handed);
        int v = await handed;
        await Task.Delay(ms);
        return v + 1;
    }

    sealed class PostingContext : SynchronizationContext
    {
        public bool Posted;

        public override void Post(SendOrPostCallback callback, object? state)
        {
            Posted = true;
            base.Post(callback, state);
        }
    }

    static async Task CheckLock(object gate, ManualResetEventSlim done)
    {
        await Task.Yield();
        // Running on the waiting thread would let the continuation reenter.
        if (Monitor.TryEnter(gate))
            Monitor.Exit(gate);
        else
            done.Set();
    }

    static async Task SignalLater(ManualResetEventSlim done)
    {
        await Task.Delay(30);
        done.Set();
    }

    internal static void WaitOutsideTask()
    {
        using var yielded = new ManualResetEventSlim();
        object gate = new object();
        lock (gate)
        {
            _ = CheckLock(gate, yielded);
            Console.WriteLine("yield outside lock=" + yielded.Wait(5000));
        }

        using var delayed = new ManualResetEventSlim();
        Task work = SignalLater(delayed);
        bool completed = false;
        var waiter = new Thread(() => completed = work.Wait(TimeSpan.FromSeconds(5)));
        waiter.Start();
        Console.WriteLine("delay during join=" + (waiter.Join(6000) && completed && delayed.IsSet));

        bool posted = false;
        var owner = new Thread(() =>
        {
            using var done = new ManualResetEventSlim();
            var context = new PostingContext();
            SynchronizationContext.SetSynchronizationContext(context);
            _ = SignalLater(done);
            posted = done.Wait(5000) && context.Posted;
        });
        owner.Start();
        Console.WriteLine("delay posted during event wait=" + (owner.Join(6000) && posted));
    }

    public static void __GateEntry()
    {
        var ex = new Executor(2);

        // 1. The waiting thread owns the delays.
        Task<int> own = DelayChain(5, 2);
        Console.WriteLine("delay own-thread: " + own.Result); // 15

        // 2. A user thread owns the delays and wakes the waiter.
        int fromWorker = 0;
        var tcs = new TaskCompletionSource<int>();
        var runner = new Thread(() =>
        {
            fromWorker = DelayChain(4, 2).Result; // 10
            tcs.SetResult(fromWorker);
        });
        runner.Start();
        Console.WriteLine("delay user-thread: " + tcs.Task.Result);
        runner.Join();

        // 3. The delays belong to the executor worker, the wait to main.
        var cold = new Task<int>(() => DelayChain(3, 2).Result); // 6
        ex.Submit(cold);
        Console.WriteLine("delay cold-on-worker: " + cold.Result);

        // 4. A delay, a handoff to a worker, then another delay.
        Console.WriteLine("delay handoff: " + DelayThenHandOff(ex, 2).Result); // 8

        // 5. Start and block on a fresh delay chain each frame.
        int total = 0;
        for (int frame = 0; frame < 40; frame++)
        {
            total += DelayChain(2, 1).Result; // 3 per frame
            if ((frame & 7) == 0)
            {
                var handed = new Task<int>(() => 1);
                ex.Submit(handed);
                total += handed.Result;
            }
        }

        Console.WriteLine("delay frames: " + total); // 40*3 + 5 == 125

        ex.Stop();
        Console.WriteLine("delay executor stopped");
    }
}
