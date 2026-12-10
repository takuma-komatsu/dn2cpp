# dn2cpp

<p align="center">
  <img src="images/dn2cpp-logo.png" alt="dn2cpp logo" width="512">
</p>

> [!WARNING]
> **Pre-1.0.** dn2cpp is actively developed and not yet a stability
> promise for shipping products. APIs, CLI flags, generated C++, and the
> runtime ABI can change between commits without deprecation, and a
> handful of IL/BCL corners stay fenced (see Non-goals below).

**dn2cpp is an ahead-of-time compiler from .NET IL to C++, plus the C++
runtime it targets.** The core is pure .NET and knows nothing about any
game engine: it takes an IL assembly and produces a native executable —
`dotnet publish` a console app straight to a native binary, the same job
NativeAOT does, reached by a different route that goes through C++.

Godot's primary route is `--dotnet-module`: a stock `Godot.NET.Sdk`
project — the real `GodotSharp`, the real source generators,
`res://Player.cs` attached to a node in the scene — transpiles whole and
drops into the engine's `modules/mono` load path in place of the C# game,
the same move IL2CPP makes on Unity's mono. The [forked editor][fork]
packages that mono-module drop-in as a one-click export; it does not use
GDExtension. The separate `--gdextension` lane emits a library that a
stock engine with no .NET support can load. Godot is an output, not a
premise.

What goes in is real .NET IL — the actual `System.Private.CoreLib`, the
real `System.Linq`, the real `System.Text.Json` through source-gen — and
what comes out runs: full IL coverage, canonically shared generics
(IL2CPP-style, on by default), real OS threads, Boehm-GC-backed
finalizers and true `WeakReference`, and reflection at IL2CPP-level
parity. The transpiler **self-hosts**: a native `dn2cpp` re-transpiles
its own IL byte-identically — a fixpoint over tens of thousands of lines
of ordinary managed C#.

dn2cpp follows Unity IL2CPP's architecture: explicit vtables instead of
C++ `virtual`, canonically shared generic bodies, and a small runtime with
the BCL supplied as transpiled IL. It aims to bring that capability to
Godot and .NET at large, with full respect for IL2CPP's achievement.

[fork]: https://github.com/takuma-komatsu/godot-dn2cpp

## What you get

One core, four ways to ship it:

- **Console** — a native executable per platform, from any IL assembly.
- **Godot .NET (mono-module drop-in)** — the primary Godot lane, selected
  by `--dotnet-module`, for an existing `Godot.NET.Sdk` game. The built
  library lands where a NativeAOT export would, so the engine and export
  template stay stock and the source and scenes stay as they are. A
  [forked editor][fork] makes this flow one click.
  It indexes the engine's interop table by hard-coded position with no
  runtime handshake, so it is **4.7.2-stable or nothing** — see the ABI pin
  under Backends before shipping.
- **GDExtension** — a distinct lane that emits a shared library for a
  stock engine with no .NET support compiled in. It does not use the
  forked-editor export flow. The C# targets dn2cpp's generated GodotSharp
  shim, so an existing Godot .NET project has to be re-targeted.
- **Hot update (HybridCLR-style)** — a build-time-baked patch image run by
  a bytecode interpreter, so patches work where runtime code generation is
  prohibited (iOS, consoles).

Targets: **Windows, macOS, Linux, iOS (simulator), Android (NDK), WASM
(Emscripten)** — one PAL (`runtime/core/platform/`) and one CMake build
backend. macOS is the Tier-1 host; Windows and Linux run the full suite
green too, the Linux Godot lanes against a real engine included.

Everything is guarded by a regression suite (`./gates/run-all-gates.sh`)
that diffs native output against real .NET.

## For C# developers

**dn2cpp reads IL, so your SDK determines the C# language version.** AOT
compilation requires the target runtime's **.NET 11** `System.Private.CoreLib`.
Pass it with `-r` or use the managed CLI's `--auto-ref` to select the CoreLib
from its running framework. With `--auto-ref`, framework dependencies are
resolved beside the selected CoreLib. Your project can target an earlier
framework. The Godot .NET samples under `samples/godot-dotnet/` target
the `net8.0` chosen by `Godot.NET.Sdk` and transpile against .NET 11.
The exception is C# 15 `union` types and `closed` classes: they need the
attribute and interface types that the .NET 11 CoreLib provides, so a
project that uses them must target `net11.0`. A project on an older
framework, such as a `net8.0` Godot project, that declares its own copies
of those types is refused, because an input type may not share a public
CoreLib type's full name. The only exception is an attribute the compiler
embeds: internal, in `System.Runtime.CompilerServices`, and marked
`[CompilerGenerated]` and `[Microsoft.CodeAnalysis.Embedded]`.

**What works out of the box.** The real CoreLib collections and strings,
LINQ, `System.Text.Json` through source-gen, `Regex` (both engines),
`System.IO.Compression`, `HttpClient` over HTTPS, file I/O, `decimal`, and
culture-aware numeric formatting. `async`/`await` on real state machines,
real OS threads and synchronization primitives, a real GC with finalizers
and true `WeakReference`, and reflection at Unity-IL2CPP parity. An
existing `Godot.NET.Sdk` project needs no source changes on the drop-in
lane.

**What does not, and will not.** Read these before you plan around them —
each is settled, and each refuses out loud rather than answering wrong:

- No `System.Reflection.Emit`, `dynamic`/DLR, or expression-tree
  `Compile()`: there is no JIT to emit into.
- `MakeGenericType`/`MakeGenericMethod` reach only instantiations in the
  AOT image; anything else throws. A recognized call whose type arguments
  are known, and satisfy the definition's constraints, is served as if the
  program named that instantiation. The one carve-in for other arguments:
  a generic definition a recognized `MakeGenericType` call receives, whose
  bodies only ever `typeof(T)`, ships a runtime-instantiation template, and
  `MakeGenericType` over it succeeds for any argument (asserted by
  `gates/build-and-run-reflect-types.sh`, section
  `ReflectRuntimeInstantiationSubset`). The template runs only the
  constructors and members that recognized sites select on it or a
  preservation rule keeps; for known arguments, a selected member it cannot
  run, such as one whose reflection depends on the type parameters,
  instantiates the definition when its constraints are proved. A call
  whose receiver is unknown gives each such definition the program names with
  `typeof` a template type without constructors or reflected bodies.
- String comparison and collation are **ordinal only**, and named time
  zones, per-culture *date* formatting and localized display names are
  out (they need ICU + TZif). Culture-aware **numeric** formatting is in.
- 64-bit only. No COM interop.
- GC generation queries model one logical generation (`GC.MaxGeneration == 0`).
  Boehm is non-generational; objects do not undergo CLR-style promotion.
  Validated `GC.Collect` requests use a whole-heap collection; scheduling and
  compaction hints do not change the collector into a generational or moving GC.
- `GC.AllocateArray<T>` uses the same non-moving heap for either `pinned` value.
  `GCSettings` reports `false`, `Batch`, and `Default` for server GC, latency,
  and large-object compaction respectively. These are fixed compatibility values,
  not Boehm scheduling controls. Writing the current value is a no-op; other valid
  settings throw `PlatformNotSupportedException`, while invalid enum values
  retain CoreLib's argument validation.
- Full-GC notifications are unavailable: registration and cancellation use the
  input CoreLib's `InvalidOperationException` failure path; waits immediately
  return `GCNotificationStatus.NotApplicable`. Public argument validation stays
  intact. This is a dn2cpp capability limit, not a claim about CLR notification
  support or the host's concurrent-GC setting.
- `FileStream.IsAsync` answers `false` — async file I/O runs the
  deterministic sync-over-async route.
- An unsupported IL or BCL shape is a transpile-time error or a catchable
  exception naming the type and the remedy, never a silently wrong answer.

**On the Web there is more:** no threads (`Task.Run`, `Thread` and `Timer`
throw), no HTTP transport (a browser has no socket layer), and the GC is
stop-the-world. The default filesystem is in memory. In a Godot Web export,
`System.IO` saves under `OS.GetUserDataDir()` or
`ProjectSettings.GlobalizePath("user://")` persist in IndexedDB when browser
storage is available.

### Preserving code from stripping

dn2cpp runs the bundled ILDiet CLI before building its transpiler model. ILDiet
removes unreachable types and methods from application and library DLLs, writes
the resulting load set to an immutable generation under `<output-dir>/ildiet/`,
and leaves the inputs untouched. `ildiet-result.xml` atomically selects the current
generation and records ordered paths, hashes and preservation rules.
Framework assemblies and dn2cpp support shims remain intact. The source build
and NuGet tool carry a framework-dependent ILDiet companion; native toolchain
and editor bundles carry ILDiet compiled to native code by dn2cpp, including
Mono.Cecil and the BCL code it uses. Transpiling and native-building existing IL
needs no installed .NET; compiling C# source to that IL still requires the SDK.
Use `--ildiet-output <dir>` to choose another intermediate directory, or
`--no-ildiet` to transpile the original DLLs. Exhausting ILDiet's deterministic
work budget copies the complete original load set and reports fallback; invalid
input and broken invariants stop the build. Repeat `--ildiet-skip-assembly <name>`
to copy selected loaded assemblies unchanged through ILDiet, using exact simple
assembly names. This does not add transpiler executable roots; `link.xml`
`preserve="all"` still preserves bodies for the transpiler as well.
Hot-update base builds retain the entire managed load set so future patches can
still bind their members. A closed-generic `--cut` selector that requires type
specialization also keeps the DLLs intact and reports that validation is deferred
to the transpiler.

Repeat `--ildiet-arg <argument>` to pass literal arguments to the ILDiet companion,
for example `--ildiet-arg --work-budget --ildiet-arg 100000`. Each occurrence
passes a single argument without shell splitting. ILDiet accepts `--work-budget`
alongside the generated request; input, output and retention settings use the
transpiler's own options so both stages share the same contract. The protocol
paths `--request` and `--result` cannot be overridden. Additional ILDiet arguments
are unused with `--no-ildiet`.

The CLI's `--stripping-level` selects both managed code retention and the default
reflection member tables:

| Level | Managed code | Reflection member table trimming |
|-------|--------------|----------------------------------|
| **High** (default) | Member-level reachability | Aggressive |
| **Medium** | Same member-level reachability as High | Conservative |
| **Low** | Roots declared primary input types and retains the members of statically used non-framework types | None |

`--reflection-trim-level <none|conservative|aggressive>` overrides the default
without changing managed-code retention. The last explicit override wins.
None does not resurrect a method body or member removed by code stripping.
Hot-update base images always keep the tables used for patch binding.
`--no-ildiet` bypasses the DLL rewrite, not the selected C++ retention policy.

Low's type-wide rule follows the static references of retained members,
including non-public constructors, methods, fields and accessors. Verified
assemblies of the selected .NET runtime pack still use member-level retention;
GodotSharp is not such an assembly. Open generic definitions do not create
arbitrary specializations. A retained initializer waits for its first use.
Type-wide retention can reach unsupported APIs; it does not add runtime support
for them. All levels honor `link.xml`, `[Preserve]` and applicable backend
roots. `--reflection-root` retains metadata, not bodies. It accepts a definition
name (for all retained instantiations) or a constructed CLR type name (for
example, ``--reflection-root 'Example.Box`1[System.Int32], Game'``). See the
[retention contract](docs/ARCHITECTURE.md#1-pipeline) for details.

With `--dotnet-module`, ILDiet can remove unused GodotSharp wrappers under
every level's reference rules. High and Medium can also remove unused
`GodotObject`-derived user types and their generated helpers. Low roots those
declarations in the primary input assembly instead.
Handwritten nested .NET types retain ILDiet's usual public-member and
static-constructor roots, even when retaining one also keeps its enclosing script.
It keeps engine initialization and callback entry points, and keeps the own
constructors, methods, properties and events of surviving user script types.
SDK script-registration attributes contain only surviving types. GDExtension
continues to retain its public exports and script descendants.

Pass `--project-root` to retain scripts referenced by the project's
`project.godot`, scenes, resources and static GDScript `load`, `preload`,
`extends` or global-class references. Discovery includes all scenes and resources,
autoloads, resource UIDs and uncompressed binary resource dependency tables.
Static C# path literals in GDScript constants also contribute roots, including
raw and triple-quoted strings. Ordinary and triple-quoted strings decode control
and Unicode escapes and backslash line continuations before resolving paths or
UIDs; raw strings leave Unicode escapes literal.
Directories containing `.gdignore`, hidden directories, `bin`, `obj` and the
current generated output directories are excluded. Without project information,
all user Godot types remain. Compressed or unknown resource formats, unresolved
resource references (including UID literals), invalid escapes or unterminated
GDScript strings retain scripts associated with the affected project and log the
reason. Scripts whose sources are unavailable are also retained. Constructing a
script path or class name dynamically requires an explicit preservation rule.

The constructor registry retains engine class-name keys. An engine object whose
concrete wrapper was removed receives the nearest retained ancestor wrapper;
`GodotObject` and `RefCounted` always remain. Use the repeatable
`--godot-class-root Godot.TypeName` to retain a concrete engine wrapper needed by
dynamic type-name queries. Explicit `--reflection-root` types, `[Preserve]` and
linker-descriptor keeps also retain their concrete wrapper factories. A
reflection root keeps member metadata on the selected type and its ancestors,
without rooting member bodies or adding script registrations. A descriptor or
`[Preserve]` selects executable members. The
`--trim-godot-classes` emission-stage option also applies after ILDiet rewrites
the registry. It follows each factory's actual constructed type and can redirect
it again to a retained ancestor without changing the registered class name.
ILDiet and emission-stage trimming are independent; changing the managed input
can change the generated code and size. Hot-update retains its separate trim
suppression, and ILDiet's copy-all paths leave DLL registries and registration
attributes unchanged.

An allocated typed `Godot.Collections.Array<T>` or `Dictionary<TKey, TValue>`
keeps the `NativeName` field row and type initializer of each engine-class type
argument, which GodotSharp reads to type the collection. When nothing else keeps
that class's member tables, the rest of its member metadata stays trimmed. A
collection type formed only at run time needs its engine element classes
preserved.

Godot export presets offer **Stripping Level** at
`dotnet/dn2cpp/stripping_level`: **High** (default, value `0`), **Medium**
(`1`), or **Low** (`2`). The choice is independent of **IL Pre-stripping**.
High and Medium use the same member-level rules. Low keeps the type-wide rule
for GodotSharp. A `--stripping-level` in project or preset extra arguments
must match the preset; matching pairs are deduplicated and a conflict is an
error.

**Reflection Trim Level** (`dotnet/dn2cpp/reflection_trim_level`) offers
**Use Stripping Level** (default), **None**, **Conservative**, and
**Aggressive**. The default inherits the CLI policy at every stripping level.
Existing presets keep their stored stripping level; select an explicit
reflection trim level if needed. Use matching editor and toolchain versions.

Godot class trimming and shared generics are on by default for dn2cpp exports.
Disabling class trimming omits its flag; disabling shared generics passes
`--no-shared-generics`. Project `dotnet/dn2cpp/extra_transpile_args` are
appended after the generated options, followed by the preset's **Extra
Transpile Args**; a final explicit reflection override takes precedence. **Extra ILDiet Args** at
`dotnet/dn2cpp/extra_ildiet_args` forwards arguments to the companion through
`--ildiet-arg`. Both preset arrays default to empty and take a flag and its value
as separate elements; paths with spaces need no extra quotes. See
[the export options](docs/EDITOR-EXPORT-DESIGN.md#3-export-ux-in-the-fork) for details.
On the CLI, Godot-class trimming is opt-in and shared generics are on.

With High or Medium, C++ emission compiles a body only when compiled code depends on it
statically, an explicit entry names it, a recognized reflection site selects it, or a
preservation rule keeps it. The explicit entries are the entry point, the
methods a backend's contract calls, `[UnmanagedCallersOnly]` methods and
non-framework module initializers; a public member is not one by itself. Any
other static constructor is compiled only when a preservation rule keeps it or a
use of its type triggers it, and runs, as in .NET, at the first trigger. Every
type's initializer is triggered by an access to a static field that is not a
constant, compiled or through reflection, and by
`RuntimeHelpers.RunClassConstructor`; a `beforefieldinit` type's by nothing
else. A type that is not `beforefieldinit` is also initialized by a constructor
call, compiled or through `Activator`, a `new()` constraint or reflection, by
`RuntimeHelpers.GetUninitializedObject` of the type or of a type derived from it,
a static call, a call to a value type's instance method or to an interface's own
default method, a static member invoked by
reflection, a call through a pointer or delegate to a static method, and an explicit
entry or a preserved member on the type wherever a call to it would. Every such
member's compiled body runs the initializer guard on entry, so a route that
enters it without a call site, such as a continuation or a runtime callback,
triggers too. Only module
initializers run at startup, before the entry point; a referenced library's runs
even when the program touches nothing else in it. A console startup failure follows
the unhandled-exception path and never enters Main. Hosted backends report the failed
module and continue. A pointer to a static method,
or a delegate bound by reflection, leaves the initializer dormant until invocation.
A hot-update base build keeps its export contract: every non-private application method and every
application static constructor.

A reflection site is recognized from the values that reach it within one
method: constants, `typeof`, locals, captured closure variables, small arrays
such as `new[] { typeof(int) }`, `BindingFlags` arithmetic, the members a lookup
or an enumeration in the same method returns, known generic definitions over
known type arguments, and `GetType()` on the `this` of a sealed non-generic
class or on a parameter, local, field or call result whose declared type is a
sealed type the module names by a type token, other than a generic delegate
with variant type parameters. Under High or Medium, a recognized lookup or enumeration such as
`typeof(T).GetMethod("Name")` retains metadata only, and a constant name passed
to `Type.GetType` or `Assembly.GetType` resolves to the type's identity and
member metadata without its bodies or static constructor; a constant closed
generic name forms that instantiation as `MakeGenericType` would. A recognized
`MakeArrayType` retains the exact SZ or ranked array identity without allocating
an array or retaining element bodies. Unknown operands can reuse retained shapes;
an absent shape throws `PlatformNotSupportedException` with a static-shape remedy.
An attribute
metadata read such as `IsDefined` or `GetCustomAttributesData` compiles no
attribute constructor or named-argument setter. A recognized invocation, field
or property access, event subscription, delegate binding, construction or
attribute instantiation compiles the bodies it can select; a method or
constructor lookup given parameter types selects the overload the default binder
returns for each known argument tuple, and every candidate where the binder
cannot choose one, and a property lookup given index or return types narrows the
same way.

A site whose target arrives through a parameter, a field, a call result or any
other value the method cannot follow is not recognized, nor is a
`MakeGenericType` or `MakeGenericMethod` call whose type arguments' constraints
cannot be decided ahead of time and that no runtime-instantiation template can
serve. An operand that may be either a known or an unknown value selects what is
known and still reports the site. Unknown generic arguments do not select
already formed instantiations or executable runtime-template members. A template
may still supply bodyless type identity. An unknown attribute owner does not
select constructors or named setters from unrelated providers, even when its
attribute filter is known. Independently reached or explicitly preserved bodies
remain available; an unknown `BindingFlags` value selects as
every flag combination would. The transpile prints a warning naming the site,
the API and the reason, followed by a `fix:` line, and lists every such site in
`<output-dir>/reflection-unrecognized.tsv`; `--verbose` adds framework and
backend-covered sites. The `fix:` line is the `[Preserve]` or `link.xml` rule
for what is known of the target: the member when the lookup names it exactly, the
whole type (`preserve="all"`) only when the member is unknown, and `ASSEMBLY` and
`TYPE` placeholders for an owner the method cannot name, with names XML-escaped
so a compiler-generated name such as `<>c` pastes as written. A closed generic
instantiation's remedy is to name it statically, since a rule on a generic
definition never creates a closed instantiation; a rule on a generic definition's
member keeps that member's shared body on the definition's runtime-instantiation
template instead. Runtime-modeled generic types such as `BlockingCollection<T>`
share native storage but retain separate closed identities; `MakeGenericType`
can resolve their instantiations present in the AOT image. The warning describes the site and does not prove whether a
rule covers its target: the warning and its row remain after one does. At run
time, reflection that needs a body the image does not hold — a member it found,
a receiver's override, a closed generic instantiation — throws a catchable
`PlatformNotSupportedException` naming the member, its assembly and a remedy in
the same form. `Activator.CreateInstance` binds against exact constructor
signatures and refuses when the selected constructor's body is absent.
`Array.Initialize` refuses the same way when a required parameterless
constructor is omitted. `Activator`, `ConstructorInfo.Invoke` and
`RuntimeHelpers.GetUninitializedObject` refuse to make an instance of a user
type the image never allocates, naming the class's constructor or the whole
value type as the remedy.

ILDiet keeps declared member metadata on each application type it keeps, and
every body C++ emission can compile. Its definition graph applies each recognized
reflection site's summary independently. Unknown type selection retains metadata
and members of stripped types; unknown member selection retains member rows on
metadata-reached owners. These conservative scopes add no executable bodies.
Generic-parameter demands propagate through bindings without a caller-depth
walk. Metadata-only methods become marked stubs that emission refuses to admit.
The same Unity-compatible rules apply to ILDiet and C++ emission. Apply
`[Dn2Cpp.Scripting.Preserve]` to an assembly, type, constructor, method,
property, field, event, or delegate, or define your own attribute whose type or
base type has the exact simple name `PreserveAttribute`. The latter avoids a
managed dependency and is recognized regardless of namespace or assembly.
On a type, `[Preserve]` keeps the type and its parameterless constructor, if
present. For a parameterized constructor used through reflection, put
`[Preserve]` on that constructor or select its signature in `link.xml`.

The built-in attribute is in `Dn2Cpp.Runtime.dll`. Reference the copy produced
by this checkout under `src/Dn2Cpp.Runtime/bin/<configuration>/<framework>/`,
or the copy under `bin/` in a dn2cpp toolchain or editor bundle. There is no
separate NuGet package for it.

From a repository checkout, add a project reference:

```xml
<ItemGroup>
  <ProjectReference Include="../dn2cpp/src/Dn2Cpp.Runtime/Dn2Cpp.Runtime.csproj" />
</ItemGroup>
```

For a toolchain or editor bundle, reference its existing assembly instead:

```xml
<ItemGroup>
  <Reference Include="Dn2Cpp.Runtime">
    <HintPath>path/to/Dn2Cpp/bin/Dn2Cpp.Runtime.dll</HintPath>
    <Private>false</Private>
  </Reference>
</ItemGroup>
```

Adjust the relative checkout path or bundle path to the project location. A
bundle carries the `net8.0` build of the assembly, which a project targeting
`net8.0` or any later framework can reference; a project reference selects the
build nearest the project's own target framework. Every build holds the same
IL, and none contains platform-specific managed code.

Unity-format `link.xml` files are also supported. Pass individual descriptors
with the repeatable `--link-xml <file>` option, or pass a project directory with
the repeatable `--project-root <dir>` option; dn2cpp recursively finds files
named exactly `link.xml` anywhere below each root, excluding `bin`, `obj`,
`.godot`, and `.git` directories. `Dn2Cpp.Build` supplies the
MSBuild project directory automatically, and the forked editor supplies the C#
project directory during export. Direct CLI use without `--project-root` does
not search for XML files. A descriptor cannot add an assembly to the load set;
the assembly must already be the input, an explicit or automatic reference, or
a conditional default reference.

Descriptors guarded by `feature="com"`, `feature="sre"`, or
`feature="remoting"` apply only when the matching repeatable
`--link-feature <name>` option is present. The editor enables `com` for Windows
exports; all other feature values remain disabled unless explicitly requested.

The full list, with the reasoning, is under *Permanent non-goals* below.

## Quick start

### Prerequisites

- .NET SDK **net11.0** (`dotnet --list-sdks` should list a `11.0.x`)
- `clang++` (C++17) — or real MSVC `cl.exe` on Windows
- `cmake` ≥ **3.20** + `ninja`
- Godot **4.7** on `PATH` (or `GODOT=/path/to/godot`) — only for the
  Godot-lane gates
- `extension_api.json` at the repository root — generate on a fresh clone
  with `godot --headless --dump-extension-api`

These are the prerequisites of **this repository**, which builds through
the host's own tools. They are not the prerequisites of the distributable
editor: it carries a pinned cmake, ninja, node and Emscripten SDK of its
own and asks its user for none of them. The fork editor-export gates are
the one exception — they assert the export ran through the bundle's own
cmake and ninja, so unpack those (`gates/setup-buildtools.sh`) before
`gates/setup-godot-fork.sh` packages a bundle.

### Getting the tool

> **Not on nuget.org yet.** Publishing `dn2cpp` as a dotnet tool and
> `Dn2Cpp.Build` as an MSBuild package is planned, and the packaging is
> built and proven locally (`dist/nuget-smoke-test.sh` packs, installs
> from a local feed, transpiles, builds and diffs) — but neither package
> is on nuget.org today. Until they are, use a clone, or the [forked
> editor][fork]'s releases for one-click `--dotnet-module` Godot exports.

From a clone, the console lane end to end:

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

AOT compilation requires the target runtime's implementation of
`System.Private.CoreLib`. With the managed CLI, `--auto-ref` selects the
running framework's CoreLib. To target another runtime or use the
standalone native CLI, pass `-r "/path/to/target-runtime/System.Private.CoreLib.dll"`.
With that reference, `--auto-ref` resolves dependencies beside the selected
CoreLib. Explicit `-r` references take precedence.

Once published, the same thing without a checkout will read
`dotnet tool install -g dn2cpp`, then `dn2cpp MyApp.dll -o out --auto-ref`
with `cmake -S "$(dn2cpp --print-runtime-dir)"`; and `Dn2Cpp.Build`
(`src/Dn2Cpp.Build/`) will make `dotnet publish` do the whole thing in one
command.

### 60-second smoke test

```bash
godot --headless --dump-extension-api     # only on a fresh clone
./gates/build-and-run-sample.sh           # console: C# → IL → C++ → native → run
```

The script compiles `samples/dotnet/HelloWorld/`, transpiles it against
the tree-shaken real CoreLib, links it against the mini-runtime, and diffs
the output against `dotnet run` byte-for-byte.

The whole regression suite is `./gates/run-all-gates.sh` (`SKIP_GODOT=1`
for a fast pass without an engine, `JOBS=N` to cap parallelism). A gate
whose toolchain is missing skips and is reported separately from the
passes — a skip is never a pass. `AGENTS.md` is the authoritative contract
for the suite and the merge gate.

## Backends

### Console

- **What.** Emits `generated.{h,cpp[,cpp,...]}` (large bodies split across
  translation units for parallel compile) and links the `runtime/core/`
  TUs into a native executable.
- **Invoke.** `dotnet run --project src/Dn2Cpp.Cli -- <input.dll> --auto-ref -o <outdir>`
  (`--auto-ref` uses the installed .NET 11 CoreLib and resolves shared-framework
  references; add `-r <ref.dll>` for extra assemblies).
- **GC mode.** Classic stop-the-world by default; override with
  `DN2CPP_GC_INCREMENTAL=1` / `DN2CPP_GC_TIME_LIMIT_MS`.

### Godot .NET — mono-module drop-in

The primary lane for an existing Godot C# game. **No GDExtension is
involved: the exported game uses the stock engine runtime and export
template; the fork changes editor tooling only.**

- **What.** A dn2cpp-built shared library substitutes for the C# game in
  Godot's `modules/mono` load path — it lands where a NativeAOT export
  would, so the engine picks it up through the `try_load_native_aot_library`
  path it already has. The real `GodotSharp.dll` is transpiled BCL-as-IL and
  every engine call goes through the `godotsharp_*` function-pointer array
  via `calli`, so no `extension_api.json` intrinsics are involved. Script
  semantics survive: `res://Player.cs` attached to a node resolves through
  the managed script bridge, so existing scenes bind as they are.
- **Invoke.** From the repository root:

  ```bash
  dotnet run --project src/Dn2Cpp.Cli -- "input.dll" --dotnet-module \
    -r "/path/to/target/System.Private.CoreLib.dll" \
    -r "/path/to/GodotSharp/Api/Release/GodotSharp.dll" --auto-ref -o "outdir"
  ```

  Use the target's .NET 11 implementation CoreLib and the real GodotSharp
  from the ABI-matched Godot .NET editor. `--auto-ref` resolves framework
  references beside the explicit CoreLib. Pass other game dependencies with `-r`.
  Runtime backend: `runtime/dotnetmodule/`, CMake `DN2CPP_DOTNET_MODULE`.
- **ABI pin — read this before shipping.** `godotengine/godot ed1daf0bf0`
  (4.7.2-stable). The emitted library indexes the interop table **by
  hard-coded position, with no runtime handshake**, so a mismatched engine
  build mis-dispatches silently rather than failing loudly. Two things hold
  it: the clone commit, in `gates/expected/godot-fork-pin.txt` and in each
  gate's own `PINNED_COMMIT`, and a SHA-256 tripwire over the interop array
  block and `ManagedCallbacks.cs`, frozen in
  `gates/expected/godot-dotnet-abi.sha256`; re-pin = re-run
  `gates/setup-godot-dotnet.sh` and re-freeze the fingerprint.
- **Editor integration.** A [forked Godot editor][fork] adds
  `dotnet/export_backend = dn2cpp` as an export option: one
  `--export-release` drives the `--dotnet-module` backend: it publishes
  the game IL, transpiles it, builds the C++ and stages the mono-module
  drop-in library. The fork's changes live in `GodotTools` (C#) and
  `build_assemblies.py`, never in the engine runtime or the ABI surfaces;
  design, fork strategy and re-pin procedure are in
  `docs/EDITOR-EXPORT-DESIGN.md`. Its Releases carry a macOS editor `.app`
  and a Windows `x86_64` editor, plus the export templates upstream cannot
  supply: Web and macOS `arm64`. The Web archive contains distinct release and
  debug templates. Windows exports use Godot's official .NET templates for the
  matching engine version. The backend never cross-compiles,
  and upstream's macOS archive is universal-only. The
  `.app` is ad-hoc signed and not notarized, so clear its quarantine
  attribute (`xattr -dr com.apple.quarantine`) before the first launch; the
  Windows editor is unsigned, and building a **Windows game** from it needs
  the Visual Studio C++ workload *installed* — but no particular shell, as
  the editor locates MSVC itself. Web and Android need neither, each
  bringing its own compiler.
- **GC mode.** Supported native export targets show
  `dotnet/dn2cpp/incremental_gc` when the dn2cpp backend is selected. It defaults
  to incremental GC. At startup, `DN2CPP_GC_INCREMENTAL=0|1` overrides the
  exported default, and the Godot user argument
  `-- --dn2cpp-gc-incremental=0|1` overrides both. Web has no page-protection
  VDB, does not show the option, and always uses stop-the-world collection.
- **Verified.** In the real engine, end to end: all virtuals, input,
  `[Export]`, `[Signal]`, `ToSignal`, GDScript calls to C# static methods
  (including user base classes), `RefCounted` lifetime stress, and
  **async interop** (`Task` continuations marshal back to the main thread
  via a non-blocking run-queue pump driven by the host frame callback). One
  headless export drives the fork pipeline to a playable macOS `.app`, an
  xcframework on an iPhone simulator, an APK the stock Android mono template
  loads, and a wasm side module in a real browser. Godot's upstream mono
  `squash_the_creeps` demo goes through this lane unmodified.
- **Carve-outs.** Editor F5 (export-run only; TOOLS builds use the hostfxr
  6-argument path), editor hot-reload state (`Callable` / delegate
  serialization reports "unserializable", which the engine already
  handles), `Delegate.Method` for delegates the runtime or
  hot-update interpreter builds without a recorded method identity (returns null), async void signal
  handlers, managed stack traces (an exception's `GD.PushError` text is
  real, but its file is null and line 0), and `Variant` → `GodotObject[]`
  conversion.

### GDExtension

The separate stock-engine lane. It runs on a Godot build with no .NET
support compiled in and is not part of the forked-editor flow. The C#
targets dn2cpp's generated GodotSharp shim rather than the real one, so an
existing Godot .NET project has to be re-targeted, and its classes
register in ClassDB as GDExtension classes rather than as C# scripts.

- **What.** Emits `libdn2cpp.dylib`/`libdn2cpp.so`/`dn2cpp.dll` that Godot
  loads at runtime, with transpiled C# registered in ClassDB. The name is
  fixed rather than derived from the app, so a shipped artifact carries no
  product name; `DN2CPP_APP_NAME` names only the CMake target here. On
  Windows it is spelled like the managed CLI assembly, which is a different
  file — the two never share a directory. Public C# static and instance
  methods and properties are callable from GDScript; **`Godot.Node`-derived
  C# classes are placeable in scenes** and receive engine virtual callbacks
  (`_Ready`, `_Process`, `_Notification`, and every `_*` whose signature the
  codec models — reverse-dispatch trampolines are generated per class from
  the API dump, not just the lifecycle/input set).
- **Invoke.** From the repository root, with an app built against the shim:

  ```bash
  dotnet run --project src/Dn2Cpp.Cli -- "input.dll" --gdextension \
    -r "/path/to/shim/GodotSharp.dll" -r "/path/to/target/System.Private.CoreLib.dll" \
    --godot-api "extension_api.json" -o "outdir"
  ```

  Use the target's .NET 11 implementation CoreLib and the same
  `extension_api.json` that generated the shim. Generate the dump with
  `godot --headless --dump-extension-api`. Then compile as a shared library.
  Ship `dn2cpp.gdextension` next to it —
  copy `samples/godot/godot-project/dn2cpp.gdextension`, whose `[libraries]`
  already name the fixed library. Because both that name and `entry_symbol`
  are fixed, one project carries at most one dn2cpp GDExtension.
- **`Godot.NET.Sdk` source compatibility.** Standard-form C# using
  `Node2D`/`GD.Print`/`_Ready`/`[Export]`/`[Signal]`/`[Tool]` compiles
  against `src/GodotSharpShim/` (generated from `extension_api.json`) and
  transpiles unmodified — the *source* is portable, the project reference is
  not. All builtin value types round-trip; `Callable` (including
  delegate-backed), `Signal`, engine-backed
  `Godot.Collections.Array`/`Dictionary`, and typed arrays all cross the
  boundary.
- **`RefCounted`.** A strong/weak resurrection toggle keeps a C#-`new`
  registered `RefCounted` instance's state and virtual overrides alive
  across a hand-off to the engine (stored in an
  `Array`/`Dictionary`/property/scene/…) even after every C# reference is
  dropped; an overflow of the anchored-shim cap falls back to the plain
  detach path with a one-shot `stderr` warning.
- **GC mode.** Incremental Boehm (bounded frame pauses) by default;
  override with `DN2CPP_GC_INCREMENTAL` / `DN2CPP_GC_TIME_LIMIT_MS`.

### Hot update — Baked Patch Image (BPI)

- **What.** A HybridCLR-style AOT + interpreter hybrid. `--emit-patch`
  bakes a patch assembly at build time into a **BPI** — a compact
  register-based bytecode by default, or the stack encoding
  `--patch-stackcode` selects — that a base image built with
  `--hotupdate-base` loads at runtime and executes via
  `runtime/core/dn2cpp_interp.cpp`. Patches inherit from and override AOT
  types (dynamic vtable patch, N2M trampolines, patch-derived `Node`
  instances) **without any runtime code generation** — so it works on iOS
  and consoles.
- **Invoke** (base): `dn2cpp "input.dll" -r "/path/to/System.Private.CoreLib.dll" --hotupdate-base`.
  Use the .NET 11 CoreLib for the target platform. Add `--hotupdate-refs "roots.txt"`
  to pre-emit generic instantiations the patch needs.
  **Invoke** (patch): `dn2cpp --emit-patch <patch.dll> --base-abi <base-abi.json> [--patch-version N]`.
- **Deploy.** `Dn2Cpp.Runtime.HotUpdate.LoadDirectory("<dir>")` applies
  BPIs in `(patchVersion, filename)` order; header-stale BPIs are logged to
  stderr and skipped. Base-ABI drift is detected mechanically via
  `baseImageAbiHash` (FNV-1a over the symbolic contract in
  `docs/BPI-FORMAT.md`), so a stale patch is a loud diagnostic at load
  rather than a mis-bind. Old BPI formats and base manifests are not migrated;
  rebuild the base and re-bake its patches with the current format.
- **Isolation.** Everything sits behind `--hotupdate-base` / `--emit-patch`
  / `runtime/core/dn2cpp_interp.cpp` (unlinked unless called). Normal builds
  are byte-identical.
- **Known limits.** Generic instantiations absent from the AOT image throw
  `NotSupportedException` unless pre-referenced (`hotupdate-refs.txt`,
  HybridCLR's `AOTGenericReferences` equivalent). Patch generic
  types/methods, filter clauses inside a patch, and value-type
  `Synchronized` methods stay fenced (loud bake-time rejection).

### Cross-platform (Windows / macOS / Linux / iOS / Android / WASM)

The core is platform-agnostic. Divergence is absorbed by a **Platform
Abstraction Layer** (`runtime/core/platform/`, the `dn2cpp_pal_*` seams)
with per-platform implementations (`posix/`, `wasm/`, `windows/`, plus a
complete portable-C++17 `reference/` implementation of the whole seam).
**CMake** (`runtime/CMakeLists.txt`, Ninja) is the sole build backend; the
gate scripts are thin wrappers. **`docs/PORTING.md` is the guide for
bringing dn2cpp up on a new target** — the seam inventory, the CMake edits,
the gate/skip protocol, and the recorded porting hazards.

The forked-editor route is the **mono-module drop-in** column;
GDExtension is the distinct stock non-.NET-engine lane.

| Platform | Console | Mono-module drop-in | GDExtension | Notes |
|----|:-:|:-:|:-:|----|
| **Windows** | ✅ | ✅ | ✅ | Win32 I/O, `_msize`, `localtime_s`, `\` and drive-letter rooted paths, real MSVC `cl.exe` (clang-cl not pursued) |
| **macOS** (Tier-1) | ✅ | ✅ E2E | ✅ | Full Boehm GC |
| **Linux** | ✅ | ✅ | ✅ | Shares the POSIX PAL with macOS; OpenSSL `CryptoNative_Evp*` crypto-digest PAL, membarrier, GC thread-deregistration. Full suite green, both Godot lanes against a real engine included |
| **iOS simulator** | ✅ | ✅ E2E | ✅ E2E | Full Boehm GC; `GD.Print` goes to the platform logger — use `Console` for E2E markers |
| **iOS device** | ⏳ | ⏳ | ⏳ | Provisioning required; the build path is verified headlessly |
| **Android** (NDK) | ✅ build | ✅ device | ✅ `.so` build | `arm64-v8a`, API 24; the drop-in cross-builds and runs on a Pixel 7a, including an unmodified C# demo exported by the forked editor onto the official mono template |
| **WASM** (Emscripten) | ✅ | ✅ browser | — | Full Boehm GC (Binaryen SpillPointers + a `dn2cpp_roots` section), MEMFS, single-threaded; P/Invoke against emcc-built static archives; the Godot drop-in exports to a real browser — where Godot 4 supports C# nowhere else |

## Architecture

The core (transpiler + runtime) knows nothing about Godot, dotnet-module
hosting, or hot update. Each delivery target is a layer that plugs in
through two hooks: `IEmitBackend` (tail-output) and `ICallIntrinsics`
(call-intrinsic).

| Layer | C# side | Native side |
|----|----|----|
| **Core (pure .NET)** | `src/Dn2Cpp.Transpiler/` — `Compilation` / `MethodCompiler` / `CppEmitter` / `PatchConverter`; `ConsoleBackend`. `src/Dn2Cpp.Runtime/` — always-referenced support assembly (`SZArrayEnumerable<T>`, `HotUpdate`, `NativeImplementation`) | `runtime/core/` — object model, strings, arrays, EH, GC integration; `runtime/core/intrinsics/`; `runtime/core/platform/` (PAL); optional SIMD (`runtime/core/dn2cpp_vectors.h`, `runtime/core/dn2cpp_vectors_hwy.h`) |
| **Godot .NET drop-in** | `src/Dn2Cpp.DotnetModule/` — `DotnetModuleBackend` (emits `godotsharp_game_main_init`) | `runtime/dotnetmodule/` |
| **GDExtension layer** | `src/Dn2Cpp.Godot/` — `GodotBackend`, `GodotCallIntrinsics`, `BindingGenerator` | `runtime/godot/` — table-driven bridge |
| **Hot update layer** | `PatchConverter` in `src/Dn2Cpp.Transpiler/` + `--hotupdate-base` output extras; `Dn2Cpp.Runtime.HotUpdate` public API | `runtime/core/dn2cpp_interp.cpp` — BPI loader/binder + register/stack interpreter, N2M trampolines |
| **Managed pre-stripper** | `src/ILDiet/` — standalone CLI; rewrites the resolved managed load set before model construction | — |
| **CLI (composition root)** | `src/Dn2Cpp.Cli/` (output assembly `dn2cpp`) — arg parsing, backend selection; `src/Dn2Cpp.Cli.Console/` — Godot-free self-host trimmed CLI | — |
| **Reference-assembly shim** | `src/GodotSharpShim/` (builtin value types + `GD`/`Mathf`, generated from `extension_api.json`) | — |
| **Managed-swap backends** | `internal/DnZlib/` (pure-C# zlib), `internal/DnBrotli/` (pure-C# brotli), `internal/DnZstd/` (pure-C# Zstandard), `internal/DnHttp/` (managed HTTP transport). These are **conditional default references** — they ship beside the CLI and are injected only when the BCL assembly each one serves is in the load set; `-r` overrides, `--no-default-ref <Name>` declines | — |

The CLI selects the backend by flag: default → `ConsoleBackend`;
`--gdextension` → `GodotBackend`; `--dotnet-module` →
`DotnetModuleBackend`. `--hotupdate-base` composes with any of them (adds
an ABI-hash constant, a `base-abi.json` sidecar, N2M trampolines, and
`sigShape` rows); `--emit-patch <patch.dll>` short-circuits to
`PatchConverter.Run` (no C++ emission).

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
    H -->|clang++| K[Native executable]
    I -->|"clang++ -shared"| L[libdn2cpp.dylib / .so / dn2cpp.dll]
    J -->|"clang++ -shared"| M["modules/mono drop-in library"]
    G -->|BPI encoder| N[patch.bpi]
    N -.->|"HotUpdate.LoadDirectory<br/>on --hotupdate-base binary"| O[Interpreter dn2cpp_interp.cpp]
    K -.->|"--hotupdate-base composes"| P["+ ABI hash constant<br/>+ base-abi.json sidecar<br/>+ N2M trampolines<br/>+ sigShape rows"]
    L -.->|"--hotupdate-base composes"| P
    M -.->|"--hotupdate-base composes"| P
```

### Contract seams

- `IEmitBackend` (`src/Dn2Cpp.Transpiler/IEmitBackend.cs`) —
  `RuntimeHeader`, `CallIntrinsics`, `EmitEpilogue(...)`,
  `ShouldSkipMethodBody(ClassInfo, MethodInfo)`, `WantsSyntheticBody`,
  `HasPlaceholderBody`, `CalliAbiType`.
- `ICallIntrinsics` (`src/Dn2Cpp.Transpiler/ICallIntrinsics.cs`) —
  `TryEmitCall(mc, callee, isCallvirt)`, `TryEmitNewobj(mc, ctor)`.

`docs/ARCHITECTURE.md` covers the internals and the "how to add X"
recipes (a new IL opcode, a BCL intrinsic, an engine call, a new target
backend).

## Feature coverage

### Language & IL

Full ECMA-335 IL coverage. What that means concretely:

- **Types and dispatch** — classes, inheritance, static constructors with
  .NET first-use semantics, value types, enums, `record` classes (`with`,
  value equality), value tuples. **Virtual dispatch through explicit
  vtables** (IL2CPP-style, no C++ `virtual`) off the `Dn2CppTypeInfo` at
  the head of every object; interfaces use IL2CPP-style dispatch maps.
- **Memory and values** — arrays with bounds checks, multi-dimensional
  `T[,]`, element-size-generic backing so `T[]` works for any element
  type; **arrays as managed interfaces** (`T[]` as `IEnumerable<T>` /
  `IList<T>` / … via a per-`T` `SZArrayEnumerable<T>` wrapper);
  box/unbox and `is`/`as`/cast checks; `ref`/`out`/`in`; `constrained.`
  calls; checked arithmetic; `cpblk`/`initblk`; `typeof`/`ldtoken`.
  Typed-reference IL (`mkrefany`, `refanytype`, `refanyval`) preserves the
  referenced storage and exact type identity; extraction with a different
  type throws `InvalidCastException`. See `gates/build-and-run-unsafe-general.sh`.
- **UTF-16 strings** with .NET `System.String` semantics; UTF-8
  conversion happens only at the console / Godot / P/Invoke boundary.
- **Exception handling** — structural EH-region reconstruction into C++
  try/catch: multiple catch clauses, try/catch/finally, fault handlers,
  `catch … when` filters, multi-level finally chains, nested EH.
- **Delegates / lambdas** — `ldftn`/`ldvirtftn`, Roslyn display classes
  and cached lambdas, multicast `+=`/`-=`, static function pointers
  (`calli`/`delegate*<...>`). Retained protected name-binding constructors
  initialize the existing delegate through the native binder, preserving its
  identity and exact type. Instance names are case-sensitive; static names are
  case-insensitive and a missing static match leaves the receiver unchanged.
  Rebinding an existing multicast list would create CoreCLR-only hybrid state;
  a successful match on that path throws `PlatformNotSupportedException` before
  changing the receiver. Rebinding an entry whose binding was ever copied into
  a multicast list is also refused, even after that list becomes unreachable;
  cloning a single entry creates an independent, rebindable receiver. These
  limits do not alter ordinary delegate construction or combination, and do not
  make concurrent constructor mutation safe.
- **Generics** — canonically shared bodies by default, in the IL2CPP
  manner; see *Optimization* below.
- **Static abstract interface members** — dispatched through `constrained.`,
  including a generic static abstract method on a generic interface and an
  implementation the interface carries itself.
- **Runtime-async methods** (`MethodImplAttributes.Async`) — the BCL's
  bodies and user methods that opt in lower to resumable native
  functions behind the method's unchanged signature, completing through
  the same native tasks as state-machine `async`. Refused with
  `NotSupportedException`: a suspension inside a `catch`, `finally`,
  fault or filter handler; an address or method pointer on the
  evaluation stack across a suspension; `ConfigureAwaitOptions` that is
  not a literal, or a configured task awaitable that does not directly
  follow its `ConfigureAwait` call; a suspending value-type instance
  method unless it opens by storing a copy of its whole receiver in a
  local and never uses the receiver again; an await on a custom
  awaiter; `Synchronized` or `[HotPath(NoAlias = true)]` on such a
  method; a return type other than `Task`, `Task<T>`, `ValueTask` or
  `ValueTask<T>`; and obfuscating or hot-update patching such a method.
  Byref and byref-like arguments and locals do not survive a suspension.
  See `gates/build-and-run-async-combinators.sh`.
- **`MethodImplOptions` honored** — `Synchronized` (RAII monitor guard,
  static sharing the monitor with `lock(typeof(X))`),
  `AggressiveInlining`, `NoInlining`.
- **Whole-program shaping** — reachability tree-shake from roots, so large
  assemblies import without transpiling unreached or unsupported code, and
  multi-assembly input (`-r`) resolving TypeRef/MemberRef across modules.

### BCL (System.*) over the real CoreLib

The real `System.Private.CoreLib.dll` goes in via `-r` (`--auto-ref`
pulls the shared-framework closure). The full CoreLib type graph loads,
tree-shaken to reachable methods, with real BCL IL bodies transpiled;
`Console`/`Math`/`String` prefer intrinsics.

| Area | State |
|---|---|
| Collections & strings | Real CoreLib `List<T>`/`Dictionary<K,V>`/`HashSet<T>`/`SortedDictionary`/`SortedSet`, `StringBuilder`, interpolated strings, the main `String` API, `Comparer<T>`/`EqualityComparer<T>.Default` |
| LINQ | Real `System.Linq.dll` transpiled as-is (SIMD paths folded to scalar; the size-optimized variant by default, the speed-optimized one with `--fast-linq`) — no shim |
| JSON | Real `System.Text.Json` through the source-gen path (`[JsonSerializable]` + `JsonSerializerContext`); the generated `JsonTypeInfo<T>` and converters are real STJ IL |
| Iterators & async | Real CoreLib state machines; cooperative scheduler with real suspension, `Task.Yield`/`WhenAll`, the `ConfiguredValueTaskAwaitable(<T>)` awaiter family, `async IAsyncEnumerable<T>` |
| `decimal` | Intrinsic 96-bit value type — exact base-10 arithmetic (round half to even), comparisons, conversions, `ToString`, the statics (`Round`/`Truncate`/`Floor`/`Ceiling`/`Parse`, …), LINQ `Sum`/`Average`, boxed virtuals |
| Culture & formatting | Culture-aware numeric/currency/percent/exponent formatting and `Parse`/`TryParse`, float shortest-round-trip, custom numeric formats; `CurrentCulture` and undefined-language fallback use host locale PAL seams and frozen per-target numeric profiles, with no ICU dependency |
| Regex | Real `System.Text.RegularExpressions.dll`, both engines (backtracking interpreter and `NonBacktracking` symbolic DFA) |
| Compression | `System.IO.Compression` streams and codecs for Deflate, GZip, ZLib, Brotli and Zstandard, including `ZstandardDictionary`, plus `ZipArchive`, `ZipArchiveEntry`, `ZipFile` and the async ZIP APIs. Opening a WinZip AES entry with a password or writing one throws `PlatformNotSupportedException`. Opening it without a password throws `InvalidDataException`, as on .NET. Calling `Reset` on a `DeflateEncoder`, `GZipEncoder` or `ZLibEncoder` fails to link. |
| HTTP / HTTPS | `new HttpClient()` runs natively over vendored libcurl on vendored Mbed TLS, on by default; `https://` verifies against an embedded Mozilla CA bundle and nothing disables verification. HTTP/2 rides the same transport, and the real `Grpc.Net.Client` runs on top of it (unary and all three streaming shapes) |
| File I/O | Real `System.IO.File`/`FileStream` through the CoreLib's `libSystem.Native` P/Invoke layer against a self-implemented `SystemNative_*` PAL, directory enumeration included |
| Low-level interop | `Unsafe.*` (incl. `Unbox<T>`), `NativeMemory`, the `Marshal` heap/struct/string family, `Marshal.GetFunctionPointerForDelegate`/`GetDelegateForFunctionPointer`, `MemoryMarshal` span shaping, custom `MemoryManager<T>`-backed `Memory<T>` |

**Managed native-implementation substitution.** A
`[Dn2Cpp.Runtime.NativeImplementation(module, entryPoint)]` static method
in any referenced assembly replaces calls to the matching bodyless
`[DllImport]` at transpile time — the call site lowers to a direct managed
call and the native symbol is never linked. The zlib, Brotli and Zstandard
codecs run in pure C# by default, including Zstandard dictionary training.
Pass `--no-default-ref DnZlib`, `--no-default-ref DnBrotli` or
`--no-default-ref DnZstd` to select the corresponding vendored native codec.

### Inline C++ method bodies

`[Dn2Cpp.Runtime.InlineCpp(body)]` gives a method a C++ body that the native
build runs instead of its IL, for a hot loop or a direct call into a platform
SDK's C API without a P/Invoke boundary. CoreCLR ignores the attribute and runs
the C# body.

```csharp
using System;
using Dn2Cpp.Runtime;

[InlineCppPreamble("""
    #include <cmath>
    """)]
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

- **Methods.** Static, non-generic, outside generic types, with a C# body,
  and not a static constructor. `[ForceInlining]`, `[HotPath]`,
  `[UnmanagedCallersOnly]`, `MethodImplOptions.Synchronized` and `[Obfuscate]`
  cannot be combined with it.
- **Signatures.** Parameters and the return are primitives (`bool` and `char`
  included), enums, pointers, function pointers, structs made only of these, or
  `ref`/`in`/`out` of them. Reference types, arrays, strings, ref structs and
  ref returns are rejected.
- **Placeholders.** `$name` is the parameter `name` at its C# type and width:
  `byte` is `uint8_t`, `char` is `char16_t`, an enum its underlying integer,
  and a struct is its generated type with fields `f_<field>`. Pointers and
  `ref`/`in`/`out` parameters point to these types, recursively: `bool*` stays
  `bool*`, `ref nuint` is `uintptr_t*` and `int**` is `int32_t**`. A function
  pointer is `void*`; cast it to its function type before calling it. `$$` is
  `$`, and a `$` not followed by an identifier stays. The body is not lexed as
  C++, so placeholders inside string literals and comments are replaced too.
  Names that start with `dn2cpp_` are reserved.
- **Returns.** Return the C# return type's natural C++ value; a nonzero integer
  returned from a `bool` method is `true`.
- **Preambles.** `[InlineCppPreamble(code)]` on the assembly, a type or the
  method holds code outside any function: `#include`, `#if`, declarations and
  helpers. A reachable `[InlineCpp]` method takes its assembly's, each
  enclosing type's from the outermost, then its own; each text is emitted once.
- **Translation unit.** The bodies and their preambles go to
  `generated_inlinecpp.cpp`, after `generated.h`, so a preamble reaches no
  other unit. A body is never inlined into its C# callers.
- **Calls.** Direct calls, delegates, function pointers and reflection
  `Invoke` all run the C++ body. The C# body is never compiled, so a constant
  C# body does not fold the call. A type that is not `beforefieldinit` runs its
  static constructor first, as a call does. `[HotPath(NoAlloc = true)]` rejects
  a call chain reaching an `[InlineCpp]` body because its effects cannot be verified.
- **Exceptions.** The body must not let a C++ exception escape; as with
  P/Invoke, C# `catch` does not see one.
- **Linking.** Name SDK libraries and frameworks with the CMake variables
  `DN2CPP_APP_LINK_LIBS` and `DN2CPP_APP_LINK_FLAGS`, or the editor's
  `dotnet/dn2cpp/extra_link_libs` and `dotnet/dn2cpp/extra_link_flags`. There
  is no include-path setting.
- **Hot update.** Patch methods run in the interpreter, so `--emit-patch`
  refuses a patch that would bake an `[InlineCpp]` method. Declare them in an
  assembly that is not hot-updated; patch code can call one in the base image.

Misuse fails the transpile with an `error:` naming the method. Both attributes
are matched by full name, so an assembly that does not reference
`Dn2Cpp.Runtime` may declare its own copies under the same names.

### Real third-party libraries

Not shims, not ports. Each of these gates restores the library's own package
from nuget.org, pins the restored assembly by SHA-256, transpiles the IL the
library actually ships against the tree-shaken real CoreLib, and diffs the
native binary's stdout and exit code against `dotnet` running the same
assembly — with the transpile itself required to report zero gaps and zero
cuts, and both sides' stderr required to stay empty.

| Library | What its gate drives | Gate |
|---|---|---|
| Lua-CSharp | Lua parsing and bytecode execution, closures, tables and metamethods, bit32/math/string/table libraries, host callbacks and source-generated `LuaObject` bindings, suspended async callbacks, coroutines, module caching and error recovery | `gates/build-and-run-luacsharp.sh` |
| MagicOnion.Client | Its source-generated NativeAOT client proxy first over a mock `CallInvoker`, then over a real `GrpcChannel`: a gate-only adapter carries the generated unary frame in a header so the YetAnotherHttpHandler HTTP/2 POST stays bodyless, while response unmarshalling, trailers and `UnaryResult` await cross the real transport | `gates/build-and-run-magiconion-client.sh`, `gates/build-and-run-magiconion-yetanotherhttphandler.sh` |
| MasterMemory | Source-generated typed tables over MessagePack data — database build/load, unique and non-unique indexes, composite indexes, exact/range/closest queries and forward/reverse views | `gates/build-and-run-mastermemory.sh` |
| MemoryPack | Source-generated formatters — object/struct/record, member ordering, `[MemoryPackConstructor]`, the serialization callbacks, unions over an interface and over an abstract base, version-tolerant and explicit layouts, the unmanaged whole-struct memcpy path, the `IBufferWriter` and `ReadOnlySequence` entry points | `gates/build-and-run-memorypack.sh` |
| MessagePack-CSharp | Source-generated indexed and map-keyed objects, ignored members and serialization constructors, collection formatters, interface unions, a custom formatter factory combined with `DefaultAot`, direct reader/writer use, `ReadOnlySequence` input and block-array compression through `MessagePack.LZ4` | `gates/build-and-run-messagepack.sh` |
| MessagePipe | In-memory, keyed, buffered and async pub/sub, request/response, request-all, global filter pipelines — resolved out of the real `Microsoft.Extensions.DependencyInjection` container | `gates/build-and-run-messagepipe.sh` |
| ZLinq | The zero-allocation LINQ pipeline: struct value-enumerator chains, aggregations, ordering, set operations, grouping and joining, materialization | `gates/build-and-run-zlinq.sh` |
| ZString | `Utf16ValueStringBuilder` and `Utf8ValueStringBuilder`, `ZString.Format`/`Concat`/`Join`, custom numeric formats | `gates/build-and-run-zstring.sh` |
| R3 | Subject subscriptions, `Where`/`Select`/`Scan`, resumable and terminal errors, `ReactiveProperty`, `Timer`, Channels-backed async enumeration | `gates/build-and-run-r3.sh` |
| RE:Dox | JSON/JSON5 DOM parsing and mutation, UTF-8 and stream input, DOX conversion, cloning, object/collection/constructor binding, scalar round-trips and custom converters through the library's reflection-based AOT fallback | `gates/build-and-run-redox.sh` |
| UniTask | The tier-2 custom-async-task lane on the .NET build: adoption is declined automatically and the library's own combinators, scheduler and cancellation model transpile as real IL | `gates/build-and-run-unitask.sh` |
| GDTask | The same tier-2 lane inside the real Godot engine | `gates/build-and-run-gdtask.sh` |

Lua-CSharp registers all standard libraries. The gate also exercises basic
protected calls, byte-stream output, fixed UTC dates and debug frame information.

A source generator's output is part of the subject, not a detail of the build:
Lua-CSharp's generated userdata bindings, MasterMemory's generated database and
tables, and the generated formatters for MemoryPack and MessagePack-CSharp live
in their driver assemblies, so the transpiled IL includes code no human wrote.
MasterMemory uses the default AOT formatter factory without resolver registration.
If a library would otherwise construct a formatter from an unknown runtime
type, the driver uses the library's documented AOT route and registers the
closed type explicitly.

RE:Dox runs with `AllowDynamicGenericConverters = false` on both sides so its
own reflection-based converters perform serialization without compiling
expression trees at runtime.

### Runtime services

- **Boehm-Demers-Weiser GC** (vendored from Unity Technologies' fork under
  `third_party/bdwgc/`, compiled with the runtime, thread-aware).
  `ArrayPool<T>.Shared` is a real size-bucketed pool. Modes: classic
  stop-the-world (console default) and Boehm incremental (Godot default,
  bounded frame pauses), with `DN2CPP_GC_INCREMENTAL` /
  `DN2CPP_GC_TIME_LIMIT_MS` / `DN2CPP_GC_STATS` overrides. Godot exports also
  accept `--dn2cpp-gc-incremental=0|1` as a user argument, with argument over
  environment over exported-default precedence; `DN2CPP_NO_GC=1`
  opts out to a calloc fallback. `-DDN2CPP_GC_BACKEND=upstream` swaps in
  vendored upstream bdwgc (`third_party/bdwgc-upstream/`) instead of the
  fork — a dev-only cross-check, not shipped.
- **Finalizers** — `Finalize` overrides detected at build time and
  registered at allocation *before* the ctor runs, matching .NET's
  partially-constructed-object semantics; a dedicated finalizer thread
  drains the queue, and `GC.SuppressFinalize`/`ReRegisterForFinalize` do
  real (de)registration. **`WeakReference`/`WeakReference<T>`** are real,
  on Boehm disappearing and long links, with .NET resurrection semantics;
  **`GCHandle`** supports all four `GCHandleType` values.
  `GC.GetTotalPauseDuration()` reports cumulative completed pauses in `TimeSpan`
  ticks, independently of `DN2CPP_GC_STATS`: stop-the-world windows with threads,
  synchronous full collections on single-threaded Wasm. Diagnostic histograms
  remain opt-in. Nonthreaded incremental collection cannot supply this measure
  and throws `PlatformNotSupportedException`; the no-GC allocator reports zero
  because no collections occur. Absolute timings are collector-specific.
- **Real OS threads** — `Thread`, `Task.Run`, `ThreadPool`,
  `Parallel.For`/`ForEach`/`Invoke` over `std::thread` and a real worker
  pool. **Real synchronization** — `Interlocked` → `__atomic_*`;
  `Monitor`/`lock` → per-object recursive mutexes; `Monitor.Wait`/`Pulse`,
  `SemaphoreSlim`, the event and countdown primitives,
  `ReaderWriterLockSlim`, `BlockingCollection<T>`, real `Timer`,
  `ThreadLocal<T>`/`[ThreadStatic]` → `thread_local`,
  `volatile`/`MemoryBarrier` → fences.
- **Reflection at Unity-IL2CPP parity** — the member-metadata APIs,
  `MethodInfo.Invoke`, `FieldInfo`/`PropertyInfo` get/set,
  virtual and generic virtual receiver dispatch, by-reference copy-back,
  `Delegate.DynamicInvoke`,
  `GetCustomAttributes`, `Type.GetType(string)`,
  `Activator.CreateInstance`, `MakeGenericType` over AOT-instantiated
  types (plus the typeof-only runtime-instantiation templates — see the
  boundary list above). `Type` objects are interned one per type-info handle, so
  `typeof(X)` and `GetType()` are reference-identical; retrieval is
  lock-free for statically-emitted types.
  CoreCLR's private `RuntimeTypeHandle.GetFirstIntroducedMethod` and
  `GetNextIntroducedMethod` enumerate VM method descriptors, not these metadata
  rows, and throw `PlatformNotSupportedException`. Use `Type.GetMethods` or
  `Type.GetConstructors`; ordinary reflection does not depend on those leaves.
  The non-public `RuntimeMethodHandle` MethodDesc-query InternalCalls likewise
  throw rather than treating VM pointers as native metadata. Public method and
  constructor attributes, generic queries and invocation use `MethodInfo` and
  `ConstructorInfo`; managed default-handle value, equality and validation paths
  retain their CoreLib behavior.
  The non-public `RuntimeFieldHandle` FieldDesc InternalCalls similarly throw;
  native `FieldInfo` metadata and accessors are not CoreCLR field descriptors.
  Managed default-field-handle validation and the native RVA array/span literal
  paths remain independent of these VM leaves. Field access QCalls retain the
  existing absent-CoreCLR import boundary and explicit native-binding options.
  `RuntimeTypeHandle.CompareCanonicalHandles` also throws: it compares CoreCLR
  canonical method tables for FieldDesc contexts, not ordinary type identity.
  Native type-info identities and generic-sharing placeholders are not those
  tables; public Type/TypeHandle equality and FieldInfo access remain independent.
  CoreCLR's private `Signature` blob-parser InternalCalls throw
  `PlatformNotSupportedException`: native reflection reads decoded metadata and
  does not construct CoreCLR `Signature` blobs. Managed wrappers retain their
  negative-offset fast paths; supported public parameter-modifier and
  function-pointer queries continue to use native signature metadata.
  Non-public `RuntimeTypeHandle` raw-VM type materialization likewise throws
  before reading CoreCLR MethodTable, TypeDesc or output-handle state. Its
  nullable wrapper still returns null for a zero handle. Native `Type.TypeHandle`
  and `Type.GetTypeFromHandle` use type-info identities, not CoreCLR pointers.
  The instance `RuntimeTypeHandle.GetRuntimeType` / `GetRuntimeTypeChecked`
  accessors return that same interned Type; only the checked accessor rejects
  a default handle, with CoreLib's invalid-handle `ArgumentNullException`.
  Its managed `RuntimeType` constructor stores the same native type identity;
  a null argument initializes a default handle, including in-place construction.
  Its managed interface-verification bridge validates both handles and type shapes,
  then uses the shared native assignability rules, including variance and arrays.
  This check does not implement the separate method-mapping surface of
  `Type.GetInterfaceMap`, which still depends on CoreCLR method descriptors.
  Its private `GetNumVirtuals` and managed `GetNumVirtualsAndStaticVirtuals`
  queries throw `PlatformNotSupportedException`: CoreCLR virtual-slot counts
  are not native dispatch slots or reflection-row counts. Public virtual calls
  and supported reflection APIs keep their native routes.
  Its managed `GetMethodAt` / `GetInterfaceMethodImplementation` lookups preserve
  their null, type-shape and slot validation, then throw
  `PlatformNotSupportedException`: native reflection rows are not CoreCLR
  MethodDesc values. Their raw QCall siblings retain native import binding.
  Its managed `GetGCHandle` / `FreeGCHandle` cache bridges preserve default-handle
  validation, then throw `PlatformNotSupportedException`: CoreCLR owns these
  cache slots through its LoaderAllocator. They are not public GCHandle slots;
  public `GCHandle`, `Type` and `Enum` keep their native implementations.
  Its managed `IsSZArray(RuntimeType)` helper uses native array identity,
  distinguishing vectors from rank-one non-SZ arrays and preserving null checks.
  The retained `RuntimeType.DeclaringMethod` getter reads the same native formal
  owner metadata as `Type.DeclaringMethod`, returning the typical method definition
  or null for a type parameter. Its private `RuntimeTypeHandle` bridge instead
  throws `PlatformNotSupportedException`: `IRuntimeMethodInfo` carries CoreCLR
  method descriptors, not native reflection rows. The raw QCall remains an import.
  `MethodInfo.GenericParameterCount` reads native method arity without allocating
  an argument array; definitions and constructed methods retain the same arity,
  independently of the declaring type's generic arguments.
  The managed `RuntimeTypeHandle.SatisfiesConstraints` bridge throws
  `PlatformNotSupportedException`: its private CoreCLR method contexts are not
  native reflection rows. Public generic construction keeps its existing native
  validation; the QCall sibling keeps the absent-import and explicit-binding paths.
  `RuntimeTypeHandle.CopyRuntimeTypeHandles` retains its managed copy bodies:
  spans reuse sufficient caller scratch storage or allocate a separate array,
  and the Type-array overload copies the same native handle values.
  The managed `RuntimeMethodHandle.ReboxFromNullable` and `ReboxToNullable`
  adapters instead use native nullable layouts: ordinary objects retain identity,
  raw nullable boxes normalize to null or a fresh underlying-value box, and
  materialization copies payload bits and managed references without numeric
  conversion. Reflection nullable returns and byref copyback share this representation.
- **P/Invoke** — `DllImport` end to end: `string[]` write-back, delegates
  as native function pointers, non-blittable structs, blittable
  `[MarshalAs(ByValArray)]`. User imports bind lazily through
  `DllImportResolver` and the platform loader; `--direct-pinvoke` is the
  static-link opt-in. The supported marshalling surface is
  enumerated one feature per row in `docs/PINVOKE-MARSHALLING.md`.
- **Stack traces** — captured at throw and resolved by native function entry.
  A name-only table keeps native frames named even if their reflection rows
  are stripped. The opt-in `--shadow-stack` adds emitter-baked frame names
  that survive `-O2` inlining and exist on WASM, and makes the current-stack APIs real.

### Godot integration

The Godot lanes use different bridges (the full lane descriptions are
under *Backends* above):

- **Mono-module drop-in.** A real `Godot.NET.Sdk` game and the real
  `GodotSharp.dll` transpile together. Engine calls use the
  `godotsharp_*` function-pointer array through `calli`; the managed script
  bridge preserves existing C# script attachments. No
  `extension_api.json` intrinsics or GDExtension registration are involved.

- **GDExtension engine calls** go through a registry of method binds built
  from `extension_api.json` and a generic ptrcall path. All builtin value
  types round-trip; the shim lane reaches essentially the whole non-vararg
  instance-method surface plus the static and virtual populations — enums
  and bitfields, math PODs + RID, packed arrays ↔ managed arrays, a tagged
  `Variant`, engine-backed `Godot.Collections.Array`/`Dictionary` and typed
  arrays, `Callable` (including delegate-backed) and `Signal`, varargs and
  statics.
- **GDExtension scene-tree integration** — `Godot.Node`-derived C# classes are
  placeable in scenes and every `_*` virtual whose signature the codec
  models is overridable (reverse-dispatch trampolines generated per class),
  not just the lifecycle/input set. **`Godot.RefCounted`** lifetimes,
  including C#-`new`-created ones, survive engine hand-off.
- **GDExtension bindings generation** — `dn2cpp --generate-bindings extension_api.json`
  regenerates `src/GodotSharpShim/` and the transpiler's engine-call map
  from the same source of truth, implicitly inside every Godot-lane gate
  that exercises this bridge.
  Engine bindings are generated, never hand-listed: widening the supported
  marshalling shapes in `src/Dn2Cpp.Godot/GodotApi.cs` is how a filtered-out
  method starts working.

### Tooling

- **Self-hosting.** Both the Godot-free `src/Dn2Cpp.Cli.Console/` and the
  full CLI reach a **fixpoint**: the natively built dn2cpp re-transpiles
  its own source byte-identically (`gates/selfhost-emit.sh`,
  `gates/selfhost-emit-console.sh`) — a whole-program stress test of the
  core at real-application scale, with no .NET runtime dependency.
- **Gap-inventory measurement** (`--measure`) records a body's compile
  failure as a gap row instead of aborting the run, so it can drain a whole
  real-world assembly and report what would not emit.
- **Parallel transpilation** uses the host's logical processor count as its
  default concurrency ceiling and adapts worker fan-out to each batch of
  reachable method bodies, including `--measure`. Pass `--jobs <n>` to set an
  explicit ceiling, or `--jobs 1` for serial execution.

## Optimization

Reflection trimming changes which members can be discovered; it is distinct
from optimizations that only change how those members are stored.

- **Canonically shared generics** (IL2CPP-style). Instantiations whose C++
  layout coincides collapse to placeholders: enum and sub-8-byte integer
  arguments to width-preserving placeholders, every reference argument to
  one `CnRef`. So `Dictionary<int,string>` and `Dictionary<SomeEnum,object>`
  share every non-ctor body, and generic *method* instantiations share too.
  Instantiation-dependent values (typeof, statics, `newarr`,
  `Comparer<T>.Default`) come from a per-instantiation RGCTX table, with a
  per-method monomorphic fallback for bodies that would bake exact identity.
  `--no-shared-generics` restores full monomorphization byte-identically.
- **Reachability tree-shake** from roots — an unreached method is never
  transpiled, which is what lets a large assembly import at all.
- **Translation-unit splitting** — generated C++ is cut into TUs the native
  build compiles in parallel.
- **Highway SIMD backend** (CMake `DN2CPP_USE_HIGHWAY`) behind the
  portable-SIMD surface; `-DDN2CPP_USE_HIGHWAY=OFF` returns to the scalar
  emulation, byte-identically in behavior. Platform-specific hardware
  intrinsics lower per family; see *Transient limitations*.
- **Reflection trim level** controls which types keep their member tables.
  Conservative (the previous High policy) keeps application types and broadly
  referenced types. Aggressive keeps tables for statically recognized member
  lookups, enumerations and attribute reads, plus explicit preservation and
  tables required by the runtime. Merely identifying a closed type, for example
  with `typeof(T)`, does not keep its member tables in Aggressive mode. This does
  not remove type identity. Aggressive keeps constructor tables only for those
  types, recognized construction targets and the types a backend's runtime
  constructs; reflection over any other type's constructors, including
  `Activator.CreateInstance`, is refused. Aggressive also leaves out an
  interface definition that only implementers' interface lists name, so
  `GetInterfaces` and `GetInterface` can report a subset of the implemented
  interfaces; compiled casts, interface calls and variance are unaffected.
  A query requiring trimmed tables throws `PlatformNotSupportedException`
  rather than answering empty; preserve its target with `--reflection-root`
  or use a less aggressive level. A backend can keep the field rows its
  runtime reads by name on such a type; only an exact-name, case-sensitive
  `GetField` answers from them. Unknown method or constructor lookups can
  warn even with None: unreached library members can lack rows.
  A reflection root by itself does not make method bodies executable.
  A concrete named property lookup on a runtime-owned type can retain that
  property's row with its declared accessors. Property enumeration includes
  those rows and the native catalog, not every property declared by CoreLib.
  Accessor bodies still require the usual reflection invocation reachability.
  On a runtime-owned boxed primitive, a recognized typed `GetMethod` can
  retain an exact non-generic overload with an ordinary primitive signature.
  These additional rows are not exposed to name-only lookup or enumeration,
  which cannot assume the retained overload is the only one. A typed lookup
  alone does not retain the method's body.
  A named `Task.FromResult<TResult>` lookup can reuse the closed rows selected
  by a recognized `MakeGenericMethod` with known type arguments. This does not
  add those rows to `GetMethods` or `GetMember`, or compile new instantiations
  at run time.
- **Reflection metadata storage** defaults to packed records. Types marked with
  `[NoCompressMetadata]` (including derived classes), or named by
  a surviving `typeof` in reachable IL, use native rows for their own reflection
  metadata and members. Runtime-owned types such as `System.String` always use
  native rows. `--no-metadata-compression` forces native, uncompressed rows for
  all metadata. The choice changes storage, without changing reflection roots.
- **GC modes and unscanned allocation** — stop-the-world or incremental
  (bounded frame pauses); arrays with no reference fields allocate through
  the unscanned allocator, so the collector never traces them.
- **Native inlining.** For eligible methods of at most 128 IL bytes,
  `MethodImplOptions.AggressiveInlining` places the body in the shared C++
  header with the native compiler's force-inline qualifier when available.
  Apply `[Dn2Cpp.Runtime.ForceInlining]` to bypass the size limit.
  Promoted methods that use `stackalloc` (IL `localloc`) use ordinary C++
  `inline` to preserve per-call stack allocation lifetimes inside loops.
  The same applies to cycles of direct calls or
  known method-address references among force-inline candidates.
  An explicit force-inline request conflicts with `NoInlining`, `FastMath`,
  or the `Speed` optimization level. The CLR ignores `[ForceInlining]`.
- **Constant-specialized paths.** `Dn2Cpp.Runtime.CppIntrinsics.IsKnownConstant(int)`
  asks whether Clang or GCC can prove the argument constant at a direct call site.
  Put the probe inside a `[ForceInlining]` method to expose its callers' values.
  A constant need not be recognized. The CLR, unsupported compilers and indirect
  calls return false; both paths must compute the same result. The argument is
  evaluated once even when the result is false.
- **Per-method optimization.** A bare `[HotPath]` specializes generic
  instantiations and uses the normal compilation flags and inlining rules.
  Use `[HotPath(OptimizationLevel = HotPathOptimizationLevel.Speed)]` to
  request `-O3` on GCC/Clang and apply any ISA flags from `DN2CPP_HOT_ARCH`.
  MSVC uses its usual `/O2` with those ISA flags. `FastMath = true` relaxes
  floating-point semantics independently at either optimization level.
- **The transpiler's own resource use is bounded.** Monomorphization is
  capped on nesting depth and on total count and fails loudly naming what
  drove it; emission streams its translation units to disk rather than
  holding the program's text; a specialization, a method signature or a
  field type nothing asks about is never decoded. `--max-heap-mb` is an
  opt-in managed-heap ceiling that fails naming the phase.

Planned: devirtualization, unused-method elimination
via ILLink integration, incremental transpilation (per-method differential
C++ generation), and `#line` debug info mapping generated C++ back to C#.

### LINQ variant

`System.Linq` carries a size-optimized and a speed-optimized implementation of
its operators, and `Enumerable.IsSizeOptimized` selects one. Generated
applications run the size-optimized variant by default, NativeAOT's default:
the speed-optimized variant instantiates dedicated iterator classes per source
shape and element type, and an ahead-of-time image carries them as code whether
or not they run. Pass `--fast-linq` to either CLI to run the speed-optimized
variant, CoreCLR's default behavior, at the cost of image size:

```bash
dotnet run --project src/Dn2Cpp.Cli -- MyApp.dll --auto-ref -o out --fast-linq
```

For Godot, add the flag to
[`dotnet/dn2cpp/extra_transpile_args`](docs/EDITOR-EXPORT-DESIGN.md#3-export-ux-in-the-fork).

The default also runs `Select` over another operator's result through
`Select`'s own iterator where that operator's fused iterator only saves time:
`Where(...).Select(...)` over a source that is not an `IList<T>`, and
`OfType<T>().Select(...)`. NativeAOT's size-optimized variant does so only for
value-type results; `--fast-linq` keeps the fused iterators.

Enumerating a query yields the same elements in both variants. The default
differs from CoreCLR in:

- how often a selector or predicate runs where the speed-optimized variant
  answers from part of the sequence: over a `List<T>`, `Select(...).Last()`
  runs the selector once in the speed-optimized variant and for every element
  in the size-optimized one;
- `TryGetNonEnumeratedCount`, which answers false over `Select` of a list or an
  array;
- `Contains` over an operator wrapping a collection (`Append`, `Prepend`,
  `Concat`, `Reverse`, `OrderBy`, `Order`, `Distinct`, `DefaultIfEmpty`,
  `Union`), which compares with the default comparer instead of asking the
  wrapped collection's own `Contains`, so a `HashSet<T>` built with a custom
  comparer answers differently;
- the concrete iterator types;
- speed: queries over arrays and `List<T>` lose their dedicated fast paths, so
  `Where(...).ToList()` or `Select(...).ToArray()` is several times slower, and
  the `Select` chains above enumerate through one more iterator.

### MSVC floating-point mode

Generated applications use `/fp:strict` by default on MSVC to preserve
signaling NaN representations through optimized calls. Pass `--fp-mode precise`
to either CLI to opt into `/fp:precise`:

```bash
dotnet run --project src/Dn2Cpp.Cli -- MyApp.dll --auto-ref -o out --fp-mode precise
```

This can improve numerical hot loops but permits signaling NaNs to become quiet
and does not preserve changes to the floating-point environment. It affects all
generated application code, including transpiled BCL code. Methods explicitly
marked `[HotPath(FastMath = true)]` keep their `/fp:fast` setting. Other native
compilers retain their existing options.

The generated output records the choice for CMake. Re-transpiling without the
option, or with `--fp-mode strict`, restores the default on the next native
build. For Godot, pass the pair through
[`dotnet/dn2cpp/extra_transpile_args`](docs/EDITOR-EXPORT-DESIGN.md#3-export-ux-in-the-fork).

### Choosing reflection metadata storage

Metadata compression is enabled by default in both CLIs. Pass
`--no-metadata-compression` to force all metadata to use native, uncompressed
rows, including types explicitly selected as `packed`. In the forked editor's
dn2cpp export settings, turn off **Compress Metadata**
(`dotnet/dn2cpp/compress_metadata`) for the same result. This setting defaults
to enabled, including in existing presets that omit it.

With compression enabled, the storage policy is:

Generated types marked with `[Dn2Cpp.Runtime.NoCompressMetadata]`, including
derived classes, use native metadata. Otherwise, types recognized by a surviving
`typeof` use native metadata and other generated types use packed metadata.
An explicit per-type selector takes precedence over both the attribute and
automatic choice. Runtime-owned types always use native metadata.

Reflection member and parameter `ToString()` are diagnostic text, not exact
CLR signatures. They use the signature when it is available and otherwise
fall back to the name. `CustomAttributeData.ToString()` shows the attribute
type only; read its argument properties for values. This does not change
`Name`, `FullName`, member discovery, or invocation.

```csharp
using Dn2Cpp.Runtime;

[NoCompressMetadata]
class Model { }

class DerivedModel : Model { } // Inherits native metadata storage.

sealed class FastReflectionAttribute : NoCompressMetadataAttribute { }

[FastReflection]
class SaveData { }
```

The marker accepts classes, structs, interfaces, enums and delegates. Custom
attributes derived from `NoCompressMetadataAttribute` also select native storage,
including through an inheritance chain in a referenced assembly. A generic type's
marker applies to its open definition and each emitted constructed type. The
choice passes down class inheritance only; it does not spread to enclosing or
nested types, array types, generic arguments, or interface implementations.
The type's own member, parameter and custom-attribute rows follow its format.
This controls storage only: use `[Preserve]` or other retention settings to keep
types and members that would otherwise be stripped.

Use the repeatable `--reflection-metadata <type>=native|packed` option to
override the attribute or automatic choice for an exact type. Quote selectors
containing shell punctuation:

```bash
dn2cpp app.dll --auto-ref --reflection-metadata 'App.SaveRecord=native'
dn2cpp app.dll --auto-ref --reflection-metadata 'App::App.Box`1[System.Int32]=packed'
```

Names use their CLR namespace, `+` between nested types, and backtick arity for
generic definitions. A closed type appends its comma-separated type arguments
in brackets; arrays use `[]` or `[,]`. An optional assembly simple name followed
by `::` disambiguates the owning assembly. Names and formats are case-sensitive.
Assembly qualifications inside generic argument lists are not supported.
Each selector matches only that exact shape: choosing ``App.Box`1`` affects the
open definition, and choosing ``App.Box`1[System.Int32]`` affects that close alone.
Duplicate, overlapping, ambiguous, or unmatched selectors are errors. A
runtime-owned type represented in the loaded metadata accepts `native`;
selecting `packed` for it is unsupported while compression is enabled.
`--no-metadata-compression` overrides even those selectors to native storage.
A type absent from the load set is unmatched even if the runtime has a builtin
implementation. Selector syntax, matching, ambiguity and overlap are validated
even when their storage choice is overridden.

Open generic definitions retain their defining assembly, even when another
assembly declares the same CLR name. Their metadata storage choices are likewise
independent: a marker, surviving `typeof` or qualified selector applies only to
that assembly's definition. Closed generic types retain their individual choices.

Automatic selection recognizes `ldtoken <type>` followed by
`System.Type.GetTypeFromHandle`, allowing intervening `nop` instructions.
It includes reachable library code and resolves `typeof(T)` in each reached
closed generic context, including contexts whose bodies are shared. A type
comparison removed by constant folding contributes no selection. The choice
does not spread to base types, generic arguments, or array elements. A type
with no reflection-only fields needs no cold row in either format.

Serialized attribute arguments, type-name strings, and custom IL that passes a
type handle through locals or other instructions do not trigger this automatic
choice. Use an explicit selector when those types need native storage. Storage
selection never retains a type or member removed by ILDiet or
reflection trimming; use the preservation controls independently.

## Repository layout

| Path | Contents |
|------|----------|
| `src/Dn2Cpp.Transpiler/` | Core: `Compilation` / `MethodCompiler` / `CppEmitter` / `PatchConverter`; `ConsoleBackend` |
| `src/Dn2Cpp.DotnetModule/`, `src/Dn2Cpp.Godot/` | The two Godot backends (mono-module drop-in; GDExtension + engine-call intrinsics + `BindingGenerator`) |
| `src/Dn2Cpp.Cli/`, `src/Dn2Cpp.Cli.Console/` | CLI (output assembly `dn2cpp`) and the self-host trimmed CLI |
| `src/Dn2Cpp.Runtime/` | Always-referenced support: `SZArrayEnumerable<T>`, `HotUpdate`, the `NativeImplementation` attribute |
| `src/Dn2Cpp.Build/` | Targets-only MSBuild package — `dotnet publish` → native binary |
| `src/GodotSharpShim/` | "Fake GodotSharp" shim, generated from `extension_api.json` |
| `runtime/core/` | Object model, strings, arrays, exceptions, GC integration; `intrinsics/` (native intrinsic TUs); `platform/` (PAL: `posix/`, `wasm/`, `windows/`, `reference/`); `dn2cpp_interp.cpp` (hot-update loader + interpreter) |
| `runtime/godot/`, `runtime/dotnetmodule/` | Table-driven GDExtension bridge; `modules/mono` drop-in glue |
| `runtime/CMakeLists.txt` | Sole native build backend (Ninja); gates thin-wrap it |
| `internal/DnZlib/`, `internal/DnBrotli/`, `internal/DnZstd/`, `internal/DnHttp/` | Managed-swap libraries shipped as conditional default references |
| `third_party/` | Vendored: `bdwgc/`, `bdwgc-upstream/` (alternate GC source tree, `DN2CPP_GC_BACKEND=upstream`), `zlib/`, `brotli/`, `zstd/`, `highway/`, `curl/`, `mbedtls/`, `nghttp2/`, `cacert/`, `gdextension_interface.h` (see License) |
| `samples/dotnet/` | Themed feature buckets — one `*.cs` per feature, driven by a themed gate |
| `samples/godot/`, `samples/godot-dotnet/`, `samples/native/` | GDExtension + Godot.NET.Sdk + hot-update projects; drop-in and editor-export projects; a small C library for P/Invoke testing |
| `gates/` | The regression suite (`build-and-run-*.sh`), `run-all-gates.sh` (parallel runner), `pre-merge.sh` (the merge gate), `_common.sh` (shared helpers) |
| `docs/` | `ARCHITECTURE.md` (internals), `STATUS.md` (backlog landing page), `BPI-FORMAT.md` (hot-update binary spec), `EDITOR-EXPORT-DESIGN.md`, `RELEASE.md` (cutting an editor release; `RELEASE.ja.md` translates it), `EDITOR-GUIDE.ja.md` (Japanese only — what a release's notes link for using the packaged editor), `PORTING.md`, `PINVOKE-MARSHALLING.md` |

## Design principles

- **IL2CPP-style "explicit vtable + C-style functions".** No C++
  `virtual`; dispatch goes through the vtable pointer in the object
  header. Generated code stays predictable, which eases GC / reflection /
  metadata integration.
- **The evaluation stack is modeled as single-assignment temporaries**,
  spilled to per-depth normalized variables at basic-block boundaries.
- **Deterministic generation** — the same input yields byte-identical
  output. Nothing in the environment may change what a successful
  transpile emits, which is what makes the self-host fixpoint checkable.
- **The runtime is a minimal object model + strings + arrays;** BCL
  semantics come from transpiling the real CoreLib. Intrinsics are a
  targeted optimization surface, not a semantics oracle.
- **Strings are UTF-16**; UTF-8 conversion happens only at the console /
  Godot / P/Invoke boundary.
- **A limit refuses out loud.** An unsupported shape is a transpile-time
  error or a catchable exception naming the type and the remedy — never a
  silently wrong answer.

## Non-goals & known issues

### Permanent non-goals

Boundaries dn2cpp shares with the IL2CPP family, plus a few forced by the
AOT model itself. These are settled, not deferred — each line says why, so
it does not come back as a ticket.

- **`System.Reflection.Emit` / runtime code generation / `dynamic` / DLR /
  expression tree `Compile`.** There is no JIT to emit into. Interpreting
  BPI bytecode does *not* fall under this — the interpreter never emits
  native code.
- **`MakeGenericType`/`MakeGenericMethod` over missing AOT instantiations.**
  A closed instantiation that satisfies its declared constraints still needs
  executable code in the image. A missing instantiation raises a catchable
  `PlatformNotSupportedException`. `System.Text.Json` avoids the boundary
  through source-gen; reflection-based `Serialize` and `Deserialize<T>` stay
  carved out.
  Open Type and MethodInfo compositions retain metadata identity and signature
  queries, but cannot allocate objects, invoke methods or bind delegates.
  The one class-side carve-in is the typeof-only runtime-instantiation
  template (a definition whose bodies never give a type argument value
  semantics — asserted by `gates/build-and-run-reflect-types.sh`, section
  `ReflectRuntimeInstantiationSubset`); everything else stays the boundary.
  Generic virtual overrides on the definition and its generic bases are
  included; a body that instantiates a generic method over the definition's
  own type parameter is not.
  A generic base may reorder or omit the level's bare type parameters;
  repeating parameters or mixing them with constant or constructed arguments
  remains outside this subset.
- **`__arglist`**, and varargs or HasThis function-pointer signatures.
- **`res://` / `user://` translation inside `System.IO` (Godot lane).**
  Convert first with `ProjectSettings.GlobalizePath(...)`, or take the
  writable root from `OS.GetUserDataDir()`. A transparent translation is
  not a missing feature but a trap: in an exported game `res://` lives
  inside the PCK where `open(2)` cannot reach it, so it would work in the
  editor and break in the shipped game.
- **COM interop / `BStr` / `SafeArray`** — they depend on the COM/OLE
  runtime and are not portably implementable. `ByValArray` (blittable
  elements) and `FunctionPtr` callbacks (including stored callbacks invoked from
  foreign native threads) *are* implemented; `ByValTStr` and `ByValArray` over
  non-blittable elements are not, and a `[MarshalAs]` the struct marshaller does not
  implement **refuses the crossing at transpile time**, naming the field.
  **Windows 32-bit P/Invoke ABI details** (stdcall decoration, 32-bit
  layout) go with it: dn2cpp is 64-bit-only.
- **Named/historical time zones, per-culture *date* formatting, and
  localized culture/time-zone names.** The real IL depends on ICU + TZif,
  and faithful name data is not one table but cultures × UI languages — a
  partial one would answer right in English and silently wrong in German.
  Culture-aware **numeric** formatting uses the host locale to select frozen
  per-target data. Its CLR/ICU reference contract is explicit (see
  [CONTRIBUTING.md](CONTRIBUTING.md)); deployment ICU versions do not change
  native behavior.
- **String comparison / collation is ordinal only.** No culture-sensitive
  comparison; `RegexOptions.Compiled` likewise degrades to the interpreter
  by design (same results, NativeAOT posture).
- **`Utf8JsonReader` over multi-segment `ReadOnlySequence<byte>`** (the
  rope/stream path). `Deserialize(string)`/`Deserialize(byte[])` take the
  single-segment fast path and never reach it.
- **`decimal`'s non-standard format specifiers and per-culture currency
  precision** go through `double` (15–17 digits).
- **Structural equality/hash is *synthesized* for a struct that overrides
  neither `Equals` nor `GetHashCode`** (`ValueType.Equals` is a QCall
  extern, so a field walk is the only road). When a comparison reaches
  the built-in `Equals` of an `[InlineArray(N)]` value, it throws
  `NotSupportedException`. The synthesis declines —
  loudly, at the use site — explicit layout (overlapping fields are a
  union a walk would double-count), hashing `[InlineArray(N)]` values and
  `[MarshalAs(ByValArray)]` fields, pointer / function-pointer /
  `TypedReference` fields, and a field typed `System.Enum`. A hot-update
  patch likewise cannot demand a *new* structural equality on a
  base-image struct: the bodies are minted at the base image's reach time,
  so an unmatched import fails loudly at load.
- **Canonical-shared static-virtual dispatch (generic math) has no rgctx
  slot mechanism.** A shared body whose `TSelf` resolves a static-virtual
  member expands per instantiation instead. Every unresolvable case is a
  loud transpile error, never a silent miscompile.
- **A spawned thread's post-`await` tail is not resumed once that thread
  exits.** Nothing pumps a dead thread's cooperative queue, and re-homing
  a half-suspended state machine would have to migrate its owner-only
  timer queue and virtual clock — exactly what makes single-threaded async
  deterministic and byte-identical.
- **Async file I/O runs sync-over-async.** `FileOptions.Asynchronous` is
  masked off every open, so `FileStream.IsAsync` answers `false`, and the
  base `Stream.ReadAsync`/`WriteAsync` slots dispatch through the
  subclass's own `Read`/`Write` and hand back a completed `Task` (only a
  subclass overriding *neither* async overload takes that path). There is
  no IOCP implementation and none is planned. Results are unaffected; what
  is lost is the *reported* asynchrony.
- **Web saves depend on the mount.** The default MEMFS lasts for the page
  session. Godot Web exports synchronize `System.IO` changes under the
  globalized `user://` directory to IndexedDB asynchronously. Reloading before
  the browser commits a save can lose the latest changes.
- **A user `[DllImport]` whose native side fills an `[Out] byte[]` with a
  syscall** would be unsafe under a collector that write-protects heap pages
  to recover dirty bits — a kernel store into such a page returns `EFAULT`
  rather than faulting into the GC's handler. The vendored fork's MANUAL_VDB
  build never does that, so managed arrays cross unpinned and uncopied by
  design; ask `dn2cpp_gc_kernel_write_unsafe(p)` and stage through your own
  buffer, as the PAL's own syscalls do, should that ever change.
- **Hand-written runtime types refuse `MemberwiseClone`** (`Thread`,
  `SemaphoreSlim`, `CountdownEvent`, `Barrier`, `ReaderWriterLockSlim`,
  `Timer`, `ManualResetEventSlim`, and `WaitHandle` with the event handles
  derived from it — `EventWaitHandle`, `ManualResetEvent`,
  `AutoResetEvent`): their C++ representation solely owns native state,
  so a bitwise copy would make two owners of one resource. The refusal
  is a catchable `PlatformNotSupportedException` naming the type.

### Transient limitations

These are open work, not boundaries — **[GitHub Issues](https://github.com/takuma-komatsu/dn2cpp/issues?q=is%3Aissue%20is%3Aopen)
is the authoritative list**. Representative examples as of now: the forked
editor's distributable `.app` is ad-hoc signed and not notarized. iOS
*device* execution is likewise unverified (provisioning required) — the
simulator lane is E2E-verified and the device build path is exercised
headlessly. The platform-specific `System.Runtime.Intrinsics` families
(`X86.*`, `Arm.*`, `Wasm.*`) form one capability contract: a family answers
`IsSupported` from the target's run-time CPU detection and required build
capabilities only once its whole instruction surface lowers, a promotion
`gates/build-and-run-platform-isa-surface.sh` decides from the generated
table `src/Dn2Cpp.Transpiler/CoreIntrinsics.PlatformIsa.g.cs`. Every other
family answers false, so the BCL software fallback runs, and calling one of
its instructions throws `PlatformNotSupportedException` exactly as .NET does
when `IsSupported` is false. Every family with feature bits lowers: the `X86.*`
families through AVX-512 and AVX10, `Arm.ArmBase`, `Crc32`, `AdvSimd`, `Aes`,
`Sha1`, `Sha256`, `Dp` and `Rdm`, and `Wasm.PackedSimd`. A family without
feature bits answers false on every CPU: `Arm.Sve`, `Arm.Sve2`, `Arm.SveSha3`
and `Arm.SveSm4` have no fixed register width, and `Arm.Sha3`, `Arm.Sm4` and
`X86.Avx512Bmm` have no lowering. `X86.AvxVnni` uses VEX when available or
the AVX-512 VNNI encoding on .NET's AVX512v3 group; its `V512` API requires
the latter. Like .NET, dn2cpp keeps `Avx10v2`
and the V512 `AvxVnniInt8` / `AvxVnniInt16` surface disabled until the positive
run-time opt-in `DN2CPP_ENABLE_AVX10V2=1`. AVX10.2 also uses a compiler-intrinsic
capability: a compiler without the checked spellings reports those families
false and compiles the same throwing stubs used on a foreign architecture.
AVX10.2 execution on real hardware remains unverified.
`Wasm.PackedSimd` lowers, but a wasm module
either carries SIMD instructions or can load on an engine without them, so
it answers true only in a `DN2CPP_WASM_SIMD` (`-msimd128`) build. Godot Web
game modules enable it by default to match the shipped engine templates;
standalone Wasm console builds leave it off.
The opt-in only permits detected hardware; it cannot invent it.
`DN2CPP_CPU_FEATURES` then masks detection for tests
(`none`, `all`, a family list with what each family implies, `-Name` to
exclude) and never widens it;
`DN2CPP_CPU_FEATURES_DIAG=1` prints the detected, allowed and effective sets
once on stderr. Portable SIMD remains available through Highway.

Direct `Assembly.GetExecutingAssembly()` calls return the calling method's
assembly. Invoking it through a delegate, managed function pointer, or reflection
throws `PlatformNotSupportedException` instead of guessing the caller.
`MethodInfo.Invoke` wraps that exception in `TargetInvocationException` by
default; `BindingFlags.DoNotWrapExceptions` suppresses the wrapper. Call the
method directly and pass the resulting assembly instead.

### Runtime quirks

- **The first `godot --headless --import` may abort in editor doc-gen
  teardown** — a headless doc-gen bug on the Godot side.
  `extension_list.cfg` is already written before the abort, so execution
  is unaffected; the gates tolerate it with `|| true`.

## Roadmap

- **Publish the packages** — `dn2cpp` as a dotnet tool and `Dn2Cpp.Build`
  as an MSBuild package, so neither the tool nor a console publish needs a
  clone.
- **Notarize the distributable editor** — the packaged `.app` is ad-hoc
  signed today; notarizing it means auditing the hardened-runtime
  entitlements an editor needs to spawn a host `clang++` from outside the
  bundle and its own cmake, ninja, node and Emscripten clang from inside
  it.
- **Optimization** — the planned items are listed at the end of
  *Optimization* above.
- **2D game showcase** — prove the pipeline on a real game scene rather
  than on feature samples.
- **Cross-platform expansion** — extend the PAL + CMake foundation toward
  the remaining targets, reaching IL2CPP's original proposition: any IL to
  any platform, natively. (Console SDKs live behind NDAs and cannot be
  carried here; the PAL contract and a portable reference implementation
  are in-tree so a port needs no core changes.)

Open work: [GitHub Issues](https://github.com/takuma-komatsu/dn2cpp/issues?q=is%3Aissue%20is%3Aopen).

## Contributing

External contributions are welcome — `CONTRIBUTING.md` is the guide. Read
`AGENTS.md` first (build, gates, module boundaries, code style) and the
*Permanent non-goals* above.

The merge gate runs Debug by default. For PRs that change no Godot-specific
files, a passing `./gates/pre-merge.sh --skip-godot` is sufficient to merge.
For Godot-specific changes, `./gates/pre-merge.sh` must pass on a machine
with the Godot toolchains. Xcode-only gates are excluded when Xcode is absent.
The receipt names them, and Windows/Linux can satisfy the Godot-inclusive
check. `--skip-xcode` excludes them explicitly and `--require-xcode` selects
them even without Xcode. `AGENTS.md` defines the file scope, and hosted smoke
CI does not replace either merge check. For local verification:

```bash
./gates/build-and-run-sample.sh          # console: C# → IL → C++ → native
./gates/build-and-run-multiassembly.sh   # multi-assembly (-r)
./gates/pre-merge.sh --skip-godot        # strict Debug non-Godot merge check
```

A failing gate is listed in `$LOGDIR/_failures.txt` with its log, a skipped
one in `$LOGDIR/_skips.txt` with its reason — **a skip is not a pass.**

### Pull request size

Large diffs — especially ones produced by vibe coding (AI-generated,
low-intent, sweeping changes) — are generally not accepted, due to
review cost and supply-chain-attack risk. If you want to send a large
change, please reach out beforehand to [@troubear](https://x.com/troubear).

Note that the maintainer isn't very comfortable in English, so
reaching out in Japanese is appreciated (English is fine too).

## License

dn2cpp is licensed under the [MIT License](LICENSE).

ILDiet uses Mono.Cecil under its [MIT license](src/ILDiet/Mono.Cecil.LICENSE.txt).
The companion payload includes that license.

Vendored third-party components keep their own licenses:

- `third_party/bdwgc/` — Unity Technologies' bdwgc fork, permissive
  **bdw-gc** license
  ([provenance](third_party/bdwgc/DN2CPP-VENDORED.md),
  [`LICENSE`](third_party/bdwgc/LICENSE))
- `third_party/bdwgc-upstream/` — pre-fork upstream bdwgc 8.2.8,
  dev-only alternate backend, same permissive **bdw-gc** license
  ([provenance](third_party/bdwgc-upstream/DN2CPP-VENDORED.md),
  [`LICENSE`](third_party/bdwgc-upstream/LICENSE))
- `third_party/zlib/` — classic zlib 1.3.2, **zlib** license
  ([`third_party/zlib/LICENSE`](third_party/zlib/LICENSE))
- `third_party/brotli/` — google/brotli 1.2.1, **MIT**
  ([`third_party/brotli/LICENSE`](third_party/brotli/LICENSE))
- `third_party/zstd/` — Zstandard from .NET's native compression library,
  **BSD 3-Clause** ([provenance](third_party/zstd/DN2CPP-VENDORED.md),
  [`LICENSE`](third_party/zstd/LICENSE), [component notices](third_party/zstd/THIRD-PARTY-NOTICES.txt))
- `third_party/highway/` — Google Highway 1.4.0, **Apache License 2.0 /
  BSD 3-Clause**
  ([`third_party/highway/LICENSE`](third_party/highway/LICENSE))
- `third_party/curl/` — curl 8.21.0, the permissive **curl** license (an
  MIT/X derivative)
  ([`third_party/curl/COPYING`](third_party/curl/COPYING))
- `third_party/mbedtls/` — Mbed TLS 3.6.7, dual **Apache-2.0 OR
  GPL-2.0-or-later**; dn2cpp elects **Apache-2.0**, because a GPL election
  would change the license of everything a dn2cpp-built binary links
  ([`third_party/mbedtls/LICENSE`](third_party/mbedtls/LICENSE) carries both
  texts)
- `third_party/nghttp2/` — nghttp2 1.70.0, **MIT**
  ([`third_party/nghttp2/COPYING`](third_party/nghttp2/COPYING))
- `third_party/cacert/` — the Mozilla CA bundle as curl distributes it,
  **MPL-2.0** — the one non-permissive license here. `cacert.pem` carries
  provenance but no license text, so this line is the record
- `third_party/gdextension_interface.h` — Godot GDExtension header,
  **MIT** (license text embedded in the file header)

The managed backends under `internal/` carry the following licenses.

- `internal/DnZlib/` — a pure-C# zlib ported from zlib 1.3.2, so it ships
  under the **zlib License**, its upstream's own terms, and carries
  zlib-ng / fast_zlib notices besides
  ([`internal/DnZlib/LICENSE`](internal/DnZlib/LICENSE),
  [`internal/DnZlib/THIRD-PARTY-NOTICES.txt`](internal/DnZlib/THIRD-PARTY-NOTICES.txt))
- `internal/DnBrotli/` — a pure-C# brotli ported from google/brotli 1.2.1,
  whose upstream is MIT, so it ships under **MIT**
  ([`internal/DnBrotli/LICENSE`](internal/DnBrotli/LICENSE))
- `internal/DnZstd/` — pure-C# Zstandard based on ZstdSharp (**MIT**) and
  Zstandard (**BSD 3-Clause**). Distribute the bundled `DnZstd.NOTICES.txt`
  with applications that embed this codec. See the [license](internal/DnZstd/LICENSE)
  and [component notices](internal/DnZstd/THIRD-PARTY-NOTICES.txt).
- `internal/DnHttp/` — original dn2cpp code (a managed transport swap for
  `System.Net.Http`), ported from nothing, so it carries no upstream notices
  and ships under **MIT** like dn2cpp itself
  ([`internal/DnHttp/LICENSE`](internal/DnHttp/LICENSE))

The NuGet tool and toolchain bundle ship these assemblies beside the CLI.
