using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

// Real OS threads exercising the synchronization primitives under genuine parallelism.
// Worker totals are read after joining. The volatile handoff checks ordering during publication.
static class Program
{
    static int s_counter;        // Interlocked.Increment across threads
    static long s_lockSum;       // lock-protected accumulate across threads
    static readonly object s_lock = new object();
    static int s_flag;           // Volatile handoff

    const int N = 8;
    const int K = 10000;

    static void Worker()
    {
        for (int i = 0; i < K; i++)
            Interlocked.Increment(ref s_counter);
        for (int i = 0; i < K; i++)
            lock (s_lock) { s_lockSum += 2; }
    }

    // Cross-thread sub-word atomics. Sentinel lives in the byte next to the
    // Exchange-hammered Hot, so an atomic wider than the declared width stomps it.
    struct HotPack { public byte Hot; public byte Sentinel; }
    static byte s_byteCounter;
    static HotPack s_pack;

    static void ByteWorker()
    {
        for (int i = 0; i < 50; i++)
        {
            while (true)
            {
                byte cur = Volatile.Read(ref s_byteCounter);
                byte next = (byte)(cur + 1);
                if (Interlocked.CompareExchange(ref s_byteCounter, next, cur) == cur)
                    break;
            }
            Interlocked.Exchange(ref s_pack.Hot, (byte)(i + 1));
        }
    }

    // An explicit static constructor (not beforefieldinit) so every static access is
    // guarded, doing enough work that a broken guard's init window is wide. Inits must
    // read 1, and Sum must never be observed half-initialized by a racing reader.
    static class LazyInit
    {
        public static int Inits;
        public static readonly long Sum;

        static LazyInit()
        {
            var table = new long[4096];
            for (int i = 0; i < table.Length; i++)
                table[i] = i * 3L;
            long s = 0;
            for (int i = 0; i < table.Length; i++)
                s += table[i];
            Sum = s; // 3 * 4095 * 4096 / 2 = 25159680
            Inits++;
        }
    }

    // Two precise-init types whose initializers touch each other, first used on two
    // threads at once. Each initializer waits until both are in flight before it
    // crosses over, so the crossings always form a cycle; .NET lets one side proceed
    // on the other type's partial state rather than deadlock. Which side proceeds
    // depends on timing, so only the joined outcome and final values print.
    static int s_cycleStarted;

    static void CycleArrive()
    {
        Interlocked.Increment(ref s_cycleStarted);
        while (Volatile.Read(ref s_cycleStarted) < 2)
            Thread.Yield();
    }

    static class CycleA
    {
        public static int Value;
        public static int Seen;

        static CycleA()
        {
            CycleArrive();
            Seen = CycleB.Value;
            Value = 1;
        }
    }

    static class CycleB
    {
        public static int Value;
        public static int Seen;

        static CycleB()
        {
            CycleArrive();
            Seen = CycleA.Value;
            Value = 2;
        }
    }

    // Background workers joined under a deadline: an initializer deadlock fails the
    // run with a nonzero exit instead of hanging it.
    static void RunInitCycle()
    {
        Console.WriteLine("== init cycle ==");
        int readA = 0, readB = 0;
        var a = new Thread(() => { readA = CycleA.Value; }) { IsBackground = true };
        var b = new Thread(() => { readB = CycleB.Value; }) { IsBackground = true };
        a.Start();
        b.Start();
        var limit = TimeSpan.FromSeconds(30);
        if (!a.Join(limit) || !b.Join(limit))
        {
            Console.WriteLine("init cycle hung");
            Environment.Exit(1);
        }
        Console.WriteLine("init cycle joined=True");
        Console.WriteLine($"init cycle worker reads={readA}/{readB}");
        Console.WriteLine($"init cycle values={CycleA.Value}/{CycleB.Value}");
        Console.WriteLine("init cycle end");
    }

    // Separate cache lines allow the two loads to complete out of order on ARM64.
    [StructLayout(LayoutKind.Explicit)]
    sealed class Publication
    {
        [FieldOffset(0)] public int Data;
        [FieldOffset(256)] public volatile int Ready;
    }

    static void RunVolatileHandoff()
    {
        const int Last = 2_000_000;
        var box = new Publication();
        var writer = new Thread(() =>
        {
            for (int i = 1; i <= Last; i++)
            {
                box.Data = i;
                box.Ready = i;
            }
        });
        writer.Start();
        int ready, stale = 0;
        do
        {
            ready = box.Ready;
            if (box.Data < ready)
                stale++;
        } while (ready != Last);
        writer.Join();
        Console.WriteLine($"volatile handoff stale={stale}");
    }

    static void RunThreadPriority()
    {
        static void Fault(Action action)
        {
            try { action(); }
            catch (ArgumentOutOfRangeException ex)
            {
                Console.WriteLine($"priority range={ex.Message} nulls={ex.ParamName is null}/{ex.ActualValue is null}");
            }
            catch (ThreadStateException ex)
            {
                Console.WriteLine("priority stopped=" + ex.Message);
            }
        }

        using var ready = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        ThreadPriority initial = default, updated = default;
        var worker = new Thread(() =>
        {
            initial = Thread.CurrentThread.Priority;
            Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
            ready.Set();
            resume.Wait();
            updated = Thread.CurrentThread.Priority;
        });
        Console.WriteLine($"priority defaults={Thread.CurrentThread.Priority}/{worker.Priority}");
        for (int i = 0; i <= 4; i++)
        {
            worker.Priority = (ThreadPriority)i;
            Console.WriteLine("priority value=" + worker.Priority);
        }
        worker.Priority = ThreadPriority.BelowNormal;
        Fault(() => worker.Priority = (ThreadPriority)(-1));
        Fault(() => worker.Priority = (ThreadPriority)5);
        Console.WriteLine("priority before start=" + worker.Priority);
        worker.Start();
        ready.Wait();
        var running = worker.Priority;
        worker.Priority = ThreadPriority.Highest;
        resume.Set();
        worker.Join();
        Console.WriteLine($"priority worker={initial}/{running}/{updated}");
        Fault(() => _ = worker.Priority);
        Fault(() => worker.Priority = ThreadPriority.Normal);
        Fault(() => worker.Priority = (ThreadPriority)5);

        Thread missing = null!;
        try { _ = missing.Priority; }
        catch (NullReferenceException) { Console.WriteLine("priority null get=NullReferenceException"); }
        try { missing.Priority = (ThreadPriority)5; }
        catch (NullReferenceException) { Console.WriteLine("priority null set=NullReferenceException"); }
    }

    static void Main(string[] args)
    {
        // Pin both cultures first: gate output must not depend on the host locale.
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        if (args.Length != 0 && args[0] == "threading-private-boundary")
        {
            ThreadingPrivateSubset.NotificationBoundary();
            return;
        }

        var threads = new Thread[N];
        for (int i = 0; i < N; i++)
            threads[i] = new Thread(Worker);
        for (int i = 0; i < N; i++)
            threads[i].Start();
        for (int i = 0; i < N; i++)
            threads[i].Join();

        Console.WriteLine(s_counter);                              // 80000
        Console.WriteLine(s_lockSum);                              // 160000
        Console.WriteLine(Thread.CurrentThread.ManagedThreadId > 0); // True (main)

        // ParameterizedThreadStart: the boxed argument flows to the worker.
        int captured = 0;
        var pt = new Thread(o => { captured = (int)o!; });
        pt.Start(42);
        pt.Join();
        Console.WriteLine(captured);                               // 42

        // Volatile handoff: the producer writes data then sets the flag, and Join
        // establishes the happens-before the consumer reads under.
        int shared = 0;
        var producer = new Thread(() => { shared = 7; Volatile.Write(ref s_flag, 1); });
        producer.Start();
        producer.Join();
        Console.WriteLine(Volatile.Read(ref s_flag) == 1 ? shared : -1); // 7

        var w = new Thread(() => Thread.Sleep(1));
        Console.WriteLine(w.IsAlive);                              // False (not started)
        w.Start();
        w.Join();
        Console.WriteLine(w.IsAlive);                              // False (finished)

        // 4 threads x 50 CAS-increments on a shared byte: exactly 200, no wrap, and the
        // adjacent sentinel byte keeps its initial value.
        s_pack.Sentinel = 0x5A;
        var byteThreads = new Thread[4];
        for (int i = 0; i < 4; i++)
            byteThreads[i] = new Thread(ByteWorker);
        for (int i = 0; i < 4; i++)
            byteThreads[i].Start();
        for (int i = 0; i < 4; i++)
            byteThreads[i].Join();
        Console.WriteLine(s_byteCounter);                          // 200
        Console.WriteLine(s_pack.Hot);                             // 50 (every worker's last write)
        Console.WriteLine(s_pack.Sentinel);                        // 90 (0x5A intact)

        // N threads race the FIRST USE of a lazily-initialized type: the cctor must run
        // exactly once and every racing reader must see fully-initialized statics. A guard
        // without a happens-before edge, or one two threads can enter, shows a 0 sum or
        // Inits > 1.
        var initSeen = new long[N];
        var initThreads = new Thread[N];
        for (int i = 0; i < N; i++)
        {
            int idx = i;
            initThreads[i] = new Thread(() => { initSeen[idx] = LazyInit.Sum; });
        }
        for (int i = 0; i < N; i++)
            initThreads[i].Start();
        for (int i = 0; i < N; i++)
            initThreads[i].Join();
        long initTotal = 0;
        for (int i = 0; i < N; i++)
            initTotal += initSeen[i];
        Console.WriteLine(LazyInit.Inits);                         // 1 (cctor ran exactly once)
        Console.WriteLine(initTotal);                              // 201277440 (N * 25159680)

        if (args.Length != 0 && args[0] == "before-init-cycle")
            return;
        RunInitCycle();
        if (args.Length != 0 && args[0] == "before-thread-names")
            return;
        ThreadingPrivateSubset.PublicNames();
        if (args.Length != 0 && args[0] == "before-volatile-handoff")
            return;
        RunVolatileHandoff();
        if (args.Length != 0 && args[0] == "before-thread-priority")
            return;
        RunThreadPriority();
    }
}
