using System;
using System.Diagnostics;
#if GODOT_WEB
using System.Collections.Generic;
using System.IO;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Wasm;
using Microsoft.Win32.SafeHandles;
#endif
#if GODOT_WEB || GODOT_WINDOWS
using System.Runtime.InteropServices;
#endif
using System.Threading;
using System.Threading.Tasks;
using Godot;

// The scripted node of the exported game. Kept small on purpose: the deep
// mono-module surface is covered by the DotnetSample gates, so what this one
// proves is the *export pipeline* — a game the forked editor transpiled and
// packaged runs inside a real exported .app with no .NET runtime beside it.
public partial class ExportProbe : Node
{
#if GODOT_WEB
    private string _seedUserFile;

    [DllImport("libSystem.Security.Cryptography.Native.Apple", EntryPoint = "AppleCryptoNative_GetRandomBytes")]
    private static extern unsafe int AppleCryptoNativeGetRandomBytes(byte* buffer, int length, int* status);
#endif

#if GODOT_WINDOWS
    [DllImport("dn2cpp_editor_export_dependency", EntryPoint = "dn2cpp_editor_export_dependency_value")]
    private static extern int EditorExportDependencyValue();
#endif

    // Overridden by the scene: reaching the C# instance through the engine's Set
    // bridge proves the script instance is tied to the native object.
    [Export]
    public int Answer { get; set; } = -1;

    // The GC churn is spread over frames so none allocates a spike, and the total
    // is kept modest to stay friendly to the browser tab the Web export runs in.
    private const int GcAllocFrames = 8;
    private const int GcArraysPerFrame = 8;
    private const int GcFinalizablesPerFrame = 4;

    private int _frames;
    private bool _gcReported;
    private bool _signalResumed;
    private bool _typedArray;
    private bool _typedDictionary;

    // Read at _Ready and again frames later. Both public MemberReferences resolve to real
    // CoreLib bodies and reach separate libSystem.Native monotonic-clock P/Invokes. A wasm
    // side module turns a missing PAL symbol into an import that fails only on the first
    // CALL, so both clocks have to be CALLED here. `System.` is not optional:
    // Godot.Environment is the WorldEnvironment resource, so under `using Godot` the bare
    // name is ambiguous and game code has to qualify it.
    private long _tickAtReady;
    private long _stampAtReady;

    public override void _Ready()
    {
#if GODOT_WEB
        if (ProbeUserFileReload())
        {
            SetProcess(false);
            return;
        }
#endif
        // The markers go through plain stdout: on iOS GD.Print reaches only the
        // platform logger, which the simulator launch pty cannot observe.
        Console.WriteLine($"DN2CPP_EXPORT_READY name={Name} answer={Answer}");
        // One engine-logger line stays behind so the macOS gate still proves the
        // GD.Print path end to end.
        GD.Print("DN2CPP_EXPORT_GDPRINT engine logger path ok");
        _tickAtReady = System.Environment.TickCount64;
        _stampAtReady = Stopwatch.GetTimestamp();

#if GODOT_WINDOWS
        Console.WriteLine($"DN2CPP_EXPORT_DEPENDENCY value={EditorExportDependencyValue() == 73}");
#endif
#if GODOT_WEB
        int simdSum = PackedSimd.IsSupported
            ? PackedSimd.Add(Vector128.Create(Answer), Vector128.Create(1)).GetElement(0)
            : -1;
        Console.WriteLine($"DN2CPP_EXPORT_SIMD sum={simdSum}");
        ProbeFileSystem();
#endif
        ProbeCsprng();
        ProbeInterop();
        _ = ProbeSignalAsync();
        ProbeTypedCollections();
    }

#if GODOT_WEB
    private bool ProbeUserFileReload()
    {
        string[] args = OS.GetCmdlineUserArgs();
        if (args.Length != 1)
            return false;

        string save = ProjectSettings.GlobalizePath("user://dn2cpp-save.txt");
        string pending = save + ".tmp";
        string journal = save + ".journal";
        switch (args[0])
        {
            case "userfs-seed":
                _seedUserFile = save;
                File.WriteAllText(save, "initial");
                File.WriteAllText(journal, "entry");
                return false;
            case "userfs-replace":
                bool seeded = File.ReadAllText(save) == "initial" && File.ReadAllText(pending) == "replacement";
                Console.WriteLine($"DN2CPP_EXPORT_USERFS_SEED restored={seeded}");
                File.Move(pending, save, overwrite: true);
                break;
            case "userfs-delete":
                bool replaced = File.ReadAllText(save) == "replacement" && !File.Exists(pending);
                Console.WriteLine($"DN2CPP_EXPORT_USERFS_REPLACE restored={replaced}");
                File.Delete(save);
                File.WriteAllBytes(journal, Array.Empty<byte>());
                break;
            case "userfs-verify":
                bool deleted = !File.Exists(save) && !File.Exists(pending);
                bool truncated = File.ReadAllBytes(journal).Length == 0;
                Console.WriteLine($"DN2CPP_EXPORT_USERFS_DELETE restored={deleted} truncated={truncated}");
                GetTree().Quit();
                return true;
            default:
                return false;
        }
        Console.WriteLine("DN2CPP_EXPORT_USERFS_WAIT " + save);
        return true;
    }

    // Exercises the MEMFS filesystem PAL end to end inside a Godot Web side module,
    // where an unlinked libc or SystemNative_* symbol would throw at first call.
    private static void ProbeFileSystem()
    {
        bool createDir = false;
        bool writeBytes = false;
        bool enumDir = false;
        bool copyMoveReplace = false;
        bool metadata = false;
        bool symlink = false;
        bool tempDir = false;
        bool randomAccess = false;
        bool deleteDir = false;

        DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("dn2cpp-web-fs-");
        string root = tempRoot.FullName;
        string metaFile = Path.Combine(root, "meta.dat");
        try
        {
            tempDir = tempRoot.Exists;

            string nested = Path.Combine(root, "sub", "deep");
            DirectoryInfo deepInfo = Directory.CreateDirectory(nested);
            DirectoryInfo deepAgain = Directory.CreateDirectory(nested);
            createDir = deepInfo.Exists && deepInfo.Name == "deep" && deepAgain.Exists;

            string fileA = Path.Combine(root, "a.txt");
            string fileB = Path.Combine(nested, "b.bin");
            File.WriteAllText(fileA, "web-alpha");
            byte[] payload = new byte[] { 3, 1, 4, 1, 5 };
            File.WriteAllBytes(fileB, payload);
            byte[] readBack = File.ReadAllBytes(fileB);
            writeBytes = File.ReadAllText(fileA) == "web-alpha"
                && readBack.Length == payload.Length
                && readBack[0] == 3
                && readBack[4] == 5;

            var enumFiles = new List<string>(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories));
            string[] allFiles = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
            string[] allDirs = Directory.GetDirectories(root, "*", SearchOption.AllDirectories);
            string[] drives = Directory.GetLogicalDrives();
            enumDir = enumFiles.Count == 2
                && allFiles.Length == 2
                && allDirs.Length == 2
                && drives.Length == 1
                && drives[0] == "/";

            string copied = Path.Combine(root, "copy.txt");
            string moved = Path.Combine(root, "move.txt");
            string replDst = Path.Combine(root, "repl-dst.txt");
            string replBak = Path.Combine(root, "repl-bak.txt");
            File.Copy(fileA, copied);
            File.Move(copied, moved);
            File.WriteAllText(replDst, "old-val");
            File.Replace(moved, replDst, replBak);
            copyMoveReplace = !File.Exists(copied)
                && !File.Exists(moved)
                && File.ReadAllText(replDst) == "web-alpha"
                && File.ReadAllText(replBak) == "old-val";

            File.WriteAllBytes(metaFile, new byte[] { 7, 8, 9 });
            File.SetAttributes(metaFile, File.GetAttributes(metaFile) | FileAttributes.ReadOnly);
            bool roSet = (File.GetAttributes(metaFile) & FileAttributes.ReadOnly) != 0;
            bool roBlocked = false;
            try
            {
                using (var fs = new FileStream(metaFile, FileMode.Open, System.IO.FileAccess.Write))
                {
                }
            }
            catch (UnauthorizedAccessException)
            {
                roBlocked = true;
            }
            File.SetAttributes(metaFile, File.GetAttributes(metaFile) & ~FileAttributes.ReadOnly);
            bool roCleared = (File.GetAttributes(metaFile) & FileAttributes.ReadOnly) == 0;
            DateTime expectedMtime = new DateTime(2024, 6, 15, 12, 34, 56, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(metaFile, expectedMtime);
            bool mtimeOk = File.GetLastWriteTimeUtc(metaFile) == expectedMtime;
            File.SetCreationTimeUtc(metaFile, new DateTime(2024, 6, 13, 8, 9, 10, DateTimeKind.Utc));
            metadata = roSet && roBlocked && roCleared && mtimeOk;

            string linkPath = Path.Combine(root, "link-a.txt");
            File.CreateSymbolicLink(linkPath, "a.txt");
            FileSystemInfo resolved = File.ResolveLinkTarget(linkPath, returnFinalTarget: true);
            symlink = resolved is not null
                && resolved.Name == "a.txt"
                && File.ReadAllText(linkPath) == "web-alpha";

            string vecPath = Path.Combine(root, "vec.bin");
            using (SafeFileHandle fh = File.OpenHandle(vecPath, FileMode.Create, System.IO.FileAccess.ReadWrite))
            {
                ReadOnlyMemory<byte>[] writeSegs = new ReadOnlyMemory<byte>[]
                {
                    new byte[] { 10, 20 },
                    new byte[] { 30, 40, 50 },
                };
                RandomAccess.Write(fh, writeSegs, 0);

                byte[] part0 = new byte[3];
                byte[] part1 = new byte[2];
                Memory<byte>[] readSegs = new Memory<byte>[] { part0, part1 };
                long readCount = RandomAccess.Read(fh, readSegs, 0);
                randomAccess = readCount == 5
                    && part0[0] == 10
                    && part0[2] == 30
                    && part1[1] == 50;
            }

            Directory.Delete(root, recursive: true);
            deleteDir = !Directory.Exists(root);
        }
        finally
        {
            if (File.Exists(metaFile))
            {
                FileAttributes attrs = File.GetAttributes(metaFile);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(metaFile, attrs & ~FileAttributes.ReadOnly);
                }
            }
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }

        Console.WriteLine($"DN2CPP_EXPORT_FILESYSTEM createDir={createDir} writeBytes={writeBytes} enumDir={enumDir} copyMoveReplace={copyMoveReplace} metadata={metadata} symlink={symlink} tempDir={tempDir} randomAccess={randomAccess} deleteDir={deleteDir}");
    }
#endif

    // The Web-only direct call pins the exact native ABI that its POSIX-flavoured
    // BCL imports. The public calls prove each target's RandomNumberGenerator reaches
    // a real-entropy path. Report only derived properties so the log is deterministic.
    private static unsafe void ProbeCsprng()
    {
        const int Length = 32;
#if GODOT_WEB
        byte* directFirst = stackalloc byte[Length];
        byte* directSecond = stackalloc byte[Length];
        int firstStatus = -1;
        int secondStatus = -1;
        int firstResult = AppleCryptoNativeGetRandomBytes(directFirst, Length, &firstStatus);
        int secondResult = AppleCryptoNativeGetRandomBytes(directSecond, Length, &secondStatus);

        bool native = firstResult == 1 && secondResult == 1
            && firstStatus == 0 && secondStatus == 0;
        bool directEntropy = HasNonZeroByte(directFirst, Length)
            && HasNonZeroByte(directSecond, Length)
            && !BuffersEqual(directFirst, directSecond, Length);
#endif

        byte[] publicFirst = System.Security.Cryptography.RandomNumberGenerator.GetBytes(Length);
        byte[] publicSecond = System.Security.Cryptography.RandomNumberGenerator.GetBytes(Length);
        bool publicEntropy = HasNonZeroByte(publicFirst)
            && HasNonZeroByte(publicSecond)
            && !publicFirst.AsSpan().SequenceEqual(publicSecond);

#if GODOT_WEB
        Console.WriteLine($"DN2CPP_EXPORT_CSPRNG native={native} directEntropy={directEntropy} publicEntropy={publicEntropy}");
#else
        Console.WriteLine($"DN2CPP_EXPORT_CSPRNG publicEntropy={publicEntropy}");
#endif
    }

#if GODOT_WEB
    private static unsafe bool HasNonZeroByte(byte* buffer, int length)
    {
        for (int i = 0; i < length; i++)
        {
            if (buffer[i] != 0)
                return true;
        }
        return false;
    }
#endif

    private static bool HasNonZeroByte(byte[] buffer)
    {
        for (int i = 0; i < buffer.Length; i++)
        {
            if (buffer[i] != 0)
                return true;
        }
        return false;
    }

#if GODOT_WEB
    private static unsafe bool BuffersEqual(byte* left, byte* right, int length)
    {
        for (int i = 0; i < length; i++)
        {
            if (left[i] != right[i])
                return false;
        }
        return true;
    }
#endif

    // Both calls below return the engine's `Error` — int-width in C++, `: long`
    // in C# because the bindings generator widens every core enum. wasm32 checks
    // the indirect call's signature, so the width has to be the engine's. Only
    // bools are printed: an enum name lookup throws under reflection trimming.
    private void ProbeInterop()
    {
        var arr = new Godot.Collections.Array();
        Error resized = arr.Resize(3);
        Console.WriteLine($"DN2CPP_EXPORT_INTEROP resizeOk={resized == Error.Ok} sized={arr.Count == 3}");
    }

    // A typed collection hands the engine each element class's native name, which
    // GodotSharp reads by reflection; these element classes appear nowhere else,
    // so nothing but that read keeps their metadata. Runs last in _Ready so that a
    // throw still lets the run finish, which then prints this record last.
    private void ProbeTypedCollections()
    {
        var uniforms = new Godot.Collections.Array<RDUniform>();
        _typedArray = GD.VarToStr((Godot.Collections.Array)uniforms) == "Array[RDUniform]([])";
        var samplers = new Godot.Collections.Dictionary<RDTextureFormat, RDSamplerState>();
        _typedDictionary = GD.VarToStr((Godot.Collections.Dictionary)samplers)
            == "Dictionary[RDTextureFormat, RDSamplerState]({})";
    }

    private void PrintTypedCollections() =>
        Console.WriteLine($"DN2CPP_EXPORT_TYPED_COLLECTIONS array={_typedArray} dictionary={_typedDictionary}");

    private async Task ProbeSignalAsync()
    {
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        _signalResumed = true;
        Console.WriteLine("DN2CPP_EXPORT_SIGNAL awaited=True");
    }

    public override void _Process(double delta)
    {
        // A distinct latch, so a broken _Process dispatch shows up as a missing or
        // repeated marker rather than as a hang.
        if (_frames == 0)
            Console.WriteLine($"DN2CPP_EXPORT_PROCESS class={GetClass()} inTree={IsInsideTree()} deltaOk={delta > 0.0}");

        // Churn: 1 MB arrays and finalizable objects, all dropped on the floor.
        if (_frames < GcAllocFrames)
        {
            for (int i = 0; i < GcArraysPerFrame; i++)
            {
                var junk = new byte[1024 * 1024];
                junk[0] = (byte)_frames; // touch it so the allocation can't be elided
            }
            for (int i = 0; i < GcFinalizablesPerFrame; i++)
                _ = new FinalizableProbe();
            _frames++;
            return;
        }

        if (_gcReported)
            return;
        // The awaited continuation resumes on a ProcessFrame the churn above
        // already spent, so holding the quit behind it costs nothing and stops a
        // continuation that never resumes from passing as a race with the quit.
        if (!_signalResumed)
            return;
        _gcReported = true;

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // finalized is THE oracle: a finalizer cannot run without a real collection,
        // which the calloc fallback never performs. A conservative collector may pin
        // a few probes, so the test is count > 0, never an exact count. bounded is
        // supporting evidence only — GC.GetTotalMemory reads small on calloc too.
        bool finalized = FinalizableProbe.FinalizedCount > 0;
        long thrownAwayBytes = (long)GcAllocFrames * GcArraysPerFrame * 1024 * 1024;
        bool bounded = GC.GetTotalMemory(true) < thrownAwayBytes / 4;
        Console.WriteLine($"DN2CPP_EXPORT_GC finalized={finalized} bounded={bounded}");

        // Booleans, never the readings: the values are non-deterministic and the
        // frequency is the host's (1e9 on the POSIX PAL, the QPC rate on Windows).
        bool ticks = System.Environment.TickCount64 >= _tickAtReady;
        bool elapsed = Stopwatch.GetTimestamp() >= _stampAtReady && Stopwatch.Frequency > 0;
        Console.WriteLine($"DN2CPP_EXPORT_CLOCK ticks={ticks} elapsed={elapsed}");

        Console.WriteLine("DN2CPP_EXPORT_DONE");
#if GODOT_WEB
        if (_seedUserFile is not null)
        {
            // IDBFS compares mtimes. The replacement is written frames after the original.
            File.WriteAllText(_seedUserFile + ".tmp", "replacement");
            Console.WriteLine("DN2CPP_EXPORT_USERFS_WAIT " + _seedUserFile);
            PrintTypedCollections();
            return;
        }
#endif
        PrintTypedCollections();
        GetTree().Quit();
    }

    // Witnesses a real collection: finalizers do not run on the calloc fallback, so
    // a non-zero count after Collect + WaitForPendingFinalizers cannot happen there.
    private sealed class FinalizableProbe
    {
        public static int FinalizedCount;

        ~FinalizableProbe() => Interlocked.Increment(ref FinalizedCount);
    }
}
