# dn2cpp

<p align="center">
  <img src="images/dn2cpp-logo.png" alt="dn2cpp logo" width="512">
</p>

> [!WARNING]
> **Pre-1.0.** dn2cpp is actively developed and not yet a stability promise for shipping
> products. APIs, CLI flags, generated C++, and the runtime ABI can change between commits
> without deprecation, and a handful of IL/BCL corners stay fenced (see
> [Permanent non-goals](#permanent-non-goals)).

**dn2cpp is an ahead-of-time compiler from .NET IL to C++, plus the C++ runtime it
targets.** Its core is pure .NET and knows nothing about any game engine: it compiles IL
assemblies into native binaries — the same job NativeAOT does, reached through C++. Godot
is an output, not a premise.

What goes in is real .NET IL — the actual `System.Private.CoreLib`, `System.Linq`, and
source-generated `System.Text.Json` — and what comes out runs: broad ECMA-335 IL coverage,
IL2CPP-style explicit vtables and canonically shared generics (on by default), real OS
threads, Boehm-GC-backed finalizers and true `WeakReference`, and reflection at IL2CPP
parity. The transpiler **self-hosts**: a natively built `dn2cpp` re-transpiles its own IL
byte-identically, proving determinism at real-application scale.

dn2cpp follows Unity IL2CPP's architecture: explicit vtables instead of C++ `virtual`,
canonically shared generic bodies, and a minimal runtime with BCL semantics supplied as
transpiled IL. It aims to bring that capability to Godot and .NET at large, with full
respect for IL2CPP's achievement.

[fork]: https://github.com/takuma-komatsu/godot-dn2cpp

## What you get

One pure-.NET core, multiple ways to ship it:

- **Console** — a standalone native executable from any managed executable assembly (with a
  valid entry point).
- **Godot .NET (mono-module drop-in)** — the primary Godot lane (`--dotnet-module`) for
  stock `Godot.NET.Sdk` games. The built library lands where a NativeAOT export would,
  leaving C# source, scenes, and native desktop/mobile engine runtimes unmodified (Web uses
  fork-built templates); the [forked editor][fork] drives this in one click (no
  GDExtension). Use matching **4.7.2-stable** or **4.8-stable** GodotSharp and
  engine builds.
- **GDExtension** — a separate lane (`--gdextension`) emitting a shared library for a stock
  Godot build with no .NET support. C# targets dn2cpp's generated `GodotSharpShim` and
  registers classes in ClassDB.
- **Hot update (HybridCLR-style)** — build-time-baked patch images (BPI) executed by a
  bytecode interpreter with no runtime code generation, working where JIT is prohibited
  (iOS, consoles).

Targets: **Windows, macOS, Linux, iOS (simulator), Android (NDK), and WASM (Emscripten)**
over one PAL (`runtime/core/platform/`) and one CMake build backend. macOS is the Tier-1
host; Windows and Linux run the full suite green as well, including both Linux Godot lanes
against a real engine. `./gates/run-all-gates.sh` guards the tree by diffing native output
against real .NET.

## Quick start

### Prerequisites

- .NET SDK **net11.0** (`dotnet --list-sdks` lists `11.0.x`)
- `clang++` (C++17), or MSVC `cl.exe` on Windows
- `cmake` ≥ **3.20** and `ninja`
- Godot **4.7** on `PATH` (or `GODOT=/path/to/godot`) — only for Godot gates
- `extension_api.json` at the repo root (`godot --headless --dump-extension-api`) — only
  for GDExtension and Godot gates

These apply to **building from this repository**. The distributable [forked editor][fork]
bundles its own pinned CMake, Ninja, Node.js, and Emscripten SDK, though compiling C#
source to IL still requires an installed .NET SDK, Web exports on macOS/Linux need host
Python, and Android exports require a separately installed Android SDK (with Build Tools),
NDK, and JDK (see [`docs/EDITOR-GUIDE.ja.md`](docs/EDITOR-GUIDE.ja.md) for per-host
prerequisites). Fork editor-export gates expect those build tools to be unpacked
beforehand: run `gates/setup-buildtools.sh` before `gates/setup-godot-fork.sh` packages a
bundle.

### Build and run

> [!NOTE]
> `dn2cpp` (dotnet tool) and `Dn2Cpp.Build` (MSBuild package) are verified locally
> (`dist/nuget-smoke-test.sh`) but not yet published on nuget.org. Until they are, run from
> a clone or use the [forked editor][fork]'s releases for one-click `--dotnet-module` Godot
> exports.

From a clone, build and run a console app end to end:

```bash
git clone https://github.com/takuma-komatsu/dn2cpp.git
cd dn2cpp
dotnet build src/Dn2Cpp.Cli -c Release

dotnet run --project src/Dn2Cpp.Cli -- MyApp.dll --auto-ref -o out
cmake -S runtime -B out/build -G Ninja \
      -DDN2CPP_APP_DIR="$PWD/out" -DDN2CPP_APP_NAME=MyApp
cmake --build out/build
./out/build/MyApp
```

AOT compilation requires the target runtime's **.NET 11** implementation
`System.Private.CoreLib.dll`. On the managed CLI, `--auto-ref` selects the running
framework's CoreLib and resolves shared-framework references beside it. To target another
runtime or run the standalone native CLI, pass
`-r "/path/to/target-runtime/System.Private.CoreLib.dll"` with `--auto-ref` (explicit `-r`
wins). Once published, the same flow without a clone will be `dotnet tool install -g dn2cpp`,
`dn2cpp MyApp.dll -o out --auto-ref`, and `cmake -S "$(dn2cpp --print-runtime-dir)"` — or a
single `dotnet publish` via `src/Dn2Cpp.Build/`.

### Console smoke test

```bash
./gates/build-and-run-sample.sh           # console: C# -> IL -> C++ -> native -> diff
godot --headless --dump-extension-api     # only needed for GDExtension / Godot gates
```

This builds `samples/dotnet/HelloWorld/`, transpiles it against the tree-shaken real
CoreLib, links the native binary, and diffs stdout against `dotnet` running the built
assembly byte-for-byte. Run the wider suite with `./gates/run-all-gates.sh` (`SKIP_GODOT=1`
skips engine gates; `JOBS=N` caps parallelism; a skip is never a pass — see
[`AGENTS.md`](AGENTS.md)).

### Windows MinGW self-host (opt-in)

From Windows x64 Git Bash, with the normal build prerequisites and a MinGW-w64
**GCC 15.2.0 UCRT** installation:

```bash
./gates/selfhost-emit.sh --mingw-root /c/path/to/mingw64
```

Pass the directory containing `bin/gcc.exe` and `bin/g++.exe`, not `bin` itself.
The Release harness builds the full CLI and native ILDiet and checks that they
reproduce the managed CLI's C++ byte-for-byte. Its output and caches are isolated
under `artifacts/selfhost-mingw-*/`; keep that toolchain's `bin` on `PATH` when
running the resulting executables separately. The default Windows self-host,
pre-merge, and distribution remain on MSVC. This opt-in does not cover Godot
exports or distribution builds.

## Backends & platforms

### Console

- **Output.** Emits `generated.{h,cpp}` (split across translation units for parallel native
  builds) linked with `runtime/core/` into a native executable.
- **Invoke.** `dotnet run --project src/Dn2Cpp.Cli -- <input.dll> --auto-ref -o <outdir>`
  (add `-r <ref.dll>` for extra assemblies).
- **Default GC.** Classic stop-the-world (overrides under [Runtime services](#runtime-services)).

### Godot .NET (mono-module drop-in)

The primary lane for existing Godot C# games. **No GDExtension is involved**: native
desktop and mobile exports run on stock engine runtimes with an untouched C# interop ABI,
while **Web** requires fork-built Web templates (the fork adapts the Web mono loader to
open `libdn2cpp.wasm` without changing the C# interop ABI; upstream Web templates cannot
load it).

- **How it works.** The built shared library drops into Godot's `modules/mono`
  `try_load_native_aot_library` path. Real `GodotSharp.dll` transpiles as BCL IL and calls
  the engine via `calli` through `godotsharp_*` function pointers (no `extension_api.json`
  intrinsics). Existing `res://*.cs` scene attachments stay intact through the managed
  script bridge.
- **Invoke.**

  ```bash
  dotnet run --project src/Dn2Cpp.Cli -- "input.dll" --dotnet-module \
    -r "/path/to/target/System.Private.CoreLib.dll" \
    -r "/path/to/GodotSharp/Api/Release/GodotSharp.dll" --auto-ref -o "outdir"
  ```

  Runtime backend: `runtime/dotnetmodule/`, CMake `DN2CPP_DOTNET_MODULE`.
- **ABI matching (read before shipping).** The backend selects the supported ABI from
  the referenced GodotSharp assembly. Use export templates built from the same ABI,
  never a mix of versions. The engine passes a positional callback table:
  `NativeFuncs.Initialize` rejects a size mismatch, but there is no per-entry
  handshake for same-size reordering. Repository setup and pre-merge default to
  `4.7.2-stable`. Fork packaging checks the upstream commit and all three ABI
  fingerprints for the selected line: 4.7.2 (stable) or 4.8.0 (Experimental).
  See the [release profiles](docs/RELEASE.md#decide-before-you-start).
  See the [re-pin procedure](docs/EDITOR-EXPORT-DESIGN.md#7-re-pin-procedure-when-moving-the-drop-infork-base).
- **Editor integration.** The [forked Godot editor][fork] adds
  `dotnet/export_backend = dn2cpp` in `GodotTools` and `build_assemblies.py`
  ([`docs/EDITOR-EXPORT-DESIGN.md`](docs/EDITOR-EXPORT-DESIGN.md)). Releases ship
  **macOS**, **Linux (`x86_64`)**, and **Windows (`x86_64`)** editors plus **Web** (release
  and debug) and **macOS `arm64`** export templates (upstream macOS templates are
  universal-only and dn2cpp does not cross-compile macOS; Windows uses official matching
  Godot .NET templates; Linux exports must select the bundled
  `templates/linux_template.x86_64` as the custom release template and clear **Export With
  Debug** — only a release template is bundled, and leaving defaults fails). Clear
  quarantine (`xattr -dr com.apple.quarantine`) before running the ad-hoc-signed macOS
  `.app`. Windows exports from the unsigned Windows editor need the Visual Studio C++
  workload (auto-located); Web uses the bundled Emscripten SDK (plus host Python on
  macOS/Linux), Android requires a separately installed Android SDK (with Build Tools), NDK,
  and JDK, and exporting C# still requires an installed .NET SDK (per-host prerequisites in
  [`docs/EDITOR-GUIDE.ja.md`](docs/EDITOR-GUIDE.ja.md)).
- **Default GC.** Incremental Boehm on native exports (`dotnet/dn2cpp/incremental_gc`);
  Web always forces stop-the-world (see [Runtime services](#runtime-services)).
- **Verified.** Virtuals, input, `[Export]`, `[Signal]`, `ToSignal`, GDScript → C# statics
  (including user base classes), `RefCounted` lifetimes, main-thread `Task` async interop
  via frame run-queue pump, and headless fork exports to macOS `.app`, iOS simulator
  xcframework, stock Android mono APK, and browser WASM; Godot's unmodified
  `squash_the_creeps` demo also runs through this lane (verified as a macOS `.app`).
- **Carve-outs.** Editor F5 play-in-editor (export-run only; TOOLS builds use hostfxr),
  editor hot-reload `Callable`/delegate serialization, `Delegate.Method` on runtime or
  interpreter delegates without recorded identity (returns null), `async void` signal
  handlers, managed file/line in `GD.PushError`, and `Variant` → `GodotObject[]`.

### GDExtension

A distinct lane for a **stock Godot engine with no .NET support** (separate from the forked
editor). C# targets dn2cpp's generated `src/GodotSharpShim/` and registers types in ClassDB
as GDExtension classes rather than C# scripts.

- **Fixed library names.** Emits `libdn2cpp.dylib` (macOS), `libdn2cpp.so` (Linux), or
  `dn2cpp.dll` (Windows); `DN2CPP_APP_NAME` names only the CMake target. Copy
  `samples/godot/godot-project/dn2cpp.gdextension` to the Godot project root and place the
  built shared library in `res://bin/` (matching its `[libraries]` entries, or update those
  paths). Because both the library name and `entry_symbol` are fixed, a project loads at
  most one dn2cpp GDExtension. (Windows `dn2cpp.dll` shares a name with the managed CLI
  assembly; they never share a directory.)
- **Invoke.**

  ```bash
  dotnet run --project src/Dn2Cpp.Cli -- "input.dll" --gdextension \
    -r "/path/to/shim/GodotSharp.dll" -r "/path/to/target/System.Private.CoreLib.dll" \
    --godot-api "extension_api.json" -o "outdir"
  cmake -S runtime -B outdir/build -G Ninja \
    -DDN2CPP_APP_DIR="$PWD/outdir" -DDN2CPP_APP_NAME=MyExt \
    -DDN2CPP_GODOT=ON -DDN2CPP_GDEXTENSION=ON
  cmake --build outdir/build
  ```

  Pass the **same** `extension_api.json` to `--godot-api` that generated
  `src/GodotSharpShim/`. Run `dn2cpp --generate-bindings extension_api.json` to regenerate
  the shim (`GodotShims.g.cs`); the backend builds its engine-call map from `--godot-api`
  at transpile time. Widen marshalling shapes in `src/Dn2Cpp.Godot/GodotApi.cs` rather than
  hand-listing bindings.
- **Capabilities & GC.** Standard `Godot.NET.Sdk`-style C# (`Node2D`, `GD.Print`, `_Ready`,
  `[Export]`, `[Signal]`, `[Tool]`) compiles unmodified against the shim. `Godot.Node`
  subclasses are scene-placeable with generated trampolines for every codec-modeled `_*`
  virtual. On public, non-generic, top-level classes in the primary input assembly (outside
  the `Godot` namespace), distinctly named, non-callback public methods with an IL body and
  supported signatures are callable from GDScript (static on any such class, or instance on
  registered Godot subclasses), and `[Export]` instance properties of supported types with
  both a public getter and a public setter on registered Godot subclasses are registered
  for the editor and GDScript. Builtin value types, enums/bitfields, RIDs, packed arrays,
  `Variant`, engine-backed `Godot.Collections.Array`/`Dictionary` and typed arrays,
  `Callable` (incl. delegate-backed), `Signal`, varargs, and statics cross the boundary.
  Strong/weak resurrection keeps C#-created, ClassDB-registered `RefCounted` instances
  alive across engine hand-off (cap overflow falls back to plain detach with a one-shot
  `stderr` warning). Defaults to incremental Boehm GC.

### Hot update — Baked Patch Image (BPI)

A HybridCLR-style AOT + interpreter hybrid with **no runtime code generation** (usable on
iOS and consoles):

- **How it works.** `--emit-patch` compiles a patch assembly into a **BPI** (compact
  register bytecode by default; `--patch-stackcode` for stack encoding). A
  `--hotupdate-base` binary loads BPIs via `runtime/core/dn2cpp_interp.cpp`, allowing patch
  subclasses to override AOT virtuals (dynamic vtables, N2M trampolines, patch `Node`
  instances). Normal builds without `--hotupdate-base` emit byte-identical C++, and
  `dn2cpp_interp.cpp` stays unlinked in the final binary unless reachable code references
  hot-update APIs (such as `HotUpdate.LoadDirectory`).
- **Invoke & deploy.**
  - Base: `dn2cpp "input.dll" -r "/path/to/System.Private.CoreLib.dll" --hotupdate-base [--link-xml "patch.xml"] [--hotupdate-refs "roots.txt"]`
  - Patch: `dn2cpp --emit-patch <patch.dll> --base-abi <base-abi.json> [--patch-version N]`
  - Load with `Dn2Cpp.Runtime.HotUpdate.LoadDirectory("<dir>")` in `(patchVersion, filename)`
    order. `baseImageAbiHash` ([`docs/BPI-FORMAT.md`](docs/BPI-FORMAT.md)) detects ABI drift
    and logs/skips stale BPIs. Old BPI/manifest versions are not migrated.
- **In-memory IL (opt in).** Build the base with `--auto-ref --runtime-il` to
  include the AOT converter and ABI contract. This increases the base image
  size. If the native CLI lacks a sibling `Dn2Cpp.Transpiler.dll`, supply the
  matching assembly with `-r` at build time. Pass trusted PE bytes to
  `Dn2Cpp.Runtime.HotUpdate.RunIL(bytes)` or select a library's static,
  parameterless void method with `HotUpdate.RunIL(bytes, "Example.Entry::Run")`.
  Add ``--retain-il 'App::Example.Box`1'`` or `--retain-il App::Example.Api::Echo`
  to allow runtime specialization of those definitions. Each selector implies
  `--runtime-il`. See [the conversion boundary](docs/BPI-FORMAT.md#in-memory-conversion).
- **Reflection.Emit (opt in).** The same `--runtime-il` base runs `DynamicMethod`
  and the types that `AssemblyBuilder.DefineDynamicAssembly` and `TypeBuilder`
  define. The image converts the emitted IL in the process, and the interpreter
  executes it. The types and members that a library looks up at run time must be
  in the image: preserve them with `--link-xml` or `[Preserve]`, and list closed
  generics in `--hotupdate-refs`. `RuntimeFeature.IsDynamicCodeSupported` stays
  `false`, so a library that tests it keeps its ahead-of-time path. See
  [what emitted code can use](docs/ARCHITECTURE.md#reflectionemit).
- **Patch imports.** Both modes use the base's normal stripping and reflection
  settings. Preserve the constructors, methods and fields that a patch imports
  with `--link-xml` or `[Preserve]`, including virtual and interface declarations
  and delegate targets. Use `--hotupdate-refs` for closed generic types and
  methods. A `--reflection-root` keeps tables on an emitted type and does not
  supply missing code. Retaining open IL also requires preserving its imports.
  See the [sample roots](samples/dotnet/HotUpdateCoreLibBase/patch.xml).
- **Limits.** File patches require generic instantiations in the base image.
  Patch generic types/methods and value-type `Synchronized` methods fail at bake time.
  Exception filters run before unwinding the current patch frame. A callee's
  `finally` handlers run before the caller's filters.

### Cross-platform

Platform divergence sits behind the **Platform Abstraction Layer**
(`runtime/core/platform/`: `posix/`, `wasm/`, `windows/`, plus portable-C++17 `reference/`)
and a single CMake backend (`runtime/CMakeLists.txt`, Ninja). See
[`docs/PORTING.md`](docs/PORTING.md) for the seam contract and porting checklist.

| Platform | Console | Mono-module drop-in | GDExtension | Notes |
|----|:-:|:-:|:-:|----|
| **Windows** | ✅ | ✅ | ✅ | Win32 I/O, real MSVC `cl.exe` (`clang-cl` not pursued) |
| **macOS** (Tier-1) | ✅ | ✅ E2E | ✅ | Full Boehm GC |
| **Linux** | ✅ | ✅ | ✅ | POSIX PAL + OpenSSL `CryptoNative_Evp*` digest PAL; full suite green incl. real-engine Godot lanes |
| **iOS simulator** | ✅ | ✅ E2E | ✅ E2E | Full Boehm GC; `GD.Print` routes to the platform logger |
| **iOS device** | ⏳ | ⏳ | ⏳ | Provisioning required; device build path verified headlessly |
| **Android** (NDK) | ✅ build | ✅ device | ✅ `.so` build | `arm64-v8a`, API 24; drop-in verified on Pixel 7a incl. forked-editor export onto stock mono template |
| **WASM** (Emscripten) | ✅ | ✅ browser | — | Full Boehm GC (Binaryen SpillPointers + `dn2cpp_roots`), MEMFS, single-threaded; Godot C# runs in browser |

## For C# developers

**Target framework & CoreLib.** Because dn2cpp reads IL, your SDK controls the C# language
version. Projects can target an earlier framework (e.g., `samples/godot-dotnet/` targets
`net8.0` via `Godot.NET.Sdk`) and transpile against the required **.NET 11**
`System.Private.CoreLib`. Only C# 15 `union` types and `closed` classes require targeting
`net11.0` directly; redefining public CoreLib types in an older-framework project is
refused (compiler-generated `[Microsoft.CodeAnalysis.Embedded]` internal attributes in
`System.Runtime.CompilerServices` are the sole exception).

**What works out of the box.** Real CoreLib collections and strings, LINQ, source-generated
`System.Text.Json`, `Regex` (both engines), `System.IO.Compression`, HTTPS/HTTP/2
`HttpClient` and `Grpc.Net.Client`, file I/O, `decimal`, culture-aware numeric formatting,
`async`/`await` state machines, OS threads and synchronization primitives, Boehm GC with
finalizers and true `WeakReference`, and IL2CPP-parity reflection. Existing `Godot.NET.Sdk`
projects need no source changes on `--dotnet-module`.

**Settled boundaries & Web.** Unsupported shapes always fail loudly — there is no JIT,
string comparison is ordinal only, native desktop/mobile targets are 64-bit only (WASM
targets `wasm32`), and file I/O is sync-over-async (see
[Permanent non-goals](#permanent-non-goals) for the full list). **On the Web**, WASM builds
omit pthread support (`Thread`/`Task.Run`/`Timer` throw), have no socket HTTP transport,
and force stop-the-world GC; default storage is temporary MEMFS, while Godot Web exports
sync `System.IO` writes under `OS.GetUserDataDir()` or
`ProjectSettings.GlobalizePath("user://")` asynchronously to IndexedDB when browser storage
is available (otherwise files under `user://` disappear when the page session ends).

### Code stripping & preservation

Before model construction, dn2cpp runs the bundled **ILDiet** pre-stripper to remove
unreachable app/library IL into `<output-dir>/ildiet/` (selected atomically via
`ildiet-result.xml`; framework assemblies and support shims stay intact).
Toolchain and editor bundles ship natively compiled ILDiet, so transpiling
existing IL needs no .NET runtime. Control ILDiet with `--ildiet-output <dir>`,
`--no-ildiet`, `--ildiet-skip-assembly <name>` (exact simple name; adds no transpiler
roots), or repeatable `--ildiet-arg <arg>` (e.g. `--ildiet-arg --work-budget --ildiet-arg 100000`).
Work-budget exhaustion falls back to copying the full load set with a diagnostic.

`--stripping-level` selects managed reachability and the default reflection member-table
trimming (override with `--reflection-trim-level <none|conservative|aggressive>`; last
explicit override wins). Even `none` cannot restore stripped bodies.

| Level | Managed code retention | Default reflection table trim |
|-------|------------------------|-------------------------------|
| **High** (default) | Member-level reachability | Aggressive |
| **Medium** | Same member-level reachability as High | Conservative |
| **Low** | Roots declared primary input types; retains members of statically used non-framework types (incl. GodotSharp) | None |

**Aggressive** trimming keeps member tables only for recognized member lookups,
enumerations, attribute reads, explicit preservation, or runtime needs, and also trims
unrooted constructor tables and unreferenced interface definitions from
`GetInterfaces`/`GetInterface` (compiled casts, interface calls, and variance are
unaffected). **Conservative** also keeps the tables of application types, referenced
types, and types named by type identity queries, for lookups whose receiver is known
only at run time. At any level, a kept table lists only the rows the image retains,
so, as with IL2CPP, methods outside the application that nothing reaches can be absent.
Querying trimmed tables throws `PlatformNotSupportedException` rather than
returning empty, except when backend-retained field rows (such as Godot's `NativeName`)
prove an exact, case-sensitive `Type.GetField` match.

Preserve reflection targets with **`[Preserve]`** or Unity-format **`link.xml`** (honored
by both ILDiet and C++ emission):

- **`[Preserve]`** — apply `[Dn2Cpp.Scripting.Preserve]` (from `Dn2Cpp.Runtime.dll`) to an
  assembly, type, constructor, method, property, field, event, or delegate — or declare a
  custom attribute whose simple name (or base) is `PreserveAttribute` to avoid a
  dependency. On a type, it retains the type and its parameterless constructor; mark
  parameterized constructors explicitly or in `link.xml`. Bundles carry a `net8.0` build
  of `Dn2Cpp.Runtime.dll` usable from `net8.0` and later:

  ```xml
  <!-- From a repo checkout -->
  <ItemGroup>
    <ProjectReference Include="../dn2cpp/src/Dn2Cpp.Runtime/Dn2Cpp.Runtime.csproj" />
  </ItemGroup>
  <!-- Or from a toolchain / editor bundle -->
  <ItemGroup>
    <Reference Include="Dn2Cpp.Runtime">
      <HintPath>path/to/Dn2Cpp/bin/Dn2Cpp.Runtime.dll</HintPath>
      <Private>false</Private>
    </Reference>
  </ItemGroup>
  ```

- **`link.xml`** — pass `--link-xml <file>` or `--project-root <dir>` (recursively finds
  `link.xml`, skipping `bin`, `obj`, `.godot`, `.git`; passed automatically by
  `Dn2Cpp.Build` and the forked editor). Rules guarded by `feature="com"`, `feature="sre"`,
  or `feature="remoting"` apply only when the matching `--link-feature <name>` is passed
  (editor enables `com` on Windows).
- **`--reflection-root <type>`** keeps member metadata (not bodies) for a non-generic type,
  open generic definition, or constructed CLR type name (e.g.
  ``--reflection-root 'Example.Box`1[System.Int32], Game'``).
- **Godot scanning & engine wrappers** — under `--dotnet-module`, `--project-root` scans
  `project.godot`, scenes, resources, autoloads, UIDs, and static GDScript
  `load`/`preload`/`extends`/global-class/path literals to root referenced C# scripts
  (unreadable/compressed assets fall back to retaining affected scripts; dynamic paths need
  explicit rules). Unused engine wrappers redirect to the nearest retained ancestor
  (`GodotObject`/`RefCounted` always stay); pass `--godot-class-root Godot.TypeName` to
  keep a concrete wrapper, and `--trim-godot-classes` on CLI (default in editor exports).
  Statically allocated `Godot.Collections.Array<T>` and `Dictionary<TKey, TValue>` retain
  their engine-class arguments' `NativeName` field and initializer automatically; preserve
  element classes explicitly when constructed only at runtime.
- **Godot presets & diagnostics** — in the forked editor, export presets expose
  `dotnet/dn2cpp/stripping_level`, `reflection_trim_level`, `extra_transpile_args`, and
  `extra_ildiet_args`, with Godot class trimming and shared generics enabled by default.
  Unrecognized reflection sites are recorded in `<output-dir>/reflection-unrecognized.tsv`
  and emit stderr warnings with `fix:` guidance (`--verbose` also prints framework and
  backend-covered sites to stderr). Missing bodies at runtime throw a catchable
  `PlatformNotSupportedException` naming the member, assembly, and remedy.

See [`docs/ARCHITECTURE.md#1-pipeline`](docs/ARCHITECTURE.md#1-pipeline),
[`src/ILDiet/README.md`](src/ILDiet/README.md),
[`docs/REFLECTION-DISPATCH-DESIGN.md`](docs/REFLECTION-DISPATCH-DESIGN.md), and
[`docs/EDITOR-EXPORT-DESIGN.md#3-export-ux-in-the-fork`](docs/EDITOR-EXPORT-DESIGN.md#3-export-ux-in-the-fork).

### Inline C++ method bodies

`[Dn2Cpp.Runtime.InlineCpp(body)]` substitutes raw C++ for a method's IL in native builds
while CoreCLR runs the C# body (matched by full name, so `Dn2Cpp.Runtime` is optional):

```csharp
using System;
using Dn2Cpp.Runtime;

[InlineCppPreamble("#include <cmath>")]
static unsafe class Native
{
    [InlineCpp("""
        float s = 0;
        for (int32_t i = 0; i < $n; i++) s += $xs[i] * $xs[i];
        return std::sqrt(s);
        """)]
    public static float Norm(float* xs, int n)
    {
        float s = 0;
        for (int i = 0; i < n; i++) s += xs[i] * xs[i];
        return MathF.Sqrt(s);
    }
}
```

- **Eligibility & signatures.** Static, non-generic methods outside generic types with a C#
  body (not `.cctor`, nor combined with `[ForceInlining]`, `[HotPath]`,
  `[UnmanagedCallersOnly]`, `Synchronized`, or `[Obfuscate]`). Parameters and returns allow
  primitives (`bool`/`char` included), enums, pointers, function pointers, structs composed
  only of those, and `ref`/`in`/`out` of them — no reference types, strings, arrays, ref
  structs, or ref returns.
- **Placeholders & preambles.** `$name` expands at C++ width (`byte` → `uint8_t`, `char` →
  `char16_t`, struct fields `f_<field>`, function pointers as `void*`, `$$` → `$`; raw text
  substitution; `dn2cpp_` reserved). `[InlineCppPreamble(code)]` on assembly/type/method
  emits file-scope C++ once into `generated_inlinecpp.cpp` after `generated.h`.
- **Runtime & linking.** Bodies are never inlined, must not throw C++ exceptions across the
  boundary, work via direct calls/delegates/function pointers/reflection, fail
  `[HotPath(NoAlloc = true)]`, and cannot be baked into hot-update patches (patches may
  call base-image `[InlineCpp]` methods). Pass native link args via
  `DN2CPP_APP_LINK_LIBS`/`DN2CPP_APP_LINK_FLAGS` or editor
  `dotnet/dn2cpp/extra_link_libs`/`extra_link_flags`. Misuse fails transpilation with an
  `error:` naming the method.

## Feature coverage

### Language & IL

Broad ECMA-335 IL coverage (excluding `jmp` and `arglist`, which throw
`NotSupportedException`):

- **Types & dispatch** — classes, inheritance, `.cctor` first-use semantics, structs, enums,
  `record` classes, value tuples, IL2CPP-style explicit vtables (no C++ `virtual`),
  interface dispatch maps, and static abstract interface members via `constrained.`
  (including generic static abstract methods and default interface implementations).
- **Memory & values** — bounds-checked 1D and `T[,]` arrays, `SZArrayEnumerable<T>` for
  `T[]` interface views, box/unbox, `is`/`as`, `ref`/`out`/`in`, checked arithmetic,
  `cpblk`/`initblk`, `typeof`/`ldtoken`, and `TypedReference`
  (`mkrefany`/`refanytype`/`refanyval`; `gates/build-and-run-unsafe-general.sh`).
- **UTF-16 strings & EH** — `System.String` UTF-16 internally (UTF-8 only at console,
  Godot, and P/Invoke boundaries); structural EH reconstruction into C++ `try`/`catch`
  covering multiple catches, `finally`, `fault`, `catch ... when` filters, and nested EH.
- **Delegates, lambdas & generics** — `ldftn`/`ldvirtftn`, closures, multicast `+=`/`-=`,
  `calli`/`delegate*<...>`, and canonically shared generics by default (see
  [Optimization](#optimization)). Retained protected name-binding delegate constructors
  initialize in place, throwing `PlatformNotSupportedException` rather than rebinding a
  multicast list or a delegate previously copied into one.
- **Runtime-async methods** (`MethodImplAttributes.Async`) — lowered to resumable native
  functions behind the unchanged signature on the same native tasks as state-machine
  `async`. Refused with `NotSupportedException`: suspension inside a `catch`, `finally`,
  `fault`, or `filter` handler; an address or method pointer left on the evaluation stack
  across a suspension; non-literal or invalid `ConfigureAwaitOptions` (unknown bits, or
  `SuppressThrowing` on a result-bearing await), or a configured task awaitable not
  immediately following its `ConfigureAwait` call; a suspending value-type instance
  method unless it opens by storing a copy of its whole receiver in a local and never uses
  the receiver again; awaiting a custom awaiter; `Synchronized` or
  `[HotPath(NoAlias = true)]`; a return type other than `Task`, `Task<T>`, `ValueTask`, or
  `ValueTask<T>`; and obfuscating or hot-update patching such a method. Separately (not
  rejected), byref and byref-like arguments and locals are not preserved across a
  suspension and read as default after resumption
  ([`docs/ARCHITECTURE.md#runtime-async-bodies`](docs/ARCHITECTURE.md#runtime-async-bodies),
  `gates/build-and-run-async-combinators.sh`).
- **`MethodImplOptions` & multi-assembly** — `Synchronized` (RAII monitor guard),
  `AggressiveInlining`, `NoInlining`, whole-program tree-shaking, and `-r` cross-assembly
  resolution.

### BCL over the real CoreLib

The real `System.Private.CoreLib.dll` loads whole and tree-shakes to reachable IL
(`Console`/`Math`/`String` prefer targeted intrinsics):

| Area | Coverage |
|---|---|
| Collections & strings | Real CoreLib `List<T>`, `Dictionary<K,V>`, `HashSet<T>`, `StringBuilder`, interpolated strings, `Comparer<T>`/`EqualityComparer<T>.Default`; plus `System.Collections` `SortedDictionary` and `SortedSet` |
| LINQ | Real `System.Linq.dll` transpiled as-is (size-optimized default; `--fast-linq` for speed-optimized) |
| JSON | Real `System.Text.Json` source-gen path (`[JsonSerializable]` + `JsonSerializerContext`) |
| Iterators & async | Real state machines, cooperative scheduler, `Task.Yield`/`WhenAll`, `ConfiguredValueTaskAwaitable`, `async IAsyncEnumerable<T>`, `AsyncLocal<T>` with `ExecutionContext` flow |
| `decimal` | Intrinsic 96-bit base-10 value type (arithmetic rounds half to even, parse/format, LINQ `Sum`/`Average`, boxed virtuals) |
| Culture & formatting | Culture-aware numeric/currency/percent/exponent formatting and parsing, shortest-round-trip floats; host locale PAL + frozen numeric profiles (no ICU) |
| Regex | Real `System.Text.RegularExpressions.dll` — backtracking interpreter and `NonBacktracking` symbolic DFA |
| Compression | Deflate, GZip, ZLib, Brotli, Zstandard (`ZstandardDictionary`), `ZipArchive`/`ZipFile`, async ZIP. Opening a WinZip AES entry with a password or writing one throws `PlatformNotSupportedException`; opening it without a password follows .NET's validation (e.g. `InvalidDataException` in read mode); `DeflateEncoder`/`GZipEncoder`/`ZLibEncoder` `Reset` fails to link |
| HTTP / HTTPS | Native `HttpClient` over vendored libcurl + Mbed TLS + embedded Mozilla CA bundle (always verified), HTTP/2, and real `Grpc.Net.Client` (unary and streaming RPCs) |
| File I/O | Real `System.IO.File`/`FileStream` and directory enumeration over `SystemNative_*` PAL |
| Low-level interop | `Unsafe.*` (incl. `Unbox<T>`), `NativeMemory`, `Marshal` heap/struct/string and delegate function-pointer APIs, `MemoryMarshal`, custom `MemoryManager<T>` |

**`decimal` formatting.** The default format and `G`/`R` without precision preserve the
stored scale. Supported custom patterns and the standard `C`, `E`, `F`, `G`, `N`, `P`, and
`R` formats (in either case) use the exact decimal digits and round midpoints away from
zero. The runtime caps `E`/`e` precision at
[`DN2CPP_MAX_REAL_PRECISION`](runtime/core/dn2cpp_core.h). Other standard specifiers
throw `FormatException`.

**Managed native-implementation substitution.** Marking a static method with
`[Dn2Cpp.Runtime.NativeImplementation(module, entryPoint)]` replaces matching bodyless
`[DllImport]` calls with direct managed calls at transpile time. Zlib, Brotli, and
Zstandard (including dictionary training) run in pure C# by default; pass
`--no-default-ref DnZlib`, `--no-default-ref DnBrotli`, and/or `--no-default-ref DnZstd`
(repeatable, one per shim) to link the corresponding vendored native codec(s) instead.

### Real third-party libraries

Not shims or ports: each gate restores the NuGet package and SHA-256-pins the restored
assembly, transpiles its shipped IL and source-generated code against real CoreLib with
zero gaps and zero cuts, and checks native output against `dotnet` (console gates typically
diff stdout, empty stderr, and exit code; MagicOnion's HTTP/2 gate expects its GC log on
native stderr, and GDTask compares combined engine-output markers). Drivers use each
library's documented AOT path (e.g. `AllowDynamicGenericConverters = false` for RE:Dox).

| Library | Exercised surface | Gate |
|---|---|---|
| Lua-CSharp | Lua bytecode VM, stdlibs, closures, metamethods, coroutines, async callbacks, source-gen `LuaObject` | `gates/build-and-run-luacsharp.sh` |
| MagicOnion.Client | Source-gen NativeAOT proxy over mock `CallInvoker` and real `GrpcChannel`/HTTP/2 (`YetAnotherHttpHandler`; HTTP/2 fixture carries the generated unary frame in a header with an empty request body while exercising response unmarshalling, trailers, and `UnaryResult` await) | `gates/build-and-run-magiconion-client.sh`, `gates/build-and-run-magiconion-yetanotherhttphandler.sh` |
| MasterMemory | Source-gen MessagePack tables, unique/composite indexes, exact/range/closest queries | `gates/build-and-run-mastermemory.sh` |
| MemoryPack | Source-gen formatters, records, unions, version-tolerant/explicit layouts, `IBufferWriter`/`ReadOnlySequence` | `gates/build-and-run-memorypack.sh` |
| MessagePack-CSharp | Source-gen indexed/map objects, unions, `DefaultAot` custom factories, `MessagePack.LZ4` compression | `gates/build-and-run-messagepack.sh` |
| MessagePipe | Keyed, buffered, async pub/sub, request/response, and filter pipelines via `Microsoft.Extensions.DependencyInjection` | `gates/build-and-run-messagepipe.sh` |
| ZLinq | Zero-allocation struct enumerator chains, aggregations, sorting, set ops, grouping, joins | `gates/build-and-run-zlinq.sh` |
| ZString | `Utf16ValueStringBuilder`/`Utf8ValueStringBuilder`, `Format`/`Concat`/`Join`, custom formats | `gates/build-and-run-zstring.sh` |
| R3 | Subjects, operators (`Where`/`Select`/`Scan`), `ReactiveProperty`, `Timer`, Channels async enumeration | `gates/build-and-run-r3.sh` |
| RE:Dox | JSON/JSON5 DOM, UTF-8/stream parsing, DOX conversion, reflection-based AOT object binding | `gates/build-and-run-redox.sh` |
| UniTask | Tier-2 custom async task combinators, scheduler, and cancellation transpiled as real IL | `gates/build-and-run-unitask.sh` |
| GDTask | Same tier-2 custom async task lane running inside the real Godot engine | `gates/build-and-run-gdtask.sh` |

### Runtime services

- **Boehm-Demers-Weiser GC.** Vendored from Unity Technologies' thread-aware fork
  (`third_party/bdwgc/`); threaded builds allocate small objects from per-thread free
  lists, and `ArrayPool<T>.Shared` is size-bucketed. Console defaults to
  classic stop-the-world, native Godot lanes default to incremental collection for bounded
  frame pauses, and **Web always forces stop-the-world** (overriding environment variables
  and startup arguments). On native builds, `DN2CPP_GC_INCREMENTAL=0|1` (and
  `-- --dn2cpp-gc-incremental=0|1` on Godot `.NET`-module exports; CLI arg > env > exported
  default) selects the collection mode, `DN2CPP_GC_TIME_LIMIT_MS` tunes incremental pause
  budgets, and `DN2CPP_GC_STATS` enables reporting. Pass `-DDN2CPP_USE_GC=OFF` to CMake (or
  `DN2CPP_NO_GC=1` to gate scripts) for a `calloc` fallback; `-DDN2CPP_GC_BACKEND=upstream`
  builds dev-only upstream bdwgc (`third_party/bdwgc-upstream/`). Boehm is non-generational and non-moving:
  `GC.MaxGeneration == 0`, validated `GC.Collect` requests run a whole-heap collection,
  `GC.AllocateArray<T>` allocates on the same non-moving heap regardless of `pinned`,
  `GCSettings` reports fixed compatibility values (`false`/`Batch`/`Default`: writing the
  current value is a no-op, another valid setting throws `PlatformNotSupportedException`,
  and invalid enum values retain CoreLib's `ArgumentOutOfRangeException` validation), and
  full-GC notifications are unavailable (`InvalidOperationException` /
  `GCNotificationStatus.NotApplicable`). `GC.GetTotalPauseDuration()` reports cumulative
  completed pauses (throws `PlatformNotSupportedException` on nonthreaded incremental;
  zero under no-GC).
- **Finalizers, weak references & handles.** `Finalize` overrides register before the
  constructor runs (`GC.SuppressFinalize`/`ReRegisterForFinalize` supported); finalizers
  drain on a dedicated thread by default on native console builds, and drain manually (via
  `GC.WaitForPendingFinalizers()` or per-frame hooks for main-thread affinity or
  single-threaded execution) on both Godot backends and WASM. `WeakReference`/
  `WeakReference<T>` use Boehm disappearing/long links with .NET resurrection; `GCHandle`
  supports all `GCHandleType` values.
- **OS threads & synchronization.** `Thread`, `Task.Run`, `ThreadPool`, and selected
  `Parallel.For`, `Parallel.ForEach` (over arrays and `List<T>` with reference,
  `int`/`uint`, 32-bit-backed enum, `long`/`ulong`, `float`, or `double` elements), and
  `Parallel.Invoke` overloads over `std::thread` and a native worker pool; `Interlocked`
  (`__atomic_*`), recursive `Monitor`/`lock`/`Wait`/`Pulse`, `SemaphoreSlim`,
  events/countdown, `ReaderWriterLockSlim`, `BlockingCollection<T>`, `Timer`,
  `ThreadLocal<T>`/`[ThreadStatic]`, and `volatile`/`MemoryBarrier`.
  `Thread.Priority` defaults to `Normal`, retains its value across `Start`, and throws
  `ThreadStateException` after the thread stops. MSVC builds also request the
  corresponding Windows scheduling priority when a thread handle is available.
- **Reflection (Unity-IL2CPP parity).** Member metadata, `MethodInfo.Invoke`,
  `FieldInfo`/`PropertyInfo` access, virtual and generic-virtual dispatch, byref copy-back,
  `Delegate.DynamicInvoke`, `GetCustomAttributes`, `Type.GetType`,
  `Activator.CreateInstance`, and `MakeGenericType` over AOT instantiations (plus eligible
  runtime-instantiation templates and opted-in retained IL), with lock-free interned static `Type` handles. CoreCLR-private VM
  descriptor InternalCalls on `Runtime*Handle` and `Signature` throw
  `PlatformNotSupportedException`; use the public `Type`/`MethodInfo`/`FieldInfo` APIs
  instead. See [`docs/REFLECTION-DISPATCH-DESIGN.md`](docs/REFLECTION-DISPATCH-DESIGN.md).
- **P/Invoke & stack traces.** `DllImport` end to end (`string[]` write-back, delegate
  function pointers, non-blittable structs, blittable `[MarshalAs(ByValArray)]`), lazy
  `DllImportResolver` + `--direct-pinvoke`
  ([`docs/PINVOKE-MARSHALLING.md`](docs/PINVOKE-MARSHALLING.md)). Stack traces capture on
  throw via a name-only native symbol table surviving reflection stripping; `--shadow-stack`
  adds emitter-baked frame names surviving `-O2` inlining and WASM, enabling live stack APIs.

### Tooling

- **Self-hosting.** Both `src/Dn2Cpp.Cli.Console/` and the full CLI re-transpile their own
  IL to a byte-identical fixpoint with no .NET runtime (`gates/selfhost-emit.sh`,
  `gates/selfhost-emit-console.sh`).
- **Gap inventory (`--measure`) & parallel transpilation.** `--measure` attempts discovered
  reachable method bodies and logs compile failures as gap rows instead of aborting (a
  failed body can hide downstream dependencies, so reported gaps are a lower bound on
  reachable code rather than coverage of unreached APIs). Transpilation scales adaptively
  up to logical CPU count (`--jobs <n>`, or `--jobs 1` for serial execution).

## Optimization

- **Canonically shared generics (IL2CPP-style).** Reference arguments collapse to `CnRef`
  and sub-8-byte integers/enums to width-preserving placeholders, sharing non-ctor and
  generic-method bodies via per-instantiation RGCTX tables (monomorphic fallback where
  needed; `--no-shared-generics` disables).
- **Reachability tree-shake, reflection trimming & TU splitting.** Unreached methods are
  omitted, `--stripping-level` / `--reflection-trim-level` drop unrooted reflection member
  and constructor tables (throwing `PlatformNotSupportedException` on trimmed queries; see
  [Code stripping & preservation](#code-stripping--preservation)), C++ splits into
  parallel-compiled translation units, and reference-free arrays allocate unscanned by the
  GC.
- **Highway SIMD (`DN2CPP_USE_HIGHWAY`).** Backs portable SIMD vectors.
  Set `-DDN2CPP_USE_HIGHWAY=OFF` to select the
  [scalar backend](docs/ARCHITECTURE.md#portable-vector-lowering).
- **Native inlining.** For eligible methods of at most 128 IL bytes, `MethodImplOptions.AggressiveInlining`
  promotes the body into the shared header with force-inline when available;
  small leaf methods are promoted unmarked, as plain `inline`;
  `[Dn2Cpp.Runtime.ForceInlining]` bypasses the cap (ignored by CoreCLR; conflicts with
  `NoInlining`, `FastMath`, or `Speed`). Methods using `stackalloc` or in direct-call/
  address cycles downgrade to plain `inline`.
- **Constant specialization & `[HotPath]`.** `Dn2Cpp.Runtime.CppIntrinsics.IsKnownConstant(int)`
  exposes Clang/GCC constant proofs inside `[ForceInlining]` methods (`false` on CoreCLR or
  indirect calls). Bare `[HotPath]` specializes generics;
  `[HotPath(OptimizationLevel = HotPathOptimizationLevel.Speed)]` adds `-O3` +
  `DN2CPP_HOT_ARCH` (MSVC `/O2` + ISA flags); `FastMath = true` relaxes FP independently.
- **Bounded transpiler resources.** Monomorphization depth/counts are capped, TUs stream to
  disk, metadata decodes lazily, and `--max-heap-mb` bounds managed heap usage.

### Compile-time method evaluation

Reference [`Dn2Cpp.Runtime`](#code-stripping--preservation) and mark a static method
with `[ConstExpr]` to fold calls with literal arguments. For example, this hash uses
the UTF-16 code units of a name and a fixed seed.

```csharp
using Dn2Cpp.Runtime;

static class ActionIds
{
    [ConstExpr]
    public static uint Hash(string text)
    {
        uint hash = 2166136261u;
        foreach (char c in text)
            hash = unchecked((hash ^ c) * 16777619u);
        return hash;
    }

    public static uint Jump => Hash("jump");
}
```

dn2cpp emits the integer result in `Jump`. A call such as `Hash(input)` with a
runtime argument still runs the method. Choose `[ConstEval]` to require folding.
A runtime argument or taking the method's address then fails transpilation.
CoreCLR runs the C# body in either case. Folding happens after C# compilation,
so a call cannot initialize a C# `const`.

Use non-generic methods on non-generic types with literal string or fixed-width
integer arguments and an integer result. The bounded IL evaluator supports loops,
integer operations, `string.Length` and indexing. It stops at field accesses,
allocations, calls such as `string.GetHashCode()` and operations that would throw.
See the [evaluation rules](docs/ARCHITECTURE.md#compile-time-method-evaluation).

### LINQ variant

`System.Linq` selects size- or speed-optimized operators via `Enumerable.IsSizeOptimized`
(eligible reductions such as `Sum`, `Min`, `Max`, and `Average` use Highway SIMD by
default, falling back to scalar when `-DDN2CPP_USE_HIGHWAY=OFF`). Generated apps default to
**size-optimized** (NativeAOT's default) to avoid instantiating per-shape iterator classes;
pass `--fast-linq` (e.g. `dn2cpp MyApp.dll --auto-ref -o out --fast-linq`, or via Godot
[`dotnet/dn2cpp/extra_transpile_args`](docs/EDITOR-EXPORT-DESIGN.md#3-export-ux-in-the-fork))
for CoreCLR's speed-optimized variant at the cost of image size. The default also runs
`Where(...).Select(...)` (over non-`IList<T>`) and `OfType<T>().Select(...)` through
`Select`'s own iterator instead of fused iterators.

Enumeration yields identical elements, but the default differs from CoreCLR in:
- **Callback counts on partial queries:** e.g. `List<T>.Select(...).Last()` runs the
  selector for every element instead of once.
- **`TryGetNonEnumeratedCount`:** returns `false` over `Select` of an array or `List<T>`.
- **`Contains` over wrapping operators** (`Append`, `Prepend`, `Concat`, `Reverse`,
  `OrderBy`, `Order`, `Distinct`, `DefaultIfEmpty`, `Union`): uses the default comparer
  instead of delegating to the wrapped collection (observable on custom-comparer
  `HashSet<T>`).
- **Concrete iterator types & speed:** array/`List<T>` queries lose dedicated fast paths
  (`Where(...).ToList()` / `Select(...).ToArray()` run several times slower, and the
  `Select` chains above walk an extra iterator).

### MSVC floating-point mode

MSVC builds default to `/fp:strict` to preserve signaling NaNs. Pass `--fp-mode precise`
(or via [`dotnet/dn2cpp/extra_transpile_args`](docs/EDITOR-EXPORT-DESIGN.md#3-export-ux-in-the-fork))
to compile generated app and BCL code with `/fp:precise` for faster numerical loops
(quieting signaling NaNs and relaxing FP environment preservation; `[HotPath(FastMath = true)]`
keeps `/fp:fast`, and other compilers are unchanged). Recorded for CMake; restore with
`--fp-mode strict`.

### Reflection metadata storage

Metadata defaults to **packed records**; pass `--no-metadata-compression` (or turn off
`dotnet/dn2cpp/compress_metadata` in the forked editor) for uncompressed native rows
everywhere. With compression enabled:

- Runtime-owned types (e.g. `System.String`) always use native rows; selecting `packed` for
  one fails transpilation while compression is enabled. Types marked with
  `[Dn2Cpp.Runtime.NoCompressMetadata]` (or derived attributes/classes) and types named by
  a surviving `typeof` in reachable IL also use native rows; other generated types use
  packed records.
- Override individual types with repeatable `--reflection-metadata '<type>=native|packed'`
  using case-sensitive CLR names (`+` nested, `` `N `` arity, `[T1,T2]` closed, optional
  `Assembly::` prefix; validated strictly; `--no-metadata-compression` overrides globally),
  for example:
  ``dn2cpp app.dll --auto-ref --reflection-metadata 'App::App.Box`1[System.Int32]=packed'``.
- Storage never resurrects stripped metadata. Member/parameter/`CustomAttributeData`
  `ToString()` outputs diagnostic text rather than exact CLR signatures (discovery, names,
  and invocation are unaffected). See
  [`docs/ARCHITECTURE.md#reflection-metadata-representation`](docs/ARCHITECTURE.md#reflection-metadata-representation).

## Architecture

The core transpiler and runtime have no dependency on Godot or mono hosting. Hot-update
patch conversion and runtime interpretation live in the core layer behind
`--hotupdate-base` / `--emit-patch` and stay unlinked unless referenced. Targets plug in
through `IEmitBackend` (`src/Dn2Cpp.Transpiler/IEmitBackend.cs`) and `ICallIntrinsics`
(`src/Dn2Cpp.Transpiler/ICallIntrinsics.cs`). The CLI picks `ConsoleBackend` by default,
`GodotBackend` with `--gdextension`, or `DotnetModuleBackend` with `--dotnet-module`;
`--hotupdate-base` composes with any backend, and `--emit-patch` short-circuits to
`PatchConverter`. See [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) for pipeline internals
and extension recipes.

```mermaid
flowchart TB
    A[C# source] -->|Roslyn| B[.NET IL: input.dll]
    B -->|Dn2Cpp.Cli| C{Backend?}
    C -->|default| D[ConsoleBackend]
    C -->|--gdextension| E[GodotBackend]
    C -->|--dotnet-module| F[DotnetModuleBackend]
    C -->|--emit-patch| G[PatchConverter]
    D --> H["generated.h + generated.cpp<br/>+ runtime/core"]
    E --> I["... + runtime/godot<br/>+ ClassDB registration table"]
    F --> J["... + runtime/dotnetmodule<br/>+ godotsharp_game_main_init epilogue"]
    H -->|clang++ / cl| K[Native executable]
    I -->|"shared library"| L[libdn2cpp.dylib / .so / dn2cpp.dll]
    J -->|"shared library"| M["modules/mono drop-in library"]
    G -->|BPI encoder| N[patch.bpi]
    N -.->|"HotUpdate.LoadDirectory<br/>on --hotupdate-base binary"| O[Interpreter dn2cpp_interp.cpp]
    K -.->|"--hotupdate-base composes"| P["+ ABI hash constant<br/>+ base-abi.json sidecar<br/>+ N2M trampolines<br/>+ sigShape rows"]
    L -.->|"--hotupdate-base composes"| P
    M -.->|"--hotupdate-base composes"| P
```

### Repository layout

| Path | Role |
|---|---|
| `src/Dn2Cpp.Transpiler/` | Pure-.NET core: `Compilation`, `MethodCompiler`, `CppEmitter`, `PatchConverter`, `ConsoleBackend` |
| `src/Dn2Cpp.DotnetModule/`, `src/Dn2Cpp.Godot/` | Godot backends: mono-module drop-in (`DotnetModuleBackend`); GDExtension (`GodotBackend`, `GodotCallIntrinsics`, `BindingGenerator`) |
| `src/Dn2Cpp.Cli/`, `src/Dn2Cpp.Cli.Console/` | Composition root (`dn2cpp`) and Godot-free self-host trimmed CLI |
| `src/Dn2Cpp.Runtime/` | Always-referenced support (`SZArrayEnumerable<T>`, `HotUpdate`, `[NativeImplementation]`, `[Preserve]`, `[InlineCpp]`, `[HotPath]`) |
| `src/Dn2Cpp.Build/` | Targets-only MSBuild package (`dotnet publish` → native binary) |
| `src/ILDiet/` | Standalone IL pre-stripper rewriting the managed load set before model construction |
| `src/GodotSharpShim/` | GDExtension reference-assembly shim generated from `extension_api.json` |
| `runtime/core/` | Object model, strings, arrays, EH, GC integration, `intrinsics/`, `platform/` PAL (`posix/`, `wasm/`, `windows/`, `reference/`), optional Highway SIMD (`dn2cpp_vectors*.h`), `dn2cpp_interp.cpp` |
| `runtime/dotnetmodule/`, `runtime/godot/` | `modules/mono` drop-in glue; table-driven GDExtension bridge |
| `runtime/CMakeLists.txt` | Sole native build backend (Ninja) |
| `internal/DnZlib/`, `internal/DnBrotli/`, `internal/DnZstd/`, `internal/DnHttp/` | Managed-swap libraries shipped beside the CLI as conditional default references (injected when their trigger BCL assembly loads; `-r` overrides, `--no-default-ref <Name>` declines) |
| `third_party/` | Vendored native libraries (`bdwgc/`, `bdwgc-upstream/`, `zlib/`, `brotli/`, `zstd/`, `highway/`, `curl/`, `mbedtls/`, `nghttp2/`, `cacert/`, `gdextension_interface.h`) |
| `samples/dotnet/`, `samples/godot/`, `samples/godot-dotnet/`, `samples/native/` | Themed .NET buckets, GDExtension/hot-update/drop-in Godot samples, and native P/Invoke test library |
| `gates/` | Regression suite (`build-and-run-*.sh`), `run-all-gates.sh`, `pre-merge.sh`, `_common.sh` |
| `docs/` | `ARCHITECTURE.md`, `BPI-FORMAT.md`, `EDITOR-EXPORT-DESIGN.md`, `PORTING.md`, `PINVOKE-MARSHALLING.md`, `REFLECTION-DISPATCH-DESIGN.md`, `RELEASE.md` / `RELEASE.ja.md`, `EDITOR-GUIDE.ja.md`, `STATUS.md` |

### Design principles

- **Explicit vtables + C-style functions.** No C++ `virtual`; object-header vtables keep GC
  and reflection layouts predictable.
- **SSA-style evaluation stack.** Single-assignment temporaries spill to per-depth variables
  at basic-block boundaries.
- **Deterministic emission.** Identical inputs produce byte-identical output regardless of
  host environment, making the self-host fixpoint checkable.
- **Minimal runtime, real CoreLib.** BCL semantics come from real CoreLib IL; intrinsics
  target hot paths and runtime bridges rather than re-implementing the BCL.
- **UTF-16 internally, fail loud at limits.** UTF-8 conversion stays at I/O/FFI boundaries,
  and unsupported shapes always fail with a diagnostic or catchable exception naming the
  remedy.

## Non-goals & known issues

### Permanent non-goals

Settled boundaries shared with the IL2CPP family or imposed by AOT compilation. Each states
*why* so it does not resurface as a ticket.

- **Native code generation at run time, `dynamic`/DLR, and expression-tree `Compile()`.**
  No JIT exists to emit into (the BPI interpreter executes converted bytecode with no
  native codegen). `System.Reflection.Emit` is interpreted in a `--runtime-il` build and
  throws in every other one. Neither it nor an already compiled PE through `RunIL`
  provides the DLR or a compiler.
- **Unrestricted `MakeGenericType`/`MakeGenericMethod` over missing AOT instantiations.** For a
  recognized `MakeGenericType` with statically known, constraint-satisfying arguments,
  dn2cpp first reuses an existing instantiation, next uses an eligible
  runtime-instantiation template when it can serve the requested members, and falls back to
  emitting a closed static instantiation (a recognized `MakeGenericMethod` with known,
  constraint-satisfying arguments instantiates that closed method row and emits its body
  when invoked or bound); unknown arguments can request template identity without retaining
  executable members. Missing instantiations normally throw
  `PlatformNotSupportedException`. An explicit `--retain-il` permits the BPI
  interpreter to supply a supported closed type or method after AOT and template
  lookup. Unselected definitions and unsupported signatures remain unavailable.
  Open compositions retain metadata only. With shared generics enabled, the
  runtime-template carve-in is an ordinary concrete, top-level class (not a value type,
  delegate, intrinsic, or adopted async type) whose placeholder-bearing generic chain
  carries no non-literal static fields, type initializers, type-parameter fields, or
  type-parameter-bearing direct interfaces, projects any type-parameter-bearing generic
  base through distinct bare type parameters, and whose selected signatures and bodies
  depend only on type-handle identity for `T` (such as `typeof(T)`, `o is T`, or
  `new T[n]`, without `T` values in signatures or generic method instantiations over `T`;
  `gates/build-and-run-reflect-types.sh`, `ReflectRuntimeInstantiationSubset`).
- **`__arglist`, varargs, and `HasThis` function-pointer signatures.** Outside the AOT
  calling convention.
- **`res://` / `user://` translation inside `System.IO` (Godot).** Use
  `ProjectSettings.GlobalizePath(...)` or `OS.GetUserDataDir()`. Exported `res://` lives in
  the PCK where OS file APIs cannot reach it, so transparent translation would pass in the
  editor and break in exports.
- **COM interop, `BStr`, `SafeArray`, `ByValTStr`, non-blittable `ByValArray`, and 32-bit
  Windows P/Invoke.** COM/OLE is non-portable, and native desktop/mobile targets are 64-bit
  only (WASM targets `wasm32`). Blittable `ByValArray` and `FunctionPtr` callbacks
  (including from foreign threads) work; unsupported `[MarshalAs]` fails at transpile time
  naming the struct field, parameter, or return position.
  On all targets, `Type.GetTypeFromCLSID` follows .NET without COM interop.
  It returns `null` when `throwOnError` is false or omitted and throws
  `PlatformNotSupportedException` when it is true.
- **Named/historical time zones, per-culture date formatting, and localized culture/zone
  names.** Faithful data requires ICU + TZif across cultures × UI languages; culture-aware
  numeric formatting instead uses frozen per-target tables (see
  [`CONTRIBUTING.md`](CONTRIBUTING.md)).
- **Culture-sensitive string comparison and collation.** Ordinal only;
  `RegexOptions.Compiled` degrades to the interpreter (same results, NativeAOT posture).
- **`Utf8JsonReader` over multi-segment `ReadOnlySequence<byte>`.** `Deserialize(string)`
  and `Deserialize(byte[])` stay on the single-segment path.
- **Struct equality for unrepresentable fields.** Default `ValueType.Equals`
  uses the translated instance fields, including loaded explicit layouts.
  `[MarshalAs(ByValArray)]` loses managed-array identity in the inline native
  representation, so default structural equality cannot use that field. A
  hot-update patch cannot add newly synthesized bodies to a previously built
  base image. As in .NET, the built-in equality and hash of an inline array
  throw `NotSupportedException`.
- **Canonical-shared static-virtual dispatch (generic math).** Without RGCTX static-virtual
  slots, bodies resolving `TSelf` static virtuals monomorphize per instantiation;
  unresolvable cases fail at transpile time.
- **Resuming post-`await` continuations after a spawned thread exits.** Nothing pumps a
  dead thread's cooperative queue, and migrating owner-only queues/clocks would break
  deterministic single-threaded async.
- **True asynchronous file I/O (IOCP).** `FileOptions.Asynchronous` is masked off,
  `FileStream.IsAsync` is `false`, and base `ReadAsync`/`WriteAsync` run sync-over-async.
- **Synchronous Web save durability.** Default MEMFS lasts only for the page session. Godot
  Web exports sync `user://` to IndexedDB asynchronously only when browser storage is
  available; with storage disabled or unavailable, `user://` disappears when the page
  session ends, and even when available, reloading before commit can lose recent writes.
- **Syscall writes into unpinned `[Out] byte[]` under page-protecting VDBs.** Vendored
  `MANUAL_VDB` never write-protects heap pages so arrays cross uncopied; under a
  page-protecting build, check `dn2cpp_gc_kernel_write_unsafe(p)` and stage through a
  buffer to avoid `EFAULT`.
- **`MemberwiseClone` on native-state-owning runtime types.** `Thread`, `SemaphoreSlim`,
  `CountdownEvent`, `Barrier`, `ReaderWriterLockSlim`, `Timer`, `ManualResetEventSlim`, and
  `WaitHandle` (`EventWaitHandle`, `ManualResetEvent`, `AutoResetEvent`) solely own native
  handles and throw `PlatformNotSupportedException`.

### Transient limitations

Open work lives in [GitHub Issues](https://github.com/takuma-komatsu/dn2cpp/issues?q=is%3Aissue%20is%3Aopen).
Current highlights:

- **Packaging & iOS devices.** The macOS editor `.app` is ad-hoc signed (not notarized),
  and physical iOS device execution is unverified (provisioning required; simulator is
  E2E-verified and device builds run headlessly).
- **Platform ISA intrinsics (`X86.*`, `Arm.*`, `Wasm.*`).** Families report `IsSupported`
  from runtime CPU detection only once their whole surface lowers
  (`gates/build-and-run-platform-isa-surface.sh`,
  `src/Dn2Cpp.Transpiler/CoreIntrinsics.PlatformIsa.g.cs`); unlowered families return
  `false` and throw `PlatformNotSupportedException`, letting BCL fallbacks run. Lowered
  families cover x86 through AVX-512/AVX10 (`Avx10v2` and V512 `AvxVnniInt8`/`AvxVnniInt16`
  require `DN2CPP_ENABLE_AVX10V2=1`, unverified on hardware), Arm
  `ArmBase`/`Crc32`/`AdvSimd`/`Aes`/`Sha1`/`Sha256`/`Dp`/`Rdm`, and `Wasm.PackedSimd`
  (under `DN2CPP_WASM_SIMD` / `-msimd128`, default on for Godot Web, off for standalone
  WASM); `Arm.Sve*`, `Arm.Sha3`/`Sm4`, and `X86.Avx512Bmm` stay `false`. Mask features with
  `DN2CPP_CPU_FEATURES` and log with `DN2CPP_CPU_FEATURES_DIAG=1`
  ([`docs/ARCHITECTURE.md#platform-isa-contract`](docs/ARCHITECTURE.md#platform-isa-contract)).
- **Indirect `Assembly.GetExecutingAssembly()`.** Direct calls work; invoking via a
  delegate or managed function pointer throws `PlatformNotSupportedException` directly,
  while `MethodInfo.Invoke` wraps it in `TargetInvocationException` by default unless
  `BindingFlags.DoNotWrapExceptions` is passed. Call directly and pass the `Assembly`
  instead.
- **Godot headless `--import` teardown.** The first `godot --headless --import` may abort
  in Godot doc-gen teardown after `extension_list.cfg` is written; gates tolerate it with
  `|| true`.

## Roadmap

- **Publish NuGet packages** — `dn2cpp` dotnet tool and `Dn2Cpp.Build` MSBuild package.
- **Notarize the macOS editor `.app`** — audit hardened-runtime entitlements for spawning
  host `clang++` and bundled build tools.
- **Compiler optimizations** — devirtualization, ILLink integration, incremental
  transpilation, and `#line` debug info.
- **2D game showcase** — prove the pipeline on a full game scene.
- **Cross-platform expansion** — extend the PAL + CMake base toward additional native
  targets (console SDKs live behind NDAs; the in-tree PAL contract and `reference/`
  implementation keep ports isolated from the core).

Open work: [GitHub Issues](https://github.com/takuma-komatsu/dn2cpp/issues?q=is%3Aissue%20is%3Aopen).

## Contributing

Contributions are welcome. Read [`CONTRIBUTING.md`](CONTRIBUTING.md),
[`AGENTS.md`](AGENTS.md), and [Permanent non-goals](#permanent-non-goals) first.

Hosted smoke CI never replaces the local merge gate. `./gates/pre-merge.sh` runs Debug by
default, automatically excludes Xcode gates when Xcode is absent (`--skip-xcode` /
`--require-xcode` override), and requires a Godot-inclusive run for Godot-specific changes.
Failed and skipped gates are recorded in `$LOGDIR/_failures.txt` and `$LOGDIR/_skips.txt`
— **a skip is never a pass:**

```bash
./gates/build-and-run-sample.sh          # console: C# -> IL -> C++ -> native
./gates/build-and-run-multiassembly.sh   # multi-assembly (-r)
./gates/pre-merge.sh --skip-godot        # strict Debug non-Godot merge check
```

### Pull request size

Large diffs — especially ones produced by vibe coding (AI-generated, low-intent, sweeping
changes) — are generally not accepted, due to review cost and supply-chain-attack risk. If
you want to send a large change, please reach out beforehand to [@troubear](https://x.com/troubear).

Note that the maintainer isn't very comfortable in English, so reaching out in Japanese is
appreciated (English is fine too).

## License

dn2cpp is licensed under the [MIT License](LICENSE). ILDiet uses Mono.Cecil under its
[MIT license](src/ILDiet/Mono.Cecil.LICENSE.txt), shipped with the companion payload.

### Vendored third-party components

| Path | Upstream & license | Notes / notices |
|---|---|---|
| `third_party/bdwgc/` | Unity Technologies' bdwgc fork (**bdw-gc**) | [provenance](third_party/bdwgc/DN2CPP-VENDORED.md), [`LICENSE`](third_party/bdwgc/LICENSE) |
| `third_party/bdwgc-upstream/` | Upstream bdwgc 8.2.8 (**bdw-gc**) | Dev-only alternate backend; [provenance](third_party/bdwgc-upstream/DN2CPP-VENDORED.md), [`LICENSE`](third_party/bdwgc-upstream/LICENSE) |
| `third_party/zlib/` | zlib 1.3.2 (**zlib**) | [`third_party/zlib/LICENSE`](third_party/zlib/LICENSE) |
| `third_party/brotli/` | google/brotli 1.2.1 (**MIT**) | [`third_party/brotli/LICENSE`](third_party/brotli/LICENSE) |
| `third_party/zstd/` | Zstandard from .NET (**BSD 3-Clause**) | [provenance](third_party/zstd/DN2CPP-VENDORED.md), [`LICENSE`](third_party/zstd/LICENSE), [notices](third_party/zstd/THIRD-PARTY-NOTICES.txt) |
| `third_party/highway/` | Google Highway 1.4.0 (**Apache-2.0 / BSD 3-Clause**) | [`third_party/highway/LICENSE`](third_party/highway/LICENSE) |
| `third_party/curl/` | curl 8.21.0 (**curl**, MIT/X derivative) | [`third_party/curl/COPYING`](third_party/curl/COPYING) |
| `third_party/mbedtls/` | Mbed TLS 3.6.7 (**Apache-2.0 OR GPL-2.0-or-later**) | dn2cpp elects **Apache-2.0** (never GPL); [`third_party/mbedtls/LICENSE`](third_party/mbedtls/LICENSE) |
| `third_party/nghttp2/` | nghttp2 1.70.0 (**MIT**) | [`third_party/nghttp2/COPYING`](third_party/nghttp2/COPYING) |
| `third_party/cacert/` | Mozilla CA bundle via curl (**MPL-2.0**) | Only non-permissive license here; `cacert.pem` carries provenance without license text |
| `third_party/gdextension_interface.h` | Godot GDExtension header (**MIT**) | License text embedded in file header |

### Managed backends under `internal/`

Shipped beside the CLI in the NuGet tool and toolchain bundle:

| Path | License | Notes / notices |
|---|---|---|
| `internal/DnZlib/` | **zlib License** | Pure-C# port of zlib 1.3.2 with zlib-ng / fast_zlib notices; [`LICENSE`](internal/DnZlib/LICENSE), [`THIRD-PARTY-NOTICES.txt`](internal/DnZlib/THIRD-PARTY-NOTICES.txt) |
| `internal/DnBrotli/` | **MIT** | Pure-C# port of google/brotli 1.2.1; [`LICENSE`](internal/DnBrotli/LICENSE) |
| `internal/DnZstd/` | **MIT** / **BSD 3-Clause** | Based on ZstdSharp & Zstandard. Distribute `DnZstd.NOTICES.txt` with apps embedding this codec; [`LICENSE`](internal/DnZstd/LICENSE), [`THIRD-PARTY-NOTICES.txt`](internal/DnZstd/THIRD-PARTY-NOTICES.txt) |
| `internal/DnHttp/` | **MIT** | Original dn2cpp managed HTTP transport swap; [`LICENSE`](internal/DnHttp/LICENSE) |
