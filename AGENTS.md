# AGENTS.md — dn2cpp

Rules for contributors and coding agents. The repository is the source of truth.
Read `README.md` for the product and setup, `docs/ARCHITECTURE.md` for extension
points, `CONTRIBUTING.md` for the contribution workflow, and
[GitHub Issues](https://github.com/takuma-komatsu/dn2cpp/issues?q=is%3Aissue%20is%3Aopen)
for open work.

## Default workflow

Read and follow [docs/BUGFIX-WORKFLOW.md](docs/BUGFIX-WORKFLOW.md) for every
repository task; the user does not need to name it. It defines the default
change workflow through investigation, implementation, verification, review and
fixes, commit, push, and a concise PR, including when independent review and
specific reviewer models and reasoning effort are required. Apply it to
documentation and configuration changes too.
Respect the requested scope: read-only tasks remain read-only, and merge or
continuous backlog work requires an instruction authorizing that scope.

## Module boundaries

- `src/Dn2Cpp.Transpiler/` and `runtime/core/` never depend on Godot.
- Target behavior enters through `IEmitBackend` and `ICallIntrinsics`.
- Godot code belongs under `src/Dn2Cpp.Godot/`, `src/Dn2Cpp.DotnetModule/`,
  `runtime/godot/`, or `runtime/dotnetmodule/` as appropriate.
- `src/Dn2Cpp.Cli/` is the composition root. See `README.md` for the full map.

## Backlog workflow

- GitHub Issues in `takuma-komatsu/dn2cpp` are the sole backlog, including
  editor work. `docs/STATUS.md` is a landing page, not another task list.
- Keep an issue open until its implementation is merged and the required
  verification is complete. Acceptance or a linked open PR does not finish it.
- Describe the problem, scope, acceptance criteria and verification needed to
  continue on another machine. Record host prerequisites and dependencies.
- Keep durable constraints in code or design docs as invariants, not issue
  references. Retired STATUS ticket ids must not be reused or cited.
- Label demonstrated incorrect behavior, crashes, leaks, and broken CI as `bug`.
  Use `enhancement` for new support, performance improvements, or distribution
  capabilities, and `verification` for work primarily checking existing behavior
  on target hosts or exports. Leave the category unset when none fits.
- Give each open issue exactly one of `priority:high`, `priority:medium`, or
  `priority:low` based on impact and urgency: high for active verification
  blockers or severe runtime failures; medium for material gaps and
  improvements; low for narrow differences or deferred work. Reassess as
  evidence changes and preserve unrelated labels.

## Write like an experienced programmer

Comments and docs state an invariant, a non-obvious reason, or a prevented
failure. Omit code restatements, history, rejected alternatives, dated
measurements, and unverified counts. Keep comments short.

## Local output lifetime

- Put disposable dn2cpp work, including agent experiments, intermediate files
  and one-off builds, in this worktree's ignored `tmp/<run-id>/`, not `/tmp`
  or the system temp directory. Allocate a fresh directory for each run;
  see [CONTRIBUTING.md](CONTRIBUTING.md#local-outputs).
- Keep logs, measurements, failure evidence, reusable caches and packages
  under `artifacts/`. Existing `gates/out-*` build trees keep their own
  lifecycle. Neither is session scratch.
- Before cleanup, save anything needed later in `artifacts/`. Remove only
  your own finished run after checking nothing still uses it. Never sweep
  another run or point a retained result at disposable files.

## Build and verification

```bash
dotnet build src/Dn2Cpp.Cli -c Release
dotnet run --project src/Dn2Cpp.Cli -- <assembly.dll> --auto-ref [-r <ref.dll>] [-o <dir>] [--gdextension]
```

- During development, run the individual gates relevant to the change. Coding
  agents may run `./gates/pre-merge.sh` autonomously with or without Godot for
  any change. PRs that change Godot-specific files require a passing
  Godot-inclusive run before merge. For other PRs, a passing default Debug
  `./gates/pre-merge.sh --skip-godot` is sufficient. Coding agents must not
  invoke `./gates/run-all-gates.sh` directly, including with skip flags.
- Godot-specific files include `src/Dn2Cpp.Godot/`, `src/Dn2Cpp.DotnetModule/`,
  `src/GodotSharpShim/`, `runtime/godot/`, `runtime/dotnetmodule/`, and Godot-only
  samples, gates, helpers, packaging and documentation wherever they live.
  Shared runners and general verification infrastructure are not Godot-specific.
- Run the relevant build before committing. CMake with Ninja is the only native
  build path; use the individual gate wrappers.
- `gate_skip` is the only prerequisite opt-out; a skip is not a pass.
  `gate_expected_partial` is only for a permanent structural limit and must name
  the gate that covers the omitted surface. CRI is experimental and excluded
  from default Godot-inclusive pre-merge; opt in with `--with-cri`. When
  selected, pre-merge accepts a `cri-android`
  partial after successful APK checks when `adb devices` lists no devices.
  See `gates/_common.sh`.
- Run Debug gates when changing shared generics, canonicalization, or emission.
- Pre-merge excludes the four Xcode gates when Xcode is unavailable. On a host
  with Xcode they remain strict; `--skip-xcode` explicitly omits them and
  `--require-xcode` includes them on any host. A passing Godot-inclusive run
  without Xcode satisfies the merge check for Windows and Linux changes.
- Never trust hosted smoke CI as the merge verdict; see `CONTRIBUTING.md`.

### AOT reflection parity

Use measured NativeAOT behavior as the baseline for reflection discovery,
retention, and callability. Compare the same .NET version and equivalent
trimming settings, explicit roots, and annotations. When support is in
question, run a minimal reflection-only probe and keep direct calls that could
root the member in a separate probe.

For supported operations, follow the .NET API contract for values, type
identity, and exceptions, normally checked against CoreCLR. Do not reproduce
incidental NativeAOT retention or implementation-specific behavior. Document
unsupported cases and diagnose them instead of substituting a result.
Existing CLR parity gates remain in place.

## Adding regression coverage

- Minimize compilation passes. In principle, each gate builds one aggregate
  program once through its required managed build, transpilation and native build
  stages. Reuse those binaries for cases, arguments and inputs. Extra build/transpile
  passes, including separate drivers or compiled fixtures, require an essential
  compile-time distinction that the same binaries cannot verify; coverage breadth
  alone does not qualify.
- Keeping total gate-suite time from growing takes priority over exhaustive
  coverage. Consolidate redundant build/setup work; do not move extra compilation
  into new gates. Compare affected gates' build counts before and after changes,
  checking timings as needed. Do not weaken required checks, parity or oracles.
- Do not add regression tests by default. Inspect relevant existing cases and
  gates first. If they already detect the failure or verify the changed behavior,
  run them and do not add duplicate coverage.
- Add only the minimum cases needed for a concrete gap in coverage of a
  reproduced bug or new/changed behavior. Identify what existing checks miss;
  a new bug regression must expose the pre-fix failure.
- Extend an existing case or the closest themed bucket. Create a new bucket,
  fixture or gate only when the required behavior cannot be covered there.
- Do not add speculative edge cases, redundant combinations, or tests that
  merely mirror the implementation. Documentation/comment-only changes and
  behavior-preserving refactors alone do not justify new regression tests.
- New drivers first pin `CurrentCulture` and `CurrentUICulture` to invariant.
- Prove the new block ran and the old output is an unchanged prefix.
- Use `corelib_diff_gate` for .NET parity and `corelib_freeze_gate` only for an
  intentional divergence. Keep buckets deterministic.
- Anchor reference-set greps with `-w`; include behavior-changing flags in the
  gate-cache context; diff both `.csproj` files when moving sample code.
- Gate headers name the tested subject, not merely the bucket theme.
- Never write a bare numeric claim in docs. Make
  `gates/build-and-run-doc-claims.sh` verify it or remove it.

## Default references are files beside the CLI

`AssemblyLoadSet.InjectDefaultRefs` conditionally loads these assemblies from
`AppContext.BaseDirectory`; explicit `-r` wins and `--no-default-ref` declines.

| shim | trigger assembly | role |
|------|------------------|------|
| `DnZlib` | `System.IO.Compression` | replaces native zlib imports |
| `DnBrotli` | `System.IO.Compression.Brotli` | replaces native Brotli imports |
| `DnZstd` | `System.IO.Compression` | replaces native Zstandard and dictionary training imports |
| `DnHttp` | `System.Net.Http` | backs intercepted HTTP sends |

Every shim must be shipped beside `dn2cpp.dll` in each destination:

| # | destination | wired in |
|---|-------------|----------|
| 1 | full CLI output | `src/Dn2Cpp.Cli/Dn2Cpp.Cli.csproj` |
| 2 | console CLI output | `src/Dn2Cpp.Cli.Console/Dn2Cpp.Cli.Console.csproj` |
| 3 | NuGet tool payload | `src/Dn2Cpp.Cli/Dn2Cpp.Cli.csproj` |
| 4 | editor toolchain `bin/` | `dist/package-toolchain.sh` |
| 5 | self-host binary directory | `gates/selfhost-emit.sh` |

`dist/smoke-test.sh` and `dist/nuget-smoke-test.sh` prove shipped siblings.
The emitted output depends on the load set, so self-host injection must be
symmetric. Put `--no-default-ref` and `--keep-symbols` in gate-cache context.

## Transpiler invariants

- Members, signatures, and field types decode on demand and may grow
  `Compilation.Classes`. Snapshot walks before decoding; name-gate `SigKey`.
  `DN2CPP_STRICT_COMPLETION=1` detects accidental reads.
- Emission streams translation units. Never retain the whole program text.
- Transpiler C# is self-host input: use supported BCL/lowerings and keep emitted
  text host-deterministic. Never use seeded hashing for emitted data.
- Arbitrary-type equality and ordering use `CanEqualityEquals`,
  `TryEqualityEqualsLValue`, and `TryCompareLValue`; do not create local rules.
- Intercepts obey `cut ⟹ route`. Define descriptor rows in
  `CoreIntrinsics.Intercepts.cs` and use them from every reachability/emission
  asker. Predicates stay pure and allocation-free.
- If an otherwise supported operation cannot resolve information required for
  correct code generation, fail compilation with a diagnostic. Do not silently
  substitute a different type, member, or behavior.
- A member query on a type whose tables were trimmed throws through
  `dn2cpp_require_metadata` unless retained named-only rows prove the answer;
  it never reports an empty or partial member set. A table that trimming
  keeps, at any level, lists the rows the image retains, as IL2CPP does, and
  must not be made to refuse.

## Naming / style

- C# namespace: `Dn2Cpp` or `Dn2Cpp.Godot`; C++: `Dn2Cpp*` and `dn2cpp_*`.
- Use 4 spaces, file-scoped namespaces, `is null` / `is not null`, `nameof`, and
  a final `return` on its own line.
- Prefer real BCL IL. Intrinsics are for untranspilable bodies, clear hot paths,
  or runtime-called methods; cover sibling overloads. See ARCHITECTURE §4-B.
- Unsupported input throws `NotSupportedException`; broken invariants throw
  `InvalidOperationException`. Broad catches preserve `Compilation.IsMustEscape`.
- No `TODO`, `FIXME`, or `HACK`. Track open work in GitHub Issues.
- Prefer small commits: 50-character summary, blank line, 72-column body.
  Agent commits end with `Co-Authored-By:` naming the agent, without email.

## The Godot lane

- Engine bindings are generated from `extension_api.json`. Widen supported
  shapes in `GodotApi.cs`, add a runtime bridge only for a new marshalling shape,
  then regenerate with `--generate-bindings`. Builtin value-type methods remain
  curated in `GodotApi.BridgedBuiltinMethods`.
- A singleton has a static facade and `<Name>Instance`; use
  `GodotApi.InstanceCSharpName`.

### `System.IO` takes OS paths, never `res://` / `user://`

Use `ProjectSettings.GlobalizePath`, `OS.GetUserDataDir`, or engine APIs. In an
export, `res://` may live in the PCK and is not an OS path.

### Web exports

Read `docs/EDITOR-EXPORT-DESIGN.md` and `docs/PORTING.md`. Web is threadless
and has no HTTP transport. MEMFS is temporary. In a Godot Web export,
`System.IO` changes under the globalized `user://` directory use the engine's
IndexedDB sync when browser storage is available. Add missing `SystemNative_*`
symbols under `runtime/core/platform/wasm/` and prove them with the wasm-console
gate. Publish with the host RID, use `SIDE_MODULE=2`, and keep non-exported
symbols hidden.
