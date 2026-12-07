#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FileSystemPalSubset;

// Full MEMFS filesystem PAL closure: directory creation/deletion/enumeration,
// file copy/move/replace, attributes/timestamps (path and handle), vectored
// RandomAccess, region locking, symlink resolution/creation, temp directories,
// and user-profile lookup. RunFileSystem prints only host-invariant deterministic
// values so macOS, Linux, Windows, and cross-CoreLib oracles match wasm32 MEMFS;
// RunWasmSelfCheck exercises MEMFS-specific invariants directly on the wasm binary.
internal static class Program
{
    [DllImport("__Internal", EntryPoint = "dn2cpp_wasm_watch_directory")]
    private static extern void WatchDirectory(string path);

    [DllImport("__Internal", EntryPoint = "dn2cpp_wasm_take_directory_changes")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool TakeDirectoryChanges();

    [DllImport("__Internal", EntryPoint = "rename")]
    private static extern int HostRename(string source, string destination);

    private static string Rel(string root, string fullPath)
    {
        return Path.GetRelativePath(root, fullPath).Replace('\\', '/');
    }

    private static string JoinSorted(IEnumerable<string> paths, string root)
    {
        var list = new List<string>();
        foreach (string p in paths)
        {
            list.Add(Rel(root, p));
        }
        list.Sort(StringComparer.Ordinal);
        return string.Join(",", list);
    }

    private static void ClearReadOnlyIfPresent(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }
        FileAttributes attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
    }

    internal static void RunFileSystem()
    {
        Console.WriteLine("== filesystem PAL ==");
        DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("dn2cpp-fspal-");
        string root = tempRoot.FullName;
        string metaFile = Path.Combine(root, "meta.dat");
        try
        {
            Console.WriteLine($"tempRootExists={tempRoot.Exists}");

            // Directory.CreateDirectory (nested, idempotent, DirectoryInfo).
            string nested = Path.Combine(root, "sub", "deep");
            DirectoryInfo deepInfo = Directory.CreateDirectory(nested);
            DirectoryInfo deepAgain = Directory.CreateDirectory(nested);
            Console.WriteLine($"createDir=exists:{deepInfo.Exists},name:{deepInfo.Name},idempotent:{deepAgain.Exists}");

            // File.WriteAllBytes (byte[] + ReadOnlySpan<byte>), ReadAllBytes, WriteAllText, ReadAllText.
            string fileA = Path.Combine(root, "a.txt");
            string fileB = Path.Combine(root, "sub", "b.txt");
            string fileC = Path.Combine(nested, "c.bin");
            string fileD = Path.Combine(nested, "d.bin");
            File.WriteAllText(fileA, "hello-a");
            File.WriteAllText(fileB, "hello-b");
            File.WriteAllBytes(fileC, new byte[] { 1, 2, 3, 4 });
            byte[] spanSrc = new byte[] { 10, 20, 30, 40 };
            File.WriteAllBytes(fileD, spanSrc.AsSpan(1, 2));
            byte[] readC = File.ReadAllBytes(fileC);
            byte[] readD = File.ReadAllBytes(fileD);
            Console.WriteLine($"files=a:{File.ReadAllText(fileA)},b:{File.ReadAllText(fileB)},c:{readC.Length}:{readC[0]}-{readC[3]},d:{readD.Length}:{readD[0]}-{readD[1]}");

            // Directory enumeration APIs.
            string topFiles = JoinSorted(Directory.EnumerateFiles(root), root);
            string txtFiles = JoinSorted(Directory.EnumerateFiles(root, "*.txt", SearchOption.AllDirectories), root);
            string allFiles = JoinSorted(Directory.GetFiles(root, "*", SearchOption.AllDirectories), root);
            string allDirs = JoinSorted(Directory.GetDirectories(root, "*", SearchOption.AllDirectories), root);
            var fsiEntries = new List<string>();
            foreach (FileSystemInfo info in new DirectoryInfo(root).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
            {
                string tag = (info.Attributes & FileAttributes.Directory) != 0 ? "/" : "";
                fsiEntries.Add(Rel(root, info.FullName) + tag);
            }
            fsiEntries.Sort(StringComparer.Ordinal);
            Console.WriteLine($"enumTop={topFiles}");
            Console.WriteLine($"enumTxt={txtFiles}");
            Console.WriteLine($"getFiles={allFiles}");
            Console.WriteLine($"getDirs={allDirs}");
            Console.WriteLine($"enumFsi={string.Join(",", fsiEntries)}");

            // File.Copy (new, overwrite, clash IOException, self-copy IOException without truncation).
            string copyDst = Path.Combine(root, "copied.txt");
            File.Copy(fileA, copyDst);
            bool copyCreated = File.Exists(copyDst) && File.ReadAllText(copyDst) == "hello-a";
            File.WriteAllText(fileA, "hello-a2");
            File.Copy(fileA, copyDst, overwrite: true);
            bool copyOverwritten = File.ReadAllText(copyDst) == "hello-a2";
            string copyClash = "noexc";
            try
            {
                File.Copy(fileA, copyDst, overwrite: false);
            }
            catch (IOException)
            {
                copyClash = "IOException";
            }
            string copySelf = "noexc";
            try
            {
                File.Copy(fileA, fileA, overwrite: true);
            }
            catch (IOException)
            {
                copySelf = "IOException";
            }
            bool copySelfPreserved = File.ReadAllText(fileA) == "hello-a2";
            Console.WriteLine($"copy=created:{copyCreated},overwritten:{copyOverwritten},clash:{copyClash},self:{copySelf},selfPreserved:{copySelfPreserved}");

            // File.Move and Directory.Move.
            string movedFile = Path.Combine(root, "moved.txt");
            File.Move(copyDst, movedFile);
            bool fileMoved = !File.Exists(copyDst) && File.Exists(movedFile) && File.ReadAllText(movedFile) == "hello-a2";
            string moveDirSrc = Path.Combine(root, "dir-src");
            string moveDirDst = Path.Combine(root, "dir-dst");
            Directory.CreateDirectory(moveDirSrc);
            File.WriteAllText(Path.Combine(moveDirSrc, "inside.txt"), "moved-dir");
            Directory.Move(moveDirSrc, moveDirDst);
            bool dirMoved = !Directory.Exists(moveDirSrc)
                && Directory.Exists(moveDirDst)
                && File.ReadAllText(Path.Combine(moveDirDst, "inside.txt")) == "moved-dir";
            Console.WriteLine($"move=file:{fileMoved},dir:{dirMoved}");

            // File.Replace (source, destination, backup).
            string replSrc = Path.Combine(root, "repl-src.txt");
            string replDst = Path.Combine(root, "repl-dst.txt");
            string replBak = Path.Combine(root, "repl-bak.txt");
            File.WriteAllText(replSrc, "NEW");
            File.WriteAllText(replDst, "OLD");
            File.Replace(replSrc, replDst, replBak);
            Console.WriteLine($"replace=dst:{File.ReadAllText(replDst)},bak:{File.ReadAllText(replBak)},srcGone:{!File.Exists(replSrc)}");

            // FileInfo and File.GetAttributes / SetAttributes (path and SafeFileHandle).
            File.WriteAllBytes(metaFile, new byte[] { 1, 2, 3, 4, 5, 6, 7 });
            FileInfo fi = new FileInfo(metaFile);
            long lenBefore = fi.Length;
            File.WriteAllBytes(metaFile, new byte[] { 1, 2, 3 });
            long lenStale = fi.Length;
            fi.Refresh();
            long lenFresh = fi.Length;
            Console.WriteLine($"fileInfo=exists:{fi.Exists},before:{lenBefore},stale:{lenStale},fresh:{lenFresh}");

            File.SetAttributes(metaFile, File.GetAttributes(metaFile) | FileAttributes.ReadOnly);
            bool roSet = (File.GetAttributes(metaFile) & FileAttributes.ReadOnly) != 0;
            File.SetAttributes(metaFile, File.GetAttributes(metaFile) & ~FileAttributes.ReadOnly);
            bool roCleared = (File.GetAttributes(metaFile) & FileAttributes.ReadOnly) == 0;

            bool handleRoSet;
            bool handleRoCleared;
            using (SafeFileHandle fh = File.OpenHandle(metaFile, FileMode.Open, FileAccess.ReadWrite))
            {
                File.SetAttributes(fh, File.GetAttributes(fh) | FileAttributes.ReadOnly);
                handleRoSet = (File.GetAttributes(fh) & FileAttributes.ReadOnly) != 0;
                File.SetAttributes(fh, File.GetAttributes(fh) & ~FileAttributes.ReadOnly);
                handleRoCleared = (File.GetAttributes(fh) & FileAttributes.ReadOnly) == 0;
            }
            Console.WriteLine($"attrs=ro:{roSet},cleared:{roCleared},handleRo:{handleRoSet},handleCleared:{handleRoCleared}");

            // Timestamps (path and SafeFileHandle).
            DateTime mtimePath = new DateTime(2024, 6, 15, 12, 34, 56, DateTimeKind.Utc);
            DateTime atimePath = new DateTime(2024, 6, 14, 10, 20, 30, DateTimeKind.Utc);
            DateTime ctimeTarget = new DateTime(2024, 6, 13, 8, 9, 10, DateTimeKind.Utc);
            DateTime mtimeHandle = new DateTime(2024, 6, 16, 1, 2, 3, DateTimeKind.Utc);

            File.SetLastWriteTimeUtc(metaFile, mtimePath);
            bool mtimePathOk = File.GetLastWriteTimeUtc(metaFile) == mtimePath;
            File.SetLastAccessTimeUtc(metaFile, atimePath);
            File.SetCreationTimeUtc(metaFile, ctimeTarget);

            bool mtimeHandleOk;
            using (SafeFileHandle fh = File.OpenHandle(metaFile, FileMode.Open, FileAccess.ReadWrite))
            {
                File.SetLastWriteTimeUtc(fh, mtimeHandle);
                mtimeHandleOk = File.GetLastWriteTimeUtc(fh) == mtimeHandle;
                File.SetCreationTimeUtc(fh, ctimeTarget);
            }
            Console.WriteLine($"times=pathMtime:{mtimePathOk},handleMtime:{mtimeHandleOk}");

            // RandomAccess scatter/gather.
            string vecPath = Path.Combine(root, "vectored.bin");
            using (SafeFileHandle fh = File.OpenHandle(vecPath, FileMode.Create, FileAccess.ReadWrite))
            {
                ReadOnlyMemory<byte>[] writeSegs = new ReadOnlyMemory<byte>[]
                {
                    new byte[] { 11, 22, 33 },
                    new byte[] { 44, 55 },
                    new byte[] { 66, 77, 88, 99 },
                };
                RandomAccess.Write(fh, writeSegs, 0);

                byte[] s0 = new byte[2];
                byte[] s1 = new byte[4];
                byte[] s2 = new byte[3];
                Memory<byte>[] readSegs = new Memory<byte>[] { s0, s1, s2 };
                long readTotal = RandomAccess.Read(fh, readSegs, 0);
                Console.WriteLine($"vectored={readTotal}:{s0[0]},{s0[1]}|{s1[0]},{s1[3]}|{s2[0]},{s2[2]}");
            }

            // File.ResolveLinkTarget on a regular file returns null on every platform.
            FileSystemInfo? regularResolved = File.ResolveLinkTarget(fileA, returnFinalTarget: true);
            Console.WriteLine($"resolveRegularNull={regularResolved is null}");

            // File.CreateSymbolicLink under a missing parent directory statically reaches SymLink.
            string badLink = Path.Combine(root, "missing-parent", "link.txt");
            string badLinkResult = "noexc";
            try
            {
                File.CreateSymbolicLink(badLink, fileA);
            }
            catch (IOException)
            {
                badLinkResult = "IOException";
            }
            Console.WriteLine($"badSymlink={badLinkResult}");

            // Environment.GetFolderPath(UserProfile): statically reaches Access, GetPwUidR,
            // and macOS SearchPath without depending on host $HOME existence.
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Console.WriteLine($"userProfileNonNull={userProfile is not null}");

            // Directory.Delete (non-empty failure, recursive delete, empty delete).
            string pruneDir = Path.Combine(root, "prune");
            Directory.CreateDirectory(pruneDir);
            File.WriteAllText(Path.Combine(pruneDir, "child.txt"), "x");
            string deleteNonEmpty = "noexc";
            try
            {
                Directory.Delete(pruneDir, recursive: false);
            }
            catch (IOException)
            {
                deleteNonEmpty = "IOException";
            }
            Directory.Delete(pruneDir, recursive: true);

            string emptyDir = Path.Combine(root, "empty-dir");
            Directory.CreateDirectory(emptyDir);
            Directory.Delete(emptyDir);
            Console.WriteLine($"deleteDirs=nonEmpty:{deleteNonEmpty},pruned:{!Directory.Exists(pruneDir)},empty:{!Directory.Exists(emptyDir)}");
        }
        finally
        {
            ClearReadOnlyIfPresent(metaFile);
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        Console.WriteLine($"tempRootCleaned={!Directory.Exists(root)}");
        Console.WriteLine("filesystem PAL end");
    }

    internal static void RunWasmSelfCheck()
    {
        Console.WriteLine("== wasm filesystem self-check ==");
        DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("dn2cpp-wasmfs-");
        string root = tempRoot.FullName;
        string roFile = Path.Combine(root, "readonly.txt");
        try
        {
            // Symlinks: file, symlink-alias self-copy, non-ASCII target, directory, delete.
            string targetFile = Path.Combine(root, "target.txt");
            string fileLink = Path.Combine(root, "file-link.txt");
            File.WriteAllText(targetFile, "symlink-payload");
            File.CreateSymbolicLink(fileLink, "target.txt");

            FileInfo fileLinkInfo = new FileInfo(fileLink);
            FileSystemInfo? resolvedFile = File.ResolveLinkTarget(fileLink, returnFinalTarget: true);
            Console.WriteLine($"fileLinkTarget={fileLinkInfo.LinkTarget ?? "(null)"}");
            Console.WriteLine($"fileResolved={resolvedFile?.Name ?? "(null)"}");
            Console.WriteLine($"fileContent={File.ReadAllText(fileLink)}");

            string symlinkSelfCopy = "noexc";
            try
            {
                File.Copy(targetFile, fileLink, overwrite: true);
            }
            catch (IOException)
            {
                symlinkSelfCopy = "IOException";
            }
            bool symlinkSelfPreserved = File.ReadAllText(targetFile) == "symlink-payload";
            Console.WriteLine($"symlinkSelfCopy={symlinkSelfCopy},preserved:{symlinkSelfPreserved}");

            string catFile = Path.Combine(root, "\u732B");
            string catLink = Path.Combine(root, "cat-link");
            File.WriteAllText(catFile, "meow");
            File.CreateSymbolicLink(catLink, "\u732B");
            FileInfo catLinkInfo = new FileInfo(catLink);
            FileSystemInfo? catResolved = File.ResolveLinkTarget(catLink, returnFinalTarget: true);
            Console.WriteLine($"nonAsciiSymlink=len:{catLinkInfo.Length},targetOk:{catLinkInfo.LinkTarget == "\u732B"},resolvedOk:{catResolved is not null && catResolved.Name == "\u732B"},content:{File.ReadAllText(catLink)}");

            string targetDir = Path.Combine(root, "target-dir");
            string dirLink = Path.Combine(root, "dir-link");
            Directory.CreateDirectory(targetDir);
            File.WriteAllText(Path.Combine(targetDir, "nested.txt"), "dir-symlink-payload");
            Directory.CreateSymbolicLink(dirLink, "target-dir");

            DirectoryInfo dirLinkInfo = new DirectoryInfo(dirLink);
            FileSystemInfo? resolvedDir = Directory.ResolveLinkTarget(dirLink, returnFinalTarget: true);
            Console.WriteLine($"dirLinkTarget={dirLinkInfo.LinkTarget ?? "(null)"}");
            Console.WriteLine($"dirResolved={resolvedDir?.Name ?? "(null)"}");
            Directory.CreateDirectory(Path.Combine(targetDir, ".staging"));
            try
            {
                Directory.Move(targetDir, Path.Combine(dirLink, ".staging", "moved"));
                Console.WriteLine("moveIntoOwnTree=UNREACHABLE");
            }
            catch (IOException)
            {
            }
            Console.WriteLine($"dirContent={File.ReadAllText(Path.Combine(dirLink, "nested.txt"))}");

            File.Delete(fileLink);
            File.Delete(catLink);
            Directory.Delete(dirLink);
            Console.WriteLine($"targetsSurvive={File.Exists(targetFile) && File.Exists(catFile) && Directory.Exists(targetDir)}");

            // ReadOnly write denial on MEMFS.
            File.WriteAllText(roFile, "locked");
            File.SetAttributes(roFile, File.GetAttributes(roFile) | FileAttributes.ReadOnly);
            string roWrite = "noexc";
            try
            {
                using var fs = new FileStream(roFile, FileMode.Open, FileAccess.Write);
            }
            catch (UnauthorizedAccessException)
            {
                roWrite = "UnauthorizedAccessException";
            }
            File.SetAttributes(roFile, File.GetAttributes(roFile) & ~FileAttributes.ReadOnly);
            Console.WriteLine($"readOnlyWrite={roWrite}");

            // UserProfile and logical drives on MEMFS.
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Console.WriteLine($"userProfile=nonEmpty:{userProfile.Length > 0},rooted:{Path.IsPathRooted(userProfile)},exists:{Directory.Exists(userProfile)}");
            string[] drives = Directory.GetLogicalDrives();
            Console.WriteLine($"logicalDrives={string.Join(",", drives)}");

            // Pre-1970 sub-second timestamp round-trip and preservation across File.Copy.
            DateTime pre1970 = new DateTime(1969, 12, 31, 23, 59, 59, 500, DateTimeKind.Utc);
            string preSrc = Path.Combine(root, "pre1970-src.txt");
            string preDst = Path.Combine(root, "pre1970-dst.txt");
            File.WriteAllText(preSrc, "pre");
            File.SetLastWriteTimeUtc(preSrc, pre1970);
            bool preSrcOk = File.GetLastWriteTimeUtc(preSrc) == pre1970;
            File.Copy(preSrc, preDst);
            bool preDstOk = File.GetLastWriteTimeUtc(preDst) == pre1970;
            Console.WriteLine($"pre1970=src:{preSrcOk},copied:{preDstOk}");

            // Handle-based FUTimens after renaming a -> b and creating a replacement a.
            string origA = Path.Combine(root, "ts-a.txt");
            string movedB = Path.Combine(root, "ts-b.txt");
            DateTime tOrig = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            DateTime tRepl = new DateTime(2024, 2, 2, 0, 0, 0, DateTimeKind.Utc);
            DateTime tUpdated = new DateTime(2024, 3, 3, 0, 0, 0, DateTimeKind.Utc);
            File.WriteAllText(origA, "orig");
            File.SetLastWriteTimeUtc(origA, tOrig);
            using (SafeFileHandle fh = File.OpenHandle(origA, FileMode.Open, FileAccess.ReadWrite))
            {
                File.Move(origA, movedB);
                File.WriteAllText(origA, "replacement");
                File.SetLastWriteTimeUtc(origA, tRepl);
                File.SetLastWriteTimeUtc(fh, tUpdated);
            }
            bool movedUpdated = File.GetLastWriteTimeUtc(movedB) == tUpdated;
            bool replacementUntouched = File.GetLastWriteTimeUtc(origA) == tRepl;
            Console.WriteLine($"renameHandleTime=movedUpdated:{movedUpdated},replacementUntouched:{replacementUntouched}");

            // Handle-based FUTimens on an unlinked open handle uses the inode overlay.
            string unlinkedFile = Path.Combine(root, "ts-unlinked.txt");
            DateTime tUnlinked = new DateTime(2024, 4, 4, 0, 0, 0, DateTimeKind.Utc);
            File.WriteAllText(unlinkedFile, "ephemeral");
            bool unlinkedTimeOk;
            using (SafeFileHandle fh = File.OpenHandle(unlinkedFile, FileMode.Open, FileAccess.ReadWrite))
            {
                File.Delete(unlinkedFile);
                File.SetLastWriteTimeUtc(fh, tUnlinked);
                unlinkedTimeOk = File.GetLastWriteTimeUtc(fh) == tUnlinked;
            }
            Console.WriteLine($"unlinkedHandleTime={unlinkedTimeOk}");

            // Renamed open directory still enumerates its original entries.
            string openDir = Path.Combine(root, "open-dir");
            string movedDir = Path.Combine(root, "moved-dir");
            Directory.CreateDirectory(openDir);
            File.WriteAllText(Path.Combine(openDir, "original.txt"), "inside");
            var enumerated = new List<string>();
            using (IEnumerator<string> dirEnum = Directory.EnumerateFiles(openDir).GetEnumerator())
            {
                Directory.Move(openDir, movedDir);
                Directory.CreateDirectory(openDir);
                while (dirEnum.MoveNext())
                {
                    enumerated.Add(Path.GetFileName(dirEnum.Current));
                }
            }
            enumerated.Sort(StringComparer.Ordinal);
            Console.WriteLine($"renamedOpenDir={string.Join(",", enumerated)}");

            // Overlong 256-byte leaf component is rejected instead of truncated on enumeration.
            string overlongDir = Path.Combine(root, new string('x', 256));
            string overlongResult = "noexc";
            try
            {
                Directory.CreateDirectory(overlongDir);
            }
            catch (IOException)
            {
                overlongResult = "IOException";
            }
            Console.WriteLine($"overlongName={overlongResult}");

            // FileStream.Lock / Unlock (PNSE on macOS CoreLib; succeeds on Linux CoreLib).
            string lockFile = Path.Combine(root, "lock.bin");
            File.WriteAllBytes(lockFile, new byte[] { 1, 2, 3, 4 });
            try
            {
                using (var fs = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite))
                {
#pragma warning disable CA1416
                    fs.Lock(0, 4);
                    fs.Unlock(0, 4);
#pragma warning restore CA1416
                }
                Console.WriteLine("lock=ok");
            }
            catch (PlatformNotSupportedException)
            {
                Console.WriteLine("lock=PlatformNotSupportedException");
            }
        }
        finally
        {
            ClearReadOnlyIfPresent(roFile);
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        Console.WriteLine($"cleaned={!Directory.Exists(root)}");
        Console.WriteLine("wasm filesystem self-check end");
        CheckWatchedFiles();
    }

    private static void CheckWatchedFiles()
    {
        string root = Directory.CreateTempSubdirectory("dn2cpp-watch-").FullName;
        try
        {
            string originalDir = Path.Combine(root, "saves");
            string movedDir = Path.Combine(root, "archive");
            Directory.CreateDirectory(originalDir);
            string original = Path.Combine(originalDir, "entry");
            string moved = Path.Combine(movedDir, "entry");
            WatchDirectory(root);
            File.Open(original, FileMode.OpenOrCreate, FileAccess.Read).Dispose();
            bool created = TakeDirectoryChanges();
            File.Open(original, FileMode.OpenOrCreate, FileAccess.Read).Dispose();
            bool existingRead = TakeDirectoryChanges();
            File.Open(original, FileMode.Append, FileAccess.Write).Dispose();
            bool existingAppend = TakeDirectoryChanges();
            Console.WriteLine($"watchedOpen=created:{created},existingRead:{existingRead},existingAppend:{existingAppend}");

            DateTime before = DateTime.UnixEpoch.AddDays(1);
            File.WriteAllText(original, "data");
            File.SetLastWriteTimeUtc(original, before);
            using (var stream = File.Open(original, FileMode.Open, FileAccess.Write))
            {
                // An embedder can rename the parent without going through System.IO.
                if (HostRename(originalDir, movedDir) != 0)
                    throw new IOException("host rename failed");
                Directory.CreateDirectory(originalDir);
                File.WriteAllText(original, "discard");
                File.Delete(original);
                File.WriteAllText(original, "keep");
                File.SetLastWriteTimeUtc(original, before);
                TakeDirectoryChanges();
                stream.SetLength(0);
            }
            bool changed = TakeDirectoryChanges();
            bool movedUpdated = File.ReadAllBytes(moved).Length == 0 && File.GetLastWriteTimeUtc(moved) > before;
            bool replacementIntact = File.ReadAllText(original) == "keep" && File.GetLastWriteTimeUtc(original) == before;
            Console.WriteLine($"watchedTruncate=changed:{changed},moved:{movedUpdated},replacement:{replacementIntact}");
        }
        finally
        {
            WatchDirectory("");
            Directory.Delete(root, recursive: true);
        }
    }
}
