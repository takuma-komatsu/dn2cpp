# Contributing to dn2cpp

Read `AGENTS.md` first — build, gates, module boundaries, code style — and the
*Permanent non-goals* section of `README.md`. Those boundaries are settled and
each line says why, so a change that lands inside one is declined rather than
discussed.

Follow [the default workflow](docs/BUGFIX-WORKFLOW.md) for all repository work,
including documentation and configuration changes. It defines task scope,
review requirements and fixes before PR delivery, commit preparation, and
concise PR descriptions. Requests do not need to name the workflow to activate it.

## Local outputs

Use the current worktree, not a machine-wide temp directory. From the
repository root, allocate a separate workspace for each throwaway run:

```bash
mkdir -p tmp
work=$(mktemp -d "$PWD/tmp/probe.XXXXXX") || exit 1
```

Keep scratch builds and intermediate output there. Scripts sourcing
`gates/_common.sh` can use `work=$(gate_tmpdir probe)`. Save useful logs,
measurements, failure evidence, reusable caches and packages in `artifacts/`
before removing a finished run. Check that no process still uses the run
and never clean the entire `tmp/` tree while other sessions may be active.
Existing `gates/out-*` build trees are not session scratch.

Pre-merge writes its transcript and receipt to `artifacts/logs/pre-merge/`
(override: `DN2CPP_PREMERGE_LOGROOT`). CI smoke uses `artifacts/logs/ci-smoke/`
for the primitives profile and `artifacts/logs/gates/` for the suite
(override: `LOGDIR`). Use distinct directories for concurrent runs and
copy out any logs needed beyond the next run.

This convention covers files we control. Keep host-wide locks shared
across worktrees, publish atomically beside the destination, and respect
explicit caller and CI output paths. Do not globally redirect `TMPDIR`,
`TEMP` or `TMP` for the OS, toolchains or tests of temp-path behavior.

## What CI can and cannot say

The hosted smoke workflows (`.github/workflows/linux-smoke.yml`,
`.github/workflows/windows-smoke.yml`, `.github/workflows/macos-smoke.yml`) run
basic regression checks on every pull request and push to `main`.
`gates/ci-smoke.sh` selects the same fixed, uncached Debug allowlist on Linux,
Windows/MSVC and macOS. Each OS balances the full allowlist across disjoint
core, array/text/collection/numeric and runtime/limits partitions. The checks cover
language, primitive values, arrays, strings, collections, generics, async,
threads and GC barriers.
It also checks OS APIs through filesystem, environment, synchronization,
memory-mapped file and native interop tests. Every selected gate must run. Gate
logs are uploaded, and the basic profile publishes timings in the job summary.
The fast sample checks the console pipeline and default FP mode; the full sample
also checks incremental FP-mode changes. The wider suite retains the full
Convert/Parse, Math, async combinator, custom-task, file I/O, thread-local storage,
timer and thread-pool gates. Windows checks the smoke runner once in the
required output-contract job rather than repeating it in every partition.

`culture-info-api` is an optional strict reference check, excluded from default
pre-merge and hosted smoke CI (including the wider scheduled/manual profile).
Its CLR culture display data depends on the loaded ICU version; dn2cpp uses
frozen native tables. Exclusion does not establish culture parity and is not a
passed or skipped execution. Other selected gates retain their existing checks.

To include CultureInfoAPI in pre-merge, provision the reference runtime and ICU,
then use `CONFIG=Debug bash gates/pre-merge.sh --skip-godot --with-culture`.
`--with-culture` runs the strict reference preflight before the selected suite.
The individual gate can also be run explicitly:

```bash
bash gates/check-culture-reference.sh && CONFIG=Debug bash gates/build-and-run-culture-info-api.sh
```

The preflight checks the selected SDK, CoreLib runtime and the ICU actually
loaded by that CLR. The expected versions live in
`tools/check-culture-reference/`. Unexpected versions, invariant globalization
and Windows NLS fail rather than silently changing the oracle. Native programs
do not load ICU. For local Linux reference checks, provide the reference ICU
libraries through the loader path and `DOTNET_ICU_VERSION_OVERRIDE`; another
installed ICU is not another native compatibility profile. The strict gate
retains its exact comparisons and intentional frozen divergences; there is no
portable tolerance mode. Updating a reference requires reviewing CLR output and
the corresponding frozen runtime profile together. Hosted smoke and manual
pre-merge use the same isolated `ci` SDK profile, pinned to a stable
SDK and runtime pair in `gates/setup-culture-reference.py`. Its explicit
`--profile culture` option retains the separate optional culture oracle; the ICU
preflight is not a prerequisite for unrelated smoke gates.

Each OS runs the wider non-Godot suite in a single job daily and through
`workflow_dispatch`. That profile retains the OSS integration gates and other
checks outside the basic allowlist. The wider suite provisions the pinned Android
NDK and DeClang; it does not rely on the runner's default NDK. Missing other
optional prerequisites are reported as skips in the summary and logs. Scheduled
and manual runs use a separate concurrency group, so a new push cannot cancel them.

The Linux, Windows and macOS workflows also offer the manual `premerge-debug`
mode. It provisions the selected prerequisites and invokes the actual strict,
uncached `gates/pre-merge.sh --skip-godot` in Debug. Replace `PLATFORM` with
`linux`, `windows` or `macos`, dispatch against the branch containing the
workflow, and supply the full commit SHA:

```bash
gh workflow run PLATFORM-smoke.yml --repo takuma-komatsu/dn2cpp \
  --ref YOUR_BRANCH -f mode=premerge-debug -f expected_head=FULL_COMMIT_SHA
```

The input must match both the workflow's dispatched commit and checkout before
provisioning or tests begin. The default manual mode is `suite`; pull
request, push and scheduled runs never select `premerge-debug`. The manual pre-merge
uploads its setup evidence, exact source identity, full log root and receipt
when produced, including failure logs. Hosted time or disk exhaustion is not a
pass. Its receipt covers only the non-Godot gates.

Run the Godot-inclusive merge gate (`./gates/pre-merge.sh`) on a provisioned
desktop host. Hosted smoke CI omits this gate. Xcode-dependent
gates are excluded automatically when Xcode is unavailable, allowing Windows
and Linux hosts to complete the merge check. On a host with Xcode they remain
strict. Use `--skip-xcode` to exclude them explicitly, or `--require-xcode` to
include them even when Xcode is unavailable. The receipt lists each excluded
gate, and excluded gates are not counted as passed. Pre-merge provisions the
Emscripten SDK itself (`gates/setup-emsdk.sh`); a host missing another required
prerequisite still runs to completion, and uncovered surfaces are reported
red at the verdict. CRI is experimental: default Godot-inclusive pre-merge
excludes the CRI Android, Web and console-Wasm gates, and prepares only stock
Web templates. Run the individual CRI gates when needed, or use
`./gates/pre-merge.sh --with-cri` to include them. The non-Godot scope and
hosted smoke selections are unchanged. When CRI is selected and the proprietary
CRI SDK is absent, pre-merge records
the CRI gates as skipped and prepares only the stock Web templates. With the
SDK installed, `cri-android` must build and verify the APK. If `adb devices`
lists no devices, the receipt records on-device playback as skipped for that
configuration. With a device attached, installation and playback checks must
pass. Set `DN2CPP_ANDROID_SERIAL` to select a particular device. Standalone
strict runs (`DN2CPP_REQUIRE_ALL=1`) also require playback unless they set
`DN2CPP_ALLOW_MISSING_CRI_ANDROID_DEVICE=1`, as pre-merge does.

Hosted smoke CI alone is not permission to merge.

A local run for a non-Godot change can check the samples and the merge gate.

```bash
./gates/build-and-run-sample.sh          # console: C# → IL → C++ → native
./gates/build-and-run-multiassembly.sh   # multi-assembly (-r)
./gates/pre-merge.sh --skip-godot        # strict Debug non-Godot check
```

The merge gate runs Debug by default, enabling the shared-generics assertions
while running the suite once. Use `CONFIG=Release ./gates/pre-merge.sh` for
Release only, or `./gates/pre-merge.sh --both-configs` for Release followed by
Debug. All selections disable caching and require every selected gate to run,
except for the reported CRI skips when its SDK is absent. Xcode gates omitted
by host selection or `--skip-xcode` are outside the selected suite. CultureInfoAPI
is likewise outside the default selection unless `--with-culture` is supplied.

For a PR that changes no Godot-specific files, a passing default Debug
`./gates/pre-merge.sh --skip-godot` is sufficient to merge. It omits the Godot
phase and its self-host/fork/template preparation; missing prerequisites still
fail the selected gates except for CRI SDK absence in the console-wasm gate,
and caching stays disabled. Its receipt records the
non-Godot scope, excluded gate count and configurations. Combine `--skip-godot`
with `--both-configs` to check both configurations.

Godot-specific files are the Godot backends, shim and runtimes in the module
map, plus Godot-only samples, gates, helpers, packaging and documentation.
Shared runners and general verification infrastructure are not Godot-specific;
`AGENTS.md` defines the scope. A PR that changes Godot-specific files requires
a passing Godot-inclusive merge gate. Coding agents may run either scope
autonomously for any change. Selecting `--skip-godot` does not classify a
PR's changed files.

**A skip is not a pass.** A gate whose optional prerequisite is absent opts out
via `gate_skip` (`gates/_common.sh`) and is counted and reported **separately**
with its reason, so the summary never claims all N passed when some never ran.
The pre-merge receipt names any CRI SDK skips per configuration. If you add a
gate, opt out that way and never with `echo SKIP; exit 0`.

Gate stdout/stderr capture, byte parity and explicit semantic record assertions
follow [the gate output contract](docs/GATE-OUTPUT.md). Run its lightweight
helper regressions when changing shared runners or output checks.

Normal gate profiles reuse themed aggregate binaries for output, status, metadata
and runtime assertions. Argument and culture variants reuse their compiled image.
The HTTP and Wasm console aggregates run each section in a separate process;
finalizer-sensitive fixtures retain independent images. Native-asset publication
reuses each SDK-built image for failure, atomic-switch and generation-pruning checks.

Default-culture normally checks representative numeric cultures, environment
precedence and frozen unknown-region currency. Its full profile adds the detailed
locale, fallback, identifier, Windows user-setting and libc-injection matrices.

The default stripping level remains High. Member-level and type-wide closure,
metadata-only retention, deferred initializers and callable intercept regressions
run in the preservation gate's normal profile. Its full profile adds raw emission
alongside DLL rewriting.

Detailed isolation, preprocessing, backend and culture matrices are explicit
development checks. Omitting them does not establish equivalent coverage: independent roots,
raw/ILDiet pairs, individual emit-order axes and HTTP packaging contracts require
the relevant full profile. Gate logs and the pre-merge receipt mark these checks
**skipped (not selected)**. Pre-merge pins these selectors to `0`, including when
the invoking shell exports a full profile. Run full development checks directly:

```bash
DN2CPP_ARRAY_FULL=1 CONFIG=Debug bash gates/build-and-run-array-core.sh
DN2CPP_MANIFEST_RESOURCES_FULL=1 CONFIG=Debug bash gates/build-and-run-manifest-resources.sh
DN2CPP_PRESERVE_CONTROL_FULL=1 CONFIG=Debug bash gates/build-and-run-preserve-control.sh
DN2CPP_REFLECT_INVOKE_FULL=1 CONFIG=Debug bash gates/build-and-run-reflect-invoke.sh
DN2CPP_REFLECT_TYPES_FULL=1 CONFIG=Debug bash gates/build-and-run-reflect-types.sh
DN2CPP_TRANSPILER_LIMITS_FULL=1 CONFIG=Debug bash gates/build-and-run-transpiler-limits.sh
DN2CPP_EMIT_ORDER_FULL=1 CONFIG=Debug bash gates/build-and-run-emit-order-stability.sh
DN2CPP_MARSHAL_FULL=1 CONFIG=Debug bash gates/build-and-run-marshal-pinning.sh
DN2CPP_HTTP_FULL=1 CONFIG=Debug bash gates/build-and-run-http-get.sh
DN2CPP_HOTUPDATE_FULL=1 CONFIG=Debug bash gates/build-and-run-hotupdate-subset.sh
DN2CPP_CUSTOM_ASYNC_TASK_FULL=1 CONFIG=Debug bash gates/build-and-run-custom-async-task.sh
DN2CPP_EXCEPTION_MESSAGE_FULL=1 CONFIG=Debug bash gates/build-and-run-exception-message-subset.sh
DN2CPP_MULTIASSEMBLY_FULL=1 CONFIG=Debug bash gates/build-and-run-multiassembly.sh
DN2CPP_TRIM_REFLECTION_FULL=1 CONFIG=Debug bash gates/build-and-run-trim-reflection.sh
DN2CPP_OBFUSCATION_FULL=1 CONFIG=Debug bash gates/build-and-run-obfuscation.sh
DN2CPP_WASM_CONSOLE_FULL=1 CONFIG=Debug bash gates/build-and-run-wasm-console.sh
DN2CPP_PLATFORM_ISA_FULL=1 CONFIG=Debug bash gates/build-and-run-platform-isa-native.sh
DN2CPP_VECTOR_FULL=1 CONFIG=Debug bash gates/build-and-run-vector-probe.sh
DN2CPP_DEFAULT_CULTURE_FULL=1 CONFIG=Debug bash gates/build-and-run-default-culture.sh
```

The full preservation gate samples the definition graph. For every graph case,
sharing mode, publication repeat and budget cutoff, run the graph driver on its
own. With the Debug outputs from the preservation gate above, set `corelib` to
the path on its `corlib:` line and run from the repository root.

```bash
graph_fixture=gates/fixtures/ildiet-metadata-validation
debug_bin=bin/Debug/net11.0
DN2CPP_PRESERVE_CONTROL_FULL=1 bash -c 'source gates/_python.sh && gate_python "$@"' -- \
    "$graph_fixture/check-graph.py" "src/Dn2Cpp.Cli/$debug_bin/ildiet/ILDiet.dll" \
    "$graph_fixture/$debug_bin/MetadataValidation.dll" \
    "$corelib" "$(mktemp -d artifacts/ildiet-graph-exhaustive.XXXXXX)"
```

## What to work on

When choosing backlog work, use [GitHub Issues](https://github.com/takuma-komatsu/dn2cpp/issues?q=is%3Aissue%20is%3Aopen).
Read the permanent non-goals in `README.md` before proposing work. An issue must
state the problem, scope, acceptance criteria, verification and dependencies
well enough to continue on another machine. If verification needs a signing
identity, a Windows host, a device or an SDK the repository cannot carry, agree
on its owner before starting.

## Issues

One tracker: this repository. The forked Godot editor,
[takuma-komatsu/godot-dn2cpp](https://github.com/takuma-komatsu/godot-dn2cpp),
has its issues disabled, so editor problems come here too. For an editor report,
paste the build's identity as it ships — the unpacked Windows package's
`RELEASE.txt`, or on macOS the `.app`'s `DN2CPP*` `Info.plist` keys — together
with the editor's `--version` string.

GitHub Issues are the sole backlog; `docs/STATUS.md` only directs readers here.
Keep an accepted issue open while its implementation or required verification
is pending. A PR should link the issues it addresses and use closing keywords
only for issues it fully resolves when merged. Split remaining work into a
separate issue rather than closing it with an incomplete implementation.

Keep durable constraints in repository code or design docs as invariants. An
issue records actionable work; it does not replace the product contract or
authorize an unrelated expansion of scope.

## Commits and style

`AGENTS.md`'s *Naming / style* and *Write like an experienced programmer* are the
contract. In practice: 50-character summary, blank line, 72-column body; small
and frequent commits; no `TODO` / `FIXME` / `HACK` markers.

Do not reuse or cite retired `docs/STATUS.md` ticket ids. Link GitHub Issues
from PRs; write the invariant at the site it constrains in code and design docs.

Never write a bare number in a doc. Write it so
`gates/build-and-run-doc-claims.sh` can count it, or leave it out.

## License

dn2cpp is MIT (`LICENSE`). Opening a pull request is your agreement to contribute
under those terms; there is no CLA and no DCO sign-off. Vendored code under
`third_party/` and `internal/` keeps its upstream licence, and a change touching
one must satisfy that licence too.
