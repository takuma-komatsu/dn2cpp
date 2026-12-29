# Editor Export Design — a forked Godot with a dn2cpp export backend

Design for a **fork of Godot** whose C#-game export lets the user pick the
backend — the standard .NET host runtime, NativeAOT, or **dn2cpp** — and for
packaging dn2cpp into the distributable editor. The dn2cpp side consumes the
shipped mono-module drop-in lane (`--dotnet-module`). Open work is tracked in
[GitHub Issues](https://github.com/takuma-komatsu/dn2cpp/issues?q=is%3Aissue%20is%3Aopen).

## 1. Why the existing engine load path is enough

Godot already loads a NativeAOT-exported C# game through a **drop-in native
library** path: `GDMono::initialize()` falls through to
`try_load_native_aot_library` (`modules/mono/mono_gd/gd_mono.cpp`), which opens
`{api_assemblies_dir}/{Assembly}.{dll|dylib|so}` and resolves
`godotsharp_game_main_init`. For an exported game
`api_assemblies_dir = {exe_dir}/data_{csprojname}_{platform}_{arch}`
(`modules/mono/godotsharp_dirs.cpp`).

`--dotnet-module` emits exactly that shape and adds no new engine ABI. The fork's
main work is the export side (GodotTools, C#) plus assembling the editor
distribution. One load-path adjustment remains in engine code: Web (§10)
enables the existing path for wasm32. Windows uses the upstream load path
unchanged. Project-declared dependency DLLs are exported beside the executable,
where the OS loader resolves them while opening the drop-in from its data
directory.

### ABI no-touch list (fork invariant)

The default verification fixture pins the drop-in ABI by a
fingerprint over three engine surfaces
(`gates/expected/godot-dotnet-abi.sha256`):

- `modules/mono/glue/runtime_interop.cpp` — the `unmanaged_callbacks[]` block
  (order and count; `NativeFuncs.Initialize` indexes into it).
- `modules/mono/glue/GodotSharp/GodotSharp/Core/Bridge/ManagedCallbacks.cs` —
  the `ManagedCallbacks` struct.
- `modules/mono/glue/GodotSharp/GodotSharp/Core/NativeInterop/NativeFuncs.cs` —
  the interop declarations. The backend rebuilds each `calli` function-pointer
  type from the managed signature, so a widened parameter or return type is a
  re-audit and not a re-freeze.

**The fork must never modify these three.** The Web load-path edit lives outside
them in `modules/mono/mono_gd/gd_mono.cpp` and does not widen the interop
contract. Leaving all three surfaces byte-identical keeps the
fingerprint and keeps the fork drop-in compatible; the fork gates re-check the
same fingerprint.

## 2. Fork strategy

- **Default base: `4.7.2-stable` (`ed1daf0bf0`)**, aligned with the 4.7 GDExtension lane
  and the shipped `extension_api.json`.
- **Local clone**: an independent clone with its own `.git`, defaulting to a
  sibling of the dn2cpp checkout (`DN2CPP_GODOT_FORK_CLONE` overrides), branch
  `dn2cpp/main`, `upstream` `godotengine/godot`. The pristine clone
  (`DN2CPP_GODOT_CLONE`) is separate and stays pristine for the drop-in gates.
- **Two pins, one fingerprint**: the drop-in gates pin the pristine clone, the
  fork gates pin the fork (`gates/expected/godot-fork-pin.txt`) and re-check the
  *same* `godot-dotnet-abi.sha256` against the fork tree.

The Experimental fork line (`dn2cpp/4.8-experimental`) uses `4.8-stable`
(`6b1d9928da`) with the separate `godot-fork-pin-4.8.txt` and
`godot-dotnet-abi-4.8.sha256`. Select it for fork setup with
`DN2CPP_GODOT_FORK_VERSION=4.8.0`. The pristine drop-in fixture stays on 4.7.2.
Both lines require matching assemblies and runtime templates.
Select the ABI from the loaded GodotSharp assembly, not the host/editor
version. On 4.8, initialize GodotSharp's marshaling offsets before creating
the managed callback table, return the engine's widened Error values, and
retain the SDK-generated trampoline collectors only for reachable scripts.
The collectors need the direct managed body address; a delegate invoker
would consume an extra receiver slot.

## 3. Export UX in the fork

A new export-preset enum option `dotnet/export_backend`:

| Value | Behavior |
|-------|----------|
| `Host Runtime` (default) | Exactly today — csproj decides; hostfxr/coreclr load path. |
| `NativeAOT` | Inject `PublishAot=true`; the existing native-output probe in `_ExportBeginImpl` handles the result. The A/B baseline. |
| `dn2cpp` | Transpile the published IL to a drop-in library. |

Every export target offers **Stripping Level**, the enum preset option
`dotnet/dn2cpp/stripping_level`, visible with the dn2cpp backend. **High** (value
`0`) is the default, including for presets without the key. **Medium** (`1`)
has the same member-level reachability as High. **Low** (`2`) roots declared
types in the primary game assembly and keeps all members of statically used
non-framework types, including GodotSharp. Verified BCL references still use
member-level retention.
The exporter always passes one `--stripping-level high|medium|low` pair.
A matching pair in either the project or preset's
`dotnet/dn2cpp/extra_transpile_args` is deduplicated; an incomplete, invalid or
conflicting pair fails with a diagnostic directing the user to the preset. An
invalid stored enum value also fails. The setting is independent of
IL Pre-stripping: disabling the DLL rewrite leaves the selected level active
in C++ generation.
See [the retention contract](ARCHITECTURE.md#1-pipeline) for the static-reference
closure, initialization behavior and runtime-only reflection limits.

Every export target offers **IL Pre-stripping**, the boolean preset option
`dotnet/dn2cpp/il_prestripping`, default `true` even when an existing preset
omits the key. For dn2cpp exports, it uses ILDiet to remove unused types and
methods from managed assemblies at the IL level before C++ conversion.
Disabling it passes `--no-ildiet` to the CLI; enabling it uses the CLI default
and preserves an explicit `--no-ildiet` in the project or preset's
`dotnet/dn2cpp/extra_transpile_args`. **Reflection Trim Level**
(`dotnet/dn2cpp/reflection_trim_level`) offers **Use Stripping Level** (`0`,
default), **None** (`1`), **Conservative** (`2`), and **Aggressive** (`3`).
The default emits no override; Low, Medium and High therefore inherit None,
Conservative and Aggressive respectively. Explicit choices pass
`--reflection-trim-level` and the corresponding lowercase value. Existing
presets retain their stripping level; previous reflection settings are not
read. Use the matching CLI and ILDiet.

**Runtime IL** (`dotnet/dn2cpp/runtime_il`) defaults to off on every target.
Enabling it passes `--runtime-il` and increases the exported image size.
An explicit `--runtime-il` in the project or preset still works with the box
unchecked. The exporter passes the flag once. Add `--retain-il` and its
selector as separate **Extra Transpile Args** entries for each generic
definition that needs runtime specialization. Each selector implies Runtime IL.
Neither setting changes **Stripping Level** or **Reflection Trim Level**.
Preserve imported members explicitly and use `--hotupdate-refs` for AOT
specializations. See [in-memory conversion](BPI-FORMAT.md#in-memory-conversion).

To call `Dn2Cpp.Runtime.HotUpdate.RunIL` with trusted assembly bytes, add a
[reference to the bundled runtime shim](../README.md#code-stripping--preservation)
to the game project. The SDK does not add it. The exporter uses the bundled
shim even if publish copied it into the game's output directory.

The following independent boolean options are visible for dn2cpp exports and
default to true, including when the preset omits the key.

| Preset option | Enabled | Disabled |
|---------------|---------|----------|
| `dotnet/dn2cpp/trim_godot_classes` | Adds `--trim-godot-classes`. | Omits that flag. |
| `dotnet/dn2cpp/shared_generics` | Uses the CLI's shared-generics default. | Adds `--no-shared-generics`. |
| `dotnet/dn2cpp/compress_metadata` (**Compress Metadata**) | Uses the CLI's metadata compression default. | Adds `--no-metadata-compression`, forcing native, uncompressed rows for all metadata. |

IL Pre-stripping does not alter these options or their argument generation.
The exporter appends the project's `dotnet/dn2cpp/extra_transpile_args`, then
the preset's additional transpiler arguments, after these arguments;
the last explicit `--reflection-trim-level` wins over the preset choice.
An explicit `--no-metadata-compression` there disables compression
even when **Compress Metadata** is enabled. Disabling compression overrides
per-type `--reflection-metadata` storage choices without changing reflection
preservation. Both CLIs enable metadata compression by default.
Reflection beyond the selected level needs `[Preserve]` or a linker descriptor,
and dynamic engine wrapper lookups need preservation or `--godot-class-root`; see README's
preservation rules. A typed `Godot.Collections.Array` or `Dictionary` the game
allocates keeps the native-name rows of its engine element classes at every level.

Every target also offers these `PackedStringArray` fields in the dn2cpp export
settings. They are visible only with the dn2cpp backend, and default to empty,
including for presets without the keys:

| Preset option | Destination |
|---------------|-------------|
| `dotnet/dn2cpp/extra_transpile_args` (**Extra Transpile Args**) | Appended to the dn2cpp CLI arguments after the existing project setting with the same name. |
| `dotnet/dn2cpp/extra_ildiet_args` (**Extra ILDiet Args**) | Forwarded to the ILDiet companion through repeated `--ildiet-arg` options. |

Each element is one literal command-line argument. Enter a flag and its value
as separate elements, such as `--link-xml` and `C:/game data/link.xml`. Paths
with spaces need no additional quotes, and shell syntax is not interpreted.
Unknown options remain errors from the receiving CLI.

The transpiler invokes ILDiet in `--request` mode. For example, put
`--work-budget` and `5000000` in **Extra ILDiet Args** to override its work
budget. Use **Extra Transpile Args** for assembly references, roots, preservation
and stripping options, and the `--ildiet-output` intermediate-directory option.
The exporter owns the generated C++ directory. Extra ILDiet arguments apply only
when ILDiet runs; disabling IL Pre-stripping or passing `--no-ildiet` bypasses
them. The installed toolchain
must support `--ildiet-arg` and the requested companion options.

To leave a dependency's IL unchanged, append `--ildiet-skip-assembly` and its
simple assembly name as separate elements in **Extra Transpile Args**, or in
the existing project setting. For example, in `project.godot`:

```ini
[dotnet]
dn2cpp/extra_transpile_args=PackedStringArray("--ildiet-skip-assembly", "FSharp.Core")
```

Keep any existing tokens and add the pair only once. The editor's installed
toolchain must include a CLI and ILDiet companion that support this option;
the export log records the final invocation. Skipping rewrite copies that DLL's
original bytes but still applies normal transpiler reachability and explicit
preservation. It does not preserve every body in the assembly.

For MSVC exports, opt into `/fp:precise` through the same argument setting:

```ini
[dotnet]
dn2cpp/extra_transpile_args=PackedStringArray("--fp-mode", "precise")
```

Append these tokens to any existing list. The installed CLI and runtime must
support the option. The generated output carries the selection to CMake, so no
dedicated export UI is needed. The default is `strict`; remove the pair or use
`--fp-mode strict` to restore it on the next export. Precise mode allows
optimizations that can quiet signaling NaNs and assumes the default
floating-point environment. It leaves other native compilers unchanged.

On every Incremental-GC-capable target, selecting `dn2cpp` also reveals the
boolean `dotnet/dn2cpp/incremental_gc` option, default `true`. Web does not
publish the option because its collector has no page-protection VDB and forces
incremental mode off. The backend option owns the visibility callback; changing
away from dn2cpp hides the dependent setting without discarding its preset
value.

The .NET-module resolves the effective mode before GC initialization in this
order: exported default, `DN2CPP_GC_INCREMENTAL`, then the last valid Godot user
argument `--dn2cpp-gc-incremental=0|1`. In a normal command line that argument
follows Godot's separator (`game -- --dn2cpp-gc-incremental=0|1`). An invalid
value is warned about and ignored, leaving the current effective value in force.
The Web platform force-off is applied last.

Declared in `GodotTools/GodotTools/Export/ExportPlugin.cs::_GetExportOptions`.
The pipeline is `GodotTools/GodotTools/Export/Dn2CppExporter.cs`, invoked from
`_ExportBeginImpl` after `PublishProjectBlocking` produces `{Assembly}.dll`.
`NativeAOT` needs a `BuildManager.cs` change to thread extra MSBuild properties
through `PublishProjectBlocking`.

1. **Preflight**, once per export and *before* the publish: toolchain bundle
   present, a `cmake >= 3.20` and a `ninja` — each resolved from the editor
   setting naming it (`dotnet/export/dn2cpp_cmake_path`,
   `dotnet/export/dn2cpp_ninja_path`), else the bundle's own `buildtools/`, else
   PATH, which is why a bundle carrying the pair needs neither installed — and
   for host-compiled targets a host C++
   compiler, else `AddMessage(Error, …)` with an install hint and abort. The
   configure in step 3 spells no compiler, so cmake picks the platform default
   and the preflight probes for exactly that (`Dn2CppExporter.HostCxxCompiler`);
   Web and Android hand cmake their own toolchain files and need none. Platform
   gate: **macOS, Windows and Linux share one host-compiled desktop arm**
   (`universal` and cross-architecture presets refused, since the bundle carries
   only the host's compiler); iOS, Android and Web each check the single
   architecture the backend builds; anything else is a `NotSupportedException`.
   On the desktop arm the **host OS must equal the target OS** — arch equality
   alone lets an x86_64 Windows host accept an x86_64 Linux preset and die
   minutes later inside a compiler. One host predicate per target, never a
   two-valued test: "Windows, else macOS" answers macOS for a third target.

2. **Transpile** with the bundled native CLI:
   `dn2cpp {Assembly}.dll --dotnet-module -r <bundle>/<ref|ref-posix>/System.Private.CoreLib.dll -r <editor>/GodotSharp/Api/Release/GodotSharp.dll [-r <dep>.dll …] --auto-ref -o <gen>`.
   The editor's own `GodotSharp.dll` makes the bindings ABI match the editor and
   templates by construction. The game assembly is copied to a scratch dir
   first, since `--auto-ref` takes as framework directory the first passed
   assembly's directory holding a `System.Private.CoreLib.dll`. The game's
   managed dependencies follow the CoreLib `-r`; the scan collecting them tests
   each candidate for a **CLI metadata header**, not a `.dll` extension, because
   a framework-dependent Windows publish drops native runtime DLLs into the
   output and handing one to `-r` aborts the export.

   **The framework flavour is a function of the export TARGET, never the host**
   (`Dn2CppToolchain.CoreLibRefFor`). The transpiler consumes the CoreLib's
   *IL*, so the flavour decides which native libraries the emitted P/Invokes
   name: a Windows framework names kernel32/ntdll and ole32, which neither the
   NDK sysroot nor Emscripten has. **On a Windows host every target but Windows
   transpiles against `ref-posix/`** — a complement, not a list, so a platform
   added later is not forgotten into the host's framework. On a POSIX host
   `ref/` already is that flavour. `Create` refuses up front when the needed
   flavour is unstaged; otherwise the transpile succeeds against the wrong
   framework and fails as `-lkernel32`. The publish RID stays the host's.

3. **Native build**:
   `cmake -S <bundle>/runtime -B <build> -G Ninja -DDN2CPP_DOTNET_MODULE=ON -DDN2CPP_APP_DIR=<gen> -DDN2CPP_APP_NAME={Assembly}`
   (plus the prebuilt runtime import when a key matches, §4), then
   `cmake --build`. The build dir persists under `.godot/mono/dn2cpp/`. **No
   `CMAKE_BUILD_TYPE`**: `runtime/CMakeLists.txt` pins its own `-O2` per target,
   so a build type only adds `-g` or `-DNDEBUG`, and `NDEBUG` silently disables
   the runtime assertions every gate runs with. The work dir's four trees
   (`il/`, `gen/`, `build/`, `stage/`) are named per export target and each
   `RecreateDirectory` site clears only the slot it rewrites, so a tree whose
   *name* no current export computes is never collected; a recorded
   **slot-layout generation** (`layout.txt`, `Dn2CppExporter.WorkDirLayout`)
   covers that, and bumping it makes the next editor's first export drop all
   four. Export logs are bounded likewise, newest
   `Dn2CppExporter.LogGenerations` kept.

   Every configure also passes
   `-DDN2CPP_GC_INCREMENTAL_DEFAULT=ON|OFF`, including the default form. The
   build directory persists, so omission after an OFF export would retain the
   stale CMake cache value. This definition reaches only the app-specific
   .NET-module translation unit; it does not change the prebuilt runtime archive
   or its cache key.

4. **Stage**: copy the produced library as `{Assembly}.{soExt}` into a fresh
   staging dir and point the existing `RecursePublishContents` /
   `AddSharedObject` at it, so it lands in
   `data_{csprojname}_{platform}_{arch}/`. Project-declared
   `dotnet/dn2cpp/extra_shared_objects` use the platform's loader-visible
   location. On Windows they land beside the executable while the drop-in alone
   stays in the data directory; elsewhere they follow that platform's shared
   object packaging rule. No managed runtime may enter the data directory
   because `try_load_native_aot_library` runs only after `load_hostfxr` and
   `load_coreclr` both fail.

**Error surfacing.** stdout/stderr tee to
`{ProjectBaseOutputPath}/dn2cpp/logs/export-<ts>.log`; the tail and log path go
through `GetExportPlatform().AddMessage(Error, …)`. The fork fails the export on
an Error-class plugin message — `ERROR: Project export for preset "X" failed.`
and a non-zero exit from a headless `--export-release`, where upstream printed
"completed with warnings" and exited 0. The E2E gates assert the exit code, the
dn2cpp progress markers and the staged artifact, and the Web gate's
transpile-failure section proves the exit code moves: an artifact alone cannot
say a transpile failed, because the exported page comes from the template.

**Platform matrix.** macOS, **Windows**, and Linux are the host-compiled desktop
targets. Windows differs in the output name, and that is the platform's rule:
MSVC/lld write `<name>.dll` with **no `lib` prefix**, and the
`WINDOWS_ENABLED` branch of `try_load_native_aot_library` opens exactly
`<Assembly>.dll`. Extra dependency DLLs are exported beside the executable so
the upstream Windows loader finds them without an engine load-path change.
**iOS** cross-builds each RID (`ios-arm64`,
`iossimulator-arm64/-x64`) via `-DCMAKE_SYSTEM_NAME=iOS`; the existing
`_aot.xcframework` tail of `_ExportBeginImpl` lipos and embeds the results
unchanged, reading one `{Assembly}.dylib` per entry of the export's output-path
list, which here are the per-slot staging dirs. So the three RIDs share one
publish and one transpile, with only the native compile per slot. That publish
is framework-dependent (`PublishAot=false SelfContained=false` overriding
`iOS.props`) and simulator runs are unsigned. **Android** cross-builds through
the NDK's own CMake toolchain file and stages `lib{Assembly}.so`; its setup must
also fill in the editor's `export/android/java_sdk_path`, a **hard**
prerequisite and not a PATH one, since `EditorExportPlatformAndroid::can_export`
reads that Editor Setting and refuses the whole preset when empty, before any
dn2cpp step runs. **Linux** is the third host-compiled desktop arm: same
host-equals-target rule as macOS and Windows, `lib{Assembly}.so` built and
`{Assembly}.so` staged. **Web** is §10.

### Selective DeClang export

DeClang supports native macOS exports and Android arm64-v8a exports from macOS,
Linux, or Windows. The preset shows its settings only for these host/target
combinations. Select a DeClang C++ executable that runs on the host with the
preset's `dotnet/dn2cpp/declang_path` file picker and set
`dotnet/dn2cpp/declang_seed` to a non-empty, stable string. An empty executable
path disables the feature. The editor does not discover, download, or bundle
DeClang. This optional build requires CMake 3.21 or newer for isolated linker
launchers; the normal export keeps its existing CMake minimum. Before publishing,
the editor reuses a matching compatibility identity or compiles and links a
probe. The native macOS probe also runs on the host. The Android probe checks
the AArch64 ELF and application results without executing it. A regular Clang
executable fails this check.

Mark methods or constructors with `[Dn2Cpp.Runtime.Obfuscate]`. Only reachable
implementations are selected; shared generics select the shared body. Marking a
method does not retain it or recursively mark its callees. An enabled build
requires a reachable selection with an emitted managed IL body. Async and
iterator methods, P/Invoke, unmanaged entry points, abstract methods and
intrinsic- or backend-replaced bodies are rejected. A selected body that
DeClang cannot flatten also fails the export, including a body optimized to a
function too small for its pass.

The exporter passes `--obfuscate`, derives function seeds from the preset seed
and implementation symbol, and compiles generated C++ through DeClang. It keeps
`obfuscation-targets.json`, native configuration, and per-file application
results under the project's `.godot/mono/dn2cpp` work directory. These files do
not ship with the game. Compiler settings and logs use a dedicated `DECLANG_HOME`;
the user's DeClang configuration and editor-wide environment are unchanged.
Changing the seed recompiles generated translation units; changing the compiler
invalidates its separate native build cache. Android also fingerprints the
compiler resource directory, integration scripts, NDK headers, libraries and
selected tools, ABI, API and STL. Changes require renewed compatibility validation
and invalidate native output.
LTO, prebuilt runtime reuse and compiler caches are disabled. Build-local runtime
objects are reused while the compiler and its inputs remain compatible.
The compile launcher adds its application result to the object depfile, so Ninja
recompiles a generated translation unit when that result is deleted. The editor
export gate checks this recovery without rebuilding unchanged runtime objects.

Android uses `runtime/cmake/android-declang.toolchain.cmake`. It loads the NDK
settings, selects DeClang for compiler identification, C/C++ compilation and PCH,
and delegates links to the NDK Clang drivers through CMake linker launchers.
The NDK supplies the sysroot, CRT, compiler-rt, libc++ and LLD without modifying
its installation. Install the NDK revision pinned by
[Godot 4.7.2-stable](https://github.com/godotengine/godot/blob/4.7.2-stable/platform/android/java/app/config.gradle),
for the host: `darwin-x86_64` on macOS,
`linux-x86_64` on Linux, or `windows-x86_64` on Windows. The editor uses its normal
Android NDK resolution, API 24 and `c++_static`; the selected compiler must pass
the compatibility probe against that NDK.

To prepare a compiler from a DeClang source checkout on macOS or Linux,
keep its build independent of both the NDK and the source checkout. The following
commands expect the checkout at `../DeClang`. In a fresh artifact directory,
archive the source and create the AntiHackOSS links used by its `script/build.sh`:

```sh
mkdir -p artifacts/declang-android-source/source
git -C ../DeClang archive HEAD | tar -x -C artifacts/declang-android-source/source
(
  cd artifacts/declang-android-source/source
  ln -s ../../../AntiHackOSS/clang/DeClangExtraProcess.cpp clang/lib/Driver/DeClangExtraProcess.cpp
  ln -s ../../../AntiHackOSS/src llvm/lib/Transforms/AntiHack
  ln -s ../../../../AntiHackOSS/include llvm/include/llvm/Transforms/AntiHack
  ln -s AntiHackOSS AntiHack
)
cmake -S artifacts/declang-android-source/source/llvm \
  -B artifacts/declang-android-source/build -G Ninja \
  -DCMAKE_BUILD_TYPE=Release -DLLVM_ENABLE_PROJECTS=clang \
  -DLLVM_FORCE_VC_REVISION="$(git -C ../DeClang rev-parse HEAD)" \
  -DLLVM_FORCE_VC_REPOSITORY="$(git -C ../DeClang remote get-url origin)" \
  -DLLVM_TARGETS_TO_BUILD=AArch64 -DLLVM_ENABLE_DUMP=ON \
  -DLLVM_ENABLE_ZSTD=OFF -DLLVM_INCLUDE_BENCHMARKS=OFF \
  -DLLVM_INCLUDE_EXAMPLES=OFF -DLLVM_INCLUDE_TESTS=OFF \
  -DLLVM_INCLUDE_UTILS=OFF \
  -DCMAKE_INSTALL_PREFIX="$PWD/artifacts/declang-android-source/compiler"
cmake --build artifacts/declang-android-source/build \
  --target clang clang-resource-headers --parallel
```

Select `artifacts/declang-android-source/build/bin/clang++` by absolute path. The
resource headers are required alongside the compiler. Pinning the LLVM revision
and repository prevents the archived source from reporting the enclosing dn2cpp
checkout as compiler provenance. Compiler age alone does not establish
compatibility: the Android probe must pass against the selected
NDK's headers and link inputs. This build preparation is a developer step; the
exporter only inspects the executable provided in the preset.

The official [DeClang binaries](https://github.com/DeNA/DeClang/releases/tag/swift5.10-v1.0.0)
can be staged under `artifacts/declang-distribution/`. The NDK setup scripts
supplied by DeClang are unnecessary: dn2cpp selects the compiler without
replacing NDK executables, and the compatibility probe tests it against the
same NDK used by ordinary Android exports.

Linux and Windows hosts support Android targets only in this integration.
On Linux, select the compiler in the preset. With the pinned NDK in the SDK,
the same compiler and NDK can be validated by the native gate:

```sh
export DN2CPP_DECLANG_COMPILER="$PWD/artifacts/declang-distribution/Release-Linux-swift5.10-v1.0.0-ubuntu2204/compiler/bin/clang++"
./gates/build-and-run-declang-android.sh
```

On Windows, use `clang++.exe` from `Release-Win-swift5.10-v1.0.0.zip` and the
pinned Windows NDK:

```powershell
$env:DN2CPP_DECLANG_COMPILER = "$PWD/artifacts/declang-distribution/Release-Win-swift5.10-v1.0.0/compiler/bin/clang++.exe"
bash gates/build-and-run-declang-android.sh
```

PowerShell preserves result timestamps for Ninja's incremental builds. Compiler
homes use isolated short paths under `%TEMP%/dn2cpp-declang` because DeClang's
configuration reader cannot open long paths. Each invocation's configuration
and log are also recorded in the build directory. To run only the compatibility
probe, set `ANDROID_NDK_ROOT` to the pinned NDK and use absolute paths; forward
slashes also work in PowerShell:

```powershell
cmake "-DCOMPILER=$env:DN2CPP_DECLANG_COMPILER" `
  "-DANDROID_NDK=$env:ANDROID_NDK_ROOT" `
  "-DWORK_DIR=$PWD/artifacts/declang-probe-android" `
  -P runtime/cmake/declang_probe.cmake
```

The exporter uses `ANDROID_NDK_ROOT` or `ANDROID_NDK_HOME` when set. Otherwise,
it selects the exact pinned revision under the editor's Android SDK `ndk/`
directory. The NDK CMake toolchain and the exact `Pkg.Revision` in
`source.properties` are required. Ordinary Android exports and DeClang use the
same NDK. The gates and toolchain packager apply the same revision check, using
the SDK from `ANDROID_HOME`, `ANDROID_SDK_ROOT` or the host default.
Use a fresh CMake build directory when changing NDK installations; CMake caches
the previous toolchain's compiler identification in that directory.

For direct CMake builds, transpile with `--obfuscate` to produce the generated
application directory and `obfuscation-targets.json`. Copy that manifest to
`declang-config.json` and add a `seed` string of 32 lowercase hexadecimal
characters to each target object, retaining its other fields. The editor derives
each seed from the first 32 lowercase hexadecimal characters of
`SHA256(UTF8(presetSeed + "\n" + implementationSymbol))`; direct builds can use
the same derivation for reproducible per-function seeds. Pass the generated
directory and the completed configuration to CMake:

```sh
cmake -S runtime -B artifacts/android-declang -G Ninja \
  -DCMAKE_TOOLCHAIN_FILE="$PWD/runtime/cmake/android-declang.toolchain.cmake" \
  -DDN2CPP_DECLANG_COMPILER=/absolute/path/to/clang++ \
  -DANDROID_NDK="$ANDROID_NDK_ROOT" \
  -DANDROID_ABI=arm64-v8a -DANDROID_PLATFORM=android-24 \
  -DANDROID_STL=c++_static \
  -DDN2CPP_APP_DIR=/absolute/path/to/generated \
  -DDN2CPP_DECLANG_CONFIG=/absolute/path/to/declang-config.json
cmake --build artifacts/android-declang
```

On macOS, [native DeClang validation](../gates/build-and-run-declang.sh) compares
obfuscation disabled and enabled using the same emitted C++ and compiler, runs
the binaries against the .NET oracle, and checks compiler isolation and Ninja
invalidation. The [macOS editor export gate](../gates/build-and-run-godot-editor-export-declang.sh)
executes exports with IL pre-stripping enabled and disabled through the game's
existing startup, interop and GC assertions. The ordinary desktop export gate
also checks empty seeds, missing executables and ordinary Clang refusal on
macOS. Linux and Windows desktop DeClang gates report a permanent structural
limit and name their Android counterparts; they do not report a desktop pass.

For Android, the [native gate](../gates/build-and-run-declang-android.sh) compares
obfuscation disabled and enabled in the final AArch64 ELF, checks the selected
control flow and unchanged unselected body, and validates compiler refusal and
rebuild cases. The [editor export gate](../gates/build-and-run-godot-editor-export-declang-android.sh)
checks IL pre-stripping enabled and disabled, APK inclusion, public entry points,
absence of the .NET runtime and build metadata, seed changes, and recompilation
after deleting application results. Neither gate executes Android binaries.
The Android fixture routes assertions through Godot's logger so a separate
device run can inspect `DN2CPP_DECLANG_SELECTED correct=True` and the
`DN2CPP_EXPORT_*` markers in logcat; Android apps do not retain console stdout.

The gate wrappers accept `DN2CPP_DECLANG_COMPILER` as an explicit override.
Without it, the macOS and Linux Android gates first look for a sole executable
at `artifacts/declang-android-*/build/bin/clang++`. If none exists, they use
`artifacts/declang-distribution/*/compiler/bin/clang++`. The macOS desktop gates
use only the distribution path; Windows Android gates use the distribution path
with `clang++.exe`. Invalid overrides and ambiguous candidates in the selected
discovery path fail with a diagnostic. These are gate conveniences; the editor
always requires the executable selected in its preset.

The Android native gate first requires an installed NDK and checks routing and
result-file rebuilds with its ordinary compiler. Without DeClang, the remaining
obfuscation checks are reported as skipped. Both Android gates use the Godot NDK
pin without switching revisions based on the DeClang version. With the compiler
and NDK configured as above, run:

```sh
./gates/build-and-run-declang-android.sh
./gates/build-and-run-godot-editor-export-declang-android.sh
```

## 4. Packaging the dn2cpp toolchain into the editor

**Location**: `GodotSharp/Dn2Cpp/` beside the editor binary, inside the
directory every editor packaging flow already carries. Only editor-side C#
consumes it, so no `godotsharp_dirs.cpp` change:
`GodotTools/Utils/Dn2CppToolchain.cs` resolves it as the sibling of
`GodotSharpDirs.DataEditorToolsDir`. Not from `Assembly.Location`, which is
empty because the editor loads GodotTools from a stream.

**Bundle contents** (`dn2cpp-toolchain-<version>-<host_os>-<host_arch>.tar.gz`):

- `bin/dn2cpp` — the self-hosted native CLI (`gates/selfhost-emit.sh`: full
  Transpiler + GodotBackend + DotnetModuleBackend, **no .NET runtime
  dependency**). This is the enabler: the bundle transpiles without .NET.
- `bin/Dn2Cpp.Transpiler.dll` — the managed input from the same self-host
  build as the native CLI. Only Runtime IL adds it to the game's load set.
  For a custom toolchain, keep this file beside the CLI or supply the matching
  assembly with `-r` in **Extra Transpile Args**.
- `bin/Dn2Cpp.Runtime.dll` — the managed shim defining the types the transpiler
  synthesizes (notably `SZArrayEnumerable<T>`). It **must sit beside the CLI**,
  since `TranspileDriver` auto-references it from `AppContext.BaseDirectory`;
  consumers may also pass it with `-r`, as `dist/smoke-test.sh` and
  `Dn2CppExporter` do, because an explicit path survives a relocated binary.
  Missing, a transpile that needs it fails with an actionable error
  (`Compilation.RequireShimType`) instead of dying at run time.
- `bin/DnZlib.dll`, `bin/DnBrotli.dll`, `bin/DnZstd.dll`, `bin/DnHttp.dll` — the **conditional
  default references**, beside the CLI for the same reason, injected only when
  the BCL assembly each serves is in the load set
  (`AssemblyLoadSet.InjectDefaultRefs`). A game exporter passes nothing:
  `GodotSharp → System.Diagnostics.StackTrace → System.Reflection.Metadata →
  System.IO.Compression` triggers DnZlib and DnZstd for Godot exports.
  `dist/package-toolchain.sh` checks the bundled assemblies against the CLI
  project references. `bin/DnZstd.NOTICES.txt` accompanies the Zstandard codec.
- `runtime/` — `runtime/core` (with intrinsics and PAL), `runtime/dotnetmodule`,
  `runtime/CMakeLists.txt` verbatim, and `runtime/cmake/`, the `cmake -P`
  helpers the CMakeLists runs at **build** time (today
  `runtime/cmake/dn2cpp_embed_bytes.cmake`, which embeds
  `third_party/cacert/cacert.pem` under `DN2CPP_USE_CURL`). Omitting one
  configures cleanly and fails in ninja; packaging derives the required subtrees
  from the shipped CMakeLists and treats `runtime/godot` as the single
  deliberate omission.
- `third_party/{bdwgc,zlib,brotli,zstd,highway,curl,mbedtls,nghttp2,cacert}` plus
  `gdextension_interface.h` — **every** vendored tree `runtime/CMakeLists.txt`
  names, whether or not the option that builds it defaults on, because the
  bundle's `runtime/` is a source tree the exporter configures and an absent
  `add_subdirectory` target is a CMake `FATAL_ERROR`. Each tree is copied
  **whole**; they are already curated subsets. Packaging derives the required
  set from the shipped `runtime/CMakeLists.txt` and fails if the copy list has
  fallen behind.
- `ref/` — the **whole pinned shared-framework closure** (every `*.dll`
  beside `System.Private.CoreLib.dll`), not CoreLib alone, because `--auto-ref`
  resolves the game's BCL references from the directory holding CoreLib.
- `ref-posix/` — the same closure in the **POSIX flavour**, staged **only by a
  bundle built on a Windows host** (§3 step 2). There an absent linux-x64
  runtime pack is a **hard error** in `dist/package-toolchain.sh`, not a skip:
  skipping produces a bundle that exports desktop games perfectly and fails the
  first Android or Web export inside a linker.
  Both reference directories carry `dn2cpp-bcl-v1.tsv` when the selected
  implementation pack declares its managed assets. This inventory hashes only
  those DLLs, not native DLLs or unrelated siblings copied with the closure.
  A custom `DN2CPP_CORELIB_CROSS` without recognized pack metadata still
  ships its references, but no inventory marks them as BCL. If the override
  identifies a Windows runtime, packaging refuses it for `ref-posix/`.
- `prebuilt/<axis>/` — the runtime's static archives plus a **re-anchored**
  `dn2cpp-targets.cmake`, so an export imports the runtime instead of building
  it and the vendored trees.
- `emsdk/` — the pinned Emscripten SDK (`gates/expected/emsdk-pin.txt`), reduced
  to what `dist/emsdk-trim.txt` keeps — a KEEP list, and the only statement of
  what the bundle carries of the SDK: an upstream directory nobody here has heard
  of is dropped and, if it mattered, fails the packaging's own re-link, where a
  deny list would ship it forever and say nothing. Its
  `.emscripten` is `$CFGDIR`-relative and it carries **no `cache/sanity.txt`** —
  that file records an absolute `LLVM_ROOT`, and emcc erases the whole cache, the
  shipped sysroot included, on finding one that names another path. A Web export
  compiles through it, so a host with no SDK can make one; it is also what lets
  the web prebuilt's key name a toolchain file *inside* the bundle. Absent when
  the packaging host had no SDK, which refuses only a Web export. Its `node/`
  sits **inside** the SDK, the placement the Windows SDK's `python/` has and for
  the same reason: it is a second runtime `emcc` starts on every link, and the
  SDK's own `$CFGDIR`-relative config is what names it. Trimmed to the one
  executable plus `node/LICENSE`, whose text carries the bundled V8, ICU,
  OpenSSL and zlib terms as well.

  Re-staging is keyed on a stamp of the upstream archive's sha256, the keep list
  and the bake recipe below, so a re-package re-copies the SDK exactly when one
  of the three moved. `gates/_common.sh` keys the gate result cache on that same
  stamp: two SDKs of one version answer `emcc --version` identically, and a
  bundle re-staged from another recipe has to re-run the gates that used it
  rather than replay their green.

  Its cache is **frozen** (`FROZEN_CACHE = True`), so an export resolves every
  system library out of the bundle and writes nothing back — a bundle installed
  read-only, which is where an editor puts it, would otherwise die inside emcc's
  cache lock. Packaging links one translation unit in each shape this SDK is
  asked for — the drop-in side module, the console main module, and a
  `MAIN_MODULE`, which is what a dynamic-linking Web template is and what pulls
  the `pic/` half of the sysroot — to fill whatever the release archive does not
  carry, trims, then relinks all three with the whole SDK `chmod -R a-w`. That
  re-link is the assertion, and it is the trim's oracle too: a link wanting a
  variant nothing baked or an entry the keep list dropped fails naming the file.
  `dotnet/export/dn2cpp_emsdk_cache_path` is the way out — the fork points
  `EM_CACHE` at that directory and sets `EM_FROZEN_CACHE=0`, which outranks the
  config key. That a real export needs no way out is asserted by
  `gates/build-and-run-godot-editor-export-web-hermetic.sh`.

  Baking the ENGINE's Web template does need one, which is why it declines this
  SDK: its `-sMAIN_MODULE=1 -sMAX_WEBGL_VERSION=2` link resolves `pic/` archives
  no export asks for, so `gates/setup-godot-fork-web.sh` takes the unpacked SDK
  of the same pinned version — refusing a version split, because that template
  and this drop-in are two halves of one wasm program. The same cut runs through
  the gates (`dn2cpp_emsdk_resolve`, `gates/_common.sh`): the bundle answers only
  where the SUBJECT is the shipped shape —
  `gates/build-and-run-godot-dotnet-wasm.sh`,
  `gates/build-and-run-godot-editor-export-web.sh` and
  `gates/build-and-run-cri-web.sh`. Every other wasm build passes `--no-bundled`,
  because a dev-lane link carries no `-O` and so resolves the `-debug` archives
  no export links and the bake therefore never filled.
- `buildtools/` — the pinned **cmake and ninja**
  (`gates/expected/buildtools-pin.txt`, unpacked by
  `gates/setup-buildtools.sh`), reduced to what `dist/buildtools-trim.txt`
  keeps: the one `cmake` executable, its `Modules/` tree **whole**, and the
  licence texts. Two things follow from carrying them: a host with neither can
  export at all, and the cmake an export runs is the one this repository chose —
  a version inside a `forbidden_cmake` band builds the Web drop-in as a static
  archive, which the pin refuses and a cmake on PATH cannot be held to.
  `Modules/` is kept whole deliberately: `find_package`, `check_*_source_compiles`
  and every `try_compile` read it, and Emscripten's platform module and the NDK's
  toolchain file `include()` cmake's own `Platform/`/`Compiler/` — a list of the
  modules today's configure happens to name would be a second, drifting copy of
  somebody else's CMakeLists. The licence texts are named in the keep list
  because everything else under `doc/` is dropped, so the rule that keeps a
  licence beside its surviving package cannot reach them. On macOS every Mach-O
  is thinned to `arm64`, the archive being universal while
  `dist/package-editor-macos.sh` refuses a non-arm64 host. The staged pair is
  then RUN and version-checked, because a binary that will not exec — thinned
  past its signature, quarantined — would otherwise fail in a user's export log.
  Absent when the packaging host unpacked none, which leaves an export needing
  both on the host.

  Re-staging is keyed on a stamp of the two archives' sha256 plus the keep list,
  as the SDK's is. The tree is `chmod -R a-w` for the prebuilt stage and asserted
  untouched afterwards: cmake writes nothing into `CMAKE_ROOT`, and an editor
  installs this where the user cannot write. That it holds for a real export, and
  that an export reaches this pair rather than the host's, is
  `gates/build-and-run-godot-editor-export-web-hermetic.sh` — the same gate that
  answers for the SDK, on a PATH that now loses cmake and ninja too.
- `manifest.json` — dn2cpp commit, package version, target godot pin, ABI
  fingerprint copy, content hash, and the staged SDK's version, release hash and
  `emcc --version`; logged at export, the fork-to-dn2cpp half of the version
  contract. The content hash covers every bundled file except `emsdk/`, whose
  bytes the upstream archive's own sha256 already fixes; `buildtools/` is in it,
  being small, deterministic and written to by nothing, so moving the pin moves
  the hash.

**The prebuilt cache, one directory per axis.** `dist/package-toolchain.sh`
stages `host` always; `ios-arm64`, `iossimulator-arm64`, `iossimulator-x64` on a
macOS host with both iOS SDKs; and the Android and Web axes on a host holding
their cross toolchain (the NDK, resolved as `Dn2CppExporter.ResolveAndroidNdk`
resolves it, and the staged `emsdk/`, else an SDK on PATH). A host missing one
drops that axis alone, naming the missing tool. The Web axis builds through the
*bundled* SDK wherever there is one, which is what puts its toolchain file under
the bundle root — and the relocated verify below runs the copy's own `emcmake`,
or it would prove a path that only the packaging machine holds. CMake's `export()` writes a *build-tree* export
with absolute packaging-machine paths, so packaging re-anchors both path
families on the shipped file's own location, checks that nothing of its own
machine survived, and proves it by configuring a **relocated copy** of the
finished layout once per axis with that axis's cmake vars.

A prebuilt is adopted only when its `key.txt` describes the configure asking for
it: toolchain (compiler id and version, system, Apple/Android/Emscripten target
vars), every option reaching a runtime target, and a stamp pairing the archives
with the sources beside them (`--install-into` overwrites a bundle without
deleting what the previous one dropped, so a `prebuilt/` can outlive its
`runtime/`). Consumers read every key rather than matching on the directory
name, since a name is a second expression of the axis. The key is written
*once*, in `runtime/cmake/dn2cpp_prebuilt.cmake` — packaging asks with
`DN2CPP_EMIT_PREBUILT_KEY`, `runtime/CMakeLists.txt` compares against what it
wrote — because a second expression drifts fail-open into an archive from
another toolchain accepted and dying at link. `ANDROID_PLATFORM` and
`CMAKE_TOOLCHAIN_FILE` are in the key for the cross axes, the API level reaching
it no other way. A toolchain path *under the bundle root* is recorded relative
to it — with both sides symlink-resolved, since an export configures through the
`.app`'s `Contents/MacOS/GodotSharp` — or a bundle carrying its own cross
toolchain would refuse its archives everywhere but the packaging machine's
layout; `EMSCRIPTEN_VERSION` then names the emsdk the path no longer does.
Packaging and `Dn2CppExporter.BuildDropIn` spell
those vars in two repositories with no shared constant, and a drift is fail-safe
and therefore silent, so the three cross-target export gates each assert the
adoption. The host axis follows the same rule on macOS: packaging and the bundle
smoke configure with `MACOS_DESKTOP_DEPLOYMENT_TARGET`, while the desktop export
gate holds the selected architecture's preset value to that floor. What it buys
is mostly CMake configure time, fixed per build slot; the drop-in is
**byte-identical** either way.

**Produced by** `dist/package-toolchain.sh` (runs the selfhost build, assembles
under `artifacts/toolchain/`, tars; flags `--layout-only`, `--install-into
<editor GodotSharp dir>`); the fork's `build_assemblies.py --bundle-dn2cpp
<layout|tar>` installs it into the distribution. **Smoke-tested by**
`dist/smoke-test.sh`, which using *only* the bundle's contents transpiles and
native-builds the drop-in sample and asserts the `godotsharp_game_main_init`
export; it is not a regression gate, and it proves the bundle *builds* a
drop-in, never that the drop-in *runs*. **Override**: editor setting
`dotnet/export/dn2cpp_toolchain_path`, pointing at a live layout dir in the
dn2cpp tree — also the fast dev loop (§5).

**Host prerequisites** (documented and preflight-checked): .NET SDK — the IL
build via `dotnet publish` still runs, since dn2cpp removes the runtime from the
*game*, not the SDK from the *export machine* — and, for host-compiled targets, a
C++17 host compiler (`clang++` from the Xcode Command Line Tools on macOS, the
Visual Studio C++ workload on Windows). cmake and ninja are not on the list: a
bundle carries the pinned pair. **On Windows that workload has to be installed
and nothing more — the editor imports MSVC itself.** cmake picks `cl.exe` under
Ninja, and Visual Studio puts neither `cl.exe` on the machine's PATH nor
`INCLUDE`/`LIB`/`LIBPATH` anywhere outside a shell that has run `vcvarsall`. So
the preflight asks `vswhere` for the newest install carrying the C++ tools, runs
`vcvarsall` for the *host* architecture, and overlays those four variables onto
the configure and the compile alike — cmake bakes neither into the Ninja files,
so both halves need them. An environment that already carries them is left
untouched, which is what keeps a Developer Command Prompt launch behaving
exactly as before, and the editor's own environment is never written: MSVC must
not leak into `dotnet`, MSBuild or a game started with Play. Asserted by
`gates/build-and-run-godot-editor-export.sh` section 9/13, which exports with
every C++ compiler stripped from PATH and those three variables emptied — the
state Explorer launches an editor in — and reads back both the import and the
`cl.exe` cmake then chose. Web and Android
are exempt — each brings its own compiler — so off a bundle carrying the build
tools those two export from a plain Explorer launch, with only the .NET SDK
installed. A Web export off a POSIX host wants one more the bundle does not
carry: `emcc` is a Python program, an interpreter travels with the SDK on
Windows alone, and Apple's `/usr/bin/python3` is below the 3.10 emcc requires.
It is the last host tool a Web export needs, and nothing preflights it — node
left that list by moving into the SDK, python was never on it. What survives on
macOS is the compiler alone: an editor launched from Finder inherits a minimal
PATH, so a `clang++` outside `/usr/bin` is invisible to it.

## 5. Repo / project structure for parallel development

Layout is env-configurable; both godot clones default to siblings of the dn2cpp
checkout.

```
<workspace>/
  dn2cpp/           main checkout — gates, docs, tickets, dist/
  dn2cpp-editor/    editor lane worktree
  godot/            pristine clone — drop-in gates (DN2CPP_GODOT_CLONE),
                     kept at the pin, which is the fork's base too
  godot-dn2cpp/     fork clone — own .git, branch dn2cpp/main
                     (DN2CPP_GODOT_FORK_CLONE)
~/.cache/
  dn2cpp-godot-dotnet/  drop-in lane cache (untouched)
  dn2cpp-godot-fork/    fork artifact root: host export template where needed,
                     nuget feed,
                     bin-cache, pin/fork_head, and the recorded paths into
                     the fork clone (editor.txt / template.txt where applicable /
                     clone.txt)
```

- **No submodules.** The godot tree is huge and slow to build; the gates model
  godot as an external pinned resource via env plus committed pin files.
  Submodules would couple clone lifecycles and break the pristine/fork split.
- **Bidirectional pin contract**: dn2cpp to fork via
  the selected fork pin, recording the **base** commit
  (the approved release branch must descend from it) and not the fork's moving HEAD; fork to
  dn2cpp via the bundled `manifest.json`.
- **Engine rebuilds are content-keyed.** GodotTools is a *managed* assembly the
  editor loads from `GodotSharp/Tools/` at run time, while the Web load-path
  adjustment is in the engine sources. `gates/setup-godot-fork.sh` hashes
  the engine-owned tree against the base commit: an identical tree reuses the
  pristine binaries, and a changed tree takes a matching cached binary or runs
  scons. The hash is stamped beside the editor and each fork-built host template
  so a pre-populated `bin/` cannot hide an engine edit. Copies, not symlinks:
  macOS resolves `OS::get_executable_path()` through `proc_pidpath()`, so an
  editor launched through a symlink looks for `GodotSharp/` beside the link
  *target*.
- **The artifact root records paths and materializes no links** — setup writes
  `editor.txt` / `clone.txt` and, where a fork host template is used,
  `template.txt`. The gates read those engine binaries and the `bin/GodotSharp`
  beside them in place
  (`gates/_godot_fork.sh` owns those names). On stock MSYS/Git-Bash `ln -s`
  **copies** unless the shell has both a winsymlinks mode and the privilege to
  link, and the resulting copy fails either loudly or, worse, quietly.
- **Developer loop** (no editor rebuild in the common case): change dn2cpp
  runtime or transpiler → `dist/package-toolchain.sh --layout-only` → re-export
  in the built fork editor with the setting pointing at the layout dir. Changing
  GodotTools C# → re-run `build_assemblies.py`. Changing engine C++ → scons.

Gates, all in the dn2cpp repo:

- `gates/setup-godot-fork.sh` — sibling of `gates/setup-godot-dotnet.sh`: verify
  fork base-ancestry and the ABI fingerprint, then reuse or rebuild each engine
  artifact from its content provenance; provide editor, glue and assemblies,
  plus the macOS/Linux host template; install the toolchain bundle
  into `bin/GodotSharp/Dn2Cpp/`; assemble `~/.cache/dn2cpp-godot-fork`. It
  carries **one arm per host OS whose engine it can build** (macOS, Windows, Linux),
  refuses an unported host up front rather than deep into a scons run, and
  stages the macOS/Linux desktop template in the shape that host's exporter
  reads. Windows instead verifies and uses the matching official .NET templates
  from Godot's standard user directory. Host-shaped seams live in one file,
  `gates/_godot_fork.sh`.
- `gates/build-and-run-godot-editor-export.sh` — the desktop E2E gate: package
  the toolchain from the working tree, install into the fork cache, headless
  export of `samples/godot-dotnet/EditorExportSample/` with
  `dotnet/export_backend = dn2cpp`, run the exported game under a watchdog,
  assert a handshake marker and exit 0. Skips green when the fork cache is
  absent; runs in the serial Godot phase. It covers the host-compiled
  desktop targets, selecting off `$DN2CPP_OS` the preset, the template artifact
  and the exported layout.
- `gates/build-and-run-godot-editor-export-ios.sh`, `-android.sh`, `-web.sh` —
  the same shape per cross-compiled target, each with its own setup aid
  (`gates/setup-godot-fork-ios.sh`, `gates/setup-android-export.sh`,
  `gates/setup-godot-fork-web.sh`).
- `gates/build-and-run-godot-editor-export-web-hermetic.sh` — the Web export on a
  machine synthesized without any of what the bundle carries: no Emscripten SDK,
  no cmake, no ninja and no node on `PATH`, no `EM_*` in the environment, and the
  bundle's own copies read-only across the export. Only dotnet is left, which is
  the whole claim — everything the export links through comes out of the bundle.
  Every other Web assertion is blind to which SDK and which cmake compiled the
  artifacts, so this is the only one a bundle shipping neither, or a baked cache
  short a variant the export resolves, can fail. It is also the only oracle for
  the agreement between `dist/buildtools-trim.txt` and the fork's
  `Dn2CppToolchain.IsBuildToolsLayout`: an over-trim leaves a staged tree the
  editor refuses, and nothing that reads one tree alone can see it.

## 6. Scope and status

Delivered: the toolchain bundle and its `manifest.json` contract; the fork's
`--bundle-dn2cpp` install path, toolchain resolver and override setting; the
`dotnet/export_backend` option and `Dn2CppExporter`; the headless E2E gates; the
per-axis prebuilt runtime cache; the work-dir layout generation and log
retention; the macOS, Windows, iOS, Android and Web targets; and the
distributable build — the editor `.app` and Web-template release assets and the
release script that publishes them (§11).

Remaining work is tracked in GitHub Issues, including notarization and the
hardened-runtime entitlements audit for an editor that spawns a host `clang++`
from outside the `.app` and cmake, ninja and Emscripten's clang from inside it.

## 7. Re-pin procedure (when moving the drop-in/fork base)

1. Check out the new commit in the pristine clone and re-run
   `gates/setup-godot-dotnet.sh`. **Nothing has to be deleted by hand**: every
   step of both setup aids is keyed on the tree it built from, so a checkout is
   enough and each product rebuilds itself. Preserve that when adding a step. A
   step keyed on *its product existing* leaves the artifact at the old base
   while the pin file names the new one, and the cache then lies about which
   commit it describes — the one thing the ABI tripwire cannot catch, since it
   fingerprints sources, not binaries.

   | product | key |
   |---------|-----|
   | the clone's editor + desktop release template (`gates/setup-godot-dotnet.sh` steps 1, 4) | the binary's OWN `--version` commit. No stamp: a build cannot forge what it stamps into itself |
   | that clone's glue and assemblies + feed (steps 2, 3) | `clone_tree_hash` (pin plus working-tree dirt), stamped in the gitignored `…/Generated/GeneratedIncludes.props.clone-hash` and `bin/GodotSharp/.clone-hash` |
   | the fork's editor, plus the macOS/Linux release template (`gates/setup-godot-fork.sh` steps 1, 5) | `godot_fork_engine_hash`, stamped `<binary>.engine-hash` |
   | the fork's mono glue (step 2) | the same engine hash — the glue is the editor's output |
   | the fork's assemblies + feed + toolchain (step 4) | `godot_fork_tools_hash` over the managed trees `build_assemblies.py` compiles |
   | the fork's macOS/Linux desktop export template (step 5) | `<template>.provenance`, `godot_fork_engine_provenance` |
   | the fork's iOS simulator library (`gates/setup-godot-fork-ios.sh` step 3) | `<library>.provenance`, `godot_fork_engine_provenance` plus the complete SCons argument vector |

   The fork-built template archives rebuild themselves too
   and need no `FORCE=1` to notice a re-pin: each carries the same
   `<template>.provenance` stamp, the bake's skip reads it, and the consuming
   gates refuse a template stamped with another engine. The iOS aid also keys
   its intermediate simulator library on that engine provenance, so it cannot
   splice a library retained from the preceding pin into the rebuilt zip. They
   are separate aids, so re-run all three after a re-pin:

   ```
   ./gates/setup-godot-fork-web.sh            # web_template.zip + web_template_debug.zip
   CRI=1 ./gates/setup-godot-fork-web.sh      # web_template_cri.zip + web_template_cri_debug.zip
   ./gates/setup-godot-fork-ios.sh            # ios_template.zip
   ```

   A template baked before that stamp existed is **unstamped**, and unstamped is
   refused rather than warned about (reasoning at `godot_fork_template_check`).
   The same rule governs the two glue stamps and the `.clone-hash` one: the
   first run after a stamp is introduced regenerates rather than skips, whatever
   the pin did. That run costs a glue regeneration and a `build_assemblies.py`
   run — minutes, not the tens of minutes a scons step would be, since the
   binaries answer for themselves and never re-scons.

   `cri_main_libs` needs nothing (a `CRI=1` run re-stages it unconditionally),
   and `bin-cache/` cannot go stale, being keyed on the engine tree hash.
2. Diff all three fingerprinted ABI surfaces (`runtime_interop.cpp` callback
   block, `ManagedCallbacks.cs`, and `NativeFuncs.cs`) against the old pin. If
   unchanged, the fingerprint in the selected ABI file
   stays; if changed, re-audit the emitted `godotsharp_game_main_init` and
   re-freeze.
3. Update the selected pin and profile in `gates/_godot_release.sh`, rebase
   the corresponding fork branch, rebuild its cache, and re-run all Godot gates.

### Ordinary fork updates are not a procedure

The list above is for moving the *base*. A GodotTools edit, or a rebase onto the
same base with unchanged engine sources, needs no separate cache procedure:
`gates/pre-merge.sh` asks `godot_fork_cache_fresh` (`gates/_godot_fork.sh`)
before its suites and refreshes the desktop cache and stock Web pair
when a stamp disagrees. It also refreshes the CRI Web pair when the proprietary
CRI SDK is installed; absent SDKs leave CRI gates as reported skips.
An engine edit also makes the iOS template stale. That repair stays manual
because it consumes Xcode and an official templates archive. When Xcode gates
are selected, pre-merge refuses before its suites and names
`gates/setup-godot-fork-ios.sh` rather than discovering the stale template
inside an iOS gate. Without Xcode, pre-merge excludes those gates and records
the exclusion in its receipt. `--require-xcode` selects them even on a host
without Xcode, where missing prerequisites remain red at the verdict.

That predicate is also what makes forgetting *impossible* rather than merely
unnecessary. `godot_fork_preflight` runs it inside every export gate, live and
upstream of `gate_cache_check`, so a stale cache fails there with the
disagreeing stamp named. Without it the gates read `Tools/GodotTools.dll` as
their subject *and* hash that same DLL into their key, so an uncompiled
GodotTools edit moves no key and the suite replays a warm green over the old
exporter.

## 8. Risks

- **Export-time compile latency** — a full runtime plus third_party build is
  minutes; mitigated by the per-axis prebuilt cache (§4) and the persistent
  per-project build dir.
- **.NET SDK still required** on the export machine, for the IL build.
- **Arbitrary game IL** may hit unimplemented dn2cpp surface; the backend is
  opt-in, and error surfacing is a first-class requirement.
- **macOS universal / cross-arch** presets are refused, and a macOS preset that
  selects `arm64` finds no template binary in upstream's archive — it carries
  only `godot_macos_<cfg>.universal`, and the exporter picks by exact name. The
  release therefore ships a fork-built arm64 template pair
  (`dist/package-macos-template.sh`). `binary_format/architecture` is
  `PROPERTY_USAGE_STORAGE` on macOS alone, so it is settable only by editing
  `export_presets.cfg`. lipo of two dn2cpp builds into a universal game remains
  future work.
- **The Linux editor is x86_64 only, with Ubuntu 24.04 LTS as its floor.**
  `dist/package-editor-linux.sh` builds on that release alone and refuses any
  x86_64 ELF file in the archive that needs a glibc newer than its 2.39. The
  archive carries only the Release desktop template, which a Linux preset names
  as its custom Release template.
- **macOS hardened runtime** — the shipped `.app` is ad-hoc signed with the
  hardened runtime *off*, so a first launch needs the quarantine attribute
  cleared. Notarizing means turning it on, and that is the point at which the
  fork's `editor.entitlements` has to be re-audited against an editor that spawns
  a host `clang++` from outside the bundle and cmake, ninja and Emscripten's
  clang from inside it. The inside half is the easier one for Gatekeeper and the
  stricter one for the packager: a child of the `.app` needs no
  `disable-library-validation` for its own sake, but every Mach-O the bundle
  carries is part of the notarized payload and needs the same identity and
  `--options runtime`.

## 9. Known pitfall: an export can silently drop C# [Signal] scene connections

**The failure.** An export drops every scene connection whose signal is
declared as a C# `[Signal]`. No export error, no warning; the shipped game never
fires that callback. Connections from native engine signals (`timeout`,
`body_entered`, …) survive, which makes the loss easy to misread as a runtime
dispatch bug.

**The cause.** With `editor/export/convert_text_resources_to_binary` on (the
default), the TSCN-to-SCN conversion is not a data-level transform: the platform
exporter **instantiates every scene in the editor and re-packs it**
(`EditorExportPlatform::_export_customize` in
`editor/export/editor_export_platform.cpp`). Re-packing collects the *live*
connections, and a connection is live only if `Object::connect` succeeded at
instantiation — which for a C# `[Signal]` requires the editor's .NET side to
have the **game assembly loaded**, since the script's signal list comes from
`ScriptManagerBridge`. An editor that never loaded it cannot resolve the signal,
the connect fails, and the re-packed `.scn` ships without the connection.

**When it bites.** Nothing on the export path builds. `EditorNode::call_build()`
is reached only from `EditorRunBar` (Play), the Build button calls
`BuildManager.BuildProjectBlocking` directly, and `editor_export_platform.cpp`
has no build hook and no headless/GUI branch. So a **GUI** export bites too, the
first time a freshly opened project is exported before ever pressing Play or
Build — not just a headless/CI export on a checkout with no
`.godot/mono/temp/bin/Debug`.

**The trap that survives a rebuild.** `_export_customize()` caches its converted
scene on disk under `res://.godot/exported/<config-hash>/`, keyed on the
`.tscn`'s mtime with an MD5 of the `.tscn` + `.import` as the fallback. The key
says nothing about whether the assembly was loaded, so building and exporting
again **reuses the cached broken `.scn`** — the scene is never re-instantiated,
and the failure looks immune to an otherwise-correct rebuild.

**Remedies, in order of preference:**

1. Run `dotnet build <project>.csproj` in Debug — the editor's expected config —
   **before the first export of a session** (Play once also loads it). The
   editor then loads the assembly from `.godot/mono/temp/bin/Debug`, resolves
   the `[Signal]`s, and the connections survive conversion.
2. If a broken conversion is already cached — a rebuild and re-export changed
   nothing — delete `<project>/.godot/exported/` and export again. Touching the
   `.tscn` is not enough: the mtime miss falls through to the MD5, which still
   matches.
3. Set `editor/export/convert_text_resources_to_binary=false` in
   `project.godot`. Scenes ship as text and are never instantiate-re-packed, at
   the cost of pck size and text-parse load time. This is the only option for an
   arrangement that cannot build the assembly at all.

**Gate blind spot.** No editor-export gate catches a regression of this class:
`EditorExportSample`'s `main.tscn` has a single node and no editor-wired C#
`[Signal]` connection, and the gates run a bare `--import` / `--export-release`
with no Debug build. Closing it means adding a second scripted node declaring a
`[Signal]`, wiring it to a root handler through the editor, having the handler
flip a flag the probe prints as a marker, adding a `dotnet build -c Debug`
before the import, and asserting the marker. The sample is shared by the macOS,
iOS and Android export gates, so any such closure must be re-verified there too.

## 10. The Web lane (WebAssembly / Emscripten)

Godot 4 does not support C# on the Web at all: a mono-enabled editor refuses
every Web export outright. dn2cpp closes that hole with the same drop-in the
other platforms use.

### The Web load path

1. The game is transpiled to C++ and compiled by Emscripten into a WebAssembly
   **side module**, staged as **`libdn2cpp.wasm`**, independent of the project name.
2. The C# export plugin hands it to the platform exporter with
   `AddSharedObject`. The Web exporter copies every shared object **flat beside
   `index.html`** — it takes `.get_file()`, so the
   `data_<proj>_<platform>_<arch>` sub-directory every other platform uses is
   ignored here — and lists it in the generated HTML's config under
   `gdextensionLibs`.
3. `platform/web/js/engine/config.js` turns that list into Emscripten's
   `Module.dynamicLibraries`, which the loader preloads **before `main()` runs**.
4. At startup `GDMono` finds no hostfxr and no coreclr and falls through to
   `try_load_native_aot_library()`, which opens `libdn2cpp.wasm` by its bare
   name in Emscripten's preloaded library registry, without a filesystem lookup.

Give each exported C# game its own directory, even without compression:
every page loads its game code from the adjacent `libdn2cpp.wasm`.

### What the fork must change (three engine files, none of them the ABI)

| file | change | why |
|---|---|---|
| `platform/web/detect.py` | `get_flags()` gains `"supported": ["mono"]` | Without it `modules/mono/config.py` exits outright. The C# module had never been compiled for wasm32. |
| `platform/web/export/export_plugin.cpp` | the `#ifdef MODULE_MONO_ENABLED` refusal in `has_valid_export_configuration` becomes a warning | It refused *every* Web export from a mono editor, a GDScript project included. Editor-only validation; not in the template binary. |
| `modules/mono/mono_gd/gd_mono.cpp` | the Web load uses `libdn2cpp.wasm` and skips the assemblies-directory check | The loader registers the game side module by filename; no such directory exists on the Web. |

None of these touch the ABI no-touch list (§1), and the Web gate re-asserts the
fingerprints — this being the only lane that changes engine C++ makes that
assertion more important here, not less.

### The template must be baked, and three of its flags are not negotiable

Upstream ships no C#-capable Web template and cannot, so
`gates/setup-godot-fork-web.sh` bakes Release and Debug configurations from the
fork. Both use the same required linking model:

- **`dlink_enabled=yes`** — the game is a side module; a stock Web build's
  `dlopen` is an Emscripten stub returning `NULL`. (With dlink the engine is
  itself a side module, `godot.side.wasm`, under a thin `MAIN_MODULE` runtime.)
- **`threads=no`** — the drop-in is built without `-pthread`, and Emscripten
  refuses to load a non-pthread side module into a pthread main module.
- **`disable_exceptions=no` plus `-fwasm-exceptions`** — a .NET-semantics
  runtime cannot drop C++ exceptions; that is how a managed `throw` is
  implemented. Under Emscripten dynamic linking the exception **tag** is defined
  and exported by the MAIN module and *imported* by every side module, so the
  engine must carry it or the drop-in cannot be instantiated. Godot's default is
  `-fno-exceptions`, which defines no tag.

The setup script asserts each of these on the produced zip rather than trusting
the command line, and stamps the `emcc` version beside it: a side module and the
main module must agree on the EH flavour, `WASM_BIGINT` and the dylink ABI, and
nothing else pins that. The stamp is written by the **build** and copied at
publish, never re-derived from the running shell, and is read back as a skip
condition so an unstamped or differently stamped zip is relinked.

### Carve-outs (state them; do not discover them)

- **The GC is real.** The Web build runs the same vendored Boehm GC as native,
  default-on. Conservative scanning is sound on wasm through Binaryen's
  SpillPointers link pass (`-sBINARYEN_EXTRA_PASSES=--spill-pointers`), which
  spills pointer-typed wasm locals to linear memory; static-data roots come from
  the emitter-stamped `dn2cpp_roots` section, since bdwgc's EMSCRIPTEN arm
  registers an empty static-data range. The collector is single-threaded (no
  `GC_THREADS`), incremental mode is forced off (no page-protection VDB), and
  finalizers drain manually (no finalizer thread). `DN2CPP_NO_GC=1` and
  `-DDN2CPP_USE_GC=OFF` remain the calloc escape hatch. Neither the environment
  override nor `--dn2cpp-gc-incremental` can enable incremental mode here.
- **There are no threads.** `Task.Run`, `Thread` and `Timer` throw.
- **`System.Net.Http` has no transport.** A browser has no TCP socket layer, so
  `DN2CPP_USE_CURL` — on by default everywhere else — is forced off on this arm
  whatever the caller passed. `HttpClient` still links: the Emscripten fallback
  arm of `runtime/core/intrinsics/dn2cpp_http2_stream.cpp` defines the whole
  `dn2cpp_http2_call_*` surface and fails every call with a message naming the
  platform, surfacing as a catchable `HttpRequestException`, so one feature
  degrades instead of the export being unbuildable. The thread carve-out is hit
  first for an async send, so a Web build uses the synchronous `Send`.
- **Godot restores its user-data mount from IndexedDB before game startup.**
  Use `OS.GetUserDataDir()` or `ProjectSettings.GlobalizePath("user://")`
  for `System.IO` paths. The drop-in reports changes under `/userfs` through
  `JavaScriptBridge.force_fs_sync`. Godot batches these with its own writes
  and waits for an active sync before starting another. A file close or
  `FileStream.Flush(true)` can return before the browser commits the data.
  With browser storage disabled, the files last for the page session.
  Emscripten's `IDBFS.reconcile` compares modification times at millisecond
  precision. Replacing a stored file with another carrying the same modification
  time can leave the old contents in IndexedDB after a sync. Changing only the
  Unix mode, including toggling `FileAttributes.ReadOnly`, leaves that time
  unchanged, so IDBFS can skip the update. During restore, IDBFS follows each
  symlink to apply its metadata. A dangling link or one restored before its
  target can cause the mount restore to fail.
- **The Web target implements part of `libSystem.Native`.** Lowering a P/Invoke is
  target-neutral, so an omitted PAL symbol is still called; on a side module that
  is a wasm IMPORT rather than a link error, and it throws
  `TypeError: resolved is not a function` at the first call, naming a function
  index. Nothing upstream sees it — which is why the two Web export gates assert
  the drop-in's whole import closure against the exported main module and glue,
  and why `gates/build-and-run-wasm-console.sh` carries the clock section: that
  axis links an executable, where the same gap is a named wasm-ld failure.
- The publish uses the **host RID**, never `browser-wasm`: dn2cpp consumes only
  IL, and a `browser-wasm` publish would demand the `wasm-tools` workload and a
  Mono-flavoured CoreLib, changing the very IL we transpile. The RID is a
  publish-only key; every name the engine reads is built from `arch` (`wasm32`).

### Export size settings and Web imports

`Dn2CppExporter.BuildDropIn` adds `--direct-pinvoke '*'` for Web because an
Emscripten side module has no general-purpose OS loader; imports must remain
visible to wasm-ld. Reflection and Godot-class trimming use the common export
preset settings above. They reduce pointer-bearing metadata and wrapper code;
the Web relocation splitter keeps data-relocation functions within the engine's
function-size limit.

ILDiet also trims unused GodotSharp wrappers and project script types by default
for `--dotnet-module`. The exporter supplies `--project-root`, so script roots
include all scenes and resources, autoloads, static GDScript references and UIDs.
Uncompressed binary resources contribute their dependency tables, including
image resources; compressed or unknown resources conservatively retain the
project's scripts and report why. SDK registration attributes are filtered to
the surviving scripts. Engine constructor keys remain present, with removed
wrappers redirected to their nearest retained ancestors. Dynamic concrete type
names require preservation or `--godot-class-root`.

The later `--trim-godot-classes` pass follows the actual constructed type even
when ILDiet has already redirected a factory, and can redirect it again while
preserving its registration key. ILDiet's availability and rewrite result do
not change the export options or the rules governing later optimization.
Copy-all DLL output retains its original registration metadata. Different managed inputs
may produce different generated code and sizes; neither path guarantees a smaller result
for every input.

Unused code still disappears through ordinary reachability, and manifest-resource
blobs are automatically omitted unless an emitted body reads manifest resources
(`Compilation.ManifestResourcesUsed`). Resource blobs contain no relocations;
only their table entries contribute pointers. The Godot closure's omission is
checked by `gates/build-and-run-godot-dotnet-wasm.sh`.

Explicit resource removal (`--no-manifest-resources <Assembly>`) and its
`--manifest-resource-root <name>` keep-list remain project choices supplied
through `dotnet/dn2cpp/extra_transpile_args`, as does forced method removal through
`--cut`. A manifest read can retain blobs from every loaded module. When opting
into explicit resource removal, supply keep rules for resources needed by
dynamic lookups.

Web presets expose `dotnet/dn2cpp/wasm_optimization_level` as O1, O2 and O3,
defaulting to O2, including when the key is absent. It controls wasm-opt's
optimization after GC pointer spilling; C++ compilation keeps its own settings.
The exporter passes `DN2CPP_WASM_OPTIMIZATION_LEVEL` on every Web configure so a
later default export resets a previously selected level in the persistent CMake
cache. CMake accepts only `1`, `2` or `3` and defaults to `2` for direct builds.
Every level retains `--flatten`, `--spill-pointers` and the side-module
`local-cse` exclusion.
The selected toolchain bundle must support `DN2CPP_WASM_OPTIMIZATION_LEVEL`;
updating the editor alone does not update a separately configured toolchain.

The shipped Godot Web templates require fixed-width Wasm SIMD. The game
module therefore defaults to `-msimd128` in both Debug and Release, including
when it imports a packaged runtime. For a custom scalar Web template, configure
the game's runtime and generated code with `-DDN2CPP_WASM_SIMD=OFF`; a SIMD
prebuilt cannot be reused for that configure. This is a CMake setting, not an
export preset option. Standalone Wasm console builds still default to scalar.

Web diagnostic symbols are a separate, link-only lever. The Web export option
`dotnet/dn2cpp/keep_symbols` defaults to `false`; when enabled,
`Dn2CppExporter.BuildDropIn` appends `-g2` to `DN2CPP_APP_LINK_FLAGS`, after any
project-declared `dotnet/dn2cpp/extra_link_flags`. This keeps the wasm name
section so browser stack traces can show generated managed function names, at
the cost of a larger side module. The complete effective flag string is passed
on every configure, including the empty/default form, because the CMake build
directory persists and an earlier enabled export must not leak `-g2` into a
later disabled one.

This option is Web-only and independent of Godot's debug/release export choice
(`--export-debug` versus `--export-release`). It does not change
`DN2CPP_STRIP` or `DN2CPP_DEAD_STRIP`: both already exclude Emscripten, which
has no native symbol table to strip here. `SIDE_MODULE=2` and its dead-code
elimination remain enabled; only names for the functions that survive the link
are retained.

### Initial memory

Web presets using the dn2cpp backend also offer the boolean
`dotnet/dn2cpp/override_initial_memory`, default `false`, and, shown only while
it is enabled, `dotnet/dn2cpp/initial_memory_mb`, in MiB as Emscripten counts
memory. Disabled, including for presets without the keys, the export leaves the
template's main module untouched and the page starts with the template's own
initial memory. Enabled, `_ExportEnd` runs
`dn2cpp --set-wasm-initial-memory <basename>.wasm <MiB>` on the exported main
module before the import-closure check, and a refusal fails the export.

The template's main module defines its memory, and its glue adopts the
instance's exported memory, so the memory section's minimum is the entire
initial size. The command rewrites only that field and keeps every other byte;
a value equal to the current minimum leaves the file byte-identical. It accepts
values from the main module's own declared initial size to its declared
maximum. The editor's slider spans the distributed templates' range, and the
command checks a custom template against its own limits. A main module that
imports its memory, or defines a shared or 64-bit one, is refused. The maximum
never changes, so runtime memory growth is unaffected, and side modules, which
import their memory, are never touched.

### Upgrading a project that exported for Web before the GC change

The exporter no longer forces `-DDN2CPP_USE_GC=OFF` for Web; Web takes the CMake
default (`ON`) like every other platform. But the exporter reuses a **persistent
CMake build directory**, and CMake never resets a cached variable to its
default: a project that exported for Web before this change carries
`DN2CPP_USE_GC:BOOL=OFF` in that directory's `CMakeCache.txt` forever and keeps
building the calloc drop-in with no error. The one-time remedy is deleting
`.godot/mono/dn2cpp/build/`. A fresh export needs nothing.

The same shape applies to `DN2CPP_USE_CURL` on **every** platform: it defaulted
`OFF` until the HTTPS work landed, so an older build directory keeps building a
curl-less runtime unless the configure passes the option explicitly. Same
remedy, but this one is loud — an export whose game touches `HttpClient` fails
at link naming `dn2cpp_http2_call_open` rather than shipping.

## 11. Distributing the fork

This section is why the pieces are shaped as they are; the order to run them in,
host by host, is `docs/RELEASE.md` (`docs/RELEASE.ja.md` translates it) and is
not repeated here. What a *downloader* does with the result is
`docs/EDITOR-GUIDE.ja.md`, which the release notes link at a fixed commit rather
than restating each time.

A release carries one asset per row below, each with its own packaging script and
a `*.metadata` file beside it:

| asset | script |
|-------|--------|
| the macOS editor `.app`, zipped | `dist/package-editor-macos.sh` |
| the Windows editor (x86_64), zipped | `dist/package-editor-windows.sh` |
| the Linux editor (x86_64), as a `tar.gz` | `dist/package-editor-linux.sh` |
| the Web release/debug export templates, bundled | `dist/package-web-template.sh` |
| the macOS arm64 Release/Debug export templates in one ZIP | `dist/package-macos-template.sh` |

`dist/release-github.sh` turns a finished asset directory into an annotated tag
and a draft GitHub release, rendering `dist/release-notes-template.md` from that
metadata. Everything it publishes is checked against the tree first — the fork
commit the editor was built from, its ancestry on the remote branch, the same
ancestry for the `dn2cpp_commit` the notes link a repository beside, the hashes,
and that the assets name one engine and one dn2cpp. That last one is a demand on
the packaging hosts rather than a discovery: each names the commit it is cutting
from (`--dn2cpp-commit`) and refuses a tree that is not it.

An editor can only be packaged on the platform it runs on, so the lane set is an
argument (`--lane`) rather than a constant: a host cuts the lanes it can bake and
declares the rest with `--uploaded-lane`, re-entering the same script against the
same tag. **Declaring a lane uploaded subtracts the upload and the demand that
its asset sit in the asset directory, but preserves the release contract.** The
bytes are checked against the digest GitHub serves and the lane's
`SHA256SUMS.txt` row. The full metadata schema remains required, and applicable
integrity and cross-lane checks still run. Only the provenance values retained
in the public notes are checked against the body already on the draft; schema
records such as an editor `--version` string or toolchain content hash remain in
metadata without requiring a public-body witness.

- **The macOS pair uses the fork's engine.** A runtime fix outside `editor/`
  and `platform/web/` also has to reach macOS games. Both arm64 modes carry the
  existing engine build stamps; the packaged binaries must report a build
  from the same engine sources. The release validator compares the pair's
  metadata against the other lanes and the fork tag. The normal gate keeps
  its Release-only ZIP; packaging smoke uses the distributed pair instead.
- **The GodotSharp payload lives in `Contents/Resources/GodotSharp`, and
  `Contents/MacOS/GodotSharp` is a relative symlink to it.** `codesign` treats
  everything under `Contents/MacOS/` as nested code and refuses to seal a bundle
  holding a managed `.dll` there; signing the assemblies individually would
  append bytes to them, and `--deep` signing is deprecated. The symlink leaves
  both existing resolvers — `godotsharp_dirs.cpp`'s `exe_dir/GodotSharp` and the
  gates' `FORK_GODOTSHARP` — reading the payload where they already look, which
  is what lets `--smoke` drive the editor-export gates against the assembled
  `.app` unmodified.
- **Signing is ad-hoc, no hardened runtime, no notarization**: nested Mach-O
  images first, the bundle last; `--deep` is for verification only. Strip
  extended attributes (`com.apple.provenance`) and `.DS_Store` / `._*` residue
  first, or the seal fails on them.
- **The smoke runs before signing**, because staging the toolchain writes inside
  the bundle and would break a seal already applied.
- **Archive with `ditto -c -k --sequesterRsrc --keepParent`.** `zip` drops
  permissions, extended attributes and symlinks, and the signature then fails to
  verify after extraction — so the run unpacks its own zip and re-verifies.
- **The Windows package puts `GodotSharp/` beside the `.exe` as a real tree, and
  holds no link at all.** Nothing here forces the macOS indirection, and MSYS
  `ln -s` silently *copies* without a `winsymlinks` mode and the privilege to
  create one — a copy is a snapshot of the tree the staging step rewrites.
- **Windows uses the official Godot .NET export templates.** The dn2cpp drop-in
  implements the same game-entry ABI as NativeAOT, so the matching upstream
  template can load it without carrying fork engine code in the game binary.
- **The Windows archiver is Python's `zipfile`.** Neither `zip` nor `7z` can be
  assumed on a Windows host, and PowerShell 5.1's `Compress-Archive` writes `\`
  as the entry separator, which other extractors read as one file name. Sorting
  the walk and fixing the timestamps also makes the asset a pure function of the
  staged tree — one input tree, one sha256, which `ditto` does not give.
- **The Windows editor is unsigned**, so SmartScreen reports an unknown
  publisher. `SHA256SUMS.txt` and the package's own `RELEASE.txt` are the
  identity it ships with instead.
- **`RELEASE.txt` is where the `.app` has its `DN2CPP*` `Info.plist` keys.** The
  PE VERSIONINFO stays as the linker wrote it: the editor's `.engine-hash` stamp
  is taken over the bytes in the fork's `bin/`, and rewriting a resource would
  make the shipped image differ from the one that stamp describes.
- **`.console.exe` is renamed together with the `.exe`, never apart.**
  `console_wrapper_windows.cpp` finds the GUI half by rewriting that suffix on
  its *own* module file name, so the pair follows any name both halves share.
- **The Windows round-trip compares the sha256 of every file in the unpacked
  archive against the staged tree.** It has no counterpart to the macOS run's
  "did `+x` survive" check: Windows takes executability from the extension.
- **A Windows layout carries `ref-posix/`, and the package checks for it.** Every
  cross-compiled export from a Windows host — Android, Web — is transpiled
  against the POSIX flavour of the CoreLib closure, which no macOS layout needs.
- **The Linux package is a `tar.gz`** because it must keep the executable modes
  of the editor, the template and `dn2cpp`; the packager unpacks its own
  archive, re-checks those modes, and runs the desktop export gate against the
  unpacked tree. Entry order, mtimes and owners are normalized and gzip omits
  its timestamp, so the asset is a function of the staged tree.
- **The engine fingerprint must not depend on the host that measured it.** One
  release names one engine tree, so the untracked leg of
  `godot_fork_engine_hash` hashes file by file: fed through `xargs`, an empty
  list still runs `shasum` on GNU and not on BSD, and one tree would then be able
  to produce two provenance strings.
- **Ship the Web template pair from the fork's artifact root, never its `bin/`**,
  where stock and CRI products can otherwise be confused. Each inner archive is
  checked for its stock flavor and non-negotiable flags; the Release and Debug
  archives must carry matching emcc/provenance and different hashes before they
  can become the one public bundle.
- **Cut the Web template pair before any editor.** Each selected template is
  the wasm main module and the drop-in the editor's bundled SDK compiles is a
  side module of it, so `dist/package-editor-macos.sh` refuses a bundle whose
  `emcc_version` is not the one the templates are stamped with — re-bake with
  `FORCE=1 gates/setup-godot-fork-web.sh` and re-cut when they disagree. The
  Linux editor records its bundle's version as `emcc` in its metadata, and
  `dist/release-github.sh` refuses it unless `web.metadata` agrees.
- **Web needs fork-built templates.** Web enables the mono module and dynamic
  loader for wasm32. Desktop and mobile exports can use stock Godot .NET
  templates of the same version, though the setup cache still stamps every
  selected development template against the fork's engine provenance.
- **A release is identified by the tag, the fork commit, the engine provenance
  and the dn2cpp commit — not by the toolchain's `content_hash`**, which moves
  between runs because the prebuilt rebuild is not bit-reproducible.
