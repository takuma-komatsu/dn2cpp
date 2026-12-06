# Experimental UnrealSharp integration

The integration keeps UnrealSharp's CLR and Hot Reload in Editor and Cook,
then compiles Game assemblies into a native library for distribution. The
experimental backend and pinned fork provide static assembly registration,
managed/native callbacks, wrapper and handle ownership, and UAT packaging.
Standalone contract probes and a real UE sample exercise these paths separately;
the validation section distinguishes their evidence.

The integration targets macOS arm64 Game Development and Shipping builds and
Android arm64-v8a Game Development APKs. Android Shipping has not been
validated. `UE_ROOT` identifies the installed engine.
Win64 x64 Game packaging targets UE 5.8.4. The ABI accepts UE `5.8.3` and
`5.8.4` and identifies upstream UnrealSharp commit
`8073a021ee0455669dfa735cc3326b55c34708f0`. The native ABI retains this upstream
identity; it is distinct from the integration commit selected by `prepare.sh`
in the [UnrealSharp-dn2cpp fork](https://github.com/takuma-komatsu/UnrealSharp-dn2cpp).
Changing the ABI baseline requires an audit and rerunning both the CLR baseline
and native game validation.

## Prepare the plugin

Build the Release CLI and clone the pinned UnrealSharp integration:

```bash
dotnet build src/Dn2Cpp.Cli -c Release
integrations/unrealsharp/prepare.sh /path/to/Game/Plugins/UnrealSharp
integrations/unrealsharp/check-abi.sh /path/to/Game/Plugins/UnrealSharp
```

The prepare script clones the fork and checks out integration commit
[`37be8ace2ec870a71bc02503ef2ac69d271f4e90`](https://github.com/takuma-komatsu/UnrealSharp-dn2cpp/commit/37be8ace2ec870a71bc02503ef2ac69d271f4e90)
in detached HEAD state. It refuses an existing destination and applies no local
patches. Plugin implementation changes belong in the fork; this repository owns
the backend, native ABI contract, packaging helper, and verification probes.
The plugin checkout stays separate from UE. Follow UnrealSharp's normal setup
to build the C++ project and generate bindings. Game IL must use Game bindings;
Editor bindings are not a substitute.

The ABI probe first requires identical fork/runtime native ABI headers, then
extracts the fork's native initialization-result declaration,
checks its layout against the managed UTF-8 buffer declaration, and verifies the
delegate callback return type and shared callback-table storage across native
libraries. It uses CMake/Ninja without linking UE. It does
not replace a CLR initialization success/failure test inside the engine.

## Backend contract

`--unrealsharp` selects `Dn2Cpp.UnrealSharp`; it is mutually exclusive with the
Godot backends. Supply each UnrealSharp load-order manifest through repeatable
`--unrealsharp-load-order <file>` arguments. Manifests use the existing
`Priority`, `Collectible`, and `LoadOrder` format. Native images have a fixed
assembly set, so collectibility does not enable unload or runtime DLL loading.

Files are ordered by descending priority and then ordinal filename. Names in
each file retain their order. Duplicate or missing assemblies, an omitted input
assembly, and omitted module-initializer assemblies are rejected. The assembly
reference closure must be supplied at transpile time. Reflection stripping and
hot-update images are rejected for this backend.

The external ABI is declared in
`runtime/unrealsharp/dn2cpp_unrealsharp_abi.h`. Initialization validates the ABI
version, host structure size, compatibility pins, and callback table sizes
before entering managed code. The host owns callback storage until shutdown.
Strings crossing this ABI are UTF-8; export return values and `result.success`
are nonzero on success, with failure details in `result.error`.

Initialization installs the runtime and callback tables and prepares records
for the closed assembly set, then returns to UE so the manager can be created.
The host registers each baked assembly in order.
Registration marks its prepared record as loading, runs its module initializer, and then
completes module startup. Tick becomes available after registration finishes.
Required initializer exceptions fail registration; they do not publish a ready
runtime. Static constructors are not run in a global startup sweep.

Registration, tick, and shutdown belong to the initializing thread. Shutdown
stops lifecycle entry and permanently closes raw managed callback admission,
drains admitted callbacks before module cleanup, quiesces runtime workers, and releases handles only after quiescence succeeds. A cleanup failure
or timeout retains handles and the loaded image. The library
is process-lifetime state: reinitialization and native Hot Reload are unsupported.

The fork's managed branch replaces dynamic loading with a static registry,
constructs UObject wrappers on an existing uninitialized receiver, and retains
reflection invokers in place of runtime-generated function pointers. The backend
conservatively retains user code; it does not use cooked assets to trim types.

The native bootstrap does not apply the CLR host's `APP_CONTEXT_BASE_DIRECTORY`
override. `AppContext.BaseDirectory` currently follows the native executable
directory, rather than UnrealSharp's managed-library directory. Use UE path
APIs such as `UnrealSharp.Engine.Paths.ProjectDir()` for project paths; game
code depending on the CLR base-directory override needs adaptation. The pinned
UnrealSharp Game sources do not themselves read that override.

## Packaging path

Android packaging requires UE 5.8.3 with its Android Target Platform component,
Android SDK Platform 36, Build Tools 36.0.0, NDK r27c
(`27.2.12479018`), and JDK 17. Set `ANDROID_NDK_ROOT` to that NDK and
`JAVA_HOME` to JDK 17; NDK r30 beta is outside UE's accepted range, and JDK 27
fails the Gradle packaging step. The device gate
requires an authorized arm64 device visible to `adb`.

The fork defaults `PackagingBackend` to `Clr`. Native Game loading is selected
in the project's `Config/DefaultUnrealSharp.ini` before cooking:

```ini
[/Script/UnrealSharpCore.CSUnrealSharpSettings]
PackagingBackend=Dn2Cpp
```

Editor and Cook continue to use CLR. The fork's packaging command accepts
`-PackagingBackend=Dn2Cpp` and `-Dn2CppRoot=<dn2cpp checkout>`; `DN2CPP_ROOT`
provides the toolchain path when the editor launches packaging. The packaged
configuration must agree with the command selection. It builds Game IL
with the `DN2CPP` compilation branch and invokes
`integrations/unrealsharp/package-native.py`. Generated C++ and runtime code
build with CMake/Ninja, separately from UBT's plugin/game build. Native managed
intermediates are separate from CLR output. `StageUnrealSharp` defaults native
staging under the project's `Intermediate/UnrealSharp/NativeStage` tree; the
Android Development archive is at
`Intermediate/UnrealSharp/NativeStage/Android/Development`.
`-ArchiveDirectory` selects an explicit destination. Editor and Cook CLR files
remain available in the project.

On macOS, register the plugin automation scripts for the installed engine:

```bash
CMAKE_BUILD_PARALLEL_LEVEL=4 "$UE_ROOT/Engine/Build/BatchFiles/RunUAT.sh" \
  "-ScriptDir=$UNREALSHARP_PLUGIN/Build/Scripts" StageUnrealSharp \
  -Project=/absolute/path/to/Game.uproject -UETargetType=Game \
  -UEBuildConfig=Development -TargetPlatform=Mac -TargetArchitecture=arm64 \
  -PackagingBackend=Dn2Cpp "-Dn2CppRoot=$PWD" \
  -ArchiveDirectory=/absolute/path/to/clean/staged/project
```

### Windows x64 Development archive

Use UE 5.8.4 with the Win64 target platform, x64 MSVC tools, Windows SDK,
CMake, Ninja and Python. Install the .NET 10 SDK for UnrealSharp and .NET 11
for the dn2cpp Release CLI. The packager selects a separate .NET host for
dn2cpp if UAT provides an older one; set `DN2CPP_DOTNET` to an absolute
`dotnet.exe` path for a nonstandard installation. Prepare the plugin and set
`PackagingBackend=Dn2Cpp` before cooking. For the Minimal sample, work on a copy of the project and
copy `Script/ManagedMinimal/ManagedMinimal.csproj.template` to the same
path without `.template`.

Build the Game target for the Win64 bindings, then the Editor target for Cook.
Run these from the dn2cpp repository root in PowerShell, setting the three paths:

```powershell
$UE = 'C:\Path\To\UE_5.8'
$Project = 'C:\Path\To\Minimal\Minimal.uproject'
$Archive = 'C:\Path\To\Archive'
$Dn2Cpp = (Get-Location).Path
$Target = [IO.Path]::GetFileNameWithoutExtension($Project)
$Plugin = Join-Path (Split-Path -Parent $Project) 'Plugins\UnrealSharp'
$Batch = Join-Path $UE 'Engine\Build\BatchFiles'
$UAT = Join-Path $Batch 'RunUAT.bat'
$BuildFlags = @("-Project=$Project", '-UsePrecompiled', '-NoEngineChanges',
    '-NoHotReload', '-NoUBA', '-NoUBTMakefiles', '-SkipDeploy', '-architecture=x64')

& "$Batch\Build.bat" $Target Win64 Development @BuildFlags
& "$Batch\Build.bat" "${Target}Editor" Win64 Development @BuildFlags
```

Run the Cook commandlet directly. While holding the UAT mutex,
`BuildCookRun -cook` can wait for Cook, which launches an UnrealSharp managed
build that waits for the same mutex. Running Cook before UAT avoids that wait.
The following uses Minimal's entry map and Pak configuration; use the game's
own maps and archive format for other projects.

```powershell
$CookArgs = @($Project, '-run=Cook', '-Map=/Engine/Maps/Entry',
    '-TargetPlatform=Windows', '-unversioned', '-SkipZenStore', '-fileopenlog',
    '-stdout', '-CrashForUAT', '-unattended')
& "$UE\Engine\Binaries\Win64\UnrealEditor-Cmd.exe" @CookArgs
```

After Cook succeeds, stage and archive with UAT without invoking another cook
or build:

```powershell
$StageArgs = @("-project=$Project", '-noP4', '-unattended', '-utf8output',
    '-platform=Win64', '-targetplatform=Win64', '-clientconfig=Development',
    '-skipbuild', '-skipcook', '-stage', '-package', '-archive',
    "-archivedirectory=$Archive", '-pak', '-skipiostore')
& $UAT BuildCookRun @StageArgs
```

After archiving succeeds, run the fork's `PackageProject` command on the
archived game directory, not the outer archive directory or the source project.
This builds the .NET 10 Game IL, compiles it with dn2cpp, then stages
`Binaries/Win64/UnrealSharpGame.dll` and the load-order manifests under
`Binaries/Managed/net10.0`.

```powershell
$GameArchive = Join-Path $Archive "Windows\$Target"
$NativeArgs = @("-ScriptDir=$Plugin\Build\Scripts", "-ScriptsForProject=$Project",
    'PackageProject', "-Project=$Project", "-ArchiveDirectory=$GameArchive",
    '-UETargetType=Game', '-UEBuildConfig=Development', '-TargetPlatform=Win64',
    '-TargetArchitecture=x64', '-PackagingBackend=Dn2Cpp', "-Dn2CppRoot=$Dn2Cpp",
    '-utf8output')
& $UAT @NativeArgs
```

The Windows packager verifies the DLL's PE architecture and lifecycle exports.
Native UE DLLs are allowed; managed PE images and CLR runtime DLLs are not.
Run the packaged [Minimal game](../samples/unrealsharp/Minimal/README.md#windows-x64)
to verify the C# call and absence of a loaded CLR.

### Standalone staging helper

The staging helper can also be invoked with already generated Game IL:

```bash
python3 integrations/unrealsharp/package-native.py \
  --dn2cpp-root "$PWD" \
  --managed /path/to/Game/managed-output/net10.0 \
  --archive /path/to/clean/archive \
  --work /path/to/native-work \
  --unrealsharp-config /path/to/project/Config/DefaultUnrealSharp.ini \
  --configuration Development
```

`--platform` defaults to `Mac`. For Android, pass `--platform Android` and
`--archive /path/to/Game/Intermediate/UnrealSharp/NativeStage/Android/Development`
with `ANDROID_NDK_ROOT` set. The helper builds for `arm64-v8a`, API 26 and
`c++_static`. It verifies that the result is an AArch64 ELF shared object with
16 KiB `PT_LOAD` alignment, the UnrealSharp ABI exports, and only Android
system-library dependencies. It stages
`Binaries/Android/arm64-v8a/libUnrealSharpGame.so` and the load-order
manifests plus `UnrealSharpBuild.flag` under `Binaries/Managed/net10.0` in the
archive. The fork's Android UPL adds the `.so` to the APK's `lib/arm64-v8a`
directory. Its UFS receipt places the manifests and flag in packaged
`Content/Dn2Cpp/Managed/net10.0`, separate from the helper archive's source
paths and the Editor CLR files.

The helper rejects a CLR backend setting. Mac packaging also rejects DLLs and
CLR runtime libraries anywhere in the archive or enclosing application. Set
the backend before cooking; changing the source configuration does not rewrite
an existing cooked configuration. The Mac path requires a clean archive, builds
the native library, sets its install name, signs and verifies it, and stages the
library with load-order manifests. It
generates a fixed plugin manifest ahead of generated bindings and user modules;
the compiler and native loader receive the same ordered manifests. When
the destination is inside a Mac application, it re-signs and verifies the outer
application after writing the staged files. These native lanes do not stage managed execution DLLs or a CLR runtime.
The Mac and Android helpers reject non-system native dependencies rather
than copying them. On Mac, `--identity` or `DN2CPP_SIGN_IDENTITY` selects the signing
identity; the default is ad-hoc signing. The helper selects the macOS SDK and
compiler through `xcrun`, honoring explicit `SDKROOT` and
`CMAKE_CXX_COMPILER` overrides. Successful staging alone does not prove
that the app is relocatable, correctly bundled, or free of CLR loading.

The package smoke preserves the application's signed entitlements. For a
sandboxed app, it places child-written results and logs in a unique directory
inside that app's container and copies the evidence back to the requested
workspace directory, including after a failed process. Standard output remains
in the workspace. A sandbox file-access denial is not bypassed by removing the
entitlement.

## Verification and current limits

```bash
./gates/build-and-run-unrealsharp-bootstrap.sh
UE_ROOT=/path/to/UnrealEngine integrations/unrealsharp/check-json.sh /path/to/Game/Plugins/UnrealSharp
CONFIG=Debug ./gates/build-and-run-unrealsharp-bootstrap.sh
./gates/build-and-run-reflect-invoke.sh
python3 integrations/unrealsharp/test-package-native.py
python3 integrations/unrealsharp/check-storage-abi.py /path/to/Game/Plugins/UnrealSharp
python3 integrations/unrealsharp/check-project-outputs.py /path/to/Game/Plugins/UnrealSharp
python3 integrations/unrealsharp/test-smoke-sandbox.py
dotnet run --project integrations/unrealsharp/tests/UnrealSharpForkProbe.csproj \
  -p:UnrealSharpDir=/absolute/path/to/Game/Plugins/UnrealSharp
UE_ROOT=/path/to/UnrealEngine \
UNREALSHARP_PLUGIN=/path/to/UnrealSharp-dn2cpp \
ANDROID_NDK_ROOT=/path/to/android-sdk/ndk/27.2.12479018 \
JAVA_HOME=/path/to/jdk-17 \
./gates/run-unrealsharp-android-minimal.sh
```

Set `ANDROID_SERIAL` for the Android gate when multiple devices are attached.
The gate copies the [Minimal sample](../samples/unrealsharp/Minimal/README.md),
generates Android Game bindings, runs `StageUnrealSharp`, cooks and packages a
Development APK, then installs and launches it. It checks the APK for the
arm64 library and UFS manifest/flag, and rejects execution DLLs and CLR runtime
components. On the device it requires managed startup, a C# call returning
`42`, the absence of a loaded CLR image, no fatal error, and a continuing game
process. Its output and logcat evidence are under
`artifacts/unrealsharp-android-minimal` unless
`UNREALSHARP_ANDROID_RESULT_DIR` is set.

The fork probe compiles the actual fork handle registry and unmanaged
callbacks with minimal dependencies. It checks owner closure, strong and weak
retention, concurrent release, callback admission shutdown, and multicast
`Action` dispatch. The packaging test substitutes build/signing commands while
checking staging and signing order; it does not build a game.

The bootstrap gate uses explicitly named fixtures under `samples/unrealsharp`.
It validates lifecycle ordering, native callbacks, failure paths, compatibility
rejection, load-order validation, and behavior with ILDiet enabled and disabled.
The reflection gate compares existing-receiver constructors, exception
wrapping, direct delegates, and `DoNotWrapExceptions` against .NET.

The real [EngineSmoke](../samples/unrealsharp/EngineSmoke/README.md) uses
UHT-generated bindings, a managed Actor and component, and a saved Blueprint
subclass. Its BeginPlay override calls the managed parent and sets native hidden
state; a separate Blueprint event calls managed code. The fixture also covers
representative scalars, Unicode, names/text, structs and ref/out, containers,
class/interface/loaded soft references, UE single/multicast delegates, wrapper
identity and destruction, GC, async cancellation and thread transitions, and
registration across user assemblies. Matrix/storage ABI checks exercise native
argument passing, alignment and allocation.

| Real-engine check | Required evidence |
|---|---|
| CLR Editor scripting | Gameplay fixture and saved Blueprint/map creation. |
| CLR PIE | Play-session entry, automatic managed BeginPlay, Blueprint override/call and PIE exit. |
| CLR cooked Development | Deterministic gameplay artifact from the self-contained baseline. |
| Mac native cooked Development and Shipping | The same gameplay results in signed sandboxed apps, with CLR absent. |
| Android native cooked Development | Minimal managed startup and C# result `42` in an APK on a device, with no loaded CLR image. |
| Win64 native cooked Development | Packaged x64 Minimal reports managed startup and C# result `42`; the running process loads the staged native DLL and no CLR. |
| Mac native shutdown | Reverse module shutdown, pending-worker completion with live handles, and harmless foreign callback arrival after shutdown. |
| Mac native ILDiet disabled | Gameplay, lifecycle and shutdown artifact parity with the enabled image. |
| Mac native Development and Shipping relocation | Gameplay and shutdown results from moved applications. |
| Mac signed native startup failures | Explicit diagnostics for missing-library and incompatible-ABI fixtures. |

Each runtime gate requires both process success and its deterministic artifacts.
The native package checks preserve signed sandbox entitlements. Shipping CLR
is not part of the baseline matrix. The incompatible-library package test uses
a deliberately failing ABI fixture; actual backend ABI rejection is also checked
by the standalone host gate.

The interface fixture uses Blueprint events; the pinned upstream callable-only
interface route remains unsupported. Soft-reference checks use loaded objects
and do not establish asynchronous loading of unloaded cooked assets.

The Mac package gate scans staged files for managed execution DLLs and CLR
runtime components, and the running sample checks loaded images. The Android
gate inspects APK ZIP entries and packaged Pak contents with `UnrealPak -List`,
then checks the running process. The Win64 Minimal check also verifies that
the process loads the archived `UnrealSharpGame.dll`, not a DLL from the
development tree. The Android and Win64 Minimal checks cover the Development
native path and one managed call; they do not cover the Mac EngineSmoke matrix
or Shipping.

The initial scope excludes dn2cpp Editor/PIE, native Hot Reload, runtime-added
assemblies, comprehensive replication/RPC compatibility, and other platforms.
When updating the fork integration, first commit and review the plugin changes
in its repository, then update the integration revision in `prepare.sh`. Keep the
upstream ABI identity unchanged unless its compatibility contract changes.
Re-audit callback signatures and ownership,
the bootstrap signatures, load-order semantics, generated bindings, registration
roots, and package layout before changing compatibility checks.
