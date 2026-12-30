using System.Reflection.Metadata;
using System.Text;

namespace Dn2Cpp;

/// <summary>Emits the generated C++ sources: a shared <c>generated.h</c> header (managed
/// type layouts + external-linkage declarations) and one-or-more translation units
/// (<c>generated.cpp</c> with the registries and entry point, plus chunks for method
/// bodies, class metadata and array/assembly data). Target-specific output (console entry
/// point vs. Godot GDExtension tables) is delegated to an <see cref="IEmitBackend"/>,
/// keeping this core emitter free of any Godot knowledge.</summary>
internal sealed partial class CppEmitter
{
    private readonly Compilation _c;
    private readonly IEmitBackend _backend;
    private readonly LiteralPool _literals = new();
    private int _parallelBodyPeak;
    private int _parallelBodyEligible;
    private int _parallelBodySerial;
    private bool _parallelBodyStatsReported;
    // Immutable body shape only. Dynamic exclusions (SharedImpl, ftn-target
    // registries and replacement bodies) are checked again in every pass.
    private Dictionary<MethodInfo, bool>? _parallelBodyPureShape;
    // Tiny scalar bodies need several work items per worker to amortize the
    // window's publish/join barrier and worker-pool bookkeeping.
    private const int ParallelBodiesPerWorker = 8;

    /// <summary>Automatic mode grows from two workers to the host processor
    /// count only when this window has enough work to amortize them. Explicit
    /// --jobs remains the exact operator-selected upper bound.</summary>
    private int BodyCompileWorkerLimit(int workCount)
    {
        int limit = System.Math.Min(_c.BodyCompileJobs, workCount);
        if (_c.BodyCompileJobsRequested != 0)
            return limit;
        int adaptive = (workCount - 1) / ParallelBodiesPerWorker + 1;
        return System.Math.Min(limit, System.Math.Max(2, adaptive));
    }

    /// <summary>One worker result slot. Workers only write their own slot; the
    /// coordinator reads and commits the slots in method order.</summary>
    private sealed class ParallelBodyResult
    {
        internal string? Body;
        internal Exception? Error;
        internal List<(MethodInfo Callee, bool RgctxPassable, int ForwardToken)>? SharedDirectCallees;
    }

    /// <summary>A resident, bounded worker set used by one body-compilation round.
    /// The coordinator publishes one fixed-size window at a time and waits for
    /// every worker before touching shared compilation state again.</summary>
    private sealed class BodyWorkerPool
    {
        private readonly object _gate = new();
        private readonly Thread[] _threads;
        private Action<int>? _work;
        private int _workCount;
        private int _nextWork;
        private int _workersRemaining;
        private int _generation;
        private int _activeWorkers;
        private int _peakActiveWorkers;
        private Exception? _workerError;
        private bool _stopping;

        internal int WorkerCount => _threads.Length;

        internal BodyWorkerPool(int workerCount)
        {
            _threads = new Thread[workerCount];
            for (int i = 0; i < _threads.Length; i++)
                _threads[i] = new Thread(WorkerLoop);
            int started = 0;
            try
            {
                for (; started < _threads.Length; started++)
                    _threads[started].Start();
            }
            catch
            {
                lock (_gate)
                {
                    _stopping = true;
                    Monitor.PulseAll(_gate);
                }
                for (int i = 0; i < started; i++)
                    _threads[i].Join();
                throw;
            }
        }

        internal int Execute(int count, Action<int> work)
        {
            lock (_gate)
            {
                _work = work;
                _workCount = count;
                _nextWork = 0;
                _workersRemaining = _threads.Length;
                _activeWorkers = 0;
                _peakActiveWorkers = 0;
                _workerError = null;
                _generation++;
                Monitor.PulseAll(_gate);
                while (_workersRemaining != 0)
                    Monitor.Wait(_gate);
                _work = null;
                if (_workerError is { } error)
                    throw error;
                return _peakActiveWorkers;
            }
        }

        private void WorkerLoop()
        {
            int observedGeneration = 0;
            while (true)
            {
                lock (_gate)
                {
                    while (!_stopping && observedGeneration == _generation)
                        Monitor.Wait(_gate);
                    if (_stopping)
                        return;
                    observedGeneration = _generation;
                }

                try
                {
                    while (true)
                    {
                        Action<int> work;
                        int index;
                        lock (_gate)
                        {
                            if (_nextWork == _workCount)
                                break;
                            index = _nextWork++;
                            work = _work!;
                            _activeWorkers++;
                            if (_activeWorkers > _peakActiveWorkers)
                                _peakActiveWorkers = _activeWorkers;
                        }
                        try
                        {
                            work(index);
                        }
                        finally
                        {
                            lock (_gate)
                                _activeWorkers--;
                        }
                    }
                }
                catch (Exception ex)
                {
                    lock (_gate)
                        _workerError ??= ex;
                }
                finally
                {
                    lock (_gate)
                    {
                        _workersRemaining--;
                        if (_workersRemaining == 0)
                            Monitor.PulseAll(_gate);
                    }
                }
            }
        }

        internal void Stop()
        {
            lock (_gate)
            {
                _stopping = true;
                Monitor.PulseAll(_gate);
            }
            foreach (var thread in _threads)
                thread.Join();
        }
    }
    // Per-enum Object.ToString function bodies. Accumulated while emitting
    // the enum type-infos (which add their member-name string literals to the pool)
    // and flushed after the literal table, since the bodies reference those literals.
    private readonly System.Text.StringBuilder _enumToStringFns = new();
    private int _attrSeq;
    private readonly Dictionary<string, string> _attributeFactories = new(System.StringComparer.Ordinal);
    private readonly Dictionary<string, string> _attributeTables = new(System.StringComparer.Ordinal);
    private StringBuilder _metadataHeader = null!;

    /// <summary>The classes whose layout/metadata is actually emitted. With a
    /// real CoreLib pulled in via -r, <see cref="Compilation.Classes"/> holds
    /// thousands of types; only the ones the program reaches (plus the app
    /// module and the transitive closure they depend on) are materialized. Set
    /// in <see cref="Emit"/> once the reachable set is known.</summary>
    private HashSet<ClassInfo> _emit = new();
    private List<ClassInfo> _delegateInvokerClasses = new();
    // Reference-only types emitted as opaque empty layouts (see Emit).
    private HashSet<ClassInfo> _opaque = new();

    /// <summary>The opaque VALUE-type shells whose CLR layout extent the model could not
    /// compute (<see cref="TryStructExtent"/> null). Their shell stays empty, so
    /// <c>sizeof</c> — and the <c>instanceSize</c> stamped from it — reads 1, which is
    /// indistinguishable from a genuinely field-less struct; hence a FLAG
    /// (<c>DN2CPP_TF_LAYOUT_UNKNOWN</c>) rather than a test on the number, and every
    /// size/stride reader throws naming the type instead of answering 1 — the same
    /// "a stripped type must throw, not answer empty" shape as
    /// <c>DN2CPP_TF_METADATA_STRIPPED</c>.
    ///
    /// <para>Populated at the shell-pad site in <see cref="EmitOneStruct"/>, so the pad and
    /// the flag cannot disagree; sound because <c>EmitStructs</c> runs before
    /// <c>EmitTypeInfos</c> and every opaque type in the emit set gets a struct.</para>
    ///
    /// <para>Keyed on the C++ STRUCT NAME, never on the <see cref="ClassInfo"/>: a grouped
    /// specialization redirects <see cref="ClassInfo.CppStructName"/> to its canonical
    /// owner's, so identity would flag the owner and miss every real member. Ask the
    /// question the stamp asks.</para></summary>
    private readonly HashSet<string> _layoutUnknown = new(StringComparer.Ordinal);
    private readonly HashSet<string> _taskResultCacheLayouts = new(StringComparer.Ordinal);

    /// <summary>Every struct name the layout emission actually RENDERED — each field's
    /// storage type and each struct header's base — checked at the end of
    /// <see cref="EmitStructs"/> against the names it declared. A layout that spells an
    /// undeclared <c>t_</c> name is otherwise a C++ error with no cause attached.</summary>
    private readonly List<(ClassInfo Cls, string Member, string Cpp)> _renderedStructRefs = new();

    /// <summary>Whether <paramref name="cls"/>'s type-info must carry
    /// <c>DN2CPP_TF_LAYOUT_UNKNOWN</c> — see <see cref="_layoutUnknown"/>.</summary>
    internal bool HasUnknownLayoutExtent(ClassInfo cls) => _layoutUnknown.Contains(cls.CppStructName);

    /// <summary>Backend call lowerings emitted as standalone bodies for selected
    /// callables or hot-update imports. Reflection may use their native address.</summary>
    private readonly HashSet<MethodInfo> _syntheticBodies = new();

    /// <summary>The initializers <see cref="EmitCctorEnsures"/> gave a first-use wrapper and
    /// a <c>__done</c> flag.</summary>
    private readonly HashSet<MethodInfo> _ensureWrappers = new();

    /// <summary>Generic reflection: CLR open-definition FullName (e.g.
    /// "System.Collections.Generic.List`1") → the C++ symbol of its synthetic
    /// open-definition type-info. Populated in <see cref="EmitTypeInfos"/> so the closed
    /// instantiations and the type registry can reference the shared definition handle.</summary>
    private readonly Dictionary<string, string> _genericDefSyms = new(System.StringComparer.Ordinal);

    /// <summary>Per-element array type-infos: CLR array name (e.g.
    /// "System.Int32[]") → the <c>&amp;ti_arr_&lt;…&gt;</c> handle expression. Populated by
    /// <see cref="EmitArrayTypeInfos"/> so <see cref="EmitTypeRegistry"/> can resolve
    /// <c>Type.GetType("T[]")</c> to it.</summary>
    private readonly Dictionary<string, string> _arrayTypeSyms = new(System.StringComparer.Ordinal);
    private readonly List<string> _structuralArrayTypeRefs = new();

    /// <summary>The intrinsic-modeled classes given a minimal <c>ti_</c> because a lowering
    /// named their own handle and nothing else emits them
    /// (<c>TypeMetadataEmitter.ReferencedIntrinsicTypeInfos</c>, which fills this). Kept so
    /// <see cref="EmitTypeRegistry"/> can key those handles by name; ordered there.</summary>
    private IReadOnlyList<ClassInfo> _referencedIntrinsicTis = System.Array.Empty<ClassInfo>();

    /// <summary>The runtime-raised exception types this emission carries real metadata
    /// for (see <see cref="ClassInfo.CppTypeInfoName"/>): the startup bind copies each
    /// one's emitted <c>tibind_</c> object into the runtime's own handle. Collected in
    /// type-info render order (TopoOrder), so the table is deterministic.</summary>
    private readonly List<ClassInfo> _typeBinds = new();

    /// <summary>The class vtable slot implementing each slot of a kept interface of a
    /// receiver whose member rows are stripped, collected in type-info render order and
    /// emitted as <c>dn2cpp_itf_impl_slots</c>; -1 where no class slot implements it, and
    /// no row where none does.</summary>
    internal readonly List<(ClassInfo Class, ClassInfo Itf, int[] Slots)> _itfImplSlotRows = new();

    /// <summary>The slot fillers whose names do not name the member they fill, collected
    /// in type-info render order and emitted as <c>dn2cpp_renamed_slot_bodies</c>: the
    /// type, the interface (null for an Object virtual), the slot key the runtime
    /// matches and the filler.</summary>
    internal readonly List<(ClassInfo Class, ClassInfo? Itf, int Key, MethodInfo Filler)> _renamedSlotRows = new();

    /// <summary>Every <c>ti_&lt;T&gt;</c> / <c>ti_arr_&lt;T&gt;</c> type-info symbol this
    /// emission DEFINES — populated as each is forward-declared / emitted (the class,
    /// enum, array and referenced-intrinsic type-info loops). The defined half of
    /// <see cref="AssertNamedTypeInfosDefined"/> and of <see cref="TypeInfoRef"/>; kept as
    /// strings, because the linker only ever sees names.</summary>
    private readonly HashSet<string> _definedTypeInfoSyms = new(System.StringComparer.Ordinal);

    /// <summary>Whether the type-info declaration block has finished, i.e. whether
    /// <see cref="_definedTypeInfoSyms"/> is complete and can be believed. Set once, at the
    /// end of that block; <see cref="TypeInfoRef"/> and <see cref="ArrayTypeInfoDeclared"/>
    /// refuse to answer before it, rather than answering "undefined" about a set that is
    /// still being filled — an emitter-side <c>&amp;ti_</c> mouth moved ahead of the
    /// declarations must fail loudly, not silently stop being checked.
    ///
    /// <para>No input reaches those two throws: every mouth of the funnel is textually below
    /// the <c>EmitTypeInfos</c> call in <see cref="Emit"/>'s straight-line body, and the
    /// branches in between select WHETHER a mouth runs, never WHEN. So the guards check an
    /// EDIT — they fire for whoever moves a mouth above <c>EmitTypeInfos</c> or writes a new
    /// one there, the one change that would silently turn
    /// <see cref="ArrayTypeInfoDeclared"/> into a System.Object degrade for every array
    /// member type in the program.</para></summary>
    private bool _typeInfoSymsFinal;

    /// <summary>Whether a class is emitted opaquely (an intrinsic reference type
    /// like Object/Exception, or a dead-branch reference-only type) — empty
    /// layout rooted at Dn2CppObject, no fields/interfaces/vtable walked.</summary>
    private bool IsOpaque(ClassInfo c) => _opaque.Contains(c) || CoreIntrinsics.IsIntrinsicType(c.FullName);

    /// <summary>The emitter-minted half of <see cref="IsOpaque"/>: a shell emitted for a
    /// type reached by a type token alone (or pulled in as one such shell's base /
    /// canonical owner), as opposed to a type whose C++ representation the runtime owns.
    /// The two halves part company wherever a reader needs the shell's CLR facts but must
    /// not touch an intrinsic's hand-written metadata — the relation-only interface rows
    /// of <c>TypeMetadataEmitter.RenderItfTables</c> are the case that forced the
    /// split.</summary>
    private bool IsOpaqueShell(ClassInfo c) => _opaque.Contains(c) && !CoreIntrinsics.IsIntrinsicType(c.FullName);

    /// <summary>The other half: a class whose C++ shape and metadata the runtime owns
    /// (String, Int32, Object, …). Emitted tables must never claim to describe one.</summary>
    private bool IsIntrinsicShaped(ClassInfo c) => CoreIntrinsics.IsIntrinsicType(c.FullName);

    /// <summary>A canonical-owner-world class (shared generics): its struct
    /// layout and any retained shared bodies emit, but its per-instantiation
    /// metadata — type-info, vtable, reflection tables, statics, registry row —
    /// never does: no runtime instance ever carries it, and the taint rules
    /// keep shared bodies from naming it. Canonical interfaces are the
    /// exception — their type-info is the group-wide dispatch handle the
    /// interface alias rows and the shared bodies' probes share — but their
    /// reflection tables and registry rows are as unreachable as any other
    /// canonical metadata (see <see cref="IsCanonicalWorld"/>).</summary>
    private bool SkipsCanonicalMetadata(ClassInfo c) =>
        _c.SharedGenericsEnabled && !c.IsInterface && Compilation.ContainsCanonPlaceholder(c)
        && !IsRuntimeTemplateLevel(c);

    /// <summary>Any canonical-owner-world class, interface or not: reflection
    /// member/field/property tables, generic-definition handles and type-name
    /// registry rows never emit for these (no runtime Type ever exposes
    /// them).</summary>
    private bool IsCanonicalWorld(ClassInfo c) =>
        _c.SharedGenericsEnabled && Compilation.ContainsCanonPlaceholder(c)
        && !IsRuntimeTemplateLevel(c);

    /// <summary>A canonical interface the image gives no type-info, and its implementers
    /// no alias row for. Its layout-set membership is unaffected. Only a form a compiled body probes (<see cref="Compilation.CanonicalInterfaceProbes"/>)
    /// or a runtime-template level's tables name (<see cref="_templateCanonicalInterfaces"/>)
    /// has a reader: a probe matches rows by handle, and no reader hands a canonical
    /// handle outward.</summary>
    private bool SkipsCanonicalInterfaceTypeInfo(ClassInfo c) =>
        c.IsInterface && c.IntrinsicCppName is null && IsCanonicalWorld(c)
        && !_c.CanonicalInterfaceProbes.Contains(c) && !_templateCanonicalInterfaces.Contains(c);

    /// <summary>Whether implementers carry an alias row for the canonical form
    /// <paramref name="citf"/>: only a form with a type-info has a handle a probe can
    /// carry.</summary>
    private bool HasCanonicalAliasRows(ClassInfo citf) =>
        _emit.Contains(citf) && !SkipsCanonicalInterfaceTypeInfo(citf);

    /// <summary>The canonical interfaces a runtime-template level's interface rows and
    /// reflected member types name, closed over their base interfaces: a MakeGenericType
    /// clone copies those tables. Filled by the metadata note pass, before any type-info
    /// is declared.</summary>
    private readonly HashSet<ClassInfo> _templateCanonicalInterfaces = new();

    private void NoteTemplateCanonicalInterface(ClassInfo itf)
    {
        if (!itf.IsInterface || !IsCanonicalWorld(itf) || !_templateCanonicalInterfaces.Add(itf))
            return;
        foreach (var inherited in itf.Interfaces)
            NoteTemplateCanonicalInterface(inherited);
    }

    /// <summary>An eligible runtime-instantiation template chain level (see
    /// <c>Compilation.JudgeRuntimeTemplates</c>): the one canonical-world class
    /// kind that emits full metadata — ti_, vtable, member tables, flagged
    /// SHARED_CANON|RUNTIME_TEMPLATE — because a runtime MakeGenericType clones
    /// it. It still stays out of the static type registry and the hot-update ABI
    /// manifests: what runtime code observes is a synthesized clone, never the
    /// template itself. A GVM dispatcher keys the clones' case on it. Empty until
    /// FinalizeSharedGenerics runs, which is before any metadata renders.</summary>
    private bool IsRuntimeTemplateLevel(ClassInfo c) =>
        _c.EligibleRuntimeTemplateLevels.Count > 0 && _c.EligibleRuntimeTemplateLevels.Contains(c);

    /// <summary>Whether a template level's member signature names an emitted
    /// canonical-world class that is no template level, such as one over the level's
    /// placeholders and a concrete argument. No clone can respell that type, so the
    /// row reports its placeholder-bearing types as System.Object and keeps no body:
    /// Invoke and delegate creation refuse it.</summary>
    internal bool NamesUnrepresentableTemplateType(ClassInfo cls, MethodInfo m)
    {
        if (!IsRuntimeTemplateLevel(cls))
            return false;
        bool Unrepresentable(TypeDesc t)
        {
            while (t.Kind is TypeKind.ByRef or TypeKind.Pointer or TypeKind.SZArray or TypeKind.MDArray && t.Element is { } element)
                t = element;
            return t is { Kind: TypeKind.Class, Class: { } c } && _emit.Contains(c) && SkipsCanonicalMetadata(c);
        }
        return Unrepresentable(m.Signature.ReturnType) || m.Signature.ParameterTypes.Any(Unrepresentable);
    }

    /// <summary>Hot-update base build (<c>--hotupdate-base</c>): emit the
    /// ABI-contract hash constant into the Data TU and hand the base-abi.json
    /// sidecar back through <see cref="EmittedSources.BaseAbiJson"/>. Off (the
    /// default), the output is byte-identical to a build without the flag.</summary>
    private readonly bool _hotUpdateBase;

    /// <summary>Whether this is a hot-update base build, exposed so a backend's
    /// epilogue emission can adapt — e.g. the Godot engine-virtual trampolines
    /// route their inner call through the receiver's vtable slot (where the
    /// patch loader installs interpreted overrides) instead of a direct static
    /// call, only in a build that can be patched.</summary>
    public bool HotUpdateBase => _hotUpdateBase;

    /// <summary>Whether a patch can derive from or implement <paramref name="c"/>. A closed
    /// generic can be called, but only a type emitted at run time can extend one.</summary>
    private bool IsPatchAncestor(ClassInfo c) => _hotUpdateBase
        && (c.Context.TypeArgs.Length == 0 || _c.RuntimeEmitUsed)
        && !IsOpaque(c) && !IsCanonicalWorld(c) && _c.KeepsReflectionMetadata(c);

    private bool IsPatchBase(ClassInfo c) => !c.IsValueType && !c.IsEnum && !c.IsInterface
        && !c.IsDelegate && !c.IsSealed && !IsRuntimeTemplateLevel(c) && IsPatchAncestor(c);

    public CppEmitter(Compilation c, IEmitBackend backend, bool hotUpdateBase = false)
    {
        _c = c;
        _backend = backend;
        _hotUpdateBase = hotUpdateBase;
    }

    /// <summary>Loaded classes that are actually emitted, one per mangled C++
    /// name, in stable <see cref="Compilation.Classes"/> order.</summary>
    // Dedupe by CppName: an internal type compiled into several assemblies via shared
    // source (e.g. System.Collections.Generic.ValueListBuilder<T>) is a distinct .NET
    // type per assembly yet mangles to the same C++ name, and every type-level symbol
    // (t_/ti_/ty_/vt_/fldget_/methtab_...) derives from CppName — so emitting both would
    // redefine each one. Their layout and metadata are byte-identical shared source.
    // Method BODIES are unaffected (CompileReachableBodies iterates by MethodInfo
    // identity). First-in-Classes-order wins, keeping the self-host emit a fixpoint.
    //
    // Cached because the property is read many times per emit and each evaluation walks
    // thousands of classes. Correct because every _emit mutation goes through EmitAdd /
    // the assignment in Emit() (both null it) and _c.Classes is append-only, so a Count
    // mismatch forces a re-derive.
    private List<ClassInfo>? _emittedCache;
    private int _emittedCacheClassCount;

    /// <summary>Whether <see cref="ComputeEmitted"/>'s app-module signature closure has already
    /// run. It is a ONE-STEP closure and must stay one, but the set is now computed twice — see
    /// the comment at the loop it guards.</summary>
    private bool _sigClosureDone;
    // Added definition signature roots survive the discarded pre-planning emit set.
    private readonly HashSet<ClassInfo> _sigClosureRoots = new();

    private IEnumerable<ClassInfo> EmittedClasses
    {
        get
        {
            if (_emittedCache is null || _emittedCacheClassCount != _c.Classes.Count)
            {
                var classes = _c.Classes;
                var list = new List<ClassInfo>();
                for (int i = 0; i < classes.Count; i++)
                    if (_emit.Contains(classes[i]))
                        list.Add(classes[i]);
                // By SortKey, not by position in Classes: this list seeds the order every
                // declaration comes out in (TopoOrder walks it), and through that the
                // numbering of the per-chunk interned metadata pools. Discovery order is
                // not a property of the input, so it must not reach the output.
                list.Sort(ClassInfo.CompareByOrder);
                // Same tie-break, now content-derived: the smallest SortKey wins a
                // CppName. (The twins are shared-source internal generics linked into
                // several assemblies — see above. Which copy wins was a discovery
                // artifact; now it is the lowest module and row.)
                var seen = new HashSet<string>();
                var deduped = new List<ClassInfo>();
                foreach (var c in list)
                    if (seen.Add(c.CppName))
                        deduped.Add(c);
                _emittedCache = deduped;
                _emittedCacheClassCount = classes.Count;
            }
            return _emittedCache;
        }
    }

    /// <summary>Adds to <see cref="_emit"/>, invalidating the
    /// <see cref="EmittedClasses"/> cache. Every membership change of _emit must
    /// go through this (or reassign _emit and null the cache) so the cached list
    /// can never go stale.
    ///
    /// <para>It is also where being emitted starts meaning being completed. A class in this
    /// set gets a struct, a type-info, a vtable and reflection tables, and those are built
    /// from its members — so pull them here, at the one door into the set, rather than at
    /// each of the dozen renderers downstream, every one of which would otherwise have to
    /// remember to. Membership in _emit is the whole specification of which specializations
    /// have to pay for their methods: the rest are named by nothing the program emits, and
    /// they keep their shells.</para></summary>
    private bool EmitAdd(ClassInfo c)
    {
        _emittedCache = null;
        _c.EnsureCompleted(c);
        // An interface type-info exists only together with every emitted implementer's
        // row, so a definition the final closure left out comes in whole.
        if (c.IsInterface && _pendingInterfaces is not null
            && _pendingInterfaces.TryGetValue((c.Module, c.Handle), out var deferred))
        {
            if (_interfaceRowsFinal)
                throw new InvalidOperationException(
                    $"emit protocol: interface {c.FullName} joined the emit set after its implementers' rows were final");
            _pendingInterfaces.Remove((c.Module, c.Handle));
            foreach (var itf in deferred)
                if (!ReferenceEquals(itf, c) && EmitAdd(itf))
                    _opaque.Add(itf);
        }
        return _emit.Add(c);
    }

    /// <summary>The final emit closure's implementer edges to interface definitions nothing
    /// else uses (<see cref="Compilation.TrimsUnusedInterfaces"/>), by definition. Null when
    /// the closure defers nothing.</summary>
    private Dictionary<(Module, TypeDefinitionHandle), List<ClassInfo>>? _pendingInterfaces;

    /// <summary>The instantiations of <paramref name="itf"/>'s definition that emitted types
    /// implement and the final emit closure deferred.</summary>
    private IReadOnlyList<ClassInfo> DeferredInstantiations(ClassInfo itf) =>
        _pendingInterfaces is not null && _pendingInterfaces.TryGetValue((itf.Module, itf.Handle), out var deferred)
            ? deferred
            : System.Array.Empty<ClassInfo>();

    /// <summary>Every instantiation the final emit closure deferred, in deferral order,
    /// including one a later use released into the emit set.</summary>
    private List<ClassInfo> _deferredInstantiations = [];

    /// <summary>Set when struct layouts start: the emit set, and with it every interface
    /// row, is final, so a deferred interface can no longer join.</summary>
    private bool _interfaceRowsFinal;

    /// <summary>Computes the set of classes whose struct/vtable/type-info must be
    /// emitted: the app module, every class that declares a reachable method or
    /// appears in a reachable method's signature, runtime template levels, and the
    /// transitive closure of their base classes, interfaces and field types.
    /// <para>The <paramref name="final"/> closure, under
    /// <see cref="Compilation.TrimsUnusedInterfaces"/>, follows an implementer's edge to an
    /// interface only once the interface's definition is used: named by another edge, a
    /// body, the runtime, or the emitter's own late declarations. Instantiations of one
    /// definition stay or go together, so a cast or variance check through any handle the
    /// image holds still sees every implementer. Earlier closures follow every edge: the
    /// decodes and reachability they drive must not depend on that verdict.</para></summary>
    private HashSet<ClassInfo> ComputeEmitted(bool final = false, bool bodiesPlanned = false)
    {
        // The layout closure runs BEFORE the shareability verdicts (AGENTS.md): a
        // field-type decode here mints closed generics, and an instantiation nothing has
        // grouped is emitted as itself rather than through its canonical owner — so a
        // closure taken mid-Planning would make the output a function of when a field
        // happened to be read. Planning retakes it only with no body left to compile,
        // which bodiesPlanned states. This assert closes the hole the Emit-path phase
        // transitions leave: the call alone drifting behind EnterPhase(Planning).
        if (_c.Phase is not (EmitPhase.LayoutClosure or EmitPhase.Emission)
            && !(bodiesPlanned && _c.Phase == EmitPhase.Planning))
            throw new InvalidOperationException(
                $"emit protocol: ComputeEmitted in phase {_c.Phase} (legal: LayoutClosure, Emission)");
        var set = new HashSet<ClassInfo>();
        var queue = new Queue<ClassInfo>();
        var activationDemands = new HashSet<ClassInfo>();
        var usedInterfaces = final && _c.TrimsUnusedInterfaces ? _c.UsedInterfaceDefinitions() : null;
        var pending = usedInterfaces is null ? null : new Dictionary<(Module, TypeDefinitionHandle), List<ClassInfo>>();
        var deferredInstantiations = new List<ClassInfo>();
        void Add(ClassInfo? c)
        {
            // Task-family async types are provided by the runtime header, not
            // emitted (no struct/vtable/type-info/fields). They appear only as
            // field/parameter types, which CppTypes maps to the runtime struct
            // by name.
            if (c is { IntrinsicCppName: not null })
                return;
            if (c is { IsInterface: true } && usedInterfaces is not null)
                MarkInterfaceUsed(c);
            if (c is not null && set.Add(c))
            {
                queue.Enqueue(c);
                // Emitted IL names a nested type through the type around it.
                if (_c.RuntimeEmitUsed)
                    Add(Compilation.EnclosingClass(c));
            }
        }
        // Whether marking itf's definition used released deferred implementer edges.
        bool MarkInterfaceUsed(ClassInfo itf)
        {
            var definition = (itf.Module, itf.Handle);
            if (!usedInterfaces!.Add(definition) || !pending!.Remove(definition, out var deferred))
                return false;
            foreach (var d in deferred)
                Add(d);
            return true;
        }
        void AddImplemented(ClassInfo itf)
        {
            var definition = (itf.Module, itf.Handle);
            if (usedInterfaces is null || itf.IntrinsicCppName is not null || usedInterfaces.Contains(definition))
            {
                Add(itf);
                return;
            }
            if (!pending!.TryGetValue(definition, out var deferred))
                pending[definition] = deferred = new List<ClassInfo>();
            deferred.Add(itf);
            deferredInstantiations.Add(itf);
        }
        // The emitter names more once this closure is taken: a delegate invoker's signature
        // types and the closed generic arguments whose identities it notes, a deferred
        // instantiation's included. A definition they name is used, so its implementers'
        // rows must be in this closure.
        bool NoteLateInterfaceUses()
        {
            bool released = false;
            void Note(TypeDesc type) => _c.VisitNamedInterfaces(type, itf => released |= MarkInterfaceUsed(itf));
            var invokers = set.Where(c => c.IsDelegate).Concat(_c.ShippedDelegateInvokerUses).ToList();
            var seeds = set.Concat(_c.ReferencedTypes).Concat(deferredInstantiations).ToList();
            foreach (var d in invokers)
            {
                _c.EnsureCompleted(d);
                if (d.Methods.FirstOrDefault(m => m.Name == "Invoke") is { } invoke)
                    foreach (var type in invoke.Signature.ParameterTypes.Append(invoke.Signature.ReturnType))
                    {
                        Note(type);
                        var named = type;
                        while (named is { Kind: TypeKind.ByRef, Element: { } element })
                            named = element;
                        if (named is { Kind: TypeKind.Class, Class: { } cls })
                            seeds.Add(cls);
                    }
            }
            var walked = new HashSet<ClassInfo>();
            foreach (var seed in seeds)
                for (ClassInfo? owner = seed; owner is not null && walked.Add(owner); owner = owner.BaseClass)
                    foreach (var argument in owner.Context.TypeArgs)
                        if (!Compilation.ContainsGenericVar(argument) && !Compilation.ContainsCanonPlaceholder(argument))
                            Note(argument);
            return released;
        }
        void AddType(TypeDesc t, bool signatureRoot = false, bool activationDemand = false)
        {
            switch (t.Kind)
            {
                case TypeKind.Class:
                    if (activationDemand && _c.ReflectionConstructorBindingUsed)
                        activationDemands.Add(t.Class!);
                    if (signatureRoot)
                        _sigClosureRoots.Add(t.Class!);
                    Add(t.Class);
                    break;
                case TypeKind.SZArray:
                case TypeKind.MDArray:
                case TypeKind.ByRef:
                case TypeKind.Pointer:
                    AddType(t.Element!, signatureRoot, activationDemand);
                    break;
            }
        }

        // An open shell (an unsubstituted generic parameter in its arguments) is never a
        // real instantiation: nothing runs as it, and its layout names no type.
        foreach (var c in _c.Classes)
            if (c.Module == _c.AppModule && !Compilation.ContainsGenericVar(c))
                Add(c);
        foreach (var m in _c.Reachable)
        {
            Add(m.DeclaringClass);
            if (_c.ReflectionConstructorBindingUsed)
                activationDemands.Add(m.DeclaringClass);
            AddType(m.Signature.ReturnType, activationDemand: true);
            foreach (var p in m.Signature.ParameterTypes)
                AddType(p, activationDemand: true);
            if ((HasReflectionSignatureShape(m.Signature.ReturnType) || m.Signature.ParameterTypes.Any(HasReflectionSignatureShape))
                && ReflectionSignature(m) is { } signature)
            {
                NoteReflectionSignatureLeaves(signature.ReturnType.Binding, type => AddType(type));
                foreach (var p in signature.ParameterTypes)
                    NoteReflectionSignatureLeaves(p.Binding, type => AddType(type));
            }
        }
        // Full-layout emit roots recorded during body compilation: a
        // static-field owner whose static-field symbol a body references (the
        // <>O method-group cache, which has no .cctor so ReachCctor missed it),
        // or a by-value struct a body accesses by field. These need their real
        // fields, so they seed the emit set as normal (non-opaque) classes.
        foreach (var c in _c.ForceEmittedClasses)
            Add(c);
        // MakeGenericType clones every eligible level's layout and type-info, even
        // when no allocation or reachable member requires that level's emission.
        foreach (var c in _c.EligibleRuntimeTemplateLevels)
            Add(c);
        foreach (var c in _sigClosureRoots)
            Add(c);
        foreach (var signature in _c.ReflectionTypeTokens.Values.ToList())
            NoteReflectionSignatureLeaves(signature, type => AddType(type));
        foreach (var owner in _c.PInvokeMarshalStructs.ToList())
            foreach (var field in owner.Fields)
                if (CppTypes.IsByValArrayField(field) && IsSignatureArray(field.Type))
                    NoteReflectionSignatureLeaves(ReflectionFieldSignature(field).Binding, type => AddType(type));

        var activationRoots = !_c.ReflectionConstructorBindingUsed ? new List<ClassInfo>()
            : set.Concat(_c.ReferencedTypes).Where(c => !_constructorSignatureDependencies.Contains(c)
                || activationDemands.Contains(c) || _c.ForceEmittedClasses.Contains(c)
                || _c.ReferencedTypes.Contains(c) && !_c.IsIdentityOnlyReference(c)).Distinct().ToList();
        var activationRootSet = new HashSet<ClassInfo>(activationRoots);

        // An app-module class's reflection tables list every member it declares — only a
        // reference assembly's unreached members are trimmed (BuildMemberTable) — and every
        // row SPELLS its member's return and parameter types. The closure has to meet them
        // HERE: a signature first decoded during emission mints a specialization the set was
        // already closed without, and the row then falls back to reporting object.
        //
        // One step, not a fixpoint, and that is the termination argument: what these
        // signatures name joins the emit set but is not itself walked for members, so a type
        // whose member names a deeper instantiation of ITSELF stops instead of recursing.
        // Once per EMITTER for the same reason — Emit() computes the set twice and the seed
        // is "every app-module class", so a specialization minted on the first call would be
        // walked on the second: a fixpoint assembled out of two one-steps. The
        // transpiler-limits gate counts the Box types precisely to catch that.
        if (!_sigClosureDone)
        {
            _sigClosureDone = true;
            foreach (var c in set.Where(c => c.Module == _c.AppModule).ToList())
            {
                if (c.IsEnum || IsOpaque(c) || IsCanonicalWorld(c))
                    continue; // RenderMemberTables skips these: no member table, no types spelled
                // A typeof-only specialization arrives here still deferred — nothing
                // reached its members — and this walk IS an ask (its table's rows are
                // about to spell these signatures), so pull, as the dequeue below does
                // for every other set member. Safe against the no-pull rule above: the
                // ToList() snapshot is closed, so decode-appended classes cannot shift it.
                _c.EnsureCompleted(c);
                if (_c.KeepsReflectionMetadata(c))
                    foreach (var field in c.Fields)
                        if (IsReflectionSignatureArray(field.Type))
                            NoteReflectionSignatureLeaves(ReflectionFieldSignature(field).Binding, type => AddType(type));
                var propertyAccessors = ReflectionAccessorHandles(c);
                foreach (var m in ReflectionMethods(c))
                {
                    if (!KeepsReflectionMethodRow(c, m, propertyAccessors))
                        continue;
                    void AddSignatureType(TypeDesc type)
                    {
                        if (!Compilation.ContainsGenericVar(type) && !Compilation.ContainsCanonPlaceholder(type))
                        {
                            if (_c.ReflectionConstructorBindingUsed)
                                NoteConstructorSignatureDependency(type, activationRootSet);
                            AddType(type, signatureRoot: _metadataOnlyDefinitions.Contains(m));
                        }
                    }
                    AddSignatureType(m.Signature.ReturnType);
                    foreach (var p in m.Signature.ParameterTypes)
                        AddSignatureType(p);
                    if ((HasReflectionSignatureShape(m.Signature.ReturnType) || m.Signature.ParameterTypes.Any(HasReflectionSignatureShape))
                        && ReflectionSignature(m) is { } signature)
                    {
                        NoteReflectionSignatureLeaves(signature.ReturnType.Binding, AddSignatureType);
                        foreach (var p in signature.ParameterTypes)
                            NoteReflectionSignatureLeaves(p.Binding, AddSignatureType);
                    }
                }
            }
        }

        void DrainLayouts()
        {
            DrainQueue();
            while (pending is { Count: > 0 } && NoteLateInterfaceUses())
                DrainQueue();
        }
        void DrainQueue()
        {
            while (queue.Count > 0)
            {
                var c = queue.Dequeue();
                // Emitting this class means emitting its vtable and its reflection tables, so
                // its members have to exist. Pull them here, once per emitted class — this and
                // EmitAdd are the two doors into the emit set, and together they are the whole
                // of "if we emit it, we decoded it". The seeding loops above must NOT pull:
                // one of them walks Compilation.Classes, and decoding appends to it.
                _c.EnsureCompleted(c);
                Add(c.BaseClass);
                // A grouped specialization's struct layout is the canonical
                // owner's (CppStructName redirects), so every emitted alias pulls
                // its owner's layout in even when no owner method survived sharing.
                if (c.SharedOwner is { } owner)
                    Add(owner);
                // An intrinsic reference type (System.Object/Exception) is emitted as
                // an opaque empty struct — its methods are inlined and its real
                // fields are never touched. Walking them would drag the BCL's
                // private exception/serialization plumbing (Exception._data ->
                // Dictionary -> randomized hashing, …) into the layout closure.
                if (CoreIntrinsics.IsIntrinsicType(c.FullName))
                    continue;
                foreach (var itf in c.Interfaces)
                    AddImplemented(itf);
                foreach (var f in c.Fields)
                    AddType(f.Type);
            }
        }
        DrainLayouts();
        // Only ordinary layout edges extend constructor roots. Member-signature
        // additions and the constructor parameters below cannot start another scan.
        void AddActivationRoot(ClassInfo? cls)
        {
            if (cls is not null && activationRootSet.Add(cls))
                activationRoots.Add(cls);
        }
        void AddActivationType(TypeDesc type)
        {
            if (type.Kind == TypeKind.Class)
                AddActivationRoot(type.Class);
            else if (type.Element is { } element)
                AddActivationType(element);
        }
        for (int i = 0; i < activationRoots.Count; i++)
        {
            var cls = activationRoots[i];
            if (!set.Contains(cls) || IsIntrinsicShaped(cls))
                continue;
            AddActivationRoot(cls.BaseClass);
            foreach (var itf in cls.Interfaces)
                AddActivationRoot(itf);
            foreach (var field in cls.Fields)
                AddActivationType(field.Type);
        }
        PrepareActivationConstructorRows(activationRoots, type => AddType(type, signatureRoot: true));
        DrainLayouts();
        if (_c.RuntimeEmitUsed)
            NoteEnclosingDefinitions(set.Concat(_c.ReferencedTypes.Where(c => c.IsEnum)).Where(c => !IsCanonicalWorld(c)).ToList());
        // The reflection binder can construct field-layout and referenced-only
        // delegates, even when no newobj or typeof names their concrete type.
        foreach (var receiver in set.Concat(_c.ReferencedTypes).ToList())
            if (IsReflectionDelegateBindCandidate(receiver))
                _c.NoteReflectionDelegateCloneReceiver(receiver);
        _c.AddConservativeArraySearchLayouts(set);
        if (final)
        {
            _pendingInterfaces = pending is { Count: > 0 } ? pending : null;
            _deferredInstantiations = deferredInstantiations;
        }
        return set;
    }

    // A generic definition around an emitted class is not a class itself, and it has a handle
    // only where an instantiation is emitted or something names it.
    private void NoteEnclosingDefinitions(List<ClassInfo> emitted)
    {
        var known = new HashSet<(Module, TypeDefinitionHandle)>(emitted.Select(c => (c.Module, c.Handle)));
        foreach (var c in emitted)
        {
            if (c.Handle.IsNil || c.Context.TypeArgs.Length == 0)
                continue;
            var reader = c.Module.Reader;
            for (var owner = reader.GetTypeDefinition(c.Handle).GetDeclaringType(); !owner.IsNil;
                 owner = reader.GetTypeDefinition(owner).GetDeclaringType())
                if (known.Add((c.Module, owner)) && !c.Module.ClassMap.ContainsKey(owner))
                    _c.NoteTypeofOpenGenericDef(_c.GenericDefinitionKey(c.Module, owner),
                        Compilation.ResolveOpenGenericDefKind(c.Module, owner), Compilation.GenericParamNames(c.Module, owner));
        }
    }

    private bool IsReflectionDelegateBindCandidate(ClassInfo cls) =>
        cls.IsDelegate && !IsCanonicalWorld(cls) && !IsOpaque(cls);

    /// <summary>Emits the whole program. <paramref name="writeChunk"/> takes each
    /// chunk (fileName, text) the instant it is sealed —
    /// emission streams them out rather than holding the program's text to the end (see
    /// <see cref="CppOutput"/>) — and the returned <see cref="EmittedSources"/> carries
    /// only what is left: generated.h and generated.cpp.</summary>
    internal EmittedSources Emit(Action<string, string> writeChunk, int splitBytes = 1 << 20)
    {
        // The output sink exists before the bodies do, because bodies are routed into it
        // AS THEY COMPILE rather than collected and replayed. A body's destination is a
        // property of the method, not of the text (MethodCompiler.EmitsInline reads the
        // input assembly's IL length), so nothing has to be seen twice — and the whole
        // program's body text never sits on the heap between the two.
        ValidateObfuscationTargets(requireTarget: false);
        var o = new CppOutput(splitBytes, writeChunk);
        // The per-signature dispatch-trap thunks are defined inline in the header
        // (SlotTrapThunk), minted lazily wherever a table needs one.
        _trapThunkHeader = o.Header;
        _metadataHeader = o.Header;
        // Only header-promoted bodies need buffering. ForceInlining explicitly opts a body
        // out of the IL-size limit that otherwise bounds each promoted definition.
        var inlineBodies = new List<(MethodInfo Method, string Text)>();
        // Single-TU mode (DN2CPP_SPLIT_BYTES=0) cannot stream: bodies share generated.cpp
        // with the data definitions they must follow, and those are not emitted yet. It
        // keeps the old collect-then-replay path, byte-identically.
        List<string>? unsplitBodies = splitBytes <= 0 ? new List<string>() : null;
        // The one consumer that still needs body text after emission, and only in DEBUG /
        // DN2CPP_SHARED_ASSERT: its forbidden-symbol set is derived from _c.Classes, which
        // grows while bodies compile, so it cannot be checked body-by-body. It only ever
        // looks at canonical bodies, so only those are teed.
        var canonicalBodies = new List<(MethodInfo M, string Text)>();
        bool teeCanonical = _c.SharedGenericsEnabled && SharedAssertEnabled;
        // Held until every body has compiled: their preambles must precede all of them.
        var inlineCppBodies = new List<(MethodInfo Method, string Text)>();

        void EmitBody(MethodInfo m, string body)
        {
            // Scan for [HotPath(NoAlloc)] closure verification BEFORE the inline/hot routing,
            // so an inline-promoted body is scanned too. A no-op while closure recording
            // is off. The body text as-emitted is the ground truth for what it
            // allocates or dispatches.
            _c.RecordHotBodyFacts(m, body);
            if (teeCanonical && Compilation.IsCanonicalMethod(m))
                canonicalBodies.Add((m, body));
            if (CoreIntrinsics.BrInlineCpp.Matches(m))
            {
                inlineCppBodies.Add((m, body));
                if (_c.ObfuscationEnabled)
                    _obfuscationBodyFiles[m] = GeneratedFiles.InlineCpp;
                return;
            }
            string? file = (m.HotPathSpeed, m.FastMath) switch
            {
                (true, true) => GeneratedFiles.HotFast,
                (true, false) => GeneratedFiles.Hot,
                (false, true) => GeneratedFiles.Fast,
                _ => null,
            };
            if (file is not null)
                // Per-file flags apply even when ordinary bodies share generated.cpp.
                o.AppendHotPathBody(file, body);
            else if (MethodCompiler.EmitsInline(m))
            {
                inlineBodies.Add((m, body));
                file = GeneratedFiles.Header;
            }
            else if (unsplitBodies is not null)
            {
                unsplitBodies.Add(body);
                file = GeneratedFiles.Primary;
            }
            else
                file = o.AppendBody(body);
            if (_c.ObfuscationEnabled)
                _obfuscationBodyFiles[m] = file;
        }

        // Compile bodies first: they record reference-only types (dead-branch
        // casts) via Compilation.ReferencedTypes, which feed the opaque emit set
        // below. CompileReachableBodies drives this to a fixpoint.
        var compiledMethods = new List<MethodInfo>();
        if (_c.SharedGenericsEnabled)
        {
            // Canonical shared generics: a planning pass first compiles every reachable body
            // (canonical owner bodies under taint trial) so the instantiation/reachability
            // fixpoint and the shareability verdicts are final before any text is kept.
            // FinalizeSharedGenerics then assigns MethodInfo.SharedImpl and drops undonated
            // canonical bodies from Reachable; the real pass below re-compiles the survivors
            // with every direct call bound through Emittable. Both passes traverse the same
            // structures in the same order and all side effects are idempotent set-adds, so
            // the kept output is deterministic. The pass runs for those side effects alone:
            // it keeps neither body text nor literals (a scratch LiteralPool — everything in
            // the real pool is emitted, and these bodies are about to be dropped).
            //
            // The type-layout closure runs BEFORE planning, which is what makes a lazily
            // decoded field type sound under sharing: a decode mints the closed generics the
            // type names, and an instantiation nothing has grouped is emitted as ITSELF
            // rather than through its canonical owner. Planning's every round calls
            // SyncSharedGenerics and so groups what this minted; the set itself is discarded
            // (this call is for the decode) and the real one is computed below, once
            // SharedOwner exists to redirect it. Misordered, byte-identity breaks quietly —
            // EventHandler<T> stops canonicalizing — so the phase transitions make the
            // ordering contract loud.
            _c.EnterPhase(EmitPhase.LayoutClosure);
            ComputeEmitted();
            Timing.Mark("layout-closure");
            _c.EnterPhase(EmitPhase.Planning);
            // Runtime-instantiation templates root here — after the scan and the
            // layout closure (their trigger set is final), before the planning
            // compile (their bodies must be trial-compiled like any canonical
            // owner's).
            _c.BuildRuntimeInstantiationTemplates();
            CompileReachableBodies(new LiteralPool(), null, new List<MethodInfo>(),
                diagnostics: null);
            Timing.Mark("plan-bodies");
            _c.FinalizeSharedGenerics((cls, m) => _backend.ShouldSkipMethodBody(cls, m));
            // Planning-pass slot registries include later-dropped bodies' slots;
            // rebuild them from scratch so the emitted tables hold exactly the
            // retained shared bodies' slots in deterministic compile order.
            _c.ResetRgctxForEmission();
            _c.ResetLazyPInvokeCallsForEmission();
            _c.MarshalOffsetLookups.Clear();
            _c.ResetSharedPlanningState();
            Timing.Mark("finalize-shared");
        }
        // The real pass streams the first translation unit, so a refusal here spares the
        // emission. An empty target set is final here only after a planning pass, whose
        // rounds grew reachability to its fixpoint; without one the real pass's rounds can
        // still reach the only target, and BuildObfuscationTargets refuses an empty set.
        ValidateObfuscationTargets(requireTarget: _c.SharedGenericsEnabled);
        // The real pass, and only it, fills the emitter's literal pool and the output —
        // and so it is the only one whose named symbols the linker will ever be handed,
        // which is why the audit is armed here and nowhere else.
        _c.BeginCallSymbolAudit();
        if (!_hotUpdateBase)
            _c.EmittedClassVtableLayout = new ClassVtableLayout();
        var forceInlineGraph = _c.ForceInlineGraph = new ForceInlineGraph();
        CompileReachableBodies(_literals, EmitBody, compiledMethods, diagnostics: null);
        _c.ForceInlineGraph = null;
        var inlineCycles = forceInlineGraph.CyclicSymbols();
        if (_c.SharedGenericsEnabled)
            AssertSharedBodySymbols(canonicalBodies);
        // The defined set, materialized ONCE and read by two consumers: the named-symbol
        // backstop below, and RequireDefinedBodySymbol — the question a backend's epilogue
        // has to ask before it spells a method symbol into a table. Nothing appends to
        // compiledMethods after this point (EmitUnmanagedExports and EmitCctorEnsures only
        // read it), so the snapshot stays the whole truth for the rest of the emission.
        _definedBodySymbols = new HashSet<string>(compiledMethods.Count, StringComparer.Ordinal);
        foreach (var m in compiledMethods)
            _definedBodySymbols.Add(m.CppName);
        _c.ValidateInvariantCompareInfoDispatch();
        AssertCalledBodiesEmitted();
        AssertNoAllocClosures(compiledMethods);
        Timing.Mark("compile-bodies");

        NoteRuntimeExceptionAncestors();
        _emit = ComputeEmitted(final: true);
        _emittedCache = null;
        // A delegate invoker names its Invoke signature types by value or pointer; ensure
        // any class type there is at least opaquely emitted even when it is otherwise only
        // referenced through the delegate. LOOK THROUGH A BYREF: a `ref T` / `out T`
        // parameter renders as T's own struct pointer, so the ELEMENT is the type the
        // invoker's declaration names, and skipping it emits a declaration against an
        // undeclared struct (the BCL's Regex `MatchCallback<TState>(ref TState, Match)`
        // over a ValueTuple, visible only in a shared-generics build).
        foreach (var d in _emit.Where(c => c.IsDelegate).ToList())
            if (d.Methods.FirstOrDefault(m => m.Name == "Invoke") is { } inv)
                foreach (var t0 in inv.Signature.ParameterTypes.Append(inv.Signature.ReturnType))
                {
                    var t = t0;
                    while (t is { Kind: TypeKind.ByRef, Element: { } brEl })
                        t = brEl;
                    if (t is { Kind: TypeKind.Class, Class: { IntrinsicCppName: null } tc })
                        _c.NoteReferencedType(tc);
                }
        // Reading GetGenericArguments materializes every element. Preserve the
        // identity of closed arguments before building the opaque base closure. A
        // deferred instantiation's arguments are noted too: reflection metadata can
        // still bring the instantiation in late, and its arguments must then carry the
        // base chains and rows an emitted instantiation's arguments carry.
        var notedGenericOwners = new HashSet<ClassInfo>();
        foreach (var seed in _emit.Concat(_c.ReferencedTypes).Concat(_deferredInstantiations).Distinct().ToList())
            for (ClassInfo? owner = seed; owner is not null && notedGenericOwners.Add(owner); owner = owner.BaseClass)
                foreach (var argument in owner.Context.TypeArgs)
                {
                    if (Compilation.ContainsGenericVar(argument) || Compilation.ContainsCanonPlaceholder(argument))
                        continue;
                    var resolved = argument.Kind == TypeKind.External && _c.ResolveExternalClass(argument) is { } loaded
                        ? TypeDesc.MakeClass(loaded) : argument;
                    _c.NoteTypeIdentityClosure(resolved, keepSeed: false);
                }
        // Reference-only types not otherwise emitted become opaque empty layouts
        // (forward-declared struct + minimal type-info), so dead-branch casts
        // compile without dragging in their real field/interface closure.
        foreach (var c in _c.ReferencedTypes)
            if (c is { IntrinsicCppName: null, IsEnum: false } && !_emit.Contains(c))
            {
                // A referenced-only DELEGATE stays non-opaque: reflection over a
                // typeof-only delegate type must still see its Invoke signature
                // (Expression.Lambda<TDelegate> validates typeof(TDelegate) via
                // GetMethod("Invoke") + GetParameters). Invoke has no IL body
                // (Rva == 0), so the method-table row survives the reachability
                // trim and its dginvoke thunk emits with the delegate class —
                // the full metadata costs only the table rows.
                if (!c.IsDelegate)
                    _opaque.Add(c);
                EmitAdd(c);
                // A grouped specialization's struct name redirects to its
                // canonical owner's; when the only group member is this
                // referenced-only type, the owner is not in the emit closure
                // yet, so pull it in (opaquely — nothing reads its fields)
                // or the type-info's sizeof would name an undefined struct.
                if (ClassInfo.ShareStructLayout && c.SharedOwner is { } owner
                    && EmitAdd(owner))
                    _opaque.Add(owner);
                // Keep the base chain: the opaque type-info still backs isinst /
                // IsAssignableFrom over a typeof-only type (Expression.Lambda
                // validates typeof(TDelegate) against MulticastDelegate), so its
                // bases come in opaquely too instead of truncating at nullptr.
                for (var bc = c.BaseClass; bc is { IntrinsicCppName: null, IsEnum: false }; bc = bc.BaseClass)
                    if (EmitAdd(bc))
                        _opaque.Add(bc);
            }
        // Canonical shared generics: interface tables grow an alias row per
        // implemented closed generic interface whose canonical form has a type-info
        // (see EmitTypeInfos), so a shared body's canonical-interface probe
        // (dn2cpp_resolve_interface with e.g. ti_IEqualityComparer_$CnInt32)
        // resolves on real receivers. Only a form a compiled body probes
        // (MethodCompiler.ItfDispatchTi) or a runtime-template level's tables name
        // gets a type-info; any other canonical interface keeps at most its struct
        // layout and gets neither a type-info nor alias rows
        // (SkipsCanonicalInterfaceTypeInfo). Patch imports use real identities.
        if (_c.SharedGenericsEnabled)
        {
            // The alias row rides on the REAL interface's slot table, which only
            // materializes when that interface is itself in the emit set. A
            // receiver whose interfaces are dispatched exclusively through shared
            // canonical bodies (e.g. DoublyLinkedList<SymbolicRegexNode<BDD>>
            // enumerated only inside the shared SymbolicRegexBuilder<CnRef>.
            // CreateConcatAlreadyReversed) has no compiled site referencing the
            // real IEnumerable<...>, so pull the real interface in wherever a
            // retained shared body actually probes its canonical form — else the
            // canonical dn2cpp_resolve_interface probe finds no row and traps.
            var probedCanonItfs = new HashSet<ClassInfo>();
            foreach (var kv in _c.SharedItfDispatches)
                if (_c.Reachable.Contains(kv.Key))
                    probedCanonItfs.UnionWith(kv.Value);
            foreach (var cls in _emit.ToList())
            {
                if (cls.IsInterface || cls.IsEnum || cls.IsAbstract || IsOpaque(cls))
                    continue;
                for (var c = cls; c is not null; c = c.BaseClass)
                    foreach (var itf in c.Interfaces)
                        if (_c.CanonicalInterfaceOf(itf) is { } citf
                            && probedCanonItfs.Contains(citf) && EmitAdd(itf))
                            _opaque.Add(itf);
            }
            // Slot thunks compare against the canonical signature even without a probe.
            foreach (var cls in _emit.ToList())
                for (var c = cls; c is not null; c = c.BaseClass)
                    foreach (var itf in c.Interfaces)
                        if (_c.CanonicalInterfaceOf(itf) is { } citf && !_emit.Contains(citf))
                            _c.EnsureCompleted(citf);
            foreach (var aei in _c.ArrayEnumerableElementTypes.Values.ToList())
                foreach (var disp in aei.Dispatches)
                    if (_c.CanonicalInterfaceOf(disp.Itf) is { } citf && !_emit.Contains(citf))
                        _c.EnsureCompleted(citf);
            _c.CompletePendingSpecializations();
        }
        // Signature-only delegates need declarations, without recursively rooting invokers.
        var shippedInvokerClasses = _c.ShippedDelegateInvokerUses.ToList();
        shippedInvokerClasses.Sort(ClassInfo.CompareByOrder);
        var invokerNames = new HashSet<string>(StringComparer.Ordinal);
        _delegateInvokerClasses = EmittedClasses.Where(c => c.IsDelegate)
            .Concat(shippedInvokerClasses)
            .Where(c => invokerNames.Add(c.CppName)).ToList();
        do
        {
            if (ClassInfo.ShareStructLayout)
                CloseTopoOnlyLayouts();
        }
        while (DeclareDelegateInvokerTypes());

        // A `static Main(string[] args)` entry point's epilogue builds the args
        // array tagged with the precise ti_arr_string handle. That per-element array
        // type-info is only emitted (by EmitArrayTypeInfos, below) when its element is
        // noted — and a plain `args[i]`/`args.Length` body never notes it — so note it
        // here, before EmitTypeInfos runs.
        if (EntryPoint is { Signature.ParameterTypes: [{ Kind: TypeKind.SZArray, Element: { } el }] } && el.IsString)
            _c.NoteArrayElementType(el);

        // Emission is split across a shared header (type layouts + external-linkage
        // declarations) and one-or-more TUs, so a large program compiles in parallel: only
        // symbols referenced ACROSS TU boundaries are promoted to external linkage and
        // declared in the header (ti_/ty_/gendef_/rgctx_ handles, method prototypes,
        // statics, string literals); everything referenced only within one class's metadata
        // block stays file-local and co-located with it.
        string asmName = _c.Reader.GetString(_c.Reader.GetAssemblyDefinition().Name);
        o.Header.AppendLine("// Auto-generated by Dn2Cpp.Transpiler — do not edit.");
        o.Header.AppendLine($"// Source assembly: {asmName}");
        o.Header.AppendLine("#pragma once");
        o.Header.AppendLine($"#include \"{_backend.RuntimeHeader}\"");
        // The portable-SIMD vector surface is included explicitly rather than ridden
        // in through the runtime header: generated code is the only consumer of
        // dn2cpp_vec_*, and keeping dn2cpp.h vector-free spares every runtime TU
        // (they reach it through the lane headers) the ~100k preprocessed lines of
        // hwy/highway.h under the default DN2CPP_USE_HIGHWAY=ON.
        o.Header.AppendLine("#include \"dn2cpp_vectors.h\"");
        if (_c.Modules.Any(m => m.NumberBigInteger is { } layout && _emit.Contains(layout.Integer)))
            o.Header.AppendLine("#include \"dn2cpp_number_biginteger.h\"");
        if (_c.UsesPlatformIsa)
        {
            o.Header.AppendLine("#include \"dn2cpp_cpu_features.h\"");
            foreach (string header in _c.PlatformIsaHeaders)
                o.Header.AppendLine($"#include \"{header}\"");
        }
        o.Header.AppendLine();

        o.Data.AppendLine("// Auto-generated by Dn2Cpp.Transpiler — do not edit.");
        o.Data.AppendLine($"// Source assembly: {asmName}");
        o.Data.AppendLine(GeneratedFiles.HeaderInclude);
        o.Data.AppendLine();

        // Managed type layouts go in the header (every TU needs the complete struct defs).
        // After EmitStructs: a P/Invoke entry point may pass/return a blittable value
        // struct by value, so its extern "C" declaration references the managed struct's
        // complete C++ layout (t_<Name>), which EmitStructs defines.
        _metadataStringHeaderOffset = o.Header.Length;
        _interfaceRowsFinal = true;
        EmitStructs(o.Header);
        Timing.Mark("emit-structs");
        // After EmitStructs (which defines every managed t_<Name> layout) and before the
        // P/Invoke extern declarations (a by-value non-blittable struct param's extern decl
        // names tn_<Name>): emit the native marshalling structs (-> header) + their
        // field-by-field marshal-in/out helpers (-> data).
        EmitPInvokeMarshalStructs(o);
        EmitPInvokeDeclarations(o.Header);
        // Every symbol declared from here to the end of the header is defined by this
        // image's own translation units, so its declaration is hidden: -fvisibility=hidden
        // reaches definitions only, and a reference through a default-visibility
        // declaration binds through the GOT. A symbol another link unit may define, like
        // the P/Invoke entry points above, must be declared ahead of this line. The type
        // layouts stay ahead of it too: a variable takes the visibility its type was
        // declared with, which would hide a declaration that has to stay default.
        BeginHiddenDeclarations(o.Header);
        EmitLazyPInvokeCaches(o.Header);
        EmitStaticFields(o);

        // Method prototypes go in the header (external linkage): a body in any TU may call
        // a method defined in another TU.
        o.Header.AppendLine("// ---- method forward declarations ----");
        foreach (var m in compiledMethods)
            o.Header.AppendLine($"{MethodCompiler.Signature(m, inlineCycles.Contains(m.CppName))};");
        o.Header.AppendLine();

        // The reflection keep-set (reflection trimming), materialized HERE and not earlier:
        // ComputeEmitted's delegate-invoker pass above still appends to ReferencedTypes,
        // which is one of the seeds. A no-op when trimming is disabled.
        _c.ComputeReflectionKeepSet();
        EmitTypeInfos(o);
        if (_c.PendingEmbeddedTypeObjects is { Count: > 0 } pendingTypeObjects)
            throw new InvalidOperationException(
                $"Direct typeof requires an embedded Type object: {pendingTypeObjects.OrderBy(s => s, StringComparer.Ordinal).First()}");
        EmitNamedSlotMissReporters(o.Header);
        EmitReflectionTypeTokens(o);
        _c.ValidateInvariantCompareInfoDispatch();
        // Every ti_ an emitted body named is now either defined by the type-info emission
        // just run or a genuine hole; assert the former before the C++ link finds the latter.
        AssertNamedTypeInfosDefined();
        // The sibling check over C++ struct types: every t_ an emitted body named as a type
        // (a field-access cast, a dispatch fn-ptr signature, a sizeof) must be one the layout
        // emission forward-declares (EmittedClasses) — else an undeclared t_ at the C++ compile.
        AssertNamedStructsDefined();
        Timing.Mark("emit-typeinfos");
        var compiledAssemblies = _c.NeedsCompiledAssemblies ? new HashSet<string>(StringComparer.Ordinal) : null;
        EmitTypeRegistry(o.BeginDataBlock(), compiledAssemblies);
        if (compiledAssemblies is not null)
            EmitCompiledAssemblies(o, compiledAssemblies, compiledMethods);
        EmitBindingStandIns(o.Data);
        EmitRuntimeTemplates(o.Data);
        EmitTypeBinds(o.Data);
        EmitCompletedTaskAccessor(o);
        if (_c.NeedsEncodingDecoder)
            EmitEncodingDecoder(o.Header);
        EmitThrowHelperArgumentNames(o);
        EmitInvariantCompareInfoFactories(o);
        EmitTaskExceptionHolderHooks(o);
        EmitTaskSchedulerQueue(o);
        // Hot-update base build: hash the canonical ABI contract over the emitted
        // classes (now final — bodies compiled, opaque fill done) into the base
        // binary, pre-emit the N2M vtable trampolines the patch loader installs
        // for interpreted virtual overrides, and hand the sidecar manifest
        // (hash + vtable slot layouts) back to the driver.
        string? baseAbiJson = null;
        if (_hotUpdateBase)
        {
            ulong abiHash = AbiContract.HashUtf8(AbiContract.Serialize(EmittedClasses,
                _c.SharedGenericsEnabled ? AbiContract.CanonPolicyVersion : 0));
            o.Data.AppendLine("// ---- hot-update base-image ABI hash (docs/BPI-FORMAT.md) ----");
            o.Data.AppendLine($"extern \"C\" const uint64_t dn2cpp_base_image_abi_hash = 0x{AbiContract.Hex16(abiHash)}ULL;");
            o.Data.AppendLine();
            // Canonical-world classes (placeholder type args) never carry
            // per-instantiation metadata — no type-info, no registry row — so
            // they can neither appear in the manifest nor back an N2M
            // trampoline/bridge table entry; the per-real group members do.
            // Use the same dispatch owners for both manifests and the bridges.
            var patchBases = EmittedClasses.Where(IsPatchBase).ToList();
            var patchInterfaces = EmittedClasses.Where(c => c.IsInterface && IsPatchAncestor(c)).ToList();
            var delegateClasses = _delegateInvokerClasses.Where(c => !IsOpaque(c)
                && !IsCanonicalWorld(c)).ToList();
            // Struct names actually declared in this image: a slot signature can
            // reference a class tree-shaking dropped (e.g. a skipped-body engine
            // shim virtual's InputEvent argument in a GDExtension build), and a
            // bridge over such a slot would not compile.
            var declaredStructs = EmittedClasses.Select(c => c.CppStructName)
                .ToHashSet(StringComparer.Ordinal);
            EmitN2MTrampolines(o.Data, patchBases, declaredStructs);
            // No patch can name IFormatProvider, whose type-info the runtime owns, but a type
            // emitted at run time can implement it.
            EmitN2MItfTrampolines(o.Data, !_c.RuntimeEmitUsed ? patchInterfaces
                : [.. patchInterfaces, .. _referencedIntrinsicTis.Where(c => c is { IsInterface: true, IntrinsicCppName: not null })],
                declaredStructs);
            EmitDelegateInterpBridges(o.Data, delegateClasses, declaredStructs);
            // Closed generic reference-type instantiations (collections, generic
            // delegates, generic interfaces): the manifest maps each one's
            // base⇄converter key to its mangled registry name so the patch
            // converter can bind a base-image generic type it never loaded.
            var genericClasses = EmittedClasses
                .Where(c => c.GenericArity > 0 && c.Context.TypeArgs.Length > 0
                    && !c.IsValueType && !c.IsEnum && !IsOpaque(c) && !IsCanonicalWorld(c)
                    && !IsRuntimeTemplateLevel(c));
            (string Key, string Mangled) Instantiation(ClassInfo c, bool registryNames)
            {
                string definition = _c.GenericDefFullName(c);
                if (registryNames && Compilation.EnclosingTypeName(c) is { } enclosing)
                    definition = enclosing + "+" + definition;
                return (AbiContract.InstantiationKey(definition, c.Context.TypeArgs,
                    registryNames ? "" : null), c.FullName);
            }
            // The conditional default-reference verdicts ride along as a build-input
            // record: the base injects and the converter does not, so the converter needs
            // to know which shims the base carried to tell that expected asymmetry from a
            // wrong -r set. Outside the hash — see AbiContract.ManifestJson.
            var namedInterfaces = patchInterfaces.Where(c => c.Context.TypeArgs.Length == 0).ToList();
            baseAbiJson = AbiContract.ManifestJson(abiHash, patchBases.Where(c => c.Context.TypeArgs.Length == 0),
                namedInterfaces, genericClasses.Select(c => Instantiation(c, registryNames: false)), _c.DefaultRefRecord);
            if (_c.RuntimeIL)
            {
                o.Header.AppendLine("void dn2cpp_install_runtime_il();");
                // Structs cross the runtime converter too, whose slot signatures name a
                // compiled instantiation as the base image does. Only the instantiations
                // over a value type a patch can name are listed beyond the base's own, and
                // the arguments of a listed one, because its key contains their names.
                var imports = EmittedClasses.Where(c => c.GenericArity > 0 && c.Context.TypeArgs.Length > 0
                    && !c.IsEnum && !IsOpaque(c) && !IsCanonicalWorld(c) && !IsRuntimeTemplateLevel(c)
                    && (!c.IsValueType && c.Context.TypeArgs.All(t => !IsValueArgument(t))
                        || IsNameable(c) && c.Context.TypeArgs.All(IsNameableArgument))).ToHashSet();
                var arguments = new Queue<TypeDesc>(imports.SelectMany(c => c.Context.TypeArgs));
                while (arguments.TryDequeue(out var argument))
                {
                    while (argument.Element is { } element)
                        argument = element;
                    if (argument.Class is { Context.TypeArgs.Length: > 0 } nested && imports.Add(nested))
                        foreach (var inner in nested.Context.TypeArgs)
                            arguments.Enqueue(inner);
                }
                EmitRuntimeIL(o.BeginDataBlock(), AbiContract.ManifestJson(abiHash,
                    patchBases, namedInterfaces, imports.Select(c => Instantiation(c, registryNames: true)),
                    _c.DefaultRefRecord, embedded: true));
            }
        }
        EmitAssemblyRegistry(o);
        _c.ValidateReflectionMetadataFormats();
        FinishMetadataEncoding(o);
        EmitStringLiterals(o);
        // Enum Object.ToString bodies, after the literal table they reference.
        if (_enumToStringFns.Length > 0)
        {
            o.Data.AppendLine("// ---- enum Object.ToString (member-name formatting) ----");
            o.Data.Append(_enumToStringFns);
            o.Data.AppendLine();
        }
        EmitBlobs(o);

        EmitDelegateAdapters(o);
        EmitDelegateInvokers(o);
        EmitDelegateReflBinds(o);
        // After the delegate invokers (which the pool thunks call) and before the
        // method bodies (whose Marshal fn-ptr intrinsics AND delegate-typed P/Invoke
        // call sites reference the pool helpers). Every delegate → native function
        // pointer conversion — explicit or a P/Invoke parameter marshal — goes through
        // this one persistent, GC-rooted pool.
        EmitMarshalFnPtrThunks(o);
        EmitMarshalOffsetLookups(o);

        // Generic-virtual-method type-switch dispatchers (header prototype + body).
        // Emitted before the method bodies that call them; they reference only
        // header-visible symbols (the override impls' forward decls and the ti_ externs).
        EmitGvmDispatchers(o);

        // The method bodies are already out: EmitBody routed each one as it compiled —
        // inline-promoted ones into the header buffer that
        // closes generated.h below, the rest into body chunks that streamed to disk as they
        // sealed. A body may land in any TU, so it only ever names header-visible symbols;
        // that is what makes routing it before the header exists sound.
        //
        // Single-TU mode is the exception and cannot be: with splitting off there are no
        // chunks, so the bodies share generated.cpp with the data definitions above and
        // have to follow them. Replay them here, after the data definitions.
        if (unsplitBodies is not null)
        {
            o.Data.AppendLine("// ---- method bodies ----");
            for (int i = 0; i < unsplitBodies.Count; i++)
            {
                o.Data.AppendLine(unsplitBodies[i]);
                unsplitBodies[i] = null!;   // released as it is copied
            }
        }
        Timing.Mark("emit-bodies");

        // C-symbol exports for [UnmanagedCallersOnly(EntryPoint = ...)] methods, after
        // the bodies (they only reference the header-declared method prototypes).
        EmitUnmanagedExports(o.Data, compiledMethods);

        // Static constructors run at their first trigger, as in .NET: compiled use sites,
        // emitted entries and the metadata rows' initializer hooks all call the type's
        // idempotent __ensure wrapper. Only module initializers run in the startup pass
        // (EmitInitCalls): no use site names `<Module>`, so no guard could run one. A static
        // dependency points from a referencing assembly into its references, never back, so
        // ordering them by assembly-reference depth (CoreLib 0, the entry assembly deepest)
        // runs a library's initializer before those of the assemblies that use it.
        var allCctors = compiledMethods
            .Where(m => m.IsStatic && m.Name == ".cctor" && m == m.DeclaringClass.StaticCctor)
            .ToList();
        var cctorSet = new HashSet<MethodInfo>(allCctors);
        foreach (var cls in _c.Classes
            .Where(c => c.Name == "<Module>" && c.MembersReady
                && !Compilation.IsFrameworkAssemblyName(c.Module.AssemblyName)
                && (c.InvalidStaticCctor ?? c.BodilessStaticCctor) is not null)
            .OrderBy(c => (c.InvalidStaticCctor ?? c.BodilessStaticCctor)!.CppName, StringComparer.Ordinal))
        {
            var cc = (cls.InvalidStaticCctor ?? cls.BodilessStaticCctor)!;
            if (cctorSet.Add(cc))
                allCctors.Add(cc);
        }
        var modDepth = ModuleInitDepths();
        var startupCctors = allCctors
            .Where(m => m.DeclaringClass.Name == "<Module>"
                && !Compilation.IsFrameworkAssemblyName(m.DeclaringClass.Module.AssemblyName))
            .OrderBy(m => modDepth.GetValueOrDefault(m.DeclaringClass.Module, 0))
            .ThenBy(m => m.CppName, StringComparer.Ordinal)
            .ToList();
        // The entry type's guard joins the wrappers below; its main runs it before Main.
        EntryInitializer = _c.EntryPoint is { } entry && _c.Reachable.Contains(entry) ? InitializerGuard(entry) : null;
        // A wrapper for every compiled initializer and every guarded one: guards, hooks and
        // the startup pass all run an initializer only through it.
        EmitCctorEnsures(o, allCctors, compiledMethods);
        // Slot operands must precede any inline body that names them.
        _c.EmittedClassVtableLayout?.EmitOperands(o.Header);
        // Inline-promoted bodies close the header —
        // after the cctor __ensure guards just above, the last header-declared
        // symbols a body can name.
        if (inlineBodies.Count > 0)
        {
            o.Header.AppendLine("// ---- inline-promoted method bodies ----");
            foreach (var (method, text) in inlineBodies)
                ForceInlineGraph.AppendDefinition(o.Header, text, inlineCycles.Contains(method.CppName));
        }
        // The entry point / Godot tables are definitions, so they land in the primary
        // Data TU (generated.cpp); they reference only header-visible symbols.
        _backend.EmitEpilogue(this, o.Data, startupCctors);
        // Nothing appends to the header after the epilogue.
        EndHiddenDeclarations(o.Header);

        // Every mouth that can name a precise ti_arr_ handle has now run — the reflection
        // tables, the attribute rows, the assembly registry and the backend's epilogue — so
        // the degrade tally is complete and can be answered for. Kept here rather than beside
        // AssertNamedTypeInfosDefined for exactly that reason.
        AssertArrayTypeInfosResolved();

        // Flush the last chunk of each stream.
        // Header and Data stay as builders — the driver ToString()s and releases them
        // one at a time rather than holding both final strings at once.
        o.SealChunks();
        Timing.Mark("emit-rest");
        if (EmitCensus.Enabled)
            EmitCensusReport(o);
        if (inlineCppBodies.Count > 0)
            writeChunk(GeneratedFiles.InlineCpp, RenderInlineCppUnit(inlineCppBodies));
        if (_c.UsesPlatformIsa)
        {
            // The detector is app-specific: a runtime archive is shared across outputs,
            // while only this output knows whether an ISA token/helper survived reachability.
            // Emit it after every managed-input validation, and keep it out of both the
            // runtime archive and generated.h's PCH.
            writeChunk(GeneratedFiles.PlatformIsa,
                "// Auto-generated by Dn2Cpp.Transpiler — do not edit.\n"
                + "#include \"intrinsics/dn2cpp_cpu_features.cpp\"\n");
        }
        if (_c.ObfuscationEnabled)
            writeChunk(GeneratedFiles.ObfuscationTargets, BuildObfuscationTargets());
        ReportParallelBodyStats();
        return new EmittedSources(o.Header, o.Data, o.BodyChunks, o.MetadataChunks, o.DataChunks,
            o.HotPathChunks, baseAbiJson);
    }

    /// <summary>Hands what emission still holds to <see cref="EmitCensus"/> — the two
    /// builders the driver has yet to write plus the pools that fed them. Gated at the
    /// call site for the reason <c>TypeMetadataEmitter.Census</c> is: the walks are real
    /// work, and this one runs at the peak.</summary>
    private void EmitCensusReport(CppOutput o)
    {
        long litChars = 0;
        foreach (string s in _literals.Literals)
            litChars += s.Length;
        long blobBytes = 0;
        foreach (byte[] b in _literals.Blobs)
            blobBytes += b.Length;
        long defBodyChars = 0;
        int defBodyCount = 0;
        if (_definedBodySymbols is { } defBody)
            foreach (string s in defBody)
            {
                defBodyChars += s.Length;
                defBodyCount++;
            }
        long defTiChars = 0;
        foreach (string s in _definedTypeInfoSyms)
            defTiChars += s.Length;
        EmitCensus.ReportEmission(
            o.Header.Length, o.Data.Length, _literals.Literals.Count, litChars,
            _literals.Blobs.Count, blobBytes, _enumToStringFns.Length,
            _c.NamedBodySymbols is { } nb ? nb.Count : 0, defBodyCount, defBodyChars,
            _definedTypeInfoSyms.Count, defTiChars, o.BodyChunks, o.MetadataChunks, o.DataChunks);
    }

    /// <summary>Debug backstop for shared generics (on in DEBUG builds or with
    /// DN2CPP_SHARED_ASSERT=1): no emitted shared body's text may name the
    /// vtable/rgctx/static-field symbols of a class that belongs to a
    /// sharing group (a linked alias, or a real specialization whose arguments
    /// canonicalize — even when the link was shape-dropped). Shared bodies may
    /// name owner-group (placeholder-bearing — including the canonical
    /// interface handles, by design) or placeholder-free type-info handles;
    /// naming a grouped instantiation's per-context storage (rgctx_/sf_) or,
    /// dormantly, its vtable means a placeholder leaked a real instantiation's
    /// identity into shared text, unless a static-field IL operand fixes that exact
    /// storage independently of the body's type arguments. The type-info (ti_) arm
    /// is deliberately NOT enforced; the reasoning is at the loop below.</summary>
    /// <summary>Whether the shared-body backstop below runs. Consulted by the body sink,
    /// which tees the canonical bodies' text only when it does — the check is the only
    /// thing that still needs a body's text after emission has streamed it out, and it
    /// only ever looks at canonical bodies.</summary>
    private static bool SharedAssertEnabled
    {
        get
        {
#if DEBUG
            return true;
#else
            return EnvKnobs.BoolIsOne(EnvKnobs.SharedAssert);
#endif
        }
    }

    /// <summary>The forbidden-symbol set is derived from <c>_c.Classes</c>, which KEEPS
    /// GROWING while bodies compile (each round completes new specializations) — so this
    /// cannot be a per-body check made as each body is produced. It has to run after the
    /// fixpoint, against the set as it finally stands, which is why the sink retains the
    /// canonical bodies' text at all.</summary>
    private void AssertSharedBodySymbols(List<(MethodInfo M, string Text)> canonicalBodies)
    {
        if (!SharedAssertEnabled)
            return;
        var forbiddenSyms = new HashSet<string>(System.StringComparer.Ordinal);
        var forbiddenStaticPrefixes = new HashSet<string>(System.StringComparer.Ordinal);
        // Canonical identity completion can append groups; audit the growing suffix too.
        for (int cursor = 0; cursor < _c.Classes.Count; cursor++)
        {
            var cls = _c.Classes[cursor];
            bool grouped = cls.SharedOwner is not null
                || (cls.GenericArity > 0 && !Compilation.ContainsCanonPlaceholder(cls)
                    && _c.HasCanonicalizableArgs(cls));
            if (grouped)
            {
                // A grouped class's type-info symbol (ti_...) is deliberately NOT forbidden.
                // The teed bodies are exclusively FULLY-canonical owner bodies, compiled once
                // under a context where their own group type-arguments are __Canon, so a ti_
                // reaching one is either the body's own canonical identity (never in this set:
                // a canonical owner is not `grouped`) or placeholder-free — i.e. sourced from a
                // concrete IL token, resolving to the SAME type-info for every real member
                // running the one shared body, with the alias rows guaranteeing that row exists
                // on every real receiver. The other three arms stay protective: rgctx_ (a
                // canonical body takes its context as the hidden __rgctx param and must never
                // bake in a concrete instantiation's), sf_ (a concrete static-storage symbol
                // needs an independent concrete IL operand to justify that storage), and vt_
                // (dormant — emitted only in metadata — kept because it is harmless).
                forbiddenSyms.Add(cls.CppVtableName);
                forbiddenSyms.Add("rgctx_" + cls.CppName);
                forbiddenStaticPrefixes.Add("sf_" + cls.CppName + "_");
            }
            // Real generic-method instances also own per-method context tables.
            if (!cls.MembersReady)
                continue; // a specialization nothing reached has no methods to forbid —
                          // and asking it for them would decode every one
            foreach (var m in cls.Methods)
                if (m.NameSuffix != "" && m.SharedOwner is not null
                    && !Compilation.IsCanonicalMethod(m))
                    forbiddenSyms.Add("rgctx_" + m.CppName);
        }
        var sfPrefixLookup = forbiddenStaticPrefixes.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var (m, body) in canonicalBodies)
        {
            HashSet<string>? concreteStatics = null;
            foreach (System.Text.RegularExpressions.Match match in
                     System.Text.RegularExpressions.Regex.Matches(body, @"\b(?:ti|vt|rgctx)_[A-Za-z0-9_]+"))
                if (forbiddenSyms.Contains(match.Value))
                    throw new InvalidOperationException(
                        $"shared-generics backstop: shared body {m.CppName} names "
                        + $"the instantiation-specific symbol {match.Value}");
            // One linear scan per body instead of one Contains pass per forbidden prefix:
            // every position a prefix could match starts with "sf_", and a prefix is all
            // identifier characters ending in '_', so probing every '_'-terminated cut of
            // the identifier run at each "sf_" occurrence visits exactly the positions the
            // per-prefix scans matched at.
            for (int at = body.IndexOf("sf_", StringComparison.Ordinal); at >= 0;
                 at = body.IndexOf("sf_", at + 1, StringComparison.Ordinal))
            {
                int end = at + 3;
                while (end < body.Length && (char.IsAsciiLetterOrDigit(body[end]) || body[end] == '_'))
                    end++;
                for (int cut = at + 4; cut <= end; cut++)
                    if (body[cut - 1] == '_' && sfPrefixLookup.Contains(body.AsSpan(at, cut - at)))
                    {
                        // Resolve the IL operand in the canonical context independently
                        // of emission; admitting the whole class would hide leaked siblings.
                        concreteStatics ??= _c.ConcreteStaticFieldSymbols(m);
                        if (concreteStatics.Contains(body[at..end]))
                            break;
                        throw new InvalidOperationException(
                            $"shared-generics backstop: shared body {m.CppName} names "
                            + $"a static field of the instantiation-specific group '{body[at..cut]}*'");
                    }
            }
        }
    }

    /// <summary>The C++ method symbols this emission DEFINES: <c>{m.CppName : m ∈
    /// compiledMethods}</c>, materialized once in <see cref="Emit"/> right after the
    /// emission body pass. The header's forward-declaration block is spun out of that same
    /// list and nothing else, so this set IS what the linker will be handed — which is why
    /// both readers ask it rather than approximating with <c>Reachable</c> (a superset: a
    /// reachable method bound to a shared canonical body, or one the backend skips, defines
    /// no symbol of its own). Null until that pass has run.</summary>
    private HashSet<string>? _definedBodySymbols;

    /// <summary>The symbol a backend's epilogue may spell for <paramref name="m"/>, or a
    /// loud failure. A ClassDB/registration table is emitted text that is NOT a method body,
    /// so <see cref="AssertCalledBodiesEmitted"/> structurally cannot see it — it diffs what
    /// bodies name — and the epilogue's own tables would otherwise reach the C++ compiler
    /// naming an undeclared identifier. It asks a stronger question than the
    /// <c>_c.Reachable.Contains(...)</c> the other emitter-side address sites ask: those
    /// legitimately fall back to a null slot when nothing reaches the method, whereas an
    /// engine entry point has no C# caller by construction — degrading it to
    /// <c>nullptr</c> would ship a game whose <c>_Ready</c> never runs.
    ///
    /// <para><paramref name="site"/> names the table row for the message; it is the only
    /// thing the caller knows that this cannot re-derive.</para></summary>
    internal string RequireDefinedBodySymbol(MethodInfo m, string site)
    {
        if (_definedBodySymbols is not { } defined)
            throw new InvalidOperationException(
                $"{site}: the defined-body-symbol set is not materialized — an epilogue "
                + "asked for a method symbol before the emission body pass ran.");
        if (defined.Contains(m.CppName))
            return m.CppName;
        string what = $"{m.DeclaringClass.FullName}::{m.Name}  ->  {m.CppName}";
        // Bad input, not a transpiler bug: somebody cut a method the backend has to name.
        // NotSupportedException, so the driver renders it as one `error:` line (exit 2)
        // instead of a raw stack — the exception contract in AGENTS.md.
        if (_c.IsBoundedMethod(m.DeclaringClass.FullName, m.Name))
            throw new NotSupportedException(
                $"{site} must name {what}, but that method is CUT — this emission defines "
                + "no body for it, so the generated C++ would name an undeclared symbol. "
                + "The slot is an ENGINE entry point: nothing in the C# call graph reaches "
                + "it, so a cut here cannot be neutralized at a call site the way an "
                + "ordinary call is. Drop the --cut spec for this method, or stop "
                + "overriding/exporting it in C#.");
        throw new InvalidOperationException(
            $"{site} must name {what}, but this emission defines no body for it. The "
            + "backend rooted the method and emission dropped it — an emitted table would "
            + "name a symbol the header never declares.");
    }

    /// <summary>The named-symbol backstop: every method symbol an emitted body spells out
    /// must be a symbol some emitted body DEFINES (<see cref="_definedBodySymbols"/> — the
    /// forward-declaration block's own source, exactly, with no other). A body naming a
    /// symbol outside it is the asymmetry this exists to catch: reachability cut an edge
    /// that emission still walks, and the transpile SUCCEEDS, so the failure surfaces one
    /// stage later as a C++ link error against a mangled name with no caller, callee or
    /// reason attached. Here all three are still in hand.
    ///
    /// Compared by SYMBOL, never by MethodInfo identity: a minted structural-equality body
    /// whose CppName collides with a twin's is deliberately left out of the compiled list —
    /// one definition serves both — yet the symbol IS defined, by the twin. The linker only
    /// ever sees names, so this asks the question the linker asks.
    ///
    /// Unconditional, with no build-configuration or environment escape hatch (a gated
    /// assert is one nobody runs), and decode-free: CppName reads neither Signature nor
    /// Methods, so recording and checking grows no closed generic.</summary>
    private void AssertCalledBodiesEmitted()
    {
        // Off during planning, whose bodies never reach the output. (--measure never runs
        // Emit at all; MeasureGaps runs this same diff itself, with the dropped bodies'
        // symbols unioned into `defined`, and reports survivors as `dangling` gap rows.)
        if (_c.NamedBodySymbols is not { Count: > 0 } named)
            return;
        var defined = _definedBodySymbols!;
        var missing = named.Where(kv => !defined.Contains(kv.Key.CppName))
            .OrderBy(kv => kv.Key.CppName, StringComparer.Ordinal)
            .ToList();
        if (missing.Count == 0)
            return;

        var (callee, caller) = (missing[0].Key, missing[0].Value);
        var sb = new StringBuilder();
        sb.AppendLine($"named-symbol backstop: {missing.Count} method symbol(s) named by an emitted "
                      + "body, defined by none — the C++ link would fail on the mangled name.");
        sb.AppendLine("Either reachability must keep the callee's body, or the call site must lower "
                      + "to something that does not name it.");
        sb.AppendLine($"  callee: {callee.DeclaringClass.FullName}::{callee.Name}  ->  {callee.CppName}");
        sb.AppendLine($"  caller: {caller.DeclaringClass.FullName}::{caller.Name}  ->  {caller.CppName}");
        sb.AppendLine($"  reach:  {_c.ReachChain(caller)}");
        const int more = 8;
        foreach (var (m, by) in missing.Skip(1).Take(more))
            sb.AppendLine($"  also:   {m.DeclaringClass.FullName}::{m.Name}  ({m.CppName})"
                          + $"  named by {by.DeclaringClass.FullName}::{by.Name}");
        if (missing.Count > more + 1)
            sb.AppendLine($"  ... and {missing.Count - more - 1} more");
        throw new InvalidOperationException(sb.ToString());
    }

    /// <summary>The type-info half of the named-symbol backstop, the sibling of
    /// <see cref="AssertCalledBodiesEmitted"/>: every <c>ti_&lt;T&gt;</c> / <c>ti_arr_&lt;T&gt;</c>
    /// symbol an emitted body SPELLS OUT (recorded through the lowering wrappers into
    /// <see cref="Compilation.NamedTypeInfoSymbols"/>) must be one this emission DEFINES
    /// (<see cref="_definedTypeInfoSyms"/>, populated as every class/enum/array/referenced-
    /// intrinsic type-info is forward-declared). A body naming one nothing defines is the
    /// asymmetry this catches: a <c>typeof</c>/<c>isinst</c>/<c>castclass</c>/<c>box</c>/array-
    /// covariance lowering emits <c>&amp;ti_&lt;T&gt;</c> for a type whose runtime type-info no
    /// pass emits (the intrinsic-modeled classes the opaque referenced-type pass skips) — the
    /// transpile SUCCEEDS and the C++ link then fails on the undeclared mangled name with no
    /// cause attached. Here the symbol and a naming body are still in hand.
    ///
    /// Compared by SYMBOL STRING, decode-free (recording read a lowering's own output, never a
    /// Signature or Members), and off during planning / <c>--measure</c> — the recording
    /// dictionary is null there, so this returns at once, because neither can say anything true
    /// about what the OUTPUT names. Runs after <see cref="EmitTypeInfos"/>, so the defined set
    /// is complete.</summary>
    private void AssertNamedTypeInfosDefined()
    {
        if (_c.NamedTypeInfoSymbols is not { Count: > 0 } named)
            return;
        var missing = named.Where(kv => !_definedTypeInfoSyms.Contains(kv.Key))
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToList();
        if (missing.Count == 0)
            return;

        var (sym, by) = (missing[0].Key, missing[0].Value);
        var sb = new StringBuilder();
        sb.AppendLine($"named-type-info backstop: {missing.Count} type-info symbol(s) named by an "
                      + "emitted body, defined by none — the C++ link would fail on the mangled name.");
        sb.AppendLine("A typeof/isinst/castclass/box/array-covariance lowering names a type's ti_ "
                      + "while nothing emits it (an intrinsic-modeled type the opaque referenced-type "
                      + "pass skips). Emit its type-info, or lower the site to a symbol that IS emitted.");
        sb.AppendLine($"  symbol: {sym}");
        sb.AppendLine($"  named by: {by.DeclaringClass.FullName}::{by.Name}  ->  {by.CppName}");
        sb.AppendLine($"  reach:  {_c.ReachChain(by)}");
        const int more = 8;
        foreach (var (s, b) in missing.Skip(1).Take(more))
            sb.AppendLine($"  also:   {s}  named by {b.DeclaringClass.FullName}::{b.Name}");
        if (missing.Count > more + 1)
            sb.AppendLine($"  ... and {missing.Count - more - 1} more");
        throw new InvalidOperationException(sb.ToString());
    }

    /// <summary>THE definedness question — "does this emission DEFINE the type-info symbol
    /// <paramref name="sym"/>?" — and the only answer any emitter-side <c>&amp;ti_</c> mouth
    /// is allowed to consult (they all render through <see cref="TypeInfoRef"/>).
    ///
    /// <para><b>It is not the same question as <c>_emit.Contains</c>.</b> A canonical group
    /// owner (<see cref="SkipsCanonicalMetadata"/>) is in the emit set — its struct layout and
    /// its retained shared bodies emit — while its per-instantiation type-info never does, so
    /// membership says "yes" where the linker says no; enums are a second gap in the same
    /// direction (their type-infos come from <c>ReferencedTypes</c> alone), and
    /// <see cref="TopoOrder"/> pulling in a tree-shaken base is the reverse. A set of CLASSES
    /// cannot answer a question about SYMBOLS; only the set of symbols the declaration block
    /// actually wrote can (<see cref="_definedTypeInfoSyms"/>).</para>
    ///
    /// <para>Not every handle is a <c>ti_</c>: a runtime-raised exception type's
    /// <see cref="ClassInfo.CppTypeInfoName"/> is the mutable handle <c>dn2cpp.h</c> declares,
    /// which this emission never defines and never has to — the same filter
    /// <c>TypeMetadataEmitter.NoteDefinedTypeInfo</c> applies to the defined half.</para>
    ///
    /// <para>The <c>ti_arr_&lt;elem&gt;</c> handles are in scope too, through
    /// <see cref="ArrayTypeInfoDeclared"/>. Reflected members use the declaration snapshot
    /// taken before their metadata is rendered. A later array declaration exposes its
    /// definition to the type-name registry.</para></summary>
    private bool TypeInfoSymbolDefined(string sym) =>
        !sym.StartsWith("ti_", StringComparison.Ordinal)
        || _definedTypeInfoSyms.Contains(sym);

    /// <summary>The array arm of <see cref="TypeInfoSymbolDefined"/>: does this emission
    /// declare the precise <c>ti_arr_&lt;element&gt;</c> handle? The two mouths that can name
    /// one — a reflected member type (<see cref="FieldTypeInfoExpr"/>) and a custom-attribute
    /// array argument's allocation tag — ask HERE rather than each holding its own snapshot.
    ///
    /// <para>Unlike <see cref="TypeInfoRef"/> this answers rather than throws AT THE MOUTH,
    /// because both mouths have a syntactically sound degrade (the <c>System.Object</c>
    /// handle / the untagged <c>object[]</c> allocation) and the emission that follows is
    /// well-formed C++ either way. A "no" is nevertheless RECORDED
    /// (<see cref="_arrayTiDegrades"/>) and answered for at the end of the emission by
    /// <see cref="AssertArrayTypeInfosResolved"/> — see that method for why a degrade
    /// nobody counts is the one outcome of this funnel a reader of the output cannot
    /// detect.</para></summary>
    private bool ArrayTypeInfoDeclared(TypeDesc element, string site)
    {
        // The early-call guard. Its throw is unreachable from any input, and the argument
        // for that — plus what it does catch — is at _typeInfoSymsFinal.
        if (!_typeInfoSymsFinal)
            throw new InvalidOperationException(
                $"named-type-info backstop ({site}): a precise ti_arr_ handle was asked about "
                + "BEFORE the type-info declaration block ran, so nothing can answer whether it "
                + "is declared — and the answer would silently degrade the site to an untyped "
                + "handle. Move the mouth back to at or after TypeMetadataEmitter.Emit's "
                + "declaration loops.");
        string sym = "ti_arr_" + Compilation.ArrayElemMangle(element);
        if (TypeInfoSymbolDefined(sym))
            return true;
        string key = site + " -> " + sym;
        _arrayTiDegrades[key] = _arrayTiDegrades.TryGetValue(key, out int n) ? n + 1 : 1;
        return false;
    }

    /// <summary>Every "no" <see cref="ArrayTypeInfoDeclared"/> has answered, keyed
    /// <c>"&lt;site&gt; -&gt; &lt;ti_arr_ symbol&gt;"</c> and counted — the site because the two
    /// mouths degrade differently, the symbol because it is what a fix has to make declared.
    /// Read by <see cref="AssertArrayTypeInfosResolved"/>.</summary>
    private readonly Dictionary<string, int> _arrayTiDegrades = new(System.StringComparer.Ordinal);

    /// <summary>Named array handles are required by reflected member types and
    /// typed attribute arguments. Report every missing declaration deterministically.</summary>
    private void AssertArrayTypeInfosResolved()
    {
        if (_arrayTiDegrades.Count == 0)
            return;
        int total = 0;
        foreach (var kv in _arrayTiDegrades)
            total += kv.Value;
        var sb = new StringBuilder();
        sb.AppendLine($"array type-info backstop: {total} reference(s) to a precise ti_arr_ handle "
                      + $"this emission never declared, across {_arrayTiDegrades.Count} (site, element) "
                      + "pair(s); refusing to substitute an erased array type:");
        // A List + Sort rather than an OrderBy pipeline: this file is transpiler input
        // (self-host), and the plain shapes are the ones that pipeline cleanly there.
        var keys = new List<string>(_arrayTiDegrades.Keys);
        keys.Sort(StringComparer.Ordinal);
        foreach (string key in keys)
            sb.AppendLine($"  {_arrayTiDegrades[key]}x  {key}");
        sb.AppendLine("Note the element where the mouth's pairing does: a reflected member type "
                      + "through TypeMetadataEmitter.NoteReflectedMemberTypes, an attribute "
                      + "argument through Compilation.NoteAttrArg. Both run before the "
                      + "declaration loops, which is what makes the handle exist.");
        throw new InvalidOperationException(sb.ToString());
    }

    /// <summary>The single mouth through which every emitter-side <c>&amp;ti_&lt;T&gt;</c>
    /// reference is spelled: renders the reference AND asserts, first, that this emission
    /// defines the symbol (<see cref="TypeInfoSymbolDefined"/>).
    ///
    /// <para>This is the emitter-side sibling of <see cref="AssertNamedTypeInfosDefined"/>,
    /// which cannot see any of these references: that one diffs what the compiled BODIES named,
    /// recorded through the lowering wrappers, and the emitter's own tables, dispatchers,
    /// thunks and singleton accessors are text no body ever produced. A reference nothing
    /// defines makes the transpile report success and the C++ build fail on an undeclared
    /// identifier — in a toolchain that knows nothing about IL, reachability or the emit set.
    /// Here the symbol, the type, the reason and the site are all still in hand.</para>
    ///
    /// <para>The check is a NET, not a proof: it catches a mouth on a corpus that walks it.
    /// The point of one funnel is that the mouth set is greppable and a new one cannot be
    /// written without asking the question.
    /// <paramref name="site"/> is a string literal at every caller, and
    /// <paramref name="detail"/> — the site-specific half of a diagnosis, e.g. a dispatcher's
    /// reach chain — is a thunk evaluated only on failure, so the funnel allocates nothing on
    /// the per-field and per-member paths it sits in.</para></summary>
    internal string TypeInfoRef(ClassInfo c, string site, Func<string>? detail = null)
    {
        string sym = c.CppTypeInfoName;
        if (!_typeInfoSymsFinal)
            throw new InvalidOperationException(
                $"named-type-info backstop ({site}): a &{sym} reference was rendered BEFORE the "
                + "type-info declaration block ran, so nothing can answer whether it is defined. "
                + "An emitter-side &ti_ mouth must emit at or after EmitTypeInfos' declaration "
                + "loops; move it back, or record the symbol and diff it the way "
                + nameof(AssertNamedTypeInfosDefined) + " does for compiled bodies.");
        if (!TypeInfoSymbolDefined(sym))
        {
            var sb = new StringBuilder();
            sb.AppendLine($"named-type-info backstop ({site}): an emitted reference names a "
                          + "type-info symbol this emission defines nowhere — the C++ build would "
                          + "fail on the undeclared identifier with no cause attached.");
            sb.AppendLine($"  symbol: {sym}");
            sb.AppendLine($"  type:   {c.FullName}");
            sb.AppendLine($"  why:    {TypeInfoUndefinedReason(c)}");
            if (detail is not null)
                sb.AppendLine($"  site:   {detail()}");
            sb.AppendLine("Emit the type's type-info, or drop the reference — a handle nothing "
                          + "defines is a handle no object can ever carry.");
            throw new InvalidOperationException(sb.ToString());
        }
        return "&" + sym;
    }

    /// <summary>The string-form arm of the same question, for the one emitter-side family whose
    /// <c>&amp;ti_</c> references are not rendered from a <see cref="ClassInfo"/> at the point of
    /// emission: the shared-generics rgctx tables. Their slot expressions are built by
    /// <c>Compilation.RgctxSlotExpr</c> during BODY compilation, and that fill site cannot host
    /// the check for two independent reasons — the defined set does not exist yet, and the
    /// fill's callers catch <see cref="InvalidOperationException"/> next to
    /// <see cref="NotSupportedException"/> and DEGRADE the slot to <c>nullptr</c>, so a throw
    /// there would be swallowed and quietly change which bodies get shared. The rows are
    /// RENDERED after the declaration block, which is where the question can be both answered
    /// and escaped from, so that is where it is asked.
    ///
    /// <para>Only a bare <c>&amp;ti_…</c> expression is a type-info reference; a slot may just
    /// as well hold a static-field address, a cctor-ensure thunk or <c>nullptr</c>, and those
    /// name symbols this check knows nothing about.</para></summary>
    private void RequireRenderedTypeInfoDefined(string expr, string site, ClassInfo owner)
    {
        if (!expr.StartsWith("&ti_", StringComparison.Ordinal) || TypeInfoSymbolDefined(expr[1..]))
            return;
        var sb = new StringBuilder();
        sb.AppendLine($"named-type-info backstop ({site}): a rendered row names a type-info "
                      + "symbol this emission defines nowhere — the C++ build would fail on the "
                      + "undeclared identifier with no cause attached.");
        sb.AppendLine($"  symbol: {expr[1..]}");
        sb.AppendLine($"  table:  rgctx_{owner.CppName}  ({owner.FullName})");
        sb.AppendLine("The slot's fill (Compilation.RgctxSlotExpr) force-emits the type it names; "
                      + "if that stopped reaching the type-info emission, the fill is what to fix.");
        throw new InvalidOperationException(sb.ToString());
    }

    /// <summary>Why <see cref="TypeInfoRef"/> found no definition — the half of the diagnosis
    /// the symbol name cannot carry. Ordered most-specific first: the canonical-owner case is
    /// the one seen in the wild, and it is precisely the case an <c>_emit.Contains</c> guard
    /// reports as fine.</summary>
    private string TypeInfoUndefinedReason(ClassInfo c) =>
        SkipsCanonicalMetadata(c)
            ? "a canonical group owner — in the emit set (struct layout + retained shared "
              + "bodies), but its per-instantiation metadata, type-info included, never emits"
            : SkipsCanonicalInterfaceTypeInfo(c)
                ? "a canonical interface no compiled body probes (MethodCompiler.ItfDispatchTi) "
                  + "and no runtime-template level's tables name, so neither its type-info nor "
                  + "its implementers' alias rows emit"
                : c.IsEnum && !_c.ReferencedTypes.Contains(c)
                    ? "an enum, and enum type-infos are emitted from ReferencedTypes alone — "
                      + "nothing referenced this one as a type token"
                    : !_emit.Contains(c)
                        ? "not in the emit set, and not pulled into TopoOrder as an emitted class's "
                          + "base or canonical owner either"
                        : "in the emit set, yet the declaration loop wrote no ti_ for it";

    /// <summary>The C++ struct-type half of the named-symbol backstop, the sibling of
    /// <see cref="AssertNamedTypeInfosDefined"/>: every <c>t_&lt;T&gt;</c> struct-type symbol an
    /// emitted body SPELLS OUT (recorded into <see cref="Compilation.NamedStructSymbols"/> at the
    /// three funnels that name a bare struct type — a field-access receiver cast, a dispatch
    /// function-pointer signature, a <c>sizeof</c> over a value element) must be one the layout
    /// emission FORWARD-DECLARES — i.e. one of <see cref="EmittedClasses"/>'s non-enum struct
    /// names, the exact set <see cref="EmitStructs"/> writes <c>struct t_…;</c> for. A body
    /// naming one nothing declares is the asymmetry this catches: the naming type is reached
    /// through no emit edge (an intrinsic-modeled type a transpiled BCL body field-reads, an
    /// interface or value type named only in a dispatched interface method's signature, an
    /// <c>Array.Empty&lt;T&gt;</c> value element) — the transpile SUCCEEDS and the C++ compile
    /// then fails on the undeclared <c>t_</c> with no cause attached.
    ///
    /// Compared by SYMBOL STRING, decode-free (recording read a lowering's own
    /// <see cref="ClassInfo.CppStructName"/> output, never a Signature or Members), and off
    /// during planning / <c>--measure</c> (the recording dictionary is null there). Runs after
    /// the emit set is final (<see cref="_emit"/> plus the opaque / referenced-intrinsic passes),
    /// so the defined set is complete.</summary>
    private void AssertNamedStructsDefined()
    {
        if (_c.NamedStructSymbols is not { Count: > 0 } named)
            return;
        var defined = EmittedClasses.Where(c => !c.IsEnum)
            .Select(c => c.CppStructName)
            .ToHashSet(StringComparer.Ordinal);
        var missing = named.Where(kv => !defined.Contains(kv.Key))
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToList();
        if (missing.Count == 0)
            return;

        var (sym, by) = (missing[0].Key, missing[0].Value);
        var sb = new StringBuilder();
        sb.AppendLine($"named-struct backstop: {missing.Count} C++ struct type(s) named by an "
                      + "emitted body, forward-declared by none — the C++ compile would fail on the type name.");
        sb.AppendLine("A field-access cast, a dispatch fn-ptr signature, or a sizeof names a type's "
                      + "t_ struct while nothing emits it (a type reached through no emit edge — an "
                      + "intrinsic-modeled type a BCL body field-reads, an interface/value type named "
                      + "only in a dispatched signature, an Array.Empty<T> value element). Emit its "
                      + "layout (NoteReferencedType / NoteForceEmit), or cut the body that names it.");
        sb.AppendLine($"  symbol: {sym}");
        sb.AppendLine($"  named by: {by.DeclaringClass.FullName}::{by.Name}  ->  {by.CppName}");
        sb.AppendLine($"  reach:  {_c.ReachChain(by)}");
        const int more = 8;
        foreach (var (s, b) in missing.Skip(1).Take(more))
            sb.AppendLine($"  also:   {s}  named by {b.DeclaringClass.FullName}::{b.Name}");
        if (missing.Count > more + 1)
            sb.AppendLine($"  ... and {missing.Count - more - 1} more");
        throw new InvalidOperationException(sb.ToString());
    }

    /// <summary>The [HotPath(NoAlloc)] verifier: each NoAlloc method's direct-call closure
    /// must allocate nothing, dispatch nothing dynamically, and be verifiable.
    /// Runs right after
    /// <see cref="AssertCalledBodiesEmitted"/>, so every symbol a body names is known to be
    /// defined — every edge target therefore has recorded body facts. It consumes only what
    /// emission recorded (HotCallEdges + HotBodyFacts); it re-resolves nothing and reads no
    /// signature. A hit fails the transpile with a NotSupportedException the driver renders
    /// as a single <c>error:</c> line (exit 2), naming the method, the offending construct
    /// and the reach chain that carried it in.</summary>
    private void AssertNoAllocClosures(List<MethodInfo> compiledMethods)
    {
        if (_c.NoAllocMethods.Count == 0)
            return;
        // Recording must cover emission from its first body, including callees compiled
        // before a late NoAlloc root. Compiling one with recording off breaks that invariant, so
        // crash raw (InvalidOperationException) per the exception contract, never a silent
        // pass. Off during planning / --measure is not this case: this runs only after the
        // real emission pass, whose armed dictionaries are non-null here.
        if (_c.HotBodyFacts is not { } facts || _c.HotCallEdges is not { } edges)
        {
            var compiledSet = new HashSet<string>(compiledMethods.Select(m => m.CppName), StringComparer.Ordinal);
            if (_c.NoAllocMethods.Any(r => compiledSet.Contains(r.CppName)))
                throw new InvalidOperationException(
                    "[HotPath(NoAlloc)] recording was never armed although a NoAlloc method was "
                    + "compiled — closure recorders must arm before the first emitted body.");
            return;
        }

        var violations = new List<(MethodInfo Root, MethodInfo Offender, string Kind, string? Token, List<MethodInfo> Chain)>();
        var seen = new HashSet<(string, string)>();
        foreach (var root in _c.NoAllocMethods)
        {
            if (!facts.ContainsKey(root.CppName))
                continue; // never emitted — unreachable code verifies nothing
            // BFS over body symbols; the predecessor map reconstructs the chain root→offender.
            var visited = new HashSet<string>(StringComparer.Ordinal) { root.CppName };
            var pred = new Dictionary<string, string>(StringComparer.Ordinal);
            var queue = new Queue<string>();
            queue.Enqueue(root.CppName);
            while (queue.Count > 0)
            {
                string sym = queue.Dequeue();
                if (!facts.TryGetValue(sym, out var f))
                    // Every named symbol is defined (AssertCalledBodiesEmitted just passed) and
                    // every defined body routed through EmitBody → RecordHotBodyFacts, so a
                    // missing entry means the recording missed a routed body: a bug, not a skip.
                    throw new InvalidOperationException(
                        $"[HotPath(NoAlloc)] closure of {root.DeclaringClass.FullName}::{root.Name} "
                        + $"reached body symbol '{sym}' with no recorded facts, though the named-symbol "
                        + "backstop passed — RecordHotBodyFacts missed a routed body.");
                // User C++ can call preamble helpers or expand macros. Neither the
                // token scan nor the managed call edges prove those effects.
                bool opaque = f.Method.InlineCppBody is not null;
                if ((opaque || f.Allocates || f.Dispatches) && seen.Add((root.CppName, sym)))
                {
                    string kind = opaque ? "cannot verify [InlineCpp] body"
                        : f.Allocates ? "allocates" : "dispatches dynamically";
                    string? token = opaque ? null : f.Allocates ? f.AllocToken : f.DispatchToken;
                    violations.Add((root, f.Method, kind, token, ChainTo(pred, facts, root, sym)));
                }
                if (edges.TryGetValue(sym, out var callees))
                    foreach (var callee in callees)
                        if (visited.Add(callee.CppName))
                        {
                            pred[callee.CppName] = sym;
                            queue.Enqueue(callee.CppName);
                        }
            }
        }
        if (violations.Count == 0)
            return;

        var byRoot = violations
            .OrderBy(v => v.Root.CppName, StringComparer.Ordinal)
            .ThenBy(v => v.Offender.CppName, StringComparer.Ordinal)
            .GroupBy(v => v.Root.CppName, StringComparer.Ordinal)
            .ToList();
        var ordered = byRoot.Select(group => group.First())
            .Concat(byRoot.SelectMany(group => group.Skip(1)));
        var sb = new StringBuilder();
        const int more = 8;
        foreach (var v in ordered.Take(more))
        {
            sb.Append($"[HotPath(NoAlloc)] closure of {v.Root.DeclaringClass.FullName}::{v.Root.Name} "
                      + $"{v.Kind}: {v.Offender.DeclaringClass.FullName}::{v.Offender.Name}");
            if (v.Token is not null)
                sb.Append($" emits {v.Token}");
            sb.AppendLine();
            sb.AppendLine($"  call chain: {string.Join(" -> ", v.Chain.Select(m => m.DeclaringClass.FullName + "." + m.Name))}");
        }
        if (violations.Count > more)
            sb.AppendLine($"  ... and {violations.Count - more} more");
        sb.AppendLine("Remove the offending construct from the closure, or drop NoAlloc from the [HotPath] attribute.");
        throw new NotSupportedException(sb.ToString());
    }

    /// <summary>Walk the BFS predecessor map from an offending symbol back to the root and
    /// return the chain root→offender as representative methods.</summary>
    private static List<MethodInfo> ChainTo(Dictionary<string, string> pred,
        Dictionary<string, HotBodyFacts> facts, MethodInfo root, string offenderSym)
    {
        var syms = new List<string>();
        for (string cur = offenderSym; ; )
        {
            syms.Add(cur);
            if (!pred.TryGetValue(cur, out var p))
                break; // reached the root (it has no predecessor)
            cur = p;
        }
        syms.Reverse();
        var chain = new List<MethodInfo>(syms.Count);
        foreach (var s in syms)
            chain.Add(s == root.CppName ? root : facts[s].Method);
        return chain;
    }

    /// <summary>The body of a member only a reflection or retention binding names when
    /// its call lowering cannot be replayed (<see cref="Compilation.MayTrapCallableBody"/>):
    /// invoking it throws, as an unsupported platform member.</summary>
    private string UnreplayableCallableBody(MethodInfo m)
    {
        _c.NoteTrappedCallable(m);
        string msg = $"{m.DeclaringClass.FullName}.{m.Name}: its call lowering has no function body"
            .Replace("\\", "\\\\").Replace("\"", "\\\"");
        return $"// {m.DeclaringClass.FullName}::{m.Name} (call lowering not replayable; throws on invoke)\n"
            + $"{MethodCompiler.Signature(m)}\n{{\n    dn2cpp_throw_platform_not_supported(\"{msg}\");\n}}\n";
    }

    /// <summary>The body a grouped method bound to a hidden-parameter shared
    /// implementation emits under its own symbol: forward every argument plus
    /// this instantiation's rgctx table. Keeps a per-instantiation function
    /// with the original signature at every indirection boundary.</summary>
    private static string RgctxForwarderBody(MethodInfo m, MethodInfo impl)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"// {MethodCompiler.SingleLineComment(m.DeclaringClass.FullName)}::{MethodCompiler.SingleLineComment(m.Name)} -> shared body + this instantiation's rgctx table");
        sb.AppendLine(MethodCompiler.Signature(m));
        sb.AppendLine("{");

        // The shared implementation spells erased parameter/return types
        // (CnRef -> Dn2CppObject*), the forwarder keeps this instantiation's real
        // signature — every position whose spelling differs converts through the SAME
        // funnel the direct-call binder uses (MethodCompiler.ErasedBoundaryCast → Cast), so
        // a headerless position (the NFI types) wraps into the erased slot
        // and unwraps out of it instead of riding a plain C cast, and the verdict is never
        // maintained in a second place. Every other differing spelling keeps its C cast.
        // A statement attribute would override an already forced-inline body.
        bool noInline = MethodCompiler.InliningOf(impl) != MethodInlining.ForceInline;
        var args = new List<string>();
        int i = 0;
        if (!m.IsStatic)
        {
            // Both receivers name the group's shared struct layout
            // (CppStructName redirects to the owner), so no cast is needed.
            args.Add($"a{i++}");
        }
        for (int p = 0; p < m.Signature.ParameterTypes.Length; p++, i++)
        {
            var realT = m.Signature.ParameterTypes[p];
            string real = CppTypes.Of(realT);
            string erased = CppTypes.Of(impl.Signature.ParameterTypes[p]);
            string arg = $"a{i}";
            if (real != erased)
            {
                arg = MethodCompiler.ErasedBoundaryCast(arg, real, realT, erased);
                // Headerless conversions can call the runtime; the attribute
                // must cover only the shared implementation call.
                if (noInline && (MethodCompiler.IsNfiCppType(real) || MethodCompiler.IsNfiCppType(erased)))
                {
                    string adapted = $"adapted{i}";
                    sb.AppendLine($"    auto {adapted} = {arg};");
                    arg = adapted;
                }
            }
            args.Add(arg);
        }
        // A generic-method instantiation appends its own per-method table (its
        // method arguments are not derivable from the class); a class-grouped
        // method appends its class's table.
        args.Add("rgctx_" + (m.NameSuffix != "" ? m.CppName : m.DeclaringClass.CppName));
        const string noInlineCall = "DN2CPP_NOINLINE_CALL ";
        string attribute = noInline ? noInlineCall : "";
        string call = $"{impl.CppName}({string.Join(", ", args)})";
        if (!m.Signature.ReturnType.IsVoid)
        {
            string realRet = CppTypes.Of(m.Signature.ReturnType);
            string erasedRet = CppTypes.Of(impl.Signature.ReturnType);
            if (realRet != erasedRet)
            {
                if (noInline && (MethodCompiler.IsNfiCppType(realRet) || MethodCompiler.IsNfiCppType(erasedRet)))
                {
                    // Attribute the assignment, not a declaration or the conversion call.
                    sb.AppendLine($"    {erasedRet} result;");
                    sb.AppendLine($"    {noInlineCall}result = {call};");
                    attribute = "";
                    call = "result";
                }
                call = MethodCompiler.ErasedBoundaryCast(call, erasedRet, m.Signature.ReturnType, realRet);
            }
        }
        sb.AppendLine(m.Signature.ReturnType.IsVoid ? $"    {attribute}{call};" : $"    {attribute}return {call};");
        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>Per-module assembly-reference depth, used to order static constructors so a
    /// module's cctors run after the cctors of every assembly it references (the direction a
    /// static dependency points). A module with no loaded references (CoreLib) is depth 0; a
    /// referencing module is one deeper than its deepest loaded reference; the entry assembly
    /// is deepest. Reference cycles (rare across assemblies) are broken by treating a back-edge
    /// as depth 0.</summary>
    private Dictionary<Module, int> ModuleInitDepths()
    {
        var byName = new Dictionary<string, Module>();
        foreach (var m in _c.Modules)
            byName[m.AssemblyName] = m;
        var depth = new Dictionary<Module, int>();
        int Depth(Module m, HashSet<Module> path)
        {
            if (depth.TryGetValue(m, out var cached))
                return cached;
            if (!path.Add(m))
                return 0; // break a reference cycle
            int max = -1;
            foreach (var arh in m.Reader.AssemblyReferences)
            {
                string name = m.Reader.GetString(m.Reader.GetAssemblyReference(arh).Name);
                if (byName.TryGetValue(name, out var dep) && dep != m)
                    max = System.Math.Max(max, Depth(dep, path));
            }
            path.Remove(m);
            return depth[m] = max + 1;
        }
        foreach (var m in _c.Modules)
            Depth(m, new HashSet<Module>());
        return depth;
    }

    /// <summary>Whether a decoded IL instruction is translated without consulting
    /// or mutating <see cref="Compilation"/>. This is deliberately a whitelist:
    /// a new opcode stays on the established sequential path until it is proved
    /// pure here.</summary>
    private static bool IsParallelPureOpcode(ILOpCode op) => op switch
    {
        ILOpCode.Nop
            or ILOpCode.Ldc_i4_m1 or ILOpCode.Ldc_i4_0 or ILOpCode.Ldc_i4_1
            or ILOpCode.Ldc_i4_2 or ILOpCode.Ldc_i4_3 or ILOpCode.Ldc_i4_4
            or ILOpCode.Ldc_i4_5 or ILOpCode.Ldc_i4_6 or ILOpCode.Ldc_i4_7
            or ILOpCode.Ldc_i4_8 or ILOpCode.Ldc_i4_s or ILOpCode.Ldc_i4
            or ILOpCode.Ldc_i8 or ILOpCode.Ldc_r4 or ILOpCode.Ldc_r8
            or ILOpCode.Ldnull
            or ILOpCode.Ldarg_0 or ILOpCode.Ldarg_1 or ILOpCode.Ldarg_2
            or ILOpCode.Ldarg_3 or ILOpCode.Ldarg_s or ILOpCode.Ldarg
            or ILOpCode.Starg_s or ILOpCode.Starg
            or ILOpCode.Ldloc_0 or ILOpCode.Ldloc_1 or ILOpCode.Ldloc_2
            or ILOpCode.Ldloc_3 or ILOpCode.Ldloc_s or ILOpCode.Ldloc
            or ILOpCode.Stloc_0 or ILOpCode.Stloc_1 or ILOpCode.Stloc_2
            or ILOpCode.Stloc_3 or ILOpCode.Stloc_s or ILOpCode.Stloc
            or ILOpCode.Dup or ILOpCode.Pop
            or ILOpCode.Add or ILOpCode.Sub or ILOpCode.Mul
            or ILOpCode.Div or ILOpCode.Div_un or ILOpCode.Rem or ILOpCode.Rem_un
            or ILOpCode.And or ILOpCode.Or or ILOpCode.Xor
            or ILOpCode.Shl or ILOpCode.Shr or ILOpCode.Shr_un
            or ILOpCode.Neg or ILOpCode.Not
            or ILOpCode.Ceq or ILOpCode.Cgt or ILOpCode.Cgt_un
            or ILOpCode.Clt or ILOpCode.Clt_un
            or ILOpCode.Conv_i1 or ILOpCode.Conv_u1
            or ILOpCode.Conv_i2 or ILOpCode.Conv_u2
            or ILOpCode.Conv_i4 or ILOpCode.Conv_u4
            or ILOpCode.Conv_i8 or ILOpCode.Conv_u8
            or ILOpCode.Conv_r4 or ILOpCode.Conv_r8
            or ILOpCode.Conv_i or ILOpCode.Conv_u or ILOpCode.Conv_r_un
            or ILOpCode.Add_ovf or ILOpCode.Add_ovf_un
            or ILOpCode.Sub_ovf or ILOpCode.Sub_ovf_un
            or ILOpCode.Mul_ovf or ILOpCode.Mul_ovf_un
            or ILOpCode.Conv_ovf_i1 or ILOpCode.Conv_ovf_i1_un
            or ILOpCode.Conv_ovf_u1 or ILOpCode.Conv_ovf_u1_un
            or ILOpCode.Conv_ovf_i2 or ILOpCode.Conv_ovf_i2_un
            or ILOpCode.Conv_ovf_u2 or ILOpCode.Conv_ovf_u2_un
            or ILOpCode.Conv_ovf_i4 or ILOpCode.Conv_ovf_i4_un
            or ILOpCode.Conv_ovf_u4 or ILOpCode.Conv_ovf_u4_un
            or ILOpCode.Conv_ovf_i8 or ILOpCode.Conv_ovf_i8_un
            or ILOpCode.Conv_ovf_u8 or ILOpCode.Conv_ovf_u8_un
            or ILOpCode.Conv_ovf_i or ILOpCode.Conv_ovf_i_un
            or ILOpCode.Conv_ovf_u or ILOpCode.Conv_ovf_u_un
            or ILOpCode.Ckfinite
            or ILOpCode.Br or ILOpCode.Br_s
            or ILOpCode.Brtrue or ILOpCode.Brtrue_s
            or ILOpCode.Brfalse or ILOpCode.Brfalse_s
            or ILOpCode.Beq or ILOpCode.Beq_s
            or ILOpCode.Bne_un or ILOpCode.Bne_un_s
            or ILOpCode.Bge or ILOpCode.Bge_s
            or ILOpCode.Bgt or ILOpCode.Bgt_s
            or ILOpCode.Ble or ILOpCode.Ble_s
            or ILOpCode.Blt or ILOpCode.Blt_s
            or ILOpCode.Bge_un or ILOpCode.Bge_un_s
            or ILOpCode.Bgt_un or ILOpCode.Bgt_un_s
            or ILOpCode.Ble_un or ILOpCode.Ble_un_s
            or ILOpCode.Blt_un or ILOpCode.Blt_un_s
            or ILOpCode.Switch or ILOpCode.Ret => true,
        _ => false,
    };

    private static bool IsParallelScalarPrimitive(TypeDesc type) =>
        type is
        {
            Kind: TypeKind.Primitive,
            IsCanonPlaceholder: false,
            Primitive: PrimitiveTypeCode.Boolean or PrimitiveTypeCode.Char
                or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte
                or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16
                or PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32
                or PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64
                or PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr
                or PrimitiveTypeCode.Single or PrimitiveTypeCode.Double,
        };

    /// <summary>Reads a LOCAL_SIG without invoking the signature provider. A
    /// worker may decode direct scalar primitives safely: BuildArgsAndLocals'
    /// reference/layout notes and CanonAny taint are all no-ops for these kinds.
    /// Every prefix, token and composite type code stays sequential.</summary>
    private static bool HasOnlyParallelScalarPrimitiveLocals(
        Module module, StandaloneSignatureHandle handle)
    {
        if (handle.IsNil)
            return true;
        var signature = module.Reader.GetStandaloneSignature(handle);
        var blob = module.Reader.GetBlobReader(signature.Signature);
        if (blob.RemainingBytes == 0 || blob.ReadByte() != 0x07) // LOCAL_SIG
            return false;
        int count = blob.ReadCompressedInteger();
        if (count < 0)
            return false;
        for (int i = 0; i < count; i++)
        {
            if (blob.RemainingBytes == 0)
                return false;
            // ECMA-335 ELEMENT_TYPE_* direct primitive codes. Void and every
            // prefix/composite/token-bearing code are intentionally absent.
            if (blob.ReadByte() is not (0x02 or 0x03 or 0x04 or 0x05
                    or 0x06 or 0x07 or 0x08 or 0x09 or 0x0a or 0x0b
                    or 0x0c or 0x0d or 0x18 or 0x19))
                return false;
        }
        return blob.RemainingBytes == 0;
    }

    private bool HasParallelPureShape(MethodInfo m)
    {
        _parallelBodyPureShape ??= new Dictionary<MethodInfo, bool>();
        if (_parallelBodyPureShape.TryGetValue(m, out bool cached))
            return cached;
        bool pure = false;
        try
        {
            var signature = m.Signature;
            if (!signature.ReturnType.IsVoid
                && !IsParallelScalarPrimitive(signature.ReturnType))
                return _parallelBodyPureShape[m] = false;
            foreach (var parameter in signature.ParameterTypes)
                if (!IsParallelScalarPrimitive(parameter))
                    return _parallelBodyPureShape[m] = false;
            var body = m.Module.PE.GetMethodBody(m.Rva);
            if (body.ExceptionRegions.Length != 0
                || !HasOnlyParallelScalarPrimitiveLocals(m.Module, body.LocalSignature))
                return _parallelBodyPureShape[m] = false;
            var insns = ILDecoder.Decode(body.GetILBytes()!.ToImmutableArrayCompat());
            foreach (var insn in insns)
                if (!IsParallelPureOpcode(insn.OpCode))
                    return _parallelBodyPureShape[m] = false;
            // Materialize every lazy rendering the worker reads.
            _ = MethodCompiler.Signature(m);
            pure = true;
        }
        catch (Exception ex) when (!Compilation.IsMustEscape(ex))
        {
            // The ordinary compile reproduces the input failure at its established
            // position; structural classification never owns a diagnostic.
        }
        _parallelBodyPureShape[m] = pure;
        return pure;
    }

    /// <summary>Conservative proof that compiling one static scalar IL body is a
    /// read-only operation on the completed model. Reference-bearing signatures,
    /// non-scalar locals, token-bearing instructions, exception regions, special
    /// replacement bodies and lazily unprepared caches stay sequential. So does a body
    /// that guards its type's initializer at entry, since the guard records the
    /// initializer's wrapper in shared state; a worker that reaches such a write throws
    /// (<see cref="MethodCompiler.ParallelWorker"/>).</summary>
    private bool CanCompileBodyInParallel(ClassInfo cls, MethodInfo m)
    {
        // MemoryGuard's sampled tick and first over-budget exception are ordered
        // observables. Preserve its exact method boundary by staying sequential
        // when the operator enables the heap ceiling.
        if (_c.BodyCompileJobs <= 1 || MemoryGuard.LimitBytes > 0
            || m.Rva == 0 || m.IsSynthetic || m.SharedImpl is not null
            || !m.IsStatic || !m.SignatureReady
            || m.IsSynchronized || m.IsUnmanagedCallersOnly || m.IsHotPath
            || HasReplacedBody(cls, m) || _c.BodyEntryInitializer(m) is not null)
            return false;
        return HasParallelPureShape(m);
    }

    /// <summary>Whether the body compile loop emits a body other than m's own IL: the
    /// replacing mouths it tries before the plain IL compile.</summary>
    private bool HasReplacedBody(ClassInfo cls, MethodInfo m) =>
        m.Rva == 0 || m.IsSynthetic
        || CoreIntrinsics.BrHttpShim.Matches(cls.FullName, m.Name)
        || _c.RuntimeEmitBodyOf(m) is not null
        || CoreIntrinsics.BrEnumStaticFormat.Matches(m)
        || CoreIntrinsics.BrEnumInstanceFormat.Matches(m)
        || CoreIntrinsics.BrEnumElementType.Matches(m)
        || CoreIntrinsics.BrEnumScalarGetName.Matches(m)
        || CoreIntrinsics.BrEnumUnderlyingType.Matches(m)
        || CoreIntrinsics.BrLifetimeDispose.Matches(cls.FullName, m.Name)
        || CoreIntrinsics.BrDelegateCallable.Matches(m)
        || CoreIntrinsics.BrDelegateClone.Matches(cls.FullName, m.Name)
        || CoreIntrinsics.IsCommonBodyReplacement(m)
        || CoreIntrinsics.BrInlineCpp.Matches(m)
        || _c.PInvokeFtnTargets.Contains(m) || _c.IntrinsicFtnTargets.Contains(m)
        || _c.InterceptFtnTargets.Contains(m) || CoreIntrinsics.MdComparerCompare.Matches(m)
        || _c.IsUnorderableComparerCompareBody(m)
        || CoreIntrinsics.IsIntrinsicType(cls.FullName) && !_c.CompilesOwnIl(m);

    private ParallelBodyResult CompileParallelBody(
        MethodInfo m, LiteralPool literals, bool planning)
    {
        var result = new ParallelBodyResult();
        try
        {
            var mc = new MethodCompiler(_c, m, literals, _backend) { ParallelWorker = true };
            if (_c.SharedGenericsEnabled && Compilation.IsCanonicalMethod(m))
            {
                mc.SharedTrial = true;
                if (planning)
                    mc.SharedDirectCallees = new List<(MethodInfo, bool, int)>();
            }
            string body = mc.Compile();
            if (!planning)
                result.Body = body;
            result.SharedDirectCallees = mc.SharedDirectCallees;
        }
        catch (Exception ex)
        {
            result.Error = ex;
        }
        return result;
    }

    private void CommitParallelBody(
        MethodInfo m, ParallelBodyResult result, bool planning,
        Action<MethodInfo, string>? emitBody, List<MethodInfo> compiledMethods,
        List<MeasureGap>? diagnostics)
    {
        bool canonical = _c.SharedGenericsEnabled && Compilation.IsCanonicalMethod(m);
        if (result.Error is { } error)
        {
            if (canonical && planning)
            {
                if (error is SharedBodyTaintException taint)
                {
                    _c.SharedTaint[m] = taint.Kind;
                    return;
                }
                if (error is NotSupportedException unsupported
                    && !Compilation.IsMustEscape(unsupported))
                {
                    _c.SharedTaint[m] = "unsupported";
                    if (EnvKnobs.BoolIsOne(EnvKnobs.SharedDump))
                        Console.WriteLine(
                            $"dn2cpp: shared-generics unsupported {m.CppName}: {unsupported.Message}");
                    return;
                }
                if (diagnostics is null || Compilation.IsMustEscape(error))
                    throw error;
            }
            if (diagnostics is not null && !Compilation.IsMustEscape(error))
            {
                diagnostics.Add(MeasureGap.From("compile", m, error));
                return;
            }
            throw error;
        }

        if (canonical && planning)
        {
            _c.SharedTrialCompiled.Add(m);
            _c.SharedCallEdges[m] = result.SharedDirectCallees!;
            return;
        }
        if (planning && diagnostics is null)
            return;
        if (!planning)
            emitBody?.Invoke(m, result.Body!);
        compiledMethods.Add(m);
    }

    private void ReportParallelBodyStats()
    {
        if (_parallelBodyStatsReported)
            return;
        _parallelBodyStatsReported = true;
        Timing.ParallelBodies(_c.BodyCompileJobsRequested, _c.BodyCompileJobs,
            _parallelBodyPeak, 0, _parallelBodyEligible, _parallelBodySerial);
    }

    // Keep this handler separate from the large body loop: MSVC /O2 can miss
    // the handler when the try/catch lives inside that loop.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void CompileCanonicalTrial(MethodInfo m, MethodCompiler mc)
    {
        try
        {
            mc.Compile();
            _c.SharedTrialCompiled.Add(m);
            _c.SharedCallEdges[m] = mc.SharedDirectCallees!;
        }
        catch (SharedBodyTaintException ex)
        {
            _c.SharedTaint[m] = ex.Kind;
        }
        // Must-escape (Compilation.IsMustEscape): never a taint, never a
        // fallback — the same filter the measure-mode arm below carries.
        // A canonical trial DOES mint instantiations nothing else in the
        // run names (the emitter-invented SZArrayEnumerable<E> wrapper of
        // an array-to-collection boundary, a delegate ctor resolved under
        // the canonical context), so the bound can genuinely trip in here;
        // recorded as a taint it would silently change which bodies get
        // shared and keep feeding the overrun it bounds.
        catch (NotSupportedException ex) when (!Compilation.IsMustEscape(ex))
        {
            // A placeholder-only gap (e.g. an intrinsic keyed on
            // the concrete type): unshareable, users fall back.
            _c.SharedTaint[m] = "unsupported";
            if (EnvKnobs.BoolIsOne(EnvKnobs.SharedDump))
                Console.WriteLine(
                    $"dn2cpp: shared-generics unsupported {m.CppName}: {ex.Message}");
        }
    }

    /// <summary>Compiles every reachable, non-skipped method body to a fixpoint.
    /// Compiling a body can instantiate a generic the discovery scan never saw (a
    /// local/cast type), appending to <see cref="Compilation.Classes"/> and queuing it
    /// for completion — so collect a not-yet-compiled snapshot, compile it (mutations
    /// land in _c.Classes, not the list we iterate), drain the new specializations,
    /// and repeat until no new body appears.
    /// <para>When <paramref name="diagnostics"/> is non-null (self-hosting
    /// feasibility harness, see <see cref="MeasureGaps"/>), a body that throws
    /// <em>any</em> exception is recorded (by exception type) and skipped instead of
    /// aborting the whole run, so a single pass enumerates every gap — including an
    /// unexpected throw (InvalidCast, ArgumentException, …) that would otherwise stop
    /// the measurement before later gaps are seen. In the normal (diagnostics == null)
    /// path any compile error propagates.</para>
    /// <para><paramref name="emitBody"/> takes each body the instant it is compiled, and a
    /// null one discards it: compiling also allocates rgctx slots, discovers instantiations,
    /// interns literals and records shareability taint, and those side effects are the whole
    /// point of the passes that keep no text (the shared-generics planning pass, both of
    /// <see cref="MeasureGaps"/>'s). So every call site below computes the body into a local
    /// FIRST and only then offers it to the sink — an <c>emitBody?.Invoke(m, Compile())</c>
    /// would skip the compile outright when the sink is null, because C# does not evaluate
    /// the argument of a null-conditional call.</para></summary>
    private void CompileReachableBodies(
        LiteralPool literals,
        Action<MethodInfo, string>? emitBody, List<MethodInfo> compiledMethods,
        List<MeasureGap>? diagnostics)
    {
        // Which pass this is is not an argument — it is the compilation's phase,
        // captured once here: the caller advances the phase at the pass
        // boundary, so a call site cannot claim to be the planning pass while the
        // verdicts are already final (or vice versa), which is exactly the lie a
        // caller-passed boolean would make possible.
        bool planning = _c.Phase == EmitPhase.Planning;
        var compiled = new HashSet<MethodInfo>(compiledMethods);
        // Per-pass, not per-emitter: this method runs twice (planning, then emission) and
        // the emission pass has to define the same bodies the planning pass discarded.
        var mintedSymbols = new HashSet<string>(StringComparer.Ordinal);
        // The candidate queue and its cursor into the reachable set's admission log. Every
        // body this loop compiles is reachable, so the log IS the source of candidates:
        // draining it per round replaces a walk over every class's every method, whose cost
        // was the whole model rather than the round's delta. Per-pass like `compiled` — the
        // emission pass has to re-see what the planning pass already saw.
        int reachCursor = 0;
        var pending = new List<MethodInfo>();
        var pendingSet = new HashSet<MethodInfo>();
        // The filters a candidate may be dropped on, because their answer cannot turn back:
        // an eviction from Reachable is either immediately re-admitted or happens between
        // the two passes (FinalizeSharedGenerics), and either way the re-admission appends a
        // fresh log entry that brings the method back through the queue; SharedImpl is
        // assigned between the passes too; and the backend's skip is a pure function of the
        // pair. Shared with the hot-update collector below so the two cannot drift.
        bool Wanted(ClassInfo cls, MethodInfo m)
            => _c.Reachable.Contains(m)                 // tree-shaken: unreachable from the roots
               // bound to a shared canonical body — nothing of its own to emit
               && (m.SharedImpl is not { } si || (!planning && si.RgctxParam));
        while (true)
        {
            // Rgctx table fill: resolve every new (slot, group member) pair —
            // noting/reaching the referenced runtime entities — before the map
            // expansion below, so entities a table entry pulls in are wired
            // this same round. Runs in both passes: the planning fill drives
            // the discovery fixpoint the emission pass replays.
            bool rgctxFilled = _c.SharedGenericsEnabled && _c.FillRgctxTables();
            if (rgctxFilled && !planning)
                _c.DrainReachability();
            // Covariant array→IEnumerable expansion: wire a per-element map for
            // every noted array whose element is assignable to a requested IEnumerable<E>,
            // reaching the wrapper support so the next batch compiles it. Runs each round
            // because the noted-array / cast-target sets keep growing as bodies compile.
            _c.ExpandArrayEnumerableMaps();
            _c.PrepareArrayDelegateMetadata();
            _c.PrepareRuntimeReflectionDelegateMetadata();
            _c.PrepareRuntimeDelegateInterfaceMetadata();
            _c.PrepareRuntimeInterfaces();
            // Reflection support for the delegates the bodies just compiled allocate or
            // bind.
            _c.ReachReflectionRuntimeSupport();
            // A finite template selection can gain a static instantiation.
            _c.ApplyPendingReflectionSelections();
            if (_c.ApplyPendingMemberContracts())
                _c.DrainReachability();
            _c.NoteAttributeArrayHandle();
            // A generic virtual override's row needs the row of the method that
            // introduces its chain.
            _c.InstantiateGvmChainRoots();
            // A hot-update patch can callvirt the generic virtual rows those bodies reached.
            _c.ReachPatchCallableGvms();
            // Reflection can enter the generic virtual rows those bodies reached.
            _c.ReachLateBoundGvmRows();
            // Array.Initialize's run-time lowering names each element constructor through
            // its row; reach the ones the classes just minted declare.
            _c.ReachRuntimeArrayInitializeCtors();
            if (_c.ReachImplicitRuntimeBoxes())
                _c.DrainReachability();
            if (_c.ReachBoxedValueEquality())
                _c.DrainReachability();
            if (_c.ReachNonGenericArrayElementEquality())
                _c.DrainReachability();
            // Shared-generics planning: instantiations discovered by the bodies
            // just compiled are linked to canonical owners and their grouped
            // methods' owner counterparts reached, so the next batch trial-
            // compiles the new shared-body candidates too.
            if (planning)
                _c.SyncSharedGenerics();
            var batch = new List<(ClassInfo Cls, MethodInfo M)>();
            // Everything admitted to the reachable set since the last round is a candidate.
            // A minted structural body is deliberately absent from its class's Methods — the
            // walk this replaces could not see it either — and the mint list below owns it.
            var order = _c.Reachable.Order;
            while (reachCursor < order.Count)
            {
                var m = order[reachCursor++];
                if (!m.IsSynthetic && pendingSet.Add(m))
                    pending.Add(m);
            }
            int keep = 0;
            for (int i = 0; i < pending.Count; i++)
            {
                var m = pending[i];
                var cls = m.DeclaringClass;
                // Two tests can still change their answer, so failing either keeps the
                // candidate for a later round rather than dropping it. A specialization
                // whose members were never decoded cannot own a reachable method (reaching
                // one means having resolved it, and resolving it is what decodes them), and
                // a bodyless method has nothing to compile — except an address-taken
                // P/Invoke, cut intercept, or intrinsic-type member, whose body is synthesized
                // below, and whose noting ldftn/ldvirtftn may not have run yet.
                if (!cls.MembersReady || (m.Rva == 0 && !_c.PInvokeFtnTargets.Contains(m)
                        && !_c.IntrinsicFtnTargets.Contains(m)
                        && !_c.InterceptFtnTargets.Contains(m)))
                {
                    pending[keep++] = m;
                    continue;
                }
                pendingSet.Remove(m);
                if (!Wanted(cls, m) || _c.BackendCallableTargets.Contains(m) || _backend.ShouldSkipMethodBody(cls, m)
                    || compiled.Contains(m))
                    continue;
                batch.Add((cls, m));
            }
            pending.RemoveRange(keep, pending.Count - keep);
            // Hot-update base: a skipped engine-shim method still needs a real,
            // invoker-compatible function — the interpreter binds a patch's method imports
            // through reflection metadata, which a body-less method leaves null. Collected
            // by a walk over Classes rather than off the queue above because this is the one
            // arm whose emission order is discovery order: the batch is sorted before it
            // compiles, these are not. A normal build never enters the walk.
            var synthetic = _c.BackendCallableTargets.Where(m => !compiled.Contains(m))
                .OrderBy(m => m.CppName, StringComparer.Ordinal).ToList();
            if (_hotUpdateBase)
            {
                foreach (var cls in _c.Classes)
                {
                    if (!cls.MembersReady)
                        continue;
                    foreach (var m in cls.Methods)
                        if ((m.Rva != 0 || _c.PInvokeFtnTargets.Contains(m))
                            && Wanted(cls, m) && _backend.ShouldSkipMethodBody(cls, m)
                            && _backend.WantsSyntheticBody(cls, m))
                            synthetic.Add(m);
                }
            }
            // Synthesize the collected bodies from the call intrinsic's own lowering
            // (identical marshalling to an AOT call site); a shape it cannot lower stays
            // bodyless, the pre-existing missing-AOT boundary. This runs after the walk
            // rather than inside it because compiling a body resolves its tokens, and
            // resolving a token can instantiate a generic — which appends to _c.Classes,
            // the list the walk is reading. A collector collects; it does not compile.
            // (Ordering invariant: every synthetic body precedes every batch body,
            // so the literal pool and the cctor order numbering stay deterministic.)
            foreach (var m in synthetic)
            {
                if (compiled.Add(m))
                {
                    var wrapper = new MethodCompiler(_c, m, literals, _backend).CompileIntrinsicCallWrapper();
                    if (wrapper is null && _c.BackendCallableTargets.Contains(m))
                        wrapper = _c.MayTrapCallableBody(m) ? UnreplayableCallableBody(m)
                            : throw new NotSupportedException($"Taking the address of {m.DeclaringClass.FullName}::{m.Name}: the backend cannot replay its call lowering");
                    if (wrapper is null)
                        continue;
                    emitBody?.Invoke(m, wrapper);
                    compiledMethods.Add(m);
                    _syntheticBodies.Add(m);
                }
            }
            // The minted structural equality/hash bodies of value types that override
            // neither (Compilation.SynthesizedValueBodies). They cannot ride the walk
            // above: a minted body is deliberately absent from its class's Methods — that
            // absence is what keeps it out of the vtable, the reflection member table and
            // the ABI contract — so the only place it can be seen is the mint list.
            // Reachable owns this registry across both passes, so there is no separate
            // registry to reset when planning discovers further boxes.
            var minted = _c.SynthesizedValueBodies
                .Where(m => _c.Reachable.Contains(m) && !compiled.Contains(m)
                    && !_backend.ShouldSkipMethodBody(m.DeclaringClass, m))
                .ToList();
            minted.Sort(MethodInfo.CompareByOrder);
            foreach (var m in minted)
            {
                compiled.Add(m);
                // Shared-source internal generics linked into several assemblies can model
                // the same synthesized body more than once. One definition serves twins
                // whose complete method identity produces the same symbol.
                if (!mintedSymbols.Add(m.CppName))
                    continue;
                try
                {
                    if (emitBody is not null || diagnostics is not null)
                    {
                        string body = new MethodCompiler(_c, m, literals, _backend).CompileSynthesizedValueBody();
                        emitBody?.Invoke(m, body);
                    }
                    compiledMethods.Add(m);
                }
                catch (Exception ex) when (diagnostics is not null && !Compilation.IsMustEscape(ex))
                {
                    diagnostics.Add(MeasureGap.From("compile", m, ex));
                }
            }
            if (batch.Count == 0 && minted.Count == 0 && !rgctxFilled)
            {
                // Layout can reveal runtime-created delegate receivers. Close their
                // dispatch before freezing body symbols. The elements it adds to a
                // runtime-created array reach shared bodies, whose rgctx tables only
                // planning can group.
                if (_c.NeedsRuntimeArrayLayoutClosure || !planning
                    && (diagnostics is not null || !_c.SharedGenericsEnabled || _c.HasDelegateCloneBindings))
                {
                    // Measure must inventory bodies selected by late metadata too.
                    // Preserve the attempted-body set while draining those new edges.
                    try
                    {
                        ComputeEmitted(bodiesPlanned: planning);
                    }
                    catch (Exception ex) when (diagnostics is not null && !Compilation.IsMustEscape(ex))
                    {
                        diagnostics.Add(MeasureGap.From("layout", null, ex));
                        break;
                    }
                    bool dispatchGrew = false;
                    if (diagnostics is null)
                    {
                        dispatchGrew = _c.ReachRuntimeDelegateCloneReceivers();
                    }
                    dispatchGrew |= _c.ReachRuntimeArrayInitializeCtors();
                    dispatchGrew |= _c.ReachImplicitRuntimeBoxes();
                    dispatchGrew |= _c.ReachNonGenericArrayElementEquality();
                    if (dispatchGrew)
                    {
                        _c.DrainReachability();
                        continue;
                    }
                }
                // Forwarding slots wait for quiescence: only the complete call
                // graph says which callees take a context. New slots mean
                // another round, whose fill resolves them.
                if (planning && _c.RegisterRgctxForwardingSlots())
                    continue;
                break;
            }
            // Compile in a content-derived order: three numberings are handed out by first
            // use during body compilation and baked into the emitted text (the literal
            // pool's string indices / blob_N, the rgctx registry's slot indices, and — through
            // compiledMethods — the order cctors run in within a module depth), and all
            // three would otherwise read discovery order. Round boundaries are already
            // order-independent (both sets are least fixpoints of monotone operators), so
            // sorting inside the round makes the whole sequence a function of the input.
            batch.Sort(static (x, y) => MethodInfo.CompareByOrder(x.M, y.M));
            BodyWorkerPool? workers = null;
            try
            {
                // Amortize the publish/join barrier across several tiny scalar
                // bodies per worker while keeping retained text O(jobs).
                int windowSize = batch.Count;
                if (_c.BodyCompileJobs > 1
                    && _c.BodyCompileJobs <= int.MaxValue / ParallelBodiesPerWorker)
                    windowSize = System.Math.Min(batch.Count,
                        _c.BodyCompileJobs * ParallelBodiesPerWorker);
                for (int windowStart = 0; windowStart < batch.Count;)
                {
                    int remaining = batch.Count - windowStart;
                    int windowEnd = windowStart + System.Math.Min(windowSize, remaining);
                    ParallelBodyResult?[]? parallel = null;
                    List<int>? eligible = null;
                    if (_c.BodyCompileJobs > 1)
                    {
                        eligible = new List<int>();
                        parallel = new ParallelBodyResult?[windowEnd - windowStart];
                        for (int bi = windowStart; bi < windowEnd; bi++)
                        {
                            var candidate = batch[bi];
                            if (CanCompileBodyInParallel(candidate.Cls, candidate.M))
                                eligible.Add(bi);
                        }
                        _parallelBodyEligible += eligible.Count;
                        _parallelBodySerial += windowEnd - windowStart - eligible.Count;
                        if (eligible.Count < 2)
                        {
                            // One body cannot use more than one core; keep it on the
                            // established path rather than paying a thread handoff.
                            _parallelBodySerial += eligible.Count;
                            _parallelBodyEligible -= eligible.Count;
                            eligible.Clear();
                        }
                        else
                        {
                            // MethodCompiler's constructor reads this property. Some
                            // backends initialize the intrinsics object lazily, so the
                            // coordinator must publish it before constructors race.
                            _ = _backend.CallIntrinsics;
                            int usefulWorkers = BodyCompileWorkerLimit(eligible.Count);
                            // Keep the largest pool this round has actually needed.
                            // Execute publishes the smaller work count under the same lock,
                            // so surplus workers claim no index and only join the barrier;
                            // retaining them avoids stop/start churn across uneven windows.
                            if (workers is null || workers.WorkerCount < usefulWorkers)
                            {
                                workers?.Stop();
                                workers = new BodyWorkerPool(usefulWorkers);
                            }
                            var resultSlots = parallel;
                            var workItems = eligible;
                            int activePeak = workers.Execute(workItems.Count, wi =>
                            {
                                int bi = workItems[wi];
                                resultSlots[bi - windowStart] = CompileParallelBody(
                                    batch[bi].M, literals, planning);
                            });
                            _parallelBodyPeak = System.Math.Max(
                                _parallelBodyPeak, activePeak);
                        }
                    }
                    else
                    {
                        _parallelBodySerial += windowEnd - windowStart;
                    }

                    for (int bi = windowStart; bi < windowEnd; bi++)
                    {
                        var (cls, m) = batch[bi];
                        // Covers the planning pass, the emission pass and --measure alike.
                        MemoryGuard.Check("compile-bodies");
                        compiled.Add(m);
                        if (parallel is not null && parallel[bi - windowStart] is { } parallelResult)
                        {
                            CommitParallelBody(m, parallelResult, planning,
                                emitBody, compiledMethods, diagnostics);
                            continue;
                        }
                        try
                        {
                            // A System.Net.Http method whose body dn2cpp replaces (the transport overrides,
                            // the ClientCertificateOptions accessors — the BodyReplace row CoreIntrinsics.
                            // BrHttpShim, whose other asker is Compilation.Reach): emit the synthesized body
                            // (CompileHttpShimBody) in place of the real IL that reachability cut. Like
                            // the minted value-body arm above, normal planning skips this compile;
                            // measure validates it even though its output sink is null.
                            if (CoreIntrinsics.BrHttpShim.Matches(cls.FullName, m.Name))
                            {
                                if (emitBody is not null || diagnostics is not null)
                                {
                                    string body = new MethodCompiler(_c, m, literals, _backend).CompileHttpShimBody();
                                    emitBody?.Invoke(m, body);
                                }
                                compiledMethods.Add(m);
                                continue;
                            }
                            if (_c.RuntimeEmitBodyOf(m) is { } runtimeEmit)
                            {
                                if (emitBody is not null || diagnostics is not null)
                                {
                                    string body = new MethodCompiler(_c, m, literals, _backend).CompileRuntimeEmitBody(runtimeEmit);
                                    emitBody?.Invoke(m, body);
                                }
                                compiledMethods.Add(m);
                                continue;
                            }
                            // System.Enum's instance ToString/GetTypeCode/value-trio/GetValue — the
                            // BodyReplace row CoreIntrinsics.BrEnumInstanceFormat, whose other asker is Compilation.Reach:
                            // emit the synthesized enum-format body in place of the real IL that
                            // reachability cut. Like the HTTP shim above, normal planning skips
                            // compilation but measure validates the synthesized body.
                            if (CoreIntrinsics.BrEnumStaticFormat.Matches(m))
                            {
                                if (emitBody is not null || diagnostics is not null)
                                {
                                    string body = new MethodCompiler(_c, m, literals, _backend).CompileEnumStaticFormatBody();
                                    emitBody?.Invoke(m, body);
                                }
                                compiledMethods.Add(m);
                                continue;
                            }
                            if (CoreIntrinsics.BrEnumInstanceFormat.Matches(m)
                                || CoreIntrinsics.BrEnumElementType.Matches(m)
                                || CoreIntrinsics.BrEnumScalarGetName.Matches(m)
                                || CoreIntrinsics.BrEnumUnderlyingType.Matches(m))
                            {
                                if (emitBody is not null || diagnostics is not null)
                                {
                                    string body = new MethodCompiler(_c, m, literals, _backend).CompileEnumInstanceFormatBody();
                                    emitBody?.Invoke(m, body);
                                }
                                compiledMethods.Add(m);
                                continue;
                            }
                            if (CoreIntrinsics.BrLifetimeDispose.Matches(cls.FullName, m.Name)
                                || CoreIntrinsics.BrDelegateClone.Matches(cls.FullName, m.Name)
                                || CoreIntrinsics.BrDelegateCallable.Matches(m)
                                || CoreIntrinsics.IsCommonBodyReplacement(m))
                            {
                                var wrapper = new MethodCompiler(_c, m, literals, _backend)
                                    .CompileCoreIntrinsicWrapper()
                                    ?? throw new NotSupportedException($"{cls.FullName}.{m.Name}: unsupported retained intrinsic body");
                                emitBody?.Invoke(m, wrapper);
                                compiledMethods.Add(m);
                                continue;
                            }
                            // The BodyReplace row CoreIntrinsics.BrInlineCpp, whose other asker is
                            // Compilation.Reach: the user's C++ body in place of the IL it never scanned.
                            if (CoreIntrinsics.BrInlineCpp.Matches(m))
                            {
                                if (emitBody is not null || diagnostics is not null)
                                {
                                    string body = new MethodCompiler(_c, m, literals, _backend).CompileInlineCppBody();
                                    emitBody?.Invoke(m, body);
                                }
                                compiledMethods.Add(m);
                                continue;
                            }
                            // An address-taken bodyless P/Invoke (ldftn / delegate method group
                            // over a [DllImport] that lowers to a direct native call): synthesize
                            // a forwarder from the same P/Invoke lowering a call site gets.
                            if (_c.PInvokeFtnTargets.Contains(m))
                            {
                                var forwarder = new MethodCompiler(_c, m, literals, _backend)
                                        .CompilePInvokeWrapper()
                                    ?? throw new NotSupportedException(
                                        $"taking the address of {m.DeclaringClass.FullName}::{m.Name} " +
                                        "(delegate method group / function pointer over a [DllImport]): " +
                                        "the import's shape is not marshallable, so no forwarder body " +
                                        "can be synthesized");
                                emitBody?.Invoke(m, forwarder);
                                compiledMethods.Add(m);
                                continue;
                            }
                            // An address-taken method of an intrinsic-mapped type (ldftn /
                            // delegate method group, e.g. Char.IsDigit): no real body is ever
                            // transpiled — synthesize one from the call intrinsic's lowering.
                            if (_c.IntrinsicFtnTargets.Contains(m))
                            {
                                var wrapper = new MethodCompiler(_c, m, literals, _backend)
                                        .CompileCoreIntrinsicWrapper();
                                // A lowering that calls this method's own real body reaches it,
                                // which leaves the set: that body serves the address instead.
                                if (!_c.IntrinsicFtnTargets.Contains(m))
                                {
                                    compiled.Remove(m);
                                    reachCursor = 0;
                                    continue;
                                }
                                if (wrapper is null && _c.RuntimeInterfaceLowerings.ContainsKey(m))
                                {
                                    _c.ReachRuntimeInterfaceBody(m);
                                    compiled.Remove(m);
                                    reachCursor = 0;
                                    continue;
                                }
                                if (wrapper is null && _c.MayTrapCallableBody(m))
                                    wrapper = UnreplayableCallableBody(m);
                                if (wrapper is null)
                                    throw new NotSupportedException(
                                        $"taking the address of {m.DeclaringClass.FullName}::{m.Name} " +
                                        "(delegate method group / function pointer): the method has no " +
                                        "intrinsic lowering to synthesize a function body from");
                                emitBody?.Invoke(m, wrapper);
                                compiledMethods.Add(m);
                                continue;
                            }
                            // System.Collections.Comparer.Compare is body-intercepted — the THIRD mouth
                            // of the row whose call-site mouths are CoreIntrinsics.MdComparerCompare /
                            // MrComparerCompare: synthesize from the intrinsic lowering
                            // (-> dn2cpp_object_compare) instead of transpiling the real IL, so the
                            // IComparer.Compare slot — how ArrayList.Sort()/SortedList and the
                            // non-generic boxed sort/search reach Comparer.Default — points at the
                            // boxed-object order, which handles a boxed primitive (the real body's
                            // `x as IComparable` cannot). The synthesized body carries Comparer.Compare's
                            // own symbol, so the slot, any ldftn and a direct call all resolve to it.
                            if (CoreIntrinsics.MdComparerCompare.Matches(m))
                            {
                                var wrapper = new MethodCompiler(_c, m, literals, _backend)
                                        .CompileCoreIntrinsicWrapper()
                                    ?? throw new NotSupportedException(
                                        $"{m.DeclaringClass.FullName}::{m.Name}: non-generic boxed-ordering body intercept has no intrinsic lowering to synthesize from");
                                emitBody?.Invoke(m, wrapper);
                                compiledMethods.Add(m);
                                continue;
                            }
                            // An address-taken member whose CALLS an intercept row cut (ldftn /
                            // delegate method group over e.g. ExecutionContext.Run): reachability
                            // deleted the edge to the real body, so replay that row's own emit arm
                            // at the body position — cut ⟹ route holds through the body too. Behind
                            // the Comparer.Compare arm above: that row already owns its own body, and
                            // an address taken of it must keep getting that one.
                            if (_c.InterceptFtnTargets.Contains(m))
                            {
                                var wrapper = new MethodCompiler(_c, m, literals, _backend)
                                        .CompileInterceptWrapper()
                                    ?? (_c.MayTrapCallableBody(m) ? UnreplayableCallableBody(m) : null)
                                    ?? throw new NotSupportedException(
                                        $"taking the address of {m.DeclaringClass.FullName}::{m.Name} " +
                                        "(delegate method group / function pointer): the intercept that " +
                                        "lowers its calls cannot be replayed as a function body");
                                emitBody?.Invoke(m, wrapper);
                                compiledMethods.Add(m);
                                continue;
                            }
                            // A comparer Compare over a VALUE TYPE with no order at all (see
                            // Compilation.IsUnorderableComparerCompareBody): body-replace with the
                            // ArgumentException real .NET's Comparer.Default raises for it, so the
                            // comparer object stays real and only its Compare faults. The trailing
                            // `return 0;` is unreachable (the throw is [[noreturn]]) and only keeps
                            // the int32 return type-checking.
                            if (_c.IsUnorderableComparerCompareBody(m))
                            {
                                string body = $"// {m.DeclaringClass.FullName}::{m.Name} (element not orderable — throws on call)\n"
                                    + $"{MethodCompiler.Signature(m)}\n{{\n"
                                    + "    dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_IMPLEMENT_ICOMPARABLE);\n"
                                    + "    return 0;\n}\n";
                                emitBody?.Invoke(m, body);
                                compiledMethods.Add(m);
                                continue;
                            }
                            // An intrinsic-mapped type's method whose body IS transpiled (String's
                            // interface impls): prefer synthesizing from the intrinsic lowering
                            // when one exists — String.Equals(String) becomes the same
                            // dn2cpp_string_equals its call sites use, instead of dragging the
                            // real body's private helpers (EqualsHelper's SIMD loops) into the
                            // tree. No lowering (GetEnumerator/Clone/the explicit interface
                            // impls) compiles the real IL; a real body that hits an unmapped
                            // intrinsic (an IConvertible impl over an unmodeled Convert form)
                            // degrades to a trap-on-call body instead of failing the build —
                            // the slot is only reached because SOME type dispatches the decl,
                            // and a string may never flow there.
                            if (CoreIntrinsics.IsIntrinsicType(m.DeclaringClass.FullName)
                                && !_c.CompilesOwnIl(m))
                            {
                                string body;
                                if (new MethodCompiler(_c, m, literals, _backend)
                                        .CompileCoreIntrinsicWrapper() is { } iw)
                                    body = iw;
                                else
                                    try
                                    {
                                        body = new MethodCompiler(_c, m, literals, _backend).Compile();
                                    }
                                    // Must-escape (Compilation.IsMustEscape): a bound overrun is a
                                    // NotSupportedException, so the type alone does not filter it —
                                    // and baking it into a trap body would report the run as a
                                    // success while the model kept growing.
                                    catch (NotSupportedException ex) when (!Compilation.IsMustEscape(ex))
                                    {
                                        if (diagnostics is not null)
                                        {
                                            diagnostics.Add(MeasureGap.From("compile", m, ex));
                                            continue;
                                        }
                                        string msg = $"{m.DeclaringClass.FullName}.{m.Name} is not transpilable: {ex.Message}"
                                            .Replace("\\", "\\\\").Replace("\"", "\\\"");
                                        body = $"// {m.DeclaringClass.FullName}::{m.Name} (untranspilable — traps on call)\n"
                                            + $"{MethodCompiler.Signature(m)}\n{{\n    dn2cpp_fail(\"NotSupportedException ({msg})\");\n}}\n";
                                    }
                                emitBody?.Invoke(m, body);
                                compiledMethods.Add(m);
                                continue;
                            }
                            // A grouped method bound to a hidden-parameter shared body keeps
                            // its own symbol as a forwarder appending its instantiation's
                            // rgctx table — the per-instantiation function identity every
                            // boundary (vtable, interface table, ldftn, reflection) uses.
                            if (m.SharedImpl is { } fwdImpl)
                            {
                                _c.NoteNamedBodySymbol(m, fwdImpl, ReceiverFact.Own);
                                string fwd = RgctxForwarderBody(m, fwdImpl);
                                emitBody?.Invoke(m, fwd);
                                compiledMethods.Add(m);
                                _c.RgctxForwarderCount++;
                                continue;
                            }
                            // A canonical-owner-world method is only ever a shared-body
                            // candidate: compile it with the taint checks armed. In the
                            // planning pass a taint (or an unsupported placeholder shape)
                            // just marks it unshareable — each grouped user then compiles
                            // its own body; in the final pass only shareable candidates
                            // survive in Reachable, so a throw here propagates as a real
                            // error.
                            if (_c.SharedGenericsEnabled && Compilation.IsCanonicalMethod(m))
                            {
                                var mc = new MethodCompiler(_c, m, literals, _backend, NullReceiverDictionaryChecks(m))
                                {
                                    SharedTrial = true,
                                    SharedDirectCallees = planning ? new List<(MethodInfo, bool, int)>() : null,
                                };
                                if (planning)
                                {
                                    CompileCanonicalTrial(m, mc);
                                }
                                else if (diagnostics is null)
                                {
                                    string canon = mc.Compile();
                                    emitBody?.Invoke(m, canon);
                                    compiledMethods.Add(m);
                                }
                                else
                                {
                                    // Measure mode: a canonical survivor's throw becomes a gap
                                    // row instead of aborting the run (the normal-emit branch
                                    // above keeps the invariant that a throw is a real error).
                                    try
                                    {
                                        string canon = mc.Compile();
                                        emitBody?.Invoke(m, canon);
                                        compiledMethods.Add(m);
                                    }
                                    // Must-escape (Compilation.IsMustEscape): never a gap row, never a fallback.
                                    catch (Exception ex) when (!Compilation.IsMustEscape(ex))
                                    {
                                        diagnostics.Add(MeasureGap.From("compile", m, ex));
                                    }
                                }
                                continue;
                            }
                            if (diagnostics is null)
                            {
                                var body = new MethodCompiler(_c, m, literals, _backend, NullReceiverDictionaryChecks(m)).Compile();
                                if (!planning)
                                {
                                    emitBody?.Invoke(m, body);
                                    compiledMethods.Add(m);
                                }
                                continue;
                            }
                            try
                            {
                                string body = new MethodCompiler(_c, m, literals, _backend, NullReceiverDictionaryChecks(m)).Compile();
                                emitBody?.Invoke(m, body);
                                compiledMethods.Add(m);
                            }
                            // Measure mode only (diagnostics != null): record any exception, by type,
                            // and keep going — an unexpected throw must not truncate the gap inventory.
                            // The must-escape pair (Compilation.IsMustEscape) is the exception: recording
                            // the monomorphization bound and compiling on would feed the very growth it
                            // exists to stop.
                            catch (Exception ex) when (!Compilation.IsMustEscape(ex))
                            {
                                diagnostics.Add(MeasureGap.From("compile", m, ex));
                            }
                        }
                        catch (Exception ex) when (diagnostics is not null && !Compilation.IsMustEscape(ex))
                        {
                            diagnostics.Add(MeasureGap.From("compile", m, ex));
                        }
                    }
                    windowStart = windowEnd;
                }
            }
            finally
            {
                workers?.Stop();
            }
            // Complete any generics the just-compiled bodies instantiated, so their
            // layouts are ready for the struct/type-info emit below and the next
            // round can pick up any of their reachable methods. In measure mode a
            // partially-discovered generic can leave the pending queue inconsistent,
            // so tolerate a throw here too and end the pass.
            if (diagnostics is null)
                _c.CompletePendingSpecializations();
            else
                try { _c.CompletePendingSpecializations(); }
                catch (Exception ex) when (!Compilation.IsMustEscape(ex))
                { diagnostics.Add(MeasureGap.From("compile-spec", null, ex)); break; }
        }
    }

    /// <summary>Self-hosting feasibility harness: attempt discovered method bodies,
    /// collecting their first failures instead of stopping at the first body. Failed scans
    /// can hide later dependencies, so the result is an observed lower bound. No
    /// C++ is emitted and no backend epilogue runs — so an entry point taking
    /// <c>string[] args</c> (which the console epilogue does not yet support) does not stop
    /// the measurement. Driven by <c>gates/selfhost-measure.sh</c> through the CLI
    /// <c>--measure</c> flag.</summary>
    public MeasureResult MeasureGaps()
    {
        var diagnostics = new List<MeasureGap>();
        // Reachability-phase gaps were collected during the Compilation ctor (before
        // this emitter existed); fold them in first.
        if (_c.ReachabilityDiagnostics is { } reach)
            foreach (var (m, ex) in reach)
                diagnostics.Add(MeasureGap.From("reach", m, ex));
        int initialReachGaps = diagnostics.Count;
        var compiledMethods = new List<MethodInfo>();
        var planningDiagnostics = new List<MeasureGap>();
        if (_c.SharedGenericsEnabled)
        {
            // Same two-pass canonical-shared-generics protocol as Emit(): without the
            // planning pass, any canonical body that reads its rgctx trips the "planning
            // pass did not record it" assert and aborts the whole measurement instead of
            // recording a gap row. Planning failures not replayed by the real pass
            // remain visible; finalization can discard their canonical bodies.
            //
            // Discovery → Planning directly: --measure runs no LayoutClosure up front — its
            // guarded closure runs at the real body's fixpoint, where a layout failure is
            // a gap row rather than the run failing. The grouping consequence of an
            // up-front closure does not apply, since measure emits nothing.
            _c.EnterPhase(EmitPhase.Planning);
            CompileReachableBodies(new LiteralPool(), null, new List<MethodInfo>(),
                diagnostics: planningDiagnostics);
            foreach (var gap in planningDiagnostics)
                if (gap.Phase is "layout" or "compile-spec")
                    diagnostics.Add(gap with { Pass = "planning" });
            Timing.Mark("measure-plan-bodies");
            _c.FinalizeSharedGenerics((cls, m) => _backend.ShouldSkipMethodBody(cls, m));
            _c.ResetRgctxForEmission();
            _c.ResetSharedPlanningState();
            Timing.Mark("measure-finalize-shared");
        }
        // The real pass runs under the Emission phase even though no C++ is emitted: it
        // replays the emission-pass protocol (FillRgctxTables derives its failure-policy arm
        // from the phase). The METHOD-symbol half of the call-symbol audit arms here too —
        // a mode that drops failing bodies cannot take AssertCalledBodiesEmitted's diff
        // as-is, but the dangling sweep below unions the dropped bodies' symbols into the
        // defined set first, and what survives IS a cut => route violation. The full
        // BeginCallSymbolAudit stays uncalled: its other halves diff against emissions
        // (type-infos, struct layouts) this mode never produces.
        _c.BeginMeasureSymbolAudit();
        // Neither pass keeps body text or literals: --measure emits no C++, so every
        // byte of both would be built, retained for the length of the pass, and dropped
        // unread.
        CompileReachableBodies(new LiteralPool(), null, compiledMethods, diagnostics);
        Timing.Mark("measure-bodies-layout");
        // Planning and emission can discover more failed scans. Do not omit those
        // failures just because the initial reachability drain already finished.
        if (_c.ReachabilityDiagnostics is { } finalReach)
            for (int i = initialReachGaps; i < finalReach.Count; i++)
            {
                var (method, error) = finalReach[i];
                diagnostics.Add(MeasureGap.From("reach", method, error));
            }
        // This count describes the real pass, not discarded canonical planning trials.
        int attempted = compiledMethods.Count + diagnostics.Count(g => g.Phase == "compile");
        foreach (var gap in planningDiagnostics)
            if (gap.Phase == "compile" && !diagnostics.Any(g => g.Phase == "compile"
                && g.CppSymbol == gap.CppSymbol && g.Method == gap.Method
                && g.ExceptionType == gap.ExceptionType && g.Message == gap.Message))
                diagnostics.Add(gap with { Pass = "planning" });
        // The dangling-symbol sweep: AssertCalledBodiesEmitted's diff, adapted to a mode
        // that DROPS failing bodies. Every drop left a gap row carrying the dropped body's
        // C++ symbol, so unioning those into the defined set removes exactly the false
        // positives; a symbol that still survives is a real cut => route violation, reported
        // as a `dangling` gap row rather than a failure, because --measure's contract is to
        // keep draining. Compared by SYMBOL STRING like the assert, and decode-free.
        // A layout or specialization failure truncates a fixpoint, leaving bodies with
        // no row to union. The sweep is then skipped, including when planning truncated.
        // NamedSymbols null tells the driver that no sound diff was available.
        int? namedCount = null;
        if (_c.NamedBodySymbols is { } named
            && !diagnostics.Any(g => g.Phase is "compile-spec" or "layout"))
        {
            namedCount = named.Count;
            var defined = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in compiledMethods)
                defined.Add(m.CppName);
            foreach (var g in diagnostics)
                if (g.CppSymbol is not null && g.Pass != "planning")
                    defined.Add(g.CppSymbol);
            // Sorted by callee symbol so the row order is a function of the input, like
            // every other numbering the mode hands out.
            foreach (var (callee, caller) in named
                         .Where(kv => !defined.Contains(kv.Key.CppName))
                         .OrderBy(kv => kv.Key.CppName, StringComparer.Ordinal))
                diagnostics.Add(MeasureGap.Dangling(callee, caller));
            Timing.Mark("measure-dangling");
        }
        ReportParallelBodyStats();
        return new MeasureResult(attempted, compiledMethods.Count, diagnostics, namedCount);
    }

    /// <summary>Emits an <c>extern "C"</c> wrapper with default visibility for every
    /// compiled <c>[UnmanagedCallersOnly(EntryPoint = ...)]</c> method, so a native
    /// host can <c>dlsym</c>/link the entry point from a shared-library build. The CLR
    /// restricts such methods to blittable parameter/return types, so the wrapper is a
    /// direct passthrough of the method's C++ signature. Two methods exporting the
    /// same entry-point name are a hard error here (the alternative is a linker
    /// duplicate-symbol failure with a far less actionable message).</summary>
    private void EmitUnmanagedExports(StringBuilder sb, List<MethodInfo> compiledMethods)
    {
        var exports = compiledMethods
            .Where(m => m is { IsUnmanagedCallersOnly: true, UnmanagedEntryPoint: not null }
                && !_backend.ShouldSkipMethodBody(m.DeclaringClass, m))
            .OrderBy(m => m.UnmanagedEntryPoint, StringComparer.Ordinal)
            .ToList();
        if (exports.Count == 0)
            return;

        var byName = new Dictionary<string, MethodInfo>();
        foreach (var m in exports)
        {
            if (!m.IsStatic)
                throw new NotSupportedException(
                    $"{m.DeclaringClass.FullName}.{m.Name}: [UnmanagedCallersOnly] on an instance method is invalid");
            if (!byName.TryAdd(m.UnmanagedEntryPoint!, m))
            {
                var first = byName[m.UnmanagedEntryPoint!];
                throw new NotSupportedException(
                    $"[UnmanagedCallersOnly] entry point '{m.UnmanagedEntryPoint}' is exported by both "
                    + $"{first.DeclaringClass.FullName}.{first.Name} and {m.DeclaringClass.FullName}.{m.Name}");
            }
        }

        sb.AppendLine("// ---- [UnmanagedCallersOnly] exports ----");
        // Default visibility keeps the symbol exported even under a host build that
        // compiles with -fvisibility=hidden; the Windows arm uses dllexport instead
        // (same split as DN2CPP_RT_EXPORT, runtime/core/dn2cpp.h: _WIN32, not
        // _MSC_VER — MinGW-w64 defines _WIN32 without _MSC_VER, and the visibility
        // attribute does not put a symbol in a Windows DLL's export table).
        sb.AppendLine("#if defined(_WIN32) && !defined(__CYGWIN__)");
        sb.AppendLine("#define DN2CPP_UCO_EXPORT extern \"C\" __declspec(dllexport)");
        sb.AppendLine("#else");
        sb.AppendLine("#define DN2CPP_UCO_EXPORT extern \"C\" __attribute__((visibility(\"default\")))");
        sb.AppendLine("#endif");
        foreach (var m in exports)
        {
            var ps = m.Signature.ParameterTypes.Select((p, i) => $"{CppTypes.Of(p)} a{i}").ToList();
            string ret = m.Signature.ReturnType.IsVoid ? "void" : CppTypes.Of(m.Signature.ReturnType);
            string args = string.Join(", ", Enumerable.Range(0, ps.Count).Select(i => $"a{i}"));
            string call = $"{m.CppName}({args})";
            // Native code enters with no managed call site to run the initializer. It runs
            // on a thread the prologue registered, and what it throws leaves the export as
            // an exception from the body does; the body's own prologue is then a no-op.
            string guard = InitializerGuard(m) is { } ensure
                ? $"auto __entryScope = dn2cpp_enter_native_callback(); {ensure}(); " : "";
            sb.AppendLine($"DN2CPP_UCO_EXPORT {ret} {m.UnmanagedEntryPoint}({string.Join(", ", ps)}) "
                + (m.Signature.ReturnType.IsVoid ? $"{{ {guard}{call}; }}" : $"{{ {guard}return {call}; }}"));
        }
        sb.AppendLine();
    }

    private readonly List<string> _signatureTypeArgumentInitializers = new();
    private readonly HashSet<ClassInfo> _signatureTemplateTargets = new();

    /// <summary>Emits the runtime-init prologue shared by backend epilogues
    /// (runtime init, string literal table init, then the module initializers in
    /// <paramref name="cctors"/>).</summary>
    internal void EmitInitCalls(StringBuilder sb, IReadOnlyList<MethodInfo> cctors)
    {
        if (_strippedStackNames.Count != 0)
        {
            sb.AppendLine("#ifndef __EMSCRIPTEN__");
            sb.AppendLine("    dn2cpp_stack_names_install(&dn2cpp_image_stack_names);");
            sb.AppendLine("#endif");
        }
        sb.AppendLine(_c.UsesPlatformIsa
            ? "    dn2cpp_runtime_init(&dn2cpp_cpu_features_resolve);"
            : "    dn2cpp_runtime_init();");
        if (_c.RuntimeIL)
            sb.AppendLine("    dn2cpp_install_runtime_il();");
        // Install the reached cancellation layout before any managed entry point.
        // A linked token or an exported callback need not run a CTS constructor.
        if (_c.CanceledExceptionTypeInfoName is { } canceledType
            && _c.CanceledExceptionTokenField is { } cancellationToken)
            sb.AppendLine($"    dn2cpp_set_canceled_exception_type(&{canceledType}, "
                + $"offsetof({cancellationToken.DeclaringClass.CppStructName}, {cancellationToken.CppName}));");
        if (_c.TaskCanceledExceptionTaskField is { } canceledTask)
            sb.AppendLine($"    dn2cpp_set_task_canceled_exception_type(&{canceledTask.DeclaringClass.CppTypeInfoName}, "
                + $"offsetof({canceledTask.DeclaringClass.CppStructName}, {canceledTask.CppName}));");
        sb.AppendLine("    dn2cpp_set_culture_exception_store(&dn2cpp_image_culture_exception_store);");
        sb.AppendLine("    dn2cpp_set_type_initialization_exception_store(&dn2cpp_image_type_initialization_exception_store);");
        if (BoundInstanceField("System.TypeLoadException", "_className") is var (loadException, className))
        {
            sb.AppendLine("    dn2cpp_set_type_load_name_store([](Dn2CppObject* e, Dn2CppString* name) {");
            sb.AppendLine($"        if (e->type->instanceSize >= (int32_t)sizeof({loadException.CppStructName}))");
            sb.AppendLine($"            dn2cpp_gc_store_ref(&(({loadException.CppStructName}*)e)->{className.CppName}, name);");
            sb.AppendLine("    });");
        }
        // The image's per-signature vtable trap thunks, so dn2cpp_exception_message can
        // recognise a trapped get_Message slot without calling it. Before any managed
        // code, like every install below.
        if (_vcallTrapThunks.Count > 0)
        {
            sb.AppendLine($"    static const void* const vtrapfns[] = {{ {string.Join(", ", _vcallTrapThunks.Select(t => $"(const void*)&{t}"))} }};");
            sb.AppendLine($"    dn2cpp_register_vcall_traps(vtrapfns, {_vcallTrapThunks.Count});");
        }
        // A --shadow-stack image tells the flag-independent runtime that AOT bodies
        // carry frame guards (the hot-update interpreter's reader); gated, so
        // flag-off output stays byte-identical.
        if (_c.ShadowStackEnabled)
            sb.AppendLine("    dn2cpp_shadow_stack_mark_enabled();");
        // String's interface rows go in before any managed code (cctors included)
        // can dispatch a string through an interface.
        if (_stringItfMap is { } sim)
            sb.AppendLine($"    dn2cpp_string_set_interfaces({sim.Sym}, {sim.Count});");
        // The boxed-enum rows the same way — a cctor can already dispatch
        // IConvertible/IComparable/IFormattable on a boxed enum.
        if (_enumItfMap is { } eim)
            sb.AppendLine($"    dn2cpp_enum_set_interfaces({eim.Sym}, {eim.Count});");
        // The intrinsic types' IDisposable rows go in the same way, before any managed
        // code can `using`-dispose one through the interface.
        foreach (var (tiSym, sym, count) in _intrinsicItfMaps)
            sb.AppendLine($"    dn2cpp_intrinsic_set_interfaces(&{tiSym}, {sym}, {count});");
        if (_runtimeInterfaceMaps is { } runtimeMaps)
            sb.AppendLine($"    dn2cpp_set_runtime_interface_maps({runtimeMaps.Sym}, {runtimeMaps.Count});");
        if (_c.ConvertDateTimeFormat is { } dtfi)
            sb.AppendLine($"    dn2cpp_set_convert_datetime_format({TypeInfoRef(dtfi, "date format provider")}, [](Dn2CppObject* obj) {{ return (({dtfi.CppStructName}*)obj)->dn2cpp_date_separator; }});");
        if (_c.FormatProviderGetFormat is { } getFormat)
            sb.AppendLine($"    dn2cpp_set_format_provider_dispatch({TypeInfoRef(getFormat.DeclaringClass, "numeric format provider")}, {getFormat.VtableSlot});");
        if (_c.FormattableDispatch is { } formattable)
            sb.AppendLine($"    dn2cpp_set_formattable_dispatch({TypeInfoRef(formattable.DeclaringClass, "boxed formatting")}, {formattable.VtableSlot});");
        if (_c.CustomFormatterDispatch is { } customFormatter)
            sb.AppendLine($"    dn2cpp_set_custom_formatter_dispatch({TypeInfoRef(customFormatter.DeclaringClass, "custom interpolation")}, {customFormatter.VtableSlot});");
        // The relation rows before any managed code can run a type test: the isinst pair
        // cache must never hold an answer from before.
        if (_relationRowSets is { } rrs)
            sb.AppendLine($"    dn2cpp_set_relation_rows({rrs.Sym}, {rrs.Count});");
        EmitInvalidTypeLoads(sb);
        if (_methodConstraintDeclarationCount != 0)
            sb.AppendLine($"    dn2cpp_register_constraint_declarations(method_constraint_declarations, {_methodConstraintDeclarationCount});");
        // The corrected bases the same way: every chain walk must see one chain.
        foreach (var (handle, baseRef) in _runtimeHandleBases)
            sb.AppendLine($"    dn2cpp_intrinsic_set_base({handle}, {baseRef});");
        foreach (string handle in _runtimeHandleObjectRows)
            sb.AppendLine($"    ({handle})->flags |= DN2CPP_TF_OBJECT_MEMBER_ROWS;");
        // Every image uses the two-word entry ABI, even if it has no cold method table.
        sb.AppendLine($"    dn2cpp_set_interface_method_tables({(_interfaceMethodTables.Count == 0 ? "nullptr" : InterfaceMethodTablesSymbol)}, {_interfaceMethodTables.Count});");
        if (_delegateInterfaceTargets is { } interfaceTargets)
            sb.AppendLine($"    dn2cpp_set_delegate_interface_targets({interfaceTargets.Sym}, {interfaceTargets.Count});");
        sb.AppendLine($"    dn2cpp_set_memberinfo_has_same_metadata_slot({_c.MemberMetadataDefinitionSlot()});");
        sb.AppendLine($"    dn2cpp_set_attrdata_constructor_slot({_c.CustomAttributeDataConstructorSlot()});");
        if (_c.ManagedReflection)
            sb.AppendLine("    dn2cpp_set_managed_reflection();");
        if (_delegateMethodCatalog is { } delegateMethods)
            sb.AppendLine($"    dn2cpp_set_delegate_method_catalog({delegateMethods.Sym}, {delegateMethods.Count});");
        if (_dateTimeTryAddTicksRow is not null || _dateTimeTryCreateRow is not null || _dateTimeLocalConstructorRow is not null)
            sb.AppendLine($"    dn2cpp_set_datetime_parser_rows(Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({_dateTimeTryAddTicksRow ?? "nullptr"}), Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({_dateTimeTryCreateRow ?? "nullptr"}), Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({_dateTimeLocalConstructorRow ?? "nullptr"}));");
        if (_threadNameChangedRow is not null || _lockShouldStopPreemptingWaitersRow is not null
            || _lockResetWaiterStartTimeRow is not null || _lockRecordWaiterStartTimeRow is not null
            || _semaphoreCreateAsyncWaiterRow is not null || _semaphoreRemoveAsyncWaiterRow is not null)
            sb.AppendLine($"    dn2cpp_set_threading_private_rows(Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({_threadNameChangedRow ?? "nullptr"}), Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({_lockShouldStopPreemptingWaitersRow ?? "nullptr"}), Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({_lockResetWaiterStartTimeRow ?? "nullptr"}), Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({_lockRecordWaiterStartTimeRow ?? "nullptr"}), Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({_semaphoreCreateAsyncWaiterRow ?? "nullptr"}), Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({_semaphoreRemoveAsyncWaiterRow ?? "nullptr"}));");
        if (_stringRawByteReferenceRow is not null || _stringNullTerminatedLengthRow is not null)
            sb.AppendLine($"    dn2cpp_set_string_private_rows(Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({_stringRawByteReferenceRow ?? "nullptr"}), Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({_stringNullTerminatedLengthRow ?? "nullptr"}));");
        if (_cultureNameValidatorRow is { } cultureNameValidatorRow)
            sb.AppendLine($"    dn2cpp_set_culture_name_validator_row(Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({cultureNameValidatorRow}));");
        foreach (string assignment in _runtimeObjectMetadata)
            sb.AppendLine("    " + assignment);
        if (_schedulerIdentityMetadata is { } schedulerIdentity)
            sb.AppendLine($"    dn2cpp_set_taskscheduler_identity_metadata({schedulerIdentity.Methods}, {schedulerIdentity.Props}, {schedulerIdentity.PropertyCount});");
        foreach (var (assembly, getter, property) in _assemblyCollectibilityMetadata)
        {
            sb.AppendLine($"    static Dn2CppTypeReflection {assembly}_reflection = {{ nullptr, 0, Dn2CppMetadataTable<Dn2CppMethodInfo>::from_raw({getter}), 1, nullptr, 0, {property}, 1 }};");
            sb.AppendLine($"    {assembly}_reflection.activation = {assembly}.reflection().activation;");
            sb.AppendLine($"    {assembly}.reflectionData = &{assembly}_reflection;");
        }
        for (int i = 0; i < _taskSchedulerRows.Length; i++)
            if (_taskSchedulerRows[i] is { } taskSchedulerRow)
                sb.AppendLine($"    dn2cpp_set_task_scheduler_row({i}, Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({taskSchedulerRow}));");
        if (_c.TaskExceptionHolderBridge is not null)
        {
            sb.AppendLine("    dn2cpp_set_task_exception_holder_hooks(&dn2cpp_image_task_holder_create, &dn2cpp_image_task_holder_add, &dn2cpp_image_task_holder_faults, &dn2cpp_image_task_holder_cancellation, &dn2cpp_image_task_holder_observe);");
            sb.AppendLine("    dn2cpp_set_task_exception_holder_rethrow(&dn2cpp_image_task_holder_rethrow);");
            sb.AppendLine("    dn2cpp_set_task_exception_holder_dispatch(&dn2cpp_image_task_holder_dispatch_faults, &dn2cpp_image_task_holder_dispatch_cancellation, &dn2cpp_image_task_holder_normalize);");
        }
        for (int i = 0; i < _taskPrivateRows.Length; i++)
            if (_taskPrivateRows[i] is { } taskPrivateRow)
                sb.AppendLine($"    dn2cpp_set_task_private_row({i}, Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({taskPrivateRow}));");
        if (_taskMarkStartedRow is { } taskMarkStartedRow)
            sb.AppendLine($"    dn2cpp_set_task_mark_started_row(Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({taskMarkStartedRow}));");
        if (_cultureCompareInfoRow is { } cultureCompareInfoRow)
            sb.AppendLine($"    dn2cpp_set_culture_compare_info_row(Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({cultureCompareInfoRow}));");
        if (_resourceManagerDefaultTypeRow is { } resourceManagerRow)
            sb.AppendLine($"    dn2cpp_set_resourcemanager_default_type_row(Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({resourceManagerRow}));");
        if (_dateOnlyDeconstructRow is { } dateOnlyRow)
            sb.AppendLine($"    dn2cpp_set_dateonly_deconstruct_row(Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({dateOnlyRow}));");
        if (_namedRuntimeMethodRows.Count != 0)
        {
            sb.AppendLine("    static const Dn2CppMetadataHandle<Dn2CppMethodInfo> namedRuntimeMethods[] = {");
            // Each declaring type's rows in declaration order, which a binding by name
            // checks in reverse, as it checks the type's own table.
            foreach (var (row, _) in _namedRuntimeMethodRows
                         .OrderBy(r => r.Value.DeclaringClass.FullName, StringComparer.Ordinal)
                         .ThenBy(r => r.Value.Handle.IsNil ? 0 : System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(r.Value.Handle))
                         .ThenBy(r => r.Key, StringComparer.Ordinal))
                sb.AppendLine($"        Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({row}),");
            sb.AppendLine("    };");
            sb.AppendLine($"    dn2cpp_set_named_runtime_methods(namedRuntimeMethods, {_namedRuntimeMethodRows.Count});");
        }
        if (_namedRuntimePropertyTables is { } properties)
            sb.AppendLine($"    dn2cpp_set_runtime_property_tables({properties.Sym}, {properties.Count});");
        if (_c.NamedTypeFields.Count != 0)
            sb.AppendLine($"    dn2cpp_set_named_type_fields(named_type_fields, {_c.NamedTypeFields.Count});");
        if (_unlistedMembers is { } unlisted)
            sb.AppendLine($"    dn2cpp_set_unlisted_members({unlisted.Sym}, {unlisted.Count});");
        if (_inheritedObjectMembers is { } inherited)
            sb.AppendLine($"    dn2cpp_set_inherited_object_members({inherited.Sym}, {inherited.Count});");
        if (_objectVirtualInheritance is { } objectVirtuals)
            sb.AppendLine($"    dn2cpp_set_object_virtual_inheritance({objectVirtuals.Sym}, {objectVirtuals.Count});");
        // The shared reference-element SZArray fallback table goes in before any managed
        // code too: a cctor can already dispatch a collection interface on an array it
        // reached through `object` (or on a runtime-built attribute array).
        if (_arrayRefFallbackItfMap is { } afm)
            sb.AppendLine($"    dn2cpp_array_set_ref_fallback_interfaces({afm.Sym}, {afm.Count});");
        // A cctor can already use the shared non-SZ map or its SZ prefix.
        if (_mdArrayItfMap is { } mdm)
            sb.AppendLine($"    dn2cpp_array_set_md_fallback_interfaces({mdm.Sym}, {mdm.Count}, {mdm.SzPrefixCount}, {(_c.EnumValuesArraysUsed ? "true" : "false")});");
        // The relation-only rows the two tables above cannot carry — the enumeration half.
        // Installed here rather than lazily for the same reason: a cctor can already call
        // Type.GetInterfaces() on an array type.
        if (_arrayNongenericItfRows is { } anr)
            sb.AppendLine($"    dn2cpp_array_set_nongeneric_interfaces({anr.Sym}, {anr.Count});");
        // The class Invoke boxes an unmanaged pointer result as, before any managed
        // code can invoke a method returning one.
        if (_c.PointerBoxClass is { } box && _emit.Contains(box)
            && box.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == "_ptr") is { } value
            && box.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == "_ptrType") is { } pointerType)
        {
            string s = box.CppStructName;
            sb.AppendLine($"    dn2cpp_set_pointer_box_type(&{box.CppTypeInfoName},");
            sb.AppendLine($"        [](void* value, Dn2CppType* type) -> Dn2CppObject* {{ auto* o = ({s}*)dn2cpp_alloc(sizeof({s})); "
                + $"((Dn2CppObject*)o)->type = &{box.CppTypeInfoName}; o->{value.CppName} = value; "
                + $"dn2cpp_gc_store_ref(&o->{pointerType.CppName}, (decltype(o->{pointerType.CppName}))type); "
                + "return (Dn2CppObject*)o; },");
            sb.AppendLine($"        [](Dn2CppObject* o, Dn2CppType** type) -> void* {{ *type = (Dn2CppType*)(({s}*)o)->{pointerType.CppName}; "
                + $"return (({s}*)o)->{value.CppName}; }});");
        }
        if (_c.ReflectionMissingValue is { } missing && _emit.Contains(missing.DeclaringClass))
        {
            string ensure = missing.DeclaringClass.StaticCctor is { } cc ? cc.CppName + "__ensure(); " : "";
            sb.AppendLine($"    dn2cpp_set_missing_value_factory(&{missing.DeclaringClass.CppTypeInfoName}, []() -> Dn2CppObject* {{ {ensure}return (Dn2CppObject*){missing.CppStaticAccess}; }});");
        }
        // Compare singleton identity without reaching a comparer initializer for array searches.
        // The acquire load of the initializer's flag orders the read after the initializer's
        // write on another thread; until it latches, no caller holds the default instance.
        // An initializer with no first-use wrapper never runs, so only null is the default.
        if (_c.FindClassByFullName("System.Collections.Comparer") is { } comparer
            && _emit.Contains(comparer) && !IsOpaque(comparer)
            && comparer.StaticCctor is { } comparerInit && _ensureWrappers.Contains(comparerInit)
            && comparer.Fields.FirstOrDefault(f => f.IsStatic && f.Name == "Default") is { } defaultComparer)
            sb.AppendLine($"    dn2cpp_array_set_default_comparer_getter([]() -> Dn2CppObject* {{ "
                + $"return {comparerInit.CppName}__done.load(std::memory_order_acquire) "
                + $"? (Dn2CppObject*){defaultComparer.CppStaticAccess} : nullptr; }});");
        foreach (string initializer in _signatureTypeArgumentInitializers)
            sb.AppendLine($"    {initializer}();");
        if (_signatureTemplateTargets.Count != 0)
            foreach (var target in _referencedIntrinsicTis) // deterministic declaration order
                if (_signatureTemplateTargets.Contains(target))
                    sb.AppendLine($"    dn2cpp_init_signature_template(&{target.CppTypeInfoName});");
        if (_aotGenericRegistryRanges is { } ranges)
        {
            sb.AppendLine("    static constexpr uint32_t aotGenericRanges[] = {");
            foreach (int range in ranges)
                sb.AppendLine($"        0x{range:x8}u,");
            sb.AppendLine("        0u };");
            sb.AppendLine("    dn2cpp_install_aot_generic_ranges(aotGenericRanges);");
        }
        sb.AppendLine("    dn2cpp_init_strings();");
        EmitModuleInitializerCalls(sb, cctors);
    }

    /// <summary>Emits the startup pass over the module initializers in
    /// <paramref name="cctors"/>, for <see cref="EmitInitCalls"/> and for a backend that
    /// defers the pass past its init prologue.</summary>
    internal void EmitModuleInitializerCalls(StringBuilder sb, IReadOnlyList<MethodInfo> cctors,
        bool propagateFailure = false)
    {
        // The startup pass runs module initializers only: every other initializer runs
        // behind the first-use guards, and a module initializer is the one no use site
        // names. Console failures reach main's unhandled-exception handler; hosted
        // backends report each failure with the module's identity and continue.
        foreach (var cctor in cctors)
        {
            var owner = cctor.DeclaringClass;
            if (owner.Name != "<Module>")
                throw new InvalidOperationException(
                    $"{owner.FullName}: only a module initializer runs in the startup pass");
            sb.AppendLine($"    dn2cpp_cctor_run_startup(&{cctor.CppName}__ensure, "
                + $"\"{Compilation.ReflectionTypeName(owner)}, {owner.Module.AssemblyName}\""
                + (propagateFailure ? ", true);" : ");"));
        }
    }

    internal static string InvalidInitializerArguments(Compilation.TypeLoadError error)
    {
        var reader = error.Module.Reader;
        var definition = reader.GetTypeDefinition(error.Handle);
        string name = reader.GetString(definition.Name);
        string ns = reader.GetString(definition.Namespace);
        string fullName = ns.Length == 0 ? name : ns + "." + name;
        return $"{CppUtf8Literal(fullName)}, {CppUtf8Literal(error.Module.AssemblyName)}, {(error.IsEnum ? "true" : "false")}";
    }

    private void EmitInvalidTypeLoads(StringBuilder sb)
    {
        if (!_c.ContainsInvalidInitializers())
            return;
        var rows = new List<string>();
        foreach (var pair in _genericDefSyms.OrderBy(p => p.Key, StringComparer.Ordinal))
            if (_c.InvalidOpenBase(pair.Key) is { } invalid)
                rows.Add($"{{ &{pair.Value}, {InvalidInitializerArguments(invalid.Error)}, {(invalid.DeferredArgument ? "true" : "false")} }}");
        string table = "nullptr";
        if (rows.Count != 0)
        {
            table = "invalid_type_loads";
            sb.AppendLine($"    static const Dn2CppInvalidTypeLoad {table}[] = {{ {string.Join(", ", rows)} }};");
        }
        sb.AppendLine($"    dn2cpp_register_invalid_type_loads({table}, {rows.Count});");
    }

    /// <summary>The <c>__ensure</c> wrapper of <paramref name="cls"/>'s retained initializer,
    /// as a function name, or null when it has none. A placeholder-bearing level has no
    /// statics of its own: each instantiation's initializer is its own.</summary>
    internal string? InitializerEnsure(ClassInfo cls)
    {
        if (cls.IntrinsicCppName is not null || Compilation.ContainsCanonPlaceholder(cls)
            || Compilation.ContainsGenericVar(cls))
            return null;
        if (cls.InvalidStaticCctor is { } icc)
        {
            _c.NoteCctorEnsure(icc);
            return icc.CppName + "__ensure";
        }
        if (cls.StaticCctor is { } cc && _c.Reachable.Contains(cc))
        {
            _c.NoteCctorEnsure(cc);
            return cc.CppName + "__ensure";
        }
        if (cls.BodilessStaticCctor is { } bcc && !Compilation.IsFrameworkEventSourceProvider(cls))
        {
            _c.NoteCctorEnsure(bcc);
            return bcc.CppName + "__ensure";
        }
        return null;
    }

    /// <summary>The initializer guard an emitted entry into <paramref name="m"/> runs before
    /// entering it (<see cref="Compilation.IsInitializerTrigger"/>), or null. No startup
    /// pass covers a guard that runs nothing, so an entry that enters <paramref name="m"/>
    /// requires reachability to have reached the initializer; only a row whose body is
    /// not retained (<paramref name="entered"/> false), and so never runs it, does not.
    /// An interface's default method gets none: an entry naming it may dispatch to a
    /// class's override, which triggers nothing, and its own body guards itself.</summary>
    internal string? InitializerGuard(MethodInfo m, bool entered = true)
    {
        if (!_c.IsInitializerTrigger(m) || m.DeclaringClass.IsInterface && !m.IsStatic)
            return null;
        var cls = m.DeclaringClass;
        if (InitializerEnsure(cls) is { } ensure)
            return ensure;
        if (entered && cls.StaticCctor is not null && !Compilation.ContainsCanonPlaceholder(cls)
            && !Compilation.ContainsGenericVar(cls) && !Compilation.IsFrameworkEventSourceProvider(cls))
            throw new InvalidOperationException(
                $"{cls.FullName}::{m.Name}: an emitted entry triggers an initializer reachability did not reach");
        return null;
    }

    /// <summary>The entry type's initializer guard when entering the entry point triggers
    /// it, or null. A console <c>main</c> runs it inside its handler just before the entry
    /// point, so a throwing initializer is unhandled there as in .NET.</summary>
    internal string? EntryInitializer { get; private set; }

    /// <summary>Emits an idempotent first-use wrapper (<c>inline void X__ensure()</c>
    /// over an <c>extern std::atomic&lt;int8_t&gt; X__done</c> flag) for every compiled
    /// static constructor (<paramref name="cctors"/>) and every one a guard or hook names
    /// (<see cref="Compilation.CctorEnsureTargets"/>). The wrapper
    /// fast-paths on an acquire load of the flag and funnels first use through
    /// <c>dn2cpp_cctor_run_once</c>, which gives .NET's multithreaded cctor semantics:
    /// exactly one body run with a happens-before edge to every later reader, a thread
    /// racing an in-flight init blocks until it completes, and an access whose wait would
    /// close a cycle (on the initializing thread, or across threads each blocked on
    /// another's init) sees the partial state. A body that THROWS does not latch the flag — the
    /// failure is remembered and re-raised by every later guard, so no use site ever
    /// reads a half-initialized type as ready. A target whose cctor body was tree-shaken (e.g. a
    /// ReachCctor skip) gets a nullptr body so any straggler use site still links. The
    /// wrapper is <c>inline</c> in the header so its fast path inlines into every
    /// calling TU (avoiding an opaque cross-TU call that would also force a reload of
    /// the extern statics), while plain <c>inline</c> keeps one consistent address for
    /// the rgctx CctorEnsureFn slot. Only the acquire check stays in the wrapper;
    /// the slow call arguments are materialized once per initializer in the primary
    /// Data TU, next to its flag.</summary>
    private void EmitCctorEnsures(CppOutput o, IReadOnlyList<MethodInfo> cctors, List<MethodInfo> compiledMethods)
    {
        var compiledSet = new HashSet<MethodInfo>(compiledMethods);
        // Deterministic union: the compiled cctors in compile order first, then any extra
        // guarded targets not among them (sorted by C++ name for stable output).
        var targets = new List<MethodInfo>(cctors);
        var seen = new HashSet<MethodInfo>(cctors);
        foreach (var cc in _c.CctorEnsureTargets.Where(cc => seen.Add(cc)).OrderBy(cc => cc.CppName, StringComparer.Ordinal))
            targets.Add(cc);
        _ensureWrappers.UnionWith(targets);
        if (targets.Count == 0)
            return;

        o.Header.AppendLine("// ---- static-constructor first-use guards ----");
        o.Header.AppendLine("#if defined(__has_cpp_attribute)");
        o.Header.AppendLine("#if __has_cpp_attribute(gnu::cold)");
        o.Header.AppendLine("#define DN2CPP_CCTOR_SLOW_COLD [[gnu::cold]]");
        o.Header.AppendLine("#endif");
        o.Header.AppendLine("#endif");
        o.Header.AppendLine("#ifndef DN2CPP_CCTOR_SLOW_COLD");
        o.Header.AppendLine("#define DN2CPP_CCTOR_SLOW_COLD");
        o.Header.AppendLine("#endif");
        o.Data.AppendLine("// ---- static-constructor first-use guards ----");
        foreach (var cc in targets)
        {
            if (cc == cc.DeclaringClass.InvalidStaticCctor)
            {
                var owner = cc.DeclaringClass;
                var invalid = new Compilation.TypeLoadError(owner.Module, owner.Handle, owner.IsEnum);
                o.Header.AppendLine($"inline void {cc.CppName}__ensure() {{ dn2cpp_throw_invalid_initializer({InvalidInitializerArguments(invalid)}); }}");
                continue;
            }
            bool compiled = compiledSet.Contains(cc);
            bool bodiless = !compiled && cc.Rva == 0;
            o.Header.AppendLine($"extern std::atomic<int8_t> {cc.CppName}__done;");
            // Keep the cctor body declaration for the slow helper. A tree-shaken
            // cctor has no body to declare or run.
            if (compiled)
                o.Header.AppendLine($"void {cc.CppName}();");
            else if (bodiless)
                o.Header.AppendLine($"[[noreturn]] void {cc.CppName}__bodiless();");
            string body = compiled ? $"&{cc.CppName}" : bodiless ? $"&{cc.CppName}__bodiless" : "nullptr";
            // CLR initializer failures name the TypeDef, without enclosing types or
            // constructed generic arguments; the arity suffix remains part of its name.
            var reader = cc.DeclaringClass.Module.Reader;
            var definition = reader.GetTypeDefinition(cc.DeclaringClass.Handle);
            string ns = reader.GetString(definition.Namespace);
            string name = reader.GetString(definition.Name);
            string typeName = string.IsNullOrEmpty(ns) ? name : ns + "." + name;
            o.Header.AppendLine($"DN2CPP_CCTOR_SLOW_COLD DN2CPP_NOINLINE void {cc.CppName}__ensure_slow();");
            o.Header.AppendLine(
                $"inline void {cc.CppName}__ensure() {{ if ({cc.CppName}__done.load(std::memory_order_acquire)) return; "
                + $"{cc.CppName}__ensure_slow(); }}");

            o.Data.AppendLine($"std::atomic<int8_t> {cc.CppName}__done{{0}};");
            if (bodiless)
                o.Data.AppendLine(
                    $"[[noreturn]] void {cc.CppName}__bodiless() {{ dn2cpp_throw_platform_not_supported({CppUtf8Literal(typeName + "::.cctor has no IL body")}); }}");
            o.Data.AppendLine($"DN2CPP_NOINLINE void {cc.CppName}__ensure_slow() "
                + $"{{ dn2cpp_cctor_run_once(&{cc.CppName}__done, {body}, {CppUtf8Literal(typeName)}); }}");
        }
        o.Header.AppendLine("#undef DN2CPP_CCTOR_SLOW_COLD");
        o.Header.AppendLine();
        o.Data.AppendLine();
    }

    /// <summary>The program entry point, exposed so a backend epilogue (e.g. the
    /// console backend's <c>main</c>) can reference it.</summary>
    internal MethodInfo? EntryPoint => _c.EntryPoint;

    /// <summary>All loaded types, exposed so a backend epilogue can discover the
    /// classes it needs to register (e.g. the Godot backend's export tables).</summary>
    internal IReadOnlyList<ClassInfo> Classes => _c.Classes;

    /// <summary>Whether <paramref name="cls"/> comes from the app module (the
    /// assembly being transpiled) rather than a reference. Either kind emits only
    /// the bodies reachability reached, so a public method of either may have IL
    /// but no emitted body.</summary>
    internal bool IsAppModuleClass(ClassInfo cls) => cls.Module == _c.AppModule;

    /// <summary>The compilation's shared signature decoder, exposed for a backend
    /// epilogue that reads raw metadata rows itself (e.g. the Godot backend
    /// decoding a [Signal] delegate's Invoke signature for the signal tables).</summary>
    internal SignatureProvider SigProvider => _c.SigProvider;

    /// <summary>Whether <paramref name="cls"/> is actually emitted in this
    /// compilation (its <c>ti_…</c> type-info symbol exists), so a backend
    /// epilogue references type-infos only for types that are really there.</summary>
    internal bool IsEmitted(ClassInfo cls) => _emit.Contains(cls);

    /// <summary>The noted SZArray element types, keyed by the mangle that names
    /// their emitted <c>ti_arr_&lt;key&gt;</c> symbol — exposed so a backend
    /// epilogue can register the precise array type-infos of this compilation.</summary>
    internal IReadOnlyDictionary<string, TypeDesc> ArrayElementTypes => _c.ArrayElementTypes;

    /// <summary>The emitted String interface-map symbol + row count, or null when the
    /// program never uses a string through an interface. Consumed by
    /// <see cref="EmitInitCalls"/>, which installs the rows onto the runtime-owned
    /// <c>dn2cpp_string_type</c> before any managed code runs.</summary>
    private (string Sym, int Count)? _stringItfMap;

    /// <summary>The emitted <c>object</c>-element SZArray interface-map symbol + row
    /// count, or null when no reference-element array was noted (then no array can need
    /// the fallback). Consumed by <see cref="EmitInitCalls"/>, which registers it as the
    /// runtime's shared reference-element fallback dispatch table
    /// (<c>dn2cpp_array_set_ref_fallback_interfaces</c>) before any managed code
    /// runs. Set by <see cref="EmitArrayTypeInfos"/>, which emits into the same primary
    /// Data TU the init prologue lands in — the symbol is file-local, like the string
    /// map's.</summary>
    private (string Sym, int Count)? _arrayRefFallbackItfMap;

    /// <summary>Shared array dispatch map and the prefix usable on ordinary SZ arrays.
    /// Null until a non-SZ array, Clone or structural dispatch needs the map.</summary>
    private (string Sym, int Count, int SzPrefixCount)? _mdArrayItfMap;

    /// <summary>The emitted relation-only row set for the six non-generic array
    /// interfaces + its row count, or null when the load set does not carry all six
    /// (then nothing is installed and every reader keeps today's answer). Consumed by
    /// <see cref="EmitInitCalls"/>, which registers it with
    /// <c>dn2cpp_array_set_nongeneric_interfaces</c> before any managed code
    /// runs. Set by <see cref="EmitArrayNongenericItfRows"/>, which emits into the same
    /// primary Data TU the init prologue lands in — the symbol is file-local, like the
    /// two dispatch maps'.</summary>
    private (string Sym, int Count)? _arrayNongenericItfRows;

    /// <summary>Emits the relation-only row set for the six non-generic interfaces every
    /// CLR array implements — <c>{ &amp;ti_X, nullptr }</c> per interface, the same shape
    /// <c>TypeMetadataEmitter.RenderItfTables</c> gives an interface, an abstract class or a
    /// never-boxed value type.
    ///
    /// <para>A sibling of the two dispatch maps, not a replacement: a dispatch map answers a
    /// CALL and its rows carry slot tables, this answers <c>Type.GetInterfaces()</c> and its
    /// rows carry nullptr, which is what keeps it out of every dispatch reader (they all
    /// guard on <c>slots != nullptr</c>). Without it a per-element SZArray map reports only
    /// the interfaces <c>SZArrayEnumerable&lt;T&gt;</c> implements and structurally cannot
    /// report <c>ICloneable</c>/<c>IStructuralComparable</c>/<c>IStructuralEquatable</c>,
    /// and an MD array — runtime-interned with no rows at all — reports none.</para>
    ///
    /// <para>Nothing here is per-element, which is why ONE table serves every array in
    /// the program: all six are non-generic, so they say nothing about the element.</para>
    /// </summary>
    private void EmitArrayNongenericItfRows(StringBuilder sb)
    {
        if (_c.ArrayNongenericInterfaces is not { Count: > 0 } itfs)
            return;
        sb.AppendLine("// ---- non-generic array interface rows (relation-only, runtime-installed) ----");
        var entries = itfs
            .Select(itf => $"{{ {TypeInfoRef(itf, "non-generic array interface relation row")}, nullptr }}")
            .ToList();
        sb.AppendLine($"static const Dn2CppInterfaceEntry arr_nongeneric_itfs[] = {{ {string.Join(", ", entries)} }};");
        _arrayNongenericItfRows = ("arr_nongeneric_itfs", entries.Count);
    }

    /// <summary>Emits the multi-dimensional array dispatch table:
    /// one <c>Dn2CppInterfaceEntry</c> per non-generic interface a CLR rank&gt;=2 array
    /// implements (the six of <see cref="Compilation.IsMdArrayMapInterface"/>), each
    /// reached method's slot a thunk that wraps the receiver (passed as <c>this</c>)
    /// into a fresh non-generic <c>MDArrayEnumerable</c> and forwards to the wrapper's
    /// concrete impl. An MD type-info is runtime-interned and carries no rows of its
    /// own, so this table — registered with the runtime by <see cref="EmitInitCalls"/>
    /// — is every rank&gt;=2 array's ONLY dispatch route; one element-agnostic table is
    /// sound because the wrapper reads/writes through the System.Array reflection
    /// surface. An unreached method gets a trap stub that aborts naming the
    /// (receiver, interface, method) triple — NEVER a nullptr slot. The
    /// interfaces are all non-generic, so there are no canonical alias rows (contrast
    /// <see cref="EmitArrayEnumerableMap"/>) and no ref-erasure concern for the wrapper
    /// the thunks hand back: the cursor is dispatched as the non-generic
    /// <c>IEnumerator</c>, ordinary class dispatch on the wrapper's own emitted
    /// type-info.</summary>
    private void EmitMdArrayItfMap(StringBuilder sb)
    {
        if (_c.MdArrayInterfaces is not { } mai)
            return;
        // Defensive, as EmitArrayEnumerableMap: a tree-shaken wrapper/ctor edge must
        // degrade to "no map" (the runtime keeps its loud abort), never to a dangle.
        if (!_emit.Contains(mai.Wrapper) || !_c.Reachable.Contains(mai.Ctor) || mai.Dispatches.Count == 0)
            return;
        sb.AppendLine("// ---- multi-dimensional array interface-dispatch map (runtime-installed) ----");
        string arrCpp = CppTypes.Of(mai.Ctor.Signature.ParameterTypes[0]); // the System.Array C++ type
        // Named trap stubs for unreached slots whose return is an indirectly-returned
        // struct (argument 0 may be the caller's hidden result buffer — same split as
        // the class itables); pooled per emission, all rows live in this one TU.
        var stubs = new Dictionary<string, string>(System.StringComparer.Ordinal);
        var entries = new List<(string Row, string Targets)>();
        int szPrefixCount = 0;
        int i = 0;
        foreach (var disp in mai.Dispatches)
        {
            // Slot table sized to cover every declared method's vtable slot; the
            // default (a row the wiring resolved no impl for) is the argument-free
            // anonymous trap — with no decl there is no return type to decide whether
            // argument 0 is the receiver or a struct-return buffer, so read nothing.
            int slotCount = disp.Methods.Max(m => m.Decl.VtableSlot) + 1;
            var slots = new string[slotCount];
            for (int s = 0; s < slotCount; s++)
                slots[s] = "(const void*)&dn2cpp_itf_slot_missing_anon";
            foreach (var (decl, impl) in disp.Methods)
            {
                if (decl.VtableSlot < 0)
                    continue;
                if (!_c.Reachable.Contains(impl))
                {
                    slots[decl.VtableSlot] = ReceiverIsFirstArg(decl.Signature.ReturnType)
                        ? $"(const void*)&{SlotTrapThunk(decl, vcall: false) ?? "dn2cpp_itf_slot_missing"}"
                        : $"(const void*)&{ArraySlotMissStub(sb, stubs, "mdarrslotmiss_", (SlotDiagnosticName("(rank>=2 array)"), false), disp.Itf, decl)}";
                    continue;
                }
                string retCpp = CppTypes.Of(decl.Signature.ReturnType);
                var ps = decl.Signature.ParameterTypes;
                // The forwarding target's DEFINITION parameter types, as
                // EmitArrayEnumerableMap: the wrapper is non-generic, so decl and impl
                // types agree today and the cast collapses to identity — kept so a
                // widened impl shape can never silently mis-type a forward.
                var implPs = impl.Emittable.Signature.ParameterTypes;
                var pdecls = new List<string> { $"{disp.Itf.CppStructName}* self" };
                var fargs = new List<string> { "w" };
                for (int p = 0; p < ps.Length; p++)
                {
                    string pCpp = CppTypes.Of(ps[p]);
                    pdecls.Add($"{pCpp} p{p}");
                    string implCpp = p < implPs.Length ? CppTypes.Of(implPs[p]) : pCpp;
                    fargs.Add(pCpp == implCpp ? $"p{p}" : $"({implCpp})p{p}");
                }
                string thunk = $"mdarrthunk_{i}_{decl.VtableSlot}";
                sb.AppendLine($"static {retCpp} {thunk}({string.Join(", ", pdecls)}) {{");
                sb.AppendLine($"    {mai.Wrapper.CppStructName}* w = ({mai.Wrapper.CppStructName}*)dn2cpp_alloc(sizeof({mai.Wrapper.CppStructName}));");
                sb.AppendLine($"    ((Dn2CppObject*)w)->type = {TypeInfoRef(mai.Wrapper, "MDArray-enumerable wrapper allocation")};");
                sb.AppendLine($"    {mai.Ctor.Emittable.CppName}(w, ({arrCpp})self);");
                string call = $"{impl.Emittable.CppName}({string.Join(", ", fargs)})";
                sb.AppendLine(retCpp == "void" ? $"    {call};" : $"    return ({retCpp}){call};");
                sb.AppendLine("}");
                slots[decl.VtableSlot] = $"(const void*)&{thunk}";
            }
            sb.AppendLine($"static const void* mdarr_itf_{i}[] = {{ {string.Join(", ", slots)} }};");
            string methods = EmitInterfaceMethodTargets(sb, $"mdarr_itf_methods_{i}", slotCount, disp.Methods, array: true);
            // Keep slots and delegate identities together. Ordinary SZ arrays
            // use only the prefix and retain their existing collection maps.
            var row = InterfaceRow(TypeInfoRef(disp.Itf, "MDArray interface-dispatch map"), $"mdarr_itf_{i}", methods);
            if (Compilation.IsSharedArrayInterface(disp.Itf))
                entries.Insert(szPrefixCount++, row);
            else
                entries.Add(row);
            i++;
        }
        _mdArrayItfMap = (EmitInterfaceTable(sb, "mdarr_itfs", entries), entries.Count, szPrefixCount);
    }

    private readonly Dictionary<MethodInfo, string> _delegateMetadataMethods = new();

    private string EmitInterfaceMethodTargets(StringBuilder sb, string symbol, int slotCount,
        IReadOnlyList<(MethodInfo Decl, MethodInfo Impl)> methods, bool array = false,
        StringBuilder? directMetadataOwner = null)
    {
        if (!_c.ReadsDelegateMethod && !_c.NeedsReflectionDelegateBind)
            return "nullptr";
        var targets = Enumerable.Repeat("{ nullptr, 0 }", slotCount).ToArray();
        bool hasDirectMetadata = false;
        foreach (var (declaration, implementation) in methods)
        {
            if (declaration.VtableSlot < 0 || !_c.Reachable.Contains(implementation))
                continue;
            var target = array ? _c.ArrayInterfaceMetadataTarget(declaration) : implementation;
            if (target is null || SkipsCanonicalMetadata(target.DeclaringClass)
                || !TypeInfoSymbolDefined(target.DeclaringClass.CppTypeInfoName))
                continue;
            int token = target.Handle.IsNil ? 0 : System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(target.Handle);
            string direct = array && _delegateMetadataMethods.TryGetValue(target, out var address)
                ? $", Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({address})" : "";
            hasDirectMetadata |= direct.Length != 0;
            targets[declaration.VtableSlot] = $"{{ {TypeInfoRef(target.DeclaringClass, "interface selected method owner")}, {token}{direct} }}";
        }
        if (targets.Length == 0)
            return "nullptr";
        // Direct handles may point into private method records in the primary unit.
        // Keep these target tables with the records, not the split dispatch maps.
        if (hasDirectMetadata && directMetadataOwner is not null)
        {
            sb.AppendLine($"extern const Dn2CppInterfaceMethodTarget {symbol}[];");
            directMetadataOwner.AppendLine($"extern const Dn2CppInterfaceMethodTarget {symbol}[] = {{ {string.Join(", ", targets)} }};");
        }
        else
            sb.AppendLine($"static const Dn2CppInterfaceMethodTarget {symbol}[] = {{ {string.Join(", ", targets)} }};");
        return symbol;
    }

    /// <summary>Emits String's interface-dispatch rows (one slot table per interface
    /// String implements, wired by <see cref="Compilation.NoteStringInterfaces"/>).
    /// Unlike every other reference type, String has no emitted type-info to carry
    /// them — the generated init prologue registers the rows onto the runtime's
    /// <c>dn2cpp_string_type</c> instead. Slot conventions match the per-class
    /// tables: a reachable impl's function pointer (String impls take the
    /// <c>Dn2CppString*</c> receiver directly), nullptr for a never-dispatched slot —
    /// the row's presence alone makes <c>is</c>/<c>castclass</c> succeed. Canonical
    /// alias rows mirror the per-class/array maps so a shared body's resolve against
    /// the canonical handle dispatches on a string receiver too.</summary>
    private void EmitStringInterfaceMap(StringBuilder sb)
    {
        if (_c.StringInterfaces is not { } si || si.Dispatches.Count == 0)
            return;
        sb.AppendLine("// ---- String interface-dispatch map (installed onto dn2cpp_string_type at init) ----");
        var entries = new List<(string Row, string Targets)>();
        int i = 0;
        foreach (var disp in si.Dispatches)
        {
            if (!_emit.Contains(disp.Itf))
            {
                i++;
                continue;
            }
            int slotCount = disp.Methods.Max(m => m.Decl.VtableSlot) + 1;
            var slots = new string[slotCount];
            for (int s = 0; s < slotCount; s++)
                slots[s] = "nullptr";
            foreach (var (decl, impl) in disp.Methods)
            {
                if (!_c.Reachable.Contains(impl))
                    continue;
                slots[decl.VtableSlot] = $"(const void*)&{impl.Emittable.CppName}";
            }
            sb.AppendLine($"static const void* str_itf_{i}[] = {{ {string.Join(", ", slots)} }};");
            string methods = EmitInterfaceMethodTargets(sb, $"str_itf_methods_{i}", slotCount, disp.Methods);
            entries.Add(InterfaceRow(TypeInfoRef(disp.Itf, "String interface-dispatch map"), $"str_itf_{i}", methods));
            NoteRuntimeMapInterface(CoreIntrinsics.RuntimeTypeInfoSymbol("System.String")!, disp.Itf);
            if (_c.SharedGenericsEnabled && _c.CanonicalInterfaceOf(disp.Itf) is { } citf && HasCanonicalAliasRows(citf))
                entries.Add(InterfaceRow(TypeInfoRef(citf, "String interface-dispatch map (canonical alias row)"), $"str_itf_{i}", methods));
            i++;
        }
        if (entries.Count == 0)
            return;
        _stringItfMap = (EmitInterfaceTable(sb, "str_itfs", entries), entries.Count);
    }

    /// <summary>The emitted boxed-enum interface-map symbol + row count, or null when
    /// the program never coerces/casts an enum toward System.Enum's CLR interfaces
    /// (then no boxed enum can be interface-dispatched). Consumed by
    /// <see cref="EmitInitCalls"/>, which installs it onto the runtime-owned
    /// <c>dn2cpp_enum_type</c> (<c>dn2cpp_enum_set_interfaces</c>) before any
    /// managed code runs. Set by <see cref="EmitEnumInterfaceMap"/>.</summary>
    private (string Sym, int Count)? _enumItfMap;

    /// <summary>Emits the boxed-enum interface-dispatch rows (one slot table per
    /// interface System.Enum implements, wired by
    /// <see cref="Compilation.NoteEnumInterfaces"/>). A per-enum emitted type-info
    /// deliberately carries no rows — its base IS the runtime-owned
    /// <c>dn2cpp_enum_type</c> and <c>dn2cpp_resolve_interface_walk</c> consults the
    /// base chain — so ONE map installed there by the generated init prologue serves
    /// every enum, the same wiring as <see cref="EmitStringInterfaceMap"/> and at the
    /// same program-constant cost. Slot conventions: a reachable impl's function
    /// pointer (System.Enum is modeled as a reference type, so its impls take the box
    /// pointer directly — no unboxing thunks); an unreached impl degrades to the
    /// dispatch TRAP, never nullptr — this table is handed to dispatch sites, and a
    /// hole must abort by name rather than jump through 0. The one
    /// slot that is never an impl is ISpanFormattable.TryFormat, cut by
    /// CvEnumTryFormat and routed here to the runtime's own boxed-enum formatter. The four
    /// interfaces are non-generic, so there are no canonical alias rows (contrast
    /// the string map).</summary>
    private void EmitEnumInterfaceMap(StringBuilder sb)
    {
        if (_c.EnumInterfaces is not { } ei || ei.Dispatches.Count == 0)
            return;
        sb.AppendLine("// ---- boxed-enum interface-dispatch map (installed onto dn2cpp_enum_type at init) ----");
        // Named trap stubs for unreached slots whose return is an indirectly-returned
        // struct (argument 0 may be the caller's hidden result buffer — same split as
        // the class itables); pooled per emission, all rows live in this one TU.
        var stubs = new Dictionary<string, string>(System.StringComparer.Ordinal);
        var entries = new List<string>();
        int i = 0;
        foreach (var disp in ei.Dispatches)
        {
            if (!_emit.Contains(disp.Itf))
            {
                i++;
                continue;
            }
            int slotCount = disp.Methods.Max(m => m.Decl.VtableSlot) + 1;
            var slots = new string[slotCount];
            for (int s = 0; s < slotCount; s++)
                slots[s] = "(const void*)&dn2cpp_itf_slot_missing_anon";
            foreach (var (decl, impl) in disp.Methods)
            {
                // The boxed mouth of CoreIntrinsics.CvEnumTryFormat's cut: the impl's real
                // IL reaches an InternalCall, so it is never in the tree, and the trap below
                // aborted the process where .NET prints "Monday". The runtime slot formats
                // through the same dn2cpp_enum_format the IFormattable mouth reaches, so the
                // two cannot answer differently.
                if (CoreIntrinsics.CvEnumTryFormat.Matches(impl.DeclaringClass.FullName, impl.Name))
                {
                    slots[decl.VtableSlot] = "(const void*)&dn2cpp_enum_box_try_format";
                    continue;
                }
                if (!_c.Reachable.Contains(impl))
                {
                    slots[decl.VtableSlot] = ReceiverIsFirstArg(decl.Signature.ReturnType)
                        ? $"(const void*)&{SlotTrapThunk(decl, vcall: false) ?? "dn2cpp_itf_slot_missing"}"
                        : $"(const void*)&{ArraySlotMissStub(sb, stubs, "enumslotmiss_", (SlotDiagnosticName("System.Enum"), false), disp.Itf, decl)}";
                    continue;
                }
                slots[decl.VtableSlot] = $"(const void*)&{impl.Emittable.CppName}";
            }
            sb.AppendLine($"static const void* enum_itf_{i}[] = {{ {string.Join(", ", slots)} }};");
            entries.Add($"{{ {TypeInfoRef(disp.Itf, "Enum interface-dispatch map")}, enum_itf_{i} }}");
            i++;
        }
        if (entries.Count == 0)
            return;
        sb.AppendLine($"static const Dn2CppInterfaceEntry enum_itfs[] = {{ {string.Join(", ", entries)} }};");
        _enumItfMap = ("enum_itfs", entries.Count);
    }

    /// <summary>The emitted intrinsic-type interface maps, in
    /// <see cref="Compilation.IntrinsicInterfaceRows"/> order: the runtime type-info to
    /// install onto, the map symbol and its row count. Empty when the program mints none
    /// of the intrinsics, or emits none of their interfaces' type-infos. Consumed by
    /// <see cref="EmitInitCalls"/>, which installs each map
    /// (<c>dn2cpp_intrinsic_set_interfaces</c>) before any managed code runs.</summary>
    private readonly List<(string TypeInfoSym, string Sym, int Count)> _intrinsicItfMaps = [];

    /// <summary>Emits one interface-dispatch map per instantiated intrinsic
    /// (<see cref="Compilation.NoteIntrinsicInterfaces"/>): the row's thunk at the
    /// interface declaration's slot, so
    /// the interface mouth — <c>using (…)</c>, an interface-typed local, a cast — reaches
    /// the same disposal the direct intrinsic call takes. The thunk is a function of the
    /// interface method's exact shape rather than a pointer to the runtime helper: the
    /// dispatch site casts the slot to <c>void Dispose()</c> and e.g.
    /// <c>dn2cpp_timer_dispose</c> returns int32_t, which through a <c>void</c> fnptr is
    /// a wasm signature trap. A row is emitted only when its interface's type-info is in
    /// the emit set — without one, nothing can dispatch through the interface and no map
    /// is installed. The interfaces here are non-generic, so there is no canonical alias
    /// row (contrast <see cref="EmitStringInterfaceMap"/>).</summary>
    private void EmitIntrinsicInterfaceMaps(StringBuilder sb)
    {
        // A row whose slot the loaded framework spells differently is fatal only here,
        // where the emit set is known: minting the intrinsic without ever dispatching
        // through the interface installs nothing, so nothing can trap.
        foreach (var mismatch in _c.IntrinsicInterfaceMismatches)
            if (_emit.Contains(mismatch.Itf))
                throw new NotSupportedException(mismatch.Message);
        var infos = new List<Compilation.IntrinsicInterfaceInfo>();
        foreach (var info in _c.IntrinsicInterfaces)
        {
            if (_emit.Contains(info.Itf))
                infos.Add(info);
        }
        if (infos.Count == 0)
            return;
        sb.AppendLine("// ---- intrinsic-type interface-dispatch maps (installed at init) ----");
        int thunk = 0;
        // dn2cpp_intrinsic_set_interfaces REPLACES the type-info's interface list, so one
        // type-info may get exactly one map: the run-length scan below requires the rows of
        // one intrinsic to be adjacent, and a second run for the same type-info would drop
        // the first run's interfaces with no error anywhere.
        var mapped = new HashSet<string>(StringComparer.Ordinal);
        for (int begin = 0; begin < infos.Count;)
        {
            string typeInfoSym = infos[begin].Row.TypeInfoSym;
            if (!mapped.Add(typeInfoSym))
                throw new InvalidOperationException(
                    $"intrinsic interface rows for {typeInfoSym} are not adjacent in "
                    + "Compilation.IntrinsicInterfaceRows; the second group's map would "
                    + "replace the first's.");
            var entries = new List<string>();
            int end = begin;
            while (end < infos.Count && infos[end].Row.TypeInfoSym == typeInfoSym)
            {
                var info = infos[end];
                var row = info.Row;
                sb.AppendLine($"// {row.IntrinsicName} : {row.ItfNamespace}.{row.ItfName}");
                string thunkBody = row.ThunkKind switch
                {
                    Compilation.IntrinsicInterfaceThunkKind.TimerDispose =>
                        $"static void {row.ThunkSym}(Dn2CppObject* o) {{ dn2cpp_timer_dispose(o); }}",
                    Compilation.IntrinsicInterfaceThunkKind.MappedFileDispose =>
                        $"static void {row.ThunkSym}(Dn2CppObject* o) {{ dn2cpp_mmap_file_dispose((Dn2CppMappedFile*)o); }}",
                    Compilation.IntrinsicInterfaceThunkKind.MappedViewDispose =>
                        $"static void {row.ThunkSym}(Dn2CppObject* o) {{ dn2cpp_mmap_view_object_dispose((Dn2CppMappedViewObject*)o); }}",
                    Compilation.IntrinsicInterfaceThunkKind.NoopDispose =>
                        $"static void {row.ThunkSym}(Dn2CppObject* o) {{ (void)o; }}",
                    Compilation.IntrinsicInterfaceThunkKind.BlockingCollectionDispose =>
                        $"static void {row.ThunkSym}(Dn2CppObject* o) {{ dn2cpp_blockingcoll_dispose(o); }}",
                    // The direct Dispose lowerings of the same types, so the two mouths
                    // cannot disagree.
                    Compilation.IntrinsicInterfaceThunkKind.CtsDispose =>
                        $"static void {row.ThunkSym}(Dn2CppObject* o) {{ dn2cpp_cts_dispose((Dn2CppCancelSource*)o); }}",
                    Compilation.IntrinsicInterfaceThunkKind.WaitHandleDispose =>
                        $"static void {row.ThunkSym}(Dn2CppObject* o) {{ dn2cpp_waithandle_close(o); }}",
                    Compilation.IntrinsicInterfaceThunkKind.SafeWaitHandleDispose =>
                        $"static void {row.ThunkSym}(Dn2CppObject* o) {{ dn2cpp_safewaithandle_close(o); }}",
                    Compilation.IntrinsicInterfaceThunkKind.TaskDispose =>
                        $"static void {row.ThunkSym}(Dn2CppObject* o) {{ dn2cpp_task_dispose((Dn2CppTask*)o); }}",
                    Compilation.IntrinsicInterfaceThunkKind.TimerChange =>
                        $"static int32_t {row.ThunkSym}(Dn2CppObject* o, Dn2CppTimeSpan due, Dn2CppTimeSpan period) " +
                        "{ int64_t d = (int64_t)dn2cpp_timespan_total(due, 10000LL); " +
                        "int64_t p = (int64_t)dn2cpp_timespan_total(period, 10000LL); " +
                        "dn2cpp_timer_require_span(d, p); return dn2cpp_timer_change(o, d, p); }",
                    Compilation.IntrinsicInterfaceThunkKind.TimerDisposeAsync =>
                        $"static Dn2CppTaskAwaiter {row.ThunkSym}(Dn2CppObject* o) " +
                        "{ dn2cpp_timer_dispose(o); return Dn2CppTaskAwaiter{ nullptr }; }",
                    _ => throw new InvalidOperationException(
                        $"unknown intrinsic interface thunk kind {row.ThunkKind}"),
                };
                sb.AppendLine(thunkBody);
                int slot = info.SlotDecl.VtableSlot >= 0 ? info.SlotDecl.VtableSlot : 0;
                var slots = new string[slot + 1];
                for (int s = 0; s < slot; s++)
                    slots[s] = "nullptr";
                // Reuse the address-taken wrapper so class and interface delegates bind
                // the same callable as the direct disposal lowering.
                string callable = info.Target is { } target
                    && ((row.ThunkKind is Compilation.IntrinsicInterfaceThunkKind.WaitHandleDispose
                            or Compilation.IntrinsicInterfaceThunkKind.TaskDispose)
                        && _c.IntrinsicFtnTargets.Contains(target.Emittable)
                        || row.ThunkKind == Compilation.IntrinsicInterfaceThunkKind.SafeWaitHandleDispose
                            && _c.Reachable.Contains(target.Emittable))
                    ? target.Emittable.CppName : row.ThunkSym;
                slots[slot] = $"(const void*)&{callable}";
                sb.AppendLine($"static const void* intr_itf_{thunk}[] = {{ {string.Join(", ", slots)} }};");
                entries.Add($"{{ {TypeInfoRef(info.Itf, "intrinsic-type interface-dispatch map")}, intr_itf_{thunk} }}");
                NoteRuntimeMapInterface("&" + typeInfoSym, info.Itf);
                thunk++;
                end++;
            }
            string mapSym = $"intr_itfs_{_intrinsicItfMaps.Count}";
            sb.AppendLine($"static const Dn2CppInterfaceEntry {mapSym}[] = {{ {string.Join(", ", entries)} }};");
            _intrinsicItfMaps.Add((typeInfoSym, mapSym, entries.Count));
            begin = end;
        }
    }

    /// <summary>The interfaces the String and intrinsic dispatch maps carry, by the handle
    /// each map is installed onto, so a relation row never repeats a map row.</summary>
    private readonly Dictionary<string, HashSet<ClassInfo>> _runtimeMapItfs = new(StringComparer.Ordinal);

    private void NoteRuntimeMapInterface(string handle, ClassInfo itf)
    {
        if (!_runtimeMapItfs.TryGetValue(handle, out var itfs))
            _runtimeMapItfs[handle] = itfs = new HashSet<ClassInfo>();
        itfs.Add(itf);
    }

    /// <summary>The relation row set array + its set count, or null when no type-info
    /// without a dispatch table has a relation this image can name. Installed by
    /// <see cref="EmitInitCalls"/>; file-local to the primary Data TU the init prologue
    /// lands in, like the intrinsic maps.</summary>
    private (string Sym, int Count)? _relationRowSets;

    /// <summary>Whether a relation the image states — an interface row or a corrected
    /// base — may name <paramref name="c"/>: only when this emission defines its
    /// type-info. Relations are filtered by it, never force-emitted, so an answer is a
    /// subset of .NET's and nothing names an undefined symbol.</summary>
    private bool RelationRowDefined(ClassInfo c) => TypeInfoSymbolDefined(c.CppTypeInfoName);

    /// <summary>The intrinsic-shaped classes whose emitted ti_ is their only type-info, in
    /// class-loop order. Their own tables stay empty, so
    /// <see cref="EmitRelationRows"/> states their relations.</summary>
    private readonly List<ClassInfo> _intrinsicShellRelations = [];

    /// <summary>Whether an intrinsic shell's relation row can name a defined type-info.</summary>
    private bool IntrinsicShellRelation(ClassInfo itf) =>
        RelationRowDefined(itf);

    /// <summary>Emits, as relation-only rows the init prologue installs, the CLR interface
    /// relations of the type-infos whose own tables cannot carry dispatch slots for them:
    /// the runtime-held handles, then the intrinsic shells. A handle answers for its
    /// representative class: that class's interface closure, filtered by
    /// <see cref="RelationRowDefined"/>, minus what the handle's own dispatch map carries.
    /// A handle bound in this image takes none, since its bind copies the emitted rows
    /// in.</summary>
    private void EmitRelationRows(StringBuilder sb)
    {
        var sets = new List<string>();
        // Byte-identical row tables are one table: every unbound exception stub states
        // the same relations.
        var tables = new Dictionary<string, string>(StringComparer.Ordinal);
        void AddSet(string type, List<string> rows)
        {
            if (sets.Count == 0)
                sb.AppendLine("// ---- relation rows of type-infos without dispatch tables (installed at init) ----");
            string init = string.Join(", ", rows);
            if (!tables.TryGetValue(init, out var sym))
            {
                sym = $"rel_itfs_{tables.Count}";
                sb.AppendLine($"static const Dn2CppInterfaceEntry {sym}[] = {{ {init} }};");
                tables[init] = sym;
            }
            sets.Add($"{{ {type}, {sym}, {rows.Count} }}");
        }
        foreach (var (handle, cls) in UnboundRuntimeHandles())
        {
            _runtimeMapItfs.TryGetValue(handle, out var mapped);
            var rows = new List<string>();
            foreach (var itf in ClrInterfaceClosure(cls))
                if (RelationRowDefined(itf) && (mapped is null || !mapped.Contains(itf)))
                    rows.Add($"{{ {TypeInfoRef(itf, "runtime-held type-info relation row")}, nullptr }}");
            if (rows.Count > 0)
                AddSet(handle, rows);
        }
        foreach (var shell in _intrinsicShellRelations)
        {
            var rows = new List<string>();
            foreach (var itf in ClrInterfaceClosure(shell))
                if (IntrinsicShellRelation(itf))
                    rows.Add($"{{ {TypeInfoRef(itf, "intrinsic shell relation row")}, nullptr }}");
            if (rows.Count > 0)
                AddSet(TypeInfoRef(shell, "intrinsic shell relation row set"), rows);
        }
        if (sets.Count == 0)
            return;
        sb.AppendLine($"static const Dn2CppRelationRows rel_itf_sets[] = {{ {string.Join(", ", sets)} }};");
        _relationRowSets = ("rel_itf_sets", sets.Count);
    }

    /// <summary>The runtime-held handles whose CLR facts the image states, each with its
    /// <see cref="RelationRepresentative"/>, in ordinal handle order. Object, Enum,
    /// interfaces and generic types take none, nor does a handle bound in this image: its
    /// bind copies the emitted metadata, rows and base included, into the handle.</summary>
    private List<(string Handle, ClassInfo Cls)> UnboundRuntimeHandles()
    {
        var namesByHandle = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (name, handle) in CoreIntrinsics.RuntimeTypeInfoRows())
        {
            if (!namesByHandle.TryGetValue(handle, out var names))
                namesByHandle[handle] = names = new List<string>();
            names.Add(name);
        }
        var handles = new List<string>(namesByHandle.Keys);
        handles.Sort(StringComparer.Ordinal);
        var admitted = new List<(string Handle, ClassInfo Cls)>();
        foreach (string handle in handles)
            if (RelationRepresentative(namesByHandle[handle]) is { } cls
                && CoreIntrinsics.RuntimeTypeInfoSymbol(cls) == handle
                && !cls.IsInterface && cls.GenericArity == 0 && !_typeBinds.Contains(cls)
                && cls.FullName is not ("System.Object" or "System.Enum"))
                admitted.Add((handle, cls));
        return admitted;
    }

    /// <summary>The base corrections of runtime-held handles, as (handle, ancestor
    /// type-info reference), in <see cref="UnboundRuntimeHandles"/> order. Installed by
    /// <see cref="EmitInitCalls"/> (<c>dn2cpp_intrinsic_set_base</c>).</summary>
    private readonly List<(string Handle, string BaseRef)> _runtimeHandleBases = [];
    private readonly List<string> _runtimeHandleObjectRows = [];
    private (string Sym, int Count)? _objectVirtualInheritance;
    private (string Sym, int Count)? _delegateMethodCatalog;
    private readonly Dictionary<string, MethodInfo> _namedRuntimeMethodRows = new(StringComparer.Ordinal);
    private string? _dateOnlyDeconstructRow;
    private string? _resourceManagerDefaultTypeRow;
    private string? _cultureCompareInfoRow;
    private string? _taskMarkStartedRow;
    private readonly string?[] _taskPrivateRows = new string?[4];
    private readonly string?[] _taskSchedulerRows = new string?[2];
    private readonly List<string> _runtimeObjectMetadata = new();
    private (string Methods, string Props, int PropertyCount)? _schedulerIdentityMetadata;
    private readonly List<(string Assembly, string Getter, string Property)> _assemblyCollectibilityMetadata = new();
    private (string Sym, int Count)? _namedRuntimePropertyTables;
    private (string Sym, int Count)? _unlistedMembers;
    private (string Sym, int Count)? _inheritedObjectMembers;
    private string? _cultureNameValidatorRow;
    private string? _stringRawByteReferenceRow;
    private string? _stringNullTerminatedLengthRow;
    private string? _dateTimeTryAddTicksRow;
    private string? _dateTimeTryCreateRow;
    private string? _dateTimeLocalConstructorRow;
    private string? _threadNameChangedRow;
    private string? _lockShouldStopPreemptingWaitersRow;
    private string? _lockResetWaiterStartTimeRow;
    private string? _lockRecordWaiterStartTimeRow;
    private string? _semaphoreCreateAsyncWaiterRow;
    private string? _semaphoreRemoveAsyncWaiterRow;
    private (string Sym, int Count)? _delegateInterfaceTargets;

    /// <summary>Records the base of each unbound reference-type runtime handle whose
    /// hand-written chain skips a CLR ancestor this image materializes: the nearest one
    /// before the next ancestor that has a runtime handle. The hand-written base names that
    /// next ancestor, so the spliced one keeps the chain. An exception handle's skipped
    /// ancestors are all defined (<see cref="NoteRuntimeExceptionAncestors"/>), so its chain
    /// is .NET's; any other handle whose skipped ancestors the image never defines keeps
    /// its chain.</summary>
    private void NoteRuntimeHandleBases()
    {
        foreach (var (handle, cls) in UnboundRuntimeHandles())
        {
            if (cls.IsValueType)
                continue;
            // An unbound exception with no declared Object-family member cannot hide
            // one behind a missing row. Audit raw metadata, without decoding members.
            if (cls.FullName != "System.Exception"
                && CoreIntrinsics.RuntimeExceptionTypeInfo(cls.FullName) is not null
                && _c.KeepsReflectionMetadata(cls))
            {
                bool declaresObjectMember = false;
                var reader = cls.Module.Reader;
                foreach (var method in reader.GetTypeDefinition(cls.Handle).GetMethods())
                    if (CoreIntrinsics.IsObjectMemberRowName(reader.GetString(reader.GetMethodDefinition(method).Name)))
                        declaresObjectMember = true;
                if (!declaresObjectMember)
                    _runtimeHandleObjectRows.Add(handle);
            }
            for (var a = cls.BaseClass; a is not null; a = a.BaseClass)
            {
                if (CoreIntrinsics.RuntimeTypeInfoSymbol(a) is not null)
                    break;
                if (RelationRowDefined(a))
                {
                    _runtimeHandleBases.Add((handle, TypeInfoRef(a, "runtime-held type-info base")));
                    break;
                }
            }
        }
    }

    /// <summary>References, for their type-info alone, every CLR ancestor a runtime-held
    /// exception handle's hand-written chain skips (SystemException, MemberAccessException,
    /// MissingMemberException, ExternalException). An instance the runtime raises carries
    /// the handle whatever the program names, and <c>GetType().BaseType</c> walks its chain,
    /// so the ancestors <see cref="NoteRuntimeHandleBases"/> splices back must exist even
    /// where nothing else names them. Runs before the opaque pass that emits
    /// them.</summary>
    private void NoteRuntimeExceptionAncestors()
    {
        foreach (var (name, _) in CoreIntrinsics.RuntimeTypeInfoRows())
        {
            if (CoreIntrinsics.RuntimeExceptionTypeInfo(name) is null
                || _c.FindClassByFullName(name) is not { } cls)
                continue;
            for (var a = cls.BaseClass; a is not null && CoreIntrinsics.RuntimeTypeInfoSymbol(a) is null;
                 a = a.BaseClass)
                _c.NoteTypeIdentityClosure(TypeDesc.MakeClass(a), keepSeed: false);
        }
    }

    /// <summary>The class a runtime handle states relations for: among the CLR names it
    /// models that load, the one each of the others derives from, whose relations hold for
    /// all of them. Null when none is.</summary>
    private ClassInfo? RelationRepresentative(List<string> names)
    {
        var loaded = new List<ClassInfo>();
        foreach (string name in names)
        {
            var cls = _c.FindClassByFullName(name);
            if (cls is not null && CoreIntrinsicTypeMaps.RuntimeImplementationCppType(name) is not null
                && CoreIntrinsics.RuntimeTypeInfoSymbol(cls) is null)
                cls = _c.Classes.FirstOrDefault(c => c.FullName == name && CoreIntrinsics.RuntimeTypeInfoSymbol(c) is not null);
            if (cls is not null)
                loaded.Add(cls);
        }
        foreach (var candidate in loaded)
        {
            bool root = true;
            foreach (var other in loaded)
                if (!Compilation.DerivesFromOrIs(other, candidate))
                    root = false;
            if (root)
                return candidate;
        }
        return null;
    }

    /// <summary>Every CLR interface <paramref name="cls"/> implements: the lists of its base
    /// chain in metadata order, then each interface's own bases, deduplicated.</summary>
    private static List<ClassInfo> ClrInterfaceClosure(ClassInfo cls)
    {
        var closure = new List<ClassInfo>();
        var seen = new HashSet<ClassInfo>();
        for (var c = cls; c is not null; c = c.BaseClass)
            foreach (var itf in c.Interfaces)
                if (seen.Add(itf))
                    closure.Add(itf);
        for (int i = 0; i < closure.Count; i++)
            foreach (var sup in closure[i].Interfaces)
                if (seen.Add(sup))
                    closure.Add(sup);
        return closure;
    }

    /// <summary>Per-element array type-infos: one <c>ti_arr_&lt;T&gt;</c> per
    /// SZArray element type reached via <c>newarr</c>/<c>typeof(T[])</c>, carrying
    /// DN2CPP_TF_ARRAY, the element's type-info (elementType — backs GetElementType) and
    /// rank 1. Its row is found by element and rank when resolving Type.GetType("T[]").
    /// When an array of T is cast to
    /// <c>IEnumerable&lt;T&gt;</c> at runtime, the type-info also gets a real
    /// interface-dispatch map whose <c>GetEnumerator</c> wraps the array into the
    /// <c>SZArrayEnumerable&lt;T&gt;</c> enumerator — so the cast/foreach resolve on the
    /// array itself (the precise per-element identity makes this sound).</summary>
    private void EmitArrayTypeInfos(CppOutput output, HashSet<ClassInfo> emittedEnums)
    {
        if (_c.ArrayElementTypes.Count == 0 && _c.MdArrayTypes.Count == 0)
            return;
        output.Data.AppendLine("// ---- per-element array type-infos ----");
        // Intern only within a TU: dispatch never compares slot-table addresses.
        var arrItfPools = new Dictionary<string, string>(System.StringComparer.Ordinal);
        // Named trap stubs for unreached dispatch-table slots (see EmitArrayEnumerableMap);
        // pooled alongside the TU-local slot tables.
        var arrSlotStubs = new Dictionary<string, string>(System.StringComparer.Ordinal);
        // elementType for an entry representing element[]: the element's own ti_, or — for
        // a jagged element (itself an array) — the inner array's ti_arr_/ti_md_ handle
        // (the recursion in NoteArrayElementType guarantees it was emitted).
        string ElemTi(TypeDesc element) =>
            element.Kind == TypeKind.SZArray
                ? "&ti_arr_" + Compilation.ArrayElemMangle(element.Element!)
                : element.Kind == TypeKind.MDArray
                ? "&ti_md_" + Compilation.ArrayElemMangle(element)
                : FieldTypeInfoExpr(element, emittedEnums);
        // Static MD-array type-infos: one ti_md_<T> per noted MD identity, the linkable
        // constant that constructed generic arguments and nested array elements name. Shape matches
        // dn2cpp_array_ti's fabricated identity (ARRAY|SEALED, real elementType and rank, no
        // rows — MD dispatch is the shared rank-keyed table); the registry row
        // makes the interner answer THIS handle for every `new T[,]` of the shape,
        // so the static symbol and the interned
        // identity stay one.
        foreach (var (key, md) in _c.MdArrayTypes.OrderBy(kv => kv.Key, System.StringComparer.Ordinal))
        {
            var sb = output.BeginDataBlock();
            string elemTi = ElemTi(md.Element!);
            string? clr = UseStructuralTypeNames && elemTi != UnresolvedReflectionType ? null : ArrayClrName(md);
            DeclareLateArrayHandles(output, "md_" + key);
            EmitTypeInfo(sb, $"ti_md_{key}", new TypeMetadata {
                Native = _c.UsesNativeReflectionMetadata(md),
                Name = clr, Flags = "DN2CPP_TF_ARRAY | DN2CPP_TF_SEALED"
                    + (md.Rank == 1 ? " | DN2CPP_TF_NON_SZ_ARRAY" : ""),
                ElementType = elemTi, ArrayRank = md.Rank, TypeObjectOwner = "&ti_md_" + key,
            });
            if (clr is null)
                _structuralArrayTypeRefs.Add("&ti_md_" + key);
            else
                _arrayTypeSyms[clr] = "&ti_md_" + key;
        }
        foreach (var (key, element) in _c.ArrayElementTypes.OrderBy(kv => kv.Key, System.StringComparer.Ordinal))
        {
            if (output.DataWillRoll)
            {
                arrItfPools.Clear();
                arrSlotStubs.Clear();
            }
            var sb = output.BeginDataBlock();
            string sym = "ti_arr_" + key;
            string elemTi = ElemTi(element);
            string? clrName = UseStructuralTypeNames && elemTi != UnresolvedReflectionType
                ? null : ArrayClrName(element) + "[]";
            DeclareLateArrayHandles(output, "arr_" + key);
            // SZArray interface dispatch map: wired only when an array of this
            // element is actually used as a collection interface at runtime AND the wrapper
            // resolved. Carries the full CLR SZArray interface set (IEnumerable<T>/ICollection
            // <T>/IList<T>/IReadOnly{List,Collection}<T> + non-generic IEnumerable/ICollection/
            // IList), normally forwarding through a fresh SZArrayEnumerable<T>.
            string itfsExpr = "nullptr", itfCount = "0";
            if (_c.ArrayEnumerableElementTypes.TryGetValue(key, out var aei)
                && EmitArrayEnumerableMap(sb, key, aei, arrItfPools, arrSlotStubs, -output.DataChunks,
                    output.SplitData && IsReferenceFallbackArray(aei), output.SplitData ? output.Data : null) is { } map)
            {
                itfsExpr = map.Sym;
                itfCount = map.Count.ToString();
                // The object-element map doubles as the runtime's shared reference-element
                // fallback dispatch table: EmitInitCalls registers it
                // (dn2cpp_array_set_ref_fallback_interfaces) so ANY reference-element
                // rank-1 array can service a collection-interface call it was reached
                // into through `object`, with no per-element map of its own.
                if (IsReferenceFallbackArray(aei))
                    _arrayRefFallbackItfMap = (map.Sym, map.Count);
            }
            else if (_c.ArrayGenericItfRowElements.TryGetValue(key, out var rowItfs))
            {
                // Relation-only rows for an element the eager value loop skipped: nullptr
                // slot tables, so every dispatch reader skips them and the loud dispatch
                // abort stays; only the enumerating reflection readers report them.
                var rows = rowItfs.Select(itf =>
                    $"{{ {TypeInfoRef(itf, "SZArray generic-interface relation row")}, nullptr }}");
                sb.AppendLine($"static const Dn2CppInterfaceEntry arrgenitf_{key}[] = {{ {string.Join(", ", rows)} }};");
                itfsExpr = "arrgenitf_" + key;
                itfCount = rowItfs.Count.ToString();
            }
            // name, base, instanceSize, vtable, interfaces, interfaceCount, tostring,
            // gethashcode, equals, flags(ARRAY), then the 18 metadata table slots (0),
            // then the trailing elementType / arrayRank.
            EmitTypeInfo(sb, sym, new TypeMetadata {
                Native = _c.UsesNativeReflectionMetadata(TypeDesc.MakeSZArray(element)),
                Name = clrName, Interfaces = itfsExpr, InterfaceCount = int.Parse(itfCount),
                Flags = "DN2CPP_TF_ARRAY | DN2CPP_TF_SEALED", ElementType = elemTi, ArrayRank = 1, TypeObjectOwner = "&" + sym,
            });
            if (clrName is null)
                _structuralArrayTypeRefs.Add("&" + sym);
            else
                _arrayTypeSyms[clrName] = "&" + sym;
        }
    }

    private void DeclareLateArrayHandles(CppOutput output, string suffix)
    {
        if (!output.SplitData || TypeInfoSymbolDefined("ti_" + suffix))
            return;
        // The type-name registry still names late arrays. Don't broaden the earlier
        // declaration snapshot used to decide which reflected members may name them.
        output.Header.AppendLine($"extern const Dn2CppTypeInfo ti_{suffix};");
    }

    private static bool IsReferenceFallbackArray(Compilation.ArrayEnumerableInfo info) =>
        info.Elem is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object };

    /// <summary>Emits an array's SZArray interface-dispatch table: one
    /// <c>Dn2CppInterfaceEntry</c> per interface the array implements (IEnumerable&lt;T&gt;/
    /// ICollection&lt;T&gt;/IList&lt;T&gt;/IReadOnly{List,Collection}&lt;T&gt; + non-generic
    /// IEnumerable/ICollection/IList). Each reached interface method gets a thunk that wraps
    /// the array (passed as <c>this</c>) into a fresh <c>SZArrayEnumerable&lt;T&gt;</c> and
    /// forwards to the wrapper's concrete impl (size-changing members throw there, matching a
    /// fixed-size array). An unreached method gets a trap stub that aborts naming the
    /// (array, interface, method) triple — NEVER a nullptr slot: these tables are served
    /// beyond their own element by the fallback/canonical-alias dispatch, so a hole the
    /// reach closure missed must fail loudly at the call, not jump through null.
    /// The entry's presence still makes <c>is</c>/<c>castclass</c> succeed.
    /// Returns the entry-array symbol + count, or null if the wrapper/ctor were not
    /// emitted (defensive — then the array keeps no map).
    /// </summary>
    private (string Sym, int Count)? EmitArrayEnumerableMap(StringBuilder sb, string key, Compilation.ArrayEnumerableInfo aei,
        Dictionary<string, string> arrItfPools, Dictionary<string, string> arrSlotStubs, int reportUnit, bool externalMap,
        StringBuilder? directMetadataOwner)
    {
        if (!_emit.Contains(aei.Szae) || !_c.Reachable.Contains(aei.Ctor) || aei.Dispatches.Count == 0)
            return null;
        bool canShareCount = !_hotUpdateBase && !_c.TakesSZArrayCountSlotAddress
            && CanSkipSZArrayCountBody(aei.Ctor);
        string arrCpp = CppTypes.Of(aei.Ctor.Signature.ParameterTypes[0]); // T[] C++ type
        var owner = UseStructuralTypeNames
            ? ("&ti_arr_" + key, true) : (SlotDiagnosticName(ArrayClrName(aei.Elem) + "[]"), false);
        var entries = new List<(string Row, string Targets)>();
        int i = 0;
        foreach (var disp in aei.Dispatches)
        {
            // Slot table sized to cover every declared method's vtable slot (so any dispatch
            // index is valid); reached methods get a wrap-and-forward thunk, the rest a trap.
            // The default (a row BuildArrayItfDispatches resolved no impl for) is the
            // argument-free anonymous trap — with no decl there is no return type to
            // decide whether argument 0 is the receiver or a struct-return buffer, so
            // read nothing (same reasoning as the class-itable named stub).
            int slotCount = disp.Methods.Max(m => m.Decl.VtableSlot) + 1;
            var slots = new string[slotCount];
            for (int s = 0; s < slotCount; s++)
                slots[s] = "(const void*)&dn2cpp_itf_slot_missing_anon";
            foreach (var (decl, impl) in disp.Methods)
            {
                if (decl.VtableSlot < 0)
                    continue;
                if (!_c.Reachable.Contains(impl))
                {
                    // Same receiver-readable / struct-return split as the class itables
                    // (TypeMetadataEmitter): a receiver-readable slot enters the shared
                    // receiver-naming trap through a per-signature thunk; a
                    // struct-returning slot's descriptor is baked into a named stub.
                    slots[decl.VtableSlot] = ReceiverIsFirstArg(decl.Signature.ReturnType)
                        ? $"(const void*)&{SlotTrapThunk(decl, vcall: false) ?? "dn2cpp_itf_slot_missing"}"
                        : $"(const void*)&{ArraySlotMissStub(sb, arrSlotStubs, "arrslotmiss_", owner, disp.Itf, decl, reportUnit)}";
                    continue;
                }
                if (canShareCount && _c.IsSZArrayCountSlot(decl) && CanSkipSZArrayCountBody(impl)
                    && _c.IsTrivialSZArrayCount(aei, impl))
                {
                    // Pointer receiver, int32 result: the same slot ABI as the thunk.
                    // Only the executable slot changes; reflection keeps its own row.
                    slots[decl.VtableSlot] = "(const void*)&dn2cpp_array_length";
                    continue;
                }
                string retCpp = CppTypes.Of(decl.Signature.ReturnType);
                var ps = decl.Signature.ParameterTypes;
                // The forwarding target's DEFINITION parameter types — i.e. the C++
                // prototype MethodCompiler.Signature spins out of impl.Emittable. When
                // impl is a grouped shared-generics member, Emittable is the __CnRef
                // canonical body, whose element parameters render `Dn2CppObject*` — NOT
                // the concrete element that impl.Signature carries. Cast to those.
                var implPs = impl.Emittable.Signature.ParameterTypes;
                var pdecls = new List<string> { $"{disp.Itf.CppStructName}* self" };
                var fargs = new List<string> { "w" };
                for (int p = 0; p < ps.Length; p++)
                {
                    string pCpp = CppTypes.Of(ps[p]);
                    pdecls.Add($"{pCpp} p{p}");
                    // The thunk parameter is typed at the concrete interface element while
                    // the canonical impl body's is `Dn2CppObject*`, so the forward casts
                    // (dropping const, widening the reference); a matching type casts to
                    // itself. A headerless element (the NFI types) must be
                    // WRAPPED rather than punned: the ref-array SLOTS hold the interned
                    // wrapper, and IndexOf/Contains inside the canonical body compare the
                    // argument against those slots.
                    string implCpp = p < implPs.Length ? CppTypes.Of(implPs[p]) : pCpp;
                    fargs.Add(pCpp == implCpp ? $"p{p}"
                        : MethodCompiler.IsNfiCppType(pCpp) && implCpp == "Dn2CppObject*"
                            ? MethodCompiler.NfiWrapExpr($"p{p}", ps[p])
                            : $"({implCpp})p{p}");
                }
                string thunk = $"arrthunk_{key}_{i}_{decl.VtableSlot}";
                sb.AppendLine($"static {retCpp} {thunk}({string.Join(", ", pdecls)}) {{");
                sb.AppendLine($"    {aei.Szae.CppStructName}* w = ({aei.Szae.CppStructName}*)dn2cpp_alloc(sizeof({aei.Szae.CppStructName}));");
                sb.AppendLine($"    ((Dn2CppObject*)w)->type = {TypeInfoRef(aei.Szae, "SZArray-enumerable wrapper allocation")};");
                sb.AppendLine($"    {aei.Ctor.Emittable.CppName}(w, ({arrCpp})self);");
                string call = $"{impl.Emittable.CppName}({string.Join(", ", fargs)})";
                // The symmetric return conversion: get_Item/Current on a
                // headerless-element array come back as the wrapped slot
                // (Dn2CppObject*) from the canonical body — unwrap to the declared
                // element type.
                sb.AppendLine(retCpp == "void" ? $"    {call};"
                    : MethodCompiler.IsNfiCppType(retCpp)
                        ? $"    return {MethodCompiler.NfiUnwrapExpr(call, retCpp)};"
                        : $"    return ({retCpp}){call};");
                sb.AppendLine("}");
                slots[decl.VtableSlot] = $"(const void*)&{thunk}";
            }
            // Intern byte-identical dispatch tables. A table carrying a reached
            // thunk embeds its array key and does not alias another array's thunk.
            string slotsInit = string.Join(", ", slots);
            if (!arrItfPools.TryGetValue(slotsInit, out var slotSym))
            {
                slotSym = $"arritfpool_{arrItfPools.Count}";
                sb.AppendLine($"static const void* {slotSym}[] = {{ {slotsInit} }};");
                arrItfPools[slotsInit] = slotSym;
            }
            string methods = EmitInterfaceMethodTargets(sb, $"arr_itf_methods_{key}_{i}", slotCount, disp.Methods,
                array: true, directMetadataOwner: directMetadataOwner);
            entries.Add(InterfaceRow(TypeInfoRef(disp.Itf, "SZArray interface-dispatch map"), slotSym, methods));
            // Canonical alias row (shared generics): a shared body enumerating
            // an enum-element array through the canonical interface handle must
            // resolve on the array's own dispatch map too.
            if (_c.SharedGenericsEnabled && _c.CanonicalInterfaceOf(disp.Itf) is { } citf && HasCanonicalAliasRows(citf))
                entries.Add(InterfaceRow(TypeInfoRef(citf, "SZArray interface-dispatch map (canonical alias row)"), slotSym, methods));
            i++;
        }
        return (EmitInterfaceTable(sb, "arr_itfs_" + key, entries, external: externalMap), entries.Count);
    }

    private bool CanSkipSZArrayCountBody(MethodInfo method)
    {
        var body = method.Emittable;
        return method.Rva != 0 && !body.IsSynchronized && !body.IsRuntimeAsync
            && !body.IsObfuscationTarget && !_c.IsBoundedMethod(method.DeclaringClass.FullName, method.Name)
            && !HasReplacedBody(body.DeclaringClass, body);
    }

    private void EmitCompletedTaskAccessor(CppOutput o)
    {
        if (_c.CompletedTaskRuntimeType is not { } task) return;
        // The cache belongs to this generated image and its closed Task type. C++ local
        // static initialization publishes the GC root only after the task has its final type.
        string name = Compilation.CompletedTaskAccessor;
        o.Header.AppendLine($"Dn2CppTask* {name}();");
        o.Data.AppendLine($"Dn2CppTask* {name}() {{");
        o.Data.AppendLine($"    static DN2CPP_GC_STATIC_ROOT Dn2CppTask* const cached = dn2cpp_task_stamp(dn2cpp_task_completed(), {TypeInfoRef(task, "Task.CompletedTask")});");
        o.Data.AppendLine("    return cached;");
        o.Data.AppendLine("}");
    }

    // Only exact CoreLib receiver types can bypass virtual GetString/GetChars.
    // Clones can change fallback without changing type, so inspect the live
    // replacement on every call. Unknown layouts use the managed body.
    private void EmitEncodingDecoder(StringBuilder sb)
    {
        ClassInfo? Layout(string name) =>
            _c.FindClassByFullName(name) is { Module.AssemblyName: "System.Private.CoreLib" } c
            && _emit.Contains(c) && !IsOpaque(c) ? c : null;

        sb.AppendLine("inline Dn2CppDecoder dn2cpp_encoding_decoder(Dn2CppObject* receiver) {");
        if (Layout("System.Text.Encoding") is { } encoding
            && encoding.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == "decoderFallback") is { } fallback
            && Layout("System.Text.DecoderReplacementFallback") is { } replacement
            && TypeInfoSymbolDefined(replacement.CppTypeInfoName)
            && replacement.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == "_strDefault") is { } text)
        {
            sb.AppendLine("    if (receiver == nullptr) return nullptr;");
            sb.AppendLine($"    auto* fallback = (Dn2CppObject*)(({encoding.CppStructName}*)receiver)->{fallback.CppName};");
            sb.AppendLine($"    if (fallback == nullptr || fallback->type != &{replacement.CppTypeInfoName}) return nullptr;");
            sb.AppendLine($"    auto* text = (({replacement.CppStructName}*)fallback)->{text.CppName};");
            sb.AppendLine("    if (text == nullptr || text->length != 1) return nullptr;");

            void Add(string name, string decoder, string? endian = null)
            {
                if (Layout(name) is not { } cls || !TypeInfoSymbolDefined(cls.CppTypeInfoName))
                    return;
                string condition = $"receiver->type == &{cls.CppTypeInfoName}";
                if (endian is not null)
                {
                    var big = cls.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == endian);
                    if (big is null)
                        return;
                    condition += $" && !(({cls.CppStructName}*)receiver)->{big.CppName}";
                }
                string expected = decoder == "ascii" ? "'?'" : "0xfffd";
                sb.AppendLine($"    if ({condition} && text->chars[0] == {expected}) return dn2cpp_string_decode_{decoder};");
            }
            Add("UTF8EncodingSealed", "utf8");
            Add("System.Text.UTF8Encoding", "utf8");
            Add("ASCIIEncodingSealed", "ascii");
            Add("System.Text.ASCIIEncoding", "ascii");
            Add("System.Text.UnicodeEncoding", "utf16le", "bigEndian");
            Add("System.Text.UTF32Encoding", "utf32le", "_bigEndian");
        }
        sb.AppendLine("    return nullptr;");
        sb.AppendLine("}");
    }

    /// <summary>The CLR FullName of an SZArray element type — what
    /// <c>typeof(T[]).FullName</c> prefixes before "[]" (e.g. "System.Int32", a user
    /// type's reflection name — '+'-qualified when nested, see
    /// <see cref="Compilation.ReflectionTypeName"/> — or a nested array's name
    /// recursively).</summary>
    private static string ArrayClrName(TypeDesc t) => t.Kind switch
    {
        TypeKind.Primitive => PrimitiveClrName(t.Primitive),
        TypeKind.Class => Compilation.ReflectionTypeName(t.Class!),
        TypeKind.External => t.ExternalName!,
        TypeKind.SZArray => ArrayClrName(t.Element!) + "[]",
        // "Elem[,]" — the CLR MD suffix, matching dn2cpp_array_ti's fabricated names.
        TypeKind.MDArray => ArrayClrName(t.Element!) + "["
            + (t.Rank == 1 ? "*" : new string(',', t.Rank - 1)) + "]",
        _ => t.ToString(),
    };

    private static string PrimitiveClrName(PrimitiveTypeCode p) => p switch
    {
        PrimitiveTypeCode.Boolean => "System.Boolean",
        PrimitiveTypeCode.Char => "System.Char",
        PrimitiveTypeCode.SByte => "System.SByte",
        PrimitiveTypeCode.Byte => "System.Byte",
        PrimitiveTypeCode.Int16 => "System.Int16",
        PrimitiveTypeCode.UInt16 => "System.UInt16",
        PrimitiveTypeCode.Int32 => "System.Int32",
        PrimitiveTypeCode.UInt32 => "System.UInt32",
        PrimitiveTypeCode.Int64 => "System.Int64",
        PrimitiveTypeCode.UInt64 => "System.UInt64",
        PrimitiveTypeCode.Single => "System.Single",
        PrimitiveTypeCode.Double => "System.Double",
        PrimitiveTypeCode.IntPtr => "System.IntPtr",
        PrimitiveTypeCode.UIntPtr => "System.UIntPtr",
        PrimitiveTypeCode.String => "System.String",
        PrimitiveTypeCode.Object => "System.Object",
        _ => "System.Object",
    };

    /// <summary>Whether the class is declared inside another type (metadata
    /// DeclaringType present) — the DN2CPP_TF_NESTED bit backing Type.IsNested.
    /// Synthetic classes with no metadata handle are top-level.</summary>
    private static bool IsNestedType(ClassInfo cls)
    {
        if (cls.Handle.IsNil)
            return false;
        return !cls.Module.Reader.GetTypeDefinition(cls.Handle).GetDeclaringType().IsNil;
    }

    /// <summary>Whether an enum carries [FlagsAttribute] — the DN2CPP_TF_FLAGS bit
    /// backing dn2cpp_enum_format's "G" specifier (a flags enum decomposes into flag
    /// names, a plain enum reports a single member name / decimal). [Flags] is a
    /// custom attribute, invisible to the CLR TypeAttributes bits, so it must be read
    /// straight off the metadata blob and stamped onto the type-info here.</summary>
    private static bool EnumHasFlagsAttribute(Module module, TypeDefinitionHandle handle)
    {
        if (handle.IsNil)
            return false;
        var reader = module.Reader;
        foreach (var cah in reader.GetTypeDefinition(handle).GetCustomAttributes())
            if (Compilation.AttributeTypeName(reader, reader.GetCustomAttribute(cah)) == "System.FlagsAttribute")
                return true;
        return false;
    }

    /// <summary>The member name a type's [DefaultMember] attribute declares
    /// ("Item" for a type with an indexer — the C# compiler emits the attribute),
    /// or null when the type carries none. Read straight off the metadata blob:
    /// DefaultMemberAttribute is a framework attribute, so it is outside the
    /// reflected attribute tables (the IL2CPP-managed-stripping bound) and its
    /// name must ride the type-info for Type.GetDefaultMembers. Only ASCII
    /// identifier names are stamped (a non-ASCII name cannot be rendered as a
    /// plain C literal here and CLR member names in practice are ASCII).</summary>
    private static string? DefaultMemberName(ClassInfo cls)
        => DefaultMemberName(cls.Module, cls.Handle);

    private static string? DefaultMemberName(Module module, TypeDefinitionHandle handle)
    {
        if (handle.IsNil)
            return null;
        try
        {
            var reader = module.Reader;
            foreach (var cah in reader.GetTypeDefinition(handle).GetCustomAttributes())
            {
                var ca = reader.GetCustomAttribute(cah);
                string? attrType = ca.Constructor.Kind switch
                {
                    HandleKind.MemberReference
                        when reader.GetMemberReference((MemberReferenceHandle)ca.Constructor).Parent
                            is { Kind: HandleKind.TypeReference } p =>
                        reader.GetString(reader.GetTypeReference((TypeReferenceHandle)p).Namespace)
                            + "." + reader.GetString(reader.GetTypeReference((TypeReferenceHandle)p).Name),
                    HandleKind.MethodDefinition =>
                        reader.GetString(reader.GetTypeDefinition(
                            reader.GetMethodDefinition((MethodDefinitionHandle)ca.Constructor).GetDeclaringType()).Namespace)
                            + "." + reader.GetString(reader.GetTypeDefinition(
                                reader.GetMethodDefinition((MethodDefinitionHandle)ca.Constructor).GetDeclaringType()).Name),
                    _ => null,
                };
                if (attrType != "System.Reflection.DefaultMemberAttribute")
                    continue;
                // Blob: prolog (0x0001) + one SerString positional argument.
                var blob = reader.GetBlobReader(ca.Value);
                if (blob.ReadUInt16() != 1)
                    continue;
                string? name = blob.ReadSerializedString();
                if (name is not null && name.All(c => c is >= ' ' and <= '~' && c != '"' && c != '\\'))
                    return name;
            }
        }
        catch (Exception e) when (!Compilation.IsMustEscape(e))
        {
            // A type without decodable attribute metadata has no default member.
        }
        return null;
    }

    /// <summary>The EventSource provider identity a class declares, or null when the
    /// class is not an EventSource provider: the display name and, when the type declares
    /// one explicitly, the canonical Guid. Stamped on the type-info
    /// (<c>eventSourceName</c> / <c>eventSourceGuid</c>) and read back by
    /// <c>dn2cpp_eventsource_name</c> / <c>_guid</c>.
    /// <para>The rule is .NET's own <c>EventSource.GetName(Type)</c> /
    /// <c>GetGuid(Type)</c>, measured rather than assumed:
    /// <c>[EventSource(Name=…)]</c> wins, otherwise the type's SIMPLE name (a nested
    /// provider answers "InnerLog", not "Outer+InnerLog", and a namespaced one drops the
    /// namespace); <c>[EventSource(Guid=…)]</c> wins for the Guid, otherwise the runtime
    /// derives it from the name. The attribute is read with inherit:false, exactly as
    /// <c>GetCustomAttributeHelper</c> does, so nothing walks the base chain here.</para>
    /// <para>It has to ride the type-info rather than the reflected attribute tables
    /// because EventSourceAttribute is a FRAMEWORK attribute — the same reason
    /// <see cref="DefaultMemberName"/> does — and the same C-literal restriction applies:
    /// a name outside plain printable ASCII is left unstamped, and get_Name then throws
    /// PlatformNotSupportedException.</para></summary>
    private static (string Name, string? Guid)? EventSourceIdentity(ClassInfo cls)
    {
        if (cls.Handle.IsNil || !Compilation.InheritsFromEventSource(cls))
            return null;
        string? attrName = null;
        string? attrGuid = null;
        try
        {
            var reader = cls.Module.Reader;
            foreach (var cah in reader.GetTypeDefinition(cls.Handle).GetCustomAttributes())
            {
                var ca = reader.GetCustomAttribute(cah);
                if (Compilation.AttributeTypeName(reader, ca)
                        != "System.Diagnostics.Tracing.EventSourceAttribute")
                    continue;
                foreach (var na in ca.DecodeValue(cls.Module.Owner.AttrProvider).NamedArguments)
                {
                    if (na is { Name: "Name", Value: string n })
                        attrName = n;
                    else if (na is { Name: "Guid", Value: string g })
                        attrGuid = g;
                }
                break;
            }
        }
        catch (Exception e) when (!Compilation.IsMustEscape(e))
        {
            // An undecodable blob degrades to the type-name default — the same answer
            // .NET gives a provider that carries no attribute at all.
        }
        string name = attrName ?? cls.Name;
        if (!IsCLiteralSafe(name))
            return null;
        // The runtime parses the canonical 36-character form and nothing else; anything
        // else is left to the name-derived default rather than mis-parsed. Validated by
        // hand rather than through Guid.TryParseExact because this file is transpiler
        // input as well as transpiler source (the self-host rule in AGENTS.md), and the
        // shape is four hyphens and thirty-two hex digits.
        if (attrGuid is not null && !IsCanonicalGuidText(attrGuid))
            attrGuid = null;
        return (name, attrGuid);
    }

    /// <summary>Whether the text is exactly "xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx" with
    /// lower- or upper-case hex digits — the one spelling
    /// <c>dn2cpp_eventsource.cpp</c>'s reader accepts.</summary>
    private static bool IsCanonicalGuidText(string s)
    {
        if (s.Length != 36)
            return false;
        for (int i = 0; i < 36; i++)
        {
            char c = s[i];
            bool hyphen = i is 8 or 13 or 18 or 23;
            if (hyphen != (c == '-'))
                return false;
            if (!hyphen && !(c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F'))
                return false;
        }
        return true;
    }

    /// <summary>Whether a string can be stamped into a C string literal verbatim
    /// (plain printable ASCII, no quote, no backslash) — the restriction
    /// <see cref="DefaultMemberName"/> applies to the member name it stamps.</summary>
    private static bool IsCLiteralSafe(string s) =>
        s.Length > 0 && s.All(c => c is >= ' ' and <= '~' && c != '"' && c != '\\');

    /// <summary>The raw ECMA TypeAttributes word + metadata token of a class,
    /// backing Type.Attributes (and the IsPublic/IsVisible family) and
    /// MemberInfo.MetadataToken. (0, 0) for a synthetic class with no metadata
    /// handle — the runtime then synthesizes a best-effort word from the flags.</summary>
    private static (int Attrs, int Token) TypeIlMeta(ClassInfo cls)
    {
        if (cls.Handle.IsNil)
            return (0, 0);
        try
        {
            var td = cls.Module.Reader.GetTypeDefinition(cls.Handle);
            return ((int)td.Attributes,
                System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(cls.Handle));
        }
        catch (Exception e) when (!Compilation.IsMustEscape(e))
        {
            return (0, 0);
        }
    }

    /// <summary>For a closed generic instantiation, the assembly-scoped definition key
    /// and the full type-argument count, including declaring-type parameters.
    /// Nested definitions retain each level's own arity and '+' separator.</summary>
    private (string DefName, int Arity)? GenericDefInfo(ClassInfo cls)
    {
        if (cls.GenericArity == 0 || cls.Context.TypeArgs.Length == 0)
            return null;
        try
        {
            return (_c.GenericDefinitionKey(cls.Module, cls.Handle), cls.Context.TypeArgs.Length);
        }
        catch (Exception e) when (!Compilation.IsMustEscape(e))
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="cls"/>'s generic definition has a single
    /// covariant (<c>out</c>) type parameter — the exact shape DN2CPP_TF_COVARIANT has
    /// always meant. The general answer now lives in the definition's variance MASK
    /// (<see cref="Compilation.GenericVarianceMask"/>, DN2CPP_TF_VARIANT); this bit stays
    /// beside it as the compatibility contract, so a type-info emitted before the mask
    /// existed — a hot-update base image — still matches covariantly.</summary>
    private bool IsCovariantGenericDef(ClassInfo cls) =>
        cls.Context.TypeArgs.Length == 1
        && _c.GenericVarianceMask(cls) == Compilation.VarianceCovariant;

    // Uncalled member rows and recursively open shells can exist without a
    // materialized signature type. Keep absence distinct from System.Object;
    // only an operation requiring that identity reports the diagnostic.
    private const string UnresolvedReflectionType = "&dn2cpp_unresolved_metadata_type";

    private static bool IsErasedReflectionIdentity(string identity) =>
        identity is "&dn2cpp_object_type" or UnresolvedReflectionType;

    /// <summary>Runtime identity for a reflected member or array element.
    /// A descriptor-backed signature carries its identity separately.</summary>
    private string FieldTypeInfoExpr(TypeDesc t, HashSet<ClassInfo> emittedEnums)
    {
        t = ReflectionIdentityType(t);
        if (!_c.HasResolvedArrayIdentity(t))
            return UnresolvedReflectionType;
        if (IsReflectionSignatureArray(t))
            return "&dn2cpp_object_type";
        if (t is { Kind: TypeKind.SZArray, Element: { Kind: TypeKind.Primitive or TypeKind.Class or TypeKind.External or TypeKind.SZArray or TypeKind.MDArray } el }
            && ArrayTypeInfoDeclared(el, "reflected member type (array)"))
            return MethodCompiler.PreciseArrayTypeInfoExprOf(el);
        if (t.Kind == TypeKind.MDArray)
        {
            string sym = "ti_md_" + Compilation.ArrayElemMangle(t);
            if (TypeInfoSymbolDefined(sym))
                return "&" + sym;
        }
        // A cross-assembly type can arrive in ResolveTypeToken's degraded External spelling
        // (an array element's first noter wins) while typeof answers the loaded class's own
        // handle — promote so both mouths answer one identity, else an IDisposable[]
        // elementType reads object and GetElementType()/Array.Copy cannot tell it from
        // object[].
        if (t.Kind == TypeKind.External && _c.ResolveExternalClass(t) is { } xc)
            t = TypeDesc.MakeClass(xc);
        if (t.Kind == TypeKind.Class && t.Class is { } fc)
        {
            // A type whose type-info the C++ runtime defines answers with THAT handle,
            // whatever the emit set holds — the same answer typeof gives, asked through the
            // one identity table rather than a second copy of it. It also subsumes the
            // "not emitted ⟹ degrade to System.Object" fallback for these types, which was
            // itself a wrong answer.
            if (CoreIntrinsics.RuntimeTypeInfoSymbol(fc) is { } rt) return rt;
            if (_referencedIntrinsicTis.Contains(fc))
                return TypeInfoRef(fc, "reflected signature custom modifier");
            if (fc.IsEnum) return emittedEnums.Contains(fc) ? TypeInfoRef(fc, "reflected member type (enum)") : UnresolvedReflectionType;
            // TopoOrder also declares bases pulled in by a derived type's layout.
            return _emit.Contains(fc) || TypeInfoSymbolDefined(fc.CppTypeInfoName)
                ? TypeInfoRef(fc, "reflected member type") : UnresolvedReflectionType;
        }
        return MethodCompiler.TypeInfoExprOf(t) ?? UnresolvedReflectionType;
    }

    /// <summary>A method's return/parameter type as a Dn2CppTypeInfo* expression.
    /// Like <see cref="FieldTypeInfoExpr"/> but maps <c>void</c> to the
    /// System.Void handle so a void method's ReturnType.Name reports "Void".</summary>
    private string MemberTypeInfoExpr(TypeDesc t, HashSet<ClassInfo> emittedEnums) =>
        t.IsVoid ? "&dn2cpp_void_type" : FieldTypeInfoExpr(t, emittedEnums);

    private string ReflectionAbiTypeInfoExpr(TypeDesc t, HashSet<ClassInfo> emittedEnums)
    {
        t = ReflectionIdentityType(t);
        // The exact by-ref/pointer identity travels in a signature or pass descriptor,
        // not in the ordinary object ABI column.
        return t.Kind is TypeKind.ByRef or TypeKind.Pointer
            ? "&dn2cpp_object_type" : MemberTypeInfoExpr(t, emittedEnums);
    }

    /// <summary>How Invoke passes an argument of type <paramref name="t"/>, or reads a
    /// return of it, that the invoker thunk cannot take as a box: the
    /// <c>DN2CPP_PASS_*</c> bits of <c>Dn2CppParamInfo::passKind</c> and the type they
    /// name. The thunk takes a by-ref or pointer argument as the raw pointer and returns
    /// a by-ref result raw, so the runtime copies a referent in and out of a cell by its
    /// type-info: a value type whose type-info the image emits, or a reference type the
    /// thunk passes with its header. Any other referent is marked unsupported, which
    /// Invoke refuses rather than guessing a layout. An unmanaged pointer names its
    /// innermost pointee and counts its further levels, and past the levels a return
    /// row counts it names a <see cref="PointeeStandIn"/> for the further ones, so a
    /// return and a parameter of one pointer type name one pointee. A function pointer
    /// names its own type, <paramref name="functionPointer"/> as the row's metadata
    /// signature spells it, or System.Void when that signature is not decodable.</summary>
    private (int Kind, string Type) ReflectionPass(TypeDesc t, HashSet<ClassInfo> emittedEnums,
        (string Key, string Name, bool Known, BindingSignature Binding)? functionPointer = null)
    {
        int kind = t.Kind is TypeKind.ByRef or TypeKind.Pointer
            && (Compilation.ContainsCanonPlaceholder(t) || Compilation.ContainsGenericVar(t))
            ? PassSignatureUnknown : 0;
        // Binding resolves dependent locations independently. Invoke cannot use
        // a canonical reference cell to copy an arbitrary substituted referent.
        if ((kind & PassSignatureUnknown) != 0 && functionPointer is null)
            kind |= PassUnsupported;
        if (t.Kind == TypeKind.ByRef)
        {
            kind |= PassByRef;
            t = t.Element!;
        }
        if (t.Kind == TypeKind.Pointer)
        {
            string functionPointerType = functionPointer is { } f ? PointeeStandIn(f.Key, f.Name, f.Known ? f.Binding : null) : "&dn2cpp_void_type";
            int signatureUnknown = functionPointer is { Known: true } ? 0 : PassSignatureUnknown;
            if (t.IsFunctionPointer)
                return (kind | PassPointer | PassFunctionPointer | signatureUnknown, functionPointerType);
            int levels = 0;
            var pointee = t.Element!;
            while (pointee.Kind == TypeKind.Pointer && !pointee.IsFunctionPointer)
            {
                levels++;
                pointee = pointee.Element!;
            }
            string type = pointee.IsFunctionPointer ? functionPointerType : ReflectionAbiTypeInfoExpr(pointee, emittedEnums);
            if (pointee.IsFunctionPointer)
                kind |= PassFunctionPointerPointee | signatureUnknown;
            if (levels > ReturnPointerDepthMask)
            {
                string further = new('*', levels - ReturnPointerDepthMask);
                string name = pointee.IsFunctionPointer ? functionPointer?.Name ?? "System.Void"
                    : pointee.IsVoid ? "System.Void" : ReflectionSignatureType(pointee, qualifyPrimitive: true);
                var binding = pointee.IsFunctionPointer ? functionPointer is { Known: true } knownPointer
                    ? knownPointer.Binding : null : new BindingSignature(type: pointee);
                if (binding is not null)
                    for (int i = 0; i < further.Length; i++)
                        binding = new BindingSignature(1, children: new[] { binding });
                string key = type == UnresolvedReflectionType ? Compilation.IdentityMangle(pointee) : type;
                type = PointeeStandIn(key + further, name + further, binding);
                levels = ReturnPointerDepthMask;
            }
            return (kind | PassPointer | (levels << PassPointerDepthShift), type);
        }
        // TypedReference signatures decode as a primitive, without the TypeDef's
        // IsByRefLike flag. Invoke still cannot manufacture or box that value.
        if (t is { Kind: TypeKind.Class, Class.IsByRefLike: true }
            or { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.TypedReference }
            or { Kind: TypeKind.External, ExternalName: "System.TypedReference" })
            return (kind | PassByRefLike, ReflectionAbiTypeInfoExpr(t, emittedEnums));
        if (kind == 0)
            return (0, "nullptr");
        string referent = ReflectionAbiTypeInfoExpr(t, emittedEnums);
        bool? valueType = t.Kind switch
        {
            TypeKind.Primitive => !t.IsString && !t.IsObject && !t.IsVoid,
            TypeKind.Class => t.Class!.IsValueType || t.Class.IsEnum,
            TypeKind.SZArray or TypeKind.MDArray => false,
            _ => null,
        };
        bool erased = IsErasedReflectionIdentity(referent);
        bool copyable;
        try
        {
            string cpp = CppTypes.Of(t);
            bool pointerShaped = cpp.EndsWith("*", StringComparison.Ordinal);
            copyable = valueType switch
            {
                true => !pointerShaped && !erased,
                false => referent != UnresolvedReflectionType && pointerShaped && !MethodCompiler.IsNfiCppType(cpp),
                null => false,
            };
        }
        catch (NotSupportedException e) when (!Compilation.IsMustEscape(e))
        {
            copyable = false;
        }
        // Missing marshalling metadata must not erase an unsupported by-ref identity.
        if (!copyable && erased)
            referent = PointeeStandIn(Compilation.IdentityMangle(t), ReflectionSignatureType(t, qualifyPrimitive: true));
        return (kind | (copyable ? 0 : PassUnsupported), referent);
    }

    // Dn2CppParamInfo::passKind bits (DN2CPP_PASS_*).
    private const int PassByRef = 0x1;
    private const int PassPointer = 0x2;
    private const int PassFunctionPointer = 0x4;
    private const int PassByRefLike = 0x8;
    private const int PassUnsupported = 0x10;
    private const int PassSignatureUnknown = 0x20;
    private const int PassFunctionPointerPointee = 0x40;
    private const int PassPointerDepthShift = 8;
    // DN2CPP_MTHA_RETURN_*.
    private const int ReturnByRefRow = 0x400;
    private const int ReturnByRefLikeRow = 0x800;
    private const int ReturnUnboxableRow = 0x1000;
    private const int ReturnPointerRow = 0x8000;
    private const int ReturnPointerDepthShift = 3;
    private const int ReturnPointerDepthMask = 0x3;
    // DN2CPP_MTHA_CONTEXTARG.
    private const int ContextArgRow = 0x2000;

    /// <summary>The <c>DN2CPP_MTHA_RETURN_*</c> bits and <c>returnPassType</c> of a row
    /// returning <paramref name="t"/>, from <see cref="ReflectionPass"/>, whose pointer
    /// levels fit the depth bits. Function-pointer identity stays separate from
    /// the null referent that Invoke uses for IntPtr boxing. An unresolved ordinary
    /// referent records Object as its binding-only identity marker.</summary>
    private (int Attrs, string Referent, string Signature) ReflectionReturnPass(TypeDesc t, HashSet<ClassInfo> emittedEnums,
        (string Key, string Name, bool Known, BindingSignature Binding)? functionPointer = null)
    {
        var (kind, type) = ReflectionPass(t, emittedEnums, functionPointer);
        string signature = (kind & PassSignatureUnknown) != 0 ? "&dn2cpp_object_type" : "nullptr";
        if ((kind & PassByRefLike) != 0)
            return (ReturnByRefLikeRow | ((kind & PassByRef) != 0 ? ReturnByRefRow : 0), type, signature);
        if ((kind & PassPointer) != 0)
        {
            int byRef = (kind & PassByRef) != 0 ? ReturnByRefRow : 0;
            if ((kind & PassFunctionPointer) != 0)
                return (ReturnPointerRow | byRef, "nullptr",
                    (kind & PassSignatureUnknown) != 0 ? "&dn2cpp_void_type" : type);
            int levels = (kind >> PassPointerDepthShift) & 0xFF;
            return (ReturnPointerRow | byRef | (levels << ReturnPointerDepthShift)
                | ((kind & PassUnsupported) != 0 ? ReturnUnboxableRow : 0), type,
                (kind & PassFunctionPointerPointee) != 0
                    ? functionPointer is { Known: true } f ? PointeeStandIn(f.Key, f.Name, f.Known ? f.Binding : null) : "&dn2cpp_void_type"
                    : signature);
        }
        if ((kind & PassUnsupported) != 0)
            return (ReturnUnboxableRow | ReturnByRefRow, type, signature);
        return kind != 0 ? (ReturnByRefRow, type, signature) : (0, "nullptr", "nullptr");
    }

    private readonly Dictionary<string, string> _pointeeStandIns = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _bindingPointees = new(StringComparer.Ordinal);

    private string ReflectionBindingPointee(TypeDesc t, HashSet<ClassInfo> emittedEnums)
    {
        if (Compilation.ContainsCanonPlaceholder(t) || Compilation.ContainsGenericVar(t))
            return "nullptr";
        if (t.Kind == TypeKind.ByRef)
            t = t.Element!;
        if (t.Kind != TypeKind.Pointer || t.IsFunctionPointer)
            return "nullptr";
        int levels = 0;
        t = t.Element!;
        while (t.Kind == TypeKind.Pointer && !t.IsFunctionPointer)
        {
            levels++;
            t = t.Element!;
        }
        if (t.Kind == TypeKind.External && _c.ResolveExternalClass(t) is { } external)
            t = TypeDesc.MakeClass(external);
        if (t.IsFunctionPointer || t.IsObject || !IsErasedReflectionIdentity(ReflectionAbiTypeInfoExpr(t, emittedEnums)))
            return "nullptr";
        int remainder = Math.Max(0, levels - ReturnPointerDepthMask);
        string further = new('*', remainder);
        string key = Compilation.IdentityMangle(t) + further;
        if (!_bindingPointees.TryGetValue(key, out var symbol))
        {
            symbol = "dn2cpp_binding_pointee_" + _bindingPointees.Count;
            _bindingPointees[key] = symbol;
            bool valueType = remainder != 0 || t.Kind == TypeKind.Primitive
                || t is { Kind: TypeKind.Class, Class.IsValueType: true };
            string name = ReflectionSignatureType(t, qualifyPrimitive: true) + further;
            // Binding cannot use the erased Invoke identity or widen a value pointee as a reference.
            _metadataHeader.AppendLine($"inline constexpr Dn2CppTypeInfo {symbol} = dn2cpp_pointee_type_info(\"{CLiteral(name)}\", {(valueType ? "true" : "false")});");
            BindingSignature binding = new(type: t);
            for (int i = 0; i < remainder; i++)
                binding = new BindingSignature(1, children: new[] { binding });
            _bindingStandIns[symbol] = binding;
        }
        return "&" + symbol;
    }

    /// <summary>The type-info a pointer row names as its pointee where the image has
    /// none: an unsupported by-ref referent, a function pointer type, or pointer
    /// levels beyond a return row's depth bits. One per <paramref name="key"/> across the image, so equal
    /// pointer types share the identity a Pointer box's argument check compares;
    /// <paramref name="name"/> is the type as .NET formats it.</summary>
    private string PointeeStandIn(string key, string name, BindingSignature? binding = null)
    {
        if (!_pointeeStandIns.TryGetValue(key, out var symbol))
        {
            symbol = "dn2cpp_pointee_" + _pointeeStandIns.Count;
            _pointeeStandIns[key] = symbol;
            _metadataHeader.AppendLine(
                $"inline constexpr Dn2CppTypeInfo {symbol} = dn2cpp_pointee_type_info(\"{CLiteral(name)}\");");
        }
        if (binding is not null)
        {
            if (_bindingStandIns.TryGetValue(symbol, out var existing))
            {
                // A projected identity collision cannot prove either actual leaf.
                if (existing is not null && !BindingSignaturesAgree(existing, binding))
                    _bindingStandIns[symbol] = null;
            }
            else
                _bindingStandIns[symbol] = binding;
        }
        return "&" + symbol;
    }

    // Spelling for retained type identities (including pointer stand-ins),
    // not the display of a reflected member.
    private string ReflectionSignatureType(TypeDesc t, bool qualifyPrimitive = false)
    {
        if (t.IsVoid)
            return "Void";
        if (t.Kind == TypeKind.ByRef)
            return ReflectionSignatureType(t.Element!, qualifyPrimitive) + "&";
        if (t.Kind == TypeKind.Pointer)
            return ReflectionSignatureType(t.Element!, qualifyPrimitive) + "*";
        if (t.Kind == TypeKind.SZArray)
            return ReflectionSignatureType(t.Element!, qualifyPrimitive) + "[]";
        if (t.Kind == TypeKind.MDArray)
            return ReflectionSignatureType(t.Element!, qualifyPrimitive)
                + "[" + new string(',', t.Rank - 1) + "]";
        if (t.Kind == TypeKind.Primitive)
        {
            string simple = t.Primitive.ToString();
            if (t.Primitive is PrimitiveTypeCode.String or PrimitiveTypeCode.Object)
                return "System." + simple;
            return qualifyPrimitive ? "System." + simple : simple;
        }
        if (t.Kind == TypeKind.Class && t.Class is { } cls)
        {
            if (cls.Context.TypeArgs.Length == 0)
                return Compilation.ReflectionTypeName(cls);
            string def = MethodCompiler.OpenDefBacktickName(cls.Module, cls.Handle)
                ?? Compilation.ReflectionTypeName(cls);
            return def + "[" + string.Join(",", cls.Context.TypeArgs.Select(
                a => ReflectionSignatureType(a, true))) + "]";
        }
        if (t.Kind == TypeKind.Template)
            return RawSignatureProvider.TypeDefinitionName(t.TemplateModule!.Reader, t.TemplateHandle);
        if (t.Kind is TypeKind.External or TypeKind.ExternalGeneric)
            return t.ExternalName!;
        return t.ToString();
    }

    /// <summary>The exact CLR display retained on a Task-family awaiter's intrinsic
    /// type-info, including declaring-type arguments.</summary>
    private string ClosedNestedTypeDisplay(ClassInfo cls)
    {
        var reader = cls.Module.Reader;
        var handle = cls.Handle;
        var parts = new List<string>();
        while (!handle.IsNil)
        {
            var td = reader.GetTypeDefinition(handle);
            string name = reader.GetString(td.Name);
            string ns = reader.GetString(td.Namespace);
            parts.Insert(0, string.IsNullOrEmpty(ns) ? name : ns + "." + name);
            handle = td.GetDeclaringType();
        }
        return string.Join("+", parts) + "["
            + string.Join(",", cls.Context.TypeArgs.Select(a => ReflectionSignatureType(a, true))) + "]";
    }

    private (string? ReturnKey, string?[] ParameterKeys)? ReflectionGenericMethodDefinitionKeys(MethodInfo m)
    {
        if (m.Handle.IsNil || m.Module.Reader.GetMethodDefinition(m.Handle).GetGenericParameters().Count == 0)
            return null;
        try
        {
            var open = m.Module.Reader.GetMethodDefinition(m.Handle).DecodeSignature(_c.SigProvider,
                new GenericContext(m.DeclaringClass.Context.TypeArgs, Array.Empty<TypeDesc>()));
            return (DefinitionTypeKey(open.ReturnType), open.ParameterTypes.Select(DefinitionTypeKey).ToArray());
        }
        catch (Exception e) when (!Compilation.IsMustEscape(e))
        {
            return null;
        }
    }

    // A signature type as a generic method's definition spells it, when that names a
    // method type parameter: the identity mangle, each one by position, which the
    // runtime compares definitions by. Null otherwise, where the closed row's
    // type-info is the definition's type.
    private static string? DefinitionTypeKey(TypeDesc t) =>
        Compilation.ContainsGenericVar(t) ? Compilation.IdentityMangle(t) : null;

    // ---- custom attributes ----

    private static readonly System.Globalization.CultureInfo AttrCI = System.Globalization.CultureInfo.InvariantCulture;

    /// <summary>Emits the Dn2CppAttrInfo[] table (plus its create-function forward decls)
    /// for a reflected element's custom attributes, returning (tableExpr, count) —
    /// or ("nullptr", 0) when there is no reflectable attribute. `key` is a unique C++ name
    /// fragment. A row whose ctor body is emitted and whose argument shape is renderable
    /// carries its factory. An attribute whose ctor or named argument's setter was not
    /// reached, whichever route reached the ctor first, keeps its row with a null factory,
    /// so a metadata read answers from it and an instance read refuses, naming the setter
    /// when that is what is missing, instead of answering a set without it
    /// (Compilation.ReachAttributesOf notes its type for the row). Other rows are dropped
    /// (the IL2CPP-stripping bound).</summary>
    private (string Expr, int Count) BuildAttrTable(StringBuilder sb, string key, Module module, CustomAttributeHandleCollection? handles,
        Compilation.AttributeRows filter = Compilation.AttributeRows.All, Compilation.PseudoAttributes pseudo = Compilation.PseudoAttributes.None)
    {
        var rows = new List<MetadataRow>();
        var attributes = handles is { } blobs ? _c.DecodeCustomAttributes(module, blobs, filter) : [];
        if ((pseudo & _c.DemandedPseudoAttributes) != 0 && _c.IsUserModule(module))
            _c.AppendPseudoAttributes(attributes, pseudo);
        foreach (var da in attributes)
        {
            string? create = RenderAttrCreate(sb, da, out var setter) is { } createName ? "&" + createName
                : (setter is not null ? TypeInfoSymbolDefined(setter.DeclaringClass.CppTypeInfoName)
                    : _c.KeepsUnretainedAttributeRow(da))
                    && TypeInfoSymbolDefined(da.AttrClass.CppTypeInfoName) ? "nullptr"
                : null;
            if (create is not null)
                rows.Add(new MetadataRow(new[] { MetadataValue.Ref(TypeInfoRef(da.AttrClass, "custom-attribute table row")),
                    MetadataValue.Ref(create),
                    MetadataValue.Ref(setter is null ? null : TypeInfoRef(setter.DeclaringClass, "custom-attribute setter owner")),
                    MetadataValue.Text(setter?.Name), MetadataValue.Unsigned(_c.AttributeUsageFlags(da.AttrClass)),
                    MetadataValue.Ref(RenderAttributeArguments(sb, da)) }));
        }
        if (rows.Count == 0)
            return ("nullptr", 0);
        string init = MetadataTableKey(rows);
        if (_attributeTables.TryGetValue(init, out var pooled))
            return (pooled, rows.Count);
        string tab = $"attrtab_{key}";
        EmitMetadataTable(sb, "Dn2CppAttrInfo", tab, rows, true);
        _attributeTables[init] = tab;
        return (tab, rows.Count);
    }

    private string? RenderAttributeArguments(StringBuilder sb, Compilation.DecodedAttribute attribute)
    {
        if (_c.AttributeArgumentMethods is not { } methods)
            return null;
        var lines = new List<string>();
        int next = 0;
        string? list = RenderArgumentList(attribute.Fixed, wrapEmpty: false);
        if (list is null)
            return null;
        var body = new StringBuilder().AppendLine("{");
        foreach (string line in lines)
            body.AppendLine("    " + line);
        body.AppendLine($"    return (Dn2CppObject*){list};").AppendLine("}");
        return "&" + EmitAttributeFactory(sb, body.ToString(), "attrargs_");

        string? RenderArgumentList(System.Collections.Immutable.ImmutableArray<CustomAttributeTypedArgument<TypeDesc>> values, bool wrapEmpty)
        {
            var element = TypeDesc.MakeClass(methods.ArgumentCtor.DeclaringClass);
            string itemType = CppTypes.Of(element);
            string arrayType = MethodCompiler.PreciseArrayTypeInfoExprOf(element);
            string array = $"args{next++}";
            if (values.Length == 0)
            {
                lines.Add($"auto* {array} = dn2cpp_array_empty_n({arrayType}, sizeof({itemType}));");
                if (!wrapEmpty)
                    return array;
            }
            else
                lines.Add($"auto* {array} = dn2cpp_newarr_n_t({values.Length}, sizeof({itemType}), {arrayType});");
            for (int i = 0; i < values.Length; i++)
            {
                var argument = values[i];
                var type = argument.Type;
                if (AttrTypeHandle(type) is not { } handle)
                    return null;
                string? value = argument.Value is System.Collections.Immutable.ImmutableArray<CustomAttributeTypedArgument<TypeDesc>> items
                    ? RenderArgumentList(items, wrapEmpty: true)
                    : RenderBoxedAttrValue(type is { Class.IsEnum: true } ? TypeDesc.MakePrimitive(type.Class.EnumUnderlying) : type,
                        argument.Value, lines, ref next);
                if (value is null)
                    return null;
                string typeParameter = CppTypes.Of(methods.ArgumentCtor.Signature.ParameterTypes[0]);
                lines.Add($"{methods.ArgumentCtor.Emittable.CppName}(&(({itemType}*){array}->data)[{i}], "
                    + $"({typeParameter})dn2cpp_get_type_from_handle({handle}), (Dn2CppObject*){value});");
            }
            string result = $"arglist{next++}";
            lines.Add($"auto* {result} = {methods.AsReadOnly.Emittable.CppName}({array});");
            return result;
        }
    }

    /// <summary>Emits a create-function definition (into <paramref name="sb"/>, right
    /// before the attribute table that names it — the same TU, so the file-local
    /// function always resolves) for one decoded attribute, returning the
    /// function name — or null when the attribute can't be materialized (ctor body not
    /// emitted, or an unsupported argument shape). The function allocates the instance,
    /// runs the ctor with the constant positional args, then sets the named fields/
    /// properties, returning a fresh instance like .NET. The body may reference string
    /// literals (a string-valued argument) — safe anywhere in any TU, since the
    /// literal table is declared extern in the header.</summary>
    private string? RenderAttrCreate(StringBuilder sb, Compilation.DecodedAttribute da, out MethodInfo? unreachedSetter)
    {
        unreachedSetter = null;
        var cls = da.AttrClass;
        var ctor = da.Ctor;
        if (!_c.Reachable.Contains(ctor) || _backend.ShouldSkipMethodBody(cls, ctor))
            return null;
        var ps = ctor.Signature.ParameterTypes;
        if (ps.Length != da.Fixed.Length)
            return null;
        // Array-valued arguments (e.g. a Type[] positional arg) materialize through
        // pre-statements building the array before the ctor call / setters run.
        var pre = new List<string>();
        int arrSeq = 0;
        var argExprs = new List<string>();
        for (int i = 0; i < ps.Length; i++)
        {
            if (RenderAttrValue(ps[i], da.Fixed[i].Type, da.Fixed[i].Value, pre, ref arrSeq,
                    requireResolvedOpenView: _c.IsMediumProxyConstructor(da.Ctor)) is not { } e)
                return null;
            // A pointer-typed parameter (Type/string/array) gets an explicit cast to
            // the ctor's exact C++ parameter type (e.g. Dn2CppType* -> t_System_Type*
            // when the real CoreLib's System.Type is a loaded class), mirroring the
            // named-field assignment below.
            string cppT = CppTypes.Of(ps[i]);
            argExprs.Add(cppT.EndsWith("*") ? $"({cppT})({e})" : e);
        }
        var setLines = new List<string>();
        MethodInfo? missingSetter = null;
        foreach (var na in da.Named)
        {
            if (RenderNamedArg(cls, na, pre, ref arrSeq, out var unreached) is { } line)
                setLines.Add(line);
            else if (unreached is not null)
                missingSetter ??= unreached;
            else
                return null;
        }
        if (missingSetter is not null)
        {
            unreachedSetter = missingSetter;
            return null;
        }
        var body = new StringBuilder();
        body.AppendLine("{");
        // Constructing the attribute triggers its type's initializer, as newobj does.
        if (InitializerGuard(ctor) is { } ensure)
            body.AppendLine($"    {ensure}();");
        body.AppendLine($"    {cls.CppStructName}* o = ({cls.CppStructName}*)dn2cpp_alloc(sizeof({cls.CppStructName}));");
        body.AppendLine($"    ((Dn2CppObject*)o)->type = {TypeInfoRef(cls, "custom-attribute create function")};");
        foreach (var line in pre)
            body.AppendLine($"    {line}");
        string callArgs = argExprs.Count == 0 ? "o" : "o, " + string.Join(", ", argExprs);
        body.AppendLine($"    {ctor.Emittable.CppName}({callArgs});");
        foreach (var line in setLines)
            body.AppendLine($"    {line}");
        body.AppendLine("    return (Dn2CppObject*)o;");
        body.AppendLine("}");
        return EmitAttributeFactory(sb, body.ToString(), "attrcreate_");
    }

    private string EmitAttributeFactory(StringBuilder sb, string text, string prefix)
    {
        if (_attributeFactories.TryGetValue(text, out var pooled))
            return pooled;
        string fn = prefix + _attrSeq++;
        sb.AppendLine($"Dn2CppObject* {fn}()").Append(text);
        _metadataHeader.AppendLine($"Dn2CppObject* {fn}();");
        _attributeFactories[text] = fn;
        return fn;
    }

    /// <summary>A named attribute argument as a C++ statement: a direct field assignment
    /// (kind Field) or a setter call (kind Property, whose accessor must be emitted). The
    /// value renders at the member's declared type. Null when the member or its value
    /// shape is unsupported, or when the setter was not reached, which
    /// <paramref name="unreached"/> then names.</summary>
    private string? RenderNamedArg(ClassInfo cls, CustomAttributeNamedArgument<TypeDesc> na,
        List<string> pre, ref int arrSeq, out MethodInfo? unreached)
    {
        unreached = null;
        var target = new NamedAttributeTarget(cls, na);
        if (target.Setter is { } setter
            && (!_c.Reachable.Contains(setter) || _backend.ShouldSkipMethodBody(setter.DeclaringClass, setter)))
        {
            unreached = setter;
            return null;
        }
        if (target.DeclaredType is not { } declared || !AttrEncodingMatches(declared, na.Type)
            || RenderAttrValue(declared, na.Type, na.Value, pre, ref arrSeq) is not { } value)
            return null;
        string cppType = CppTypes.Of(declared);
        if (cppType.EndsWith("*"))
            value = $"({cppType})({value})";
        if (target.Field is not { } field)
            return $"{target.Setter!.Emittable.CppName}(o, {value});";

        // The C++ struct chains through its base, so o-> also reaches inherited fields.
        bool refs = declared.ContainsGcReferences();
        string store = MethodCompiler.StoreValue($"o->{field.CppName}", value, refs);
        return refs
            ? store + " dn2cpp_gc_write_barrier((void*)o);"
            : store;
    }

    private static bool AttrEncodingMatches(TypeDesc declared, TypeDesc encoded)
    {
        if (declared.IsObject)
            return true;
        if (IsTypeTarget(declared))
            return IsTypeTarget(encoded);
        if (declared.IsString)
            return encoded.IsString;
        return declared.Kind switch
        {
            TypeKind.SZArray => encoded.Kind == TypeKind.SZArray
                && AttrEncodingMatches(declared.Element!, encoded.Element!),
            TypeKind.Class => encoded.Kind == TypeKind.Class && encoded.Class == declared.Class,
            TypeKind.Primitive => encoded.Kind == TypeKind.Primitive && encoded.Primitive == declared.Primitive,
            _ => false,
        };
    }

    private string? RenderAttrValue(TypeDesc target, TypeDesc encoded, object? value, List<string> pre, ref int arrSeq,
        bool requireResolvedOpenView = false)
    {
        if (target.IsObject)
            return RenderBoxedAttrValue(encoded, value, pre, ref arrSeq);
        if (target.Kind == TypeKind.SZArray)
            return RenderAttrArray(target.Element!, value, pre, ref arrSeq);
        if (IsTypeTarget(target))
        {
            if (value is null)
                return "(Dn2CppType*)nullptr";
            if (value is not TypeDesc td)
                return null;
            // A different retained proxy can already have a handle with this display name.
            bool unresolvedOpenView = requireResolvedOpenView && td is { Kind: TypeKind.External, ExternalAssembly: not null }
                && Compilation.OpenGenericDefBacktickNameOf(td) is not null;
            if (!unresolvedOpenView && AttrTypeHandle(td) is { } handle)
                return $"dn2cpp_get_type_from_handle({handle})";
            // An open definition with no emitted instantiation has no handle, so it
            // stays unrenderable — and dropping it drops the WHOLE attribute. Keep
            // that all-or-nothing contract (packing a shorter Type[] would silently
            // change what a consumer like LookupScriptsInAssembly iterates), but make
            // the drop visible. Scoped to open definition names (a backtick, no
            // argument list) so an ordinary tree-shaken typeof stays a quiet
            // IL2CPP-style strip.
            string? openName = Compilation.OpenGenericDefBacktickNameOf(td);
            if (openName is not null && !openName.Contains('['))
                Console.Error.WriteLine(
                    $"warning: dropping a custom attribute whose typeof({openName}) argument " +
                    "names an open generic definition with no emitted instantiation (no reflectable type handle)");
            return null;
        }
        if (target.IsString)
            return value is null ? "(Dn2CppString*)nullptr" : value is string s ? _literals.GetOrAdd(s) : null;
        if (target.Kind == TypeKind.Class && target.Class!.IsEnum)
            return RenderPrimitiveAttrLiteral(target.Class!.EnumUnderlying, value) is { } literal
                ? $"({CppTypes.Of(target)})({literal})"
                : null;
        if (target.Kind == TypeKind.Primitive)
            return RenderPrimitiveAttrLiteral(target.Primitive, value);
        return null;
    }

    /// <summary>The type-info handle a Type-valued attribute argument names, or null when
    /// this emission declares none, which drops the attribute. Compilation.NoteAttrArg
    /// notes the identity closure of every rendered row's arguments, which is what
    /// declares an array's precise handle and keeps a class's own.</summary>
    private string? AttrTypeHandle(TypeDesc td)
    {
        switch (td.Kind)
        {
            case TypeKind.Primitive:
                return MethodCompiler.TypeInfoExprOf(td);
            case TypeKind.Class:
                // An emitted type: its own reflectable ti_ handle. A closed generic's is
                // defined only where its instantiation's type-info is emitted. An enum's
                // comes from the referenced types alone, whether or not the enum is in the
                // emit set, so only the symbol answers for it.
                var cls = td.Class!;
                bool handled = cls.IsEnum
                    ? TypeInfoSymbolDefined(cls.CppTypeInfoName)
                    : _emit.Contains(cls)
                        && (cls.Context.TypeArgs.Length == 0 || TypeInfoSymbolDefined(cls.CppTypeInfoName));
                return handled ? TypeInfoRef(cls, "custom-attribute Type argument") : null;
            case TypeKind.SZArray:
                string sz = "ti_arr_" + Compilation.ArrayElemMangle(td.Element!);
                return TypeInfoSymbolDefined(sz) ? "&" + sz : null;
            case TypeKind.MDArray:
                string md = "ti_md_" + Compilation.ArrayElemMangle(td);
                return TypeInfoSymbolDefined(md) ? "&" + md : null;
            case TypeKind.External when td.ExternalModule is null && td.ExternalName == "System.Type":
                // The attribute decoder represents a boxed Type argument with this unscoped descriptor.
                return MethodCompiler.TypeInfoExprOf(td);
            case TypeKind.Template:
            case TypeKind.External:
                // Open definitions use their owner-scoped handle, not a ClassInfo.
                // EmitTypeInfos precedes the attribute passes and completes this map.
                return _genericDefSyms.TryGetValue(_c.OpenGenericDefinitionKey(td) ?? td.ExternalName!, out var defSym) ? "&" + defSym : null;
        }
        return null;
    }

    /// <summary>An object-typed argument or object[] element: the value boxed at the type
    /// the blob encoded for it, through a pre-statement local of the box payload's model
    /// width (<see cref="CppTypes.Of"/>, as the IL box path stores it). A null of any
    /// encoded type is a null reference. Null for an encoded type the image cannot box,
    /// so the attribute is dropped.</summary>
    private string? RenderBoxedAttrValue(TypeDesc encoded, object? value, List<string> pre, ref int arrSeq)
    {
        if (value is null)
            return "(Dn2CppObject*)nullptr";
        if (encoded.Kind == TypeKind.SZArray || IsTypeTarget(encoded) || encoded.IsString)
            return RenderAttrValue(encoded, encoded, value, pre, ref arrSeq) is { } reference
                ? $"(Dn2CppObject*)({reference})"
                : null;
        string? ti = null;
        if (encoded.Kind == TypeKind.Class && encoded.Class!.IsEnum)
            // Noted by Compilation.ReachAttributesOf for every boxed enum argument.
            ti = TypeInfoRef(encoded.Class!, "custom-attribute boxed enum argument");
        else if (encoded.Kind == TypeKind.Primitive && !encoded.IsObject)
            ti = MethodCompiler.TypeInfoExprOf(encoded);
        if (ti is null || RenderAttrValue(encoded, encoded, value, pre, ref arrSeq) is not { } literal)
            return null;
        string ct = CppTypes.Of(encoded);
        int n = arrSeq++;
        pre.Add($"{ct} attrboxv{n} = ({ct})({literal});");
        pre.Add($"Dn2CppObject* attrbox{n} = dn2cpp_box({ti}, &attrboxv{n}, sizeof({ct}));");
        return $"attrbox{n}";
    }

    /// <summary>An array-valued attribute argument (e.g. <c>new[] { typeof(A), ... }</c>)
    /// as a fresh array local built by pre-statements. Element kinds mirror the scalar
    /// support of <see cref="RenderAttrValue"/>: Type / string / object (a Dn2CppArrayRef,
    /// an object element boxed at its own encoded type), and the primitives / enums (the
    /// i4 or packed element-width rep, matching what every ldelem/stelem in user code
    /// addresses via CppTypes.ArrayCppType). A null array renders as a typed null. Nested
    /// arrays and boxes are built before the array that holds them. Returns the local's
    /// name, or null when the element shape (or any element) is unsupported so the
    /// attribute is dropped.</summary>
    private string? RenderAttrArray(TypeDesc element, object? value, List<string> pre, ref int arrSeq)
    {
        bool refElem = IsTypeTarget(element) || element.IsString || element.IsObject;
        if (!refElem && element.Kind != TypeKind.Primitive
            && !(element.Kind == TypeKind.Class && element.Class!.IsEnum))
            return null;
        // "Dn2CppArrayRef*" / "Dn2CppArrayI4*" / "Dn2CppArrayN*" — the rep the
        // element's ldelem/stelem lowering addresses.
        string hdr = CppTypes.Of(TypeDesc.MakeSZArray(element));
        if (value is null)
            return $"({hdr})nullptr";
        if (value is not System.Collections.Immutable.ImmutableArray<CustomAttributeTypedArgument<TypeDesc>> items)
            return null;
        var elemExprs = new List<string>();
        foreach (var item in items)
        {
            if (RenderAttrValue(element, item.Type, item.Value, pre, ref arrSeq) is not { } e)
                return null;
            elemExprs.Add(e);
        }
        string name = $"attrarr{arrSeq++}";
        // Allocate with the precise per-element handle whenever it is header-declared (the
        // reach-side pairing, Compilation.NoteAttrArg, notes the element of every
        // SZArray-typed attribute value at every nesting level, so for a reached row it
        // always is). An untagged
        // allocation carries a shared imprecise handle with no interface-dispatch map, so
        // the first IEnumerable<T> dispatch over the array inside the attribute ctor aborts
        // loudly. The gate is ArrayTypeInfoDeclared — the same one FieldTypeInfoExpr's
        // SZArray arm asks — so an element noted by nothing else degrades to the untagged
        // allocation rather than naming a symbol with no header extern; that arm keeps this
        // emission well-formed while AssertArrayTypeInfosResolved decides, at the
        // end of the run, whether the degrade is reported or fatal (default: fatal).
        bool tagged = ArrayTypeInfoDeclared(element, "custom-attribute array argument");
        string ti = MethodCompiler.PreciseArrayTypeInfoExprOf(element);
        if (refElem)
        {
            pre.Add(tagged
                ? $"Dn2CppArrayRef* {name} = dn2cpp_newarr_ref_t({elemExprs.Count}, {ti});"
                : $"Dn2CppArrayRef* {name} = dn2cpp_newarr_ref({elemExprs.Count});");
            for (int i = 0; i < elemExprs.Count; i++)
                pre.Add($"{name}->data[{i}] = (Dn2CppObject*)({elemExprs[i]});");
            if (elemExprs.Count > 0)
                pre.Add($"dn2cpp_gc_write_barrier((void*){name});");
        }
        else if (hdr == "Dn2CppArrayI4*")
        {
            pre.Add(tagged
                ? $"Dn2CppArrayI4* {name} = dn2cpp_newarr_i4_t({elemExprs.Count}, {ti});"
                : $"Dn2CppArrayI4* {name} = dn2cpp_newarr_i4({elemExprs.Count});");
            for (int i = 0; i < elemExprs.Count; i++)
                pre.Add($"{name}->data[{i}] = (int32_t)({elemExprs[i]});");
        }
        else
        {
            // Element-width packed storage (byte/short/char/bool/long/float/double,
            // sub-word or 64-bit enums) — plain builtin storage types, so the sizeof
            // never names a t_ struct, and every element is ref-free (the atomic
            // allocator, like EmitNewarr's refFree arm). A Single literal is formatted
            // as a double (RenderPrimitiveAttrLiteral) and narrows back losslessly here.
            string st = CppTypes.StorageOf(element);
            pre.Add(tagged
                ? $"Dn2CppArrayN* {name} = dn2cpp_newarr_n_atomic_t({elemExprs.Count}, (int32_t)sizeof({st}), {ti});"
                : $"Dn2CppArrayN* {name} = dn2cpp_newarr_n({elemExprs.Count}, (int32_t)sizeof({st}));");
            for (int i = 0; i < elemExprs.Count; i++)
                pre.Add($"(({st}*){name}->data)[{i}] = ({st})({elemExprs[i]});");
        }
        return name;
    }

    private static bool IsTypeTarget(TypeDesc t) =>
        (t.Kind == TypeKind.External && t.ExternalName == "System.Type")
        || (t.Kind == TypeKind.Class && t.Class!.FullName == "System.Type");

    /// <summary>A primitive attribute-argument value as a C++ literal of the matching
    /// width; null for an unsupported/unconvertible value.</summary>
    private static string? RenderPrimitiveAttrLiteral(PrimitiveTypeCode code, object? value)
    {
        if (value is null)
            return null;
        try
        {
            return code switch
            {
                PrimitiveTypeCode.Boolean => System.Convert.ToBoolean(value, AttrCI) ? "1" : "0",
                PrimitiveTypeCode.Char => $"(int32_t){(int)System.Convert.ToChar(value, AttrCI)}",
                PrimitiveTypeCode.SByte or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.Int32
                    or PrimitiveTypeCode.Byte or PrimitiveTypeCode.UInt16
                    => System.Convert.ToInt64(value, AttrCI).ToString(AttrCI),
                PrimitiveTypeCode.UInt32 => System.Convert.ToUInt32(value, AttrCI).ToString(AttrCI) + "U",
                PrimitiveTypeCode.Int64 => System.Convert.ToInt64(value, AttrCI).ToString(AttrCI) + "LL",
                PrimitiveTypeCode.UInt64 => System.Convert.ToUInt64(value, AttrCI).ToString(AttrCI) + "ULL",
                // Route both floating widths through the same formatter the body path
                // uses (CppTypes.FloatLiteral): the old "R"-plus-"f" form emitted an
                // invalid C++ token for an integral value (`2f`) and mishandled the
                // special values. A Single widens to double for formatting and narrows
                // back losslessly at the C++ ctor's float parameter.
                PrimitiveTypeCode.Single => CppTypes.FloatLiteral(System.Convert.ToSingle(value, AttrCI)),
                PrimitiveTypeCode.Double => CppTypes.FloatLiteral(System.Convert.ToDouble(value, AttrCI)),
                _ => null,
            };
        }
        catch (Exception e) when (!Compilation.IsMustEscape(e))
        {
            return null;
        }
    }

    /// <summary>The C++ struct type that blocks materializing <paramref name="m"/>'s
    /// invoker thunk, or null when the thunk compiles. The classification mirrors
    /// <see cref="EmitInvokerThunk"/> exactly: pointer-rendered shapes collapse to a
    /// uniform <c>void*</c> in the thunk, so only a BY-VALUE type spells its exact C++
    /// name — and that name must be one the emit set actually declares
    /// (<see cref="StructDeclared"/> over the emitted classes' struct names, the set
    /// <see cref="EmitStructs"/> defines; runtime-provided types always pass). An
    /// interface's signature-only row can name a struct nothing else in the image
    /// ever laid out (an uninstantiated specialization, an intrinsic-represented value
    /// type such as <c>Span&lt;char&gt;</c>), and a thunk over it is C++ that does not
    /// compile. A REACHED method can never be blocked: its emitted body's own
    /// prototype names the same <see cref="CppTypes.Of"/> renderings, so they are
    /// declared or the output never compiled at all — which is why this check cannot
    /// change the bytes of any output that compiles today. Decode-free beyond what the
    /// caller already paid: the member-table row read <c>m.Signature</c> before asking.
    /// Throws the same <see cref="NotSupportedException"/> as the thunk emitter for a
    /// shape <see cref="CppTypes"/> cannot render — callers treat both alike.</summary>
    private static string? InvokerThunkBlocker(MethodInfo m, IReadOnlySet<string> declaredStructs)
    {
        static string? Blocked(TypeDesc t, IReadOnlySet<string> declared)
        {
            string cpp = CppTypes.Of(t);
            return !cpp.EndsWith("*", StringComparison.Ordinal) && !StructDeclared(cpp, declared)
                ? cpp
                : null;
        }
        var ret = m.Signature.ReturnType;
        if (!ret.IsVoid && Blocked(ret, declaredStructs) is { } blockedRet)
            return blockedRet;
        foreach (var p in m.Signature.ParameterTypes)
            if (Blocked(p, declaredStructs) is { } blockedParam)
                return blockedParam;
        return null;
    }

    /// <summary>The user struct the GetValue thunk of a field a user class declares would
    /// box when the image allocates no box of it, or null. Such a box has no slots or
    /// interface map wired, so it would dispatch into traps. The runtime reads framework
    /// fields through their thunks itself (a Nullable's value), and a hot-update
    /// interpreter reads every field through them.</summary>
    internal ClassInfo? FieldBoxBlocker(ClassInfo owner, FieldInfo f)
        => _hotUpdateBase || !_c.IsUserModule(owner.Module) ? null : UnallocatedUserStruct(f.Type);

    /// <summary>The user struct reflection boxes for a value of type <paramref name="t"/>
    /// (a by-ref as its referent, a Nullable as its underlying type) when no box of it is
    /// allocated, or null. Enums box through the runtime's shared enum rows.</summary>
    internal ClassInfo? UnallocatedUserStruct(TypeDesc t)
    {
        if (t.Kind == TypeKind.ByRef)
            t = t.Element!;
        return (_c.NullableUnderlying(t) ?? t) is { Kind: TypeKind.Class, Class: { } c }
            ? UnallocatedUserStruct(c) : null;
    }

    internal ClassInfo? UnallocatedUserStruct(ClassInfo c)
        => c.IsValueType && !c.IsEnum && !c.IsByRefLike && _c.IsUserModule(c.Module)
            && !Compilation.ContainsCanonPlaceholder(c) && !Compilation.ContainsGenericVar(c)
            && !_c.IsAllocated(c)
            ? c : null;

    /// <summary>A concrete user class no instance of which the image allocates, or null.
    /// Overrides and interface slots are reached only for allocated types, so an instance
    /// reflection made of it would run its base's members or traps. A backend's externally
    /// allocated class is allocated, and a delegate is made only by binding.</summary>
    internal ClassInfo? UnallocatedUserClass(ClassInfo c)
        => !c.IsValueType && !c.IsInterface && !c.IsAbstract && !c.IsDelegate && !c.Handle.IsNil
            && _c.IsUserModule(c.Module) && !IsIntrinsicShaped(c)
            && (!Compilation.ContainsCanonPlaceholder(c) || _c.EligibleRuntimeTemplateLevels.Contains(c))
            && !Compilation.ContainsGenericVar(c)
            && !_c.IsAllocated(c)
            ? c : null;

    // This pointer spelling is a value payload, not a managed object reference.
    private static bool IsPointerSpelledValue(TypeDesc type) =>
        type is { Kind: TypeKind.External, ExternalName: "System.RuntimeTypeHandle" }
        || MethodCompiler.IntrinsicPointerValueType(type) is not null;


    /// <summary>Emits (once per distinct C++ ABI shape) the signature-deduplicated
    /// invoker thunk for a reachable method and returns its name. The thunk
    /// unboxes/casts each boxed arg to the parameter's C++ type, calls the method's
    /// fn pointer with the correct signature, and boxes the result. Reference-typed
    /// params/return collapse to a uniform pointer (so all-ref signatures share one
    /// thunk); value types keep their exact C++ type and accept null as their default
    /// value. The thunk trusts each value-type box's representation: the reflection
    /// dispatcher re-boxes or rejects any other box before entering it, and the
    /// CreateDelegate trampoline and the interpreter box their typed values exactly.
    /// A value-type receiver's payload
    /// adjustment is done by the runtime dispatcher, so the receiver is a plain
    /// pointer here. A static body taking the generic context
    /// (<paramref name="contextArg"/>) gets it as its last argument, passed in
    /// <c>self</c>. A by-ref or pointer argument is the raw pointer in args and a
    /// by-ref result is returned as the raw reference: Invoke builds and dereferences
    /// them from the row's pass kinds (<see cref="ReflectionPass"/>), while the
    /// CreateDelegate trampoline passes its own raw pointers through. Callers gate on
    /// <see cref="InvokerThunkBlocker"/> first: a signature naming a by-value struct
    /// the emit set never declared must get a trapping stub instead
    /// (TypeMetadataEmitter.InvokerMissStub), never this thunk.</summary>
    private string EmitInvokerThunk(StringBuilder sb, MethodInfo m, HashSet<string> seen, bool contextArg = false)
    {
        var ps = m.Signature.ParameterTypes;
        bool instance = !m.IsStatic;
        var ret = m.Signature.ReturnType;

        static (bool Ptr, string Cpp) Classify(TypeDesc t)
        {
            string cpp = CppTypes.Of(t);
            return (cpp.EndsWith("*") && !IsPointerSpelledValue(t), cpp);
        }

        // Build the shape key + the C++ pieces.
        var key = new StringBuilder(instance ? "i" : contextArg ? "c" : "s");
        var sigParams = new List<string>();   // function-pointer parameter types
        var callArgs = new List<string>();    // argument expressions
        if (instance)
        {
            sigParams.Add("void*");
            callArgs.Add("self");
        }
        for (int i = 0; i < ps.Length; i++)
        {
            var (ptr, cpp) = Classify(ps[i]);
            if (MethodCompiler.IsNfiCppType(cpp))
            {
                // A headerless CultureInfo or NumberFormatInfo parameter. The boxed
                // argument array holds the MANAGED form: an `object[]` element got
                // the interned wrapper at its own escape, so handing args[i] to a
                // parameter that means the raw struct pointer punts a wrapper into
                // it and the callee misreads the box's header as culture fields.
                // Unwrap — tolerantly, so a raw pointer that reached the array
                // through an erased path passes through unchanged. Its own shape
                // letter, because collapsing it onto _P is exactly what made one
                // thunk serve both meanings.
                key.Append("_N");
                sigParams.Add("void*");
                callArgs.Add($"(void*)dn2cpp_nfi_unwrap(args[{i}])");
            }
            else if (ptr)
            {
                key.Append("_P");
                sigParams.Add("void*");
                callArgs.Add($"args[{i}]");
            }
            else
            {
                key.Append('_').Append(CppNaming.Sanitize(cpp));
                sigParams.Add(cpp);
                string empty = IsPointerSpelledValue(ps[i]) ? "nullptr" : $"{cpp}{{}}";
                callArgs.Add($"(args[{i}] == nullptr ? {empty} : *({cpp}*)((char*)args[{i}] + sizeof(Dn2CppObject)))");
            }
        }
        // A static body taking the generic context gets it last, from `self`
        // (DN2CPP_MTHA_CONTEXTARG).
        if (contextArg)
        {
            sigParams.Add("const void* const*");
            callArgs.Add("(const void* const*)self");
        }
        // Return shape.
        string retSig, retToken;
        // 0 void, 1 pointer, 2 value, 3 NFI headerless (nfi-wrapped).
        int retKind;
        string nfiRetKind = ""; // the DN2CPP_NFI_KIND_* macro of retKind 3
        if (ret.IsVoid) { retSig = "void"; retToken = "v"; retKind = 0; }
        else
        {
            var (ptr, cpp) = Classify(ret);
            if (MethodCompiler.IsNfiCppType(cpp))
            {
                // The mirror of the parameter arm: the method hands back the raw
                // headerless pointer, and Invoke's contract is to hand back an
                // `object`. Wrap it, with the DECLARED static kind rather than
                // the runtime PROVIDER probe — the kind is a property of this
                // shape, so it also rides the dedup key.
                nfiRetKind = MethodCompiler.NfiKindOf(ret);
                retSig = "const Dn2CppNumberFormatInfo*";
                retToken = "N" + nfiRetKind["DN2CPP_NFI_KIND_".Length..];
                retKind = 3;
            }
            else if (ptr) { retSig = "Dn2CppObject*"; retToken = "P"; retKind = 1; }
            else { retSig = cpp; retToken = CppNaming.Sanitize(cpp); retKind = 2; }
        }
        key.Append("__r_").Append(retToken);

        string name = "inv_" + key;
        if (seen.Add(name))
        {
            string fnType = $"{retSig}(*)({string.Join(", ", sigParams)})";
            string call = $"f({string.Join(", ", callArgs)})";
            string body = retKind switch
            {
                0 => $"{call}; return nullptr;",
                1 => $"return (Dn2CppObject*){call};",
                3 => $"return dn2cpp_nfi_wrap({call}, {nfiRetKind});",
                _ => $"{retSig} r = {call}; return dn2cpp_box(retType, &r, sizeof(r));",
            };
            sb.AppendLine($"static Dn2CppObject* {name}(void* fn, [[maybe_unused]] Dn2CppObject* self, " +
                          $"[[maybe_unused]] Dn2CppObject** args, [[maybe_unused]] const Dn2CppTypeInfo* retType) " +
                          $"{{ auto f = ({fnType})fn; {body} }}");
        }
        return name;
    }

    /// <summary>The source parameter names of a method (0-based, indexed by position),
    /// read from the Param metadata table. A parameter with no Param row (or
    /// no name) yields null → ParameterInfo.Name reports null. The handle of a generic
    /// instantiation still resolves the template's Param rows, whose names are stable.</summary>
    private static string?[] ParamNames(MethodInfo m, int count)
    {
        var names = new string?[count];
        try
        {
            var reader = m.Module.Reader;
            var md = reader.GetMethodDefinition(m.Handle);
            foreach (var ph in md.GetParameters())
            {
                var p = reader.GetParameter(ph);
                int seq = p.SequenceNumber; // 0 == return value
                if (seq >= 1 && seq <= count)
                    names[seq - 1] = reader.GetString(p.Name);
            }
        }
        catch (Exception e) when (!Compilation.IsMustEscape(e))
        {
            // Best-effort: a metadata shape we can't read just leaves names null.
        }
        return names;
    }

    /// <summary>The startup type-info binds: for every exception type the runtime raises
    /// itself, the emitted metadata object that has to be copied into the runtime's own
    /// handle before anything runs. The runtime declares those handles with a name, a base
    /// and nothing else — no vtable (so a <c>callvirt</c> of a virtual member declared on
    /// one, ArgumentException.get_ParamName, loaded slot k off a null table), no instance
    /// size (so an object the runtime allocated had no storage for the type's own fields)
    /// and no reflection tables. It cannot know any of them: they are a property of the
    /// transpiled program. The generated code does, so it hands them over here, into the
    /// SAME handle catch/isinst/typeof already name — the alternative, an emitted ti_ next
    /// to the runtime's, is two type-infos for one managed type, and every pointer-identity
    /// test in the runtime (catch matching above all) would then depend on who allocated
    /// the object.</summary>
    private void EmitTypeBinds(StringBuilder sb)
    {
        sb.AppendLine("// ---- runtime type-info binds (exception handles the runtime raises) ----");
        var rows = _typeBinds
            .Select(c => $"{{ {TypeInfoRef(c, "runtime type-info bind")}, &{c.CppTypeInfoDefName} }}")
            .ToList();
        sb.AppendLine(rows.Count == 0
            ? "const Dn2CppTypeBind dn2cpp_type_binds[] = { { nullptr, nullptr } };"
            : $"const Dn2CppTypeBind dn2cpp_type_binds[] = {{ {string.Join(", ", rows)} }};");
        sb.AppendLine($"const int32_t dn2cpp_type_bind_count = {rows.Count};");
        // The vtable slot of System.Exception::get_Message, a program property the runtime
        // cannot know: dn2cpp_exception_message dispatches through it so a derived exception's
        // get_Message override is honored on a base-typed (System.Exception) receiver. -1 in
        // a corelib-less build (no Exception type to slot). Defined only in generated output,
        // like dn2cpp_type_binds above — every consumer of the runtime links generated code.
        sb.AppendLine($"const int32_t dn2cpp_exception_get_message_slot = {_c.ExceptionGetMessageSlot()};");
        EmitArgumentExceptionStore(sb);
        EmitObjectDisposedExceptionStore(sb);
        EmitCultureExceptionStore(sb);
        EmitTypeInitializationExceptionStore(sb);
        EmitItfImplSlots(sb);
        EmitRenamedSlotBodies(sb);
        sb.AppendLine();
        EmitBclMessages(sb);
    }

    /// <summary>Defines <c>dn2cpp_argument_exception_store</c>, which writes what a
    /// runtime-raised argument exception names into the fields ArgumentException
    /// (<c>_paramName</c>) and ArgumentOutOfRangeException (<c>_actualValue</c>) declare.
    /// Only this image's layout places them. An object whose handle the startup bind did
    /// not size for that layout keeps the bare prefix, so the store writes nothing and
    /// says so.</summary>
    private void EmitArgumentExceptionStore(StringBuilder sb)
    {
        var param = BoundInstanceField("System.ArgumentException", "_paramName");
        var actual = BoundInstanceField("System.ArgumentOutOfRangeException", "_actualValue");
        sb.AppendLine("bool dn2cpp_argument_exception_store(Dn2CppObject* e, Dn2CppString* paramName, Dn2CppObject* actualValue)");
        sb.AppendLine("{");
        if (param is var (pcls, pf))
        {
            sb.AppendLine($"    if (e->type->instanceSize < (int32_t)sizeof({pcls.CppStructName}))");
            sb.AppendLine("        return false;");
            sb.AppendLine($"    dn2cpp_gc_store_ref(&(({pcls.CppStructName}*)e)->{pf.CppName}, paramName);");
            if (actual is var (acls, af))
            {
                sb.AppendLine($"    if (actualValue != nullptr && e->type->instanceSize >= (int32_t)sizeof({acls.CppStructName}))");
                sb.AppendLine($"        dn2cpp_gc_store_ref(&(({acls.CppStructName}*)e)->{af.CppName}, actualValue);");
            }
            sb.AppendLine("    return true;");
        }
        else
        {
            sb.AppendLine("    (void)e; (void)paramName; (void)actualValue;");
            sb.AppendLine("    return false;");
        }
        sb.AppendLine("}");
    }

    private void EmitObjectDisposedExceptionStore(StringBuilder sb)
    {
        var name = BoundInstanceField("System.ObjectDisposedException", "_objectName");
        sb.AppendLine("bool dn2cpp_object_disposed_exception_store(Dn2CppObject* e, Dn2CppString* objectName)");
        sb.AppendLine("{");
        if (name is var (cls, field))
        {
            sb.AppendLine($"    if (e->type->instanceSize < (int32_t)sizeof({cls.CppStructName}))");
            sb.AppendLine("        return false;");
            sb.AppendLine($"    dn2cpp_gc_store_ref(&(({cls.CppStructName}*)e)->{field.CppName}, objectName);");
            sb.AppendLine("    return true;");
        }
        else
        {
            sb.AppendLine("    (void)e; (void)objectName;");
            sb.AppendLine("    return false;");
        }
        sb.AppendLine("}");
    }

    private void EmitTypeInitializationExceptionStore(StringBuilder sb)
    {
        var name = BoundInstanceField("System.TypeInitializationException", "_typeName");
        sb.AppendLine("static void dn2cpp_image_type_initialization_exception_store(Dn2CppObject* e, Dn2CppString* typeName)");
        sb.AppendLine("{");
        if (name is var (cls, field))
        {
            sb.AppendLine($"    if (e->type->instanceSize >= (int32_t)sizeof({cls.CppStructName}))");
            sb.AppendLine($"        dn2cpp_gc_store_ref(&(({cls.CppStructName}*)e)->{field.CppName}, typeName);");
        }
        else
        {
            sb.AppendLine("    (void)e; (void)typeName;");
        }
        sb.AppendLine("}");
    }

    private void EmitCultureExceptionStore(StringBuilder sb)
    {
        var name = BoundInstanceField("System.Globalization.CultureNotFoundException", "_invalidCultureName");
        var id = BoundInstanceField("System.Globalization.CultureNotFoundException", "_invalidCultureId");
        sb.AppendLine("static bool dn2cpp_image_culture_exception_store(Dn2CppObject* e, Dn2CppString* invalidCultureName, int32_t invalidCultureId)");
        sb.AppendLine("{");
        if (name is var (cls, nf) && id is var (_, idf)
            && idf.Type.Class is { } nullable
            && nullable.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == "hasValue") is { } hasValue
            && nullable.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == "value") is { } value)
        {
            sb.AppendLine($"    if (e->type->instanceSize < (int32_t)sizeof({cls.CppStructName}))");
            sb.AppendLine("        return false;");
            sb.AppendLine($"    dn2cpp_gc_store_ref(&(({cls.CppStructName}*)e)->{nf.CppName}, invalidCultureName);");
            sb.AppendLine($"    (({cls.CppStructName}*)e)->{idf.CppName}.{hasValue.CppName} = invalidCultureName == nullptr;");
            sb.AppendLine($"    (({cls.CppStructName}*)e)->{idf.CppName}.{value.CppName} = invalidCultureId;");
            sb.AppendLine("    return true;");
        }
        else
        {
            sb.AppendLine("    (void)e; (void)invalidCultureName; (void)invalidCultureId;");
            sb.AppendLine("    return false;");
        }
        sb.AppendLine("}");
    }

    /// <summary>Emits <c>dn2cpp_itf_impl_slots</c>: when the image binds delegates through
    /// reflection and <c>reflection trimming</c> is on, the class slots of Object's virtual
    /// members once, then one row per recorded interface of a stripped receiver
    /// (<see cref="_itfImplSlotRows"/>), identical slot arrays shared, and always the
    /// symbols, so the runtime links.</summary>
    private void EmitItfImplSlots(StringBuilder sb)
    {
        var rows = new List<string>();
        var pooled = new Dictionary<string, string>(StringComparer.Ordinal);
        string Pool(int[] slots)
        {
            string init = string.Join(", ", slots);
            if (!pooled.TryGetValue(init, out var sym))
            {
                sym = $"itfimpl_{pooled.Count}";
                pooled[init] = sym;
                sb.AppendLine($"static const int32_t {sym}[] = {{ {init} }};");
            }
            return sym;
        }
        if (_c.NeedsReflectionDelegateBind && _c.TrimsReflection && _c.ObjectVirtualSlots() is { } objectSlots)
            rows.Add($"{{ nullptr, &dn2cpp_object_type, {Pool(objectSlots)}, {objectSlots.Length} }}");
        foreach (var (cls, itf, slots) in _itfImplSlotRows)
            rows.Add($"{{ {TypeInfoRef(cls, "interface implementation slots")}, "
                + $"{TypeInfoRef(itf, "interface implementation slots")}, {Pool(slots)}, {slots.Length} }}");
        sb.AppendLine(rows.Count == 0
            ? "const Dn2CppItfImplSlots dn2cpp_itf_impl_slots[] = { { nullptr, nullptr, nullptr, 0 } };"
            : $"const Dn2CppItfImplSlots dn2cpp_itf_impl_slots[] = {{ {string.Join(", ", rows)} }};");
        sb.AppendLine($"const int32_t dn2cpp_itf_impl_slot_count = {rows.Count};");
    }

    /// <summary>Emits <c>dn2cpp_renamed_slot_bodies</c> from <see cref="_renamedSlotRows"/>:
    /// one row per filler whose type-infos this emission defines, and always the symbols,
    /// so the runtime links.</summary>
    private void EmitRenamedSlotBodies(StringBuilder sb)
    {
        var rows = new List<string>();
        foreach (var (cls, itf, key, filler) in _renamedSlotRows)
        {
            if (!TypeInfoSymbolDefined(cls.CppTypeInfoName)
                || (itf is not null && !TypeInfoSymbolDefined(itf.CppTypeInfoName))
                || !TypeInfoSymbolDefined(filler.DeclaringClass.CppTypeInfoName))
                continue;
            int classSlot = filler.VtableSlot >= 0 && filler.VtableSlot < cls.Vtable.Count
                && cls.Vtable[filler.VtableSlot] == filler
                ? _c.EmittedClassSlot(cls, filler.VtableSlot)
                : -1;
            string owner = itf is null ? "&dn2cpp_object_type" : TypeInfoRef(itf, "renamed slot owner");
            rows.Add($"{{ {TypeInfoRef(cls, "renamed slot receiver")}, {owner}, {key}, "
                + $"{TypeInfoRef(filler.DeclaringClass, "renamed slot body")}, "
                + $"{System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(filler.Handle)}, {classSlot} }}");
        }
        sb.AppendLine(rows.Count == 0
            ? "const Dn2CppRenamedSlotBody dn2cpp_renamed_slot_bodies[] = { { nullptr, nullptr, 0, nullptr, 0, -1 } };"
            : $"const Dn2CppRenamedSlotBody dn2cpp_renamed_slot_bodies[] = {{ {string.Join(", ", rows)} }};");
        sb.AppendLine($"const int32_t dn2cpp_renamed_slot_body_count = {rows.Count};");
    }

    /// <summary>The instance field <paramref name="field"/> of the runtime-raised type
    /// <paramref name="type"/> when this emission binds that type's layout into the
    /// runtime's handle, else null.</summary>
    private (ClassInfo Class, FieldInfo Field)? BoundInstanceField(string type, string field) =>
        _typeBinds.FirstOrDefault(c => c.FullName == type) is { } cls
            && cls.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == field) is { } fi
            ? (cls, fi)
            : null;

    private void EmitThrowHelperArgumentNames(CppOutput o)
    {
        foreach (var module in _c.Modules)
        {
            if (!_literals.ExceptionArgumentModules.Contains(module))
                continue;
            string signature = $"const char* {ThrowHelperResources.ArgumentLookup(module)}(int32_t argument)";
            o.Header.AppendLine(signature + ";");
            var lookup = o.BeginDataBlock();
            lookup.AppendLine(signature);
            lookup.AppendLine("{");
            lookup.AppendLine("    switch (argument)");
            lookup.AppendLine("    {");
            foreach (var entry in ThrowHelperResources.ArgumentNames(module))
                lookup.AppendLine($"        case {entry.Key}: return {CppUtf8Literal(entry.Value)};");
            lookup.AppendLine("        default: return nullptr;");
            lookup.AppendLine("    }");
            lookup.AppendLine("}");
        }
    }

    /// <summary>The SR texts the C++ runtime's own throw sites raise, folded in
    /// here for the reason every other SR read is: at run time the table they live in may
    /// have been dropped (<c>--no-manifest-resources</c>), and a fault that faults building
    /// its own message is uncatchable. Keyed by resource NAME, so a runtime asking for a key
    /// this table lacks reads null and falls back to Exception.Message's type-name text
    /// rather than reading a neighbour's sentence. <see cref="BclMessages"/> owns the
    /// list.</summary>
    private void EmitBclMessages(StringBuilder sb)
    {
        sb.AppendLine("// ---- BCL exception message texts (runtime throw sites) ----");
        var rows = new List<string>();
        foreach (string key in BclMessages.Keys)
        {
            string? text = _c.BclMessageText(key);
            rows.Add($"{{ \"{key}\", {(text is null ? "nullptr" : "\"" + CLiteral(text) + "\"")} }}");
        }
        sb.AppendLine($"const Dn2CppBclMessage dn2cpp_bcl_messages[] = {{ {string.Join(", ", rows)} }};");
        sb.AppendLine($"const int32_t dn2cpp_bcl_message_count = {rows.Count};");
        sb.AppendLine();
    }

    /// <summary>Body of a C++ narrow string literal for arbitrary resource text (the
    /// message table's only producer): SR strings carry quotes and newlines.</summary>
    private static string CLiteral(string s) => s
        .Replace("\\", "\\\\").Replace("\"", "\\\"")
        .Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");

    // Patch imports bind the names written by the matching base's ABI manifest.
    // Standalone console images need names only for definitions and ordinary types.
    private bool UseStructuralTypeNames => !_hotUpdateBase && _backend is ConsoleBackend;

    private readonly HashSet<string> _namelessTypeInfos = new(StringComparer.Ordinal);
    // Positions in the runtime's dn2cpp_type_registry_handle order: named rows, then
    // the identity index.
    private readonly Dictionary<string, int> _typeRegistryIndices = new(StringComparer.Ordinal);
    private int _typeRegistryHandleCount;

    /// <summary>Assembly-scoped names resolve leaves and generic definitions.
    /// Handles without a name (constructed types, structurally named arrays) live in a
    /// pointer-only identity index for structural lookup and enumeration.</summary>
    private void EmitTypeRegistry(StringBuilder sb, HashSet<string>? compiledAssemblies)
    {
        sb.AppendLine("// ---- type name registry (Type.GetType) ----");
        var seen = new HashSet<(string Name, string? Assembly)>();
        var rows = new List<(string Name, string Handle, int Rank, bool ParentWinner)>();
        var identity = new List<string>();
        // A handle's first row decides its position: >= 0 a named row, < 0 ~(identity entry).
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        var caseRanks = BuildTypeNameCaseRanks();
        // Nested folded lookup compares siblings only after its exact parent is chosen.
        var maxSiblingRanks = new Dictionary<(string Assembly, string Parent), Dictionary<string, int>>();
        foreach (var entry in caseRanks)
        {
            int plus = entry.Key.Name.LastIndexOf('+');
            string parent = plus < 0 ? "" : entry.Key.Name.Substring(0, plus);
            string simple = plus < 0 ? entry.Key.Name : entry.Key.Name.Substring(plus + 1);
            var group = (entry.Key.Assembly, parent);
            if (!maxSiblingRanks.TryGetValue(group, out var folded))
            {
                folded = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                maxSiblingRanks.Add(group, folded);
            }
            if (!folded.TryGetValue(simple, out int best) || entry.Value > best)
                folded[simple] = entry.Value;
        }
        bool ParentWinner(string name, string? assembly)
        {
            if (assembly is null)
                return true;
            for (int plus = name.IndexOf('+'); plus >= 0; plus = name.IndexOf('+', plus + 1))
            {
                string ancestor = name.Substring(0, plus);
                int parentCut = ancestor.LastIndexOf('+');
                string parent = parentCut < 0 ? "" : ancestor.Substring(0, parentCut);
                string simple = parentCut < 0 ? ancestor : ancestor.Substring(parentCut + 1);
                if (caseRanks.TryGetValue((assembly, ancestor), out int parentRank)
                    && maxSiblingRanks.TryGetValue((assembly, parent), out var folded)
                    && folded.TryGetValue(simple, out int best) && parentRank < best)
                    return false;
            }
            return true;
        }
        void Add(string? name, string handle, string? assembly = null, bool runtimeSeed = false)
        {
            // A nameless handle still belongs to its assembly. The unconditional
            // runtime seed table alone is not evidence of a linked module.
            if (!runtimeSeed && compiledAssemblies is not null && !string.IsNullOrEmpty(assembly))
                compiledAssemblies.Add(assembly);
            if (name is not null && _namelessTypeInfos.Contains(handle.Substring(1)))
                name = null;
            if (name is null)
            {
                if (positions.TryAdd(handle, ~identity.Count))
                    identity.Add(handle);
                return;
            }
            if (!seen.Add((name, assembly)))
                return;
            int rank = assembly is not null && caseRanks.TryGetValue((assembly, name), out int known) ? known : 0;
            positions.TryAdd(handle, rows.Count);
            rows.Add((name, handle, rank, ParentWinner(name, assembly)));
        }
        // The seed is DERIVED from the three runtime type-info tables, never listed here:
        // typeof asks them through ClassInfo.CppTypeInfoName, so a second list is a second
        // answer, and the direction it fails in is silent — Type.GetType answering null
        // about a type typeof hands back a live handle for. It also gives the hot-update
        // loader every runtime-raised exception name: a BPI catch clause is a type import
        // resolved through this table, an unresolved one binds to null WITHOUT failing the
        // load, and eh_catch_matches aborts the process the first time it is tested.
        foreach (var (name, handle) in CoreIntrinsics.RuntimeTypeInfoRows())
            Add(name, handle, CoreIntrinsics.RuntimeTypeInfoAssemblyName(name), runtimeSeed: true);
        // A runtime-template level is not a CLR type. Its synthesized clones
        // are interned separately by definition and ordered arguments.
        foreach (var cls in EmittedClasses.Where(c => !c.IsEnum && !IsCanonicalWorld(c)
                     && !IsRuntimeTemplateLevel(c)))
            Add(Compilation.ReflectionTypeName(cls), TypeInfoRef(cls, "type-name registry row"), cls.Module.AssemblyName);
        foreach (var en in _c.ReferencedTypes.Where(c => c.IsEnum))
            Add(Compilation.ReflectionTypeName(en), TypeInfoRef(en, "type-name registry row (enum)"), en.Module.AssemblyName);
        // The minimal type-infos of the referenced intrinsics (StringBuilder, CultureInfo,
        // the SIMD vectors, …): a lowering already names each handle, so leaving them out
        // made Type.GetType answer null about a type typeof answers about — and, for a
        // closed intrinsic generic, made MakeGenericType and the composed-name resolution
        // find no candidate at all (both scan this table). Identity is safe because the row
        // names an EXISTING handle rather than minting one: ReferencedIntrinsicTypeInfos
        // selects exactly the classes whose body-path type-info expression IS their own ti_.
        // Placed after the well-known and emitted rows, so this loop can only fill a gap.
        foreach (var c in _referencedIntrinsicTis)
            Add(Compilation.ReflectionTypeName(c), TypeInfoRef(c, "type-name registry row (referenced intrinsic)"), c.Module.AssemblyName);
        // Generic open-definition handles, keyed by the backtick CLR name so the
        // registry covers every closed instantiation's genericDef. Lets MakeGenericType
        // scan them and (parity with .NET) GetType("Namespace.Type`N") resolve the
        // definition. Populated by EmitTypeInfos, which runs before this method.
        foreach (var (defName, sym) in _genericDefSyms)
            Add(Compilation.GenericDefinitionName(defName), "&" + sym, _c.OpenGenericDefHandleByName(defName)?.Module.AssemblyName);
        // Per-element array type names: Type.GetType("System.Int32[]") etc.
        // resolve to the emitted ti_arr_ handle. Populated by EmitArrayTypeInfos (run by
        // EmitTypeInfos, which precedes this method).
        // Keep arrays as suffixes of both registries: the runtime binary-searches
        // the first array in each table before matching the element and rank.
        foreach (var (name, handle) in _arrayTypeSyms)
            Add(name, handle);
        foreach (string handle in _structuralArrayTypeRefs)
            Add(null, handle);
        var forwarders = BuildTypeForwarders(caseRanks,
            new HashSet<string>(seen.Select(entry => entry.Name), StringComparer.OrdinalIgnoreCase));
        if (forwarders.Count != 0)
        {
            sb.Append("static const Dn2CppTypeForwarder dn2cpp_type_forwarders[] = { ");
            for (int i = 0; i < forwarders.Count; i++)
            {
                var row = forwarders[i];
                if (i != 0) sb.Append(", ");
                sb.Append($"{{ {CppUtf8Literal(row.Name)}, {CppUtf8Literal(row.Source)}, "
                    + $"{CppUtf8Literal(row.Target)}, {row.Rank}, "
                    + (ParentWinner(row.Name, row.Source) ? "true" : "false") + " }");
            }
            sb.AppendLine(" };");
        }
        var literalNames = new List<string>();
        sb.Append("const Dn2CppTypeRegEntry dn2cpp_type_registry[] = { ");
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (i != 0) sb.Append(", ");
            // Every alias denotes a byte in the same array. Keep other names'
            // exact UTF-8 literals out of the metadata pool.
            string name;
            if (_metadataNameIds.ContainsKey(row.Name) && IsCLiteralSafe(row.Name))
                name = InternMetadataName(row.Name) + " - md_name_pool";
            else
            {
                if (literalNames.Count == int.MaxValue)
                    throw new InvalidOperationException("Type registry literal index exceeds its range.");
                name = "~" + literalNames.Count;
                literalNames.Add(CppUtf8Literal(row.Name));
            }
            uint fold = (uint)row.Rank | (row.ParentWinner ? 0u : 0x80000000u);
            sb.Append($"{{ {name}, {fold}u, {row.Handle} }}");
        }
        sb.AppendLine(" };");
        if (literalNames.Count != 0)
            sb.AppendLine("static const char* const dn2cpp_type_name_literals[] = { " + string.Join(", ", literalNames) + " };");
        if (identity.Count != 0)
            sb.AppendLine("static const Dn2CppTypeInfo* const dn2cpp_type_identity_index[] = { " + string.Join(", ", identity) + " };");
        string forwarderTable = forwarders.Count == 0 ? "nullptr" : "dn2cpp_type_forwarders";
        string literalTable = literalNames.Count == 0 ? "nullptr" : "dn2cpp_type_name_literals";
        string identityTable = identity.Count == 0 ? "nullptr" : "dn2cpp_type_identity_index";
        sb.AppendLine($"const Dn2CppTypeRegistryInfo dn2cpp_type_registry_info = {{ {rows.Count}, {forwarders.Count}, {forwarderTable}, md_name_pool, {literalTable}, {identityTable}, {identity.Count} }};");
        sb.AppendLine();
        foreach (var (handle, position) in positions)
            _typeRegistryIndices.Add(handle, position >= 0 ? position : rows.Count + ~position);
        _typeRegistryHandleCount = rows.Count + identity.Count;
        BuildAotGenericRegistryRanges(rows, identity);
    }

    private List<int>? _aotGenericRegistryRanges;

    private void BuildAotGenericRegistryRanges(
        List<(string Name, string Handle, int Rank, bool ParentWinner)> named, List<string> identity)
    {
        // 16-bit first index, 15-bit length, one bit for an unclassified run.
        // Preserve the original named-then-identity scan order, including when a
        // definition has multiple disjoint runs or an unknown row precedes a match.
        if (_typeRegistryHandleCount > ushort.MaxValue)
            return;
        var ranges = new List<int>();
        int first = 0, length = 0, missVisits = 0;
        bool unknown = false, hasKnownCandidate = false;
        string? definition = null;
        void FinishRange()
        {
            if (length == 0)
                return;
            ranges.Add(first | (length << 16) | (unknown ? int.MinValue : 0));
            missVisits += unknown ? length + 1 : 1;
            length = 0;
        }
        for (int index = 0; index < _typeRegistryHandleCount; index++)
        {
            string handle = index < named.Count ? named[index].Handle : identity[index - named.Count];
            bool rowUnknown = !_aotGenericRegistryDefinitions.TryGetValue(handle, out string? rowDefinition);
            if (!rowUnknown && rowDefinition is null)
                FinishRange();
            else
            {
                if (unknown != rowUnknown || definition != rowDefinition || length == 0x7fff)
                    FinishRange();
                if (length == 0)
                {
                    first = index;
                    unknown = rowUnknown;
                    definition = rowDefinition;
                }
                length++;
                hasKnownCandidate |= !rowUnknown;
            }
        }
        FinishRange();
        // Leave unhelpful indexes out of the image. Oversized images, old output
        // and lookups before generated startup also use the original scan.
        if (hasKnownCandidate && missVisits <= _typeRegistryHandleCount / 2)
            _aotGenericRegistryRanges = ranges;
    }

    /// <summary>Runtime-instantiation template rows: one per eligible template
    /// chain level, keyed by the level's open-definition handle so
    /// <c>dn2cpp_type_make_generic</c> can clone the level's emitted metadata for
    /// an instantiation the AOT image lacks (base levels are looked up by their
    /// template ti when the clone synthesizes its base chain). The two symbols
    /// define unconditionally — the runtime references them in every build.</summary>
    private void EmitRuntimeTemplates(StringBuilder sb)
    {
        var rows = new List<string>();
        var seen = new HashSet<ClassInfo>();
        var sources = new List<(string DefName, ClassInfo Level)>();
        // A rooted definition retains its callable constructors; an intermediate
        // source can retain only the constructors reached through its derived type.
        foreach (var (defName, tmpl, _) in _c.EligibleRuntimeTemplates)
            sources.Add((defName, tmpl));
        foreach (var (defName, _, levels) in _c.EligibleRuntimeTemplates)
            foreach (var level in levels)
                sources.Add((defName, level));
        foreach (var (defName, lv) in sources)
        {
            if (!seen.Add(lv))
                continue;
            string levelDef = GenericDefInfo(lv) is { } gdi
                    && _genericDefSyms.TryGetValue(gdi.DefName, out var sym)
                ? "&" + sym
                : throw new InvalidOperationException(
                    $"runtime template {lv.FullName}: no gendef symbol (def {defName})");
            var desc = _c.RuntimeTemplateSlotDescriptor(lv);
            var baseProjection = Compilation.RuntimeTemplateBaseProjection(lv);
            string baseExpr = "nullptr";
            if (baseProjection.Length > 0)
            {
                baseExpr = "baseargs_" + lv.CppName;
                sb.AppendLine($"static const int32_t {baseExpr}[] = {{ {string.Join(", ", baseProjection)} }};");
            }
            string descExpr = "nullptr";
            if (desc.Length > 0)
            {
                string descSym = "rgctxdesc_" + lv.CppName;
                sb.AppendLine($"static const int32_t {descSym}[] = {{ {string.Join(", ", desc)} }};");
                descExpr = descSym;
            }
            var bindings = new List<string>();
            int pathSequence = 0;
            if (_bindingTypeArguments.TryGetValue(lv, out var signatures))
                foreach (var signature in signatures)
            {
                var path = new List<string>();
                void Add(int argument, string type)
                {
                    string pathExpr = "nullptr";
                    if (path.Count > 0)
                    {
                        pathExpr = $"bindpath_{lv.CppName}_{pathSequence++}";
                        sb.AppendLine($"static const Dn2CppBindingTypePath {pathExpr}[] = {{ {string.Join(", ", path)} }};");
                    }
                    int depth = BindingPointerDepth(signature.Type);
                    bindings.Add($"{{ {signature.Token}, {signature.Parameter}, {argument}, {type}, {pathExpr}, {path.Count}, {depth}, nullptr }}");
                }
                void Walk(TypeDesc type, BindingTypeArgumentPattern pattern)
                {
                    if (pattern.Index >= 0)
                    {
                        if (pattern.Index < lv.Context.TypeArgs.Length
                            && Compilation.ContainsCanonPlaceholder(lv.Context.TypeArgs[pattern.Index]))
                            Add(pattern.Index, "nullptr");
                        return;
                    }
                    if (pattern.Arguments is { } args && type is { Kind: TypeKind.Class, Class: { } cls }
                        && cls.Context.TypeArgs.Length == args.Length
                        && GenericDefInfo(cls) is { } definition
                        && _genericDefSyms.TryGetValue(definition.DefName, out var symbol))
                    {
                        Add(-2, "&" + symbol);
                        for (int i = 0; i < args.Length; i++)
                        {
                            path.Add($"{{ &{symbol}, {i} }}");
                            Walk(cls.Context.TypeArgs[i], args[i]);
                            path.RemoveAt(path.Count - 1);
                        }
                    }
                    else if (!Compilation.ContainsCanonPlaceholder(type) && !Compilation.ContainsGenericVar(type))
                    {
                        string? known = type.Kind == TypeKind.Primitive
                            ? type.IsVoid ? "&dn2cpp_void_type" : MethodCompiler.TypeInfoExprOf(type)
                            : type is { Kind: TypeKind.Class, Class: { } literal }
                                && TypeInfoSymbolDefined(literal.CppTypeInfoName)
                                ? TypeInfoRef(literal, "binding signature constant") : null;
                        if (known is not null)
                            Add(-1, known);
                    }
                }
                var referent = signature.Type;
                while (referent is { Kind: TypeKind.ByRef or TypeKind.Pointer, IsFunctionPointer: false, Element: { } element })
                    referent = element;
                Walk(referent, signature.Pattern);
            }
            if (_bindingFunctionPointers.TryGetValue(lv, out var functionPointers))
                foreach (var pointer in functionPointers)
                {
                    string signatureExpr = EmitBindingSignature(sb, pointer.Binding);
                    bindings.Add($"{{ {pointer.Token}, {pointer.Parameter}, -3, nullptr, nullptr, 0, {BindingPointerDepth(pointer.Type)}, {signatureExpr} }}");
                }
            string bindingsExpr = "nullptr";
            if (bindings.Count > 0)
            {
                bindingsExpr = "bindargs_" + lv.CppName;
                sb.AppendLine($"static const Dn2CppBindingTypeArgument {bindingsExpr}[] = {{ {string.Join(", ", bindings)} }};");
            }
            rows.Add($"{{ {levelDef}, {TypeInfoRef(lv, "runtime template row")}, {descExpr}, "
                + $"{desc.Length}, {lv.Context.TypeArgs.Length}, {bindingsExpr}, {bindings.Count}, {_bindingStandInExpr}, {_bindingStandInCount}, {baseExpr}, {baseProjection.Length} }}");
        }
        sb.AppendLine("// ---- runtime-instantiation templates (MakeGenericType clone sources) ----");
        if (rows.Count == 0)
        {
            sb.AppendLine("const Dn2CppRuntimeTemplate* const dn2cpp_runtime_templates = nullptr;");
        }
        else
        {
            sb.AppendLine($"static const Dn2CppRuntimeTemplate dn2cpp_runtime_template_rows[] = {{ {string.Join(", ", rows)} }};");
            sb.AppendLine("const Dn2CppRuntimeTemplate* const dn2cpp_runtime_templates = dn2cpp_runtime_template_rows;");
        }
        sb.AppendLine($"const int32_t dn2cpp_runtime_template_count = {rows.Count};");
        sb.AppendLine();
    }

    internal sealed class BindingSignature
    {
        internal readonly int Kind;
        internal readonly TypeDesc? Type;
        internal readonly int Value;
        internal readonly BindingSignature[] Children;

        internal BindingSignature(int kind = 0, TypeDesc? type = null, int value = 0, BindingSignature[]? children = null)
        {
            Kind = kind;
            Type = type;
            Value = value;
            Children = children ?? Array.Empty<BindingSignature>();
        }
    }

    private readonly Dictionary<string, BindingSignature?> _bindingStandIns = new(StringComparer.Ordinal);
    private readonly Dictionary<ClassInfo, List<(int Token, int Parameter, TypeDesc Type, BindingSignature Binding)>> _bindingFunctionPointers = new();
    private readonly HashSet<(MethodInfo, int)> _bindingFunctionPointerMethods = new();
    private int _bindingSignatureSequence;
    private string _bindingStandInExpr = "nullptr";
    private int _bindingStandInCount;

    private static int BindingPointerDepth(TypeDesc type)
    {
        if (type.Kind == TypeKind.ByRef)
            type = type.Element!;
        int depth = 0;
        while (type is { Kind: TypeKind.Pointer, IsFunctionPointer: false, Element: { } element })
        {
            depth++;
            type = element;
        }
        return Math.Max(0, depth - 1 - ReturnPointerDepthMask);
    }

    private void NoteBindingFunctionPointer(MethodInfo method, int parameter, TypeDesc type, BindingSignature signature)
    {
        var cls = method.DeclaringClass;
        if (!IsRuntimeTemplateLevel(cls) || !_bindingFunctionPointerMethods.Add((method, parameter)))
            return;
        if (!_bindingFunctionPointers.TryGetValue(cls, out var rows))
            _bindingFunctionPointers[cls] = rows = new();
        rows.Add((System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(method.Handle), parameter, type, signature));
    }

    private string EmitBindingSignature(StringBuilder sb, BindingSignature signature, bool query = false)
    {
        if (signature.Kind == 0 && signature.Type is { Kind: TypeKind.SZArray or TypeKind.MDArray, Element: { } element } array)
            signature = new BindingSignature(array.Kind == TypeKind.SZArray ? 6 : 7, value: array.Rank,
                children: new[] { new BindingSignature(type: element) });
        if (signature.Kind == 0 && signature.Type is { Kind: TypeKind.Class, Class: { } opaque }
            && opaque.Context.TypeArgs.Length > 0
            && (!query || !TypeInfoSymbolDefined(opaque.CppTypeInfoName))
            && !Compilation.ContainsCanonPlaceholder(signature.Type) && !Compilation.ContainsGenericVar(signature.Type))
            // Binding paths traverse generic arguments even when a query-only
            // dependency happened to give the closed leaf its own type-info.
            signature = new BindingSignature(4, signature.Type,
                children: opaque.Context.TypeArgs.Select(t => new BindingSignature(type: t)).ToArray());
        string symbol = "bindsig_" + _bindingSignatureSequence++;
        var children = new List<string>();
        foreach (var child in signature.Children)
        {
            string childSymbol = EmitBindingSignature(sb, child, query);
            children.Add("*" + childSymbol);
        }
        string childExpr = "nullptr";
        if (children.Count > 0)
        {
            childExpr = symbol + "_children";
            sb.AppendLine($"static const Dn2CppBindingSignature {childExpr}[] = {{ {string.Join(", ", children)} }};");
        }
        string type = "nullptr";
        string name = "nullptr";
        int kind = signature.Kind;
        if (signature.Type is { } t)
        {
            t = ReflectionIdentityType(t);
            if (kind == 4 && t is { Kind: TypeKind.Class, Class: { } generic }
                && GenericDefInfo(generic) is { } definition)
            {
                name = "\"" + CLiteral(Compilation.GenericDefinitionName(definition.DefName)) + "\"";
                if (_genericDefSyms.TryGetValue(definition.DefName, out var defSymbol))
                    type = "&" + defSymbol;
            }
            else if (kind == 0 && !Compilation.ContainsCanonPlaceholder(t) && !Compilation.ContainsGenericVar(t))
                type = t.Kind == TypeKind.Primitive
                    ? t.IsVoid ? "&dn2cpp_void_type" : MethodCompiler.TypeInfoExprOf(t) ?? "nullptr"
                    : t is { Kind: TypeKind.Class, Class: { } literal } && TypeInfoSymbolDefined(literal.CppTypeInfoName)
                        ? TypeInfoRef(literal, "binding signature leaf") : "nullptr";
            if (kind == 0 && !Compilation.ContainsCanonPlaceholder(t) && !Compilation.ContainsGenericVar(t)
                && t is { Kind: TypeKind.Class, Class: { GenericArity: 0 } named }
                && named.Context.TypeArgs.Length == 0)
            {
                if (type == "nullptr")
                    kind = 8;
                name = "\"" + CLiteral(Compilation.ReflectionTypeName(named)) + "\"";
            }
        }
        sb.AppendLine($"static const Dn2CppBindingSignature {symbol} = {{ {kind}, {type}, {signature.Value}, {childExpr}, {children.Count}, {name} }};");
        return "&" + symbol;
    }

    private static bool BindingSignaturesAgree(BindingSignature a, BindingSignature b)
    {
        if (a.Kind != b.Kind || a.Value != b.Value || a.Children.Length != b.Children.Length)
            return false;
        if (a.Type is null ? b.Type is not null : b.Type is null
            || Compilation.IdentityMangle(a.Type) != Compilation.IdentityMangle(b.Type))
            return false;
        for (int i = 0; i < a.Children.Length; i++)
            if (!BindingSignaturesAgree(a.Children[i], b.Children[i]))
                return false;
        return true;
    }

    private void EmitBindingStandIns(StringBuilder sb)
    {
        var rows = new List<string>();
        foreach (var pair in _bindingStandIns)
            if (pair.Value is { } signature)
                rows.Add($"{{ &{pair.Key}, {EmitBindingSignature(sb, signature)} }}");
        _bindingStandInCount = rows.Count;
        if (rows.Count > 0)
        {
            _bindingStandInExpr = "dn2cpp_binding_stand_in_rows";
            sb.AppendLine($"static const Dn2CppBindingStandIn {_bindingStandInExpr}[] = {{ {string.Join(", ", rows)} }};");
        }
    }

    private readonly Dictionary<ClassInfo, List<(int Token, int Parameter, TypeDesc Type, BindingTypeArgumentPattern Pattern)>> _bindingTypeArguments = new();
    private readonly HashSet<MethodInfo> _bindingTypeArgumentMethods = new();

    // Called while the reflected row already reads this signature. No unreflected
    // member signature is completed by the later template-registry emission.
    private void NoteBindingTypeArguments(ClassInfo cls, MethodInfo method, TypeDesc returnType,
        IReadOnlyList<TypeDesc> parameters)
    {
        if (!IsRuntimeTemplateLevel(cls) || method.Handle.IsNil || !_bindingTypeArgumentMethods.Add(method))
            return;
        MethodSignature<BindingTypeArgumentPattern> signature;
        try
        {
            var definition = method.Module.Reader.GetMethodDefinition(method.Handle);
            if (definition.GetGenericParameters().Count != 0)
                return;
            signature = definition.DecodeSignature(new BindingTypeArgumentProvider(), null);
        }
        catch (Exception e) when (!Compilation.IsMustEscape(e))
        {
            return;
        }
        if (!_bindingTypeArguments.TryGetValue(cls, out var entries))
            _bindingTypeArguments[cls] = entries = new();
        int token = System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(method.Handle);
        void Add(TypeDesc type, int parameter, BindingTypeArgumentPattern pattern)
        {
            if (pattern.Wrapped && Compilation.ContainsCanonPlaceholder(type))
                entries.Add((token, parameter, type, pattern));
        }
        Add(returnType, -1, signature.ReturnType);
        for (int i = 0; i < signature.ParameterTypes.Length; i++)
            Add(parameters[i], i, signature.ParameterTypes[i]);
    }

    private sealed class BindingTypeArgumentPattern
    {
        public readonly int Index;
        public readonly bool Wrapped;
        public readonly BindingTypeArgumentPattern[]? Arguments;

        public BindingTypeArgumentPattern(int index = -1, bool wrapped = false, BindingTypeArgumentPattern[]? arguments = null)
        {
            Index = index;
            Wrapped = wrapped;
            Arguments = arguments;
        }
    }

    // Preserve variable positions and generic argument paths without decoding
    // named types or instantiating classes. The reflected row supplies their types.
    private sealed class BindingTypeArgumentProvider : ISignatureTypeProvider<BindingTypeArgumentPattern, object?>
    {
        private static readonly BindingTypeArgumentPattern Unknown = new();
        public BindingTypeArgumentPattern GetGenericTypeParameter(object? genericContext, int index) => new(index);
        public BindingTypeArgumentPattern GetGenericMethodParameter(object? genericContext, int index) => Unknown;
        public BindingTypeArgumentPattern GetByReferenceType(BindingTypeArgumentPattern elementType) =>
            new(elementType.Index, true, elementType.Arguments);
        public BindingTypeArgumentPattern GetPointerType(BindingTypeArgumentPattern elementType) =>
            new(elementType.Index, true, elementType.Arguments);
        public BindingTypeArgumentPattern GetModifiedType(BindingTypeArgumentPattern modifier, BindingTypeArgumentPattern unmodifiedType, bool isRequired) => unmodifiedType;
        public BindingTypeArgumentPattern GetPinnedType(BindingTypeArgumentPattern elementType) => elementType;
        public BindingTypeArgumentPattern GetPrimitiveType(PrimitiveTypeCode typeCode) => Unknown;
        public BindingTypeArgumentPattern GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => Unknown;
        public BindingTypeArgumentPattern GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => Unknown;
        public BindingTypeArgumentPattern GetSZArrayType(BindingTypeArgumentPattern elementType) => Unknown;
        public BindingTypeArgumentPattern GetArrayType(BindingTypeArgumentPattern elementType, ArrayShape shape) => Unknown;
        public BindingTypeArgumentPattern GetGenericInstantiation(BindingTypeArgumentPattern genericType,
            System.Collections.Immutable.ImmutableArray<BindingTypeArgumentPattern> typeArguments) => new(arguments: typeArguments.ToArray());
        public BindingTypeArgumentPattern GetFunctionPointerType(MethodSignature<BindingTypeArgumentPattern> signature) => Unknown;
        public BindingTypeArgumentPattern GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
    }

    // The assembly registry also covers reference-only inputs for name lookup.
    // Discovery is restricted to owners of emitted bodies and type identities.
    private void EmitCompiledAssemblies(CppOutput output, HashSet<string> names, List<MethodInfo> methods)
    {
        names.Add(_c.AppModule.AssemblyName);
        names.Add("System.Private.CoreLib");
        if (_c.IntrinsicAssemblyOwners is { } owners)
            names.UnionWith(owners);
        foreach (var method in methods)
            names.Add(method.Module.AssemblyName);
        // A preservation root can retain a runtime handle without a referencing IL token.
        foreach (var type in _c.ReferencedTypes.Concat(_c.ForceEmittedClasses))
            if (CoreIntrinsics.RuntimeTypeInfoSymbol(type) is not null)
                names.Add(type.Module.AssemblyName);
        names.Remove("");
        output.Header.AppendLine($"inline constexpr int32_t dn2cpp_compiled_assembly_count = {names.Count};");
        output.Header.AppendLine("extern const char* const dn2cpp_compiled_assemblies[];");
        var literals = names.OrderBy(n => n, StringComparer.Ordinal).Select(CppUtf8Literal);
        output.Data.AppendLine($"const char* const dn2cpp_compiled_assemblies[] = {{ {string.Join(", ", literals)} }};");
    }

    private static string AssemblyReferenceDisplayName(MetadataReader reader, AssemblyReference reference)
    {
        // Keep full keys and avoid resolving cultures on the compiler host.
        // Empty culture and token must round-trip as neutral and null, not omitted.
        return new AssemblyNameInfo(reader.GetString(reference.Name), reference.Version,
            reader.GetString(reference.Culture), (System.Reflection.AssemblyNameFlags)reference.Flags,
            reader.GetBlobContent(reference.PublicKeyOrToken)).FullName;
    }

    /// <summary>Assembly registry: one entry per loaded module (app + -r references),
    /// keyed by assembly simple name, with the module's reflectable assembly-level custom attributes.
    /// Backs Assembly.GetCustomAttributes/IsDefined on any Assembly handle
    /// (Type.Assembly / GetEntryAssembly). The attribute rows follow the same
    /// conditional bound as the member tables: an attribute renders only when its ctor
    /// was reached (a recognized attribute read selects it), so a program that never
    /// reflects attributes gets name-only rows.</summary>
    private void EmitAssemblyRegistry(CppOutput output)
    {
        var sb = output.Data;
        sb.AppendLine("// ---- assembly registry (Assembly identity + assembly-level custom attributes) ----");
        var rows = new List<string>();
        var references = _c.NeedsAssemblyReferences ? new List<int>() : null;
        var offsets = _c.NeedsAssemblyReferences ? new List<int> { 0 } : null;
        var seen = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (var module in _c.Modules)
        {
            string name = module.AssemblyName;
            if (name.Length == 0 || !seen.Add(name))
                continue;
            // Keep the manifest's ordered identities, including facades and references
            // absent from the load set. Resolving them would substitute definition versions.
            if (references is not null)
            {
                foreach (var handle in module.Reader.AssemblyReferences)
                {
                    var reference = module.Reader.GetAssemblyReference(handle);
                    references.Add(_literals.GetOrAddIndex(AssemblyReferenceDisplayName(module.Reader, reference)));
                }
                offsets!.Add(references.Count);
            }
            var definitions = output.BeginDataBlock();
            (string Expr, int Count) ca = ("nullptr", 0);
            var moduleAttributes = BuildAttrTable(definitions, $"module{module.Index}", module,
                module.Reader.GetModuleDefinition().GetCustomAttributes());
            // Identity pieces for the .NET display name (Assembly.FullName /
            // Type.AssemblyQualifiedName / AssemblyName): the metadata version,
            // culture ("neutral" when empty, as displayed) and the public-key
            // token derived from the assembly's public key (null when unsigned —
            // the runtime prints "null", matching real .NET).
            string version = "nullptr", culture = "nullptr", pkt = "nullptr";
            try
            {
                var def = module.Reader.GetAssemblyDefinition();
                ca = BuildAttrTable(definitions, $"assembly{module.Index}", module,
                    def.GetCustomAttributes());
                version = $"\"{def.Version.Major}.{def.Version.Minor}.{def.Version.Build}.{def.Version.Revision}\"";
                string cultureName = module.Reader.GetString(def.Culture);
                culture = cultureName.Length == 0 ? "\"neutral\"" : $"\"{cultureName}\"";
                if (PublicKeyTokenOf(module.Reader, def) is { } token)
                    pkt = $"\"{token}\"";
            }
            catch (Exception e) when (!Compilation.IsMustEscape(e))
            {
                // A module without a decodable assembly definition keeps a name-only row.
            }
            var res = BuildManifestResourceTable(definitions, module, output.SplitData);
            // [assembly: NeutralResourcesLanguage(...)], read only when the program reads
            // manifest resources at all: EVERY BCL assembly declares this attribute, so an
            // unconditional read would lengthen the registry row of every program to carry
            // a fact none of them can ask about.
            (string? Culture, bool Satellite) nrl = res.Count != 0 || res.Dropped
                ? NeutralResourcesLanguageOf(module) : (null, false);
            // The resource members are appended only when there is something to say — a
            // table to name, or the resourcesDropped bit: a shorter row zero-fills the
            // rest (the struct's trailing-member 0-fill convention), so a program that
            // reads no manifest resource emits exactly the text it always did. A dropped
            // assembly whose roots kept nothing carries `nullptr, 0, 1` — the bit is what
            // makes a run-time miss throw instead of lying with null. The initializers are
            // POSITIONAL, so a neutral-language column obliges the three before it.
            string tail = nrl.Culture is not null
                    ? $", {res.Expr}, {res.Count}, {(res.Dropped ? 1 : 0)}, "
                      + $"{CppUtf8Literal(nrl.Culture)}, {(nrl.Satellite ? 1 : 0)}"
                : res.Dropped ? $", {res.Expr}, {res.Count}, 1"
                : res.Count == 0 ? "" : $", {res.Expr}, {res.Count}";
            if (moduleAttributes.Count != 0)
                tail = $", {res.Expr}, {res.Count}, {(res.Dropped ? 1 : 0)}, "
                    + $"{(nrl.Culture is null ? "nullptr" : CppUtf8Literal(nrl.Culture))}, {(nrl.Satellite ? 1 : 0)}, "
                    + $"{moduleAttributes.Expr}, {moduleAttributes.Count}";
            rows.Add($"{{ \"{name}\", {ca.Expr}, {ca.Count}, {version}, {culture}, {pkt}{tail} }}");
        }
        sb.AppendLine($"const Dn2CppAssemblyRegEntry dn2cpp_assembly_registry[] = {{ {string.Join(", ", rows)} }};");
        sb.AppendLine($"const int32_t dn2cpp_assembly_registry_count = {rows.Count};");
        if (references is not null)
        {
            if (references.Count == 0)
                references.Add(_literals.GetOrAddIndex("")); // C++ arrays require at least one element.
            output.Header.AppendLine("extern const int32_t dn2cpp_assembly_ref_offsets[], dn2cpp_assembly_ref_names[];");
            sb.AppendLine($"const int32_t dn2cpp_assembly_ref_offsets[] = {{ {string.Join(", ", offsets!)} }};");
            sb.AppendLine($"const int32_t dn2cpp_assembly_ref_names[] = {{ {string.Join(", ", references)} }};");
        }
        sb.AppendLine();
    }

    /// <summary>Emits one module's embedded manifest-resource blobs as file-local
    /// <c>.rodata</c> byte arrays plus the <c>Dn2CppManifestResource</c> table that
    /// names them. In split output the table has external linkage for the primary
    /// assembly registry. Serves
    /// <c>Assembly.GetManifestResourceStream</c> / <c>GetManifestResourceNames</c> /
    /// <c>GetManifestResourceInfo</c>.
    ///
    /// <para>Nothing is emitted unless some emitted body actually lowered one of
    /// those reads (<see cref="Compilation.ManifestResourcesUsed"/>) — the bodies are
    /// all compiled by the time the registry is emitted, so the test is exact rather
    /// than an over-approximation, and a program that reads no resource is
    /// byte-identical. Order is metadata order, which is what real .NET's
    /// <c>GetManifestResourceNames</c> reports, and it is deterministic.</para>
    ///
    /// <para><c>--no-manifest-resources</c> narrows a named assembly's table
    /// to its <c>--manifest-resource-root</c> rows and reports Dropped, which the
    /// caller turns into the registry row's <c>resourcesDropped</c> bit — the honesty
    /// bit that lets the runtime throw on a miss instead of answering the null that
    /// means "no such resource". Dropped is reported only when resources were
    /// actually shed: an assembly that carries none answers every question the same
    /// with or without the flag, so its null/empty stays truthful and needs no
    /// throw.</para></summary>
    private (string Expr, int Count, bool Dropped) BuildManifestResourceTable(
        StringBuilder sb, Module module, bool external)
    {
        if (!_c.ManifestResourcesUsed)
            return ("nullptr", 0, false);
        List<(string Name, byte[] Bytes)> blobs;
        try
        {
            blobs = ResourceStrings.ReadBlobs(module.PE, module.Reader);
        }
        catch (Exception e) when (!Compilation.IsMustEscape(e))
        {
            // Same posture as the identity columns above: an undecodable resource
            // directory costs the module its resources, never the transpile.
            return ("nullptr", 0, false);
        }
        if (blobs.Count == 0)
            return ("nullptr", 0, false);
        bool dropped = _c.DropsManifestResources(module);
        if (dropped)
        {
            // The keep-set: rooted names stay (exact manifest-name match, validated
            // non-empty against the dropped assemblies at load time), everything else
            // is shed. Order within the survivors stays metadata order.
            blobs = blobs.Where(b => _c.IsManifestResourceRoot(b.Name)).ToList();
            if (blobs.Count == 0)
                return ("nullptr", 0, true);
        }
        var rows = new List<string>();
        for (int i = 0; i < blobs.Count; i++)
        {
            var (name, bytes) = blobs[i];
            string data = "nullptr";
            if (bytes.Length > 0)
            {
                // A zero-length array is ill-formed C++, hence the nullptr above for an
                // empty resource (the length column carries the truth either way).
                data = $"resdata_{module.Index}_{i}";
                sb.Append("static const uint8_t ").Append(data).Append("[] = {");
                for (int b = 0; b < bytes.Length; b++)
                {
                    // Wrapped rather than one enormous line: a multi-hundred-KB resource
                    // is a realistic input and a single token run that long is a needless
                    // burden on the C++ front end.
                    sb.Append(b % 32 == 0 ? "\n    " : " ");
                    sb.Append("0x").Append(bytes[b].ToString("x2")).Append(',');
                }
                sb.AppendLine("\n};");
            }
            rows.Add($"{{ {CppUtf8Literal(name)}, {data}, {bytes.Length} }}");
        }
        string tab = $"restab_assembly{module.Index}";
        if (external)
            _metadataHeader.AppendLine($"extern const Dn2CppManifestResource {tab}[];");
        sb.AppendLine($"{(external ? "extern" : "static")} const Dn2CppManifestResource {tab}[] = {{ {string.Join(", ", rows)} }};");
        return (tab, rows.Count, dropped);
    }

    /// <summary>The module's <c>[assembly: NeutralResourcesLanguage(culture[, location])]</c>
    /// declaration — the culture name and whether the ultimate fallback lives in a
    /// SATELLITE — or <c>(null, false)</c> when it declares none.
    ///
    /// <para>Read straight off the attribute's value blob rather than through
    /// <c>CustomAttribute.DecodeValue</c>, and that is not a micro-optimization: the
    /// second fixed argument is enum-typed, so decoding it resolves
    /// <c>UltimateResourceFallbackLocation</c> — a type nothing else in the program
    /// names — and a resolve is a decode that grows <c>Compilation.Classes</c>. This
    /// runs during emission, after the emit set is closed, which is the one place a new
    /// class cannot be emitted. The blob shape is ECMA-335 II.23.3 and needs nothing
    /// resolved: prolog, a SerString, then the optional int32.</para>
    ///
    /// <para>Whether that int32 is there is read from the constructor's ARITY, never from
    /// how many bytes are left: a byte-count guess would fail as a wrong fallback location —
    /// a silently wrong resource answer, not a parse error. The arity comes from the
    /// signature blob's own parameter count, one compressed integer in, resolving
    /// nothing.</para></summary>
    private static (string? Culture, bool Satellite) NeutralResourcesLanguageOf(Module module)
    {
        try
        {
            var reader = module.Reader;
            foreach (var cah in reader.GetAssemblyDefinition().GetCustomAttributes())
            {
                var ca = reader.GetCustomAttribute(cah);
                if (Compilation.AttributeTypeName(reader, ca)
                    != "System.Resources.NeutralResourcesLanguageAttribute")
                    continue;
                var blob = reader.GetBlobReader(ca.Value);
                if (blob.ReadUInt16() != 1)
                    return (null, false);       // not the ECMA prolog — leave it alone
                string? culture = blob.ReadSerializedString();
                if (culture is null)
                    return (null, false);       // a null culture declares nothing
                bool satellite = false;
                if (AttributeCtorParamCount(reader, ca) >= 2 && blob.RemainingBytes >= 4)
                    satellite = blob.ReadInt32() == 1;   // UltimateResourceFallbackLocation
                return (culture, satellite);
            }
        }
        catch (Exception e) when (!Compilation.IsMustEscape(e))
        {
            // Same posture as the identity columns: an undecodable attribute costs the
            // module its declared neutral culture (the lookup then refuses every
            // culture-specific ask), never the transpile.
        }
        return (null, false);
    }

    /// <summary>The parameter count of a custom attribute's constructor, read out of the
    /// signature blob's own ParamCount field (ECMA-335 II.23.2.1: a calling convention
    /// byte, then the compressed parameter count). No signature is decoded, so nothing
    /// is resolved and no class is minted.</summary>
    private static int AttributeCtorParamCount(MetadataReader reader, CustomAttribute ca)
    {
        BlobHandle sig = ca.Constructor.Kind switch
        {
            HandleKind.MethodDefinition =>
                reader.GetMethodDefinition((MethodDefinitionHandle)ca.Constructor).Signature,
            HandleKind.MemberReference =>
                reader.GetMemberReference((MemberReferenceHandle)ca.Constructor).Signature,
            _ => default,
        };
        if (sig.IsNil)
            return 0;
        var blob = reader.GetBlobReader(sig);
        blob.ReadSignatureHeader();
        return blob.ReadCompressedInteger();
    }

    /// <summary>A C++ narrow string literal holding <paramref name="s"/>'s UTF-8 bytes.
    /// Everything outside printable ASCII — and the two characters a literal cannot
    /// carry raw — goes out as a three-digit OCTAL escape: <c>\xNN</c> is greedy in
    /// C++ (a following hex digit would join the escape), three-digit octal is not.</summary>
    internal static string CppUtf8Literal(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (byte b in Encoding.UTF8.GetBytes(s))
        {
            if (b is >= 0x20 and < 0x7F && b != (byte)'"' && b != (byte)'\\')
                sb.Append((char)b);
            else
                // Spelled out rather than through Convert.ToString(b, 8).PadLeft(3, '0'):
                // the transpiler is its own input, and this keeps the site on BCL surface
                // the self-host corpus already carries.
                sb.Append('\\').Append((char)('0' + (b >> 6)))
                    .Append((char)('0' + ((b >> 3) & 7))).Append((char)('0' + (b & 7)));
        }
        sb.Append('"');
        return sb.ToString();
    }

    // Unevaluated string literals (static_assert) reject numeric escapes in modern Clang.
    private static string CppUnevaluatedStringLiteral(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (char ch in s)
        {
            switch (ch)
            {
                case '\\': sb.Append(@"\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append(@"\n"); break;
                case '\r': sb.Append(@"\r"); break;
                case '\t': sb.Append(@"\t"); break;
                default:
                    sb.Append(ch is >= ' ' and < '\x7F' ? ch : '?');
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>The assembly's public-key token as 16 lowercase hex chars — the
    /// last 8 bytes of the public key's SHA-1, reversed (the ECMA-335 token
    /// derivation real .NET displays) — or null for an unsigned assembly.</summary>
    private static string? PublicKeyTokenOf(MetadataReader reader, AssemblyDefinition def)
    {
        if (def.PublicKey.IsNil)
            return null;
        byte[] publicKey = reader.GetBlobBytes(def.PublicKey);
        if (publicKey.Length == 0)
            return null;
        byte[] hash = System.Security.Cryptography.SHA1.HashData(publicKey);
        var sb = new StringBuilder(16);
        for (int i = hash.Length - 1; i >= hash.Length - 8; i--)
            sb.Append(hash[i].ToString("x2"));
        return sb.ToString();
    }

    /// <summary>Adapters that let delegates over static methods be invoked uniformly
    /// through the target argument every <c>f_method</c> is called with — in the two
    /// shapes that argument can have (see <see cref="DelegateAdapter"/>): an OPEN
    /// static delegate ignores it, a CLOSED one takes the static's bound first
    /// argument out of it and forwards the delegate's own arguments to the rest.</summary>
    private void EmitDelegateAdapters(CppOutput o)
    {
        if (_c.DelegateAdapters.Count == 0)
            return;
        // Referenced by method bodies (delegate construction over a static target), so the
        // adapter gets external linkage + a header prototype; the body stays in the data TU.
        o.Header.AppendLine("// ---- delegate adapters for static targets ----");
        o.Data.AppendLine("// ---- delegate adapters for static targets ----");
        foreach (var adapter in _c.DelegateAdapters)
        {
            var m = adapter.Method;
            var ps = m.Signature.ParameterTypes;
            var sigParams = new List<string>();
            var callArgs = new List<string>();
            if (adapter.NfiErased)
            {
                EmitNfiErasedDelegateAdapter(o, adapter);
                continue;
            }
            if (adapter.Closed)
            {
                // The bound first argument rides the target slot; the delegate's own
                // arguments start at the static's SECOND parameter. A reference type by
                // construction (MethodCompiler.IsClosedStaticDelegate rejects any
                // other), and every reference-typed struct derives from Dn2CppObject,
                // so the recovery is a plain downcast.
                sigParams.Add("Dn2CppObject* __target");
                callArgs.Add($"({CppTypes.Of(ps[0])})__target");
            }
            else
            {
                sigParams.Add("[[maybe_unused]] Dn2CppObject* __target");
            }
            for (int i = adapter.Closed ? 1 : 0; i < ps.Length; i++)
            {
                sigParams.Add($"{CppTypes.Of(ps[i])} a{i}");
                callArgs.Add($"a{i}");
            }
            string ret = m.Signature.ReturnType.IsVoid ? "void" : CppTypes.Of(m.Signature.ReturnType);
            string call = $"{m.CppName}({string.Join(", ", callArgs)})";
            string head = $"{ret} {adapter.CppName}({string.Join(", ", sigParams)})";
            o.Header.AppendLine($"{head};");
            o.Data.AppendLine(head);
            o.Data.AppendLine("{");
            o.Data.AppendLine(m.Signature.ReturnType.IsVoid ? $"    {call};" : $"    return {call};");
            o.Data.AppendLine("}");
        }
        o.Header.AppendLine();
        o.Data.AppendLine();
    }

    /// <summary>The adapter that presents a method group to <c>f_method</c> under the
    /// canonical NFI-erased ABI (see <see cref="DelegateAdapter"/>): every headerless
    /// intrinsic position is spelled <c>Dn2CppObject*</c> and unwrapped on the way in /
    /// wrapped on the way out, so one delegate instance invoked through two delegate
    /// types — the variance case, which emits no IL to hook — reads the same bytes
    /// either way. Unlike the open/closed pair this shape also serves an INSTANCE
    /// target, whose receiver comes out of the same target slot, and runs the initializer
    /// a value type's method triggers (<see cref="DelegateAdapter.Entered"/>).</summary>
    private void EmitNfiErasedDelegateAdapter(CppOutput o, DelegateAdapter adapter)
    {
        var m = adapter.Method;
        var ps = m.Signature.ParameterTypes;
        var sigParams = new List<string> { "Dn2CppObject* __target" };
        var callArgs = new List<string>();
        int start = 0;
        if (!m.IsStatic)
            callArgs.Add(m.DeclaringClass.IsValueType
                ? $"({MethodCompiler.ReceiverCppType(m.DeclaringClass)})(__target + 1)"
                : $"({MethodCompiler.ReceiverCppType(m.DeclaringClass)})__target");
        else if (adapter.Closed)
        {
            // The bound first argument rides the target slot, which is always a
            // Dn2CppObject*: a headerless-typed one arrived there as the wrapper.
            string t0 = CppTypes.Of(ps[0]);
            callArgs.Add(MethodCompiler.IsNfiCppType(t0)
                ? MethodCompiler.NfiUnwrapExpr("__target", t0)
                : $"({t0})__target");
            start = 1;
        }
        else
        {
            sigParams[0] = "[[maybe_unused]] Dn2CppObject* __target";
        }
        for (int i = start; i < ps.Length; i++)
        {
            string real = CppTypes.Of(ps[i]);
            sigParams.Add($"{MethodCompiler.NfiErasedAbi(real)} a{i}");
            callArgs.Add(MethodCompiler.IsNfiCppType(real)
                ? MethodCompiler.NfiUnwrapExpr($"a{i}", real)
                : $"a{i}");
        }
        var rt = m.Signature.ReturnType;
        string realRet = rt.IsVoid ? "void" : CppTypes.Of(rt);
        string ret = rt.IsVoid ? "void" : MethodCompiler.NfiErasedAbi(realRet);
        // A delegate's Invoke has no body of its own; its calls lower to the invoker.
        string callee = MethodCompiler.IsDelegateInvoke(m) ? $"dginvoke_{m.DeclaringClass.CppName}" : m.CppName;
        string call = $"{callee}({string.Join(", ", callArgs)})";
        if (!rt.IsVoid && MethodCompiler.IsNfiCppType(realRet))
            call = MethodCompiler.NfiWrapExpr(call, rt);
        string head = $"{ret} {adapter.CppName}({string.Join(", ", sigParams)})";
        o.Header.AppendLine($"{head};");
        o.Data.AppendLine(head);
        o.Data.AppendLine("{");
        if (adapter.Entered is { } entered && InitializerGuard(entered) is { } ensure)
            o.Data.AppendLine($"    {ensure}();");
        o.Data.AppendLine(rt.IsVoid ? $"    {call};" : $"    return {call};");
        o.Data.AppendLine("}");
    }

    /// <summary>Per-delegate-type invoker: inline for a delegate with one entry, with the
    /// walk of a multicast chain out of line (earlier entries first; the last call's
    /// result is returned).</summary>
    private void EmitDelegateInvokers(CppOutput o)
    {
        // The emit-set delegates, then every delegate some emitted text NAMED an invoker
        // for that the emit set does not carry (a type reached only as a VARIANCE view —
        // `Func<object> fo = fs;` constructs nothing, so the class is not emitted, while
        // its Invoke call site spells dginvoke_* all the same). The extras are sorted by
        // the symbol they define, because recording order is compile order and compile
        // order moves under DN2CPP_SPEC_DRAIN. Dedup is by DEFINED SYMBOL, the linker's own
        // key, so a recorded class whose emitted twin already defines dginvoke_<CppName> is
        // not defined twice.
        //
        // An extra is emitted only when EVERY struct its prototype would spell is declared
        // in this image. That test is exact, not defensive: a compiled body naming
        // dginvoke_<CppName> spells the same receiver cast and the same argument/return
        // renderings itself, so a record whose spellings are undeclared can have NO emitted
        // caller — it is planning-pass residue, and emitting it would introduce exactly the
        // undeclared-identifier failure this pass exists to remove.
        var delegates = _delegateInvokerClasses.ToList();
        var declaredStructs = EmittedClasses.Select(c => c.CppStructName)
            .ToHashSet(StringComparer.Ordinal);
        bool ExtraSpellable(ClassInfo c)
        {
            if (!StructDeclared(c.CppStructName, declaredStructs))
                return false;
            var inv = c.Methods.FirstOrDefault(m => m.Name == "Invoke");
            if (inv is null)
                return false;
            if (!inv.Signature.ReturnType.IsVoid
                && !StructDeclared(CppTypes.Of(inv.Signature.ReturnType), declaredStructs))
                return false;
            foreach (var p in inv.Signature.ParameterTypes)
                if (!StructDeclared(CppTypes.Of(p), declaredStructs))
                    return false;
            return true;
        }
        var seen = new HashSet<string>(delegates.Select(c => c.CppName), StringComparer.Ordinal);
        delegates.AddRange(_c.DelegateInvokerUses
            .Where(ExtraSpellable)
            .Where(c => seen.Add(c.CppName))
            .OrderBy(c => c.CppName, StringComparer.Ordinal));
        if (delegates.Count == 0)
            return;
        var sb = o.Data;
        // Method bodies in any TU call an invoker or take its address, so its definition is
        // in the header, behind the structs it reads. The walk has one in the data TU.
        o.Header.AppendLine("// ---- delegate invokers ----");
        sb.AppendLine("// ---- delegate invokers ----");
        foreach (var cls in delegates)
        {
            var invoke = cls.Methods.FirstOrDefault(m => m.Name == "Invoke");
            if (invoke is null)
                continue;
            var ps = invoke.Signature.ParameterTypes;
            string ret = invoke.Signature.ReturnType.IsVoid ? "void" : CppTypes.Of(invoke.Signature.ReturnType);
            var sigParams = new List<string> { $"{cls.CppStructName}* dg" };
            var fnParamTypes = new List<string> { "Dn2CppObject*" };
            var callArgs = new List<string> { "dg->f_target" };
            string fwdArgs = "";
            for (int i = 0; i < ps.Length; i++)
            {
                string t = CppTypes.Of(ps[i]);
                sigParams.Add($"{t} a{i}");
                // f_method's ABI erases every wrappable headerless position (the
                // NFI trio) to Dn2CppObject* (DelegateAdapter):
                // the delegate's own spelling is converted here, the target's in
                // the adapter, and the two derive the erasure independently — the
                // only way they can differ is a headerless spelling against
                // Dn2CppObject*, and both erase to the latter. Without this, a
                // Func<CultureInfo> assigned to a Func<object> — an implicit
                // reference conversion that emits no IL to hook — would read one
                // f_method under two incompatible ABIs.
                fnParamTypes.Add(MethodCompiler.NfiErasedAbi(t));
                callArgs.Add(MethodCompiler.IsNfiCppType(t)
                    ? MethodCompiler.NfiWrapExpr($"a{i}", ps[i])
                    : $"a{i}");
                fwdArgs += $", a{i}";
            }
            // A prefix of its own: dginvoke_multi_X would be the invoker of a type multi_X.
            string walk = $"dgmulticast_{cls.CppName}";
            string signature = $"({string.Join(", ", sigParams)})";
            bool nfiRet = !invoke.Signature.ReturnType.IsVoid && MethodCompiler.IsNfiCppType(ret);
            string fnRet = nfiRet ? "Dn2CppObject*" : ret;
            string fnPtr = $"({fnRet} (*)({string.Join(", ", fnParamTypes)}))dg->f_method";
            string call = $"({fnPtr})({string.Join(", ", callArgs)})";
            if (nfiRet)
                call = MethodCompiler.NfiUnwrapExpr(call, ret);
            string callEntry = invoke.Signature.ReturnType.IsVoid ? $"    {call};" : $"    return {call};";
            o.Header.AppendLine($"DN2CPP_COLD {ret} {walk}{signature};");
            o.Header.AppendLine($"inline {ret} dginvoke_{cls.CppName}{signature}");
            o.Header.AppendLine("{");
            o.Header.AppendLine("    if (dg->f_prev != nullptr)");
            o.Header.AppendLine($"        return {walk}(dg{fwdArgs});");
            o.Header.AppendLine(callEntry);
            o.Header.AppendLine("}");
            sb.AppendLine($"{ret} {walk}{signature}");
            sb.AppendLine("{");
            sb.AppendLine("    if (dg->f_prev != nullptr)");
            sb.AppendLine($"        {walk}(({cls.CppStructName}*)dg->f_prev{fwdArgs});");
            sb.AppendLine(callEntry);
            sb.AppendLine("}");
        }
        o.Header.AppendLine();
        sb.AppendLine();
    }

    /// <summary>Reflection delegate binding (MethodInfo.CreateDelegate /
    /// Delegate.CreateDelegate): one signature-deduplicated <c>dgrefl_*</c> trampoline
    /// per distinct delegate-Invoke C++ ABI shape, plus the
    /// {delegate type-info → trampoline} registry the runtime binder scans
    /// (<c>dn2cpp_delegate_create</c>). The trampoline is the bound delegate's
    /// <c>f_method</c>: the multicast invoker calls it with the parked
    /// <c>Dn2CppReflBind</c> node (<c>f_target</c>) first, then the delegate's
    /// concrete arguments; it boxes them per the bound methtab row's parameter
    /// type-infos (mode-shifted for open-instance/closed-static bindings),
    /// dispatches through the row's boxed invoker (<c>dn2cpp_reflbind_invoke</c>)
    /// and converts the boxed result back — the boxing-per-call degradation an
    /// IL2CPP-style runtime accepts for reflection-created delegates. Real rows
    /// emit only when a CreateDelegate intrinsic was reached; the registry symbols
    /// themselves always emit (one null row) so the runtime links.
    /// <para>Emitted after the delegate invokers, in the same TU region as the
    /// other delegate trampolines.</para></summary>
    private void EmitDelegateReflBinds(CppOutput o)
    {
        var sb = o.Data;
        var rows = new List<string>();
        if (_c.NeedsReflectionDelegateBind)
        {
            sb.AppendLine("// ---- reflection delegate-bind trampolines + registry (CreateDelegate) ----");
            var seen = new HashSet<string>(System.StringComparer.Ordinal);
            foreach (var cls in _delegateInvokerClasses)
            {
                // Shipped signature-only invokers have declarations without a type-info.
                if (!_emit.Contains(cls) || !IsReflectionDelegateBindCandidate(cls))
                    continue;
                var invoke = cls.Methods.FirstOrDefault(m => m.Name == "Invoke");
                if (invoke is null)
                    continue;
                // Decode outside the try, for the reason spelled out at the interface
                // trampolines below: the catch is for the RENDER failing ("this shape
                // cannot be marshalled"), and a signature that will not DECODE is a
                // different failure that must escape.
                invoke.EnsureSignature();
                try
                {
                    rows.Add($"{{ {TypeInfoRef(cls, "reflection delegate-bind registry row")}, (void*)&{EmitDelegateReflTramp(sb, invoke, seen)} }}");
                }
                catch (NotSupportedException e) when (!Compilation.IsMustEscape(e))
                {
                    // An Invoke signature CppTypes cannot render stays unbindable:
                    // no registry row, so CreateDelegate over this type throws the
                    // catchable PlatformNotSupportedException at run time.
                }
            }
        }
        sb.AppendLine(rows.Count == 0
            ? "const Dn2CppDelegateReflEntry dn2cpp_delegate_refl_registry[] = { { nullptr, nullptr } };"
            : $"const Dn2CppDelegateReflEntry dn2cpp_delegate_refl_registry[] = {{ {string.Join(", ", rows)} }};");
        sb.AppendLine($"const int32_t dn2cpp_delegate_refl_registry_count = {rows.Count};");
        sb.AppendLine();
    }

    /// <summary>Emits (once per distinct delegate-Invoke C++ ABI shape) the
    /// reflection-bind trampoline and returns its name. Same shape classification
    /// as <see cref="EmitInvokerThunk"/>: reference-typed parameters/returns
    /// collapse to a uniform pointer, value types keep their exact C++ type. The
    /// per-argument box reads the bound method row's parameter type-info at run
    /// time (<c>ctx->parameters[k]</c>), so one shape serves every
    /// delegate class and binding mode sharing it.</summary>
    private string EmitDelegateReflTramp(StringBuilder sb, MethodInfo invoke, HashSet<string> seen)
    {
        var ps = invoke.Signature.ParameterTypes;
        var ret = invoke.Signature.ReturnType;

        // The trampoline IS an f_method, so its signature is spelled in f_method's
        // canonical erased ABI (MethodCompiler.NfiErasedAbi): every wrappable
        // headerless position (the NFI types) is a
        // Dn2CppObject* here, which is exactly what the delegate invoker's
        // function-pointer cast says and exactly what the boxed reflbind world
        // underneath speaks — the invoker wraps such an argument before the call
        // and unwraps such a return after it, so argv and the returned box need no
        // conversion in between. The erasure makes the two sides one spelling
        // rather than two raw headerless spellings that happen to pun alike.
        static (bool Ptr, string Cpp) Classify(TypeDesc t)
        {
            string cpp = MethodCompiler.NfiErasedAbi(CppTypes.Of(t));
            return (cpp.EndsWith("*") && !IsPointerSpelledValue(t), cpp);
        }

        var key = new StringBuilder();
        var sigParams = new List<string> { "Dn2CppObject* ctx0" };
        for (int i = 0; i < ps.Length; i++)
        {
            var (ptr, cpp) = Classify(ps[i]);
            key.Append(ptr ? "_P" : "_" + CppNaming.Sanitize(cpp));
            sigParams.Add($"{cpp} a{i}");
        }
        string retSig;
        int retKind; // 0 void, 1 pointer, 2 value
        if (ret.IsVoid) { retSig = "void"; key.Append("__r_v"); retKind = 0; }
        else
        {
            var (ptr, cpp) = Classify(ret);
            if (ptr) { retSig = cpp; key.Append("__r_P"); retKind = 1; }
            else { retSig = cpp; key.Append("__r_").Append(CppNaming.Sanitize(cpp)); retKind = 2; }
        }
        string name = "dgrefl" + key;
        if (!seen.Add(name))
        {
            return name;
        }

        sb.AppendLine($"static {retSig} {name}({string.Join(", ", sigParams)})");
        sb.AppendLine("{");
        sb.AppendLine("    auto* ctx = reinterpret_cast<Dn2CppReflBind*>(ctx0);");
        sb.AppendLine("    [[maybe_unused]] auto mp = ctx->parameters;");
        sb.AppendLine($"    Dn2CppObject* argv[{System.Math.Max(ps.Length + 1, 1)}];");
        sb.AppendLine("    int32_t k = 0;");
        sb.AppendLine("    Dn2CppObject* self = ctx->target;");
        sb.AppendLine("    // Closed-static: the bound first argument leads, no receiver.");
        sb.AppendLine($"    if (ctx->mode == DN2CPP_DGBIND_CLOSED_STATIC) {{ argv[k] = ctx->target; k++; self = nullptr; }}");
        for (int i = 0; i < ps.Length; i++)
        {
            var (ptr, _) = Classify(ps[i]);
            string box = ptr
                ? $"argv[k] = (Dn2CppObject*)a{i}; k++;"
                : $"argv[k] = dn2cpp_box(mp[k]->paramType, &a{i}, sizeof(a{i})); k++;";
            if (i == 0)
            {
                // Open-instance: the first delegate argument is the receiver. The
                // binder rejects value-typed receiver shapes, so a value-classified
                // first argument never sees that mode.
                sb.AppendLine(ptr
                    ? $"    if (ctx->mode == DN2CPP_DGBIND_OPEN_INSTANCE) self = (Dn2CppObject*)a0; else {{ {box} }}"
                    : $"    {box}");
            }
            else
            {
                sb.AppendLine($"    {box}");
            }
        }
        switch (retKind)
        {
            case 0:
                sb.AppendLine("    dn2cpp_reflbind_invoke(ctx, self, argv);");
                break;
            case 1:
                sb.AppendLine($"    return ({retSig})dn2cpp_reflbind_invoke(ctx, self, argv);");
                break;
            default:
                sb.AppendLine("    Dn2CppObject* r = dn2cpp_reflbind_invoke(ctx, self, argv);");
                sb.AppendLine($"    {retSig} rv{{}};");
                sb.AppendLine($"    if (r != nullptr) rv = *reinterpret_cast<{retSig}*>(reinterpret_cast<char*>(r) + sizeof(Dn2CppObject));");
                sb.AppendLine("    return rv;");
                break;
        }
        sb.AppendLine("}");
        return name;
    }

    private void EmitMarshalOffsetLookups(CppOutput o)
    {
        foreach (var (owner, lookup) in _c.MarshalOffsetLookups.OrderBy(x => x.Key.CppName, StringComparer.Ordinal))
        {
            string symbol = Compilation.MarshalOffsetLookupSymbol(owner);
            string typeName = Compilation.ReflectionTypeName(owner);
            string signature = $"intptr_t {symbol}(Dn2CppString* name)";
            o.Header.AppendLine(signature + ";");
            var sb = o.BeginDataBlock();
            sb.AppendLine(signature);
            sb.AppendLine("{");
            sb.AppendLine("    if (name == nullptr) dn2cpp_throw_argument_null_param(\"name\");");
            if (lookup.Fields.Count != 0)
            {
                for (int i = 0; i < lookup.Fields.Count; i++)
                    if (!IsPlainAsciiLiteral(lookup.Fields[i].Name))
                        sb.AppendLine($"    static constexpr char16_t field_{i}[] = {{ {EncodeUtf16(lookup.Fields[i].Name)} }};");
                sb.AppendLine("    struct Field { const char16_t* name; int32_t length; intptr_t offset; };");
                sb.AppendLine("    static constexpr Field fields[] = {");
                for (int i = 0; i < lookup.Fields.Count; i++)
                {
                    var (name, offset) = lookup.Fields[i];
                    string text = IsPlainAsciiLiteral(name) ? $"u\"{name}\"" : $"field_{i}";
                    sb.AppendLine($"        {{ {text}, {name.Length}, {offset?.Text ?? "-1"} }},");
                }
                sb.AppendLine("    };");
                sb.AppendLine("    for (const auto& field : fields) {");
                sb.AppendLine("        if (name->length != field.length || std::memcmp(name->chars, field.name, field.length * sizeof(char16_t)) != 0) continue;");
                if (lookup.Fields.All(f => f.Offset is not null))
                    sb.AppendLine("        return field.offset;");
                else if (lookup.Verdict == MarshalSizeVerdict.Refused)
                    sb.AppendLine("        dn2cpp_throw_argument_msg(" + CppUtf8Literal(
                        $"Type '{typeName}' cannot be marshaled as an unmanaged structure; no meaningful size or offset can be computed.") + ");");
                else
                {
                    if (lookup.Verdict == MarshalSizeVerdict.Known)
                        sb.AppendLine("        if (field.offset >= 0) return field.offset;");
                    sb.AppendLine("        dn2cpp_throw_platform_not_supported(" + CppUtf8Literal(
                        $"Marshal.OffsetOf<{typeName}>: marshalled field offset is not modeled") + ");");
                }
                sb.AppendLine("    }");
            }
            sb.AppendLine("    dn2cpp_throw_argument_text(&dn2cpp_argument_exception_type, " + CppUtf8Literal(
                $"Field passed in is not a marshaled member of the type '{typeName}'.") + ", \"fieldName\");");
            sb.AppendLine("}");
        }
    }

    /// <summary>Per-delegate-type machinery for every managed delegate ⇔ raw native
    /// function-pointer conversion: the explicit
    /// <c>Marshal.GetFunctionPointerForDelegate&lt;T&gt;</c> intrinsic AND the implicit
    /// marshal of a delegate-typed P/Invoke parameter (<c>MethodCompiler.Newobj.cs</c>)
    /// both route here. The pointer has no bounded lifetime — the native may store it and
    /// call back much later (a stored collision-filter / error callback) — and the
    /// transpiler cannot statically prove otherwise, so this is the ONLY delegate-to-fnptr
    /// path (a synchronous thread-local slot, valid only while the native call is on the
    /// stack, would be silent UB for a stored pointer). Each delegate type gets a fixed
    /// pool of delegate slots in a file-scope static array (data segment = a Boehm static
    /// root, keeping the parked delegates alive) plus one C-ABI thunk per slot. Every thunk
    /// registers a foreign calling thread with the collector before it reads managed state,
    /// then dispatches through <c>dginvoke_&lt;T&gt;</c> with the native-width ⇔ managed-width
    /// casts the invoker expects. A managed exception is reported and terminated at that C
    /// boundary rather than unwinding through native code. The same delegate instance always
    /// maps to the same thunk (the .NET identity guarantee); a full pool traps loudly rather
    /// than corrupting dispatch. The reverse direction
    /// (<c>Marshal.GetDelegateForFunctionPointer&lt;T&gt;</c>) first checks the pool — a
    /// thunk pointer round-trips to its original parked delegate — and otherwise wraps the
    /// raw native pointer in a fresh delegate whose target boxes the pointer and whose
    /// method is a managed-ABI forwarder casting each argument down to its native width.
    /// <para>Emitted after the delegate invokers the thunks call and before the method
    /// bodies whose intrinsic call sites reference the pool helpers (same TU; the
    /// helpers get header prototypes, the pool + thunks stay internal).</para></summary>
    private void EmitMarshalFnPtrThunks(CppOutput o)
    {
        if (_c.MarshalFnPtrDelegates.Count == 0)
            return;
        const int poolSize = 8;
        var sb = o.Data;
        o.Header.AppendLine("// ---- Marshal delegate <-> function-pointer thunk pools ----");
        sb.AppendLine("// ---- Marshal delegate <-> function-pointer thunk pools ----");
        foreach (var cls in _c.MarshalFnPtrDelegates.OrderBy(c => c.CppName, System.StringComparer.Ordinal))
        {
            var invoke = cls.Methods.FirstOrDefault(m => m.Name == "Invoke");
            if (invoke is null)
                continue;
            var ps = invoke.Signature.ParameterTypes;
            var rt = invoke.Signature.ReturnType;
            // The native-ABI type of each Invoke parameter/return — the emit half of
            // CppTypes.IsCallbackMarshalableType (classifier ⇔ thunk must stay in lockstep):
            // a byref-to-blittable marshals as the same pointer the delegate invoker expects
            // (Of), so the callArg cast below is identity and the native address forwards
            // straight through; a bool as the 4-byte Win32 BOOL (matching the forward-P/Invoke
            // bool policy — the thunk returns a clean 0/1, correct for a native reading a
            // 1-byte bool); a blittable struct by its standard C++ layout; otherwise the
            // precise native width (sub-word integers keep their real size).
            string NativeOf(TypeDesc t, bool isRet) =>
                t.Kind == TypeKind.ByRef ? CppTypes.Of(t)
                : t.Kind == TypeKind.Primitive && t.Primitive == PrimitiveTypeCode.Boolean ? "int32_t"
                : CppTypes.IsBlittableStruct(t) ? t.Class!.CppStructName
                : CppTypes.NativeAbiType(t, isRet)!;
            string nativeRet = rt.IsVoid ? "void" : NativeOf(rt, isRet: true);
            var sigParams = new List<string>();
            var callArgs = new List<string> { "dg" };
            for (int i = 0; i < ps.Length; i++)
            {
                sigParams.Add($"{NativeOf(ps[i], isRet: false)} a{i}");
                callArgs.Add($"({CppTypes.Of(ps[i])})a{i}");
            }
            string pool = $"g_dn2cpp_fnptr_dgs_{cls.CppName}";
            string thunks = $"g_dn2cpp_fnptr_thunks_{cls.CppName}";
            string poolLock = $"g_dn2cpp_fnptr_lock_{cls.CppName}";
            sb.AppendLine($"// {MethodCompiler.SingleLineComment(cls.FullName)}: {poolSize}-slot delegate pool + per-slot C-ABI thunks.");
            sb.AppendLine($"static DN2CPP_GC_STATIC_ROOT Dn2CppObject* {pool}[{poolSize}];");
            sb.AppendLine($"static std::atomic_flag {poolLock} = ATOMIC_FLAG_INIT;");
            var thunkAddrs = new List<string>();
            for (int i = 0; i < poolSize; i++)
            {
                string invokeCall = $"dginvoke_{cls.CppName}({string.Join(", ", callArgs)})";
                sb.AppendLine($"static {nativeRet} dn2cpp_fnptrtramp_{cls.CppName}_{i}({string.Join(", ", sigParams)})");
                sb.AppendLine("{");
                sb.AppendLine("    auto __entryScope = dn2cpp_enter_native_callback();");
                sb.AppendLine($"    auto* dg = ({cls.CppStructName}*){pool}[{i}];");
                sb.AppendLine("    try");
                sb.AppendLine("    {");
                sb.AppendLine(rt.IsVoid ? $"        {invokeCall};" : $"        return ({nativeRet}){invokeCall};");
                sb.AppendLine("    }");
                sb.AppendLine("    catch (Dn2CppException& __ex)");
                sb.AppendLine("    {");
                sb.AppendLine("        dn2cpp_report_boundary_exception(__ex.obj, \"a native delegate callback\");");
                sb.AppendLine("        dn2cpp_fail(\"native delegate callback: unhandled managed exception\");");
                sb.AppendLine("    }");
                sb.AppendLine("}");
                thunkAddrs.Add($"(void*)&dn2cpp_fnptrtramp_{cls.CppName}_{i}");
            }
            sb.AppendLine($"static void* const {thunks}[{poolSize}] = {{ {string.Join(", ", thunkAddrs)} }};");
            o.Header.AppendLine($"void* dn2cpp_fnptr_for_delegate_{cls.CppName}(Dn2CppObject* dg);");
            sb.AppendLine($"void* dn2cpp_fnptr_for_delegate_{cls.CppName}(Dn2CppObject* dg)");
            sb.AppendLine("{");
            sb.AppendLine("    if (dg == nullptr)");
            sb.AppendLine("        dn2cpp_throw_argument_null_param(\"d\");");
            sb.AppendLine("    // A callback can arrive on a native executor thread as soon as the pointer");
            sb.AppendLine("    // is published. Enable its collector-registration prologue before publishing.");
            sb.AppendLine("    dn2cpp_enable_native_delegate_callback_gc_registration();");
            sb.AppendLine($"    while ({poolLock}.test_and_set(std::memory_order_acquire)) {{ }}");
            sb.AppendLine("    // Already parked: the same instance returns the same pointer (.NET identity).");
            sb.AppendLine($"    for (int32_t i = 0; i < {poolSize}; i++)");
            sb.AppendLine($"        if ({pool}[i] == dg)");
            sb.AppendLine("        {");
            sb.AppendLine($"            {poolLock}.clear(std::memory_order_release);");
            sb.AppendLine($"            return {thunks}[i];");
            sb.AppendLine("        }");
            sb.AppendLine("    // Serialize scan-and-claim so concurrent marshalling cannot alias two delegates");
            sb.AppendLine("    // onto one thunk. Static roots are rescanned by incremental GC, and each slot");
            sb.AppendLine("    // is immutable after publication, so its store and thunk reads stay raw.");
            sb.AppendLine($"    for (int32_t i = 0; i < {poolSize}; i++)");
            sb.AppendLine($"        if ({pool}[i] == nullptr)");
            sb.AppendLine("        {");
            sb.AppendLine($"            {pool}[i] = dg;");
            sb.AppendLine($"            {poolLock}.clear(std::memory_order_release);");
            sb.AppendLine($"            return {thunks}[i];");
            sb.AppendLine("        }");
            sb.AppendLine($"    {poolLock}.clear(std::memory_order_release);");
            sb.AppendLine($"    dn2cpp_fail(\"Marshal.GetFunctionPointerForDelegate: thunk pool exhausted for "
                + $"{cls.FullName} ({poolSize} distinct function pointers per delegate type per process)\");");
            sb.AppendLine("}");

            // The reverse direction (Marshal.GetDelegateForFunctionPointer<T>): a
            // managed-ABI forwarder over a raw native pointer, plus the wrapper factory.
            string managedRet = rt.IsVoid ? "void" : CppTypes.Of(rt);
            var fwdSigParams = new List<string> { "Dn2CppObject* __target" };
            var fwdNativeParamTypes = new List<string>();
            var fwdCallArgs = new List<string>();
            for (int i = 0; i < ps.Length; i++)
            {
                fwdSigParams.Add($"{CppTypes.Of(ps[i])} a{i}");
                fwdNativeParamTypes.Add(NativeOf(ps[i], isRet: false));
                fwdCallArgs.Add($"({NativeOf(ps[i], isRet: false)})a{i}");
            }
            string fpType = $"{nativeRet} (*)({string.Join(", ", fwdNativeParamTypes)})";
            string fwdCall = $"fp({string.Join(", ", fwdCallArgs)})";
            sb.AppendLine($"static {managedRet} dn2cpp_fpfwd_{cls.CppName}({string.Join(", ", fwdSigParams)})");
            sb.AppendLine("{");
            sb.AppendLine("    // __target is the boxed IntPtr the factory below built; the raw native");
            sb.AppendLine("    // function pointer is its payload (right after the object header).");
            sb.AppendLine($"    auto fp = ({fpType})*(intptr_t*)(__target + 1);");
            sb.AppendLine(rt.IsVoid ? $"    {fwdCall};" : $"    return ({managedRet}){fwdCall};");
            sb.AppendLine("}");
            o.Header.AppendLine($"Dn2CppObject* dn2cpp_delegate_for_fnptr_{cls.CppName}(void* p);");
            sb.AppendLine($"Dn2CppObject* dn2cpp_delegate_for_fnptr_{cls.CppName}(void* p)");
            sb.AppendLine("{");
            sb.AppendLine("    if (p == nullptr)");
            sb.AppendLine("        dn2cpp_throw_argument_null_param(\"ptr\");");
            sb.AppendLine("    // A pointer minted by GetFunctionPointerForDelegate round-trips to the");
            sb.AppendLine("    // ORIGINAL parked delegate (the .NET managed round-trip identity).");
            sb.AppendLine($"    for (int32_t i = 0; i < {poolSize}; i++)");
            sb.AppendLine($"        if ({thunks}[i] == p && {pool}[i] != nullptr)");
            sb.AppendLine($"            return {pool}[i];");
            sb.AppendLine("    // A raw native pointer: wrap it in a fresh delegate over the managed-ABI");
            sb.AppendLine("    // forwarder above. Calls into it from a thread the runtime never registered");
            sb.AppendLine("    // carry the same constraints as any other reverse-pinvoke here.");
            sb.AppendLine("    intptr_t ip = (intptr_t)p;");
            sb.AppendLine($"    auto* dg = ({cls.CppStructName}*)dn2cpp_alloc(sizeof({cls.CppStructName}));");
            sb.AppendLine($"    ((Dn2CppObject*)dg)->type = {TypeInfoRef(cls, "Marshal function-pointer delegate wrapper")};");
            sb.AppendLine("    dg->f_target = dn2cpp_box(&dn2cpp_intptr_type, &ip, sizeof(intptr_t));");
            sb.AppendLine($"    dg->f_method = (void*)&dn2cpp_fpfwd_{cls.CppName};");
            sb.AppendLine("    dg->f_prev = nullptr;");
            sb.AppendLine("    dn2cpp_gc_write_barrier((void*)dg);");
            sb.AppendLine("    return (Dn2CppObject*)dg;");
            sb.AppendLine("}");
        }
        o.Header.AppendLine();
        sb.AppendLine();
    }

    /// <summary>Emits an unboxing thunk for a boxed value type's interface slot:
    /// it takes the object pointer (matching <see cref="FnPtrType"/> for the
    /// interface method, so the dispatch-site cast is identity), offsets past the
    /// box header to the unboxed payload, and forwards to the impl, which expects a
    /// pointer to the bare value layout.</summary>
    /// <summary>Emits one type-switch dispatcher (<c>dn2cpp_gvm_*</c>) per used generic
    /// virtual method instantiation. A generic virtual has no vtable slot, so the call
    /// site routes through this function: it branches on the receiver's concrete type to
    /// the matching override and falls back to the base default. The prototype goes in the
    /// header (callable from any TU); the body goes in the data TU.
    ///
    /// The cases are the ALLOCATED types (<c>Compilation.ReachAllocatedType</c> crosses
    /// every newly allocated type with every registered dispatcher), and under shared
    /// generics the allocated set contains canonical group owners: a shared body's
    /// <c>newobj</c> resolves to the canonical instantiation, so
    /// <c>Enumerable.OrderedIterator&lt;TElement,$CnRef&gt;</c> is allocated exactly as its
    /// real members are. A canonical owner has no <c>ti_</c> — <see cref="SkipsCanonicalMetadata"/>
    /// is the rule, and its reason is precisely why the case is dead: no runtime instance
    /// ever carries a canonical type-info (the shared ctor stamps the REAL one, handed to it
    /// through the rgctx <c>ClassAlloc</c> slot, whose fill marks that real class allocated
    /// and so gives it its own case here). Emitting the branch anyway names a symbol nothing
    /// defines — a GREEN transpile whose C++ compile fails on an undeclared identifier. So
    /// the canonical case is dropped, which loses no dispatch: every receiver that can exist
    /// at run time is a real member, and a real member that can exist is allocated.</summary>
    private void EmitGvmDispatchers(CppOutput o)
    {
        var dispatchers = _c.UsedGvms.Where(EmitsGvmDispatcher).ToList();
        if (dispatchers.Count == 0)
            return;
        o.Header.AppendLine("// ---- generic virtual method dispatchers ----");
        o.Data.AppendLine("// ---- generic virtual method dispatchers ----");
        foreach (var disp in dispatchers)
        {
            var gvm = disp.Gvm;
            string name = Compilation.GvmDispatchName(gvm);
            // Only a row enters a stripping dispatcher; with no row emitted, nothing does.
            if (disp.Strips && !_reflectedGvmDispatchers.Contains(name))
                continue;
            string ret = gvm.Signature.ReturnType.IsVoid ? "void" : CppTypes.Of(gvm.Signature.ReturnType);
            var decl = new List<string> { $"{disp.Decl.CppStructName}* a0" };
            for (int k = 0; k < gvm.Signature.ParameterTypes.Length; k++)
                decl.Add($"{CppTypes.Of(gvm.Signature.ParameterTypes[k])} a{k + 1}");
            string sig = $"{ret} {name}({string.Join(", ", decl)})";
            o.Header.AppendLine($"{sig};");

            // Argument forwarding: cast a0 to the target receiver, pass a1.. cast to the
            // target's parameter types. The slot signature and the target's may disagree in
            // BY-REF-NESS, not just in the underlying type — a by-value generic-virtual slot
            // (a default interface method doing `var temp = obj; WriteObject(ref temp);`)
            // resolves for a concrete type to a by-ref override. Passing the address of our
            // own by-value parameter is exactly what the DIM's `temp` is (a fresh copy whose
            // write-back is discarded), so `&a{k}` bridges the ABI with identical semantics;
            // the mirror case dereferences. Decide on the TypeDesc KIND, never on the
            // rendered `*`: a class-typed value is a C++ pointer too but is NOT a managed
            // by-ref, and must keep the plain cast.
            // A value type's body takes the payload after the box's header, as its
            // unboxing thunk passes it; an interface default body takes the box.
            string ForwardCall(MethodInfo target)
            {
                string self = target.DeclaringClass.IsValueType
                    ? $"({target.DeclaringClass.CppStructName}*)((Dn2CppObject*)a0 + 1)"
                    : $"({target.DeclaringClass.CppStructName}*)a0";
                var ca = new List<string> { self };
                for (int k = 0; k < target.Signature.ParameterTypes.Length; k++)
                {
                    var tp = target.Signature.ParameterTypes[k];
                    var sp = gvm.Signature.ParameterTypes[k];
                    string tc = CppTypes.Of(tp);
                    bool targetByRef = tp.Kind == TypeKind.ByRef;
                    bool slotByRef = sp.Kind == TypeKind.ByRef;
                    if (targetByRef && !slotByRef)
                        ca.Add($"({tc})&a{k + 1}");
                    else if (!targetByRef && slotByRef)
                        ca.Add($"({tc})*a{k + 1}");
                    else
                        ca.Add($"({tc})a{k + 1}");
                }
                return $"{target.Emittable.CppName}({string.Join(", ", ca)})";
            }
            // A boxed value type's body is entered here, where no compiled call site runs
            // the initializer its instance method triggers.
            string Stmt(MethodInfo target)
            {
                string guard = target.DeclaringClass.IsValueType && InitializerGuard(target) is { } ensure
                    ? $"{ensure}(); " : "";
                return guard + (ret == "void" ? $"{ForwardCall(target)}; return;" : $"return ({ret}){ForwardCall(target)};");
            }

            o.Data.AppendLine(sig);
            o.Data.AppendLine("{");
            o.Data.AppendLine("    const Dn2CppTypeInfo* __t = ((Dn2CppObject*)a0)->type;");
            // A hot-update patch type overrides no generic virtual method, so it takes
            // its nearest AOT ancestor's case; dn2cpp_recorded_receiver steps alike for
            // Delegate.Method and delegate equality.
            if (_hotUpdateBase)
                o.Data.AppendLine("    while ((__t->flags & DN2CPP_TF_PATCH) != 0) __t = __t->base;");
            // The dispatcher's identity and reach chain — the half of a TypeInfoRef diagnosis
            // the case type cannot carry. A thunk, built once per dispatcher and evaluated
            // only if a case ever names an undefined handle.
            Func<string> caseDetail = () =>
                $"{Compilation.GvmDispatchName(gvm)}, reach {_c.ReachChain(gvm)}";
            // One branch per concrete type whose override differs from the base default;
            // types that don't override fall through to the shared base case.
            var branches = new List<string>();
            var bindingBranches = new List<string>();
            bool templateCase = false;
            foreach (var (type, impl) in disp.Cases
                         .Where(kv => kv.Value != gvm && _c.Reachable.Contains(kv.Value))
                         .OrderBy(kv => kv.Key.CppName, StringComparer.Ordinal))
            {
                // A canonical group owner is allocated but has no type-info and can never
                // BE a receiver's type-info (see this method's doc): drop the dead branch
                // rather than name a symbol nothing defines.
                if (SkipsCanonicalMetadata(type))
                    continue;
                if (IsRuntimeTemplateLevel(type))
                {
                    if (Compilation.ContainsCanonPlaceholder(impl.DeclaringClass)
                        && !_c.RuntimeTemplateBodies.Contains(impl))
                        throw new InvalidOperationException(
                            $"runtime template {type.FullName}: {name} selects {impl.CppName}, "
                            + "a placeholder-level body the eligibility verdict did not admit");
                    templateCase = true;
                }
                branches.Add($"    if (__t == {TypeInfoRef(type, "generic-virtual dispatcher case", caseDetail)}) {{ {Stmt(impl)} }}");
            }
            // An ambiguous interface override throws .NET's exception, as the
            // matching interface-table slot does, instead of running the base default.
            foreach (var type in disp.Ambiguous.OrderBy(t => t.CppName, StringComparer.Ordinal))
            {
                if (SkipsCanonicalMetadata(type))
                    continue;
                bool template = IsRuntimeTemplateLevel(type);
                templateCase |= template;
                // __t names a clone's template; the message names the clone.
                string thrown = AmbiguousImplementationThrow(type, disp.Decl, gvm, template ? "a0" : null);
                string branch = $"    if (__t == {TypeInfoRef(type, "generic-virtual dispatcher ambiguous case", caseDetail)}) {thrown}";
                branches.Add(branch);
                bindingBranches.Add(branch);
            }
            // A receiver whose override the image stripped reports it to the reflective
            // call that entered through the row, as a trapped slot does.
            foreach (var type in disp.Stripped.OrderBy(t => t.CppName, StringComparer.Ordinal))
            {
                if (SkipsCanonicalMetadata(type))
                    continue;
                templateCase |= IsRuntimeTemplateLevel(type);
                branches.Add($"    if (__t == {TypeInfoRef(type, "generic-virtual dispatcher stripped case", caseDetail)}) "
                    + $"{{ dn2cpp_reflective_slot_check((const void*)&{name}, ((Dn2CppObject*)a0)->type); __builtin_trap(); }}");
            }
            // A runtime-synthesized clone takes its template level's case. The
            // verdict keeps that case independent of the clone's arguments.
            if (templateCase)
                o.Data.AppendLine("    if ((__t->flags & DN2CPP_TF_RUNTIME_SYNTH) != 0) __t = dn2cpp_runtime_template_of(__t);");
            foreach (var branch in branches)
                o.Data.AppendLine(branch);
            // Base default: the GVM's own (declaring-type) implementation. When it has no
            // body (an abstract generic virtual), every concrete type must have overridden
            // it, so the fallback is unreachable — trap rather than link a missing symbol.
            if (gvm.Rva != 0 && _c.Reachable.Contains(gvm))
                o.Data.AppendLine($"    {Stmt(gvm)}");
            else
            {
                // Entered through its row, a receiver without a case is a body the
                // image stripped, which reflection reports as catchable.
                if (_reflectedGvmDispatchers.Contains(name))
                    o.Data.AppendLine($"    dn2cpp_reflective_slot_check((const void*)&{name}, ((Dn2CppObject*)a0)->type);");
                o.Data.AppendLine("    __builtin_trap();");
                if (ret != "void")
                    // A by-value struct return cannot take a C-style cast from 0
                    // ((t_Foo)0 has no matching conversion); value-init it via the
                    // shared helper. Pointer/scalar returns keep the (T)0 form
                    // byte-for-byte (ZeroInit yields "{}" only for the aggregate
                    // case — Of never renders a sub-word scalar as a return type).
                    o.Data.AppendLine(CppTypes.ZeroInit(ret) == "{}"
                        ? $"    return {CppTypes.ZeroInitExpr(ret)};"
                        : $"    return ({ret})0;");
            }
            o.Data.AppendLine("}");
            if (!disp.BindingSite)
                continue;
            string binding = Compilation.GvmBindingName(gvm);
            o.Header.AppendLine($"void* {binding}(void* a0);");
            o.Data.AppendLine($"void* {binding}(void* a0)");
            o.Data.AppendLine("{");
            o.Data.AppendLine("    const Dn2CppTypeInfo* __t = ((Dn2CppObject*)dn2cpp_null_check(a0))->type;");
            if (_hotUpdateBase)
                o.Data.AppendLine("    while ((__t->flags & DN2CPP_TF_PATCH) != 0) __t = __t->base;");
            if (templateCase)
                o.Data.AppendLine("    if ((__t->flags & DN2CPP_TF_RUNTIME_SYNTH) != 0) __t = dn2cpp_runtime_template_of(__t);");
            foreach (string branch in bindingBranches)
                o.Data.AppendLine(branch);
            o.Data.AppendLine($"    return (void*)&{name};");
            o.Data.AppendLine("}");
        }
        o.Header.AppendLine();
        o.Data.AppendLine();
    }

    /// <summary>The dispatchers the reflection row table names, which a row's invoker
    /// enters. Filled by the type metadata, which is emitted first.</summary>
    private readonly HashSet<string> _reflectedGvmDispatchers = new(StringComparer.Ordinal);

    /// <summary>Whether <see cref="EmitGvmDispatchers"/> emits the dispatcher. A call
    /// site names it; a dispatcher no call site names, which reflection or a hot-update
    /// import enters, must compile over its row's signature, which a reached row's body
    /// already names and a bodiless row's may not.</summary>
    internal bool EmitsGvmDispatcher(Compilation.GvmDispatch disp)
    {
        if (disp.CallSite || _c.Reachable.Contains(disp.Gvm))
            return true;
        var sig = disp.Gvm.Signature;
        try
        {
            if (!StructDeclared(disp.Decl.CppStructName, DeclaredStructNames)
                || !sig.ReturnType.IsVoid && !StructDeclared(CppTypes.Of(sig.ReturnType), DeclaredStructNames))
                return false;
            foreach (var p in sig.ParameterTypes)
                if (!StructDeclared(CppTypes.Of(p), DeclaredStructNames))
                    return false;
            return true;
        }
        // InstantiationBoundException IS a NotSupportedException.
        catch (NotSupportedException e) when (!Compilation.IsMustEscape(e))
        {
            return false;
        }
    }

    /// <summary>The C++ return types that are handed back in registers, so the emitted
    /// signature's first parameter really is its first argument. Everything else is a
    /// struct, and a struct MAY be returned indirectly — which on x86-64 SysV and Win64
    /// means a hidden result pointer occupying the first integer argument register.</summary>
    private static readonly HashSet<string> ScalarReturns = new(System.StringComparer.Ordinal)
    {
        "void", "bool", "int32_t", "uint32_t", "int64_t", "uint64_t",
        "float", "double", "intptr_t", "uintptr_t",
    };

    /// <summary>Whether a slot with this return type is entered with the RECEIVER in
    /// argument 0 — the precondition for a trap that reads the receiver's type name.
    ///
    /// <para>True for void, a scalar, or any pointer (every managed reference lowers to
    /// one). False for a by-value struct return, conservatively and on every target: the
    /// struct may be returned indirectly, and where it is, argument 0 holds the caller's
    /// result buffer rather than the receiver. Over-classifying a small register-returned
    /// struct as unsafe costs a name in an abort message; under-classifying a large one
    /// costs a second crash inside the first, with the diagnosis lost. So: pointers and
    /// scalars only.</para></summary>
    private static bool ReceiverIsFirstArg(TypeDesc ret)
    {
        string c = ret.IsVoid ? "void" : CppTypes.Of(ret);
        return c.EndsWith("*", System.StringComparison.Ordinal) || ScalarReturns.Contains(c);
    }

    // ---- per-signature dispatch-trap thunks -------------------------------------
    //
    // A trap in a dispatch slot must carry the slot's exact C++ signature: a wasm
    // call_indirect checks the callee's type immediate before entering it, so the shared
    // void()-shaped trap symbols die there as an anonymous "function signature mismatch"
    // where the same miss natively reaches the named abort. Each thunk enters through
    // the slot's own signature and forwards the receiver — argument 0 at the C++ level
    // for every return shape, the compiler owning any hidden struct-return buffer — to
    // the receiver-reading reporter. Deduplicated on ABI shape across the whole emission
    // (pointers collapse to void*, value types stay exact — the invoker-thunk
    // classification) and defined inline in generated.h, so every TU shares one
    // definition and one address. A vtable thunk passes its own address for the
    // candidate scan, and the set is registered at init (EmitInitCalls) so
    // dn2cpp_exception_message can recognise a trap without calling it.
    private readonly HashSet<string> _slotTrapThunks = new(StringComparer.Ordinal);
    private readonly List<string> _vcallTrapThunks = new();
    private StringBuilder? _trapThunkHeader;
    private HashSet<string>? _declaredStructNames;
    private IReadOnlySet<string> DeclaredStructNames =>
        _declaredStructNames ??= EmittedClasses.Select(c => c.CppStructName)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>The dispatch signature of the slot <paramref name="decl"/> declares,
    /// rendered for a trap: the shape key that dedups it, the return type, and the
    /// parameter types with the receiver as leading <c>void*</c>. Null when the slot
    /// cannot carry an exact-signature trap — a static (no receiver), a shape
    /// <see cref="CppTypes"/> cannot render, or a by-value type this image never
    /// declared — and the caller degrades to the signature-less historical form.</summary>
    private (string Key, string Ret, List<string> ParamTypes)? SlotTrapShape(MethodInfo decl)
    {
        if (decl.IsStatic)
            return null;
        try
        {
            var key = new StringBuilder();
            var ps = new List<string> { "void*" };
            foreach (var p in decl.Signature.ParameterTypes)
            {
                string cpp = CppTypes.Of(p);
                if (cpp.EndsWith("*", StringComparison.Ordinal))
                {
                    key.Append("_P");
                    ps.Add("void*");
                }
                else
                {
                    if (!StructDeclared(cpp, DeclaredStructNames))
                        return null;
                    key.Append('_').Append(CppNaming.Sanitize(cpp));
                    ps.Add(cpp);
                }
            }
            string ret;
            var rt = decl.Signature.ReturnType;
            if (rt.IsVoid)
            {
                ret = "void";
                key.Append("__r_v");
            }
            else
            {
                string cpp = CppTypes.Of(rt);
                if (cpp.EndsWith("*", StringComparison.Ordinal))
                {
                    ret = "void*";
                    key.Append("__r_P");
                }
                else
                {
                    if (!StructDeclared(cpp, DeclaredStructNames))
                        return null;
                    ret = cpp;
                    key.Append("__r_").Append(CppNaming.Sanitize(cpp));
                }
            }
            return (key.ToString(), ret, ps);
        }
        catch (NotSupportedException e) when (!Compilation.IsMustEscape(e))
        {
            return null;
        }
    }

    /// <summary>The per-signature trap thunk for the unreached dispatch slot
    /// <paramref name="decl"/> declares — <c>itftrap_*</c> for an interface slot,
    /// <c>vtrap_*</c> for a vtable slot — or null when the shape cannot be rendered
    /// (see <see cref="SlotTrapShape"/>). The thunk body never returns: the reporter
    /// aborts or throws, so a non-void return type needs no value. Each thunk passes
    /// its own address, which tells a slot reflection entered directly apart from one
    /// compiled code reached.</summary>
    internal string? SlotTrapThunk(MethodInfo decl, bool vcall)
    {
        if (SlotTrapShape(decl) is not { } shape)
            return null;
        string name = (vcall ? "vtrap" : "itftrap") + shape.Key;
        if (_slotTrapThunks.Add(name))
        {
            var ps = new List<string> { "void* self" };
            ps.AddRange(shape.ParamTypes.Skip(1));
            string body = vcall
                ? $"dn2cpp_vcall_unimplemented_at((Dn2CppObject*)self, (const void*)&{name});"
                : $"dn2cpp_itf_slot_missing_at(self, (const void*)&{name});";
            _trapThunkHeader!.AppendLine($"inline {shape.Ret} {name}({string.Join(", ", ps)}) {{ {body} }}");
            if (vcall)
                _vcallTrapThunks.Add(name);
        }
        return name;
    }

    private readonly Dictionary<string, int> _slotNameIds = new(System.StringComparer.Ordinal);
    private readonly List<string> _slotNames = new();

    // Pass image-local UTF-8 name fragments, not a unique long descriptor per slot.
    // Preserve exact bytes even for unusual metadata names with control/non-ASCII
    // characters when a consumer compiles the generated C++ in a different encoding.
    private string SlotDiagnosticName(string name)
    {
        foreach (char c in name)
            if (c < ' ' || c > '~')
                return CppUtf8Literal(name);
        if (!_slotNameIds.TryGetValue(name, out int id))
        {
            id = _slotNames.Count;
            _slotNames.Add(name);
            _slotNameIds.Add(name, id);
        }
        return "dn2cpp_slot_name_" + id;
    }

    private (string Expression, bool IsType) SlotDiagnosticOwner(ClassInfo cls)
    {
        if (!UseStructuralTypeNames || cls.Context.TypeArgs.Length == 0)
            return (SlotDiagnosticName(cls.FullName), false);
        // Failure stubs must not root a type just to report a name.
        if (TypeInfoSymbolDefined(cls.CppTypeInfoName))
            return (TypeInfoRef(cls, "named dispatch failure"), true);
        return (SlotDiagnosticName(TypeDefinitionDiagnosticName(cls)), false);
    }

    private static string TypeDefinitionDiagnosticName(ClassInfo cls) =>
        cls.Handle.IsNil ? cls.Name : MethodCompiler.OpenDefBacktickName(cls.Module, cls.Handle) ?? cls.Name;

    private readonly record struct NamedSlotMiss(string Owner, string Interface, string Member, int TypeMask)
    {
        public string Text => $"{Owner}, {Interface}, {Member}";
    }

    private NamedSlotMiss NamedSlotMissArgs((string Expression, bool IsType) owner,
        ClassInfo? itf, MethodInfo decl)
    {
        var iface = itf is null ? (Expression: "nullptr", IsType: false) : SlotDiagnosticOwner(itf);
        return new NamedSlotMiss(owner.Expression, iface.Expression, SlotDiagnosticName(decl.Name),
            (owner.IsType ? 1 : 0) | (iface.IsType ? 2 : 0));
    }

    private readonly record struct SlotMissReporterKey(int Unit, string Member, int TypeMask, bool HasInterface);
    private readonly Dictionary<SlotMissReporterKey, int> _slotMissReporterIds = new();
    private readonly List<(SlotMissReporterKey Key, int Uses)> _slotMissReporters = new();

    // Keep the existing slot signature (including wasm call_indirect) and the
    // stub's own address for distinguishing managed reflection from fatal dispatch.
    private string NamedSlotMissStubDef(string name, NamedSlotMiss args, MethodInfo decl, int? reportUnit = null)
    {
        string slotFn = $"(const void*)&{name}";
        if (reportUnit is not { } unit)
            return SlotStubDef(name, NamedSlotMissCall(args.Text, slotFn, args.TypeMask) + ";", decl);
        bool hasInterface = args.Interface != "nullptr";
        // Unit 0 is the primary file; metadata and data chunks have opposite signs.
        var key = new SlotMissReporterKey(unit, args.Member, args.TypeMask, hasInterface);
        if (!_slotMissReporterIds.TryGetValue(key, out int id))
        {
            id = _slotMissReporters.Count;
            _slotMissReporterIds.Add(key, id);
            _slotMissReporters.Add((key, 0));
        }
        _slotMissReporters[id] = (key, _slotMissReporters[id].Uses + 1);
        string ifaceArg = hasInterface ? $", {args.Interface}" : "";
        return SlotStubDef(name, $"dn2cpp_slot_report_{id}({args.Owner}{ifaceArg}, {slotFn});", decl);
    }

    private static string NamedSlotMissCall(string args, string slotFn, int typeMask) => typeMask == 0
        ? $"dn2cpp_slot_missing_named_parts({args}, {slotFn})"
        : $"dn2cpp_slot_missing_structural_parts({args}, {slotFn}, {typeMask}u)";

    // Chunks are streamed before this header is sealed. Defer the choice until
    // every stub in the chunk has registered, so infrequent reports keep the
    // original direct call instead of paying for an extra function.
    private void EmitNamedSlotMissReporters(StringBuilder header)
    {
        for (int i = 0; i < _slotMissReporters.Count; i++)
        {
            var (key, uses) = _slotMissReporters[i];
            string name = $"dn2cpp_slot_report_{i}";
            string iface = key.HasInterface ? "itf" : "nullptr";
            string body = NamedSlotMissCall($"owner, {iface}, {key.Member}", "slotFn", key.TypeMask);
            if (uses < 4)
            {
                string args = key.HasInterface ? "owner, itf, slotFn" : "owner, slotFn";
                header.AppendLine($"#define {name}({args}) {body}");
            }
            else
            {
                string part = key.TypeMask == 0 ? "const char*" : "const void*";
                string ifaceDecl = key.HasInterface ? $", {part} itf" : "";
                header.AppendLine($"[[maybe_unused, noreturn]] DN2CPP_NOINLINE static void {name}"
                    + $"({part} owner{ifaceDecl}, const void* slotFn) {{ {body}; }}");
            }
        }
    }

    private string ArraySlotMissStub(StringBuilder sb, Dictionary<string, string> stubs,
        string prefix, (string Expression, bool IsType) owner, ClassInfo itf, MethodInfo decl,
        int? reportUnit = null)
    {
        var args = NamedSlotMissArgs(owner, itf, decl);
        string key = SlotStubKey(args.Text + "," + args.TypeMask, decl);
        if (!stubs.TryGetValue(key, out var name))
        {
            name = prefix + stubs.Count;
            sb.AppendLine(NamedSlotMissStubDef(name, args, decl, reportUnit));
            stubs[key] = name;
        }
        return name;
    }

    /// <summary>The statement raising .NET's AmbiguousImplementationException
    /// for <paramref name="receiver"/>. A non-null <paramref name="self"/> is
    /// the C++ receiver expression, whose type the runtime names in the
    /// message: a MakeGenericType instantiation shares the dispatch of the
    /// runtime template it was cloned from. Every other receiver's name is
    /// exact at compile time.</summary>
    private static string AmbiguousImplementationThrow(ClassInfo receiver, ClassInfo itf, MethodInfo slot, string? self)
    {
        if (self is null)
            return $"dn2cpp_throw_ambiguous_implementation({CppUtf8Literal(AmbiguousImplementationMessage(receiver, itf, slot))});";
        var (head, tail) = AmbiguousImplementationMessageParts(receiver, itf, slot);
        return $"dn2cpp_throw_ambiguous_implementation_for({self}, {CppUtf8Literal(head)}, {CppUtf8Literal(tail)});";
    }

    /// <summary><see cref="AmbiguousImplementationThrow"/> for a constrained call of
    /// <paramref name="slot"/> on the value type <paramref name="receiver"/>.</summary>
    internal static string ConstrainedAmbiguousImplementationThrow(ClassInfo receiver, MethodInfo slot) =>
        AmbiguousImplementationThrow(receiver, slot.DeclaringClass, slot, null);

    /// <summary>A slot stub's pool key. Slots whose stub texts match can still
    /// differ in signature, and a stub entered through another signature traps
    /// under wasm's call_indirect check.</summary>
    private string SlotStubKey(string text, MethodInfo decl) =>
        text + "\0" + SlotTrapShape(decl)?.Key;

    /// <summary>A non-null <paramref name="self"/> names the receiver parameter
    /// for <paramref name="body"/>, so the slot's signature must render.</summary>
    private string SlotStubDef(string name, string body, MethodInfo decl, string? self = null)
    {
        string sig;
        if (SlotTrapShape(decl) is { } s)
        {
            var ps = s.ParamTypes;
            if (self is not null)
                ps[0] = "void* " + self;
            sig = $"{s.Ret} {name}({string.Join(", ", ps)})";
        }
        else if (self is null)
            sig = $"void {name}()";
        else
            throw new InvalidOperationException($"{name}: a receiver-reading stub needs the slot's signature");
        return $"[[maybe_unused]] static {sig} {{ {body} }}";
    }

    private static void EmitUnboxingThunk(StringBuilder sb, string thunk, ClassInfo cls, MethodInfo im, MethodInfo impl,
        string guard)
    {
        string ret = im.Signature.ReturnType.IsVoid ? "void" : CppTypes.Of(im.Signature.ReturnType);
        var ps = im.Signature.ParameterTypes;
        var decl = new List<string> { $"{im.DeclaringClass.CppStructName}* o" };
        for (int k = 0; k < ps.Length; k++)
            decl.Add($"{CppTypes.Of(ps[k])} a{k}");
        var implPs = impl.Emittable.Signature.ParameterTypes;
        // A static-abstract interface member (generic-math/SIMD operators like
        // IAdditionOperators.op_Addition, INumber.Min/Max, ISimdVector.get_Zero) is
        // implemented by a *static* method with no receiver, so the unboxed `this`
        // pointer must not be prepended — only the real operands are forwarded. The
        // slot stays populated (index alignment is preserved) but the boxed receiver
        // `o` is ignored, which is correct: a static member never reads the instance.
        var callArgs = new List<string>();
        // An interface default body receives the box; a value-type body receives
        // the payload after its object header.
        if (!impl.Emittable.IsStatic)
            callArgs.Add(impl.DeclaringClass.IsInterface
                ? $"({impl.DeclaringClass.CppStructName}*)o"
                : $"({cls.CppStructName}*)((Dn2CppObject*)o + 1)");
        for (int k = 0; k < ps.Length; k++)
            callArgs.Add(NfiSlotArg(implPs[k], $"a{k}"));
        string body = $"{impl.Emittable.CppName}({string.Join(", ", callArgs)})";
        string call = im.Signature.ReturnType.IsVoid ? $"{body};" : $"return ({ret}){body};";
        sb.AppendLine($"static {ret} {thunk}({string.Join(", ", decl)}) {{ {guard}{call} }}");
    }

    /// <summary>One forwarded argument of an interface-slot thunk, cast to the
    /// implementation's spelling. A headerless intrinsic parameter
    /// (CultureInfo/NumberFormatInfo — the <c>const Dn2CppNumberFormatInfo*</c>
    /// lowering) is UNWRAPPED rather than cast: the caller of a slot whose canonical
    /// interface erases the position hands over the interned wrapper
    /// (<see cref="MethodCompiler.NfiWrapErasedCallArgs"/>), and a concrete
    /// implementation body means the raw struct pointer. The unwrap is tolerant, so a
    /// caller that passed the raw pointer is unaffected — which is what makes it safe on
    /// a slot table shared between the closed interface row and its canonical alias
    /// row.</summary>
    private static string NfiSlotArg(TypeDesc implParam, string arg)
    {
        string cpp = CppTypes.Of(implParam);
        return MethodCompiler.IsNfiCppType(cpp)
            ? MethodCompiler.NfiUnwrapExpr(arg, cpp)
            : $"({cpp}){arg}";
    }

    /// <summary>The interface-slot thunk a REFERENCE-typed class needs when its
    /// concrete implementation spells a headerless intrinsic parameter that the
    /// interface's CANONICAL form erases — or null when the slot can hold the
    /// implementation symbol directly (the overwhelmingly common case, and the
    /// case whose emitted bytes must not move).
    /// <para>The asymmetry this closes: a call through
    /// <c>IHolder&lt;CultureInfo&gt;</c> wraps its NFI arguments because the canonical
    /// <c>IHolder&lt;__Canon&gt;</c> reads the position as a managed object — right for
    /// a grouped generic implementer, whose bound body IS the shared canonical one, and
    /// wrong for a NON-generic implementer, whose body takes the raw
    /// <c>const Dn2CppNumberFormatInfo*</c> and reads the wrapper's header as culture
    /// fields. That failure is silent: no crash, just an empty
    /// <c>CultureInfo.Name</c>. The test is on the ABI actually in the slot
    /// (<c>impl.Emittable</c>), not on the interface signature, so an implementer bound
    /// to a shared donor — which already expects the wrapper — keeps its bare
    /// symbol.</para></summary>
    private string? NfiErasedSlotThunk(StringBuilder sb, ClassInfo cls, ClassInfo itf,
                                       MethodInfo im, MethodInfo impl, int slotIndex)
    {
        var citf = _c.CanonicalInterfaceOf(itf);
        if (citf is null)
            return null;
        var cim = citf.Methods.FirstOrDefault(m => m.Name == im.Name && m.VtableSlot == im.VtableSlot);
        if (cim is null)
            return null;
        var ps = im.Signature.ParameterTypes;
        var cps = cim.Signature.ParameterTypes;
        var implPs = impl.Emittable.Signature.ParameterTypes;
        if (ps.Length != cps.Length || ps.Length != implPs.Length)
            return null;
        bool any = false;
        for (int k = 0; k < ps.Length && !any; k++)
            any = MethodCompiler.IsNfiCppType(CppTypes.Of(implPs[k]))
                  && CppTypes.Of(cps[k]) == "Dn2CppObject*";
        if (!any)
            return null;
        string thunk = $"nfithunk_{cls.CppName}_{itf.CppName}_{slotIndex}";
        string ret = im.Signature.ReturnType.IsVoid ? "void" : CppTypes.Of(im.Signature.ReturnType);
        var decl = new List<string> { $"{im.DeclaringClass.CppStructName}* o" };
        for (int k = 0; k < ps.Length; k++)
            decl.Add($"{CppTypes.Of(ps[k])} a{k}");
        var callArgs = new List<string>();
        if (!impl.Emittable.IsStatic)
            callArgs.Add($"({cls.CppStructName}*)o");
        for (int k = 0; k < ps.Length; k++)
            callArgs.Add(NfiSlotArg(implPs[k], $"a{k}"));
        string body = $"{impl.Emittable.CppName}({string.Join(", ", callArgs)})";
        string call = im.Signature.ReturnType.IsVoid ? $"{body};" : $"return ({ret}){body};";
        sb.AppendLine($"static {ret} {thunk}({string.Join(", ", decl)}) {{ {call} }}");
        return thunk;
    }

    /// <summary>Emit the native-layout marshalling struct (<c>tn_&lt;Name&gt;</c>) and the
    /// field-by-field marshal-in / marshal-out helpers for every non-blittable but
    /// marshalable value struct a P/Invoke passes by value or by ref. The managed
    /// <c>t_&lt;Name&gt;</c> layout (already emitted by EmitStructs) and the native
    /// <c>tn_&lt;Name&gt;</c> differ field for field, so the helpers translate between them:
    /// a string field is encoded to / decoded from a NUL-terminated buffer (UTF-8 or UTF-16
    /// per the struct's <c>[StructLayout].CharSet</c>, fixed per struct type), a bool to/from
    /// the 4-byte Win32 BOOL, a sub-word integer to/from its real native width, and a nested
    /// blittable struct copied as-is. The marshal-out string write-back frees a pointer only
    /// when the native REPLACED our [In] buffer (which is GC memory) — the same discipline as
    /// a byref string, keyed off the IN snapshot.</summary>
    internal void EmitPInvokeMarshalStructs(CppOutput o)
    {
        if (_c.PInvokeMarshalStructs.Count == 0)
            return;
        // The native-layout struct (tn_<Name>) and the marshal-in/out helpers are
        // referenced by method bodies at P/Invoke call sites in any TU: the struct type and
        // the helper prototypes go in the header, the helper bodies in the data TU.
        o.Header.AppendLine("// ---- P/Invoke non-blittable struct marshalling ----");
        o.Data.AppendLine("// ---- P/Invoke non-blittable struct marshalling ----");
        foreach (var cls in _c.PInvokeMarshalStructs.OrderBy(c => c.CppName, StringComparer.Ordinal))
        {
            bool unicode = StructCharSetUnicode(cls);
            var fields = cls.Fields.Where(f => !f.IsStatic && !f.IsLiteral).ToList();
            string tn = CppTypes.MarshalStructName(cls);
            string tm = cls.CppStructName;

            // The native-layout struct: each field at its native-ABI width. A
            // [MarshalAs(ByValArray, SizeConst=N)] field embeds its elements inline as a
            // fixed-length C array (<elem>[N]) — exactly the native struct's layout.
            // [StructLayout(Pack)] caps every field's alignment here exactly as it does in
            // the managed layout: this struct IS the unmanaged one, so a packed struct whose
            // native mirror was laid out at natural alignment would have marshalled into the
            // wrong offsets — silently, since nothing but the native library could tell.
            bool tnPacked = cls.LayoutPack > 0;
            if (tnPacked)
                o.Header.AppendLine($"#pragma pack(push, {cls.LayoutPack})");
            o.Header.AppendLine($"struct {tn}");
            o.Header.AppendLine("{");
            foreach (var f in fields)
                o.Header.AppendLine(CppTypes.IsByValArrayField(f)
                    ? $"    {CppTypes.ByValArrayElemNative(f)} {f.CppName}[{f.ByValArraySize}];"
                    : $"    {CppTypes.PInvokeStructFieldNativeType(f.Type)!} {f.CppName};");
            o.Header.AppendLine("};");
            if (tnPacked)
                o.Header.AppendLine("#pragma pack(pop)");
            // ---- the marshalled-layout model's cross-check ----
            //
            // tn_<Name> IS the marshalled layout, laid out by the C++ compiler;
            // Compilation.MarshalLayout.cs computes the same layout by arithmetic over the
            // metadata rows, and Marshal.SizeOf / Marshal.OffsetOf answer from THAT. The
            // two must agree, and the toolchain says so for free at build time, naming the
            // type — a drift would otherwise surface as a wrong NUMBER, which is worse than
            // a refusal. Asserted only where the model HAS an answer: a shape it declines is
            // a declared divergence, visible as the absence of the assert.
            //
            // A pointer-bearing marshalled struct is legitimately smaller on a 32-bit target,
            // so each number is written in sizeof(void*) and the assert is UNGUARDED: it IS
            // the check at 32-bit width, re-evaluated by the C++ compiler against the real
            // pointer size, which is what makes every wasm32 link a proof of the model over
            // the whole corpus. Only an assert the model could pin at 64 bits alone states
            // that premise (`sizeof(void*) != 8 ||`) — per assert, never shared.
            if (_c.MarshalMemberLayoutText(cls) is { } mt)
            {
                o.Header.AppendLine(MarshalLayoutAssert(
                    mt.Size, $"sizeof({tn})", $"marshalled size of {cls.FullName}"));
                foreach (var f in fields)
                    if (mt.Offsets.TryGetValue(f, out var mo))
                        o.Header.AppendLine(MarshalLayoutAssert(
                            mo, $"offsetof({tn}, {f.CppName})",
                            $"marshalled offset of {cls.FullName}.{f.Name}"));
            }
            o.Header.AppendLine($"void dn2cpp_marshalin_{cls.CppName}({tm}* src, {tn}* dst);");
            o.Header.AppendLine($"void dn2cpp_marshalout_{cls.CppName}({tn}* src, {tm}* dst, {tn}* insnap);");

            // marshal-in: managed -> native (string -> GC-allocated NUL-terminated buffer).
            o.Data.AppendLine($"void dn2cpp_marshalin_{cls.CppName}({tm}* src, {tn}* dst)");
            o.Data.AppendLine("{");
            foreach (var f in fields)
                o.Data.AppendLine("    " + MarshalInField(f, unicode));
            o.Data.AppendLine("}");

            // marshal-out: native -> managed (string decoded; a native-replaced pointer freed).
            o.Data.AppendLine($"void dn2cpp_marshalout_{cls.CppName}({tn}* src, {tm}* dst, {tn}* insnap)");
            o.Data.AppendLine("{");
            foreach (var f in fields)
            {
                o.Data.AppendLine("    " + MarshalOutField(o.Data, f, unicode));
                if (f.Type.ContainsGcReferences())
                    o.Data.AppendLine("    dn2cpp_gc_write_barrier_if_heap((void*)dst);");
            }
            o.Data.AppendLine("}");
        }
        o.Header.AppendLine();
        o.Data.AppendLine();
    }

    /// <summary>One cross-check of the marshalled-layout model against the C++ compiler's own
    /// layout of <c>tn_&lt;Name&gt;</c>.</summary>
    private static string MarshalLayoutAssert(ModeledSize m, string measured, string what) =>
        $"static_assert({(m.Guarded ? "sizeof(void*) != 8 || " : "")}{measured} == {m.Text}, "
        + $"{CppUnevaluatedStringLiteral(what + " disagrees with Compilation.MarshalLayout")});";

    /// <summary>The marshal-in statement for one struct field (managed src -> native dst).</summary>
    private static string MarshalInField(FieldInfo f, bool unicode)
    {
        string fn = f.CppName;
        var ft = f.Type;
        if (CppTypes.IsByValArrayField(f))
            // Inline fixed array (managed array ref -> native <elem>[N]): copy the managed
            // elements into the inline slots (truncating a longer array, throwing on a
            // shorter one); a null array zeroes the slots — exactly real .NET's
            // ByValArray copy-in. The managed array's packed stride equals the native
            // element width for a blittable element, so the copy is a memcpy.
            return $"dn2cpp_pinvoke_byvalarr_in(dst->{fn}, {f.ByValArraySize}, "
                + $"sizeof({CppTypes.ByValArrayElemNative(f)}), "
                + $"src->{fn} == nullptr ? nullptr : (const void*)src->{fn}->data, "
                + $"src->{fn} == nullptr ? 0 : src->{fn}->length);";
        if (ft.IsString)
            // The encoder allocates a GC buffer; it stays rooted across the [In] call via
            // the native struct local on the conservatively scanned stack. A struct's
            // CharSet is binary (Unicode = UTF-16, else the default Ansi = the host code
            // page on Windows / UTF-8 on Unix); struct fields have no LPUTF8Str form.
            return $"dst->{fn} = (void*)({(unicode ? "dn2cpp_pinvoke_str_to_utf16" : "dn2cpp_pinvoke_str_to_ansi")}(src->{fn}));";
        if (ft.Kind == TypeKind.Primitive && ft.Primitive == PrimitiveTypeCode.Boolean)
            return $"dst->{fn} = (src->{fn} != 0) ? 1 : 0;";
        if (CppTypes.IsBlittableStruct(ft))
            return $"dst->{fn} = src->{fn};";
        return $"dst->{fn} = ({CppTypes.PInvokeStructFieldNativeType(ft)!})(src->{fn});";
    }

    /// <summary>The marshal-out statement for one struct field (native src -> managed dst).</summary>
    private string MarshalOutField(StringBuilder output, FieldInfo f, bool unicode)
    {
        string fn = f.CppName;
        var ft = f.Type;
        if (CppTypes.IsByValArrayField(f))
        {
            // Inline fixed array (native <elem>[N] -> managed array ref): real .NET
            // allocates a FRESH managed array of N elements on copy-back (never reusing the
            // input), so allocate one in the field's rep and memcpy the inline slots into it.
            // The array is a genuine T[] to the caller, so it carries the element's precise
            // handle rather than the untyped allocator's System.Object[]. The symbol
            // is guaranteed by MethodCompiler.NotePInvokeMarshalStruct, which notes every
            // ByValArray element when the struct joins PInvokeMarshalStructs — this emitter
            // runs before EmitTypeInfos, so it can neither ask nor note here.
            string elemTi = IsSignatureArray(f.Type)
                ? $"dn2cpp_signature_type({EmitBindingSignature(output, QuerySignature(ReflectionFieldSignature(f).Binding), query: true)})"
                : MethodCompiler.PreciseArrayTypeInfoExprOf(f.Type.Element!);
            return CppTypes.ByValArrayRepIsI4(f)
                ? $"dn2cpp_store_release(&dst->{fn}, dn2cpp_pinvoke_byvalarr_out_i4((const void*)src->{fn}, {f.ByValArraySize}, {elemTi}));"
                : $"dn2cpp_store_release(&dst->{fn}, dn2cpp_pinvoke_byvalarr_out_n((const void*)src->{fn}, {f.ByValArraySize}, "
                    + $"sizeof({CppTypes.ByValArrayElemNative(f)}), {elemTi}));";
        }
        if (ft.IsString)
            // Decode the current native pointer; free it only when the native replaced our
            // [In] buffer (result != insnap) — our buffer is GC memory, never free()d.
            return $"dn2cpp_store_release(&dst->{fn}, dn2cpp_pinvoke_byref_str_result(src->{fn}, insnap->{fn}, {(unicode ? 1 : 0)}));";
        if (ft.Kind == TypeKind.Primitive && ft.Primitive == PrimitiveTypeCode.Boolean)
            return $"dst->{fn} = (src->{fn} != 0) ? 1 : 0;";
        if (CppTypes.IsBlittableStruct(ft))
            return $"dst->{fn} = src->{fn};";
        return $"dst->{fn} = ({CppTypes.Of(ft)})(src->{fn});";
    }

    /// <summary>Whether a struct's <c>[StructLayout].CharSet</c> selects UTF-16 (Unicode)
    /// rather than UTF-8 (Ansi/default/Auto) for its char and string fields — the metadata
    /// StringFormat on the TypeDef, which is what real .NET uses to marshal those fields
    /// inside a struct (independent of the importing method's CharSet), defaulting to
    /// Ansi.
    ///
    /// <para>Reads the bit decoded at shape time (<see cref="ClassInfo.LayoutCharSetUnicode"/>)
    /// rather than re-reading the TypeDef here: the marshalled-size model
    /// (<c>Compilation.MarshalLayout.cs</c>) answers <c>Marshal.SizeOf</c> for the same
    /// structs this emitter lays out, and a size that disagrees with the bytes
    /// <c>tn_&lt;Name&gt;</c> actually uses is a silent wrong number. Two readers of one
    /// metadata bit is how that disagreement arrives, so there is one.</para></summary>
    private static bool StructCharSetUnicode(ClassInfo cls) => cls.LayoutCharSetUnicode;

    /// <summary>Declare each native entry point a P/Invoke call lowered to.
    /// One <c>extern "C"</c> declaration per distinct entry-point symbol, named with a
    /// generated alias bound to the real symbol either through a platform-aware <c>asm</c>
    /// label (<c>DN2CPP_PINVOKE_ASM</c>, GNU/Clang — including clang-cl, which still defines
    /// <c>__clang__</c>) or, under real <c>cl.exe</c> (which cannot compile an <c>asm</c>-label
    /// declaration at all), by declaring only the alias and binding it to the real symbol at
    /// link time via an <c>/alternatename</c> linker directive — see
    /// <see cref="EmitPInvokeDecl"/>. Deterministic order (sorted by alias).</summary>
    private void EmitPInvokeDeclarations(StringBuilder sb)
    {
        if (_c.PInvokeCalls.Count == 0)
            return;
        // Dedupe by alias (one declaration per native symbol). Two P/Invoke methods
        // binding the same entry point share one extern; their blittable signatures
        // are expected to agree (a mismatch is a user error → C++ redeclaration).
        // A plain Dictionary, not SortedDictionary: dn2cpp cannot transpile
        // SortedDictionary's ValueCollection.CopyTo when building itself (it delegates to
        // InOrderTreeWalk via an ldftn of an external method). Output is byte-identical —
        // same last-write-wins dedupe, then the Ordinal-ascending OrderBy below.
        var decls = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var m in _c.PInvokeCalls)
        {
            var pinv = m.PInvoke!;
            // A char's native width follows the importing method's CharSet (1-byte Ansi /
            // 2-byte Unicode); EmitPInvokeCall reads the same flag so the extern decl and
            // the call agree.
            bool charUnicode = (pinv.ImportAttributes
                    & System.Reflection.MethodImportAttributes.CharSetMask)
                == System.Reflection.MethodImportAttributes.CharSetUnicode;
            // A per-parameter / return [MarshalAs(UnmanagedType.*)] override can
            // change the native width / encoding; the decl reads the same overrides as the
            // call site (EmitPInvokeCall) so the extern type and the call agree.
            string ret = CppTypes.PInvokeNativeType(
                m.Signature.ReturnType, isReturn: true, charUnicode, pinv.ReturnMarshalAs)!;
            var ps = m.Signature.ParameterTypes.Select((p, i) => CppTypes.PInvokeNativeType(
                p, charUnicode: charUnicode,
                marshalAs: pinv.ParamMarshalAs.TryGetValue(i, out var u)
                    ? u
                    : (System.Runtime.InteropServices.UnmanagedType?)null)!);
            string alias = pinv.CppAlias(m.Signature);
            decls[alias] = EmitPInvokeDecl(pinv, alias, ret, string.Join(", ", ps));
        }
        sb.AppendLine("// ---- P/Invoke native entry points ----");
        foreach (var kv in decls.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            sb.AppendLine(kv.Value);
        sb.AppendLine();
    }

    /// <summary>Open and close the part of generated.h whose declarations are hidden.
    /// The build defines <c>DN2CPP_HIDDEN_VISIBILITY</c> exactly when it compiles with
    /// <c>-fvisibility=hidden</c>, so a build that keeps default visibility keeps it for
    /// these declarations too. A PE image has no symbol visibility, and position-independent
    /// wasm spends more code addressing a hidden symbol than reading its GOT global.</summary>
    private static void BeginHiddenDeclarations(StringBuilder header) =>
        AppendVisibilityPragma(header, "push(hidden)");

    private static void EndHiddenDeclarations(StringBuilder header) =>
        AppendVisibilityPragma(header, "pop");

    private static void AppendVisibilityPragma(StringBuilder header, string action)
    {
        header.AppendLine("#if defined(DN2CPP_HIDDEN_VISIBILITY) && !defined(_WIN32) && !defined(__EMSCRIPTEN__)");
        header.AppendLine($"#pragma GCC visibility {action}");
        header.AppendLine("#endif");
    }

    /// <summary>Program-wide fixup cells for lazy imported MethodDefs and their optional
    /// address-taken forwarders. Inline variables keep the header usable from split body
    /// TUs while stable names and a sorted walk make the emitted bytes independent of
    /// call-site discovery order.</summary>
    private void EmitLazyPInvokeCaches(StringBuilder sb)
    {
        if (_c.LazyPInvokeCaches.Count == 0)
            return;
        sb.AppendLine("// ---- lazy P/Invoke method caches ----");
        foreach (string cache in _c.LazyPInvokeCaches.OrderBy(n => n, StringComparer.Ordinal))
            sb.AppendLine($"inline std::atomic<void*> {cache}{{nullptr}};");
        sb.AppendLine();
    }

    /// <summary>Whether <paramref name="s"/> is a bare C identifier (ASCII letter/underscore
    /// first, then letters/digits/underscores) — real Win32/libc P/Invoke entry points always
    /// are. A .NET ordinal import (<c>EntryPoint = "#42"</c>) is the one documented shape
    /// that is not, and is out of scope under either compiler: it would need
    /// <c>GetProcAddress</c>-by-ordinal dynamic binding, not a link-time
    /// declaration.</summary>
    private static bool IsBareCIdentifier(string s)
    {
        // Indexed loop, not string LINQ — this body runs natively in the
        // self-hosted transpiler and per P/Invoke decl, so it stays
        // allocation-free (string LINQ itself dispatches fine these days).
        if (s.Length == 0 || !(char.IsAsciiLetter(s[0]) || s[0] == '_'))
            return false;
        for (int i = 1; i < s.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(s[i]) && s[i] != '_')
                return false;
        }
        return true;
    }

    /// <summary>Emit one P/Invoke <c>extern "C"</c> declaration, dual-arm on target compiler.
    /// The GNU/Clang arm (also clang-cl, which defines <c>__clang__</c>) is an <c>asm</c>-label
    /// alias. Real <c>cl.exe</c> has no asm-label extension, so its arm declares <em>only</em>
    /// the generated alias (with the lowered/marshalled signature) and binds it to the real
    /// <paramref name="pinv"/>.EntryPoint symbol at link time via an
    /// <c>/alternatename:alias=EntryPoint</c> directive. x64 <c>extern "C"</c> carries no name
    /// decoration, so both names in the directive are exactly their link-time spelling.
    /// Because the real EntryPoint is never redeclared under its own name, it cannot collide
    /// with a CRT header's own prototype of the same symbol, and two DllImports sharing an
    /// EntryPoint with different marshalled signatures cannot collide either (aliases are
    /// deduped by <c>CppAlias</c>, and each gets its own declaration + directive).</summary>
    private static string EmitPInvokeDecl(PInvokeInfo pinv, string alias, string ret, string paramList)
    {
        string clangDecl =
            $"extern \"C\" {ret} {alias}({paramList}) DN2CPP_PINVOKE_ASM(\"{pinv.EntryPoint}\");";
        if (!IsBareCIdentifier(pinv.EntryPoint))
            // Out-of-scope shape (see IsBareCIdentifier) — fail loud at MSVC compile time
            // instead of emitting an invalid declaration token; the GNU/Clang arm is left
            // exactly as it always was (may or may not actually link, unchanged either way).
            return "#if defined(_MSC_VER) && !defined(__clang__)\n"
                + $"#error \"P/Invoke entry point '{pinv.EntryPoint}' is not a plain C "
                + "identifier (e.g. an ordinal import); unsupported under MSVC direct-"
                + "declaration binding — see the Windows P/Invoke notes in docs/STATUS.md.\"\n"
                + "#else\n"
                + clangDecl + "\n"
                + "#endif";
        // MSVC arm: declare ONLY the alias — never redeclare the real EntryPoint symbol
        // under its own name (that collides both with a CRT header's own prototype of the
        // same symbol and with a second DllImport marshalling it differently). The
        // /alternatename directive resolves the otherwise-undefined alias to whatever
        // exports EntryPoint; `#pragma comment(linker, ...)` appends it to this TU's
        // .drectve section, so no CMake change is needed.
        return "#if defined(_MSC_VER) && !defined(__clang__)\n"
            + $"extern \"C\" {ret} {alias}({paramList});\n"
            + $"#pragma comment(linker, \"/alternatename:{alias}={pinv.EntryPoint}\")\n"
            + "#else\n"
            + clangDecl + "\n"
            + "#endif";
    }

    private void EmitStructs(StringBuilder sb)
    {
        sb.AppendLine("// ---- managed type layouts ----");
        _renderedStructRefs.Clear();
        _taskResultCacheLayouts.Clear();
        foreach (var cls in _c.TaskResultCacheLayouts)
            _taskResultCacheLayouts.Add(cls.CppStructName);
        // A grouped specialization's layout IS its canonical owner's
        // (CppStructName redirects), so the alias defines no struct of its own —
        // the owner's single definition serves the whole group.
        static bool IsStructAlias(ClassInfo c) =>
            ClassInfo.ShareStructLayout && c.SharedOwner is not null;
        // The class whose emitted struct definition carries c's layout.
        static ClassInfo StructCarrier(ClassInfo c) => IsStructAlias(c) ? c.SharedOwner! : c;
        static bool InheritsFromAggregateException(ClassInfo c)
        {
            for (var b = c; b is not null; b = b.BaseClass)
                if (b.FullName == "System.AggregateException"
                    || b.BaseClass is null && b.ExternalBaseName == "System.AggregateException")
                    return true;
            return false;
        }
        static bool InheritsFromTaskScheduler(ClassInfo c)
        {
            for (var b = c; b is not null; b = b.BaseClass)
                if (b.FullName == "System.Threading.Tasks.TaskScheduler" && b.Module.AssemblyName == "System.Private.CoreLib"
                    || b.BaseClass is null && b.ExternalBaseName == "System.Threading.Tasks.TaskScheduler")
                    return true;
            return false;
        }
        static bool InheritsFromWaitHandle(ClassInfo c)
        {
            for (var b = c; b is not null; b = b.BaseClass)
            {
                if (b.FullName == "System.Threading.WaitHandle")
                    return true;
                if (b.BaseClass is null
                    && b.ExternalBaseName is "System.Threading.WaitHandle"
                        or "System.Threading.EventWaitHandle")
                    return true;
            }
            return false;
        }
        // Interfaces are emitted as empty structs (below) and can be pointer-field
        // types (e.g. Dictionary._comparer : IEqualityComparer<TKey>), so they need
        // forward declarations too, ahead of any struct that references them.
        // Deduped by name: a whole alias group forward-declares one struct.
        var fwdDeclared = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (var cls in EmittedClasses)
        {
            if (!cls.IsEnum && fwdDeclared.Add(cls.CppStructName))
                sb.AppendLine(cls.FullName == "System.TypedReference"
                    ? $"using {cls.CppStructName} = Dn2CppTypedReference;"
                    : $"struct {cls.CppStructName};");
        }
        sb.AppendLine();

        // Value types first (they appear by value inside other layouts),
        // ordered so struct fields are complete before use.
        var valueTypes = EmittedClasses.Where(c => c.IsValueType && !IsStructAlias(c)).ToList();
        // Track emitted layouts by C++ struct name, not ClassInfo identity: a
        // by-value field can reference a name-twin of a type EmittedClasses
        // deduped out (the same shared-source struct from another assembly —
        // e.g. RegexParser._optionsStack : the RegularExpressions copy of
        // ValueListBuilder<int>, while only the CoreLib copy is emitted). Both
        // resolve to one struct name, so readiness keys on that name.
        var emitted = new HashSet<string>(System.StringComparer.Ordinal);
        while (valueTypes.Count > 0)
        {
            var ready = valueTypes.Where(v =>
                // An opaque value type (a reference-only struct from a dead-branch
                // cast) is emitted field-less by EmitOneStruct, so it imposes no
                // layout ordering — its by-value field types were never pulled into
                // the emit closure and must not be waited on (e.g. EventSource's
                // PropertyValue, whose nested explicit-layout Scalar union is never
                // emitted).
                IsOpaque(v) || v.Fields
                // Intrinsic value-type fields (Task-family async structs) are
                // provided by the runtime header, so they impose no emission
                // ordering.
                .Where(f => !f.IsStatic && f.Type.Kind == TypeKind.Class
                            && f.Type.Class!.IsValueType && f.Type.Class!.IntrinsicCppName is null)
                .All(f => emitted.Contains(StructCarrier(f.Type.Class!).CppStructName))).ToList();
            if (ready.Count == 0)
            {
                // A genuine cycle (only possible among full-layout value types):
                // name each stuck struct and the unemitted by-value field holding
                // it up, so the bare message is debuggable.
                var stuck = string.Join("; ", valueTypes.Select(v =>
                    v.FullName + " -> [" + string.Join(", ", v.Fields
                        .Where(f => !f.IsStatic && f.Type.Kind == TypeKind.Class
                                    && f.Type.Class!.IsValueType && f.Type.Class!.IntrinsicCppName is null
                                    && !emitted.Contains(StructCarrier(f.Type.Class!).CppStructName))
                        .Select(f => f.Name + ":" + f.Type.Class!.FullName)) + "]"));
                throw new NotSupportedException("Cyclic struct layout dependency: " + stuck);
            }
            foreach (var cls in ready)
            {
                EmitOneStruct(sb, cls, baseName: null);
                emitted.Add(cls.CppStructName);
                valueTypes.Remove(cls);
            }
        }

        foreach (var cls in TopoOrder())
        {
            if (cls.IsValueType || cls.IsEnum || IsStructAlias(cls))
                continue;
            // Emit one struct per C++ name: a tree-shaken base pulled into the
            // topo order via a subclass chain can be a name-twin of an already-
            // emitted type (shared-source classes duplicated across assemblies).
            if (!emitted.Add(cls.CppStructName))
                continue;
            if (cls.IsDelegate)
            {
                // Must mirror Dn2CppDelegate's layout (combine/remove rely on it).
                sb.AppendLine($"struct {cls.CppStructName} : Dn2CppObject");
                sb.AppendLine("{");
                sb.AppendLine("    Dn2CppObject* f_target;");
                sb.AppendLine("    void* f_method;");
                sb.AppendLine("    Dn2CppObject* f_prev;");
                sb.AppendLine("    const Dn2CppDelegateMethodIdentity* f_identity;");
                sb.AppendLine("    Dn2CppObject* f_entry;");
                sb.AppendLine("    std::atomic<Dn2CppDelegateInvocationCache*> f_invocationCache;");
                sb.AppendLine("    std::atomic<bool> f_bindingSnapshotted;");
                sb.AppendLine("};");
                continue;
            }
            // A non-opaque class chains through its non-opaque base. When the base
            // is opaque (typically System.Exception or System.Object) the layout
            // roots at Dn2CppObject — except for runtime-owned prefixes whose hidden
            // fields must precede every user-defined instance field.
            string baseName;
            if (!IsOpaque(cls) && cls.BaseClass is { IntrinsicCppName: null } bc && !IsOpaque(bc))
                baseName = bc.CppStructName;
            else if (!IsOpaque(cls) && cls.BaseClass is { } parameter && _c.LaysOutManagedReflectionBase(parameter))
                baseName = parameter.CppStructName;
            else if (!IsOpaque(cls) && InheritsFromAggregateException(cls))
                baseName = "Dn2CppAggregateExceptionObject";
            else if (!IsOpaque(cls) && Compilation.InheritsFromException(cls))
                baseName = "Dn2CppExceptionObject";
            else if (!IsOpaque(cls) && cls.BaseClass?.IntrinsicCppName == "Dn2CppTask*")
                baseName = "Dn2CppTask";
            else if (InheritsFromTaskScheduler(cls))
                baseName = "Dn2CppTaskScheduler";
            else if (!IsOpaque(cls) && InheritsFromWaitHandle(cls))
                baseName = "Dn2CppWaitHandle";
            else
                baseName = "Dn2CppObject";
            _renderedStructRefs.Add((cls, "<base>", baseName));
            EmitOneStruct(sb, cls, baseName);
        }
        sb.AppendLine();

        // Every t_ name a layout spelled must be one this emission declared. The C++
        // compiler catches the miss too, but only as "unknown type name" with nothing
        // saying which class, which field, or why the type never reached the emit set.
        var declared = new HashSet<string>(fwdDeclared, System.StringComparer.Ordinal);
        declared.UnionWith(emitted);
        foreach (var (cls, member, cpp) in _renderedStructRefs)
            if (!StructDeclared(cpp, declared))
                throw new InvalidOperationException(
                    $"{cls.FullName}.{member} is laid out as {cpp}, which no emitted struct "
                    + "declares — the type was never closed into the emit set");
    }

    /// <summary>A field's rendered storage type, recorded for the declared-name check at
    /// the end of <see cref="EmitStructs"/>.</summary>
    private string FieldStorage(ClassInfo cls, FieldInfo f)
    {
        string t = CppTypes.FieldOf(f);
        _renderedStructRefs.Add((cls, f.Name, t));
        return t;
    }

    private void EmitOneStruct(StringBuilder sb, ClassInfo cls, string? baseName)
    {
        // Typedref signatures and CoreLib instance bodies share the runtime storage alias.
        if (cls.FullName == "System.TypedReference")
            return;
        (ModeledSize Size, ModeledSize Align)? opaqueLayout =
            IsOpaque(cls) && cls.IsValueType ? TryModeledStructLayout(cls) : null;
        // [StructLayout(Pack = N)] caps every field's alignment at N bytes; the
        // pragma makes the C++ compiler apply the same cap so the layout matches the
        // CLR's packed layout (value types only — a class's Pack has no emitted
        // layout contract here).
        bool packed = !IsOpaque(cls) && cls.IsValueType && cls.LayoutPack > 0;
        if (packed)
            sb.AppendLine($"#pragma pack(push, {cls.LayoutPack})");
        string align = "";
        if (opaqueLayout is { } ol && ol.Align.Text != "1")
            align = $" alignas({ol.Align.Text})";
        sb.AppendLine(baseName is null
            ? $"struct{align} {cls.CppStructName}"
            : $"struct{align} {cls.CppStructName} : {baseName}");
        sb.AppendLine("{");
        ModeledSize? explicitSize = null;
        // An opaque VALUE type is field-less, but its type-info still stamps instanceSize
        // as sizeof(this shell), and reflection's Unsafe.SizeOf<T>, Marshal.SizeOf(Type)
        // and the reflection array element stride all read that stamp — an empty shell's
        // sizeof (1) is a silently wrong answer for every one of them. Pad the shell to the
        // modeled CLR layout extent so sizeof tells the truth. When the extent is unknown
        // the shell stays empty and the type-info is stamped DN2CPP_TF_LAYOUT_UNKNOWN, so
        // the size readers throw instead of answering that 1 (see _layoutUnknown).
        // The shell IS its size, so a total the model cannot write width-independently —
        // the narrow reading refused the type — takes the same unknown channel a missing
        // extent takes, rather than baking a 64-bit width a wasm32 build would then carry.
        // An opaque type is by definition one this program never lays out itself, so a
        // reader throwing when asked is the proportionate answer; no corpus type reaches
        // it today. A one-byte extent cannot: it holds no pointer, so both readings exist.
        if (IsOpaque(cls) && cls.IsValueType)
        {
            if (opaqueLayout is { } modeled)
            {
                if (modeled.Size.Text != "1")
                    sb.AppendLine($"    uint8_t __opaque_pad[{modeled.Size.Text}];");
            }
            else if (!cls.IsEnum)
                _layoutUnknown.Add(cls.CppStructName);
        }
        if (cls.FullName == "System.Globalization.DateTimeFormatInfo")
        {
            sb.AppendLine("    Dn2CppString* dn2cpp_date_separator;");
            sb.AppendLine("    int32_t dn2cpp_read_only;");
        }
        // Opaque reference types (Object/Exception, dead-branch refs): members are
        // inlined and real fields never materialized.
        if (!IsOpaque(cls) || _c.LaysOutManagedReflectionBase(cls))
        {
            var instanceFields = cls.Fields.Where(f => !f.IsStatic).ToList();
            // An [InlineArray(N)] struct's single field provides storage for N
            // contiguous elements — lay it out as that field repeated N times so the
            // ldflda + pointer-stride element access (and the span built over it) stays
            // in bounds (params-ReadOnlySpan lowering).
            if (cls.InlineArrayLength > 0 && instanceFields.Count == 1)
                // Storage-width elements (FieldOf; InlineArray owners are
                // exact-layout) — span windows over the buffer use the element's
                // real stride.
                sb.AppendLine($"    {FieldStorage(cls, instanceFields[0])} {instanceFields[0].CppName}[{cls.InlineLengthExpression}];");
            else if (cls.IsExplicitLayout
                     && (instanceFields.Count > 0 || cls.LayoutSize > 0))
                // Both value types and reference types: a class's explicit region
                // follows the Dn2CppObject header (baseName), and FieldOffset is
                // relative to that region's start, exactly as the CLR places fields
                // after the method-table pointer.
                explicitSize = EmitExplicitLayoutBody(sb, cls, instanceFields);
            else if (NeedsDeclaredSizeArm(cls, instanceFields))
            {
                // A declared [StructLayout(Size = N)] reaching past the fields is stated as
                // N, in the same union arm the explicit layout uses, and never as a trailing
                // pad: for a struct whose fields end on a pointer that pad is 0 at 64-bit
                // width and positive at 32, which no array length written after the fields
                // can express. N is metadata and so target-independent; the union's own max
                // supplies the field end at whichever width the C++ compiler is building for.
                if (instanceFields.Count == 0)
                    sb.AppendLine($"    uint8_t __struct_size_pad[{cls.LayoutSize}];");
                else
                {
                    sb.AppendLine("    union");
                    sb.AppendLine("    {");
                    sb.AppendLine($"        uint8_t __struct_size_pad[{cls.LayoutSize}];");
                    sb.AppendLine("        struct");
                    sb.AppendLine("        {");
                    foreach (var f in instanceFields)
                        sb.AppendLine($"            {FieldStorage(cls, f)} {f.CppName};");
                    sb.AppendLine("        };");
                    sb.AppendLine("    };");
                }
            }
            else
            {
                var gaps = cls.IsValueType && _taskResultCacheLayouts.Contains(cls.CppStructName)
                    ? TaskResultCacheGaps(cls, instanceFields) : null;
                for (int i = 0; i < instanceFields.Count; i++)
                {
                    if (gaps is not null)
                        EmitTaskResultCacheGap(sb, i, gaps[i], copy: false);
                    var f = instanceFields[i];
                    string versionAlign = f.Name == "_version" && _c.IsList(cls) ? "DN2CPP_LIST_VERSION_ALIGN " : "";
                    sb.AppendLine($"    {versionAlign}{FieldStorage(cls, f)} {f.CppName};");
                }
                // A C# `fixed E buf[N]` lowers to a compiler-generated <buf>e__FixedBuffer
                // value type with a single element field of type E and an explicit
                // ClassLayout size of N*sizeof(E). The buffer is addressed as
                // `&FixedElementField + i`, so the struct must occupy the full N elements
                // even though it declares one — pad the lone scalar up to the declared size
                // (kept scalar so `&field` stays an E*, matching the ldflda call site).
                int pad = FixedBufferPadding(cls, instanceFields);
                if (pad > 0)
                    sb.AppendLine($"    uint8_t __fixedbuffer_pad[{pad}];");
                if (gaps is not null)
                {
                    EmitTaskResultCacheGap(sb, instanceFields.Count, gaps[instanceFields.Count], copy: false);
                    if (gaps.Any(g => g.Wide > 0 || g.Narrow > 0))
                    {
                        sb.AppendLine($"    static void dn2cpp_copy_task_cache_padding(uint8_t* bits, const void* root, const {cls.CppStructName}& value)");
                        sb.AppendLine("    {");
                        sb.AppendLine("        (void)bits; (void)root; (void)value;");
                        for (int i = 0; i < gaps.Length; i++)
                            EmitTaskResultCacheGap(sb, i, gaps[i], copy: true);
                        sb.AppendLine("    }");
                    }
                }
            }
        }
        sb.AppendLine("};");
        if (packed)
            sb.AppendLine("#pragma pack(pop)");
        // The explicit-layout emission computed the exact byte size the CLR gives
        // the struct; pin the C++ compiler to it so any divergence (a mis-modeled
        // field width/alignment) is a compile error, not silent ABI corruption.
        // Only for a value type: a reference type's sizeof also carries the
        // Dn2CppObject header, so the union total is not its whole sizeof — the
        // field offsets are pinned by the emitted union arms regardless.
        // Unguarded at every width: the body emission refuses a total it cannot write in
        // sizeof(void*), so a guarded size never reaches here.
        if (explicitSize is { } esz && cls.IsValueType)
            sb.AppendLine($"static_assert(sizeof({cls.CppStructName}) == {esz.Text}, {CppUnevaluatedStringLiteral("explicit layout size mismatch: " + cls.FullName)});");
        // Safety net: every value type lays out at real storage width, and the
        // extent model (TryStructExtent) mirrors the emitted body — pin the C++
        // compiler to the modeled size so a divergence (an alignment rule the
        // model missed) is a loud compile error, not a silently wrong sizeof.
        // A pointer-bearing struct is read at both widths and the pair rendered
        // as target-independent text, so the 32-bit build checks it too; only a
        // type the narrow reading refuses falls back to stating the premise.
        // Unlike the explicit and marshalled models, no narrow-reading wrapper is
        // needed here: TryStructExtent already swallows a NotSupportedException.
        else if (!IsOpaque(cls) && cls.IsValueType && TryStructExtent(cls, PointerWidth.Bytes64) is { } ext)
        {
            var sz = PointerWidth.Model(ext.Size, TryStructExtent(cls, PointerWidth.Bytes32)?.Size);
            sb.AppendLine($"static_assert({(sz.Guarded ? "sizeof(void*) != 8 || " : "")}sizeof({cls.CppStructName}) == {sz.Text}, {CppUnevaluatedStringLiteral("sequential layout size mismatch: " + cls.FullName)});");
        }
    }

    // Named arrays make managed layout gaps, including a fieldless value's
    // storage byte, survive initialized C++ aggregate copies.
    private (int Wide, int Narrow)[]? TaskResultCacheGaps(ClassInfo cls, List<FieldInfo> fields)
    {
        if (fields.Count == 0)
            return [(1, 1)];
        int[]? AtWidth(int ptr)
        {
            var gaps = new int[fields.Count + 1];
            int cursor = 0, align = 1;
            for (int i = 0; i < fields.Count; i++)
            {
                if (TryFieldExtent(fields[i].Type, ptr, taskCache: true) is not { } extent)
                    return null;
                int a = cls.LayoutPack > 0 ? Math.Min(cls.LayoutPack, extent.Align) : extent.Align;
                align = Math.Max(align, a);
                int offset = RoundUp(cursor, a);
                gaps[i] = offset - cursor;
                cursor = offset + extent.Size;
            }
            cursor += FixedBufferPadding(cls, fields);
            gaps[fields.Count] = RoundUp(cursor, align) - cursor;
            return gaps;
        }

        if (AtWidth(PointerWidth.Bytes64) is not { } wide
            || AtWidth(PointerWidth.Bytes32) is not { } narrow)
            throw new NotSupportedException($"{cls.FullName}: cannot preserve Task result cache layout gaps at both pointer widths");
        var result = new (int Wide, int Narrow)[wide.Length];
        for (int i = 0; i < result.Length; i++)
            result[i] = (wide[i], narrow[i]);
        return result;
    }

    private static void EmitTaskResultCacheGap(StringBuilder sb, int index, (int Wide, int Narrow) gap, bool copy)
    {
        if (gap.Wide == 0 && gap.Narrow == 0)
            return;
        if (gap.Wide == 0 || gap.Narrow == 0)
            sb.AppendLine(gap.Wide > 0 ? "#if INTPTR_MAX == INT64_MAX" : "#if INTPTR_MAX == INT32_MAX");
        string name = $"__task_cache_pad_{index}";
        if (copy)
            sb.AppendLine($"        std::memcpy(bits + (reinterpret_cast<const uint8_t*>(&value.{name}) - static_cast<const uint8_t*>(root)), value.{name}, sizeof(value.{name}));");
        else
        {
            string size = gap.Wide > 0 && gap.Narrow > 0
                ? PointerWidth.Model(gap.Wide, gap.Narrow).Text : Math.Max(gap.Wide, gap.Narrow).ToString();
            sb.AppendLine($"    uint8_t {name}[{size}];");
        }
        if (gap.Wide == 0 || gap.Narrow == 0)
            sb.AppendLine("#endif");
    }

    /// <summary>Emits the body of a <c>[StructLayout(LayoutKind.Explicit)]</c> value
    /// type OR reference type as one anonymous union: a leading
    /// <c>uint8_t __explicit_pad[total]</c> arm (fixing the total size and guaranteeing
    /// <c>{}</c> zero-initialization of the whole layout), then one arm per field — the
    /// field itself for offset 0, or an anonymous struct
    /// <c>{ uint8_t __pad_&lt;field&gt;[offset]; T field; }</c> placing it at its exact
    /// byte offset. For a reference type the union follows the Dn2CppObject base
    /// subobject, so the offsets are relative to the field region exactly as the CLR
    /// places them after the method-table pointer. Fields use their real storage width
    /// (<see cref="CppTypes.FieldOf"/>, as every field does), so overlapping arms pun
    /// bytes exactly like the CLR layout.
    /// Returns the rendered total size (the value-type caller pins sizeof to it).
    /// Unrepresentable shapes (a GC reference field overlapping another field, an
    /// unsized field type, an offset misaligned for the field's C++ alignment, a total
    /// only one pointer width can express) throw with the type named.</summary>
    private ModeledSize EmitExplicitLayoutBody(StringBuilder sb, ClassInfo cls, List<FieldInfo> fields)
    {
        // Unlike every other emitted body, this one FIXES the total size — the pad arm is
        // what the union measures. So a size that leans on the pointer width must be
        // written in sizeof(void*), or the struct is a 64-bit size on a 32-bit target and
        // a copy of it walks off the end of the ABI's storage.
        var size = PointerWidth.Model(ExplicitLayoutExtent(cls, fields, PointerWidth.Bytes64).Size,
                                      TryExplicitLayoutSize(cls, fields, PointerWidth.Bytes32));
        // The narrow reading refused the shape, so there is no second number to select
        // between and nothing here to degrade to — a field-bearing type must get a body.
        // Refusing is also what every other unrepresentable explicit shape does.
        if (size.Guarded)
            throw new NotSupportedException(
                $"{cls.FullName}: the LayoutKind.Explicit total cannot be written in sizeof(void*) — "
                + "the 32-bit reading of this layout is refused, and the emitted union FIXES the "
                + "total, so the 64-bit size would become the type's size on a 32-bit target");
        if (fields.Count == 0)
        {
            sb.AppendLine($"    uint8_t __explicit_pad[{size.Text}];");
            return size;
        }
        sb.AppendLine("    union");
        sb.AppendLine("    {");
        sb.AppendLine($"        uint8_t __explicit_pad[{size.Text}];");
        foreach (var f in fields)
        {
            string t = FieldStorage(cls, f);
            sb.AppendLine(f.ExplicitOffset == 0
                ? $"        {t} {f.CppName};"
                : $"        struct {{ uint8_t __pad_{f.CppName}[{f.ExplicitOffset}]; {t} {f.CppName}; }};");
        }
        sb.AppendLine("    };");
        return size;
    }

    /// <summary>The explicit-layout total at a pointer width other than the model's own —
    /// a second reading, never a diagnosis: a shape the layout model refuses is refused
    /// loudly by the 64-bit reading alone, and a width that refuses where 64 bits did not
    /// just means the size cannot be written in <c>sizeof(void*)</c>.</summary>
    private int? TryExplicitLayoutSize(ClassInfo cls, List<FieldInfo> fields, int ptr)
    {
        try
        {
            return ExplicitLayoutExtent(cls, fields, ptr).Size;
        }
        catch (NotSupportedException e) when (!Compilation.IsMustEscape(e))
        {
            return null;
        }
    }

    /// <summary>The exact byte size and alignment of an explicit-layout value type (or
    /// the explicit field region of a reference type) with pointers <paramref name="ptr"/>
    /// bytes wide: fields end at max(offset + field size), grown to any declared
    /// <c>[StructLayout(Size = N)]</c> and rounded up to the max (pack-capped) field
    /// alignment — exactly what the emitted union produces in C++ and what the CLR
    /// computes. Throws (naming the type and field) for every shape the union
    /// emission cannot represent; see <see cref="EmitExplicitLayoutBody"/>. A declared
    /// size makes max(Size, field end) the byte count that must be representable, so
    /// the refusal names that total rather than the Size that may not be the offender.</summary>
    private (int Size, int Align) ExplicitLayoutExtent(ClassInfo cls, List<FieldInfo> fields, int ptr, bool taskCache = false)
    {
        int pack = cls.LayoutPack;
        int align = 1, end = 0;
        var placed = new List<(FieldInfo F, int Off, int Size, bool Gc)>();
        foreach (var f in fields)
        {
            if (f.ExplicitOffset < 0)
                throw new NotSupportedException(
                    $"{cls.FullName}.{f.Name}: a LayoutKind.Explicit field without [FieldOffset] is not supported");
            if (TryFieldExtent(f.Type, ptr, taskCache) is not { } e)
                throw new NotSupportedException(
                    $"{cls.FullName}.{f.Name}: cannot compute the size of field type {f.Type} inside a LayoutKind.Explicit struct");
            int a = pack > 0 && e.Align > pack ? pack : e.Align;
            if (f.ExplicitOffset % a != 0)
                throw new NotSupportedException(
                    $"{cls.FullName}.{f.Name}: [FieldOffset({f.ExplicitOffset})] is not a multiple of the field's {a}-byte alignment, which the emitted C++ layout cannot represent");
            if (a > align) align = a;
            if (f.ExplicitOffset + e.Size > end) end = f.ExplicitOffset + e.Size;
            placed.Add((f, f.ExplicitOffset, e.Size, f.Type.ContainsGcReferences()));
        }
        // A GC-reference field may sit at its own offset but may NOT overlap another
        // field. Boehm scans the object conservatively, so a non-overlapping
        // reference is found and kept alive wherever it lands (the common interop /
        // tagged-union-with-a-reference shape); but a reference sharing bytes with
        // another arm has overlap semantics this union emission does not model.
        // That includes compatible reference slots that CLR permits to alias.
        foreach (var (f, off, size, gc) in placed)
        {
            if (!gc) continue;
            foreach (var (g, goff, gsize, _) in placed)
            {
                if (ReferenceEquals(f, g)) continue;
                if (off < goff + gsize && goff < off + size)
                    throw new NotSupportedException(
                        $"{cls.FullName}.{f.Name}: a GC-reference field overlapping another field in a LayoutKind.Explicit type is not supported");
            }
        }
        int content = Math.Max(end, cls.LayoutSize);
        if (content == 0) content = 1;
        int total = RoundUp(content, align);
        // What real .NET measures is max(Size, end) with the alignment intact — sizeof,
        // Unsafe.SizeOf, Marshal.SizeOf and the array stride alike, so Explicit Size=6 over
        // an int is 6 and Size=4 over {IntPtr@0, byte@8} is 9. C++ cannot express a size
        // that is not a multiple of alignof, so the offender is that total and not always
        // the declared Size. Asserted by build-and-run-marshal-pinning.sh's negative arms.
        if (cls.LayoutSize > 0 && content % align != 0)
            throw new NotSupportedException(
                $"{cls.FullName}: explicit Size={cls.LayoutSize} over fields ending at byte {end} gives a {content}-byte struct, not a multiple of its {align}-byte alignment, which the emitted C++ layout cannot represent");
        return (total, align);
    }

    /// <summary>Whether an emitted sequential value-type body must FIX its total with a
    /// declared-size arm because a <c>[StructLayout(Size = N)]</c> reaches past its fields;
    /// false for the fixed-buffer shape, which the caller pads scalar-first for its own
    /// reason. Asked at BOTH pointer widths because the padding is what moves: a struct
    /// whose fields end on a pointer needs none at 64 bits and 8 bytes at 32, and the arm
    /// is the only shape that can state either.</summary>
    private bool NeedsDeclaredSizeArm(ClassInfo cls, List<FieldInfo> fields)
    {
        if (FixedBufferPadding(cls, fields) > 0)
            return false;
        // Unguarded at the model's own width: a declared size the emitted layout cannot
        // represent must fail the transpile, and that verdict is the 64-bit reading's.
        return SequentialSizePadding(cls, fields, PointerWidth.Bytes64) > 0
               || TrySequentialSizePadding(cls, fields, PointerWidth.Bytes32) > 0;
    }

    /// <summary>The declared-size padding at a pointer width other than the model's own — a
    /// second reading, never a diagnosis, exactly as
    /// <see cref="TryExplicitLayoutSize"/> is: a shape the layout model refuses is refused
    /// loudly by the 64-bit reading alone.</summary>
    private int TrySequentialSizePadding(ClassInfo cls, List<FieldInfo> fields, int ptr)
    {
        try
        {
            return SequentialSizePadding(cls, fields, ptr);
        }
        catch (NotSupportedException e) when (!Compilation.IsMustEscape(e))
        {
            return 0;
        }
    }

    /// <summary>The trailing padding a sequential value type with a declared
    /// <c>[StructLayout(Size = N)]</c> needs so its C++ <c>sizeof</c> reaches N —
    /// the general form of the fixed-buffer special case (which the caller checks
    /// first). The extent model adds it to the field end; the emitted body states the
    /// resulting total instead (see <see cref="NeedsDeclaredSizeArm"/>).
    /// 0 when there is no declared size, the natural size already covers it
    /// (e.g. every empty struct declares Size=1, and C++ gives it 1 anyway), or the
    /// field extents cannot be computed (previous behavior: no pad).
    ///
    /// <para>A declared size is a FLOOR that suppresses the rounding: real .NET measures
    /// <c>max(Size, field end)</c> with the alignment intact — sizeof, Unsafe.SizeOf,
    /// Marshal.SizeOf and the array stride alike — so Size=6 over an int is 6, and
    /// Size=4 over {IntPtr,byte} is 9. C++ cannot express a size that is not a multiple
    /// of alignof, so that total is refused loudly, ahead of the early return: the shape
    /// is unrepresentable whether or not it needs a pad. Past the refusal the natural
    /// size already equals that total, which is why the pad below stays
    /// <c>Size - end</c> — recomputing it would move types whose declared size merely
    /// equals their natural one onto the declared-size union arm for nothing. Asserted
    /// by build-and-run-marshal-pinning.sh's negative arms.</para></summary>
    private int SequentialSizePadding(ClassInfo cls, List<FieldInfo> fields, int ptr, bool taskCache = false)
    {
        if (!cls.IsValueType || cls.LayoutSize <= 0)
            return 0;
        if (TrySequentialFieldsEnd(cls, fields, ptr, taskCache) is not { } e)
            return 0;
        int total = Math.Max(cls.LayoutSize, e.End);
        if (total % e.Align != 0)
            throw new NotSupportedException(
                $"{cls.FullName}: Size={cls.LayoutSize} over fields ending at byte {e.End} gives a {total}-byte struct, not a multiple of its {e.Align}-byte alignment, which the emitted C++ layout cannot represent");
        int natural = Math.Max(RoundUp(e.End, e.Align), 1);
        if (cls.LayoutSize <= natural)
            return 0;
        return cls.LayoutSize - e.End;
    }

    /// <summary>Where a sequential value type's emitted members end (before any
    /// trailing size padding) and its alignment, following the C layout rules the
    /// C++ compiler applies to the emitted body: each member at
    /// <see cref="CppTypes.FieldOf"/> width, aligned to its (pack-capped) natural
    /// alignment. Includes the fixed-buffer trailing pad. Null when a member's
    /// extent is unknown (an intrinsic/opaque/external field type).</summary>
    private (int End, int Align)? TrySequentialFieldsEnd(ClassInfo cls, List<FieldInfo> fields, int ptr, bool taskCache = false)
    {
        int pack = cls.LayoutPack;
        int cursor = 0, align = 1;
        foreach (var f in fields)
        {
            if (TryFieldExtent(f.Type, ptr, taskCache) is not { } e)
                return null;
            int a = pack > 0 && e.Align > pack ? pack : e.Align;
            if (a > align) align = a;
            cursor = RoundUp(cursor, a) + e.Size;
        }
        cursor += FixedBufferPadding(cls, fields);
        return (cursor, align);
    }

    /// <summary>The byte size and alignment of the intrinsic-modeled value-type C++
    /// structs — the date/time/decimal family that <see cref="CppTypes"/> maps to a
    /// hand-written runtime struct (<c>runtime/core/dn2cpp_core.h</c>) rather than a
    /// transpiled <c>t_*</c> body, so <see cref="TryStructExtent"/> has no field rows to
    /// sum. Values mirror those C++ definitions; a divergence (a runtime struct changing
    /// width) is caught loudly by the layout <c>static_assert</c> the caller emits — the
    /// enclosing struct's <c>sizeof</c> is pinned to the total these produce — never
    /// silently. Only the pointer-free blittable value types are listed: a pointer-bearing
    /// intrinsic value type (e.g. GCHandle) or a SIMD vector is left unknown, so an
    /// explicit-layout field of one still aborts loudly rather than guessing a width.
    ///
    /// <para>These are REPRESENTATION sizes, and each equals real .NET's
    /// <c>Unsafe.SizeOf</c>. Keep it that way by changing the C++ STRUCT, never by adding a
    /// per-type "CLR layout size" metadata override: the readers do not share code — the
    /// statically lowered <c>Unsafe.SizeOf&lt;T&gt;()</c> and IL <c>sizeof</c> are a C++
    /// <c>sizeof</c> at the call site, which an override at a runtime reader cannot reach,
    /// while the reflected <c>Unsafe.SizeOf</c>, the box payload, the array element stride
    /// and the <c>Unsafe.Add</c>/<c>ByteOffset</c> arithmetic read <c>instanceSize</c>. One
    /// spelling would then answer 8 where the other answered 16, and a caller sizing a
    /// buffer from it would step 16-byte elements through 8-byte slots. <c>Marshal.SizeOf</c>
    /// is deliberately outside the agreement: real .NET REFUSES it for these AutoLayout
    /// types, so dn2cpp refuses it too and the question never arises on that spelling.</para>
    /// <para>Asserted by <c>ReflectIntrinsicSizeOfSubset</c>: the per-type
    /// "static == reflected == stride" agreement, and the sizes themselves live-diffed
    /// against real .NET.</para></summary>
    private static readonly Dictionary<string, (int Size, int Align)> s_intrinsicStructExtents = new()
    {
        ["Dn2CppTimeSpan"] = (8, 8),          // int64 ticks
        ["Dn2CppDateTime"] = (8, 8),          // int64 _dateData (ticks:62 | kind:2)
        ["Dn2CppDateTimeOffset"] = (16, 8),   // int64 ticks + int32 offsetMinutes
        ["Dn2CppDateOnly"] = (4, 4),          // int32 dayNumber
        ["Dn2CppTimeOnly"] = (8, 8),          // int64 ticks
        ["Dn2CppDecimal"] = (16, 8),          // int32 flags + uint32 hi32 + uint64 lo64
    };

    /// <summary>The byte size and alignment a field of type <paramref name="t"/>
    /// occupies in an emitted layout — derived from the C++ member type
    /// (<see cref="CppTypes.FieldOf"/> — every field at its real storage
    /// width): any pointer is <paramref name="ptr"/> wide and so aligned, scalars their
    /// width, an intrinsic-modeled value type its fixed runtime-struct extent
    /// (<see cref="s_intrinsicStructExtents"/>), a transpiled by-value struct its
    /// computed extent. Null when unknown (an unlisted intrinsic or opaque struct, an
    /// unmapped external type). An extent leaning on the pointer width is not flagged:
    /// the caller reads it at both widths and hands the pair to
    /// <see cref="PointerWidth.Model"/>, which is what makes the emitted text
    /// target-independent.</summary>
    private (int Size, int Align)? TryFieldExtent(TypeDesc t, int ptr, bool taskCache = false)
    {
        string ct;
        try
        {
            ct = CppTypes.StorageOf(t);
        }
        catch (NotSupportedException e) when (!Compilation.IsMustEscape(e))
        {
            return null;
        }
        if (ct.EndsWith('*'))
            return (ptr, ptr);
        switch (ct)
        {
            case "int8_t" or "uint8_t": return (1, 1);
            case "int16_t" or "uint16_t" or "char16_t": return (2, 2);
            case "int32_t" or "uint32_t" or "float": return (4, 4);
            case "int64_t" or "uint64_t" or "double": return (8, 8);
            case "intptr_t" or "uintptr_t": return (ptr, ptr);
        }
        // An intrinsic value type (DateTime, Decimal, …) lowers to a hand-written runtime
        // struct rather than a transpiled body, so its extent is that C++ struct's, not a
        // field-row sum. Keyed on the resolved C++ type so a loaded Class and an External
        // TypeRef of the same type answer identically.
        if (s_intrinsicStructExtents.TryGetValue(ct, out var ise))
            return ise;
        // These runtime representations are sized only for the cache's gap walk;
        // ordinary explicit-layout support retains its existing field policy.
        if (taskCache)
        {
            switch (ct)
            {
                case "Dn2CppGCHandle" or "Dn2CppDependentHandle": return (ptr, ptr);
                case "Dn2CppYieldAwaiter": return (1, 1);
                case "Dn2CppVector64": return (8, 8);
                case "Dn2CppVector128" or "Dn2CppVectorT": return (16, 16);
                case "Dn2CppVector256": return (32, 16);
                case "Dn2CppVector512": return (64, 16);
            }
        }
        // Opaque structs are NOT excluded here: their extent feeds the opaque-shell pad
        // (EmitOneStruct), which is what makes the shell's sizeof — and the instanceSize
        // stamped from it — truthful. Recursing into an opaque field type cannot
        // desynchronize a layout static_assert: a non-opaque struct never holds an opaque
        // type by value (the emit closure pulls every by-value field type in non-opaquely),
        // and opaque containers emit no assert. MembersReady-guarded so an uncompleted
        // specialization's field rows are never pulled just to size a shell.
        if (t is { Kind: TypeKind.Class, Class: { IsValueType: true, IsEnum: false, IntrinsicCppName: null } fc }
            && fc.MembersReady)
            return TryStructExtent(fc, ptr, taskCache);
        return null;
    }

    // Memoized per-struct extents, keyed on the pointer width the reading assumed (a
    // value type cannot contain itself by value, so the null pre-seed below only guards
    // a malformed cycle, not a real layout).
    private readonly Dictionary<(ClassInfo Cls, int Ptr, bool TaskCache), (int Size, int Align)?> _structExtents = new();

    /// <summary>The C++ <c>sizeof</c>/<c>alignof</c> of an emitted value-type struct,
    /// mirroring <see cref="EmitOneStruct"/>'s body exactly (inline-array repetition,
    /// explicit-layout union, fixed-buffer and declared-size trailing pads, pack
    /// capping), with pointers <paramref name="ptr"/> bytes wide. Null when a member's
    /// extent is unknown.</summary>
    private (int Size, int Align)? TryStructExtent(ClassInfo cls, int ptr, bool taskCache = false)
    {
        if (_structExtents.TryGetValue((cls, ptr, taskCache), out var cached))
            return cached;
        _structExtents[(cls, ptr, taskCache)] = null;
        (int Size, int Align)? r;
        try
        {
            r = ComputeStructExtent(cls, ptr, taskCache);
        }
        catch (NotSupportedException e) when (!Compilation.IsMustEscape(e))
        {
            // The opaque-shell pad recurses into shapes the layout model rejects
            // LOUDLY on the emission path (an explicit-layout GC-reference overlap,
            // a declared Size misaligned for the struct's alignment). For the
            // model, null — "extent unknown" — is the honest answer: the opaque
            // shell stays empty and no static_assert is emitted. Nothing real is
            // muted, because every struct this model describes non-opaquely also
            // runs the throwing calls themselves during its body emission
            // (EmitExplicitLayoutBody / SequentialSizePadding), and those keep
            // failing the transpile.
            r = null;
        }
        _structExtents[(cls, ptr, taskCache)] = r;
        return r;
    }

    /// <summary>The target-independent size and alignment an opaque value shell can
    /// preserve. A missing narrow reading cannot be baked into shared generated text.</summary>
    private (ModeledSize Size, ModeledSize Align)? TryModeledStructLayout(ClassInfo cls)
    {
        if (TryStructExtent(cls, PointerWidth.Bytes64) is not { } wide)
            return null;
        var narrow = TryStructExtent(cls, PointerWidth.Bytes32);
        var size = PointerWidth.Model(wide.Size, narrow?.Size);
        var align = PointerWidth.Model(wide.Align, narrow?.Align);
        return size.Guarded || align.Guarded ? null : (size, align);
    }

    private (int Size, int Align)? ComputeStructExtent(ClassInfo cls, int ptr, bool taskCache = false)
    {
        var fields = cls.Fields.Where(f => !f.IsStatic).ToList();
        if (cls.InlineArrayLength > 0 && fields.Count == 1)
        {
            // realWidth: the buffer is emitted at storage width (see the struct
            // body emission), so the extent must use the same stride.
            if (TryFieldExtent(fields[0].Type, ptr, taskCache) is not { } el)
                return null;
            return (el.Size * cls.InlineLengthAt(ptr), el.Align);
        }
        if (cls.IsExplicitLayout)
        {
            var (size, align) = ExplicitLayoutExtent(cls, fields, ptr, taskCache);
            // The pack cap applies to the arms, already folded into the extent; the
            // union's own alignment is the max arm alignment.
            return (size, align);
        }
        if (TrySequentialFieldsEnd(cls, fields, ptr, taskCache) is not { } e)
            return null;
        int end = e.End + SequentialSizePadding(cls, fields, ptr, taskCache);
        return (Math.Max(RoundUp(end, e.Align), 1), e.Align);
    }

    private static int RoundUp(int value, int align) => (value + align - 1) / align * align;

    /// <summary>Trailing padding (in bytes) needed to grow a fixed-buffer struct
    /// (<c>&lt;buf&gt;e__FixedBuffer</c>, one primitive field + an explicit metadata
    /// layout size of N*sizeof(field)) to its declared size. Returns 0 for an ordinary
    /// struct (no explicit size, or a size that already equals the field width).</summary>
    private static int FixedBufferPadding(ClassInfo cls, List<FieldInfo> instanceFields)
    {
        if (!cls.IsValueType || instanceFields.Count != 1)
            return 0;
        if (instanceFields[0].Type is not { Kind: TypeKind.Primitive, Primitive: var p })
            return 0;
        int width = PrimitiveByteWidth(p);
        if (width <= 0)
            return 0;
        int size = cls.Module.Reader.GetTypeDefinition(cls.Handle).GetLayout().Size;
        return size > width && size % width == 0 ? size - width : 0;
    }

    private static int PrimitiveByteWidth(PrimitiveTypeCode p) => p switch
    {
        PrimitiveTypeCode.Boolean or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte => 1,
        PrimitiveTypeCode.Char or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16 => 2,
        PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.Single => 4,
        PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 or PrimitiveTypeCode.Double => 8,
        _ => 0,
    };

    private void EmitStaticFields(CppOutput o)
    {
        var statics = EmittedClasses
            .Where(c => !IsOpaque(c) && !SkipsCanonicalMetadata(c))
            .SelectMany(c => c.Fields.Where(f => f.IsStatic && !f.IsLiteral))
            .Concat(_c.IntrinsicManagedStaticFields).Distinct().ToList();
        if (statics.Count == 0)
            return;
        o.Header.AppendLine("// ---- static fields ----");
        o.Data.AppendLine("// ---- static fields ----");
        var gcThreadStatics = new List<FieldInfo>();
        foreach (var f in statics)
        {
            // A [ThreadStatic] whose type is (or contains) a GC reference cannot use
            // raw thread_local storage — TLV blocks are not scanned by the collector
            // on every platform (Darwin's are malloc-backed), so the field would not
            // be a GC root. Those fields live in the per-thread GC-visible block
            // emitted below; every access goes through FieldInfo.CppStaticAccess.
            if (f.IsGcRootedThreadStatic)
            {
                gcThreadStatics.Add(f);
                continue;
            }
            // At the field's real storage width, like every other field (CppTypes
            // .FieldOf): a `static ushort` is a uint16_t slot, not an int32_t one, so
            // the `ref ushort` an ldsflda hands out addresses the whole storage.
            string t = CppTypes.FieldOf(f);
            // [ThreadStatic] -> thread_local: each thread gets its own zero-initialized
            // copy. The field initializer runs inside the .cctor, which runs once, on the
            // thread that first touches the type, so only that thread's copy is
            // initialized and every other thread sees default(T) — exactly .NET's
            // [ThreadStatic] semantics.
            // External linkage (declare in the header, define once here) so a body in any
            // translation unit can read/write it. [[maybe_unused]]: a static of an emitted
            // class may be untouched by reachable code (e.g. RuntimeType's cached
            // singletons pulled in by typeof machinery) — expected for generated code.
            string storage = f.IsThreadStatic ? "DN2CPP_CONSTINIT thread_local " : "";
            // A non-thread-static field whose type is (or contains) a GC reference is a
            // data-segment root the collector cannot see on wasm (bdwgc's EMSCRIPTEN arm
            // registers an empty static-data range) — DN2CPP_GC_STATIC_ROOT corrals it
            // into the dn2cpp_roots section the runtime registers at init. Empty off-wasm.
            // GC-ref [ThreadStatic] fields never reach here (routed to the per-thread
            // GC-visible block above); non-GC statics stay unmarked so they waste no
            // scanned bytes.
            string root = !f.IsThreadStatic && f.Type.ContainsGcReferences() ? "DN2CPP_GC_STATIC_ROOT " : "";
            o.Header.AppendLine($"{storage}extern {t} {f.CppStaticName};");
            o.BeginDataBlock().AppendLine($"{root}[[maybe_unused]] {storage}{t} {f.CppStaticName} = {CppTypes.ZeroInit(t)};");
        }
        if (gcThreadStatics.Count > 0)
        {
            // GC-reference-carrying [ThreadStatic] fields: one slot each inside a
            // per-thread block the runtime allocates GC-visibly (uncollectable =>
            // scanned as a root, zero-filled => a fresh thread sees default(T),
            // released when a runtime-spawned thread exits). The accessor is a plain
            // call each time: the runtime owns the thread_local block pointer, so
            // thread exit can free and clear it without a stale cache anywhere.
            o.Header.AppendLine("struct Dn2CppThreadStatics");
            o.Header.AppendLine("{");
            foreach (var f in gcThreadStatics)
                o.Header.AppendLine($"    {CppTypes.FieldOf(f)} {f.CppStaticName};");
            o.Header.AppendLine("};");
            o.Header.AppendLine("inline Dn2CppThreadStatics* dn2cpp_threadstatics()");
            o.Header.AppendLine("{");
            o.Header.AppendLine("    return (Dn2CppThreadStatics*)dn2cpp_threadstatic_block((int32_t)sizeof(Dn2CppThreadStatics));");
            o.Header.AppendLine("}");
        }
        o.Header.AppendLine();
        o.Data.AppendLine();
    }

    /// <summary>True when a rendered C++ type is declared in this image: any
    /// runtime-provided type, or a <c>t_*</c> struct whose class was actually
    /// emitted. A vtable/interface/delegate slot signature can reference a
    /// class tree-shaking dropped — e.g. a Godot engine shim virtual
    /// (<c>_Input(InputEvent)</c>) whose body is skipped in a GDExtension
    /// build, leaving the parameter class unreferenced — and a bridge over
    /// such a slot would name an undeclared struct. The slot is outside the
    /// bridged surface exactly like an unrenderable shape: the patch
    /// converter's fence rejects overrides of it at bake time.</summary>
    private static bool StructDeclared(string cppType, IReadOnlySet<string> declaredStructs)
    {
        if (!cppType.StartsWith("t_", StringComparison.Ordinal))
            return true;
        // Strip the pointer suffix (t_Foo* / t_Foo** -> t_Foo). Stars are always
        // trailing in a cpp type name, so cutting at the first '*' equals
        // TrimEnd('*') and keeps this emitter inside the self-host subset.
        int star = cppType.IndexOf('*');
        string bare = star >= 0 ? cppType.Substring(0, star) : cppType;
        return declaredStructs.Contains(bare);
    }

    // Dn2CppInterpSlot sign-extends i32 and native ints in i, widens f32 in f and carries all pointers in ref.
    private static string? InterpSlotMember(string cppType) => cppType switch
    {
        "int32_t" or "int64_t" => "i",
        "float" or "double" => "f",
        _ when InterpSignedType(cppType) is not null => "i",
        _ => cppType.EndsWith("*", StringComparison.Ordinal) ? "ref" : null,
    };

    // The signed type whose extension puts an unsigned or native integer in its slot form.
    // Only in-memory conversion implements signatures over these.
    private static string? InterpSignedType(string cppType) => cppType switch
    {
        "uint32_t" => "int32_t",
        "uint64_t" => "int64_t",
        "intptr_t" or "uintptr_t" => "intptr_t",
        _ => null,
    };

    private static bool IsValueArgument(TypeDesc type) =>
        type.Class is { IsValueType: true } value && Compilation.WellKnownPrimitive(value.FullName) is null;

    // A patch names a public top-level type, or a type of the application that is not
    // private to another one.
    private static bool IsNameable(ClassInfo cls)
    {
        var visibility = cls.Module.Reader.GetTypeDefinition(cls.Handle).Attributes & System.Reflection.TypeAttributes.VisibilityMask;
        string assembly = cls.Module.AssemblyName;
        bool library = assembly.StartsWith("System.", StringComparison.Ordinal)
            || assembly.StartsWith("Microsoft.", StringComparison.Ordinal)
            || assembly.StartsWith("Dn2Cpp", StringComparison.Ordinal);
        return visibility == System.Reflection.TypeAttributes.Public
            || !library && visibility is System.Reflection.TypeAttributes.NotPublic
                or System.Reflection.TypeAttributes.NestedPublic or System.Reflection.TypeAttributes.NestedAssembly;
    }

    private static bool IsNameableArgument(TypeDesc type) =>
        type.Element is { } element ? IsNameableArgument(element)
            : type.Class is not { } cls || IsNameable(cls) && cls.Context.TypeArgs.All(IsNameableArgument);

    // Under --runtime-il a struct crosses the boundary in a box of its type-info, which the
    // interpreter's slot holds, even one the image spells as a pointer (RuntimeTypeHandle).
    private bool TryGetInterpBox(TypeDesc type, string cppType, out string? box)
    {
        box = null;
        var cls = type.Kind == TypeKind.Class ? type.Class
            : type.Kind == TypeKind.External ? _c.ResolveExternalClass(type) : null;
        if (!_c.RuntimeIL || cls is not { IsValueType: true, IsEnum: false }
            || Compilation.WellKnownPrimitive(cls.FullName) is not null)
            return InterpSlotMember(cppType) is not null;
        string info = FieldTypeInfoExpr(type, new HashSet<ClassInfo>());
        if (info == UnresolvedReflectionType)
            return false;
        box = info;
        return true;
    }

    /// <summary>The C++ spellings of a signature the interpreter boundary marshals;
    /// <paramref name="boxes"/> holds the box type-info of each struct position,
    /// the return first.</summary>
    private bool TryGetInterpBridgeSignature(MethodInfo method, IReadOnlySet<string> declaredStructs,
        out string retC, out string[] paramCs, out string?[] boxes)
    {
        // BuildVtables skips interfaces, so this can be the first decode.
        // Keep decode failures outside the catch for unsupported C++ types.
        var sig = method.EnsureSignature().Signature;
        retC = "void";
        paramCs = new string[sig.ParameterTypes.Length];
        boxes = new string?[paramCs.Length + 1];
        try
        {
            if (!sig.ReturnType.IsVoid)
                retC = CppTypes.Of(sig.ReturnType);
            for (int i = 0; i < paramCs.Length; i++)
                paramCs[i] = CppTypes.Of(sig.ParameterTypes[i]);
        }
        catch (NotSupportedException e) when (!Compilation.IsMustEscape(e))
        {
            return false;
        }

        var positions = boxes;
        bool CanMarshal(string cppType, TypeDesc type, int position)
        {
            return TryGetInterpBox(type, cppType, out positions[position])
                && StructDeclared(cppType, declaredStructs)
                && (InterpSignedType(cppType) is null || _c.RuntimeConverter is not null);
        }

        if (retC != "void" && !CanMarshal(retC, sig.ReturnType, 0))
            return false;
        for (int i = 0; i < paramCs.Length; i++)
            if (!CanMarshal(paramCs[i], sig.ParameterTypes[i], i + 1))
                return false;
        return true;
    }

    // A struct value is an lvalue, which the box copies.
    private static void EmitInterpSlotStore(StringBuilder sb, string slot, string cppType, string value, string? box)
    {
        if (box is not null)
        {
            sb.AppendLine($"    {slot}.ref = (void*)dn2cpp_box({box}, &{value}, sizeof({value}));");
            return;
        }
        string member = InterpSlotMember(cppType)!;
        if (InterpSignedType(cppType) is { } signed)
            value = $"({signed}){value}";
        sb.AppendLine(member == "ref"
            ? $"    {slot}.ref = (void*){value};"
            : $"    {slot}.{member} = {value};");
    }

    private static string ReadInterpSlot(string cppType, string slot, string? box) => box is not null
        ? $"*({cppType}*)((char*){slot}.ref + sizeof(Dn2CppObject))"
        : $"({cppType}){slot}.{InterpSlotMember(cppType)}";

    private static void EmitInterpCall(StringBuilder sb, string retC, string[] paramCs, string?[] boxes,
        int firstArg, string call, string[]? values = null)
    {
        for (int i = 0; i < paramCs.Length; i++)
        {
            int index = firstArg + i;
            EmitInterpSlotStore(sb, $"s[{index}]", paramCs[i], values?[i] ?? $"a{index}", boxes[i + 1]);
        }
        if (retC == "void")
            sb.AppendLine($"    {call};");
        else
            sb.AppendLine($"    return {ReadInterpSlot(retC, call, boxes[0])};");
    }

    // What a trampoline stores for each argument: slots hold managed objects, so a
    // headerless culture or format crosses in its wrapper. One it returns stays wrapped:
    // every caller of a slot unwraps.
    private static string[] N2MArguments(MethodInfo method, string[] paramCs)
    {
        var values = new string[paramCs.Length];
        for (int i = 0; i < values.Length; i++)
            values[i] = MethodCompiler.IsNfiCppType(paramCs[i])
                ? MethodCompiler.NfiWrapExpr($"a{i + 1}", method.Signature.ParameterTypes[i]) : $"a{i + 1}";
        return values;
    }

    private static void EmitN2MTrampoline(StringBuilder sb, string fn, string retC, string[] paramCs,
        string?[] boxes, string[] values, string call)
    {
        var ps = new List<string> { "Dn2CppObject* a0" };
        for (int i = 0; i < paramCs.Length; i++)
            ps.Add($"{paramCs[i]} a{i + 1}");
        sb.AppendLine($"static {retC} {fn}({string.Join(", ", ps)})");
        sb.AppendLine("{");
        sb.AppendLine($"    Dn2CppInterpSlot s[{paramCs.Length + 1}];");
        sb.AppendLine("    s[0].ref = a0;");
        EmitInterpCall(sb, retC, paramCs, boxes, firstArg: 1, call, values);
        sb.AppendLine("}");
    }

    /// <summary>Hot-update base build: pre-emits the N2M vtable trampolines —
    /// one native function per distinct (vtable slot, signature shape) pair
    /// over the emitted classes' vtables — plus the registration table the
    /// patch loader scans when it rewrites a patch type's copied vtable
    /// (docs/BPI-FORMAT.md "N2M trampolines"). An AOT callvirt site loads the
    /// slot's raw function pointer and calls it with the slot's C++ ABI, so
    /// each bridge is emitted with exactly that ABI (the receiver as a base
    /// object pointer — the call site casts the pointer anyway), marshals the
    /// arguments into interpreter slots, and forwards to dn2cpp_interp_vcall
    /// with its baked slot number; the slot bake is safe because every slot's
    /// signature is a V line of the hashed ABI contract (slot freeze). Slots
    /// whose shape falls outside the bridged surface get
    /// no bridge — the patch converter's method fence rejects overrides of
    /// those shapes at bake time, and a mismatched BPI fails loudly at load.
    /// Unsigned and native ints and by-value structs are bridged for in-memory
    /// conversion only.</summary>
    private void EmitN2MTrampolines(StringBuilder sb, IReadOnlyList<ClassInfo> vtableClasses,
        IReadOnlySet<string> declaredStructs)
    {
        var bodies = new StringBuilder();
        var bridges = new List<(string Key, int Slot, MethodInfo Owner, string Types)>();
        var seenRows = new HashSet<string>(StringComparer.Ordinal);
        var seenOwners = new HashSet<(int, MethodInfo)>();
        var abis = new Dictionary<string, string>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cls in vtableClasses)
        {
            for (int slot = 0; slot < cls.SlotOwners.Count; slot++)
            {
                var owner = cls.SlotOwners[slot];
                string sigKey = owner.SigKey;
                string shape = sigKey.Substring(sigKey.IndexOf('('));
                string rowKey = $"{slot}, \"{shape.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
                if (_c.RuntimeIL ? !seenOwners.Add((slot, owner)) : !seenRows.Add(rowKey))
                    continue;
                if (!TryGetInterpBridgeSignature(owner, declaredStructs, out var retC, out var paramCs, out var boxes))
                    continue;
                string types = "";
                if (_c.RuntimeIL)
                {
                    // A shape spells a nested type by its simple name, which a class, a struct
                    // and an enum can share.
                    types = string.Join(", ", owner.Signature.ParameterTypes.Prepend(owner.Signature.ReturnType).Select(t =>
                        t.Kind is TypeKind.Class or TypeKind.External ? FieldTypeInfoExpr(t, _c.ReferencedTypes) : "nullptr"));
                    if (!seenRows.Add(rowKey + "|" + types))
                        continue;
                    string abi = string.Join(",", paramCs.Prepend(retC).Select((cpp, i) =>
                        boxes[i] ?? (cpp.EndsWith("*", StringComparison.Ordinal) ? "*" : cpp)));
                    if (!abis.TryAdd(rowKey, abi) && abis[rowKey] != abi)
                        ambiguous.Add(rowKey);
                }
                bridges.Add((rowKey, slot, owner, types));
            }
        }

        var rows = new List<string>();
        var written = new HashSet<string>(StringComparer.Ordinal);
        var fnBySig = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, slot, owner, types) in bridges)
        {
            string typeRow = "";
            if (ambiguous.Contains(key))
            {
                typeRow = $", dn2cpp_n2m_types_{rows.Count}";
                bodies.AppendLine($"static const Dn2CppTypeInfo* const dn2cpp_n2m_types_{rows.Count}[] = {{ {types} }};");
            }
            else if (!written.Add(key))
                continue;
            TryGetInterpBridgeSignature(owner, declaredStructs, out var retC, out var paramCs, out var boxes);
            string[] values = N2MArguments(owner, paramCs);
            string fnKey = slot + "|" + retC + "|" + string.Join(",", paramCs) + "|" + string.Join(",", boxes)
                + "|" + string.Join(",", values);
            if (!fnBySig.TryGetValue(fnKey, out var fn))
            {
                fn = $"dn2cpp_n2m_{fnBySig.Count}";
                fnBySig[fnKey] = fn;
                string call = $"dn2cpp_interp_vcall({slot}, s, {paramCs.Length + 1})";
                EmitN2MTrampoline(bodies, fn, retC, paramCs, boxes, values, call);
            }
            rows.Add($"{{ {key}, (const void*)&{fn}{typeRow} }}");
        }

        sb.AppendLine("// ---- hot-update N2M vtable trampolines (docs/BPI-FORMAT.md) ----");
        sb.Append(bodies);
        int count = rows.Count;
        if (rows.Count == 0)
            rows.Add("{ -1, nullptr, nullptr }"); // an empty array is ill-formed C++
        sb.AppendLine($"extern \"C\" const Dn2CppN2MTrampoline dn2cpp_n2m_trampolines[] = {{ {string.Join(", ", rows)} }};");
        sb.AppendLine($"extern \"C\" const int32_t dn2cpp_n2m_trampoline_count = {count};");
        sb.AppendLine();
    }

    /// <summary>Hot-update base build: pre-emits the N2M interface trampolines —
    /// one native function per (emitted interface, method slot) pair with a
    /// bridgeable signature — plus the registration table the patch loader scans
    /// when it builds a patch type's interface-dispatch map. Mirrors the vtable
    /// trampolines (docs/BPI-FORMAT.md "N2M trampolines"), but an interface
    /// method's identity is (interface, slot) rather than a bare vtable slot, so
    /// both are baked into the body's dn2cpp_interp_itfcall call and matched in
    /// the registration table (the interface pointer disambiguates two
    /// interfaces sharing a slot number). A slot whose signature falls outside
    /// the bridged marshalling shapes gets no bridge — a patch type that
    /// implements such a method with an interpreted body fails the load loudly,
    /// and the converter's method fence rejects the shape at bake time.</summary>
    private void EmitN2MItfTrampolines(StringBuilder sb, IReadOnlyList<ClassInfo> itfClasses,
        IReadOnlySet<string> declaredStructs)
    {
        var bodies = new StringBuilder();
        var rows = new List<string>();
        int fnCount = 0;
        foreach (var itf in itfClasses)
        {
            for (int slot = 0; slot < itf.Methods.Count; slot++)
            {
                var im = itf.Methods[slot];
                if (_c.RuntimeIL && im.IsStatic)
                    continue;
                if (!TryGetInterpBridgeSignature(im, declaredStructs, out var retC, out var paramCs, out var boxes))
                {
                    // The loader counts the slots of an interface map by these rows.
                    rows.Add($"{{ {TypeInfoRef(itf, "hot-update N2M interface trampoline row")}, {slot}, nullptr }}");
                    continue;
                }

                string fn = $"dn2cpp_n2m_itf_{fnCount++}";
                string call = $"dn2cpp_interp_itfcall({TypeInfoRef(itf, "hot-update N2M interface trampoline")}, {slot}, s, {paramCs.Length + 1})";
                EmitN2MTrampoline(bodies, fn, retC, paramCs, boxes, N2MArguments(im, paramCs), call);
                rows.Add($"{{ {TypeInfoRef(itf, "hot-update N2M interface trampoline row")}, {slot}, (const void*)&{fn} }}");
            }
            // Shared code dispatches on the canonical form, which implementers list too.
            if (_c.CanonicalInterfaceOf(itf) is { } shared && HasCanonicalAliasRows(shared))
                rows.Add($"{{ {TypeInfoRef(itf, "hot-update N2M interface trampoline row")}, -1, "
                    + $"(const void*){TypeInfoRef(shared, "canonical form of a hot-update interface")} }}");
        }

        sb.AppendLine("// ---- hot-update N2M interface trampolines (docs/BPI-FORMAT.md) ----");
        sb.Append(bodies);
        int count = rows.Count;
        if (rows.Count == 0)
            rows.Add("{ nullptr, -1, nullptr }"); // an empty array is ill-formed C++
        sb.AppendLine($"extern \"C\" const Dn2CppN2MItfTrampoline dn2cpp_n2m_itf_trampolines[] = {{ {string.Join(", ", rows)} }};");
        sb.AppendLine($"extern \"C\" const int32_t dn2cpp_n2m_itf_trampoline_count = {count};");
        sb.AppendLine();
    }

    /// <summary>Pre-emits the delegate interpreter bridges for a
    /// <c>--hotupdate-base</c> build. For each bridgeable emitted delegate type
    /// (its Invoke return + parameters all inside the interpreter-slot
    /// marshalling surface), two functions plus a registration row in each of
    /// two type-info-keyed tables (a delegate's Invoke signature is neither a
    /// vtable nor an interface slot):
    /// <list type="bullet">
    /// <item><c>dn2cpp_dgthunk_&lt;T&gt;</c> — the <c>f_method</c> a patch method
    /// bound into the delegate carries. Its ABI is the delegate's Invoke C++ ABI
    /// with a leading <c>Dn2CppObject*</c> target (the interpreter closure); it
    /// packs the invoke arguments into interpreter slots and forwards into
    /// <c>dn2cpp_interp_dgcall</c>. Registered in
    /// <c>dn2cpp_n2m_delegate_thunks</c>.</item>
    /// <item><c>dn2cpp_dgbridge_&lt;T&gt;</c> — the reverse: an interpreted
    /// <c>Invoke</c> hands the delegate + its argument slots here; the bridge
    /// unpacks the slots into the Invoke C++ ABI and calls the delegate's own
    /// emitted multicast invoker <c>dginvoke_&lt;T&gt;</c> (so a delegate wrapping
    /// either an interpreted or an AOT method invokes correctly). Registered in
    /// <c>dn2cpp_dg_invoke_bridges</c>.</item>
    /// </list>
    /// Gated on <c>--hotupdate-base</c>, so normal builds stay byte-identical.
    /// The bridged surface is the same as the N2M trampolines': signed 32/64-bit
    /// ints, float/double, and any pointer (mirroring the <c>Dn2CppInterpSlot</c>
    /// members). A delegate whose Invoke falls outside it is skipped, and a patch
    /// that constructs or invokes it fails loudly at load.</summary>
    private void EmitDelegateInterpBridges(StringBuilder sb, IReadOnlyList<ClassInfo> delegateClasses,
        IReadOnlySet<string> declaredStructs)
    {
        var bodies = new StringBuilder();
        var thunkRows = new List<string>();
        var bridgeRows = new List<string>();
        foreach (var cls in delegateClasses)
        {
            var invoke = cls.Methods.FirstOrDefault(m => m.Name == "Invoke");
            if (invoke is null
                || !TryGetInterpBridgeSignature(invoke, declaredStructs, out var retC, out var paramCs, out var boxes))
                continue;
            int n = paramCs.Length;

            // The thunk receives the closure separately, so the first Invoke argument uses slot zero.
            string thunk = $"dn2cpp_dgthunk_{cls.CppName}";
            var tps = new List<string> { "Dn2CppObject* __closure" };
            for (int i = 0; i < n; i++)
                tps.Add($"{MethodCompiler.NfiErasedAbi(paramCs[i])} a{i}");
            string fnRet = MethodCompiler.NfiErasedAbi(retC);
            bodies.AppendLine($"static {fnRet} {thunk}({string.Join(", ", tps)})");
            bodies.AppendLine("{");
            if (n > 0)
                bodies.AppendLine($"    Dn2CppInterpSlot s[{n}];");
            string sArg = n > 0 ? "s" : "nullptr";
            string tcall = $"dn2cpp_interp_dgcall(__closure, {sArg}, {n})";
            EmitInterpCall(bodies, fnRet, paramCs, boxes, firstArg: 0, tcall);
            bodies.AppendLine("}");

            // The reverse invoke bridge: unpacks the argument slots into the
            // Invoke C++ ABI and dispatches through the delegate's own multicast
            // invoker, then packs the result back into a slot.
            string bridge = $"dn2cpp_dgbridge_{cls.CppName}";
            bodies.AppendLine($"static Dn2CppInterpSlot {bridge}(Dn2CppObject* __dg, const Dn2CppInterpSlot* __a, int32_t __n)");
            bodies.AppendLine("{");
            bodies.AppendLine("    (void)__a; (void)__n;");
            var callArgs = new List<string> { $"({cls.CppStructName}*)__dg" };
            for (int i = 0; i < n; i++)
            {
                // Interpreter slots contain managed references; dginvoke takes
                // typed arguments, then calls f_method through its erased ABI.
                callArgs.Add(MethodCompiler.IsNfiCppType(paramCs[i])
                    ? MethodCompiler.NfiUnwrapExpr($"__a[{i}].ref", paramCs[i])
                    : ReadInterpSlot(paramCs[i], $"__a[{i}]", boxes[i + 1]));
            }
            string invokeCall = $"dginvoke_{cls.CppName}({string.Join(", ", callArgs)})";
            if (MethodCompiler.IsNfiCppType(retC))
                invokeCall = MethodCompiler.NfiWrapExpr(invokeCall, invoke.Signature.ReturnType);
            if (retC == "void")
            {
                bodies.AppendLine($"    {invokeCall};");
                bodies.AppendLine("    return Dn2CppInterpSlot{};");
            }
            else
            {
                bodies.AppendLine("    Dn2CppInterpSlot __r{};");
                if (boxes[0] is not null)
                {
                    bodies.AppendLine($"    auto __v = {invokeCall};");
                    invokeCall = "__v";
                }
                EmitInterpSlotStore(bodies, "__r", retC, invokeCall, boxes[0]);
                bodies.AppendLine("    return __r;");
            }
            bodies.AppendLine("}");

            thunkRows.Add($"{{ {TypeInfoRef(cls, "hot-update delegate interpreter thunk row")}, (const void*)&{thunk} }}");
            bridgeRows.Add($"{{ {TypeInfoRef(cls, "hot-update delegate interpreter bridge row")}, (const void*)&{bridge} }}");
        }

        sb.AppendLine("// ---- hot-update delegate interpreter bridges (docs/BPI-FORMAT.md) ----");
        sb.Append(bodies);
        int thunkCount = thunkRows.Count;
        int bridgeCount = bridgeRows.Count;
        if (thunkRows.Count == 0)
            thunkRows.Add("{ nullptr, nullptr }"); // an empty array is ill-formed C++
        if (bridgeRows.Count == 0)
            bridgeRows.Add("{ nullptr, nullptr }");
        sb.AppendLine($"extern \"C\" const Dn2CppN2MDelegate dn2cpp_n2m_delegate_thunks[] = {{ {string.Join(", ", thunkRows)} }};");
        sb.AppendLine($"extern \"C\" const int32_t dn2cpp_n2m_delegate_thunk_count = {thunkCount};");
        sb.AppendLine($"extern \"C\" const Dn2CppN2MDelegate dn2cpp_dg_invoke_bridges[] = {{ {string.Join(", ", bridgeRows)} }};");
        sb.AppendLine($"extern \"C\" const int32_t dn2cpp_dg_invoke_bridge_count = {bridgeCount};");
        sb.AppendLine();
    }

    private void EmitBlobs(CppOutput o)
    {
        if (_literals.Blobs.Count == 0)
            return;
        // Array-init blobs are referenced by method bodies in any TU (array initializers),
        // so they get external linkage: a header `extern const` declaration makes the
        // definition external (a namespace-scope const is internal-linkage by default).
        // CreateSpan reads the bytes in place as a primitive element, and identical bytes
        // share one array across element types, so every blob takes the widest primitive
        // alignment.
        o.Header.AppendLine("// ---- static array-init blobs (RVA field data) ----");
        o.Data.AppendLine("// ---- static array-init blobs (RVA field data) ----");
        for (int i = 0; i < _literals.Blobs.Count; i++)
        {
            o.Header.AppendLine($"alignas(8) extern const uint8_t blob_{i}[];");
            var sb = o.BeginDataBlock();
            sb.Append($"alignas(8) const uint8_t blob_{i}[] = {{ ");
            var bytes = _literals.Blobs[i];
            for (int j = 0; j < bytes.Length; j++)
            {
                if (j != 0) sb.Append(", ");
                sb.Append("0x").Append(bytes[j].ToString("x2"));
            }
            sb.AppendLine(" };");
        }
        o.Header.AppendLine();
        o.Data.AppendLine();
    }

    private void EmitStringLiterals(CppOutput o)
    {
        // Data and initializer stay in one TU. Only the pointer table is public to
        // other TUs in the image, and hidden linkage visibility avoids a GOT entry.
        var sb = o.BeginDataBlock();
        if (o.SplitData)
            o.Data.AppendLine("void dn2cpp_init_strings();");
        var literals = _literals.Literals;
        if (literals.Count != 0)
        {
            string declaration = $"Dn2CppString* {LiteralPool.StringTableSymbol}[{literals.Count}];";
            o.Header.AppendLine("// ---- string literals ----");
            o.Header.AppendLine("#if !defined(_WIN32) && (defined(__GNUC__) || defined(__clang__))");
            o.Header.AppendLine("__attribute__((visibility(\"hidden\")))");
            o.Header.AppendLine("#endif");
            o.Header.AppendLine("extern " + declaration);
            o.Header.AppendLine();

            // Numeric code units also represent lone surrogates, embedded NULs and
            // literals exceeding MSVC's string-token limit. Each literal keeps its
            // own terminator for the consumers of the pinnable UTF-16 view.
            sb.AppendLine("static const char16_t dn2cpp_literal_data[] = {");
            foreach (string literal in literals)
            {
                for (int i = 0; i < literal.Length; i++)
                {
                    if (i % 16 == 0) sb.Append("    ");
                    sb.Append((int)literal[i]).Append(',');
                    if (i % 16 == 15) sb.AppendLine();
                    else sb.Append(' ');
                }
                if (literal.Length % 16 == 0) sb.Append("    ");
                sb.AppendLine("0,");
            }
            sb.AppendLine("};");

            // Typical literals fit in uint16_t. Use a wide length for every entry
            // if even one literal is too long; no sentinel or per-element test.
            string lengthType = literals.Any(static s => s.Length > ushort.MaxValue) ? "int32_t" : "uint16_t";
            sb.AppendLine($"static const {lengthType} dn2cpp_literal_lengths[] = {{");
            for (int i = 0; i < literals.Count; i++)
            {
                if (i % 16 == 0) sb.Append("    ");
                sb.Append(literals[i].Length).Append(',');
                if (i % 16 == 15 || i + 1 == literals.Count) sb.AppendLine();
                else sb.Append(' ');
            }
            sb.AppendLine("};");
            sb.AppendLine(declaration);
            sb.AppendLine();
        }

        if (!o.SplitData)
            sb.Append("static ");
        sb.AppendLine("void dn2cpp_init_strings()");
        sb.AppendLine("{");
        if (literals.Count != 0)
        {
            sb.AppendLine("    const char16_t* chars = dn2cpp_literal_data;");
            sb.AppendLine($"    for (size_t i = 0; i < {literals.Count}; ++i)");
            sb.AppendLine("    {");
            sb.AppendLine("        const int32_t length = dn2cpp_literal_lengths[i];");
            sb.AppendLine($"        {LiteralPool.StringTableSymbol}[i] = dn2cpp_string_literal(chars, length);");
            sb.AppendLine("        chars += static_cast<size_t>(length) + 1;");
            sb.AppendLine("    }");
        }
        sb.AppendLine("}");
        sb.AppendLine();
    }

    /// <summary>Close every invoker parameter and return declaration, including delegates
    /// referenced only by type identity or a shipped variance-view invocation.</summary>
    private bool DeclareDelegateInvokerTypes()
    {
        var emitted = EmittedClasses.ToList();
        var declared = emitted.Select(c => c.CppStructName).ToHashSet(StringComparer.Ordinal);
        bool grew = false;
        void Declare(ClassInfo c, bool opaque)
        {
            if (!EmitAdd(c))
                return;
            if (opaque)
                _opaque.Add(c);
            declared.Add(c.CppStructName);
            grew = true;
        }
        // The referenced-type pass's shape: a delegate stays non-opaque for its Invoke row,
        // a struct name may redirect to a canonical owner, and the bases back isinst.
        void DeclareStruct(ClassInfo c)
        {
            _c.EnsureCompleted(c);
            Declare(c, opaque: !c.IsDelegate);
            if (ClassInfo.ShareStructLayout && c.SharedOwner is { } owner)
                Declare(owner, opaque: true);
            for (var bc = c.BaseClass; bc is { IntrinsicCppName: null, IsEnum: false }; bc = bc.BaseClass)
                Declare(bc, opaque: true);
        }
        foreach (var d in _delegateInvokerClasses)
        {
            _c.EnsureCompleted(d);
            if (!StructDeclared(d.CppStructName, declared))
                DeclareStruct(d);
            if (d.Methods.FirstOrDefault(m => m.Name == "Invoke") is not { } inv)
                continue;
            foreach (var t0 in inv.Signature.ParameterTypes.Append(inv.Signature.ReturnType))
            {
                // A `ref T` renders as T's own struct pointer.
                var t = t0;
                while (t is { Kind: TypeKind.ByRef, Element: { } el })
                    t = el;
                if (t is { Kind: TypeKind.Class, Class: { } tc } && !StructDeclared(CppTypes.Of(t), declared))
                    DeclareStruct(tc);
            }
        }
        return grew;
    }


    /// <summary>Closes the field types of a class the STRUCT ORDERING reaches and
    /// nothing else does. TopoOrder visits a SharedOwner unconditionally, so a canonical
    /// owner pulled in through an opaque referenced-only type's base chain lands in
    /// neither <see cref="_emit"/> nor <see cref="_opaque"/> — and EmitStructs still
    /// writes its FULL layout, spelling every field type by name while the only field
    /// closure (ComputeEmitted's walk) never saw it. Those names must be declared.
    ///
    /// <para>The owner itself stays non-opaque: a grouped alias's type-info stamps
    /// <c>sizeof(t_owner)</c> as its instance size, so shelling the owner instead would
    /// silently shrink every member of its group.</para></summary>
    private void CloseTopoOnlyLayouts()
    {
        // An opaque shell for a by-value field type IS the owner's layout, so a shell of
        // unknown extent would silently shrink the owner rather than only itself.
        bool Stub(ClassInfo owner, FieldInfo f, ClassInfo t, bool directByValue)
        {
            bool added = EmitAdd(t);
            if (directByValue && (added || _opaque.Contains(t))
                && TryModeledStructLayout(t) is null)
                throw new NotSupportedException(
                    $"{owner.FullName}.{f.Name}: by-value field type {t.FullName} is reached "
                    + "only by the struct ordering, and its size or alignment cannot be "
                    + "modeled at both pointer widths, so no opaque stub can preserve its layout");
            if (!added)
                return false;
            _opaque.Add(t);
            return true;
        }

        bool grew = true;
        while (grew)
        {
            grew = false;
            // A stub can float a further SharedOwner into the order, so this iterates
            // to a fixpoint over fresh snapshots.
            foreach (var c in TopoOrder().ToList())
            {
                if (_emit.Contains(c) || _opaque.Contains(c)
                    || c.IsEnum || c.IsDelegate || c.SharedOwner is not null)
                    continue;
                if (!c.ShapeReady)
                    throw new InvalidOperationException(
                        $"emit protocol: topo-only layout owner {c.FullName} has incomplete shape");
                foreach (var f in c.Fields)
                {
                    if (f.IsStatic)
                        continue;
                    var t = f.Type;
                    bool directByValue = t is
                        { Kind: TypeKind.Class, Class: { IsValueType: true } };
                    while (t is { Kind: TypeKind.ByRef or TypeKind.Pointer, Element: { } el })
                        t = el;
                    if (t is not { Kind: TypeKind.Class, Class: { IntrinsicCppName: null, IsEnum: false } ft })
                        continue;
                    grew |= Stub(c, f, ft, directByValue);
                    // Mirrors the referenced-only path: a stub's own struct name may
                    // redirect to a canonical owner, and its bases back isinst.
                    if (ft.SharedOwner is { } owner && EmitAdd(owner))
                    {
                        _opaque.Add(owner);
                        grew = true;
                    }
                    for (var bc = ft.BaseClass; bc is { IntrinsicCppName: null, IsEnum: false }; bc = bc.BaseClass)
                        if (EmitAdd(bc))
                        {
                            _opaque.Add(bc);
                            grew = true;
                        }
                }
            }
        }
        if (_c.SharedGenericsEnabled)
            _c.CompletePendingSpecializations();
    }

    private IEnumerable<ClassInfo> TopoOrder()
    {
        var visited = new HashSet<ClassInfo>();
        var result = new List<ClassInfo>();
        void Visit(ClassInfo c)
        {
            // A Task base is the native prefix, never an empty managed shell.
            // Its closed identity is emitted by ReferencedIntrinsicTypeInfos.
            if (c.IntrinsicCppName == "Dn2CppTask*") return;
            if (!visited.Add(c))
                return;
            // Opaque types root at Dn2CppObject, so don't pull their real base
            // (which may be an unemitted/intrinsic-generic type) into the order.
            if (c.BaseClass is not null && !IsOpaque(c))
                Visit(c.BaseClass);
            // A grouped specialization's struct definition is its canonical
            // owner's — order the owner ahead of the alias's dependents.
            if (ClassInfo.ShareStructLayout && c.SharedOwner is not null)
                Visit(c.SharedOwner);
            result.Add(c);
        }
        foreach (var c in EmittedClasses)
            Visit(c);
        return result;
    }

    // True when the string can be emitted verbatim inside a u"..." literal with
    // no escaping: every char printable ASCII (0x20-0x7E) excluding '"' and '\',
    // and short enough to dodge MSVC's ~16 KB single-literal-chunk limit. Both
    // field-name renderings yield the same layout, including the terminator.
    private static bool IsPlainAsciiLiteral(string s)
    {
        if (s.Length >= 4096)
            return false;
        foreach (char c in s)
        {
            if (c < 0x20 || c > 0x7E || c == '"' || c == '\\')
                return false;
        }
        return true;
    }

    // Renders a .NET string's UTF-16 code units as a C++ char16_t array body
    // (comma-separated hex), with a trailing NUL terminator.
    private static string EncodeUtf16(string s)
    {
        var sb = new StringBuilder(s.Length * 8 + 4);
        foreach (char c in s)
            sb.Append("0x").Append(((int)c).ToString("X4")).Append(", ");
        sb.Append('0');
        return sb.ToString();
    }
}

/// <summary>One unsupported-IL / unmapped-intrinsic hit recorded by the
/// self-hosting feasibility harness (<see cref="CppEmitter.MeasureGaps"/>).
/// <paramref name="Phase"/> is <c>reach</c> (reachability scan, in the Compilation
/// ctor), <c>compile</c> (method-body emit), <c>compile-spec</c> / <c>layout</c>
/// (specialization completion / layout closure), or <c>dangling</c> (the
/// dangling-symbol sweep). <paramref name="CppSymbol"/> is the gapped method's
/// own C++ symbol when the row has one — omitted only from the legacy TSV; it feeds the sweep's
/// defined-set union, so a dropped body's callers are not reported as dangling.
/// Decode-free like the sweep itself (CppName reads neither Signature nor Methods).</summary>
internal readonly record struct MeasureGap(string Phase, string Namespace, string Method, string ExceptionType, string Message, string? CppSymbol = null, string Pass = "emission")
{
    internal static MeasureGap From(string phase, MethodInfo? m, Exception ex)
    {
        if (m is null)
            return new MeasureGap(phase, "<specialization>", "<specialization>", ex.GetType().Name, ex.Message,
                Pass: phase == "reach" ? "reachability" : "emission");
        string full = m.DeclaringClass.FullName;
        int dot = full.LastIndexOf('.');
        string ns = dot > 0 ? full.Substring(0, dot) : "<global>";
        return new MeasureGap(phase, ns, $"{full}.{m.Name}", ex.GetType().Name, ex.Message, m.CppName,
            phase == "reach" ? "reachability" : "emission");
    }

    /// <summary>A dangling-symbol row: some body named <paramref name="callee"/>'s
    /// C++ symbol, and neither a compiled nor a dropped body defines it — the asymmetry
    /// AssertCalledBodiesEmitted fails a real transpile on, reported here as a row because
    /// <c>--measure</c>'s contract is to keep draining. Keyed on the CALLEE (the row names
    /// the cut body, like the assert's diagnostic); the message carries the witness caller.</summary>
    internal static MeasureGap Dangling(MethodInfo callee, MethodInfo caller)
    {
        string full = callee.DeclaringClass.FullName;
        int dot = full.LastIndexOf('.');
        string ns = dot > 0 ? full.Substring(0, dot) : "<global>";
        return new MeasureGap("dangling", ns, $"{full}.{callee.Name}", "DanglingSymbol",
            $"cut => route violation: {caller.DeclaringClass.FullName}.{caller.Name} names "
            + $"{callee.CppName}, defined by no compiled or dropped body — the C++ link "
            + "would fail on the mangled name");
    }
}

/// <summary>Result of <see cref="CppEmitter.MeasureGaps"/>: how many reachable method
/// bodies were attempted / compiled cleanly, the per-method gaps for the rest, and how
/// many named body symbols the dangling-symbol sweep diffed — null when the sweep was
/// skipped because a layout or specialization gap truncated a pass (bodies dropped
/// with no row to union make the diff unsound).</summary>
internal sealed record MeasureResult(int Attempted, int Compiled, List<MeasureGap> Gaps, int? NamedSymbols);

/// <summary>Sink for the multi-file C++ emission. Splits the program across:
/// <see cref="Header"/> (generated.h — managed type layouts plus external-linkage
/// declarations of every symbol method bodies reference across translation units),
/// the primary <see cref="Data"/> TU (generated.cpp — global data and the backend
/// entry point), and zero or more overflow TUs. Method bodies are appended via
/// <see cref="AppendBody"/>, which peels the overflow past a byte budget into body
/// chunks; per-class metadata blocks are appended
/// via <see cref="AppendMetadata"/>, which peels into its own chunk stream — so a large
/// program compiles both its bodies and its reflection metadata as parallel translation
/// units. Self-contained data definitions stream into independent
/// <c>generated_data_{n}.cpp</c> chunks.
///
/// <para>A chunk is WRITTEN AND RELEASED the moment it is sealed — as soon as the next
/// one opens, since nothing ever appends to a chunk again. Nearly all of a large
/// program's text lives in chunks, so holding them to the end would put the whole
/// generated program on the heap at once, in UTF-16, at twice its byte size. At most one
/// chunk of each stream is live, whatever the size of the program.</para>
///
/// <para>Each stream numbers its own chunks so a sealed translation unit can be named
/// and written while the other streams are still open.</para>
///
/// <para>The roll boundaries are a pure function of deterministic text sizes, so the
/// managed and self-hosted transpilers still peel chunks identically — the self-host
/// byte-for-byte fixpoint is unaffected.</para></summary>
internal sealed class CppOutput
{
    // A block that crosses this budget stays whole; the next block opens a fresh
    // TU. A non-positive budget disables splitting (everything stays in Data).
    private readonly int _splitBytes;
    // (fileName, text) -> disk. Injected so CppOutput owns no I/O policy and the
    // emitter stays testable; TranspileDriver supplies the real writer.
    private readonly Action<string, string> _write;

    public StringBuilder Header { get; } = new();
    public StringBuilder Data { get; } = new();

    // The obfuscation map and the writer must use the same destination even
    // when the first body in a chunk pushes it past the budget.
    private sealed class BodyChunk
    {
        internal readonly string File;
        internal readonly StringBuilder Text = new();
        internal int Bytes;

        internal BodyChunk(int index)
        {
            File = GeneratedFiles.Body(index);
            Text.AppendLine(GeneratedFiles.HeaderInclude);
        }
    }

    // The one open chunk of each stream; null until that stream's first block.
    private BodyChunk? _bodyCur;
    private StringBuilder? _metaCur;
    private int _metaBytes;
    private StringBuilder? _dataCur;
    private int _dataHeaderLength;
    private readonly Dictionary<string, StringBuilder> _hotPathBodies = new(StringComparer.Ordinal);

    public CppOutput(int splitBytes, Action<string, string> write)
    {
        _splitBytes = splitBytes;
        _write = write;
    }

    /// <summary>Body-only translation units peeled so far (generated_b1..K.cpp).</summary>
    public int BodyChunks { get; private set; }

    /// <summary>Metadata-only translation units peeled so far (generated_m1..J.cpp).</summary>
    public int MetadataChunks { get; private set; }
    public int DataChunks { get; private set; }
    public bool SplitData => _splitBytes > 0;
    public bool DataWillRoll => SplitData && (_dataCur is null || _dataCur.Length - _dataHeaderLength > _splitBytes);

    // Call once per definition group so its file-local helpers never straddle a boundary.
    public StringBuilder BeginDataBlock()
    {
        if (!SplitData)
            return Data;
        if (DataWillRoll)
        {
            if (_dataCur is not null)
                _write(GeneratedFiles.Data(DataChunks), _dataCur.ToString());
            _dataCur = new StringBuilder();
            _dataCur.AppendLine(GeneratedFiles.HeaderInclude);
            _dataHeaderLength = _dataCur.Length;
            DataChunks++;
        }
        return _dataCur!;
    }

    public int HotPathChunks { get; private set; }

    /// <summary>Append one method body and return its file, opening a fresh TU when the current
    /// chunk has crossed the byte budget — and sealing (writing out and dropping) the one
    /// it replaces.
    /// <para>Bodies never share generated.cpp. They are routed here as they compile,
    /// before the data definitions generated.cpp must place ahead of them even exist —
    /// and they need nothing from it: a body can land in any TU, so it only ever names
    /// symbols the header declares. Only single-TU mode
    /// (<c>DN2CPP_SPLIT_BYTES=0</c>) puts bodies in generated.cpp, and it does not come
    /// through here at all; the emitter replays them into Data itself.</para></summary>
    public string AppendBody(string body)
    {
        if (_bodyCur is null || _bodyCur.Bytes > _splitBytes)
        {
            if (_bodyCur is not null)   // the chunk being replaced is final
                _write(_bodyCur.File, _bodyCur.Text.ToString());
            _bodyCur = new BodyChunk(++BodyChunks);
        }
        _bodyCur.Text.AppendLine(body);
        _bodyCur.Bytes += body.Length + 1;
        return _bodyCur.File;
    }

    // Methods requesting the same per-file flags share a translation unit so the
    // native optimizer can see calls between them. Ordinary bodies still stream.
    public void AppendHotPathBody(string file, string body)
    {
        if (!_hotPathBodies.TryGetValue(file, out var buffer))
        {
            buffer = new StringBuilder();
            buffer.AppendLine(GeneratedFiles.HeaderInclude);
            _hotPathBodies.Add(file, buffer);
            HotPathChunks++;
        }
        buffer.AppendLine(body);
    }

    // Only bytes already appended decide the roll. The destination stays stable
    // while the caller renders the next class, even if that class exceeds the budget.
    private bool MetadataWillRoll => _splitBytes > 0 && (_metaCur is null || _metaBytes > _splitBytes);

    /// <summary>Destination of the next metadata block. Zero denotes the primary TU.</summary>
    public int NextMetadataUnit => MetadataChunks + (MetadataWillRoll ? 1 : 0);

    /// <summary>Append one self-contained metadata block (a class's complete metadata:
    /// vtable, interface/field/member tables, thunks, ti_/ty_ definitions), opening a
    /// fresh metadata-only TU first when the current chunk has already crossed the byte
    /// budget (see <see cref="MetadataWillRoll"/>) and sealing the one it replaces. A
    /// block is never split across chunks. With splitting disabled the block lands in
    /// <see cref="Data"/>, exactly like the pre-split single-TU layout.</summary>
    public void AppendMetadata(string block)
    {
        if (_splitBytes <= 0)
        {
            Data.AppendLine(block);
            return;
        }
        if (MetadataWillRoll)
        {
            if (_metaCur is not null)
                _write(GeneratedFiles.Metadata(MetadataChunks), _metaCur.ToString());
            var next = new StringBuilder();
            next.AppendLine(GeneratedFiles.HeaderInclude);
            _metaCur = next;
            _metaBytes = 0;
            MetadataChunks++;
        }
        _metaCur!.AppendLine(block);
        _metaBytes += block.Length + 1;
    }

    /// <summary>Writes out the still-open chunk of each stream. Called once, at the end
    /// of emission; Header and Data are the driver's to write.</summary>
    public void SealChunks()
    {
        if (_bodyCur is not null)
        {
            _write(_bodyCur.File, _bodyCur.Text.ToString());
            _bodyCur = null;   // idempotent: a second SealChunks writes nothing
        }
        if (_metaCur is not null)
        {
            _write(GeneratedFiles.Metadata(MetadataChunks), _metaCur.ToString());
            _metaCur = null;
        }
        if (_dataCur is not null)
        {
            if (_dataCur.Length != _dataHeaderLength)
                _write(GeneratedFiles.Data(DataChunks), _dataCur.ToString());
            else
                DataChunks--;
            _dataCur = null;
        }
        foreach (var entry in _hotPathBodies)
            _write(entry.Key, entry.Value.ToString());
        _hotPathBodies.Clear();
    }
}

/// <summary>What <see cref="CppEmitter.Emit"/> leaves for the driver to write: the
/// shared <c>generated.h</c> and the primary <c>generated.cpp</c>, both still
/// unmaterialized builders (the driver ToString()s and releases one at a time), plus how
/// many chunks Emit wrote for the driver's output summary.
/// <para><paramref name="BaseAbiJson"/> is the base-abi.json sidecar body of a
/// <c>--hotupdate-base</c> build (null otherwise).</para></summary>
internal sealed record EmittedSources(
    StringBuilder Header, StringBuilder Data, int BodyChunks, int MetadataChunks, int DataChunks,
    int HotPathChunks = 0, string? BaseAbiJson = null);
