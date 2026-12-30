using System.Collections;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

internal sealed partial class Compilation
{
    // ---- reachability: the reach fixpoint's edge producers and body scan ----

    private void Reach(MethodInfo m, bool requireIntrinsicBody = false, bool addressed = false)
    {
        if (m.ConstantMode == ConstantMode.ConstEval)
            throw new MethodOptimizationException(
                $"{m.DeclaringClass.FullName}.{m.Name}: [ConstEval] methods cannot be used at runtime");
        if (CoreIntrinsics.IsManagedTaskEvent(m))
            NoteUnobservedTaskEventStorage(m);
        CoreIntrinsics.ValidateTaskLifecycle(m);
        CoreIntrinsics.ValidateThreadingPrivate(m);
        CoreIntrinsics.ValidateUnsupportedAlignedDefault(m);
        NoteMediumMethod(m);
        if (_reflectedTemplateBodies.Count > 0 && !_reachingReflectedTemplateBody)
            _reflectedTemplateBodies.Remove(m);
        if (NotePreserveReach(m) && _scanned.Remove(m))
            _toScan.Enqueue(m);
        NoteObfuscationMethod(m);
        CoreIntrinsics.ValidateDelegateCallableBody(m);
        CoreIntrinsics.ValidateVectorMathDeclarations(m);
        CoreIntrinsics.ValidateScalarNumericDeclarations(m);
        CoreIntrinsics.ValidateVectorAlignment(m);
        ValidateSimdAlignmentBody(m);
        CoreIntrinsics.ValidateVectorWrapperDeclarations(m);
        if (requireIntrinsicBody)
        {
            CoreIntrinsics.ValidateKnownConstantCallable(m);
            if (m.IsVirtual)
                ReachUsedVirtual(m);
            // Only a runtime interface map gives an abstract facade member a body. A
            // binding dispatches through the slot; an address names the member's own
            // symbol, which then carries the dispatch a call lowers to.
            if (m.IsAbstract && !RuntimeInterfaceLowerings.ContainsKey(m))
            {
                if (addressed)
                    RegisterIntrinsicWrapper(m);
                return;
            }
            if (CoreIntrinsics.HasCallableBody(m, CallableBody.ImportForwarder))
            {
                NotePInvokeFtnTarget(m);
                return;
            }
        }
        // Reflection and explicit roots can reach the getter without a direct call.
        if (m.FeatureGuardValue is not null && TryNoteCutCallable(m))
            return;
        if (CoreIntrinsics.HasCallableBody(m, CallableBody.VectorForwarder)) _intrinsicTypeTranspiled.Add(m);
        var vectorGuard = CoreIntrinsics.CallableBodyOf(m, CoreIntrinsics.VectorGuardBodies);
        if (vectorGuard == CallableBody.VectorAsGuard)
        {
            var guards = ResolveGuardedVectorAsGuards(m);
            _intrinsicTypeTranspiled.Add(m);
            if (AddReachable(m.EnsureSignature()))
            {
                _predTrace.TryAdd(m, _currentScan);
                foreach (var guard in guards) Reach(guard);
            }
            return;
        }
        if (vectorGuard == CallableBody.VectorMagnitudeGuard)
        {
            var guard = ResolveVectorMagnitudeManagedGuard(m);
            _intrinsicTypeTranspiled.Add(m);
            if (AddReachable(m.EnsureSignature()))
            {
                _predTrace.TryAdd(m, _currentScan);
                Reach(guard);
            }
            return;
        }
        if (vectorGuard == CallableBody.VectorEstimateGuard)
        {
            var guard = ResolveGenericVectorEstimateGuard(m);
            _intrinsicTypeTranspiled.Add(m);
            if (AddReachable(m.EnsureSignature()))
            {
                _predTrace.TryAdd(m, _currentScan);
                Reach(guard);
            }
            return;
        }
        // A minted body (a value type's structural equality/hash) has no IL: scanning it
        // would ask the PE for a MethodBody at a row that does not exist. Its call edges
        // are not discovered, they are CONSTRUCTED — ReachSynthesizedValueEquality walks
        // the fields and reaches what the field walk will call — so admitting it to the
        // set is the whole of reaching it.
        if (m.IsSynthetic)
        {
            AddReachable(m);
            return;
        }
        // The C++ body replaces the IL, so nothing the C# body names enters the tree. Every
        // route enters the body, which runs the precise initializer first.
        if (CoreIntrinsics.BrInlineCpp.Matches(m))
        {
            if (AddReachable(m))
            {
                _predTrace.TryAdd(m, _currentScan);
                ValidateInlineCpp(m);
                ReachRootInitializer(m);
            }
            return;
        }
        // A System.Net.Http method whose body dn2cpp replaces: the SocketsHttpHandler transport
        // overrides (Send/SendAsync/Dispose -> the SetupHandlerChain -> connection pool ->
        // socket/DNS/TLS/QUIC subtree) and HttpClientHandler's ClientCertificateOptions
        // accessors (the setter -> CertificateHelper -> X509Store -> keychain -> ASN.1 ->
        // BigInteger; the getter so it answers the value the replaced setter accepted rather
        // than the never-corrected Automatic default), and the system-proxy lookup behind
        // HttpClient.DefaultProxy (MacProxy's two IWebProxy queries -> the CFNetwork
        // P/Invokes; HttpWindowsProxy's ctor plus the same pair -> WinHttp/IpHlpApi/Advapi32
        // and a ThreadPool registered wait — neither of which this build links; the queries
        // answer "no proxy", which is what the transport actually does). Keep the
        // method reachable — so RenderVtable gives a virtual slot a real pointer and the
        // abstract HttpMessageHandler dispatch lands on an emitted body — but do NOT enqueue it
        // for scanning, so the subtree under its real IL never enters the tree. cut ⟹ route:
        // the emit route emits the synthesized body under this method's own symbol, so no cut
        // edge is left dangling.
        if (CoreIntrinsics.BrHttpShim.Matches(m.DeclaringClass.FullName, m.Name))
        {
            if (AddReachable(m))
            {
                _predTrace.TryAdd(m, _currentScan);
                m.EnsureSignature();
                ReachHttpShimEdges(m); // reach DnHttpBackend.Send/SendAsync the shim body names
            }
            return; // no _toScan.Enqueue -> the replaced IL is never scanned
        }
        // The body calls the glue, so CoreCLR's builders under the replaced IL never enter.
        if (RuntimeEmitBodyOf(m) is { } runtimeEmit)
        {
            if (AddReachable(m))
            {
                _predTrace.TryAdd(m, _currentScan);
                ReachRuntimeEmitEdges(m, runtimeEmit);
            }
            return;
        }
        // System.Enum's instance ToString/GetTypeCode + the value trio Equals/GetHashCode/
        // CompareTo + the private GetValue: body replaced with a synthesized one
        // (CompileEnumInstanceFormatBody) that lowers to dn2cpp_object_tostring /
        // dn2cpp_enum_format / dn2cpp_type_get_type_code / dn2cpp_object_gethashcode /
        // dn2cpp_object_equals / dn2cpp_enum_compareto / dn2cpp_enum_get_value. Keep the
        // method reachable — so the enum's IFormattable/IConvertible/IComparable itable slot
        // (RenderInterfaceTable) and the direct `callvirt System.Enum::ToString()`/`::CompareTo`
        // both land on the emitted body — but do NOT enqueue the real IL: its ToStringInlined ->
        // GetEnumInfo -> GetEnumValuesAndNames (InternalCall) + RuntimeType-cache cascade,
        // and — the value trio and GetValue — the InternalGetCorElementType switch into the
        // underlying primitive's inline-only GetHashCode/CompareTo (or a per-CorElementType box
        // arm), must never enter the tree. GetValue is the boxer every IConvertible.To* override
        // calls, so replacing it closes that whole family (each To* keeps its real
        // Convert.ToXxx(GetValue(), …) body). The synthesized body names only runtime helpers, so
        // unlike BrHttpShim there is no managed edge to reach.
        // Canonical formatters are tainted during planning, not scanned into CLR caches.
        if (CoreIntrinsics.IsEnumStaticFormatSharedCandidate(m)
            || CoreIntrinsics.BrEnumStaticFormat.Matches(m)
            || CoreIntrinsics.BrEnumInstanceFormat.Matches(m)
            || CoreIntrinsics.BrEnumElementType.Matches(m)
            || CoreIntrinsics.BrEnumScalarGetName.Matches(m)
            || CoreIntrinsics.BrEnumUnderlyingType.Matches(m))
        {
            if (AddReachable(m))
            {
                _predTrace.TryAdd(m, _currentScan);
                m.EnsureSignature();
            }
            return; // no _toScan.Enqueue -> the replaced IL is never scanned
        }
        if (CoreIntrinsics.BrDelegateCallable.Matches(m))
        {
            if (AddReachable(m))
            {
                _predTrace.TryAdd(m, _currentScan);
                m.EnsureSignature();
                if (m.Name == ".ctor")
                {
                    NoteReflectionDelegateBind(m.Module, named: true);
                    NeedsReflectionDelegateBind = true;
                    NeedsDelegateInvokeRows = true;
                }
            }
            return;
        }
        if (CoreIntrinsics.BrDelegateClone.Matches(m.DeclaringClass.FullName, m.Name)
            || CoreIntrinsics.IsCommonBodyReplacement(m))
        {
            if (AddReachable(m))
            {
                _predTrace.TryAdd(m, _currentScan);
                m.EnsureSignature();
                if (CoreIntrinsics.BrStringComparerCultureGetter.Matches(m))
                    Reach(CoreIntrinsics.OrdinalStringComparerGetter(m.DeclaringClass));
                if (CoreIntrinsics.BrAttributeArguments.Matches(m))
                    ReachAttributeArgumentMethods(m);
                if (CoreIntrinsics.BrUnsupportedAlignedDefault.Matches(m)
                    && ResolveUnsupportedAlignedEdges(m) is { } edges)
                {
                    ReachIntrinsicTypeMethod(edges.Alignment);
                    ReachIntrinsicTypeMethod(edges.Violation);
                }
            }
            return;
        }
        // Retained callables replay the same runtime primitives as direct calls.
        if (CoreIntrinsics.HasCallableBody(m, CallableBody.CutReplay) && TryNoteCutCallable(m))
        {
            _predTrace.TryAdd(m, _currentScan);
            return;
        }
        // Reflection-only roots need the native wrapper, not the opaque managed body.
        if (CoreIntrinsics.TryFindCallable(m, CoreIntrinsics.WrapperBodies, out var wrapper))
        {
            _predTrace.TryAdd(m, _currentScan);
            if (wrapper.Effect == CallableEffect.InvariantCompareInfoFactory)
                NoteInvariantCompareInfoFactory(m);
            else if (wrapper.Effect == CallableEffect.TaskExceptionHolder)
                NoteTaskExceptionHolder(m);
            else if (wrapper.Effect == CallableEffect.TextInfoCasing)
                ReachEntered(ResolveTextInfoInvariantCasing(m));
            RegisterIntrinsicWrapper(m);
            return;
        }
        if (CoreIntrinsics.BrLifetimeDispose.Matches(m.DeclaringClass.FullName, m.Name))
        {
            if (AddReachable(m))
            {
                _predTrace.TryAdd(m, _currentScan);
                m.EnsureSignature();
                if (m.Signature.ParameterTypes.Length == 0)
                    ReachLifetimeDisposeCore(m.DeclaringClass.FullName);
                if (m.IsVirtual)
                    ReachUsedVirtual(m);
            }
            // The intrinsic interface map binds an addressed body to the same symbol.
            if (requireIntrinsicBody)
                IntrinsicFtnTargets.Add(m);
            return;
        }
        // A comparer Compare with no order to run: the emit replaces its body with the
        // ArgumentException (IsUnorderableComparerCompareBody), which names only runtime
        // helpers, so the real IL's box and the Comparer.Default cctor behind it stay out.
        if (IsUnorderableComparerCompareBody(m))
        {
            if (AddReachable(m))
            {
                _predTrace.TryAdd(m, _currentScan);
                m.EnsureSignature();
            }
            return;
        }
        bool reflectionBody = IsManagedReflectionBody(m);
        // Its entry names the helpers a call names, also where only a lookup selects the member.
        if (reflectionBody)
            NoteReflectionUse(m, slot: false);
        if (CoreIntrinsics.HasCallableBody(m, CallableBody.RealBody | CallableBody.ForwardedRealBody)
            || reflectionBody
            || requireIntrinsicBody && (UsesRealBodyGeneric(m.DeclaringClass.FullName, m.Name, m.Context.MethodArgs)
                || CoreIntrinsics.HasCallableBody(m, CallableBody.AddressedRealBody)))
        {
            _intrinsicTypeTranspiled.Add(m);
            if (IntrinsicFtnTargets.Remove(m))
                Reachable.Remove(m);
        }
        if (requireIntrinsicBody && !_intrinsicTypeTranspiled.Contains(m))
        {
            RegisterIntrinsicWrapper(m);
            return;
        }
        if (m.Rva == 0)
        {
            NoteDynamicDependencySource(m.DeclaringClass, m.Handle);
            ReachUnsafeAccessor(m);
            return;
        }
        // Type-wide retention, reflection and virtual dispatch can retain a provider member
        // without a call token. Keep its callable replacement, never its managed IL.
        if (CoreIntrinsics.MdFrameworkEventSourceProvider.Matches(m) && TryNoteCutCallable(m))
            return;
        // Methods of an intrinsic-mapped type are emitted inline, never
        // transpiled. Call edges already skip them (ResolveCallTarget), but an
        // allocated subtype's vtable can still surface an inherited intrinsic
        // slot — e.g. `throw new NotSupportedException(...)` would reach
        // System.Exception.GetObjectData (serialization → Dictionary → randomized
        // hashing → a P/Invoke). Cut it here so that closure never enters the
        // tree (generalizes the intrinsic-edge cut to the alloc path). The
        // explicitly-transpiled exemptions (String's interface impls) pass through.
        if (CoreIntrinsics.IsIntrinsicType(m.DeclaringClass.FullName)
            && !_intrinsicTypeTranspiled.Contains(m))
            return;
        // An intrinsic-mapped type whose bare full name isn't in s_intrinsicTypes —
        // a nested intrinsic value type such as Lock.Scope, or an adopted async task type. Except for an explicitly
        // selected real body, its members are not edges even on the alloc/vtable
        // path. This guard is also what makes ResolveCallTarget's
        // MethodDefinition arm sound with only the name-table test: a call edge that
        // arm resolves into such a type dies right here, before any IL is scanned, so
        // the narrower cut there costs nothing. Do not narrow this to the name table —
        // the two-part test here is the backstop.
        if (m.DeclaringClass.IntrinsicCppName is not null
            && !_intrinsicTypeTranspiled.Contains(m))
            return;
        // A platform-ISA facade's members are lowered at every call site (the
        // MdPlatformIsa row); like the intrinsic guard above, this is the drain-side
        // backstop that keeps the [Intrinsic] stub bodies out of the tree on every
        // path — vtable, alloc, ldftn — not only the call-token arms.
        if (m.DeclaringClass.PlatformIsa is not null)
            return;
        if (m.Name == "SetLocalValue")
            NoteExecutionContextFlow(m);
        // Bounded methods (dead-but-statically-reachable BCL paths) are cut here;
        // their call sites emit a trap instead of a call. Through the instance merge,
        // which asks the core row (CoreIntrinsics.BdCoreBounded) and unions the
        // backend's and the CLI's sets — see Compilation.IsBoundedMethod.
        if (IsBoundedMethod(m.DeclaringClass.FullName, m.Name))
        {
            // Except the two base-Stream async funnels, whose call site is REWRITTEN to a
            // synchronous dispatch through the sync Read/Write slot rather than neutralized
            // (MethodCompiler.TryEmitStreamSyncOverAsyncFunnel). The body stays cut — that
            // is the point of the bound — but the slot the rewrite dispatches through has
            // to be REACHED, and in a program that only ever awaits its stream nothing else
            // names it. Unreached, the override is never emitted and the abstract slot
            // stays a null vtable entry: the same crash by a different road.
            if (CoreIntrinsics.BdStreamSyncFunnel.Matches(m.DeclaringClass.FullName, m.Name)
                && StreamSyncSlot(m.DeclaringClass, read: m.Name == "BeginEndReadAsync") is { } slot)
                ReachUsedVirtual(slot);
            if (CoreIntrinsics.IsDefaultExecutionContextBound(m.DeclaringClass.FullName, m.Name))
                _cutExecutionContextMembers.Add(m);
            return;
        }
        // The dynamic-code-generation surface (Reflection.Emit, DLR CallSite,
        // Expression.Compile) is cut generically: any library referencing it gets
        // the cut for free (the JIT-backed closures behind it — the
        // Linq.Expressions interpreter, ILGenerator — never enter the tree), and
        // every call site throws a catchable PlatformNotSupportedException, the
        // NativeAOT posture.
        if (IsDynamicCodegenMember(m.DeclaringClass, m.Name))
            return;
        // The socket / name-resolution platform layer is absent, so its whole live surface
        // is cut generically and every site throws a catchable PlatformNotSupportedException
        // (CoreIntrinsics.BdAbsentNetworkPal). This is the cut that has to happen HERE
        // rather than at a gap: libSystem.Native is a runtime-provided P/Invoke module, so a
        // socket import that entered the tree would lower to a direct native call to a
        // symbol nothing defines — the failure would be an undefined symbol at C++ link
        // time, which --measure cannot see at all (it emits no C++).
        if (IsAbsentNetworkPalMember(m.DeclaringClass, m.Name))
            return;
        // EmitManagedCall traps attempts to load a new assembly into this image.
        if (CoreIntrinsics.IsAssemblyLoadContextRuntimeLoad(m.DeclaringClass.FullName, m.Name))
            return;
        if (AddReachable(m))
        {
            _predTrace.TryAdd(m, _currentScan);
            // Reached => decoded. This adds no decode — a reachable method's signature is
            // spelled by its prototype, its body and its reflection row, so the decode was
            // always going to be paid; it MOVES it, to here. Which buys two things. It lands
            // inside DrainReachability, the one window where the pending-shape queue is
            // provably emptied before anything spells a type. And it makes the emitter's walk
            // over Reachable a pure read again — the walk that decides the emit set, which
            // must not be growing the model while it decides.
            m.EnsureSignature();
            if (m.Name == ".ctor")
                NoteExecutionContextNotification(m);
            // --trim-godot-classes release trigger: a REACHED method's signature
            // names the engine wrappers it can traffic in, and its declaring class
            // is a wrapper someone calls into. User code contributes its overrides
            // and helpers (`_Input(InputEvent e)`, a method returning a Node) — and
            // GodotSharp's own reached methods are deliberately NOT exempt here,
            // unlike every body-level trigger: a generated binding CASTS its return
            // value to its static return type (`(Viewport)` inside Node.GetViewport,
            // `(TimeInstance)` inside the singleton accessor), so the wrapper the
            // redirect materializes for an engine-returned object must derive from
            // that return type — i.e. the type must be released. This stays
            // demand-driven, not a cascade: a GodotSharp method is only reached
            // when something calls it, releasing a wrapper reaches only its
            // lambda/ctor/cctor (whose signatures name no further wrappers), and
            // the wrapper's own method surface stays unreached.
            if (_godotClassTrim is not null)
            {
                if (TrimEligibleClass(m.DeclaringClass))
                    TrimRelease(m.DeclaringClass);
                TrimNoteNamedType(m.Signature.ReturnType);
                foreach (var p in m.Signature.ParameterTypes)
                    TrimNoteNamedType(p);
            }
            _toScan.Enqueue(m);
            // The body runs its initializer guard at entry, whatever route enters it. A
            // canonical owner's initializer belongs to each instantiation, whose own reach
            // pulls it in.
            if (!ContainsCanonPlaceholder(m.DeclaringClass))
                ReachRootInitializer(m);
            if (_strippedGvmOverrides.Count > 0)
                NoteStrippedGvmOverrideReached(m);
            // Canonical shared generics: a grouped specialization's method is a
            // sharing candidate, so its owner counterpart's body must be
            // scanned/compiled too. (Links made after this reach are caught up
            // by SyncSharedGenerics.)
            if (SharedGenericsEnabled)
                ReachSharedCounterpart(m);
            if (!m.IsStatic && m.Name != ".ctor")
                NoteRuntimeRaisedHeirs(m.DeclaringClass);
        }
    }

    /// <summary>Records a type as allocated and reaches the implementations of
    /// any virtual/interface slots already known to be dispatched.
    ///
    /// A ref struct (byref-like) can never be boxed, so its virtual slots are
    /// never dispatched — skip it entirely (its instance methods arrive as direct
    /// call edges). All other types (reference and value) use used-slot
    /// precision (see <see cref="_usedVirtualDecls"/>): an override is reached only
    /// when the type is allocated **and** some callvirt/constrained-call actually
    /// dispatches that slot. Eagerly reaching a value type's whole vtable drags
    /// dead overrides into the tree (e.g. KeyValuePair&lt;K,V&gt;.ToString ->
    /// string interpolation -> Buffer.Memmove InternalCall) — and a value type's
    /// type-info carries a null vtable anyway, so its slots are only ever reached
    /// through a recorded dispatch, not boxed indirection (generalizes the
    /// used-slot model to value types).</summary>
    private void ReachAllocatedType(ClassInfo c)
    {
        NoteMediumType(TypeDesc.MakeClass(c));
        EnsureCompleted(c);   // vtable + the Effective* overrides an instance dispatches
        // --trim-godot-classes release triggers: a user-code allocation of a wrapper
        // and a user class's engine base chain. BEFORE the dedup below on purpose —
        // a wrapper first allocated GodotSharp-internally must still release when
        // user code later allocates it.
        if (_godotClassTrim is not null)
            TrimNoteAllocated(c);
        // Also the initializer a boxed value type's slot thunks and generic virtual
        // dispatcher cases run: every boxed receiver is allocated here.
        ReachCctor(c);
        if (c.IsByRefLike)
            return;
        if (!_allocatedRefTypes.Add(c))
            return;
        _allocatedTypeOrder.Add(c);
        NoteManagedReflectionClass(c);
        NoteTypeContracts(c);
        NoteConditionalPreservationUse(c);
        NoteAllocatedQueueScheduler(c);
        if (c.IsDelegate)
            _allocatedDelegates.Add(c);
        // The runtime reads an exception's Message through the get_Message slot with no IL
        // call (the unhandled-exception report, Exception.ToString, an aggregate's composed
        // message), so an allocated exception dispatches that slot.
        if (InheritsFromException(c))
        {
            if (!_runtimeExceptionMessageReached)
                ReachRuntimeExceptionMessage(c);
            ReachExceptionGetterOverrides(c);
        }
        // Reaching an inherited wrapper can introduce the protected slot it dispatches.
        foreach (var decl in ReceiverVirtualDemands(c))
            ReachVirtualImpl(c, decl);
        // A newly-allocated type also contributes its override to every already-used
        // generic virtual method (the GVM half of the used×allocated cross product).
        foreach (var disp in _usedGvms.Values.ToList())
            ReachGvmImpl(disp, c);
        // A user comparer `class MyCmp : EqualityComparer<T>` inherits IEqualityComparer<T>
        // from its intrinsic-opaque base, whose shape decode (CompleteShape) short-circuits
        // on the intrinsic map before ever populating .Interfaces — so the base chain never
        // surfaces the interface, MyCmp would emit no interface map, and a Dictionary/HashSet
        // key path or an EqualityComparer<T>-typed call would silently fall back to default
        // equality — a wrong answer with no diagnostic. Give the concrete
        // subclass the closed IEqualityComparer<T> it genuinely implements, and reach that
        // interface's Equals/GetHashCode as used virtuals so this — and every allocated
        // sibling's — overrides land in the slots RenderItfTables builds. The dispatch itself
        // is emitted in MethodCompiler (TryEmitComparerDispatch / the EqualityComparer arms).
        if (!c.IsValueType && EqualityComparerElement(c) is { } eqElem
            && IEqualityComparerInterfaceFor(eqElem) is { } eqItf)
        {
            if (!c.Interfaces.Contains(eqItf))
            {
                c.Interfaces.Add(eqItf);
                // A cached closure may inherit c through another type's base chain.
                // Invalidate both membership and DFS order for every dependent root.
                _interfaceClosureVersion++;
            }
            // Record that this element type's IEqualityComparer<T> type-info is now emitted
            // (RenderItfTables lays it down as c's interface). The concrete form AND its
            // canonical alias, so the emit-time dispatch gate resolves for both a concrete
            // and a shared-body (canonical) receiver.
            _anyUserComparerSubclass = true;
            _userComparerInterfaces.Add(eqItf);
            if (CanonicalInterfaceOf(eqItf) is { } eqCanon)
                _userComparerInterfaces.Add(eqCanon);
            eqItf.EnsureMembers();
            foreach (var m in eqItf.Methods)
                if (!m.IsStatic && m.Name is "Equals" or "GetHashCode")
                {
                    // Mark the interface method used so a sibling comparer allocated LATER
                    // crosses it too — but that alone cannot reach THIS receiver's impl:
                    // a Dictionary<T,…> body scanned earlier may already have marked the
                    // method used (before c gained the interface just above), so
                    // ReachUsedVirtual no-ops and the used×allocated cross never revisits c.
                    // Reach c's own impl directly — order-independent and idempotent.
                    ReachUsedVirtual(m);
                    ReachVirtualImpl(c, m);
                }
        }
        // Any allocated type carrying a closed IEqualityComparer<T> in its
        // interface set — a direct `class MyCmp : IEqualityComparer<T>`, a boxed
        // struct comparer (RenderItfTables gives it unboxing-thunk slots), not only
        // the EqualityComparer<T> subclasses the arm above hands their invisible
        // inherited interface (it adds that to c.Interfaces before this walk, so
        // they land here too) — is a dispatchable receiver for the MemoryExtensions
        // span scans' trailing comparer operand. Register the interface (and its
        // canonical alias) so UserComparerInterfaceMethod knows dispatch through it
        // is link-safe: the probe marks the interface used (ItfDispatchTi), so this
        // type's RenderItfTables row and the type-info the probe names are emitted.
        for (var b = c; b is not null; b = b.BaseClass)
            foreach (var itf in b.Interfaces)
                if (GenericDefFullName(itf) == "System.Collections.Generic.IEqualityComparer"
                    && itf.Context.TypeArgs.Length == 1)
                {
                    _anyUserComparerSubclass = true;
                    _userComparerInterfaces.Add(itf);
                    if (CanonicalInterfaceOf(itf) is { } eqCanonItf)
                        _userComparerInterfaces.Add(eqCanonItf);
                }
        // An overridden ToString must be reachable so Object.ToString (used by
        // Concat(object)/Join/interpolation/Console/explicit calls) can dispatch
        // it via the type-info `tostring` field rather than formatting the type
        // name. Reference types only — a boxed value type's payload sits at
        // a different offset, so its ToString is not wired here.
        if (!c.IsValueType && EffectiveToString(c) is { } ts)
            Reach(ts);
        // Likewise the GetHashCode/Equals overrides, so dn2cpp_object_gethashcode /
        // _equals can dispatch them (records/classes as HashSet/Dictionary keys and
        // a direct obj.GetHashCode()/Equals call). Reference types only — a boxed
        // value type's payload sits at a different offset and eagerly reaching a
        // struct's overrides drags heavy BCL IL in, so those stay use-site gated
        // (same rationale as the ToString reach above). **Delegates are
        // excluded:** every allocated delegate would otherwise reach the inherited
        // MulticastDelegate.GetHashCode/Equals, which pull System.HashCode.Combine ->
        // Interop.GetRandomBytes (an unsupported InternalCall). Delegates instead
        // hash/compare through the DN2CPP_TF_DELEGATE branch of
        // dn2cpp_object_gethashcode/_equals (chain-aware value semantics).
        if (!c.IsValueType && !c.IsDelegate && EffectiveGetHashCode(c) is { } gh)
            Reach(gh);
        if (!c.IsValueType && !c.IsDelegate && EffectiveEquals(c) is { } eq)
            Reach(eq);
        // A Finalize() override must be reachable so newobj
        // (MethodCompiler.Newobj.cs) can wire it into dn2cpp_register_finalizer /
        // the type-info finalize slot. Unlike
        // ToString/GetHashCode/Equals, nothing in an ordinary call graph ever
        // invokes Finalize — only the GC does — so without this reach it would
        // never surface as an edge and CppEmitter would silently wire a null slot.
        // Reference types only — C# disallows a finalizer on a struct.
        if (!c.IsValueType && EffectiveFinalize(c) is { } fin)
            Reach(fin);
    }

    private bool _runtimeExceptionMessageReached;

    /// <summary>Marks <c>System.Exception::get_Message</c> used once an exception type is
    /// allocated, so the used-virtual cross product reaches every allocated exception's
    /// override of the slot the runtime calls. A corelib-less build has no slot to mark.</summary>
    private void ReachRuntimeExceptionMessage(ClassInfo exception)
    {
        for (var b = exception; b is not null; b = b.BaseClass)
        {
            if (b.FullName != "System.Exception")
                continue;
            _runtimeExceptionMessageReached = true;
            foreach (var m in b.Methods)
                if (!m.IsStatic && m.Name == "get_Message")
                {
                    ReachExceptionGetMessage(m);
                    break;
                }
            return;
        }
    }

    /// <summary>The getters of System.Exception that the runtime dispatches, besides
    /// get_Message, only where an allocated exception overrides them: Exception.ToString
    /// reads StackTrace, and a call of either getter lowers to the runtime.</summary>
    internal (MethodInfo StackTrace, MethodInfo Source)? RuntimeExceptionGetters()
    {
        if (FindClassByFullName("System.Exception") is not { } owner)
            return null;
        EnsureCompleted(owner);
        return owner.Methods.FirstOrDefault(m => m.Name == "get_StackTrace") is { VtableSlot: >= 0 } trace
            && owner.Methods.FirstOrDefault(m => m.Name == "get_Source") is { VtableSlot: >= 0 } source
            ? (trace, source) : null;
    }

    internal bool OverridesExceptionGetter { get; private set; }

    private void ReachExceptionGetterOverrides(ClassInfo exception)
    {
        if (exception.FullName == "System.Exception" || RuntimeExceptionGetters() is not var (trace, source))
            return;
        foreach (var getter in new[] { trace, source })
            if (getter.VtableSlot < exception.Vtable.Count && exception.Vtable[getter.VtableSlot] != getter)
            {
                OverridesExceptionGetter = true;
                if (getter == trace)
                    ReachUsedVirtual(getter);
            }
    }

    /// <summary>Reaches the overrides of Exception.Source, which only a call reads.</summary>
    internal void ReachExceptionSource()
    {
        if (RuntimeExceptionGetters() is not var (_, source))
            return;
        ReachUsedVirtual(source);
        DrainIfIdle();
    }

    /// <summary>Reaches the initializer an entry with no IL call site triggers (the entry
    /// point, a native export, a method a backend calls directly, a constructor an emitted
    /// construction runs, a member a lowered call or a runtime slot enters, a member
    /// reflection or the interpreter enters): the declaring type's precise-init .cctor,
    /// exactly as a call to the entry would. The emitter's guard at that entry asserts it
    /// was reached.</summary>
    private void ReachRootInitializer(MethodInfo root)
    {
        if (IsInitializerTrigger(root))
            ReachCctor(root.DeclaringClass);
    }

    /// <summary><see cref="ReachRootInitializer"/> for a lowering that reaches the member
    /// it calls while bodies compile, drained as
    /// <see cref="ReachManagedMethod(ClassInfo,string,System.Func{TypeDesc[],bool},bool,bool)"/>
    /// drains.</summary>
    internal void ReachLoweredInitializer(MethodInfo m)
    {
        int before = Reachable.Count;
        ReachRootInitializer(m);
        if (Reachable.Count != before)
            DrainReachability();
    }

    /// <summary>Reaches a member a lowered call or a runtime slot enters with no IL call
    /// site of its own, and the initializer that entry triggers.</summary>
    private void ReachEntered(MethodInfo m)
    {
        Reach(m);
        ReachRootInitializer(m);
    }

    private static bool RequiresPreciseInitialization(ClassInfo cls) =>
        (!cls.IsBeforeFieldInit || cls.InvalidStaticCctor is not null) && cls.IntrinsicCppName is null;

    /// <summary>Whether entering <paramref name="m"/> runs its declaring type's precise-init
    /// initializer first, as a call to it does: a static method, an instance constructor, a
    /// value type's instance method or an interface's default method of a type that is not
    /// beforefieldinit. The initializer itself is not a trigger, nor is a minted body, which
    /// stands in for a runtime method rather than one the type declares. Reaching a trigger
    /// reaches its initializer, and its compiled body runs the initializer guard at entry,
    /// so every route into the body triggers.</summary>
    internal bool IsInitializerTrigger(MethodInfo m)
    {
        var cls = m.DeclaringClass;
        bool isCctor = m.IsStatic && m.Name == ".cctor" && (m.Attributes & MethodAttributes.RTSpecialName) != 0;
        bool isCtor = !m.IsStatic && m.Name == ".ctor" && (m.Attributes & MethodAttributes.RTSpecialName) != 0;
        return RequiresPreciseInitialization(cls) && !isCctor && !m.IsSynthetic
            && (m.IsStatic || isCtor || EnsureShape(cls).IsValueType
                || cls.IsInterface && !m.IsAbstract);
    }

    /// <summary>The initializer <paramref name="m"/>'s compiled body guards at entry: its
    /// declaring type's static constructor when <paramref name="m"/> is a trigger, or null.
    /// The body compiler and the parallel body scheduler both ask this, so a body that
    /// records a guard never reaches a worker.</summary>
    internal MethodInfo? BodyEntryInitializer(MethodInfo m) =>
        IsInitializerTrigger(m) ? m.DeclaringClass.DeclaredStaticCctor : null;

    /// <summary>Whether <paramref name="c"/>'s base chain reaches System.Exception
    /// (so it is an exception type). The corelib (via -r) gives
    /// NotSupportedException -> SystemException -> Exception -> Object as a BaseClass
    /// chain, so the walk terminates at a class named "System.Exception".
    /// <para>Without the corelib the chain is CUT at the first unloaded base: a
    /// corelib-less app exception's BaseClass is null and only
    /// <see cref="ClassInfo.ExternalBaseName"/> knows what the metadata named. So the
    /// walk also recognizes an External BCL exception ancestor by that name at each
    /// chain end — `MyEx : SystemException` and `MyEx : Exception` alike.
    /// The name test is <see cref="CoreIntrinsics.IsExternalBclExceptionName"/>;
    /// it cannot walk further (the External type's own base chain is absent), which
    /// is exactly why it must answer from the name alone.</para></summary>
    internal static bool InheritsFromException(ClassInfo c)
    {
        for (var b = c; b is not null; b = b.BaseClass)
        {
            if (b.FullName == "System.Exception")
                return true;
            if (b.BaseClass is null && b.ExternalBaseName is { } ext
                && CoreIntrinsics.IsExternalBclExceptionName(ext))
                return true;
        }
        return false;
    }

    /// <summary>Whether a <c>newobj</c> of this type is intercepted at emit time:
    /// every type whose base chain reaches System.Exception, for ALL ctor shapes.
    /// Intercepting all shapes keeps every exception object on the shared
    /// message-carrying prefix — get_Message / get_InnerException reinterpret_cast onto
    /// a Dn2CppExceptionObject prefix.
    /// <para>Opaque System.Exception constructors recover message and inner arguments
    /// positionally. AggregateException constructors materialize their collection and
    /// initialize the shared aggregate prefix. Other exceptions allocate their emitted
    /// layout and run the real ctor chain, preserving user fields and the message computed
    /// by BCL IL. Aggregate subclasses reserve the collection slots before user fields.</para></summary>
    internal static bool IsInterceptedExceptionCtor(ClassInfo c, ImmutableArray<TypeDesc> ctorParams)
    {
        _ = ctorParams; // every shape is intercepted; kept for call-site symmetry
        return InheritsFromException(c);
    }

    /// <summary>The ctor-arg index of the Message string for an OPAQUE-intrinsic exception
    /// newobj (such as System.Exception, whose ctor body never runs), or -1
    /// when the shape carries no plain message. Recognized shapes:
    /// <c>(string message)</c>, <c>(string message, Exception inner)</c>, and the common
    /// user-defined <c>(TCode, string message)</c> / <c>(TCode, string message, Exception
    /// inner)</c> where <c>TCode</c> is a non-string, non-Exception result code (e.g.
    /// ZlibException's <c>(ZlibResult, string)</c>).
    /// <para>Positional recovery is exact for the real System.Exception ctor shapes it
    /// governs (<c>()</c> → -1, <c>(string)</c> → 0, <c>(string, Exception)</c> → 0, the
    /// serialization ctor → -1). It must never widen back to every exception newobj: the
    /// Argument*Exception family does not fit positionally
    /// (<c>ArgumentNullException(string paramName)</c> has the same shape as
    /// <c>ArgumentException(string message)</c>, so paramName would seed as the message,
    /// and <c>(string message, string paramName)</c> matches nothing) — which is why
    /// non-opaque exceptions run their real ctor chain instead: the base
    /// <c>System.Exception::.ctor</c> intrinsic stores the message the BCL computed —
    /// the real resource string (SR recovery) plus, through the reached get_Message
    /// override, the "(Parameter 'x')" suffix.</para></summary>
    internal static int ExceptionMessageArgIndex(ImmutableArray<TypeDesc> ctorParams) => ctorParams switch
    {
        [{ } p0] when p0.IsString => 0,
        [{ } q0, { } q1] when q0.IsString && IsExceptionParam(q1) => 0,
        [{ } r0, { } r1] when !r0.IsString && !IsExceptionParam(r0) && r1.IsString => 1,
        [{ } s0, { } s1, { } s2] when !s0.IsString && !IsExceptionParam(s0)
                                       && s1.IsString && IsExceptionParam(s2) => 1,
        _ => -1,
    };

    /// <summary>The ctor-arg index of the innerException for an intercepted exception
    /// newobj, or -1 when the shape carries no inner. Only the
    /// <c>(string message, Exception inner)</c> shape carries one; it is stored on the
    /// uniform exception object and returned by get_InnerException. Other shapes store
    /// null (read back as null inner), matching .NET's default.</summary>
    internal static int ExceptionInnerArgIndex(ImmutableArray<TypeDesc> ctorParams) => ctorParams switch
    {
        [{ } q0, { } q1] when q0.IsString && IsExceptionParam(q1) => 1,
        [{ } s0, { } s1, { } s2] when !s0.IsString && !IsExceptionParam(s0)
                                       && s1.IsString && IsExceptionParam(s2) => 2,
        _ => -1,
    };

    /// <summary>Whether a ctor parameter is an Exception (the innerException of the
    /// (string, Exception) shape) — a class named System.Exception, or the External
    /// stand-in the SigProvider yields for a cross-assembly Exception ref. The
    /// External arm answers by the same BCL-exception-name predicate the
    /// External-base recognition uses, so an inner param declared at a
    /// narrower unloaded BCL type (`(string, InvalidOperationException)`) is an
    /// Exception here too.</summary>
    private static bool IsExceptionParam(TypeDesc t) =>
        t is { Kind: TypeKind.Class, Class: { } pc } && InheritsFromException(pc)
        || t is { Kind: TypeKind.External, ExternalName: { } xn }
           && CoreIntrinsics.IsExternalBclExceptionName(xn);

    // Native reflection handles lack the generated MemberInfo vtable. Other
    // managed receivers keep the ordinary override in this slot.
    internal int MemberMetadataDefinitionSlot()
    {
        if (FindClassByFullName("System.Reflection.MemberInfo") is not { } owner)
            return -1;
        EnsureCompleted(owner);
        foreach (var method in owner.Methods)
            if (CoreIntrinsics.CallableBindingOf(method) == CallableBinding.MemberMetadataDefinition)
                return method.VtableSlot;
        return -1;
    }

    internal int CustomAttributeDataConstructorSlot()
    {
        if (FindClassByFullName("System.Reflection.CustomAttributeData") is not { } owner)
            return -1;
        EnsureCompleted(owner);
        foreach (var method in owner.Methods)
            if (CoreIntrinsics.CallableBindingOf(method) == CallableBinding.AttributeDataConstructor)
                return method.VtableSlot;
        return -1;
    }

    private int? _exceptionGetMessageSlot;

    /// <summary>The vtable slot of <c>System.Exception::get_Message</c>, or -1 when the
    /// corelib is absent (a corelib-less runtime-TI build). The runtime's
    /// <c>dn2cpp_exception_message</c> dispatches through this slot so a derived exception's
    /// get_Message override (ArgumentException's "(Parameter 'x')" append,
    /// FileNotFoundException's lazy build) is honored even when the receiver is statically
    /// System.Exception (a <c>catch (Exception e) { e.Message }</c> that resolves the callee
    /// to the intrinsic-mapped base getter). Scans by NAME only — get_Message is unique on
    /// Exception, so no SigKey read (a decode) is needed. Exception's members are eagerly
    /// decoded in every build via BuildVtables, so the slot is assigned by the time anyone
    /// asks.</summary>
    internal int ExceptionGetMessageSlot()
    {
        if (_exceptionGetMessageSlot is { } cached)
            return cached;
        int slot = -1;
        if (FindClassByFullName("System.Exception") is { } ex)
        {
            EnsureCompleted(ex);
            foreach (var m in ex.Methods)
                if (m.Name == "get_Message")
                {
                    slot = m.VtableSlot;
                    break;
                }
        }
        _exceptionGetMessageSlot = slot;
        return slot;
    }

    /// <summary>The class slots of System.Object's virtual ToString, Equals, GetHashCode
    /// and Finalize, in that order, which every vtable shares; -1 for a member the build
    /// lacks, and null when it lacks them all.</summary>
    internal int[]? ObjectVirtualSlots()
    {
        if (FindClassByFullName("System.Object") is not { } obj)
            return null;
        EnsureCompleted(obj);
        string[] names = { "ToString", "Equals", "GetHashCode", "Finalize" };
        var slots = new int[names.Length];
        bool any = false;
        for (int i = 0; i < names.Length; i++)
        {
            slots[i] = -1;
            foreach (var m in obj.Methods)
                if (m.IsVirtual && m.Name == names[i])
                {
                    slots[i] = m.VtableSlot;
                    any |= m.VtableSlot >= 0;
                    break;
                }
        }
        return any ? slots : null;
    }

    /// <summary>Per-module cache of the embedded <c>.resources</c> string table (null once
    /// read for a module that carries none), so a blob is parsed at most once per assembly.</summary>
    private readonly Dictionary<Module, Dictionary<string, string>?> _srResourceCache = new();
    private readonly Dictionary<string, Dictionary<string, string>?> _siblingSrResourceCache =
        new(StringComparer.Ordinal);

    /// <summary>The English text of a BCL <c>SR.*</c> resource key, read from the calling
    /// assembly's own embedded <c>.resources</c> blob, or null when the module carries no
    /// such blob or the key is absent. The Module is the SR call site's own module: System.SR
    /// is <c>internal</c>, so every SR reference resolves intra-assembly, and a library pulled
    /// in with <c>-r</c> must resolve against its own resources. Reads no model members — it
    /// touches only <see cref="Module.PE"/> / <see cref="Module.Reader"/> — so it is
    /// strict-completion safe.</summary>
    internal string? SrResourceText(Module m, string key)
    {
        if (!_srResourceCache.TryGetValue(m, out var table))
        {
            var read = ResourceStrings.ReadStrings(m.PE, m.Reader);
            table = read.Count == 0 ? null : read;
            _srResourceCache[m] = table;
        }
        return table is not null && table.TryGetValue(key, out var text) ? text : null;
    }

    /// <summary>The same read against the CORELIB's own resources — the source of every
    /// message the C++ runtime raises (<see cref="BclMessages"/>), which has no call site
    /// whose module could name the blob. Identified by the type every corelib defines
    /// rather than by assembly name, so a BCL-as-IL corelib under another name still
    /// resolves; null when there is no corelib or no such key.</summary>
    internal string? CoreLibSrText(string key) =>
        FindClassByFullName("System.Object")?.Module is { } m ? SrResourceText(m, key) : null;

    /// <summary>The text a <see cref="BclMessages"/> key names: a CoreLib resource, or for
    /// an "Assembly:Key" entry that library's own resource. A referenced sibling of the
    /// original CoreLib supplies only its resource text when its code is outside the load
    /// set, so an intrinsic still raises that library's sentence.</summary>
    internal string? BclMessageText(string key)
    {
        int colon = key.IndexOf(':');
        if (colon < 0)
            return CoreLibSrText(key);
        string assembly = key.Substring(0, colon);
        string resourceKey = key.Substring(colon + 1);
        foreach (var m in Modules)
            if (m.AssemblyName == assembly)
                return SrResourceText(m, resourceKey);
        if (_bclResourceDirectory is null)
            return null;
        bool referenced = false;
        foreach (var m in Modules)
        {
            foreach (var handle in m.Reader.AssemblyReferences)
            {
                if (m.Reader.GetString(m.Reader.GetAssemblyReference(handle).Name) == assembly)
                {
                    referenced = true;
                    break;
                }
            }
            if (referenced)
                break;
        }
        if (!referenced)
            return null;
        if (!_siblingSrResourceCache.TryGetValue(assembly, out var table))
        {
            table = null;
            string path = Path.Combine(_bclResourceDirectory, assembly + ".dll");
            if (File.Exists(path))
            {
                try
                {
                    using var pe = new PEReader(
                        ImmutableCollectionsMarshal.AsImmutableArray(File.ReadAllBytes(path)));
                    var reader = pe.GetMetadataReader();
                    if (reader.GetString(reader.GetAssemblyDefinition().Name) == assembly)
                        table = ResourceStrings.ReadStrings(pe, reader);
                }
                catch (Exception e) when (!IsMustEscape(e))
                {
                    table = null;
                }
            }
            _siblingSrResourceCache[assembly] = table;
        }
        return table is not null && table.TryGetValue(resourceKey, out var text) ? text : null;
    }

    /// <summary>Drops a base-chain resolution that landed on an intrinsic-mapped type
    /// (System.Object, System.ValueType, System.Attribute, …). Every method of such a
    /// type is emitted inline and never transpiled — <see cref="Reach"/> cuts it — so a
    /// call site that NAMES one emits a reference to a function that is never declared
    /// and never defined, and the generated C++ does not compile.
    ///
    /// The base chain reaches one asymmetrically: a struct declared in the real corelib
    /// has a TypeDefinition base handle, so pass 1 gives it <c>BaseClass =
    /// System.ValueType</c>, where an app-module struct (a TypeReference base) is left
    /// with a null BaseClass. So without this cut,
    /// <c>EffectiveEquals(KeyValuePair&lt;K,V&gt;)</c> walks into the untranspilable
    /// <c>ValueType::Equals</c> and every Dictionary keyed
    /// on a corelib struct emits an undefined symbol.
    ///
    /// Null means "nothing overrides it", which is what each caller's existing
    /// fall-through already handles: a nullptr type-info slot (the runtime helpers'
    /// identity/reference/type-name default — precisely the Object/ValueType semantics
    /// the cut body would have implemented), or a loud NotSupportedException.
    /// <see cref="EffectiveFinalize"/> stops at System.Object by hand for the same
    /// reason.</summary>
    private static MethodInfo? NonIntrinsic(ClassInfo c, MethodInfo? m) =>
        m is not null && CoreIntrinsics.IsIntrinsicType(m.DeclaringClass.FullName)
            && !InheritsReflectionOverride(c, m) ? null : m;

    /// <summary>Whether an intrinsic type declares its own parameterless
    /// <c>ToString</c> override. Unlike <see cref="EffectiveToString"/>, this does not
    /// discard intrinsic methods: callers use it to distinguish the default
    /// <c>ValueType.ToString</c> type-name behavior from a formatter that must stay on
    /// the intrinsic dispatch table.</summary>
    internal bool DeclaresIntrinsicToStringOverride(ClassInfo c)
    {
        // Intrinsic generic specializations deliberately complete with an empty
        // ClassInfo.Methods collection because none of their real bodies may be
        // emitted. Read the declaring TypeDef instead, decoding in the closed
        // context. A declaration is enough: an InternalCall is still a custom
        // formatter that must remain on the loud intrinsic dispatch path.
        try
        {
            var reader = c.Module.Reader;
            var td = reader.GetTypeDefinition(c.Handle);
            foreach (var mh in td.GetMethods())
            {
                var md = reader.GetMethodDefinition(mh);
                if ((md.Attributes & System.Reflection.MethodAttributes.Static) != 0
                    || reader.GetString(md.Name) != "ToString")
                    continue;
                var sig = md.DecodeSignature(SigProvider, c.Context);
                if (sig.ParameterTypes.Length == 0 && sig.ReturnType.IsString)
                    return true;
            }
        }
        catch (Exception e) when (!IsMustEscape(e))
        {
            // A decode failure cannot prove the type inherits ValueType's default.
            // Keep it on intrinsic dispatch, whose unmapped diagnostic is loud, rather
            // than silently changing a possible custom formatter into a type name.
            return true;
        }
        return false;
    }

    /// <summary>The ToString() override (a 0-arg, string-returning instance method
    /// with a body) that an instance of <paramref name="c"/> dispatches — its own
    /// or the nearest base's — or null when none overrides Object.ToString (or the
    /// nearest override is an intrinsic type's, see <see cref="NonIntrinsic"/>).</summary>
    internal static MethodInfo? EffectiveToString(ClassInfo c) =>
        NonIntrinsic(c, ObjectVirtualOverride(c, "ToString",
            static m => m.Signature.ParameterTypes.Length == 0 && m.Signature.ReturnType.IsString));

    /// <summary>The override of a System.Object virtual that a call through Object runs on
    /// an instance of <paramref name="c"/>. The Object declaration identifies the slot;
    /// the vtable chooses its body, including differently named MethodImpl overrides
    /// and excluding same-name newslot hiders.</summary>
    private static MethodInfo? ObjectVirtualOverride(ClassInfo c, string name, Func<MethodInfo, bool> shape,
        bool metadataOnly = false)
    {
        c.EnsureMembers();
        var root = c;
        while (root.BaseClass is { } parent)
            root = parent;
        if (root.FullName != "System.Object")
        {
            // External value-type bases and corelib-less roots have no modeled Object slot.
            MethodInfo? found = null;
            for (var b = c; b is not null; b = b.BaseClass)
            {
                b.EnsureMembers();
                if (b.Methods.FirstOrDefault(m => !m.IsStatic && m.IsVirtual && m.Name == name && shape(m)) is not { } m)
                    continue;
                if ((m.Attributes & MethodAttributes.NewSlot) != 0)
                    found = null;
                else if (found is null && (metadataOnly || m.Rva != 0))
                    found = m;
            }
            return found;
        }
        root.EnsureMembers();
        var declaration = root.MethodsNamed(name)?.FirstOrDefault(m => !m.IsStatic && m.IsVirtual && shape(m));
        if (declaration is null || declaration.VtableSlot < 0 || declaration.VtableSlot >= c.Vtable.Count)
            return null;
        var implementation = c.Vtable[declaration.VtableSlot];
        return implementation is not null && (metadataOnly || implementation.Rva != 0)
            && implementation.DeclaringClass != root
            ? implementation : null;
    }

    internal MethodInfo? ObjectVirtualMetadataTarget(ClassInfo receiver, string name)
    {
        MethodInfo? Select(ClassInfo type) => name switch
        {
            "ToString" => ObjectVirtualOverride(type, name,
                static m => m.Signature.ParameterTypes.Length == 0 && m.Signature.ReturnType.IsString, true),
            "GetHashCode" => ObjectVirtualOverride(type, name,
                static m => m.Signature.ParameterTypes.Length == 0
                    && m.Signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 }, true),
            "Equals" => ObjectVirtualOverride(type, name,
                static m => m.Signature.ParameterTypes is [{ IsObject: true }]
                    && m.Signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }, true),
            _ => null,
        };
        var selected = Select(receiver);
        // Cross-assembly value types have a synthetic ValueType/Enum base.
        if (selected is null && receiver.IsValueType && receiver.BaseClass is null
            && FindClassByFullName(receiver.IsEnum ? "System.Enum" : "System.ValueType") is { } baseType
            && baseType != receiver)
            selected = Select(baseType);
        return selected;
    }

    /// <summary>The GetHashCode() override (a 0-arg, int-returning instance method
    /// with a body) an instance of <paramref name="c"/> dispatches — its own or the
    /// nearest base's — or null when none overrides Object.GetHashCode (or the
    /// nearest override is an intrinsic type's, see <see cref="NonIntrinsic"/>).</summary>
    internal static MethodInfo? EffectiveGetHashCode(ClassInfo c) =>
        NonIntrinsic(c, ObjectVirtualOverride(c, "GetHashCode",
            static m => m.Signature.ParameterTypes.Length == 0
                && m.Signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 }));

    /// <summary>The Equals(object) override (a 1-arg method taking System.Object and
    /// returning bool, with a body) an instance of <paramref name="c"/> dispatches —
    /// its own or the nearest base's — or null when none overrides Object.Equals (or
    /// the nearest override is an intrinsic type's, see <see cref="NonIntrinsic"/>).
    /// The typed <c>Equals(Point)</c> a record also synthesizes is a different
    /// method; the Object-virtual is the one collections dispatch.</summary>
    internal static MethodInfo? EffectiveEquals(ClassInfo c) => NonIntrinsic(c, DeclaredEquals(c));

    /// <summary>The nearest Equals(object) override in <paramref name="c"/>'s base chain,
    /// INCLUDING one an intrinsic-mapped base declares — the raw walk, before
    /// <see cref="EffectiveEquals"/> applies the <see cref="NonIntrinsic"/> cut. The
    /// two answers differ for exactly one shape, a type whose only override lives on an
    /// intrinsic base (System.Attribute field-walks its values): the raw walk names that
    /// body, the cut says "nothing overrides it". Callers want the cut answer — an
    /// uncallable body is not an override you can dispatch — which is why this is the
    /// private half and EffectiveEquals the public one.</summary>
    internal static MethodInfo? DeclaredEquals(ClassInfo c) =>
        ObjectVirtualOverride(c, "Equals",
            static m => m.Signature.ParameterTypes is [{ IsObject: true }]
                && m.Signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean });

    /// <summary>The Finalize() override (a 0-arg, void-returning instance method
    /// with a body — what a C# <c>~T()</c> destructor compiles down to) that an
    /// instance of <paramref name="c"/> dispatches — its own or the nearest
    /// base's — or null when none overrides Object.Finalize. The walk never enters
    /// System.Object, whose real CoreLib declaration is an empty <c>~Object() {}</c>
    /// (Rva != 0): answering it would make EVERY reference type register a finalizer
    /// that does nothing, defeating the whole point of gating
    /// dn2cpp_register_finalizer on "has one". Used to wire the type-info finalizer and
    /// to decide whether newobj must call dn2cpp_register_finalizer.</summary>
    internal static MethodInfo? EffectiveFinalize(ClassInfo c) =>
        ObjectVirtualOverride(c, "Finalize",
            static m => m.Signature.ParameterTypes.Length == 0 && m.Signature.ReturnType.IsVoid);

    /// <summary>The <c>ToString(string format)</c> overload of a value type (a
    /// 1-arg instance method taking string, returning string, with a body). The
    /// interpolated-string hole emit uses it to honor <c>$"{struct:fmt}"</c> the
    /// way the real DefaultInterpolatedStringHandler does for an IFormattable
    /// value (Guid, for one). Null when the struct has no such overload — then
    /// the specifier is ignored and <see cref="EffectiveToString"/> applies.</summary>
    internal static MethodInfo? EffectiveToStringFormat(ClassInfo c) =>
        c.EnsureMembers().Methods.FirstOrDefault(m => !m.IsStatic && m.Name == "ToString" && m.Rva != 0
            && m.Signature.ReturnType.IsString
            && m.Signature.ParameterTypes is [{ IsString: true }]);

    /// <summary><c>System.IO.Stream</c>'s abstract <c>Read(byte[], int, int)</c> /
    /// <c>Write(byte[], int, int)</c> — the SYNCHRONOUS slot, the one member every concrete
    /// Stream must override because it is abstract, and the one the base async funnels are
    /// rewritten to dispatch through (see
    /// <see cref="CoreIntrinsics.IsStreamSyncOverAsyncFunnel"/>).
    ///
    /// <para>Told apart from the span overloads (<c>Read(Span&lt;byte&gt;)</c>,
    /// <c>Write(ReadOnlySpan&lt;byte&gt;)</c>) by the parameter COUNT, which is unambiguous
    /// on this one class: those take one. The name test comes first, so the signature —
    /// whose read is a decode — is only pulled for the two candidates that could match.</para>
    /// </summary>
    internal static MethodInfo? StreamSyncSlot(ClassInfo stream, bool read) =>
        stream.EnsureMembers().Methods.FirstOrDefault(
            m => m.Name == (read ? "Read" : "Write") && !m.IsStatic && m.IsVirtual
                && m.Signature.ParameterTypes.Length == 3);

    /// <summary>The typed <c>Equals(T)</c> of a value type — the
    /// <c>IEquatable&lt;T&gt;.Equals</c> at T = the type itself that a struct key's
    /// <c>EqualityComparer&lt;T&gt;.Default</c> dispatches: the explicit implementation
    /// when the type has one, else its 1-arg method taking itself and returning bool.
    /// Null when the type does not implement that instantiation, whatever typed overload
    /// it declares: the default comparer then calls the Object-virtual
    /// <see cref="EffectiveEquals"/>.</summary>
    internal static MethodInfo? EffectiveTypedEquals(ClassInfo c) =>
        TypedSelfImpl(c, "System.IEquatable", "Equals", PrimitiveTypeCode.Boolean);

    /// <summary>The typed <c>CompareTo(T)</c> of a value type — the
    /// <c>IComparable&lt;T&gt;.CompareTo</c> at T = the type itself that a constrained
    /// callvirt on a struct devirtualizes to and its default comparer calls: the explicit
    /// implementation when the type has one, else its 1-arg method taking itself and
    /// returning int. Null when the type does not implement that instantiation, whatever
    /// typed overload it declares: its default comparer is then an
    /// <c>ObjectComparer&lt;T&gt;</c> (<see cref="DefaultComparerClassFor"/>).</summary>
    internal static MethodInfo? EffectiveTypedCompareTo(ClassInfo c) =>
        TypedSelfImpl(c, "System.IComparable", "CompareTo", PrimitiveTypeCode.Int32);

    /// <summary>The body <paramref name="c"/> runs for the <paramref name="name"/> slot
    /// of its own <paramref name="itfDef"/>&lt;c&gt; instantiation, or null where
    /// <paramref name="c"/> does not implement that instantiation; see
    /// <see cref="EffectiveTypedEquals"/>.</summary>
    private static MethodInfo? TypedSelfImpl(ClassInfo c, string itfDef, string name,
        PrimitiveTypeCode returns)
    {
        var owner = c.EnsureMembers().Module.Owner;
        ClassInfo? self = null;
        foreach (var itf in c.Interfaces)
            if (itf.Context.TypeArgs is [{ Kind: TypeKind.Class, Class: { } arg }] && arg == c
                && owner.GenericDefFullName(itf) == itfDef)
            {
                self = itf;
                break;
            }
        if (self?.EnsureMembers().MethodsNamed(name) is { } slots)
            foreach (var slot in slots)
                if (c.ExplicitInterfaceImpls.TryGetValue(slot, out var explicitImpl))
                    return explicitImpl;
        if (self is null)
            return null;
        return c.Methods.FirstOrDefault(m => !m.IsStatic && m.Name == name && m.Rva != 0
            && m.Signature.ReturnType is { Kind: TypeKind.Primitive } rt && rt.Primitive == returns
            && m.Signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { } pc }] && pc == c);
    }

    /// <summary>Reaches a type's static constructor. No .cctor but a module initializer's
    /// is a root, so a use of the type pulls it in: an allocation (a backend's included),
    /// a static-field access (ldsfld, ldsflda, stsfld), on a non-beforefieldinit type a
    /// static call or method pointer, an instance-constructor call, a value-type instance
    /// method or a run-time root (<see cref="ReachRootInitializer"/>),
    /// RuntimeHelpers.RunClassConstructor, and a reflection site that selects a static
    /// member or constructs the type. Static calls on beforefieldinit types do not: their
    /// initializer need only precede a static-field access, and reaching it here pulls
    /// unwanted BCL initializers. Reaching an initializer only compiles it: it runs behind
    /// the first-use guard of whichever trigger comes first, and only a module initializer
    /// runs in the startup pass.</summary>
    private void ReachCctor(ClassInfo c)
    {
        EnsureCompleted(c);   // its .cctor is a member
        // An elided initializer is never compiled (ElidesInitializer).
        // A framework EventSource-derived tracing provider (ArrayPoolEventSource,
        // CDSCollectionETWBCLProvider, ...): its .cctor does `Log = new TheProvider()`,
        // allocating an EventSource whose finalizer -> Dispose -> SendManifest ->
        // CreateManifestAndDescriptors pulls the entire manifest-generation subtree
        // (Guid/HexConverter formatting, Type reflection, ResourceManager ->
        // GlobalizationMode -> the ICU InitICUFunctions InternalCall). EventSource is
        // never functional in a native dn2cpp build (the IL2CPP/NativeAOT-style no-op
        // diagnostics posture), so skip the cctor entirely — the singleton stays null
        // (folded inline in the Ldsfld handler) and the only reads are the
        // `if (Log.IsEnabled()) Log.Event(...)` tracing guards, lowered in
        // TryEmitEventSourceNoOp.
        if (ElidesInitializer(c))
            return;
        if (c.StaticCctor is { } cctor)
            Reach(cctor);
    }

    /// <summary>Whether the image deliberately compiles no initializer for <paramref name="c"/>
    /// however it is reached: the runtime owns an intrinsic type's statics, a framework
    /// tracing provider's singleton stays null, and <see cref="Reach"/> cuts every member of
    /// a platform-ISA facade, a bounded <c>.cctor</c> and the dynamic-code-generation and
    /// absent network surfaces. RunClassConstructor treats such an initializer as run; only
    /// a declared initializer outside this set and left unreached is unretained.</summary>
    internal bool ElidesInitializer(ClassInfo c) =>
        c.IntrinsicCppName is not null || CoreIntrinsics.IsIntrinsicType(c.FullName) || c.PlatformIsa is not null
        || IsFrameworkEventSourceProvider(c) || IsBoundedMethod(c.FullName, ".cctor")
        || IsDynamicCodegenMember(c, ".cctor") || IsAbsentNetworkPalMember(c, ".cctor");

    /// <summary>Whether a class is a framework diagnostics provider: defined in a
    /// framework assembly (CoreLib / System.*) and derived from
    /// <c>System.Diagnostics.Tracing.EventSource</c>. dn2cpp models EventSource
    /// diagnostics as a bounded no-op surface (the IL2CPP/NativeAOT posture — no
    /// EventPipe/ETW/EventListener delivery, no manifest generation): a provider's
    /// singleton is folded to null (its .cctor is skipped in ReachCctor), its
    /// <c>IsEnabled()</c> guards fold to false and its event methods to no-ops
    /// (TryEmitEventSourceNoOp), and none of its members is a reachability edge
    /// (ResolveCallTarget). Scoped to framework assemblies on purpose: a user-defined
    /// or <c>Microsoft.*</c> provider is NOT folded here — it transpiles as ordinary C#
    /// over the opaque intrinsic EventSource base (s_intrinsicTypes; its construct/write
    /// surface no-op'd in TryEmitEventSourceIntrinsic, its unmodeled OBSERVATION side loud),
    /// so its singleton and .cctor stay live and its own [Event] bodies run.
    /// <para>The assembly test is the whole of the narrowing: the base-chain half is
    /// <see cref="InheritsFromEventSource"/>, shared with the emitter's identity stamp so
    /// the two cannot answer differently about what a provider IS.</para></summary>
    internal static bool IsFrameworkEventSourceProvider(ClassInfo c)
    {
        if (c.Module.AssemblyName != "System.Private.CoreLib"
            && !c.Module.AssemblyName.StartsWith("System.", StringComparison.Ordinal))
            return false;
        return InheritsFromEventSource(c);
    }

    /// <summary>Whether <paramref name="c"/> is an EventSource PROVIDER — its base chain
    /// reaches <c>System.Diagnostics.Tracing.EventSource</c>, whoever declared it.
    /// The framework predicate above narrows this by assembly; the emitter's provider
    /// identity stamp (<c>CppEmitter.EventSourceIdentity</c>) does not, because a user or
    /// <c>Microsoft.*</c> provider is exactly the kind whose Name and Guid a program reads.
    /// <para>Like <see cref="InheritsFromException"/>, the walk also recognizes the base by
    /// NAME at a cut chain end: without the corelib on the reference list a provider's
    /// BaseClass is null and only <see cref="ClassInfo.ExternalBaseName"/> knows what the
    /// metadata named.</para></summary>
    internal static bool InheritsFromEventSource(ClassInfo c)
    {
        for (var b = c.BaseClass; b is not null; b = b.BaseClass)
        {
            if (b.FullName == "System.Diagnostics.Tracing.EventSource")
                return true;
            if (b.BaseClass is null && b.ExternalBaseName == "System.Diagnostics.Tracing.EventSource")
                return true;
        }
        return c.BaseClass is null && c.ExternalBaseName == "System.Diagnostics.Tracing.EventSource";
    }

    /// <summary>The loaded owner of a field access in this method's specialization.</summary>
    private ClassInfo? ResolveFieldClass(MethodInfo method, EntityHandle handle)
    {
        var module = method.Module;
        var reader = module.Reader;
        switch (handle.Kind)
        {
            case HandleKind.FieldDefinition:
            {
                var owner = reader.GetFieldDefinition((FieldDefinitionHandle)handle).GetDeclaringType();
                return method.DeclaringClass.Handle == owner ? method.DeclaringClass : GetClass(module, owner);
            }
            case HandleKind.MemberReference:
            {
                var mr = reader.GetMemberReference((MemberReferenceHandle)handle);
                return mr.Parent.Kind switch
                {
                    // An unloaded base-image generic owner has no local initializer.
                    // Its imported field accessor owns the runtime cctor guard.
                    HandleKind.TypeSpecification => reader.GetTypeSpecification((TypeSpecificationHandle)mr.Parent)
                        .DecodeSignature(SigProvider, method.Context).Class,
                    HandleKind.TypeDefinition => GetClass(module, (TypeDefinitionHandle)mr.Parent),
                    HandleKind.TypeReference => ResolveTypeRef(module, (TypeReferenceHandle)mr.Parent) is { Kind: TypeKind.Class } t ? t.Class : null,
                    _ => null,
                };
            }
            default:
                return null;
        }
    }

    internal FieldInfo? ReflectionMissingValue { get; private set; }

    private ClassInfo ReflectionStaticFieldOwner(ClassInfo owner, string name)
    {
        if (owner.Module.AssemblyName is not ("System.Private.CoreLib" or "mscorlib")
            || (owner.FullName, name) is not (("System.Type", "Missing") or ("System.Reflection.Missing", "Value")))
            return owner;
        return ReflectionMissingOwner();
    }

    private ClassInfo ReflectionMissingOwner()
    {
        if (ReflectionMissingValue is null)
        {
            if (!TypeIndex().TryGetValue(("System.Reflection", "Missing"), out var candidates))
                throw new NotSupportedException("Type.Missing requires the loaded Missing.Value definition.");
            foreach (var (mod, definition) in candidates)
            {
                if (mod.AssemblyName is not ("System.Private.CoreLib" or "mscorlib"))
                    continue;
                var missing = GetClass(mod, definition);
                EnsureCompleted(missing);
                ReflectionMissingValue = missing.Fields.FirstOrDefault(f => f.IsStatic && f.Name == "Value")
                    ?? throw new NotSupportedException("Missing.Value has no static field in the loaded CoreLib.");
                break;
            }
        }
        return ReflectionMissingValue?.DeclaringClass
            ?? throw new NotSupportedException("Type.Missing requires the loaded Missing.Value definition.");
    }

    /// <summary>The loaded declaring class of a call or method-pointer token whose
    /// invocation is a type-initializer trigger (ECMA-335 II.10.5.3.1), before any
    /// intrinsic or bounded route cuts its MethodInfo edge: a static method, an instance
    /// constructor (a base-constructor call, a struct constructor on a local) or any
    /// instance method of a value type. Null for every other token. A precise-init cctor
    /// is a first-use edge even when emission replaces the method body and returns before
    /// the ordinary managed-call path. Any other instance call decodes its parent only for
    /// a value-type instantiation. The interface a <paramref name="constrainedCall"/> to a
    /// static member names is not a trigger: only the body that runs triggers its type,
    /// and reaching that body (<see cref="ReachStaticVirtualImpl"/>, or the interface's
    /// default body) reaches its initializer.</summary>
    private ClassInfo? ResolveInitializerTriggerClass(Module module, EntityHandle handle, GenericContext ctx,
        bool constrainedCall)
    {
        var reader = module.Reader;
        if (handle.Kind == HandleKind.MethodSpecification)
            return ResolveInitializerTriggerClass(module,
                reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method, ctx, constrainedCall);
        ClassInfo? cls;
        bool isStatic, isCtor;
        if (handle.Kind == HandleKind.MethodDefinition)
        {
            var md = reader.GetMethodDefinition((MethodDefinitionHandle)handle);
            isStatic = (md.Attributes & MethodAttributes.Static) != 0;
            isCtor = !isStatic && reader.StringComparer.Equals(md.Name, ".ctor");
            var decl = md.GetDeclaringType();
            cls = module.ClassMap.TryGetValue(decl, out var mapped) ? mapped
                : _currentScan?.DeclaringClass is { } current
                    && current.Module == module && current.Handle == decl ? current
                : null;
        }
        else if (handle.Kind == HandleKind.MemberReference)
        {
            var mr = reader.GetMemberReference((MemberReferenceHandle)handle);
            isStatic = !reader.GetBlobReader(mr.Signature).ReadSignatureHeader().IsInstance;
            isCtor = !isStatic && reader.StringComparer.Equals(mr.Name, ".ctor");
            if (!isStatic && !isCtor && mr.Parent.Kind == HandleKind.TypeSpecification
                && !IsValueTypeInstantiation(reader, (TypeSpecificationHandle)mr.Parent))
                return null;
            cls = mr.Parent.Kind switch
            {
                HandleKind.TypeSpecification => reader.GetTypeSpecification((TypeSpecificationHandle)mr.Parent)
                    .DecodeSignature(SigProvider, ctx).Class,
                HandleKind.TypeDefinition => module.ClassMap.TryGetValue(
                    (TypeDefinitionHandle)mr.Parent, out var mapped) ? mapped
                    : _currentScan?.DeclaringClass is { } current
                        && current.Module == module && current.Handle == (TypeDefinitionHandle)mr.Parent
                            ? current : null,
                HandleKind.TypeReference => ResolveTypeRef(module, (TypeReferenceHandle)mr.Parent)?.Class,
                _ => null,
            };
        }
        else
        {
            return null;
        }
        if (cls is null || isCtor)
            return cls;
        if (isStatic)
            return constrainedCall && cls.IsInterface ? null : cls;
        return EnsureShape(cls).IsValueType ? cls : null;
    }

    /// <summary>Whether a TypeSpec blob is a generic instantiation of a value type, read
    /// from its first two bytes without decoding the instantiation.</summary>
    internal static bool IsValueTypeInstantiation(MetadataReader reader, TypeSpecificationHandle handle)
    {
        var blob = reader.GetBlobReader(reader.GetTypeSpecification(handle).Signature);
        return blob.Length >= 2 && blob.ReadByte() == (byte)SignatureTypeCode.GenericTypeInstance
            && blob.ReadByte() == (byte)SignatureTypeKind.ValueType;
    }

    /// <summary>Resolves a type token seen during the reachability scan (the
    /// <c>constrained.</c> prefix operand): a TypeDef/TypeSpec/TypeRef to a
    /// TypeDesc, or null when it doesn't resolve to a loaded type.</summary>
    private TypeDesc? ResolveTypeTokenForScan(Module module, EntityHandle handle, GenericContext ctx) => handle.Kind switch
    {
        HandleKind.TypeDefinition => GetTypeDescForDefinition(module, (TypeDefinitionHandle)handle),
        HandleKind.TypeSpecification =>
            module.Reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(SigProvider, ctx),
        HandleKind.TypeReference => ResolveTypeRef(module, (TypeReferenceHandle)handle),
        _ => null,
    };

    /// <summary>Reaches a value-type (struct) key's equality overrides — its
    /// GetHashCode and its typed <c>IEquatable&lt;T&gt;.Equals(T)</c> (or, failing
    /// that, the Object-virtual <c>Equals(object)</c>) — so they are transpiled and
    /// available to the EqualityHashExpr/EqualityEqualsExpr emit for a struct used as
    /// a HashSet/Dictionary key. A no-op for non-struct, enum, or override-less key
    /// types (those use the inline primitive/reference paths).
    ///
    /// <paramref name="includeHash"/> is false for a use site that only ever compares —
    /// an array/span element scan — where reaching GetHashCode would pull a body the
    /// program never calls.</summary>
    private void ReachValueKeyEquality(TypeDesc keyType, bool includeHash = true)
    {
        // Reference equality may enter Object.Equals or the exact
        // IEquatable<T> slot selected by EqualityComparer<T>.Default.
        if (MethodCompiler.IsReferenceKeyType(keyType))
        {
            NoteObjectEqualityDispatch();
            if (EquatableInterfaceOf(keyType) is { } itf)
            {
                itf.EnsureMembers();
                foreach (var slot in itf.Methods)
                    if (!slot.IsStatic)
                        ReachUsedVirtual(slot);
            }
        }
        if (keyType is not { Kind: TypeKind.Class, Class: { IsValueType: true, IsEnum: false } sc })
            return;
        // An intrinsic value type has no transpilable body to reach: the emit side
        // compares it inline (IntrinsicValueTypeFn / IntrinsicPointerValueType), and
        // reaching its Equals would name a body the emitter never defines (both
        // intrinsic tests, per AGENTS.md).
        if (CoreIntrinsics.IsIntrinsicType(sc.FullName) || sc.IntrinsicCppName is not null)
            return;
        if (includeHash && EffectiveGetHashCode(sc) is { } gh)
            ReachEntered(gh);
        if (NullableUnderlying(keyType) is { } underlying)
        {
            ReachValueKeyEquality(underlying, includeHash: false);
            return;
        }
        if (EffectiveTypedEquals(sc) is { } teq)
            ReachEntered(teq);
        else if (EffectiveEquals(sc) is { } oeq)
            ReachEntered(oeq);
        // A struct that overrides NEITHER — KeyValuePair<K,V>, a plain user struct, the
        // Asn1 family — is what ValueType.Equals/GetHashCode answer for, and those are
        // QCall externs (docs: AGENTS.md "BCL coverage"). Mint the field walk instead.
        // Hash and equality are asked for independently: a struct may override one and
        // not the other, and an element scan asks for equality alone.
        ReachSynthesizedValueEquality(sc,
            includeHash: includeHash && EffectiveGetHashCode(sc) is null,
            includeEquals: EffectiveTypedEquals(sc) is null && EffectiveEquals(sc) is null);
    }

    /// <summary>The closed <c>IEquatable&lt;T&gt;</c> a class or interface T has, its own or
    /// inherited, whose Equals is what <c>EqualityComparer&lt;T&gt;.Default</c> runs. Null for
    /// a T compared by Equals(object): IEquatable is invariant, so another instantiation
    /// does not count.</summary>
    internal ClassInfo? EquatableInterfaceOf(TypeDesc t)
    {
        if (t is { Kind: TypeKind.Class, Class: { IsValueType: false } c })
            foreach (var itf in GetInterfaceClosure(c).Ordered)
                if (GenericDefFullName(itf) == "System.IEquatable"
                    && itf.Context.TypeArgs is [{ Kind: TypeKind.Class, Class: { } arg }]
                    && arg == c)
                    return itf;
        return null;
    }

    // ---- synthesized structural equality/hash for a value type that overrides neither ----

    /// <summary>Whether the program ever hands a boxed value to
    /// <c>dn2cpp_object_equals</c>/<c>_gethashcode</c> — an <c>object</c>-typed
    /// comparison, an <c>object</c>/reference key, or an <c>Object::Equals</c>/
    /// <c>GetHashCode</c> call site. A boxed struct's structural equality reaches the
    /// runtime helpers through the type-info slots and nowhere else, so a program that
    /// never calls them cannot observe those slots and must not pay for them: hello world
    /// grows by zero bytes. The used-slot model of <see cref="_usedVirtualDecls"/>, for the
    /// one virtual whose declaring type is intrinsic and therefore has no slot to mark.
    /// </summary>
    private bool _objectEqualityDispatched;
    private bool _nonGenericArrayEqualityDispatched;
    /// <summary>Records an emit site that will lower to <c>dn2cpp_object_equals</c> /
    /// <c>dn2cpp_object_gethashcode</c>. Called from the reachability scan (never from
    /// emission — the wiring it drives is decided before a single body compiles).</summary>
    private void NoteObjectEqualityDispatch() => _objectEqualityDispatched = true;

    /// <summary>Whether an <c>ldvirtftn</c> token names an Object-rooted Equals or
    /// GetHashCode (<see cref="CoreIntrinsics.ScObjectEqualityDispatch"/>), from raw
    /// metadata names alone; the name is tested before the parent is composed.</summary>
    private bool IsObjectEqualityFtn(Module module, EntityHandle handle)
    {
        var reader = module.Reader;
        switch (handle.Kind)
        {
            case HandleKind.MemberReference:
            {
                var mrh = (MemberReferenceHandle)handle;
                string name = reader.GetString(reader.GetMemberReference(mrh).Name);
                return CoreIntrinsics.IsObjectEqualityMemberName(name)
                    && CoreIntrinsics.ScObjectEqualityDispatch.Matches(MemberRefParentTypeName(module, mrh), name);
            }
            case HandleKind.MethodDefinition:
            {
                var mdh = (MethodDefinitionHandle)handle;
                string name = reader.GetString(reader.GetMethodDefinition(mdh).Name);
                return CoreIntrinsics.IsObjectEqualityMemberName(name)
                    && CoreIntrinsics.ScObjectEqualityDispatch.Matches(MethodDefParentTypeName(module, mdh), name);
            }
            default:
                return false;
        }
    }

    /// <summary>Minted structural bodies in mint order — the emitter's synthesis round
    /// reads this (a synthetic is not in its class's <c>Methods</c>, so the body walk
    /// cannot see it). Mint order is reach order, which is deterministic; the emitter
    /// sorts anyway.</summary>
    private readonly List<MethodInfo> _synthesizedValueBodies = new();
    internal IReadOnlyList<MethodInfo> SynthesizedValueBodies => _synthesizedValueBodies;

    private readonly Dictionary<ClassInfo, MethodInfo?> _synthValueEquals = new();
    private readonly Dictionary<ClassInfo, MethodInfo?> _synthValueHash = new();

    /// <summary>The instance fields a structural walk compares/hashes: the declared,
    /// non-static, non-literal ones (a value type's base is System.ValueType, which has
    /// none).</summary>
    internal static IEnumerable<FieldInfo> StructuralFields(ClassInfo c) =>
        c.Fields.Where(f => !f.IsStatic && !f.IsLiteral);

    // Layout is owned by the C++ emitter, not the comparer. A field walk is
    // valid whenever the value has managed storage and each field has a lowering.
    private static bool SynthesizableShape(ClassInfo c) =>
        c.IsValueType && !c.IsEnum && !c.IsByRefLike
        && !CoreIntrinsics.IsIntrinsicType(c.FullName) && c.IntrinsicCppName is null
        && !ContainsCanonPlaceholder(c);

    // Primitive-only folds have no user code or runtime reference dispatch to
    // observe. Keep their distribution without hashing the rest of a complex
    // struct after .NET's selected field (which could throw or run user code).
    internal static bool FoldAllStructuralHashes(ClassInfo c) =>
        StructuralFields(c).All(f => f.Type switch
        {
            { Kind: TypeKind.Pointer } or { Kind: TypeKind.Class, Class.IsEnum: true } => true,
            { Kind: TypeKind.Primitive } t => !t.IsObject && !t.IsString,
            _ => false,
        });

    // Only a null reference is skipped. A Nullable<T> field is a selected
    // value even when boxing it produces null, contributing zero in that case.
    internal static bool CanSkipStructuralHashField(TypeDesc t) =>
        t.IsString || MethodCompiler.IsReferenceKeyType(t);

    internal IEnumerable<FieldInfo> StructuralHashFields(ClassInfo c)
    {
        bool fold = FoldAllStructuralHashes(c);
        foreach (var field in StructuralFields(c))
        {
            yield return field;
            if (!fold && !CanSkipStructuralHashField(field.Type))
                yield break;
        }
    }

    internal static bool UsesStructuralValueIntrinsic(TypeDesc t) =>
        MethodCompiler.IntrinsicValueTypeFn(t) is not null
        || MethodCompiler.IsCancellationTokenValue(t) || MethodCompiler.IsGCHandleValue(t)
        || CoreIntrinsics.IsVectorValueType(t)
        || MethodCompiler.IntrinsicPointerValueType(t) is not null;

    // The two abstract roots System.Enum / System.ValueType need no carve-out here, and
    // the invariant that keeps it that way lives one level up: BOTH are modeled as
    // reference types (ClassInfo.IsValueType false — see the System.Enum arm of the
    // base-type scan in Compilation.cs, and ValueType's own base, Object), so every
    // `IsValueType: true` pattern in this file already excludes them. Undo that model
    // and a field walk over either becomes silently meaningless: a slot declared Enum
    // holds a reference to some concrete enum, and the emitted t_System_Enum is an
    // empty shell whose walk would call every value equal.

    /// <summary>The U of a closed <c>Nullable&lt;U&gt;</c>, else null. The one type whose
    /// BOX is not a box of itself: the CLR turns a <c>Nullable&lt;U&gt;</c> into null or a
    /// box of U, so every path that reasons about "what does boxing this field produce"
    /// has to unwrap it first (the <c>box</c>/<c>unbox.any</c> opcodes already do — see
    /// MethodCompiler.NullableLayout).</summary>
    internal TypeDesc? NullableUnderlying(TypeDesc t) =>
        t is { Kind: TypeKind.Class, Class: { } cls }
        && GenericDefFullName(cls) == "System.Nullable"
        && cls.Context.TypeArgs.Length == 1
            ? cls.Context.TypeArgs[0]
            : null;

    /// <summary>Whether every instance field of <paramref name="c"/> has a comparison
    /// (<paramref name="hash"/> false) or a hash (true) the emit can build. Recurses into
    /// struct fields; <paramref name="visiting"/> only guards the walk (the CLR forbids a
    /// cyclic struct graph outright).</summary>
    private bool CanSynthesizeValueEquality(ClassInfo c, bool hash, HashSet<ClassInfo> visiting)
    {
        if (!SynthesizableShape(c))
            return false;
        // Both public defaults throw after their entry checks, without reading elements.
        if (c.InlineArrayLength > 0)
            return true;
        if (!visiting.Add(c))
            return true;
        try
        {
            foreach (var f in hash ? StructuralHashFields(c) : StructuralFields(c))
            {
                // ByValArray is inline in the emitted layout, not a managed array
                // reference; there is no CLR field identity to compare or hash.
                if (f.ByValArraySize >= 0 || (c.IsExplicitLayout && f.ExplicitOffset < 0))
                    return false;
                if (!CanCompareStructuralField(f.Type, hash, visiting))
                    return false;
            }
            return true;
        }
        finally
        {
            visiting.Remove(c);
        }
    }

    /// <summary>Whether one field's type has a structural comparison/hash.
    ///
    /// <para>A struct field is the subtle arm, and it is the whole reason this is a
    /// separate function from the key-path builder (MethodCompiler.TryEqualityEqualsLValue):
    /// <c>ValueType.Equals</c> boxes each field and calls the <b>Object-virtual</b>
    /// <c>Equals(object)</c>, which for a struct that only implements
    /// <c>IEquatable&lt;T&gt;</c> lands back in <c>ValueType.Equals</c> — the typed
    /// <c>Equals(T)</c> is never called. So the test here is the Object-virtual override or
    /// the field's own synthesized walk, and never the typed one.</para></summary>
    private bool CanCompareStructuralField(TypeDesc t, bool hash, HashSet<ClassInfo> visiting)
    {
        // A Nullable<U> field is boxed by the CLR as null-or-a-box-of-U — never as a box of
        // Nullable<U> — so the walk compares/hashes U, and it is U that has to be walkable.
        if (NullableUnderlying(t) is { } nu)
            return CanCompareStructuralField(nu, hash, visiting);
        // Data and function pointer fields compare addresses, never pointees.
        if (t.Kind == TypeKind.Pointer)
            return true;
        if (t.IsString)
            return true;
        if (t.Kind == TypeKind.Primitive && !t.IsObject)
            return t.Primitive is not (PrimitiveTypeCode.Void or PrimitiveTypeCode.TypedReference);
        if (t is { Kind: TypeKind.Class, Class.IsEnum: true })
            return true;
        // object / a class / an external reference / an array: the runtime object helpers,
        // which dispatch a wired override and otherwise answer reference equality — exactly
        // what a boxed field reaches in .NET.
        if (MethodCompiler.IsReferenceKeyType(t))
            return true;
        if (UsesStructuralValueIntrinsic(t))
            return true;
        if (t is { Kind: TypeKind.Class, Class: { IsValueType: true, IsEnum: false } fc })
        {
            if ((hash ? EffectiveGetHashCode(fc) : EffectiveEquals(fc)) is not null)
                return true;
            // CoreCLR recurses into a nested value's fields for its default hash
            // instead of calling the public InlineArray.GetHashCode entry.
            if (hash && fc.InlineArrayLength > 0)
                return StructuralFields(fc).All(f => CanCompareStructuralField(f.Type, hash, visiting));
            return CanSynthesizeValueEquality(fc, hash, visiting);
        }
        // No field value can be read for a byref, TypedReference or unresolved placeholder.
        return false;
    }

    /// <summary>The typed default equality body, taking two addresses so a boxed
    /// entry can read both operands a field at a time even across user calls.
    /// Null when the shape or a field carves it out. Reach-phase only: minting reads field types, and a
    /// field-type read is a decode that appends to <see cref="Classes"/> (AGENTS.md).
    ///
    /// <para><b>Not</b> gated on the typed <c>Equals(T)</c> existing: a struct that
    /// implements only <c>IEquatable&lt;T&gt;</c> still runs the field walk when something
    /// boxes it, so the walk must exist for it too. The key path is what prefers the typed
    /// override, and it asks for it separately.</para></summary>
    internal MethodInfo? SynthesizedValueEquals(ClassInfo c)
    {
        if (_synthValueEquals.TryGetValue(c, out var cached))
            return cached;
        MethodInfo? m = EffectiveEquals(c) is null
            && CanSynthesizeValueEquality(c, hash: false, new HashSet<ClassInfo>())
                ? MintValueBody(c, "Equals", "__vteq",
                    TypeDesc.MakePrimitive(PrimitiveTypeCode.Boolean),
                    ImmutableArray.Create(TypeDesc.MakeByRef(TypeDesc.MakeClass(c))))
                : null;
        _synthValueEquals[c] = m;
        return m;
    }

    /// <summary>The minted <c>GetHashCode()</c> of a value type with no override — the
    /// twin of <see cref="SynthesizedValueEquals"/>, and independent of it (a struct may
    /// override one and not the other).</summary>
    internal MethodInfo? SynthesizedValueHash(ClassInfo c)
    {
        if (_synthValueHash.TryGetValue(c, out var cached))
            return cached;
        MethodInfo? m = EffectiveGetHashCode(c) is null
            && CanSynthesizeValueEquality(c, hash: true, new HashSet<ClassInfo>())
                ? MintValueBody(c, "GetHashCode", "__vthash",
                    TypeDesc.MakePrimitive(PrimitiveTypeCode.Int32), ImmutableArray<TypeDesc>.Empty)
                : null;
        _synthValueHash[c] = m;
        return m;
    }

    /// <summary>The reached synthesized equality of a value type, as a pure lookup — no
    /// mint, no field-type decode. What emission asks: by then reachability has decided
    /// which structs get a walk, and a struct it did not mint one for has no symbol to
    /// call. (The emit and reach sites are paired — every builder arm has a reach hook —
    /// so a null here means the pair drifted, and the caller's loud NotSupported is the
    /// right answer.)</summary>
    internal MethodInfo? ReachedSynthesizedValueEquals(ClassInfo c) =>
        _synthValueEquals.TryGetValue(c, out var m) && m is not null && Reachable.Contains(m) ? m : null;

    /// <summary>The reached synthesized hash of a value type — see
    /// <see cref="ReachedSynthesizedValueEquals"/>.</summary>
    internal MethodInfo? ReachedSynthesizedValueHash(ClassInfo c) =>
        _synthValueHash.TryGetValue(c, out var m) && m is not null && Reachable.Contains(m) ? m : null;

    private readonly Dictionary<ClassInfo, MethodInfo?> _baseValueEquals = new();
    private readonly Dictionary<ClassInfo, MethodInfo?> _baseValueHash = new();

    /// <summary>The field walk a non-virtual <c>ValueType::Equals(object)</c> or
    /// <c>GetHashCode()</c> call in one of <paramref name="c"/>'s own methods runs — the
    /// <c>base.Equals(o)</c> of an override, which must not dispatch back into it. The
    /// same walk <see cref="SynthesizedValueEquals"/> / <see cref="SynthesizedValueHash"/>
    /// mint for a struct that does not override the member; one that does gets its own
    /// body under a distinct suffix, kept out of the type-info slots and the key paths the
    /// override owns. Null when a field carves the walk out. Reach-phase only, like the
    /// mint it may run.</summary>
    private MethodInfo? BaseValueBody(ClassInfo c, bool hash)
    {
        var cache = hash ? _baseValueHash : _baseValueEquals;
        if (cache.TryGetValue(c, out var cached))
            return cached;
        MethodInfo? m;
        if ((hash ? EffectiveGetHashCode(c) : EffectiveEquals(c)) is null)
            m = hash ? SynthesizedValueHash(c) : SynthesizedValueEquals(c);
        else if (!CanSynthesizeValueEquality(c, hash, new HashSet<ClassInfo>()))
            m = null;
        else if (hash)
            m = MintValueBody(c, "GetHashCode", "__vtbasehash",
                TypeDesc.MakePrimitive(PrimitiveTypeCode.Int32), ImmutableArray<TypeDesc>.Empty);
        else
            m = MintValueBody(c, "Equals", "__vtbaseeq",
                TypeDesc.MakePrimitive(PrimitiveTypeCode.Boolean), ImmutableArray.Create(TypeDesc.MakeByRef(TypeDesc.MakeClass(c))));
        cache[c] = m;
        return m;
    }

    /// <summary>The reached body of <see cref="BaseValueBody"/>, as a pure lookup — what
    /// the emit of the non-virtual call asks.</summary>
    internal MethodInfo? ReachedBaseValueBody(ClassInfo c, bool hash) =>
        (hash ? _baseValueHash : _baseValueEquals).TryGetValue(c, out var m)
            && m is not null && Reachable.Contains(m) ? m : null;

    /// <summary>Reaches <see cref="BaseValueBody"/> and what its field walk calls, for a
    /// non-virtual <c>ValueType::<paramref name="name"/></c> call in a body of
    /// <paramref name="c"/>. A value type's own method is the only place C# emits one: its
    /// base call boxes <c>this</c>.</summary>
    private void ReachBaseValueCall(ClassInfo c, string name)
    {
        if (name is not ("Equals" or "GetHashCode")
            || c is not { IsValueType: true, IsEnum: false }
            || CoreIntrinsics.IsIntrinsicType(c.FullName) || c.IntrinsicCppName is not null)
            return;
        bool hash = name == "GetHashCode";
        if (BaseValueBody(c, hash) is { } b && AddReachable(b))
            ReachStructuralFields(c, hash);
    }

    private MethodInfo MintValueBody(ClassInfo c, string name, string suffix,
        TypeDesc returnType, ImmutableArray<TypeDesc> parameterTypes)
    {
        var m = new MethodInfo
        {
            DeclaringClass = c,
            Name = name,
            Handle = default,     // no metadata row: nothing reads a MethodBody for it
            Module = c.Module,
            Attributes = MethodAttributes.Public,
            IsSynthetic = true,
            // The suffix is what tells the two apart in CppName and in the total order
            // (MethodInfo.CompareByOrder tie-breaks on it, and both share row 0).
            NameSuffix = suffix,
            Signature = new MethodSignature<TypeDesc>(default, returnType,
                requiredParameterCount: parameterTypes.Length, genericParameterCount: 0,
                parameterTypes),
        };
        _synthesizedValueBodies.Add(m);
        return m;
    }

    /// <summary>Reaches a value type's synthesized structural bodies and, recursively,
    /// everything the field walk will call. A synthesized body has no IL for
    /// <see cref="ScanBodyForGenerics"/> to read, so this IS its edge set — miss an edge
    /// and the generated C++ names a function nothing defines.</summary>
    private void ReachSynthesizedValueEquality(ClassInfo c, bool includeHash, bool includeEquals = true)
    {
        if (includeEquals && SynthesizedValueEquals(c) is { } eq && AddReachable(eq))
            ReachStructuralFields(c, hash: false);
        if (includeHash && SynthesizedValueHash(c) is { } gh && AddReachable(gh))
            ReachStructuralFields(c, hash: true);
    }

    private void ReachStructuralFields(ClassInfo owner, bool hash)
    {
        if (owner.InlineArrayLength > 0) return;
        foreach (var field in hash ? StructuralHashFields(owner) : StructuralFields(owner))
            ReachStructuralField(field.Type, hash);
    }

    private void ReachStructuralField(TypeDesc t, bool hash)
    {
        if (NullableUnderlying(t) is { } nu)
        {
            ReachStructuralField(nu, hash);   // the box a Nullable<U> makes is a box of U
            return;
        }
        if (MethodCompiler.IsReferenceKeyType(t))
        {
            // Object/interface fields can contain boxes even when the only call
            // to their Object virtual comes from this synthesized walk.
            if (t.IsObject || t is { Kind: TypeKind.Class, Class: { IsInterface: true } }
                || t.Class?.FullName is "System.ValueType" or "System.Enum")
                NoteObjectEqualityDispatch();
            return;
        }
        if (t is not { Kind: TypeKind.Class, Class: { IsValueType: true, IsEnum: false } fc }
            || UsesStructuralValueIntrinsic(t))
            return;
        if ((hash ? EffectiveGetHashCode(fc) : EffectiveEquals(fc)) is { } impl)
        {
            if (!hash)
                ReachValueBox(fc);   // the Object.Equals parameter takes a real box
            ReachEntered(impl);
        }
        else if (hash && fc.InlineArrayLength > 0)
        {
            foreach (var field in StructuralFields(fc))
                ReachStructuralField(field.Type, hash);
        }
        else
            ReachSynthesizedValueEquality(fc, includeHash: hash, includeEquals: !hash);
    }

    private readonly HashSet<ClassInfo> _boxedToStringCandidates = new();
    private bool _boxedToStringUsed;

    private void ReachValueBox(ClassInfo c)
    {
        ReachAllocatedType(c);
        if (c.IsEnum || c.IsByRefLike || ContainsCanonPlaceholder(c) || ContainsGenericVar(c)
            || CoreIntrinsics.RuntimeOwnsTypeInfo(c))
            return;

        // A lowered producer need not leave a reachable ctor or signature.
        // Boxing still requires the exact handle and the payload's real layout.
        if (c.IntrinsicCppName is not null)
        {
            NoteTypeIdentityClosure(TypeDesc.MakeClass(c), keepSeed: false);
            return;
        }
        NoteForceEmit(c);

        // A runtime-shaped payload cannot enter CoreLib's managed field layout.
        // For a real managed layout, reach its override only when object dispatch
        // can actually enter the box.
        if (!CoreIntrinsics.IsIntrinsicType(c.FullName) && !IsRuntimeFormattedPrimitive(c)
            && _boxedToStringCandidates.Add(c) && _boxedToStringUsed
            && EffectiveToString(c) is { } toString)
            Reach(toString);
    }

    private void NoteBoxedToStringDispatch()
    {
        _boxedToStringUsed = true;
        foreach (var c in _boxedToStringCandidates.OrderBy(c => c.CppName, StringComparer.Ordinal))
            if (EffectiveToString(c) is { } toString)
                Reach(toString);
    }

    private bool IsObjectToStringTarget(Module module, EntityHandle handle)
    {
        var reader = module.Reader;
        BlobHandle signature;
        string? owner;
        if (handle.Kind == HandleKind.MemberReference)
        {
            var mr = reader.GetMemberReference((MemberReferenceHandle)handle);
            if (!reader.StringComparer.Equals(mr.Name, "ToString"))
                return false;
            owner = MemberRefParentTypeName(module, (MemberReferenceHandle)handle);
            signature = mr.Signature;
        }
        else if (handle.Kind == HandleKind.MethodDefinition)
        {
            var md = reader.GetMethodDefinition((MethodDefinitionHandle)handle);
            if (!reader.StringComparer.Equals(md.Name, "ToString"))
                return false;
            owner = MethodDefParentTypeName(module, (MethodDefinitionHandle)handle);
            signature = md.Signature;
        }
        else
            return false;
        if (owner is not ("System.Object" or "System.ValueType"))
            return false;
        var blob = reader.GetBlobReader(signature);
        return blob.RemainingBytes == 3 && blob.ReadByte() == 0x20 && blob.ReadByte() == 0
            && blob.ReadByte() == (byte)SignatureTypeCode.String;
    }

    /// <summary>Wires the structural equality of every BOXED value type that overrides
    /// neither <c>Equals(object)</c> nor <c>GetHashCode</c> — the used×allocated cross
    /// product for the one virtual pair whose declaring type (System.ValueType) is
    /// intrinsic and therefore owns no slot to mark used.
    ///
    /// <para>Without it, <c>object o = kvp; o.Equals(other)</c> is not a gap but a silent
    /// wrong answer: <c>dn2cpp_object_equals</c> answers a null <c>equals</c> slot with
    /// reference equality, and two boxes of the same value are two allocations, so it
    /// returns false — and <c>dn2cpp_object_gethashcode</c> returns an address-derived
    /// hash.</para>
    ///
    /// <para>Both halves of the gate are load-bearing: boxed, so the helpers can reach it
    /// at all (<see cref="IsAllocated"/> of a value type records a box from IL or
    /// reflection); and object-equality dispatched, so a program
    /// that never compares two objects pays nothing. Returns whether anything new was
    /// reached — a fresh box can appear in the drain it triggers.</para></summary>
    internal bool ReachBoxedValueEquality()
    {
        if (!_objectEqualityDispatched)
            return false;
        int before = Reachable.Count;
        int end = _allocatedTypeOrder.Count;
        while (_boxedEqualityCursor < end)
        {
            var c = _allocatedTypeOrder[_boxedEqualityCursor++];
            if (!c.IsValueType)
                continue;
            _boxedEqualityVisits++;
            // Planning placeholders describe bodies, never the exact type of a box.
            if (ContainsCanonPlaceholder(c) || ContainsGenericVar(c))
                continue;
            if (!CoreIntrinsics.IsIntrinsicType(c.FullName) && c.IntrinsicCppName is null
                && !CoreIntrinsics.RuntimeOwnsTypeInfo(c)
                && (IsUserModule(c.Module) || !HoldsUncomparableIntrinsic(c)))
            {
                if (EffectiveEquals(c) is { } eq)
                    Reach(eq);
                if (EffectiveGetHashCode(c) is { } gh)
                    Reach(gh);
            }
            ReachSynthesizedValueEquality(c, includeHash: true);
        }
        return Reachable.Count != before;
    }

    /// <summary>A non-generic Array search boxes value elements through GetValue and
    /// invokes their Object-virtual Equals, including when the sought value is null.
    /// These boxes have no IL box opcode to mark their implementations reachable.</summary>
    internal bool ReachNonGenericArrayElementEquality()
    {
        if (!_nonGenericArrayEqualityDispatched)
            return false;
        int before = Reachable.Count;
        // The runtime Array operand can select a value array from newarr or a
        // runtime Type factory, or a boxed value stored in an object[] array.
        var candidates = new HashSet<ClassInfo>();
        foreach (var element in ArraySearchEqualityElements().ToList())
        {
            var boxedElement = NullableUnderlying(element) ?? element;
            if (boxedElement is { Kind: TypeKind.Class, Class: { } c }
                && c.EnsureMembers().IsValueType && !c.IsByRefLike)
                candidates.Add(c);
        }
        foreach (var c in candidates.ToList())
        {
            // Native invocation lists never allocate CoreCLR Wrapper arrays. Explicitly
            // rooted Wrapper methods still use their ordinary managed bodies.
            if (CoreIntrinsics.IsIntrinsicType(c.FullName) || c.IntrinsicCppName is not null
                || CoreIntrinsics.RuntimeOwnsTypeInfo(c) || CoreIntrinsics.IsDelegateStorage(c))
                continue;
            if (ContainsCanonPlaceholder(c) || ContainsGenericVar(c))
                continue;
            var eq = EffectiveEquals(c);
            if (!IsUserModule(c.Module) && HoldsUncomparableIntrinsic(c, defaultWalk: eq is null))
                continue;
            if (eq is not null)
                ReachEntered(eq);
            else
                ReachSynthesizedValueEquality(c, includeHash: false);
            // Conservative candidates need not occur at a search site. A value
            // without an emitted body is rejected by the runtime search guard.
        }
        return Reachable.Count != before;
    }

    // A generated field operation can handle more intrinsic representations than
    // the real managed override on a wrapper (e.g. Nullable<GCHandle>.Equals).
    private bool HoldsUncomparableIntrinsic(ClassInfo c, bool defaultWalk = false)
    {
        if (defaultWalk && c.InlineArrayLength > 0)
            return false;
        foreach (var t in c.Context.TypeArgs)
        {
            if (t is not { Kind: TypeKind.Class, Class: { IsValueType: true } arg })
                continue;
            if ((CoreIntrinsics.IsIntrinsicType(arg.FullName) || arg.IntrinsicCppName is not null)
                && !(defaultWalk ? UsesStructuralValueIntrinsic(t)
                    : MethodCompiler.IntrinsicValueTypeFn(t) is not null
                    || MethodCompiler.IsCancellationTokenValue(t)
                    || MethodCompiler.IntrinsicPointerValueType(t) is not null))
                return true;
            if (arg.Context.TypeArgs.Length == 0)
                continue;
            bool nestedDefault = defaultWalk && (NullableUnderlying(t) is not null || EffectiveEquals(arg) is null);
            if (HoldsUncomparableIntrinsic(arg, nestedDefault))
                return true;
        }
        return false;
    }

    /// <summary>The bare method name a constrained callee token names — for the cheap
    /// pre-checks that must decide before decoding a full signature. Null for a token
    /// that is neither a MemberReference nor a MethodDefinition.</summary>
    private string? ConstrainedCalleeName(Module module, EntityHandle calleeHandle) =>
        calleeHandle.Kind switch
        {
            HandleKind.MemberReference =>
                module.Reader.GetString(module.Reader.GetMemberReference((MemberReferenceHandle)calleeHandle).Name),
            HandleKind.MethodDefinition =>
                module.Reader.GetString(module.Reader.GetMethodDefinition((MethodDefinitionHandle)calleeHandle).Name),
            _ => null,
        };

    /// <summary>Reaches a value type's implementation of a <c>constrained.</c> callvirt
    /// target — an interface slot, or an Object/ValueType-rooted virtual whose declaring
    /// type is intrinsic so the normal call edge is cut. Either way the emit side lowers
    /// the call to a DIRECT call on the struct's body, which must therefore be transpiled.
    ///
    /// <para>The order below mirrors the emit side's decision order: the typed
    /// IEquatable/IComparable devirtualization, then the cuts and boxed-dispatch wiring
    /// <c>TryEmitValueConstrained</c> claims, then the resolution
    /// <c>EmitConstrainedCall</c> makes. A step that ran early here and returned would
    /// reach a body emit never calls while leaving the one it does call
    /// untranspiled.</para></summary>
    private void ReachConstrainedImpl(Module module, EntityHandle calleeHandle, TypeDesc constrained, GenericContext ctx)
    {
        // A string receiver dispatches an interface member through String's runtime map,
        // which a shared body reaches through the map's canonical alias row, so wire it.
        if (constrained.IsString && calleeHandle.Kind == HandleKind.MemberReference
            && ResolveTypeTokenForScan(module,
                    module.Reader.GetMemberReference((MemberReferenceHandle)calleeHandle).Parent, ctx)
                is { Kind: TypeKind.Class, Class: { IsInterface: true } stringItf }
            && IsStringDispatchInterface(stringItf))
            NoteStringInterfaces();
        // A `constrained. System.Object callvirt IComparable<object>::CompareTo` is
        // emitted as dn2cpp_object_compare through the non-generic System.IComparable
        // (MethodCompiler.TryCompareLValue's Object arm), so lay that interface's
        // type-info down here. The canon placeholder is declined by that arm (kept a
        // per-instantiation body), so only genuine System.Object reaches this.
        if (constrained.IsObject && !constrained.IsCanonPlaceholder
            && ConstrainedCalleeName(module, calleeHandle) == "CompareTo")
            NoteNonGenericIComparableUsed();
        // A constrained call can be the first use of a generic specialization.
        // Its base type determines IsValueType during shape completion.
        if (constrained is not { Kind: TypeKind.Class, Class: { } c } || !EnsureShape(c).IsValueType)
            return;
        string name;
        MethodSignature<TypeDesc> sig;
        // The resolved callee, when the token yields one: what the shared resolution below
        // (ConstrainedImplOf) needs, and the only thing that can see an .override row or a
        // variance-compatible interface slot. A token that resolves to nothing keeps the
        // name+shape walk at the bottom.
        MethodInfo? resolvedCallee = null;
        switch (calleeHandle.Kind)
        {
            case HandleKind.MemberReference:
                var mr = module.Reader.GetMemberReference((MemberReferenceHandle)calleeHandle);
                name = module.Reader.GetString(mr.Name);
                sig = mr.DecodeMethodSignature(SigProvider, ctx);
                // An unresolvable member ref is not an error here — the name+shape walk at
                // the bottom still answers. The filter is what keeps InstantiationBound
                // (a NotSupportedException subclass) escaping.
                try { resolvedCallee = ResolveMemberRefMethod(module, (MemberReferenceHandle)calleeHandle, ctx); }
                catch (NotSupportedException e) when (!IsMustEscape(e)) { }
                // Typed interface slots bind by their closed instantiation, not by
                // whichever self-typed overload the struct also implements.
                if (mr.Parent.Kind == HandleKind.TypeSpecification
                    && ResolveTypeTokenForScan(module, mr.Parent, ctx) is
                        { Kind: TypeKind.Class, Class: { IsInterface: true } pi }
                    && pi.Context.TypeArgs.Length == 1
                    && (GenericDefFullName(pi), name) is ("System.IEquatable", "Equals")
                        or ("System.IComparable", "CompareTo"))
                {
                    if (resolvedCallee is not null)
                    {
                        if (ConstrainedImplOf(c, resolvedCallee) is { } typedBound)
                            ReachConstrainedBody(c, typedBound);
                        return;
                    }
                    if (pi.Context.TypeArgs[0] is { Kind: TypeKind.Class, Class: { } selfArg } && selfArg == c
                        && (name == "Equals" ? EffectiveTypedEquals(c) : EffectiveTypedCompareTo(c)) is { } typedSelf)
                    {
                        ReachConstrainedBody(c, typedSelf);
                        return;
                    }
                }
                break;
            case HandleKind.MethodDefinition:
                var md = module.Reader.GetMethodDefinition((MethodDefinitionHandle)calleeHandle);
                name = module.Reader.GetString(md.Name);
                sig = md.DecodeSignature(SigProvider, ctx);
                resolvedCallee = ResolveMethodHandle(module, calleeHandle, ctx);
                break;
            case HandleKind.MethodSpecification:
                // The name/shape walk cannot resolve a method instantiation.
                try { resolvedCallee = ResolveMethodSpec(module, (MethodSpecificationHandle)calleeHandle, ctx); }
                catch (NotSupportedException e) when (!IsMustEscape(e)) { }
                if (resolvedCallee is not null && ConstrainedImplOf(c, resolvedCallee) is { } specBound)
                    ReachConstrainedBody(c, specBound);
                return;
            default:
                return;
        }
        // A `constrained. <int> callvirt ISpanFormattable::TryFormat`
        // (a `{value:fmt}` interpolation hole lowered through DefaultInterpolatedString
        // Handler) is emitted inline via dn2cpp_try_format_int|uint_c (TryEmitValueConstrained),
        // so do NOT reach the integer primitive's real TryFormat body — it pulls in the whole
        // System.Number.TryFormat* subtree (the dominant remaining self-host cascade, reached
        // from SRM SignatureDecoder.CheckHeader via Byte.TryFormat). The concrete cut for the
        // direct (non-constrained) call lives in ResolveCallTarget.
        //
        // ONE predicate, shared with the emit route (TryEmitValueConstrained asks
        // CoreIntrinsics.LoweredIntegerTryFormat too) and with ReachVirtualImpl. No asker
        // restates the name set: a copy that drifted from this one would surface as an
        // undefined symbol at C++ LINK time, with no cause attached. The route is TOTAL
        // over the predicate, so a TryFormat overload shape the emitter does not model
        // throws loudly rather than falling through to a body this cut already deleted.
        if (CoreIntrinsics.CvIntegerTryFormat.Matches(c.FullName, name))
            return;
        // The enum analogue: `constrained. <enum> callvirt ISpanFormattable::TryFormat`,
        // out of a `{enumValue}` interpolation hole lowered through
        // DefaultInterpolatedStringHandler. Emit boxes the enum and formats it via
        // dn2cpp_enum_format + dn2cpp_string_try_copy_to_span (TryEmitValueConstrained), so
        // the real Enum.System.ISpanFormattable.TryFormat body — which reaches
        // TryFormatPrimitiveDefault -> GetEnumInfo -> GetEnumValuesAndNames (InternalCall) —
        // must not enter the tree. This is the CONSTRAINED mouth of the boxed-dispatch row
        // CoreIntrinsics.CvEnumTryFormat; it cannot be that row because the predicate is
        // non-pure (the token names the interface method "TryFormat" over an arbitrary enum
        // type name, so only IsEnum distinguishes it — see the row's doc). The same non-pure
        // test guards the emit route, so cut and route cannot drift.
        if (c.IsEnum && name == "TryFormat")
            return;
        // `constrained. <struct> callvirt object::Equals|GetHashCode` on a struct that
        // overrides neither: the emit boxes the receiver and dispatches through the runtime
        // helper (MethodCompiler's constrained arms), so the answer comes from the type-info
        // slot — which has to carry the structural walk, or the helper falls back to
        // reference equality / an identity hash and answers wrong. There is no `box` opcode
        // on this path, so nothing else marks the type boxed; wire it here.
        // (ToString needs nothing: an unwired tostring slot IS ValueType.ToString().)
        if (name is "Equals" or "GetHashCode" && !c.IsByRefLike
            && sig.ParameterTypes.Length == (name == "Equals" ? 1 : 0)
            && (name != "Equals" || sig.ParameterTypes[0].IsObject)
            && (name == "GetHashCode" ? EffectiveGetHashCode(c) : EffectiveEquals(c)) is null)
        {
            string? declaringType = resolvedCallee?.DeclaringClass.FullName
                ?? CallTargetTypeName(module, calleeHandle);
            if (declaringType is null && calleeHandle.Kind == HandleKind.MemberReference)
            {
                var parent = module.Reader.GetMemberReference((MemberReferenceHandle)calleeHandle).Parent;
                var type = ResolveTypeTokenForScan(module, parent, ctx);
                declaringType = type?.IsObject == true ? "System.Object" : type?.Class?.FullName;
            }
            if (declaringType is "System.Object" or "System.ValueType")
            {
                NoteObjectEqualityDispatch();
                ReachSynthesizedValueEquality(c,
                    includeHash: name == "GetHashCode", includeEquals: name == "Equals");
            }
        }
        // Past the cuts, the emitted call is a direct call to the body ConstrainedImplOf
        // picks (MethodCompiler.EmitConstrainedCall asks the same function), so reach that
        // one. INVARIANT: no canon-placeholder guard here — the emit side's value-type path
        // has none either, so a shared canonical body's `constrained.<Wrap<!T>> callvirt`
        // emits a direct call that only this edge reaches.
        if (resolvedCallee is not null && ConstrainedImplOf(c, resolvedCallee) is { } bound)
        {
            ReachConstrainedBody(c, bound);
            return;
        }
        // No resolved callee (or none bound): fall back to the name+shape walk, which can
        // still answer a MethodDefinition token or an unresolvable MemberRef.
        //
        // The same renderer the key itself is built from (MethodInfo.SigKey), rather than a
        // second copy of its format — the two have to agree exactly or every scan below misses.
        string key = name + AbiContract.SigShape(sig);
        for (var b = c; b is not null; b = b.BaseClass)
        {
            EnsureCompleted(b);
            // The emit side binds an explicit interface implementation first — its dotted
            // metadata name means the SigKey scan below can never see it. Mirror that here
            // or the bound body is never reached and the emitted call dangles
            // (Regex.ValueMatchEnumerator's `IDisposable.Dispose`). Matching by the
            // DECLARATION's SigKey is a superset of the emit side's exact-method probe (two
            // interfaces can declare the same name+shape), so reach every match:
            // over-reaching is safe, a dangling symbol is not.
            bool matched = false;
            foreach (var kv in b.ExplicitInterfaceImpls)
                if (kv.Key.Name == name && kv.Key.SigKey == key)
                {
                    Reach(kv.Value);
                    matched = true;
                }
            if (matched)
                return;
            if (b.Methods.FirstOrDefault(x => !x.IsStatic && x.Rva != 0
                    && x.Name == name && x.SigKey == key) is { } impl)
            {
                Reach(impl);
                return;
            }
        }
    }

    /// <summary>Reaches the body a constrained call on value type <paramref name="c"/>
    /// binds. An interface body runs on the box, which must carry a real interface
    /// table: the body's own interface calls dispatch through it.</summary>
    private void ReachConstrainedBody(ClassInfo c, MethodInfo body)
    {
        if (body.DeclaringClass.IsInterface)
            ReachAllocatedType(c);
        // Running a value type's own method triggers its precise-init initializer.
        else if (body.DeclaringClass == c && c is { IsBeforeFieldInit: false, IntrinsicCppName: null })
            ReachCctor(c);
        Reach(body);
    }

    /// <summary>Reaches the constrained type's <b>static</b> implementation of the
    /// static-abstract interface member <paramref name="target"/> (already resolved +
    /// substituted) invoked through <c>constrained. call</c> (generic math, Linq's
    /// IMinMaxCalc&lt;T&gt; Min/Max comparers, user static-virtual interfaces — on value
    /// types and concrete reference classes alike). The static analogue of
    /// <see cref="ReachConstrainedImpl"/>: the emit side resolves the call to the type's
    /// static impl (<see cref="ResolveStaticVirtualImpl"/>), so that impl must be transpiled
    /// or the generated call references an undeclared function.</summary>
    private void ReachStaticVirtualImpl(ClassInfo cls, MethodInfo target)
    {
        if (ResolveStaticVirtualImpl(cls, target, out _) is { } impl)
        {
            if (impl.DeclaringClass is { IsBeforeFieldInit: false, IntrinsicCppName: null } owner)
                ReachCctor(owner);
            Reach(impl);
        }
    }

    /// <summary>The remaining sub-word ReadBigEndian shortcut. Admitted endian
    /// owners retain their real default and TryRead bodies; other existing integer
    /// shapes still use the shared whole-call cut/lowering predicate.</summary>
    public bool IsInterceptedReadBigEndian(MethodInfo m) =>
        m.Name == "ReadBigEndian"
        && !CoreIntrinsics.IsBinaryIntegerEndianDefault(m)
        && m.DeclaringClass.IsInterface
        && m.DeclaringClass.Namespace.StartsWith("System.Numerics", StringComparison.Ordinal)
        && m.Signature.ReturnType is { Kind: TypeKind.Primitive } rt
        && CoreIntrinsics.IsIntegerPrimitiveCode(rt.Primitive)
        && m.Signature.ParameterTypes is
            [{ Kind: TypeKind.Class, Class: { } sc }, { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }]
        && GenericDefFullName(sc) is "System.ReadOnlySpan" or "System.Span";

    internal MethodInfo ReachLifetimeDisposeCore(string owner)
    {
        var cls = FindClassByFullName(owner)
            ?? throw new InvalidOperationException($"lifetime owner {owner} is not loaded");
        EnsureCompleted(cls);
        var method = cls.Methods.FirstOrDefault(m => !m.IsStatic && m.Name == "Dispose"
            && m.Signature.ReturnType.IsVoid
            && m.Signature.ParameterTypes is
                [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }])
            ?? throw new NotSupportedException($"{owner}.Dispose(bool) has no supported lifetime slot");
        Reach(method);
        ReachUsedVirtual(method);
        return method;
    }

    internal MethodInfo ReachLifetimeClose(string owner)
    {
        var cls = FindClassByFullName(owner)
            ?? throw new InvalidOperationException($"lifetime owner {owner} is not loaded");
        EnsureCompleted(cls);
        var method = cls.Methods.FirstOrDefault(m => !m.IsStatic && m.Name == "Close"
            && m.Signature.ReturnType.IsVoid && m.Signature.ParameterTypes.Length == 0)
            ?? throw new NotSupportedException($"{owner}.Close() has no supported lifetime slot");
        Reach(method);
        ReachUsedVirtual(method);
        return method;
    }

    /// <summary>Records that a virtual/interface slot is dispatched (some
    /// callvirt/ldvirtftn targets <paramref name="decl"/>) and reaches that slot's
    /// implementation in every already-allocated reference type.</summary>
    private void ReachUsedVirtual(MethodInfo decl)
    {
        if (!_usedVirtualDecls.Add(decl))
            return;
        // Casts and type tests need only the array relation, not the structural bodies.
        if (decl.DeclaringClass.IsInterface && IsArrayStructuralInterface(decl.DeclaringClass))
        {
            _structuralArrayDispatchUsed = true;
            NoteSharedArrayDispatch();
        }
        NoteDynamicDependencySource(decl.DeclaringClass, decl.Handle);
        if (CoreIntrinsics.RuntimeOverrideOf(decl) is { ReachedByDispatch: true }
            && RuntimeReflectionOverride(decl) is { } runtimeOverride)
        {
            NoteReferencedType(runtimeOverride.DeclaringClass);
            Reach(runtimeOverride);
        }
        RegisterVirtualDemand(decl);
        NoteRuntimeRaisedHeirs(decl.DeclaringClass);
        // Slot resolution can allocate types; their allocation path visits the used slots.
        foreach (var c in DispatchReceivers(decl.DeclaringClass))
            ReachVirtualImpl(c, decl);
        // String's interface map (when wired) dispatches like an allocated type,
        // but String never enters _allocatedRefTypes — cross its impls in here.
        ReachStringVirtualImpl(decl);
        // The boxed-enum map (when wired) likewise: System.Enum never enters
        // _allocatedRefTypes (boxes are minted under the concrete enum's own ti_),
        // so its interface impls cross in here too.
        ReachEnumVirtualImpl(decl);
    }

    /// <summary>The classes <see cref="NoteRuntimeRaisedHeirs"/> has already seen.</summary>
    private readonly HashSet<ClassInfo> _runtimeRaisedHeirOwners = new();

    /// <summary>The exception owners <see cref="ReachRuntimeRaisedHeirs"/> answers for at
    /// the next drain step, never inside the reach call that notes one: allocating a type
    /// adds to the allocated and used-virtual sets that call may be enumerating.</summary>
    private readonly Queue<ClassInfo> _pendingRuntimeRaisedOwners = new();

    /// <summary>The exception classes the runtime raises itself, loaded on first use.</summary>
    private List<ClassInfo>? _runtimeRaisedExceptions;

    /// <summary>Queues <paramref name="owner"/> for <see cref="ReachRuntimeRaisedHeirs"/>
    /// when it is an exception class below System.Exception.</summary>
    private void NoteRuntimeRaisedHeirs(ClassInfo owner)
    {
        if (!_runtimeRaisedHeirOwners.Add(owner) || owner.IsInterface || owner.IsValueType
            || CoreIntrinsics.IsIntrinsicType(owner.FullName) || !DerivesFromException(owner))
            return;
        _pendingRuntimeRaisedOwners.Enqueue(owner);
    }

    /// <summary>Answers every queued owner; true when one was queued.</summary>
    private bool ReachPendingRuntimeRaisedHeirs()
    {
        if (_pendingRuntimeRaisedOwners.Count == 0)
            return false;
        while (_pendingRuntimeRaisedOwners.Count > 0)
            ReachRuntimeRaisedHeirs(_pendingRuntimeRaisedOwners.Dequeue());
        return true;
    }

    /// <summary>Allocates and emits every exception type the runtime raises itself that
    /// inherits the instance members of <paramref name="owner"/>. The runtime mints those
    /// objects without a newobj, so nothing else marks them allocated or emits their layout,
    /// and a handle the startup bind never fills carries no vtable or size: a virtual the
    /// owner declares (ArgumentException.ParamName) would dispatch through a null table,
    /// and a field read would run past the object. System.Exception's own members are
    /// intrinsic and read the runtime's prefix, so they allocate nothing.</summary>
    private void ReachRuntimeRaisedHeirs(ClassInfo owner)
    {
        _runtimeRaisedExceptions ??= CoreIntrinsics.RuntimeExceptionTypeNames()
            .Where(n => !CoreIntrinsics.IsIntrinsicType(n))
            .Select(n => FindClassByFullName(n))
            .OfType<ClassInfo>()
            .ToList();
        foreach (var raised in _runtimeRaisedExceptions)
            for (var level = raised; level is not null; level = level.BaseClass)
                if (level == owner)
                {
                    NoteForceEmit(raised);
                    ReachAllocatedType(raised);
                    break;
                }
    }

    private static bool DerivesFromException(ClassInfo cls)
    {
        for (var level = cls.BaseClass; level is not null; level = level.BaseClass)
            if (level.FullName == "System.Exception")
                return true;
        return false;
    }

    // ---- Generic virtual method (GVM) dispatch ----
    //
    // A generic *virtual* method (a virtual whose own signature has method type
    // parameters, e.g. System.Linq's `Enumerable.Iterator<TSource>.Select<TResult>`)
    // can't live in the flat per-type vtable: the slot would have to vary with the
    // method's type arguments. dn2cpp skips such methods when building a vtable
    // (BuildVtableForSpecialization), so an instantiation reached only through a
    // callvirt gets VtableSlot == -1 and the naive codegen would emit `vtable[-1]`.
    //
    // Instead each used GVM instantiation (closed declaring type + method args, e.g.
    // Iterator<Int32>.Select<Int32>) gets a dedicated type-switch dispatcher
    // (dn2cpp_gvm_*) emitted by CppEmitter: it branches on the receiver's concrete
    // type to the matching override and falls back to the base default. Reachability
    // mirrors the non-generic used-virtual × allocated-type cross product
    // (_usedVirtualDecls / ReachVirtualImpl): every allocated concrete type assignable
    // to the GVM's declaring type contributes its override (instantiated at the same
    // method args), and a newly-allocated type re-runs against every used GVM.
    //
    // Safety: if no override is found for a concrete type, the dispatcher routes to
    // the base default, which is semantically correct (it just loses the fusion the
    // override would have provided), so an incomplete override match never miscompiles.
    //
    // A GVM declared on an *interface* (IOrderedEnumerable<TElement>.
    // CreateOrderedEnumerable<TKey>, behind Enumerable.ThenBy) goes through the same
    // dispatcher: its closed instantiation has no interface-table slot either (the
    // plain interface dispatch would index the slots array at -1). The cases are the
    // allocated types implementing the closed interface, each bound to the template
    // its interface map selects (ResolveItfImplOrNull's rule), instantiated at the
    // call's method args. With no default body to fall back on, a case-less
    // dispatch traps, matching an abstract slot that cannot bind.

    internal sealed class GvmDispatch
    {
        public required MethodInfo Gvm;          // the base instantiation (declaring type's default impl)
        public required ClassInfo Decl;          // closed declaring type the callvirt is statically typed to
        public required TypeDesc[] MethodArgs;   // the method's type arguments (closed)
        public MethodSignature<TypeDesc>? DefinitionSignature; // Gvm's, for override and implementation matching
        // A callvirt or ldvirtftn names the instantiation; otherwise only reflection
        // enters the dispatcher, through the row's invoker.
        public bool CallSite;
        public bool BindingSite;
        // Class GVM receivers that run Gvm's own body in place of their override
        // (SetOptionalGvmOverrides): all of them, or those whose override a type in
        // OptionalOverrideOwners declares.
        public bool RunsDeclarationBody;
        public HashSet<TypeDefinitionHandle>? OptionalOverrideOwners;
        // concrete allocated type -> its override impl (or Gvm itself for the base default).
        public readonly Dictionary<ClassInfo, MethodInfo> Cases = new();
        // Interface GVM receivers whose derived-interface overrides have no most
        // specific body; they must not fall back to the base default.
        public readonly HashSet<ClassInfo> Ambiguous = new();
        // A row only unrecognized reflection enters: the dispatcher reaches the bodies a
        // preservation rule keeps only, and a receiver whose override or implementation
        // no such rule keeps is Stripped, which reports the body the image stripped
        // instead of running the base default.
        public bool Strips;
        public readonly HashSet<ClassInfo> Stripped = new();
        public readonly Dictionary<ClassInfo, (ClassInfo Owner, MethodDefinitionHandle Method)> StrippedTargets = new();
    }

    private readonly Dictionary<string, GvmDispatch> _usedGvms = new();

    /// <summary>The registered generic-virtual-method dispatchers, for emission.</summary>
    internal IEnumerable<GvmDispatch> UsedGvms => _usedGvms.Values.OrderBy(g => g.Gvm.CppName, StringComparer.Ordinal);

    /// <summary>True when a callvirt target is a generic virtual method instantiation
    /// that needs a GVM dispatcher (rather than a vtable or interface-table slot): a
    /// method with its own type arguments, virtual, with no assigned vtable slot.
    /// Declared on a class, the dispatcher's cases are the allocated subclasses'
    /// overrides; declared on an interface, the allocated implementing types'
    /// (possibly explicit) implementations — an interface GVM's closed instantiation
    /// has no interface-table slot either, so routing it through the plain interface
    /// dispatch would index the slots array at -1.</summary>
    internal static bool IsGvmCall(MethodInfo m) =>
        m.IsVirtual && !m.IsStatic && m.VtableSlot < 0 && m.NameSuffix.Length > 0;

    /// <summary>The C++ name of the type-switch dispatcher for a GVM instantiation.
    /// Derived from the instantiation's own (unique) method name so the call site,
    /// the registration, and the emitter all agree without threading state.</summary>
    internal static string GvmDispatchName(MethodInfo gvm) => "dn2cpp_gvm_" + gvm.CppName;

    internal static string GvmBindingName(MethodInfo gvm) => "dn2cpp_gvm_bind_" + gvm.CppName;

    /// <summary>Registers a used GVM instantiation and reaches each allocated type's
    /// override at its method args (mirrors <see cref="ReachUsedVirtual"/>).
    /// <paramref name="callSite"/> is false for a row no call site names, which
    /// reflection or a hot-update patch enters (<see cref="MarkPatchCallableGvm"/>), and
    /// <paramref name="strips"/> registers a stripping dispatcher
    /// (<see cref="GvmDispatch.Strips"/>). A registration that does not strip reaches
    /// the overrides a stripping one left out.</summary>
    private void ReachUsedGvm(MethodInfo gvm, bool callSite = true, bool strips = false, bool bindingSite = false)
    {
        // Dispatchers require concrete method arguments.
        if (gvm.Context.MethodArgs.Any(ContainsCanonPlaceholder))
            return;
        if (_usedGvms.TryGetValue(gvm.CppName, out var known))
        {
            known.CallSite |= callSite;
            known.BindingSite |= bindingSite;
            if (known.Strips && !strips)
            {
                known.Strips = false;
                ReachStrippedGvmCases(known);
            }
            return;
        }
        var disp = NewGvmDispatch(gvm, callSite);
        disp.Strips = strips;
        disp.BindingSite = bindingSite;
        SetOptionalGvmOverrides(disp);
        _usedGvms.Add(gvm.CppName, disp);
        foreach (var c in _allocatedRefTypes.ToList())
            ReachGvmImpl(disp, c);
    }

    /// <summary>Decides again each receiver <paramref name="disp"/> stripped: a case is
    /// otherwise decided once, when the dispatcher or the receiver arrives.</summary>
    private void ReachStrippedGvmCases(GvmDispatch disp)
    {
        var stripped = disp.Stripped.OrderBy(c => c.CppName, StringComparer.Ordinal).ToList();
        disp.Stripped.Clear();
        disp.StrippedTargets.Clear();
        foreach (var c in stripped)
            ReachGvmImpl(disp, c);
    }

    /// <summary>Decides again the stripped receivers of every stripping dispatcher once a
    /// conditional preservation rule activates, since the rule can keep a body a case
    /// left out (<see cref="StripsGvmBody"/>).</summary>
    private void ReachPreservedStrippedGvmCases()
    {
        var stripping = _usedGvms.Values.Where(d => d.Strips && d.Stripped.Count > 0)
            .OrderBy(d => d.Gvm.CppName, StringComparer.Ordinal).ToList();
        foreach (var disp in stripping)
            ReachStrippedGvmCases(disp);
    }

    private static GvmDispatch NewGvmDispatch(MethodInfo gvm, bool callSite) => new()
    {
        Gvm = gvm,
        Decl = gvm.DeclaringClass,
        MethodArgs = gvm.Context.MethodArgs,
        CallSite = callSite,
    };

    // The override owners each CoreIntrinsics.OptionalGvmOverrides row lists, resolved
    // once in its method's module.
    private readonly Dictionary<(int Module, int Row), HashSet<TypeDefinitionHandle>> _optionalGvmOverrideOwners = new();

    /// <summary>Decides which receivers of class GVM dispatcher <paramref name="disp"/>
    /// run the declaration's own body in place of their override. None unless it has a
    /// body, a <see cref="CoreIntrinsics.OptionalGvmOverrides"/> row names it and this
    /// compilation folds the row's getter to true; then every receiver at value-type
    /// method arguments, else each whose override a type the row lists declares.</summary>
    private void SetOptionalGvmOverrides(GvmDispatch disp)
    {
        var gvm = disp.Gvm;
        if (gvm.IsAbstract || gvm.Rva == 0 || CoreIntrinsics.OptionalGvmOverrides(gvm) is not { } row
            || ConstFoldedGetter(row.GetterType, row.Getter) != true)
            return;
        if (disp.MethodArgs.All(IsValueElement))
        {
            disp.RunsDeclarationBody = true;
            return;
        }
        var key = (gvm.Module.Index, row.Row);
        if (!_optionalGvmOverrideOwners.TryGetValue(key, out var owners))
        {
            owners = new HashSet<TypeDefinitionHandle>();
            foreach (string name in row.Overrides)
                if (RawMetadataDefinition(gvm.Module, name) is { } owner)
                    owners.Add(owner);
            _optionalGvmOverrideOwners[key] = owners;
        }
        disp.OptionalOverrideOwners = owners;
    }

    /// <summary>Whether dispatcher <paramref name="disp"/> runs the declaration's own
    /// body for a receiver whose override <paramref name="level"/> declares.</summary>
    private static bool SkipsGvmOverride(GvmDispatch disp, ClassInfo level) =>
        disp.OptionalOverrideOwners is { } owners && level.Module == disp.Gvm.Module && owners.Contains(level.Handle);

    /// <summary>Reaches concrete type <paramref name="c"/>'s override of GVM
    /// <paramref name="disp"/> at the dispatcher's method args, recording the case.
    /// Routes to the base default when <paramref name="c"/> declares no override or
    /// the dispatcher skips it (<see cref="SetOptionalGvmOverrides"/>).</summary>
    private void ReachGvmImpl(GvmDispatch disp, ClassInfo c)
    {
        if (disp.Cases.ContainsKey(c) || disp.Ambiguous.Contains(c) || disp.Stripped.Contains(c))
            return;
        if (disp.Decl.IsInterface)
        {
            // Interface GVM: the cases are the allocated types implementing the
            // closed interface, each dispatching to the class body the interface
            // map selects, instantiated at the dispatcher's method args.
            if (c.IsInterface)
                return;
            var slot = disp;
            if (!ImplementsInterface(c, disp.Decl))
            {
                if (VariantInterfaceGvmOrNull(disp, c) is not { } variant)
                    return;
                slot = variant;
            }
            var impl = InterfaceGvmCaseOrNull(slot, c, out bool ambiguous);
            // A receiver served by variance runs the default body of the instantiation
            // it implements; the dispatcher's fallback is the requested one's.
            if (impl is null && !ambiguous && slot != disp && !slot.Gvm.IsAbstract && slot.Gvm.Rva != 0)
                impl = slot.Gvm;
            if (impl is not null)
            {
                if (disp.Strips && StripsGvmBody(impl.DeclaringClass, impl.Handle) && !Reachable.Contains(impl))
                {
                    StripGvmCase(disp, c, impl.DeclaringClass, impl.Handle);
                    return;
                }
                Reach(impl);
                disp.Cases[c] = impl;
                return;
            }
            // Sibling overrides give the CLR no most specific body, so the
            // base default must not run.
            if (ambiguous)
            {
                disp.Ambiguous.Add(c);
                return;
            }
            // No implementation anywhere: the dispatcher's fallback runs the
            // declaration's default body, or traps when it has none.
            return;
        }
        if (!DerivesFromOrIs(c, disp.Decl))
        {
            ReachTemplateLevelGvmImpl(disp, c);
            return;
        }
        if (!disp.RunsDeclarationBody && ClassGvmOverrideTemplate(disp, c, out var level) is { } tmpl
            && !SkipsGvmOverride(disp, level))
        {
            if (disp.Strips && StripsGvmBody(level, tmpl) && !GvmOverrideReached(level, tmpl, disp.MethodArgs))
            {
                StripGvmCase(disp, c, level, tmpl);
                return;
            }
            var over = InstantiateMethodOnClass(level, level.Module, tmpl, disp.MethodArgs);
            Reach(over);
            disp.Cases[c] = over;
            return;
        }
        disp.Cases[c] = disp.Gvm;
    }

    /// <summary>Whether a stripping dispatcher leaves out the body that method definition
    /// <paramref name="handle"/> of <paramref name="level"/> declares: one no preservation
    /// rule keeps, in any assembly, since only unrecognized reflection enters such a
    /// dispatcher.</summary>
    private bool StripsGvmBody(ClassInfo level, MethodDefinitionHandle handle) =>
        !PreservesMethod(level, handle);

    /// <summary>Whether <paramref name="level"/>'s instantiation of override
    /// <paramref name="handle"/> at <paramref name="methodArgs"/> is reachable: a compiled
    /// override is a case, never a stripped body. Mints no instantiation.</summary>
    private bool GvmOverrideReached(ClassInfo level, MethodDefinitionHandle handle, TypeDesc[] methodArgs) =>
        _methodInstances.TryGetValue((level.Module.Index, SRME.GetToken(handle)), out var byClass)
        && byClass.TryGetValue((level.CppName, methodArgs), out var over) && Reachable.Contains(over);

    /// <summary>Stripping dispatchers by the definition (module, token) of an override they
    /// left out, so reaching that override later decides their receivers again.</summary>
    private readonly Dictionary<(int Module, int Token), List<GvmDispatch>> _strippedGvmOverrides = new();
    private readonly List<GvmDispatch> _reachedStrippedGvms = new();

    private void StripGvmCase(GvmDispatch disp, ClassInfo c, ClassInfo owner, MethodDefinitionHandle handle)
    {
        disp.Stripped.Add(c);
        disp.StrippedTargets[c] = (owner, handle);
        var key = (owner.Module.Index, SRME.GetToken(handle));
        if (!_strippedGvmOverrides.TryGetValue(key, out var dispatchers))
            _strippedGvmOverrides[key] = dispatchers = new List<GvmDispatch>();
        if (!dispatchers.Contains(disp))
            dispatchers.Add(disp);
    }

    // A raw stripped definition need not have a closed MethodInfo. Unknown cannot
    // justify claiming that preserving a runtime-template member cannot admit it.
    internal const int GvmPreservabilityUnknown = 2;

    internal int GvmTargetPreservability(GvmDispatch disp, ClassInfo owner, MethodDefinitionHandle handle)
    {
        if (_methodInstances.TryGetValue((owner.Module.Index, SRME.GetToken(handle)), out var byClass)
            && byClass.TryGetValue((owner.CppName, disp.MethodArgs), out var method))
            return IsPreservableTemplateRow(method) ? 1 : 0;
        return GvmPreservabilityUnknown;
    }

    /// <summary>Queues the stripping dispatchers that left out an override at
    /// <paramref name="m"/>'s definition, now that <paramref name="m"/> is reachable.</summary>
    private void NoteStrippedGvmOverrideReached(MethodInfo m)
    {
        if (m.Context.MethodArgs.Length == 0 || m.Module is null
            || !_strippedGvmOverrides.TryGetValue((m.Module.Index, SRME.GetToken(m.Handle)), out var dispatchers))
            return;
        foreach (var disp in dispatchers)
            if (disp.Strips && disp.Stripped.Count > 0 && !_reachedStrippedGvms.Contains(disp))
                _reachedStrippedGvms.Add(disp);
    }

    /// <summary>Decides again the receivers of each dispatcher
    /// <see cref="NoteStrippedGvmOverrideReached"/> queued. Returns whether any was
    /// queued.</summary>
    private bool ReachReachedStrippedGvmCases()
    {
        if (_reachedStrippedGvms.Count == 0)
            return false;
        var queued = _reachedStrippedGvms.OrderBy(d => d.Gvm.CppName, StringComparer.Ordinal).ToList();
        _reachedStrippedGvms.Clear();
        foreach (var disp in queued)
            if (disp.Strips)
                ReachStrippedGvmCases(disp);
        return true;
    }

    /// <summary>The body interface GVM <paramref name="disp"/> binds for
    /// <paramref name="c"/> ahead of the declaration's own default: the class body,
    /// else the most specific derived interface override, instantiated at the
    /// dispatcher's method args. Null with <paramref name="ambiguous"/> set when
    /// sibling overrides leave no most specific one.</summary>
    private MethodInfo? InterfaceGvmCaseOrNull(GvmDispatch disp, ClassInfo c, out bool ambiguous)
    {
        ambiguous = false;
        if (InterfaceGvmClassImplOrNull(disp, c) is { } classImpl)
            return classImpl;
        return FindDerivedInterfaceGenericMethodTemplate(c, disp.Gvm, out ambiguous) is { } selected
            ? InstantiateMethodOnClass(selected.Interface, selected.Interface.Module, selected.Body, disp.MethodArgs)
            : null;
    }

    /// <summary>Interface GVM <paramref name="disp"/> moved onto the instantiation of its
    /// interface that <paramref name="c"/> implements and that serves <c>disp.Decl</c>
    /// through generic variance (<c>IVar&lt;object&gt;</c> for a call through the
    /// contravariant <c>IVar&lt;string&gt;</c>), at the same method args; null when none
    /// does (<see cref="FirstVariantInterfaceOrNull"/>).</summary>
    private GvmDispatch? VariantInterfaceGvmOrNull(GvmDispatch disp, ClassInfo c) =>
        FirstVariantInterfaceOrNull(c, disp.Decl) is { } have
            ? new GvmDispatch
            {
                Gvm = InstantiateMethodOnClass(have.EnsureMembers(), disp.Gvm.Module, disp.Gvm.Handle, disp.MethodArgs),
                Decl = have,
                MethodArgs = disp.MethodArgs,
            }
            : null;

    /// <summary>The other instantiation of <paramref name="want"/>'s definition that
    /// <paramref name="c"/> implements and generic variance converts to
    /// <paramref name="want"/>: the first in the receiver's interface rows, most derived
    /// level first, as the runtime's variant interface walk and the CLR both choose. Null
    /// when <paramref name="want"/> declares no variance or nothing converts.</summary>
    private ClassInfo? FirstVariantInterfaceOrNull(ClassInfo c, ClassInfo want)
    {
        int mask = GenericVarianceMask(want);
        if (mask == 0)
            return null;
        for (var b = c; b is not null; b = b.BaseClass)
            foreach (var have in b.Interfaces)
                if (have != want && VariantMatches(have, want, mask))
                    return have;
        return null;
    }

    /// <summary>The case of runtime template <paramref name="c"/> in a class GVM
    /// dispatcher declared on a closed instantiation of one of its placeholder
    /// levels' definitions: its clones over matching arguments are receivers
    /// although the template is not. The case runs the override the chain
    /// binds to the slot on that level over the placeholders; the dispatcher
    /// reaches it only through such clones.</summary>
    private void ReachTemplateLevelGvmImpl(GvmDispatch disp, ClassInfo c)
    {
        if (!_runtimeTemplateRoots.Contains(c) || ContainsCanonPlaceholder(disp.Decl))
            return;
        for (ClassInfo? lv = c; lv is not null && ContainsCanonPlaceholder(lv); lv = lv.BaseClass)
        {
            if (lv.Module != disp.Decl.Module || lv.Handle != disp.Decl.Handle)
                continue;
            if (disp.RunsDeclarationBody)
            {
                disp.Cases[c] = disp.Gvm;
                return;
            }
            var slot = new GvmDispatch
            {
                Gvm = InstantiateMethodOnClass(lv, disp.Gvm.Module, disp.Gvm.Handle, disp.MethodArgs),
                Decl = lv,
                MethodArgs = disp.MethodArgs,
            };
            if (ClassGvmOverrideTemplate(slot, c, out var level) is { } tmpl && !SkipsGvmOverride(disp, level))
            {
                if (disp.Strips && StripsGvmBody(level, tmpl) && !GvmOverrideReached(level, tmpl, disp.MethodArgs))
                {
                    StripGvmCase(disp, c, level, tmpl);
                    return;
                }
                var over = InstantiateMethodOnClass(level, level.Module, tmpl, disp.MethodArgs);
                Reach(over);
                disp.Cases[c] = over;
            }
            else
                disp.Cases[c] = disp.Gvm;
            return;
        }
    }

    /// <summary>The most derived override of class GVM <paramref name="disp"/>
    /// that <paramref name="c"/> or a level below the declaring type binds to its
    /// slot. A `new virtual` hider opens a fresh slot, but a descendant's
    /// MethodImpl can explicitly bind the original slot even across that hider.
    /// A non-virtual `new` never takes the slot.</summary>
    private MethodInfo? ClassGvmOverrideOrNull(GvmDispatch disp, ClassInfo c) =>
        ClassGvmOverrideTemplate(disp, c, out var level) is { } tmpl
            ? InstantiateMethodOnClass(level, level.Module, tmpl, disp.MethodArgs)
            : null;

    /// <summary>The definition of <see cref="ClassGvmOverrideOrNull"/>'s override and the
    /// <paramref name="level"/> that declares it, instantiating nothing.</summary>
    private MethodDefinitionHandle? ClassGvmOverrideTemplate(GvmDispatch disp, ClassInfo c, out ClassInfo level)
    {
        for (var b = c; b is not null; b = b.BaseClass)
        {
            if (b.Handle == disp.Decl.Handle && b.Module == disp.Decl.Module)
                break;
            var tmpl = FindGvmClassTemplate(disp, b, disp.Gvm.Name,
                GvmDefinitionSignature(disp), false, true);
            if (tmpl is not null)
            {
                level = b;
                return tmpl;
            }
        }
        level = c;
        return null;
    }

    /// <summary>The class body interface GVM <paramref name="disp"/> binds for
    /// <paramref name="c"/>, by the rule <see cref="ResolveItfImplOrNull"/>
    /// follows: a MethodImpl at any level, then the own virtual of a level that lists
    /// the interface or whose abstract base left the member open, then a listing level's
    /// inherited public virtual; an override below the selected level takes its class
    /// slot.</summary>
    private MethodInfo? InterfaceGvmClassImplOrNull(GvmDispatch disp, ClassInfo c)
    {
        ClassInfo? level = null;
        MethodDefinitionHandle? tmpl = null;
        List<ClassInfo>? listing = null;
        for (var b = c; b is not null && tmpl is null; b = b.BaseClass)
        {
            tmpl = FindInterfaceGenericMethodImpl(b, disp.Gvm);
            if (tmpl is null && LevelListsInterface(b, disp.Decl))
            {
                (listing ??= new List<ClassInfo>()).Add(b);
                tmpl = VirtualGvmTemplateOrNull(disp, b, b, disp.Decl);
            }
            else if (tmpl is null && AbstractBaseImplementing(b, disp.Decl) is { } open
                && VirtualGvmTemplateOrNull(disp, b, b, null) is { } own
                && InterfaceGvmClassImplOrNull(disp, open) is null)
                tmpl = own;
            level = b;
        }
        if (tmpl is null && listing is not null)
            for (int i = listing.Count - 1; i >= 0 && tmpl is null; i--)
            {
                var stop = i + 1 < listing.Count ? listing[i + 1] : null;
                for (var b = listing[i].BaseClass; b is not null && b != stop && tmpl is null; b = b.BaseClass)
                {
                    tmpl = VirtualGvmTemplateOrNull(disp, b, listing[i], null);
                    level = b;
                }
            }
        if (tmpl is not { } selected || level is null)
            return null;
        var impl = InstantiateMethodOnClass(level, level.Module, selected, disp.MethodArgs);
        if (level == c || (impl.Attributes & MethodAttributes.Final) != 0)
            return impl;
        var classSlot = new GvmDispatch
        {
            Gvm = impl,
            Decl = level,
            MethodArgs = disp.MethodArgs,
        };
        return ClassGvmOverrideOrNull(classSlot, c) ?? impl;
    }

    /// <summary>A virtual template on <paramref name="owner"/> that implements interface
    /// GVM <paramref name="disp"/> by name for listing level <paramref name="level"/>,
    /// <paramref name="owner"/> or a type deriving from it: an explicit body naming
    /// <paramref name="explicitItf"/>, else a public plain-name match.
    ///
    /// <para>Definition signatures compare with class type parameters closed:
    /// <c>IConvert&lt;X&gt;.Convert&lt;T&gt;(X)</c> is <c>Convert&lt;T&gt;(int)</c> on a class
    /// implementing <c>IConvert&lt;int&gt;</c>, beside its own <c>Convert&lt;T&gt;(T)</c>. Closing
    /// can make templates alike (<c>Conv&lt;U&gt;(object)</c> beside <c>Conv&lt;U&gt;(X)</c> at
    /// <c>X = object</c>), so the definitions decide wherever both spell, the interface
    /// method through the interface list of <paramref name="level"/>: a closed-equal
    /// template of another definition implements nothing, and the caller's walk goes on
    /// to a base. A template of another signature is another overload, never a
    /// fallback.</para></summary>
    private MethodDefinitionHandle? VirtualGvmTemplateOrNull(
        GvmDispatch disp, ClassInfo owner, ClassInfo level, ClassInfo? explicitItf)
    {
        var reader = owner.Module.Reader;
        var idx = TypeDefMethodNames(owner.Module, owner.Handle);
        string name = disp.Gvm.Name;
        bool Implements(MethodDefinitionHandle mh, bool plain)
        {
            var md = reader.GetMethodDefinition(mh);
            if ((md.Attributes & MethodAttributes.Virtual) == 0
                || (md.Attributes & MethodAttributes.Static) != 0
                || plain && (md.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public
                || md.GetGenericParameters().Count != disp.MethodArgs.Length)
                return false;
            var own = GvmDefinitionSignature(owner, mh);
            var member = GvmDefinitionSignature(disp);
            return SameParameterTypes(own, member) && SameTypeArg(own.ReturnType, member.ReturnType);
        }
        if (explicitItf is not null)
        {
            var (itfName, itfArity) = TypeDefSimpleName(explicitItf);
            string dottedName = "." + name;
            foreach (var (mname, mh) in idx.Dotted)
                if (mname.EndsWith(dottedName, StringComparison.Ordinal)
                    && QualifierNamesInterface(mname.AsSpan(0, mname.Length - name.Length - 1), itfName, itfArity)
                    // A mapped body belongs only to the declaration its MethodImpl selects.
                    && !AnyMethodImpl(owner, row => row.MethodBody == mh)
                    && Implements(mh, plain: false))
                    return mh;
        }
        if (!idx.ByName.TryGetValue(name, out var named))
            return null;
        MethodDefinitionHandle? undecided = null;
        string? shape = null;
        foreach (var mh in named)
        {
            if (!Implements(mh, plain: true))
                continue;
            bool? same = level.Context.TypeArgs.Length == 0 ? null
                : SameDefinitionShape(shape ??= InterfaceMethodShape(level, disp.Gvm), DefinitionShape(level, owner, mh));
            if (same == true)
                return mh;
            if (same is null)
                undecided ??= mh;
        }
        return undecided;
    }

    private (ClassInfo Interface, MethodDefinitionHandle Body)?
        FindDerivedInterfaceGenericMethodTemplate(ClassInfo receiver, MethodInfo slot, out bool ambiguous)
    {
        var candidates = new List<(ClassInfo Interface, MethodDefinitionHandle Body)>();
        foreach (var itf in GetInterfaceClosure(receiver).Ordered)
        {
            if (itf == slot.DeclaringClass || !ImplementsInterface(itf, slot.DeclaringClass))
                continue;
            if (FindInterfaceGenericMethodImpl(itf, slot) is { } body)
                candidates.Add((itf, body));
        }
        return SelectMostSpecificInterfaceOverride(candidates, out ambiguous);
    }

    // A covariant-return override has newslot metadata and a MethodImpl row
    // binding its body to the inherited class slot. Generic MethodImpl rows are
    // not materialized as MethodInfo, so inspect the template metadata here.
    private bool GvmExplicitlyOverridesSlot(
        GvmDispatch disp, ClassInfo owner, MethodDefinitionHandle body)
    {
        var reader = owner.Module.Reader;
        return AnyMethodImpl(owner, impl =>
        {
            if ((MethodDefinitionHandle)impl.MethodBody != body)
                return false;

            ClassInfo? declClass = null;
            MethodDefinitionHandle? declTemplate = null;
            if (impl.MethodDeclaration.Kind == HandleKind.MethodDefinition)
            {
                var declared = (MethodDefinitionHandle)impl.MethodDeclaration;
                var referencedClass = ResolveMethodImplParent(owner, impl.MethodDeclaration);
                for (var b = owner.BaseClass; b is not null; b = b.BaseClass)
                    if (referencedClass is not null && b.Module == referencedClass.Module
                        && b.Handle == referencedClass.Handle)
                    {
                        declClass = b;
                        declTemplate = declared;
                        break;
                    }
            }
            else if (impl.MethodDeclaration.Kind == HandleKind.MemberReference)
            {
                var mr = reader.GetMemberReference((MemberReferenceHandle)impl.MethodDeclaration);
                var referencedClass = ResolveMethodImplParent(owner, impl.MethodDeclaration);
                for (var b = owner.BaseClass; b is not null; b = b.BaseClass)
                    if (b == referencedClass || b.FullName == referencedClass?.FullName)
                    {
                        declClass = b;
                        break;
                    }
                if (declClass is not null)
                {
                    // The reference spells the class type parameters of its parent,
                    // which the matched base closes.
                    var ctx = new GenericContext(declClass.Context.TypeArgs, Array.Empty<TypeDesc>());
                    var sig = mr.DecodeMethodSignature(SigProvider, ctx);
                    var parent = declClass;
                    declTemplate = FindGvmClassTemplate(disp, declClass,
                        reader.GetString(mr.Name), sig, true, false,
                        t => DefinitionShape(parent, parent, t) == MemberRefShape(mr));
                }
            }
            return declClass is not null && declTemplate is { } target
                && GvmTemplateUsesSlot(disp, declClass, target);
        });
    }

    private MethodDefinitionHandle? FindGvmClassTemplate(
        GvmDispatch disp, ClassInfo owner, string name,
        MethodSignature<TypeDesc> expected, bool matchReturn, bool requireSlot,
        Func<MethodDefinitionHandle, bool?>? sameDefinition = null) =>
        FindGvmClassTemplate(owner, name, disp.MethodArgs.Length, expected, matchReturn,
            requireSlot ? disp : null, sameDefinition);

    /// <summary>A generic method's signature as its definition on <paramref name="owner"/>
    /// spells it: class type parameters at the owner's arguments, method type parameters
    /// by position. An override takes the slot whose definition signature it repeats;
    /// closed signatures cannot tell <c>M&lt;T&gt;(T)</c> from <c>M&lt;T&gt;(int)</c> at
    /// <c>int</c>.</summary>
    private MethodSignature<TypeDesc> GvmDefinitionSignature(ClassInfo owner, MethodDefinitionHandle template) =>
        owner.Module.Reader.GetMethodDefinition(template).DecodeSignature(SigProvider,
            new GenericContext(owner.Context.TypeArgs, Array.Empty<TypeDesc>()));

    private MethodSignature<TypeDesc> GvmDefinitionSignature(MethodInfo m) =>
        m.Module.Reader.GetMethodDefinition(m.Handle).DecodeSignature(SigProvider,
            new GenericContext(m.DeclaringClass.Context.TypeArgs, Array.Empty<TypeDesc>()));

    private MethodSignature<TypeDesc> GvmDefinitionSignature(GvmDispatch disp) =>
        disp.DefinitionSignature ??= GvmDefinitionSignature(disp.Gvm);

    // Match definition signatures before asking which virtual slot a row uses. A
    // same-name overload with the same arity and parameter count can override a
    // different slot; the generic-template lookup's fallback must not select it.
    // Closing class type parameters can make templates alike (M<U>(T, U) beside
    // M<U>(object, U) at T = object), so where sameDefinition can compare the
    // definitions it decides: a closed-equal template of another definition is
    // another slot, and the caller's walk goes on to the next level. A closed match
    // stands only where sameDefinition answers null.
    private MethodDefinitionHandle? FindGvmClassTemplate(
        ClassInfo owner, string name, int arity,
        MethodSignature<TypeDesc> expected, bool matchReturn, GvmDispatch? slotOf,
        Func<MethodDefinitionHandle, bool?>? sameDefinition = null)
    {
        var reader = owner.Module.Reader;
        if (!TypeDefMethodNames(owner.Module, owner.Handle).ByName.TryGetValue(name, out var candidates))
            return null;
        MethodDefinitionHandle? undecided = null;
        foreach (var candidate in candidates)
        {
            var md = reader.GetMethodDefinition(candidate);
            if ((md.Attributes & MethodAttributes.Virtual) == 0
                || md.GetGenericParameters().Count != arity)
                continue;
            var sig = GvmDefinitionSignature(owner, candidate);
            if ((matchReturn && !SameTypeArg(sig.ReturnType, expected.ReturnType))
                || !SameParameterTypes(sig, expected)
                || (slotOf is not null && !GvmTemplateUsesSlot(slotOf, owner, candidate)))
                continue;
            if (sameDefinition is null)
                return candidate;
            switch (sameDefinition(candidate))
            {
                case true:
                    return candidate;
                case null:
                    undecided ??= candidate;
                    break;
            }
        }
        return undecided;
    }

    internal static bool SameParameterTypes(MethodSignature<TypeDesc> a, MethodSignature<TypeDesc> b)
    {
        if (a.ParameterTypes.Length != b.ParameterTypes.Length)
            return false;
        for (int i = 0; i < a.ParameterTypes.Length; i++)
            if (!SameTypeArg(a.ParameterTypes[i], b.ParameterTypes[i]))
                return false;
        return true;
    }

    private bool GvmTemplateUsesSlot(
        GvmDispatch disp, ClassInfo owner, MethodDefinitionHandle template)
    {
        if (owner == disp.Decl)
            return template == disp.Gvm.Handle;
        if (!DerivesFromOrIs(owner, disp.Decl))
            return false;
        var attrs = owner.Module.Reader.GetMethodDefinition(template).Attributes;
        if ((attrs & MethodAttributes.Virtual) == 0)
            return false;
        if (GvmExplicitlyOverridesSlot(disp, owner, template))
            return true;
        if ((attrs & MethodAttributes.NewSlot) != 0)
            return false;
        // The CLR binds an implicit override to the most derived parent template of
        // its name and definition signature, spelled through the extends chain.
        var signature = GvmDefinitionSignature(owner, template);
        for (var b = owner.BaseClass; b is not null && DerivesFromOrIs(b, disp.Decl); b = b.BaseClass)
        {
            var level = b;
            var baseTemplate = FindGvmClassTemplate(disp, b, disp.Gvm.Name, signature, true, false,
                t => SameGvmDefinition(owner, template, level, t));
            if (baseTemplate is null)
                continue;
            return GvmTemplateUsesSlot(disp, b, baseTemplate.Value);
        }
        return false;
    }

    /// <summary>Whether template <paramref name="candidate"/> of <paramref name="level"/>,
    /// <paramref name="owner"/> or one of its base types, has the definition signature
    /// <paramref name="template"/> of <paramref name="owner"/> has, both spelled through
    /// the extends chain of <paramref name="owner"/>. Null when a spelling is missing or
    /// <paramref name="owner"/> has no class type arguments, whose closed signatures
    /// already compare the definitions.</summary>
    private static bool? SameGvmDefinition(ClassInfo owner, MethodDefinitionHandle template,
        ClassInfo level, MethodDefinitionHandle candidate) =>
        owner.Context.TypeArgs.Length == 0 ? null
            : SameDefinitionShape(DefinitionShape(owner, owner, template), DefinitionShape(owner, level, candidate));

    /// <summary>If <paramref name="msh"/> is one of the element-scanning generic
    /// intrinsics — <c>Array.{IndexOf,LastIndexOf}&lt;T&gt;</c>, or a
    /// <c>MemoryExtensions</c> span scan — reaches the equality T's elements are
    /// compared by. The scan is an emitted loop, not an IL callvirt through
    /// <c>EqualityComparer&lt;T&gt;</c>, so the MemberRef hook that catches a real
    /// comparer dispatch never sees it: <c>List&lt;Point&gt;.Contains</c> resolves to a
    /// MethodSpec of an intrinsic-mapped type and names Point's Equals nowhere an edge
    /// can be read from. Without this the emit would call an Equals that was never
    /// transpiled.
    ///
    /// The hash half is deliberately NOT reached: a Contains does not hash, and
    /// pulling a struct's GetHashCode body in behind every List&lt;T&gt;.Contains would
    /// drag its whole formatting/HashCode cascade into a program that never hashes.
    ///
    /// A span scan's net9+ overloads carry a trailing <c>IEqualityComparer&lt;T&gt;</c>,
    /// and the emitted loop dispatches a genuine comparer object through the interface
    /// slot (the span-scan comparer hoist in MethodCompiler.GenericIntrinsic — the same
    /// template as <c>TryEmitComparerDispatch</c>). That dispatch is no IL callvirt
    /// either, so mark the closed interface's <c>Equals</c> used here: the
    /// used×allocated cross then reaches every allocated implementer's Equals,
    /// whichever order the allocation and this scan arrive in. Equals only — a scan
    /// never hashes (same rationale as the hash half above).</summary>
    private void ReachElementScanEquality(Module module, MethodSpecificationHandle msh, GenericContext callerCtx)
    {
        var ms = module.Reader.GetMethodSpecification(msh);
        bool arrayScan = MethodSpecParentTypeName(module, ms) == "System.Array"
            && MethodSpecMethodName(module, ms) is "IndexOf" or "LastIndexOf";
        bool spanScan = MethodSpecParentTypeName(module, ms) == "System.MemoryExtensions"
            && MethodSpecMethodName(module, ms) != "Sort";
        if (!arrayScan && !spanScan)
            return;
        var margs = ms.DecodeSignature(SigProvider, callerCtx).ToArray();
        if (margs.Length < 1)
            return;
        ReachValueKeyEquality(margs[0], includeHash: false);
        if (spanScan)
            ReachScanComparerEquals(MethodSpecSignature(module, ms, margs));
    }

    private static bool IsArraySearch(string? owner, string? name) =>
        owner == "System.Array" && name is "IndexOf" or "LastIndexOf";

    // Every MemoryExtensions generic reads its elements with the same equality
    // (Contains/IndexOf/SequenceEqual/StartsWith/…); Sort is the ordering
    // exception, and it is ReachSortComparerCompare's.
    private static bool IsSpanElementScan(string? owner, string name) =>
        owner == "System.MemoryExtensions" && name != "Sort";

    // The signature a MethodSpecification's method has closed at its arguments.
    private MethodSignature<TypeDesc> MethodSpecSignature(Module module, MethodSpecification ms, TypeDesc[] margs)
    {
        var sctx = new GenericContext(System.Array.Empty<TypeDesc>(), margs);
        return ms.Method.Kind == HandleKind.MethodDefinition
            ? module.Reader.GetMethodDefinition((MethodDefinitionHandle)ms.Method).DecodeSignature(SigProvider, sctx)
            : module.Reader.GetMemberReference((MemberReferenceHandle)ms.Method).DecodeMethodSignature(SigProvider, sctx);
    }

    // A span scan's trailing-comparer overloads only: test the last parameter of the
    // member signature closed at the method arguments — the comparerless overloads
    // mark nothing.
    private void ReachScanComparerEquals(MethodSignature<TypeDesc> sig)
    {
        if (sig.ParameterTypes is not { Length: >= 2 } pts
            || pts[^1] is not { Kind: TypeKind.Class, Class: { } icls }
            || GenericDefFullName(icls) != "System.Collections.Generic.IEqualityComparer")
            return;
        icls.EnsureMembers();
        foreach (var im in icls.Methods)
            if (!im.IsStatic && im.Name == "Equals")
                ReachUsedVirtual(im);
    }

    /// <summary>The members an <c>Array.Sort</c> / <c>Array.BinarySearch</c> /
    /// <c>MemoryExtensions.Sort</c> spec needs reached. Neither the comparer dispatch nor
    /// the element ordering is an IL callvirt — both are emitted (a captureless thunk, an
    /// inline compare) on a MethodSpec of an intrinsic-mapped type — so nothing else in the
    /// scan can see them.
    ///
    /// Two edges, and the second is easy to miss: a comparer ARGUMENT may be null at run
    /// time, and null means <c>Comparer&lt;T&gt;.Default</c> — that is the arm
    /// <c>List&lt;T&gt;.Sort()</c> lands on, which reaches
    /// <c>Array.Sort(…, (IComparer&lt;T&gt;)null)</c> and nothing else. So the default order
    /// is reachable from EVERY overload, comparer or not.</summary>
    private void ReachSortComparerCompare(Module module, MethodSpecificationHandle msh, GenericContext callerCtx)
    {
        var ms = module.Reader.GetMethodSpecification(msh);
        if (MethodSpecMethodName(module, ms) is not ("Sort" or "BinarySearch")
            || MethodSpecParentTypeName(module, ms) is not ("System.Array" or "System.MemoryExtensions"))
            return;
        var margs = ms.DecodeSignature(SigProvider, callerCtx).ToArray();
        if (margs.Length == 0)
            return;
        ReachDefaultOrder(margs[0]);
        ReachSortComparerCompare(MethodSpecSignature(module, ms, margs));
    }

    private static bool IsGenericOrderingCall(string? owner, string name) =>
        name is "Sort" or "BinarySearch" && owner is "System.Array" or "System.MemoryExtensions";

    // The comparer argument's dispatch, read off the member signature closed at the
    // method arguments (T substituted).
    private void ReachSortComparerCompare(MethodSignature<TypeDesc> sig)
    {
        if (sig.ParameterTypes is not { Length: > 0 } pts
            || pts[^1] is not { Kind: TypeKind.Class, Class: { } ccls }
            || !(ccls.IsDelegate || ccls.IsInterface || FindComparerInterface(ccls) is not null))
            return;
        EnsureCompleted(ccls);
        if (ccls.IsDelegate)
        {
            // Comparison<T> — the thunk calls the delegate's invoke (dginvoke_*); reach
            // Invoke so that function is emitted.
            if (ccls.Methods.FirstOrDefault(mm => mm.Name == "Invoke") is { } invoke)
                Reach(invoke);
            return;
        }
        // IComparer<T>.Compare — dispatched by the thunk via the interface table. The param
        // is the IComparer<T> interface itself for Array.Sort, but a *concrete* comparer
        // class for MemoryExtensions.Sort<T,TComparer>; for the latter, reach the
        // Compare on the IComparer<T> interface it implements.
        ClassInfo? itf = ccls.IsInterface && GenericDefFullName(ccls) == "System.Collections.Generic.IComparer"
            ? ccls
            : FindComparerInterface(ccls);
        if (itf is null)
            return;
        EnsureCompleted(itf);
        if (itf.Methods.FirstOrDefault(mm => mm.Name == "Compare") is { } cmpDecl)
            ReachUsedVirtual(cmpDecl);
    }

    /// <summary>The reachability counterpart of <see cref="ReachSortComparerCompare"/> for the
    /// NON-generic boxed-ordering surface. Two families, because both dispatch a boxed
    /// element's order through an emitted <c>dn2cpp_resolve_interface</c> / <c>dn2cpp_object_compare</c>
    /// rather than an IL callvirt reachability sees:
    /// <list type="bullet">
    /// <item><c>Array.Sort(Array[, index, length][, IComparer])</c> / <c>Array.BinarySearch(Array,
    /// object[, index, length][, IComparer])</c> — System.Array is intrinsic-mapped, so
    /// <see cref="ResolveCallTarget"/> returned null; mark non-generic <c>System.IComparable</c>
    /// (the default order) and, for a comparer overload, <c>System.Collections.IComparer</c> used and
    /// emit their type-infos.</item>
    /// <item><c>System.Collections.Comparer.Compare</c> / <c>IComparer.Compare</c> — the
    /// body-intercepted <c>Comparer.Compare</c> and its inline route both name
    /// <c>&amp;ti_System_IComparable</c> and dispatch a user element through <c>IComparable</c>.</item>
    /// </list>
    /// Additive and interface-agnostic — it names decls as used exactly as the generic path does for
    /// IComparer&lt;T&gt;, adding no rule to the interface-dispatch model.</summary>
    private void ReachNonGenericOrderingReferences(Module module, EntityHandle handle)
    {
        string? name = CallTargetMethodName(module, handle);
        if (name is "Sort" or "BinarySearch" or "Compare"
            && ReachNonGenericOrderingReferences(CallTargetTypeName(module, handle), name)
            && NonGenericArraySortHasComparerParam(module, handle))
            ReachNonGenericArrayComparer();
    }

    /// <summary>True for an Array ordering call, whose trailing IComparer parameter, if
    /// any, adds <see cref="ReachNonGenericArrayComparer"/>.</summary>
    private bool ReachNonGenericOrderingReferences(string? type, string name)
    {
        // Comparer.Compare / IComparer.Compare in IL: the body-intercepted Comparer.Compare
        // and its inline route both name &ti_System_IComparable and dispatch a user element through
        // non-generic IComparable, so ensure both are emitted/wired even in a program that never
        // sorts an array (an ArrayList.Sort()/SortedList lookup reaches Comparer through the Array
        // path below instead — a C++ resolve_interface, invisible to this IL-call scan).
        if (name == "Compare")
        {
            if (type is "System.Collections.Comparer" or "System.Collections.IComparer")
                NoteNonGenericIComparableUsed();
            return false;
        }
        if (type != "System.Array" || name is not ("Sort" or "BinarySearch"))
            return false;
        // The comparerless / null-comparer default order dispatches IComparable.CompareTo(object).
        NoteNonGenericIComparableUsed();
        return true;
    }

    // A trailing IComparer overload dispatches IComparer.Compare(object, object).
    private void ReachNonGenericArrayComparer()
    {
        if (FindClassByFullName("System.Collections.IComparer") is not { } icmp)
            return;
        EnsureCompleted(icmp);
        if (icmp.Methods.FirstOrDefault(mm => mm.Name == "Compare") is { } compare)
            ReachUsedVirtual(compare);
        NoteReferencedType(icmp);
    }

    /// <summary>Lay down non-generic <c>System.IComparable</c>'s type-info (so an emitted
    /// <c>&amp;ti_System_IComparable</c> links) and mark its <c>CompareTo(object)</c> used-virtual (so
    /// every allocated element type contributes its impl, which <c>dn2cpp_object_compare</c>'s user-
    /// reference-type arm dispatches). Idempotent — the two sets it feeds dedupe.</summary>
    private void NoteNonGenericIComparableUsed()
    {
        if (FindClassByFullName("System.IComparable") is not { } ic)
            return;
        EnsureCompleted(ic);
        if (ic.Methods.FirstOrDefault(mm => mm.Name == "CompareTo") is { } compareTo)
            ReachUsedVirtual(compareTo);
        NoteReferencedType(ic);
    }

    /// <summary>Whether a non-generic Array.Sort/BinarySearch call's last parameter is
    /// <c>System.Collections.IComparer</c> — the overloads whose comparer arm the emitted lowering
    /// dispatches. A signature decode, safe in this scan context exactly as
    /// <see cref="ReachSortComparerCompare"/>'s is; the method and its declaring type are both
    /// non-generic, so the empty context is exact.</summary>
    private bool NonGenericArraySortHasComparerParam(Module module, EntityHandle handle)
    {
        try
        {
            var pts = handle.Kind == HandleKind.MethodDefinition
                ? module.Reader.GetMethodDefinition((MethodDefinitionHandle)handle)
                    .DecodeSignature(SigProvider, GenericContext.Empty).ParameterTypes
                : module.Reader.GetMemberReference((MemberReferenceHandle)handle)
                    .DecodeMethodSignature(SigProvider, GenericContext.Empty).ParameterTypes;
            return pts.Length > 0
                && pts[^1] is { Kind: TypeKind.Class, Class.FullName: "System.Collections.IComparer" };
        }
        catch (Exception e) when (!IsMustEscape(e))
        {
            return false;
        }
    }

    /// <summary>Reaches the comparer object behind an element type's
    /// <c>Comparer&lt;T&gt;.Default</c> (<see cref="DefaultComparerFor"/>) — the order a
    /// comparerless (or null-comparer) sort/search runs on. A no-op for a T that orders
    /// inline (primitive/string/enum/intrinsic value type, System.Object): the emit
    /// devirtualizes it to an expression, so pulling a comparer in behind a program that
    /// merely sorts ints would be pure footprint.</summary>
    private void ReachDefaultOrder(TypeDesc elem)
    {
        if (DefaultComparerFor(elem) is not { } gc)
            return;
        // A struct's typed CompareTo(T): called directly by the inline BinarySearch compare,
        // and devirtualized inside GenericComparer<T>.Compare.
        if (elem is { Kind: TypeKind.Class, Class: { IsValueType: true } sc }
            && TranspiledTypedCompareTo(sc) is { } tct)
            ReachEntered(tct);
        ReachDefaultComparerClass(gc);
        // The comparer object is dispatched through IComparer<T> by an emitted thunk, not an
        // IL callvirt — mark the slot used, or the allocated comparer's Compare is never
        // emitted and the interface row stays nullptr.
        if (ComparerInterfaceFor(elem)?.Methods.FirstOrDefault(mm => mm.Name == "Compare") is { } cmpDecl)
            ReachUsedVirtual(cmpDecl);
    }

    /// <summary>Whether a <c>MemoryExtensions.{IndexOfAny*,ContainsAny*}</c> method spec
    /// is the 2-arg <c>SearchValues&lt;T&gt;</c> overload — intercepted inline as a runtime
    /// set scan (see MethodCompiler), so its real SIMD/ProbabilisticMap body is neither a
    /// reachability edge nor a managed call. The ROS&lt;T&gt;/value/fixed-arity forms return
    /// false (they keep their normal scalar handling / real-IL transpile).</summary>
    public bool IsMemoryExtSearchValuesForm(Module module, MethodSpecification ms, GenericContext ctx)
    {
        var margs = ms.DecodeSignature(SigProvider, ctx).ToArray();
        var sctx = new GenericContext(System.Array.Empty<TypeDesc>(), margs);
        var sig = ms.Method.Kind == HandleKind.MethodDefinition
            ? module.Reader.GetMethodDefinition((MethodDefinitionHandle)ms.Method).DecodeSignature(SigProvider, sctx)
            : module.Reader.GetMemberReference((MemberReferenceHandle)ms.Method).DecodeMethodSignature(SigProvider, sctx);
        return IsMemoryExtSearchValuesForm(sig);
    }

    private bool IsMemoryExtSearchValuesForm(MethodSignature<TypeDesc> signature) =>
        signature.ParameterTypes is [_, { Kind: TypeKind.Class, Class: { } svcls }]
        && GenericDefFullName(svcls) == "System.Buffers.SearchValues";

    /// <summary>The one resolver for a body that a method's own symbol needs without a
    /// call token: an address or delegate, a reflection invoker, a retention sweep. It
    /// replays under that symbol the lowering a direct call gets — the backend's
    /// <see cref="ICallIntrinsics.ResolveCall"/>, an intrinsic-mapped owner's dispatch
    /// (whose wrapper asks the body-replace, real-body and cut rows in call-chain
    /// order), or the row <see cref="CoreIntrinsics.TryFindCallableRow"/> selects.
    /// False means the real IL serves; the caller reaches it. Cut ⟹ route ⟹ callable:
    /// a member whose calls are cut never falls through to its IL here. Reaches made
    /// outside the fixpoint are drained, because the emit fixpoint never scans.
    /// <paramref name="address"/> marks a symbol a link needs; otherwise only a
    /// binding names the body (<see cref="MayTrapCallableBody"/>); <paramref name="row"/>
    /// marks one only a listed intrinsic reflection row names. A replayed body
    /// gets the reach effects a call token gives its target
    /// (<see cref="ReachReplayedCallEffects"/>).</summary>
    internal bool NoteCallableBody(MethodInfo method, bool address, bool row = false)
    {
        int reachable = Reachable.Count;
        bool handled = TryNoteBackendCallable(method, address, out bool refused)
            || !IsOpenGenericMethod(method) && (TryNoteIntrinsicCallable(method, address) || TryNoteCutCallable(method));
        if (handled && !refused)
        {
            (row ? _rowCallables : address ? _addressedCallables : _boundCallables).Add(method);
            if (_replayedCallEffects.Add(method))
                ReachReplayedCallEffects(method);
        }
        if (Reachable.Count != reachable)
            DrainIfIdle();
        return handled;
    }

    private readonly HashSet<MethodInfo> _replayedCallEffects = new();

    /// <summary>Whether an address of <paramref name="target"/> binds a replay although
    /// its real body stays reachable: the backend lowers its calls, or a route-only row
    /// does. The scan claims such a symbol before the emitter selects ordinary bodies,
    /// which would otherwise compile the real body under it. A canonical member claims
    /// none: a shared body taking its address falls back to its instantiations
    /// (<see cref="MethodCompiler"/>'s ldftn taint), which name the closed members.</summary>
    private bool ReplacesReachableBody(MethodInfo target)
    {
        if (IsCanonicalMethod(target) || IsOpenGenericMethod(target))
            return false;
        if (LowersBackendCall(target))
            return true;
        if (!CoreIntrinsics.TryFindCallableRow(target, GenericDefFullName(target.DeclaringClass),
                out var definition, out var reference, out var specification))
            return false;
        var kind = definition.EmitArm != InterceptEmitArm.Unspecified ? definition.CutKind
            : reference.EmitArm != InterceptEmitArm.Unspecified ? reference.CutKind
            : specification.CutKind;
        return kind == InterceptCutKind.None;
    }

    private bool TryNoteIntrinsicCallable(MethodInfo method, bool address)
    {
        if (!LowersThroughIntrinsicOwner(method))
            return false;
        NoteIntrinsicFtnTarget(method, address);
        return true;
    }

    /// <summary>Whether direct calls of <paramref name="method"/> lower through an
    /// intrinsic owner's dispatch, so a body its symbol needs replays that lowering. A
    /// closed generic, nested or adopted intrinsic owner dispatches under the key its
    /// direct calls use (<see cref="IntrinsicOwnerKey"/>).</summary>
    internal bool LowersThroughIntrinsicOwner(MethodInfo method) =>
        CoreIntrinsics.IsIntrinsicType(method.DeclaringClass.FullName)
        || IntrinsicOwnerKey(method.DeclaringClass) is not null
        || CoreIntrinsics.CallableIntrinsicOwner(method) is not null;

    /// <summary>Whether a virtual binding of <paramref name="method"/> binds the member's
    /// own body instead of a receiver's slot: a value type is sealed, a runtime-owned
    /// intrinsic receiver carries no transpiled vtable, and an intrinsic-mapped owner's
    /// callvirt lowers inline whatever the receiver, as a call-token row's does
    /// (<see cref="RoutesVirtualCall"/>). A boxed Nullable is a box of its underlying
    /// value, whose slot the binding reads, and the members the runtime's catalog answers
    /// dispatch on every receiver.</summary>
    internal bool BindsOwnBody(MethodInfo method)
    {
        var owner = method.DeclaringClass;
        return !method.IsStatic && !owner.IsInterface && !CoreIntrinsics.RuntimeCatalogAnswers(method)
            && (owner.IsValueType && GenericDefFullName(owner) != "System.Nullable"
                || CoreIntrinsics.IsIntrinsicType(owner.FullName) && CoreIntrinsics.RuntimeOwnsTypeInfo(owner)
                || IntrinsicOwnerKey(owner) is not null || RoutesVirtualCall(method));
    }

    /// <summary>Whether the body of <paramref name="method"/> replays a callvirt of it, which
    /// picks the receiver's implementation itself: only a listed row names the body, and the
    /// owner's callvirt lowers inline. Such a body fills no slot, where a dispatching body
    /// would call itself, and its row enters it whatever slot the receiver has. A member
    /// that keeps its own IL replays nothing.</summary>
    internal bool ReplaysCallvirt(MethodInfo method) =>
        method.IsVirtual && _rowCallables.Contains(method) && !_addressedCallables.Contains(method)
        && !CoreIntrinsics.HasCallableBody(method, CallableBody.RealBody)
        && (method.DeclaringClass.IsInterface || !method.IsAbstract && !BindsOwnBody(method));

    /// <summary>Whether a row lowers every binding of virtual <paramref name="method"/>
    /// whatever the receiver (<see cref="CoreIntrinsics.TryFindCallableRow"/>): a call-token
    /// row lowers each callvirt, and a definition row's cut leaves the member's slots no
    /// body, so each binding replays the row.</summary>
    internal bool RoutesVirtualCall(MethodInfo method) =>
        method.IsVirtual && !method.IsAbstract && !LowersThroughIntrinsicOwner(method)
        && CoreIntrinsics.TryFindCallableRow(method, GenericDefFullName(method.DeclaringClass),
            out var definition, out var reference, out _)
        && (definition.EmitArm != InterceptEmitArm.Unspecified || reference.EmitArm != InterceptEmitArm.Unspecified);

    /// <summary>The reach effects a call token gives its target beyond the target itself,
    /// for a replayed body, which runs the target's call lowering without a token. Each is
    /// the core the scan's call case applies from the token. An effect read off the call
    /// site (a boxed argument, an ldtoken operand, a constrained prefix, a traced receiver
    /// or scheduler) takes its answer for a site it cannot trace. An async builder's
    /// state-machine drivers name the caller's own machine and replay no effect.</summary>
    private void ReachReplayedCallEffects(MethodInfo target)
    {
        var cls = target.DeclaringClass;
        if (CoreIntrinsics.MdComparerDefault.Matches(target))
            ReachDefaultComparer(target);
        NoteCompletedTaskRuntimeType(target.Module, target.Handle);
        // A generic owner is a TypeSpec parent, which the token's parent-name reads skip.
        string? owner = cls.GenericArity == 0 ? cls.FullName : null;
        string name = target.Name;
        var margs = target.Context.MethodArgs;
        if (margs.Length > 0)
        {
            if (IsGenericOrderingCall(owner, name))
            {
                ReachDefaultOrder(margs[0]);
                ReachSortComparerCompare(target.Signature);
            }
            if (IsArraySearch(owner, name) || IsSpanElementScan(owner, name))
            {
                ReachValueKeyEquality(margs[0], includeHash: false);
                if (IsSpanElementScan(owner, name))
                    ReachScanComparerEquals(target.Signature);
            }
            if (IsActivatorCreateInstance(owner, name))
                ReachActivatorCreateInstance(margs);
            if (IsMinMaxThrow(owner, name))
                ReachMinMaxBoundFormatting(margs);
            if (IsGenericJoinCall(owner, name))
                ReachJoinEnumeration(margs);
            NoteBoundAttributeReader(target);
        }
        else
        {
            if (ReachNonGenericOrderingReferences(owner, name) && target.Signature.ParameterTypes
                is [.., { Kind: TypeKind.Class, Class.FullName: "System.Collections.IComparer" }])
                ReachNonGenericArrayComparer();
            if (IsArraySearch(owner, name))
                NoteNonGenericArraySearch(null, 0);
            _arrayGetValueUsed |= owner == "System.Array" && name == "GetValue";
            if (IsObjectFormatter(owner, name) && TakesObject(target.Signature.ParameterTypes))
                NoteBoxedToStringDispatch();
            if (owner == "System.Array" && name == "Initialize")
                _runtimeArrayInitialize = true;
            if (IsStringJoinCall(owner, name))
                ReachStringJoinEnumeration(target.Signature);
        }
        if (IsThreadPoolWorkItemQueue(owner, name))
            ReachThreadPoolWorkItemExecute(target.Signature);
        if (owner == SynchronizationContextType && name == SetSynchronizationContextName)
            ReachSynchronizationContextPost(cls);
        HashSet<int>? entries = null;
        NoteTaskSchedulerDispatch(new SchedulerCall(target), ref entries);
        if (cls.GenericArity > 0)
            ReachComparerKeyEquality(cls);
        if (IsTaskCombinator(owner, name) && TaskCombinatorEnumerableElement(name, target.Signature) is { } tc)
            ReachTaskCombinatorEnumeration(tc);
        if (CoreIntrinsics.IsTaskExceptionSetterName(name) && CoreIntrinsics.IsTaskCompletionSourceOwner(cls))
            ReachTaskExceptionSequence(name, target.Signature);
        string ownerDefinition = GenericDefFullName(cls);
        if (IsCancellationType(owner) || IsCanceledTaskFactory(owner, name)
            || owner == "System.Threading.Tasks.Task" && name == "Run" && TaskRunUnwraps(target.Signature)
            || IsCompletionSourceCancel(ownerDefinition, name) || name == "SetException" && IsAsyncTaskBuilder(cls))
            ReachCancellationException();
        if (name == ".ctor" && ownerDefinition == "System.Threading.Tasks.ValueTask")
            ReachValueTaskSourceBridge(target.Signature);
    }

    private static bool IsMinMaxThrow(string? owner, string name) =>
        owner == "System.Math" && name == "ThrowMinMaxException";

    // A value-type bound is formatted through its own ToString.
    private void ReachMinMaxBoundFormatting(TypeDesc[] margs)
    {
        if (margs is [{ Kind: TypeKind.Class, Class: { IsValueType: true } bound }]
            && EffectiveToString(bound) is { } boundToString)
            Reach(boundToString);
    }

    private static bool IsGenericJoinCall(string? owner, string name) =>
        (owner, name) is ("System.String", "Join" or "Concat") or ("System.Text.StringBuilder", "AppendJoin");

    private void ReachJoinEnumeration(TypeDesc[] margs)
    {
        if (margs is not [{ } jt])
            return;
        // Formatting boxes an enum even when no array, typeof or box
        // instruction independently roots its runtime identity.
        if (jt is { Kind: TypeKind.Class, Class.IsEnum: true })
            NoteTypeIdentityClosure(jt);
        if (EnumerationDispatch(jt) is { } ed)
            ReachForEach(ed);
    }

    private static bool IsStringJoinCall(string? owner, string name) =>
        owner == "System.String" && name is "Join" or "Concat";

    // A string-element overload taking a generic operand lowers to the same loop.
    private void ReachStringJoinEnumeration(MethodSignature<TypeDesc> sig)
    {
        if (sig.ParameterTypes.Any(p => p is { Kind: TypeKind.Class, Class.GenericArity: > 0 })
            && EnumerationDispatch(TypeDesc.MakePrimitive(PrimitiveTypeCode.String)) is { } sed)
            ReachForEach(sed);
    }

    // A dispatch through (I)EqualityComparer<T> devirtualizes to the key's own equality.
    private void ReachComparerKeyEquality(ClassInfo comparer)
    {
        if (GenericDefFullName(comparer) is "System.Collections.Generic.EqualityComparer"
                or "System.Collections.Generic.IEqualityComparer"
            && comparer.Context.TypeArgs.Length >= 1)
            ReachValueKeyEquality(comparer.Context.TypeArgs[0]);
    }

    private static bool IsCancellationType(string? owner) =>
        owner is "System.Threading.CancellationTokenSource" or "System.Threading.CancellationToken";

    private static bool IsCanceledTaskFactory(string? owner, string name) =>
        name == "FromCanceled" && owner is "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask";

    // Only unwrapping Run overloads return the same task type as the delegate.
    // Explicit Run<Task<T>>(Func<Task<T>>) returns Task<Task<T>>.
    internal static bool TaskRunUnwraps(MethodSignature<TypeDesc> signature) =>
        signature.ParameterTypes is [{ Class.Context.TypeArgs: [{ } result] }, ..]
        && SameTypeArg(result, signature.ReturnType);

    private bool TaskRunUnwraps(Module module, EntityHandle handle, GenericContext context)
    {
        var reader = module.Reader;
        if (handle.Kind == HandleKind.MethodSpecification)
        {
            var spec = reader.GetMethodSpecification((MethodSpecificationHandle)handle);
            var args = spec.DecodeSignature(SigProvider, context).ToArray();
            return TaskRunUnwraps(MethodSpecSignature(module, spec, args));
        }
        return TaskRunUnwraps(handle.Kind == HandleKind.MethodDefinition
            ? reader.GetMethodDefinition((MethodDefinitionHandle)handle).DecodeSignature(SigProvider, context)
            : reader.GetMemberReference((MemberReferenceHandle)handle).DecodeMethodSignature(SigProvider, context));
    }

    private static bool IsCompletionSourceCancel(string? ownerDefinition, string name) =>
        name is "SetCanceled" or "TrySetCanceled" && ownerDefinition == "System.Threading.Tasks.TaskCompletionSource";

    /// <summary>Routes a member whose direct calls a cut row lowers to that row's
    /// replay. Reach asks it for a member reached without a call token.</summary>
    private bool TryNoteCutCallable(MethodInfo method)
    {
        if (ExecutionContextFlows && CoreIntrinsics.IsExecutionContextCut(method))
            return false;
        string owner = GenericDefFullName(method.DeclaringClass);
        if (!CoreIntrinsics.TryFindCallableRow(method, owner, out _, out _, out var specification))
            return false;
        if (specification.EmitArm == InterceptEmitArm.Unspecified)
            NoteInterceptFtnTarget(method);
        else if (!IsOpenGenericMethod(method) && IsCallableSpecificationForm(method, owner))
            NoteIntrinsicFtnTarget(method);
        else
            return false;
        return true;
    }

    // The shape tests the MethodSpecification askers make beside their rows.
    private bool IsCallableSpecificationForm(MethodInfo method, string owner)
    {
        string name = method.Name;
        if (CoreIntrinsics.MsMemoryExtSearchValues.Matches(owner, name))
            return IsMemoryExtSearchValuesForm(method.Signature);
        if (CoreIntrinsics.MsBuilderFormatWithTempSpace.Matches(owner, name)
            || CoreIntrinsics.MsEnumTryFormatUnconstrained.Matches(owner, name))
            return CoreIntrinsics.IsBuilderFormattingDeclaration(method.Module, method.Handle, owner, name);
        return true;
    }

    /// <summary>The closed <c>IComparer&lt;T&gt;</c> interface <paramref name="c"/>
    /// implements (transitively), or null. A concrete comparer passed to
    /// <c>span.Sort(TComparer)</c> is dispatched through this interface.</summary>
    private ClassInfo? FindComparerInterface(ClassInfo c)
    {
        for (var b = c; b is not null; b = b.BaseClass)
            foreach (var i in b.Interfaces)
            {
                if (GenericDefFullName(i) == "System.Collections.Generic.IComparer")
                    return i;
                if (FindComparerInterface(i) is { } nested)
                    return nested;
            }
        return null;
    }

    /// <summary>Reaches what the <see cref="CoreIntrinsics.MdComparerDefault"/> lowering
    /// returns in place of calling the getter.</summary>
    private void ReachDefaultComparer(MethodInfo getter) =>
        ReachDefaultComparerClass(DefaultComparerClassFor(getter.DeclaringClass.Context.TypeArgs[0])
            ?? throw new InvalidOperationException($"{getter.DeclaringClass.FullName} has no default comparer class"));

    /// <summary>Reaches the type of a <see cref="DefaultComparerObject"/>, whose Compare slot
    /// the comparer dispatches. The object is data, so no constructor runs.</summary>
    private void ReachDefaultComparerClass(ClassInfo comparer)
    {
        NoteForceEmit(comparer);
        ReachAllocatedType(comparer);
    }

    /// <summary>True if the handle is a <c>System.Activator.CreateInstance&lt;T&gt;()</c>
    /// MethodSpec — the generic factory lowered inline to <c>new T()</c>.</summary>
    private bool IsActivatorCreateInstanceSpec(Module module, MethodSpecificationHandle msh)
    {
        var ms = module.Reader.GetMethodSpecification(msh);
        return MethodSpecParentTypeName(module, ms) == "System.Activator"
            && MethodSpecMethodName(module, ms) == "CreateInstance";
    }

    private static bool IsActivatorCreateInstance(string? owner, string name) =>
        owner == "System.Activator" && name == "CreateInstance";

    // The synthesized `new T()`: T's public parameterless ctor and, for a reference
    // type, its allocation. Public-only, mirroring the emit verdict: the factory binds
    // only a public parameterless ctor, so a non-public one (Task<T>'s internal ctor)
    // is not reached — emit routes that T to the run-time MissingMethodException, not
    // to a ctor call. The emitted construction guards T's initializer itself.
    private void ReachActivatorCreateInstance(TypeDesc[] arguments)
    {
        if (arguments.Length == 0 || arguments[0].Kind != TypeKind.Class || arguments[0].Class is not { } acls)
            return;
        var publicDefaultCtor = PublicParameterlessCtor(acls);
        if (publicDefaultCtor is { Rva: not 0 } actor)
        {
            Reach(actor);
            ReachRootInitializer(actor);
        }
        if (!acls.IsValueType)
        {
            ReachAllocatedType(acls);
            if (acls.IsInterface || acls.IsAbstract || publicDefaultCtor is not { Rva: not 0 })
                NoteForceEmit(acls);
        }
        else if (acls.IntrinsicCppName is null && ParameterlessCtor(acls) is { } vctor
            && (!vctor.IsPublic || vctor.Rva == 0))
            NoteForceEmit(acls);
    }

    /// <summary>Whether a MemberReference's parent is System.Array, whose only Initialize
    /// is the parameterless one. The parent is compared in place.</summary>
    private static bool IsArrayInitializeRef(Module module, MemberReferenceHandle handle)
    {
        var reader = module.Reader;
        var parent = reader.GetMemberReference(handle).Parent;
        if (parent.Kind != HandleKind.TypeReference)
            return false;
        var tr = reader.GetTypeReference((TypeReferenceHandle)parent);
        return reader.StringComparer.Equals(tr.Name, "Array")
            && reader.StringComparer.Equals(tr.Namespace, "System");
    }

    /// <summary>The CreateDelegate capability. Any binding can run a runtime binder's
    /// delegate Clone, which arms <see cref="ReachRuntimeDelegateCloneReceivers"/> before
    /// the lowering sets <see cref="NeedsReflectionDelegateBind"/>. A user body's binding
    /// also turns on the invoke emission switch; a framework library binding its own
    /// members does not.</summary>
    private void NoteReflectionDelegateBind(Module module, bool named = false)
    {
        _reflectionDelegateBindScanned = true;
        if (named) _reflectionNamedDelegateBindUsed = true;
        NoteObjectEqualityDispatch();
        if (IsUserModule(module))
            _reflectionInvokeUsed = true;
    }

    /// <summary>The closed <c>GenericComparer&lt;T&gt;</c> backing
    /// <c>Comparer&lt;T&gt;.Default</c> for a comparable element type — instantiated and
    /// completed so its ctor/Compare are available — or null if GenericComparer`1 is not
    /// loaded (no CoreLib).</summary>
    internal ClassInfo? GenericComparerFor(TypeDesc elem) => CoreLibGenericFor("GenericComparer`1", elem);

    /// <summary>The closed <c>IComparer&lt;T&gt;</c> interface for an element type — what
    /// every comparer a sort/search dispatches (a user's, or a synthesized
    /// <c>Comparer&lt;T&gt;.Default</c>) is reached through. Null if IComparer`1 is not
    /// loaded (no CoreLib).</summary>
    internal ClassInfo? ComparerInterfaceFor(TypeDesc elem) => CoreLibGenericFor("IComparer`1", elem);

    /// <summary>A System.Collections.Generic definition of arity one closed over
    /// <paramref name="arg"/> and completed, or null if it is not loaded (no CoreLib).</summary>
    private ClassInfo? CoreLibGenericFor(string name, TypeDesc arg)
    {
        if (!TypeIndex().TryGetValue(("System.Collections.Generic", name), out var cands))
            return null;
        var (mod, tdh) = cands[0];
        var cls = Instantiate(mod, tdh, new[] { arg });
        EnsureCompleted(cls);
        return cls;
    }

    /// <summary>The closed <c>IEqualityComparer&lt;T&gt;</c> interface for an element type —
    /// the interface a user <c>class MyCmp : EqualityComparer&lt;T&gt;</c> (and a
    /// Dictionary/HashSet's <c>_comparer</c>) dispatches through. Null if IEqualityComparer`1
    /// is not loaded (no CoreLib). The interface is NOT intrinsic-mapped, so
    /// <see cref="EnsureCompleted"/> populates its <c>Methods</c>/<c>VtableSlot</c>
    /// normally — unlike the opaque <c>EqualityComparer&lt;T&gt;</c> base itself.</summary>
    internal ClassInfo? IEqualityComparerInterfaceFor(TypeDesc elem)
    {
        if (!TypeIndex().TryGetValue(("System.Collections.Generic", "IEqualityComparer`1"), out var cands))
            return null;
        var (mod, tdh) = cands[0];
        var cls = Instantiate(mod, tdh, new[] { elem });
        EnsureCompleted(cls);
        return cls;
    }

    /// <summary>The <c>EqualityComparer&lt;T&gt;</c> member an <c>IEqualityComparer&lt;T&gt;</c>
    /// binding takes for a receiver without an interface map, the default comparer: its
    /// callable answers <c>T</c>'s default operation for that receiver.</summary>
    internal MethodInfo? DefaultEqualityComparerMember(MethodInfo member)
    {
        if (member.DeclaringClass.Context.TypeArgs is not [var elem]
            || !TypeIndex().TryGetValue(("System.Collections.Generic", "EqualityComparer`1"), out var cands))
            return null;
        var cls = Instantiate(cands[0].Item1, cands[0].Item2, new[] { elem });
        EnsureCompleted(cls);
        MaterializeShellMethods(cls, member.Name);
        int arity = member.Signature.ParameterTypes.Length;
        foreach (var method in cls.Methods)
            if (!method.IsStatic && method.IsAbstract && method.Name == member.Name
                && method.Signature.ParameterTypes.Length == arity)
                return method;
        return null;
    }

    /// <summary>The non-generic comparer interface inherited by every
    /// <c>EqualityComparer&lt;T&gt;</c>. Its calls use the same default-object lowering as
    /// Tuple's structural equality path.</summary>
    internal ClassInfo? NonGenericEqualityComparerInterface()
    {
        if (!TypeIndex().TryGetValue(("System.Collections", "IEqualityComparer"), out var cands)
            || !cands[0].Item1.ClassMap.TryGetValue(cands[0].Item2, out var cls))
            return null;
        EnsureCompleted(cls);
        return cls;
    }

    /// <summary>If <paramref name="c"/>'s base chain reaches the intrinsic-opaque
    /// <c>EqualityComparer&lt;T&gt;</c> (the shape a user comparer subclass takes), the
    /// element type <c>T</c> it was closed at; otherwise null. Walks the base chain because
    /// the derivation may be indirect. The base's shape decode (<see cref="CompleteShape"/>)
    /// short-circuits on the intrinsic map before populating its interfaces, so the inherited
    /// <c>IEqualityComparer&lt;T&gt;</c> is invisible to the emitter's base-chain interface
    /// walk — <see cref="ReachAllocatedType"/> uses this to hand the concrete subclass the
    /// interface directly.</summary>
    internal TypeDesc? EqualityComparerElement(ClassInfo c)
    {
        for (var b = c.BaseClass; b is not null; b = b.BaseClass)
            if (b.IntrinsicCppName is not null
                && GenericDefFullName(b) == "System.Collections.Generic.EqualityComparer"
                && b.Context.TypeArgs.Length == 1)
                return b.Context.TypeArgs[0];
        return null;
    }

    /// <summary>Closed <c>IEqualityComparer&lt;T&gt;</c> interfaces (concrete AND their
    /// shared-generics canonical forms) some allocated comparer receiver carries — a user
    /// <c>EqualityComparer&lt;T&gt;</c> subclass, a direct implementer, a boxed struct
    /// comparer — precisely the ones a probe may name: the probe marks the interface
    /// used, so its type-info and the receiver's RenderItfTables row are emitted, and
    /// dispatching a real receiver through them is link-safe.</summary>
    private readonly HashSet<ClassInfo> _userComparerInterfaces = new();
    private bool _anyUserComparerSubclass;

    /// <summary>The closed <c>IEqualityComparer&lt;T&gt;</c> method (Equals / GetHashCode) a
    /// non-Default comparer receiver — an <c>EqualityComparer&lt;T&gt;</c>-typed call's
    /// receiver, or a MemoryExtensions span scan's trailing comparer operand
    /// — should dispatch through, but ONLY when an implementer for this element type was
    /// actually allocated (its interface type-info is therefore emitted). With no such
    /// implementer, every comparer value a program can normally hold is Default, so the
    /// caller's default-op is both correct and the only link-safe choice —
    /// routing through an un-emitted interface type-info would fail at C++ link time. (The
    /// span scans additionally keep their runtime guard on that arm, for the one receiver
    /// reachability cannot see: a reflection-built comparer.) The leading bool short-
    /// circuits the common (no-implementer) program before instantiating anything.</summary>
    internal MethodInfo? UserComparerInterfaceMethod(TypeDesc elem, string name)
    {
        if (!_anyUserComparerSubclass || IEqualityComparerInterfaceFor(elem) is not { } itf
            || !_userComparerInterfaces.Contains(itf))
            return null;
        foreach (var m in itf.Methods)
            if (!m.IsStatic && m.Name == name)
                return m;
        return null;
    }

    /// <summary>Whether an element type's default order is a devirtualized INLINE compare
    /// — a primitive, a string (ordinal), an enum (at its own width), or an intrinsic value
    /// type with a runtime three-way (Decimal/TimeSpan/DateTime/…). These need no comparer
    /// object at all, so the reachability must not drag <c>GenericComparer&lt;T&gt;</c> in
    /// behind a program that merely sorts ints. The emit's own branch order
    /// (MethodCompiler.TryCompareLValue) is what this mirrors.</summary>
    internal static bool HasInlineOrder(TypeDesc t) =>
        t.IsString
        || (t.Kind == TypeKind.Primitive && !t.IsObject)
        || t is { Kind: TypeKind.Class, Class.IsEnum: true }
        || MethodCompiler.IntrinsicValueTypeFn(t) is not null;

    /// <summary>The comparer object a sort/search site dispatches for an element's DEFAULT
    /// order: the <see cref="DefaultComparerClassFor"/> class. Null when T orders inline (see
    /// <see cref="HasInlineOrder"/> — no object needed), for System.Object, whose order
    /// MethodCompiler.TryCompareLValue emits inline too, and without CoreLib.</summary>
    internal ClassInfo? DefaultComparerFor(TypeDesc elem) =>
        HasInlineOrder(elem) || elem.IsObject || ComparerInterfaceFor(elem) is null
            ? null
            : DefaultComparerClassFor(elem);

    /// <summary>The concrete CoreLib identity behind <c>Comparer&lt;T&gt;.Default</c>.
    /// Inline ordering avoids an allocation at sort/search sites, but an explicit
    /// Default still needs the CLR's comparer family. These classes are field-less,
    /// so a shared body's layout serves the class its rgctx slot names.
    /// Null without CoreLib.</summary>
    internal ClassInfo? DefaultComparerClassFor(TypeDesc elem)
    {
        if (elem is { Kind: TypeKind.Class, Class: { IsValueType: true, IsEnum: false } nc }
            && nc.Context.TypeArgs is [var underlying] && GenericDefFullName(nc) == "System.Nullable")
            return CoreLibGenericFor("NullableComparer`1", underlying);
        if (elem is { Kind: TypeKind.Class, Class.IsEnum: true })
            return CoreLibGenericFor("EnumComparer`1", elem);
        return !elem.IsObject && (HasInlineOrder(elem) || IsComparableOfSelf(elem))
            ? GenericComparerFor(elem)
            : CoreLibGenericFor("ObjectComparer`1", elem);
    }

    /// <summary>The comparer classes whose <see cref="DefaultComparerObject"/> a body or
    /// dictionary slot names.</summary>
    internal HashSet<ClassInfo> DefaultComparerObjects { get; } = new();

    /// <summary>The address of the one object <c>Comparer&lt;T&gt;.Default</c> returns for the T
    /// that has <paramref name="comparer"/> as its <see cref="DefaultComparerClassFor"/>.
    /// The class has no fields, so the image holds the object as constant data.</summary>
    internal string DefaultComparerObject(ClassInfo comparer)
    {
        DefaultComparerObjects.Add(comparer);
        return "&" + comparer.CppDefaultComparerName;
    }

    /// <summary>Whether <paramref name="t"/> is assignable to <c>IComparable&lt;T&gt;</c> —
    /// the test that makes CoreLib order T by its typed <c>CompareTo</c>
    /// (<c>GenericComparer&lt;T&gt;</c>, <c>GenericArraySortHelper&lt;T&gt;</c>). A value type
    /// must implement that instantiation itself; a class or interface may implement
    /// <c>IComparable&lt;U&gt;</c> for any U it is reference-assignable to, through the
    /// interface's contravariant parameter.</summary>
    internal bool IsComparableOfSelf(TypeDesc t)
    {
        if (t is not { Kind: TypeKind.Class, Class: { } c })
            return false;
        for (var b = c; b is not null; b = b.BaseClass)
            EnsureCompleted(b);
        foreach (var itf in GetInterfaceClosure(c).Ordered)
            if (itf.Context.TypeArgs is [var u] && GenericDefFullName(itf) == "System.IComparable"
                && (c.IsValueType
                    ? u is { Kind: TypeKind.Class, Class: { } uc } && uc == c
                    : RefAssignable(t, u)))
                return true;
        return false;
    }

    /// <summary>A comparer <c>Compare</c> body <see cref="CppEmitter"/> replaces with the
    /// <c>ArgumentException</c> ("At least one object must implement IComparable.") real
    /// .NET raises there: <c>ObjectComparer&lt;T&gt;.Compare</c> for a value type T that does
    /// not implement non-generic <c>System.IComparable</c> — Comparer.Default then compares
    /// two distinct non-null boxes, neither of them IComparable, so every call throws, and
    /// the replacement boxes nothing (an intrinsic value type such as Vector128&lt;T&gt; has no
    /// <c>ti_</c> to box through) — and a <c>GenericComparer&lt;T&gt;</c> instantiated over a
    /// value type with no typed <c>CompareTo</c>, whose real <c>x.CompareTo(y)</c> binds
    /// nothing. A reference-type T keeps the real body: its boxes are the references
    /// themselves, and Comparer.Default's reference-equality and null arms answer before it
    /// throws.</summary>
    internal bool IsUnorderableComparerCompareBody(MethodInfo m)
    {
        if (m is not { IsStatic: false, Name: "Compare" }
            || m.DeclaringClass.Context.TypeArgs is not [{ Kind: TypeKind.Class, Class: { IsValueType: true } tc } t])
            return false;
        return GenericDefFullName(m.DeclaringClass) switch
        {
            "System.Collections.Generic.ObjectComparer" => !ImplementsNonGenericComparable(tc),
            "System.Collections.Generic.GenericComparer" => !HasInlineOrder(t) && TranspiledTypedCompareTo(tc) is null,
            _ => false,
        };
    }

    /// <summary>Whether a value type implements non-generic <c>System.IComparable</c>, which
    /// is all a boxed value needs for Comparer.Default to order it.</summary>
    private bool ImplementsNonGenericComparable(ClassInfo c)
    {
        EnsureCompleted(c);
        return GetInterfaceClosure(c).Ordered.Any(i => i.Context.TypeArgs.Length == 0 && i.FullName == "System.IComparable");
    }

    /// <summary>The typed <c>CompareTo(T)</c> a value type's DEFAULT order calls — its own,
    /// and only when it is a body dn2cpp actually transpiles. An intrinsic-mapped struct
    /// declares a real CompareTo in metadata whose body <see cref="Reach"/> cuts
    /// (Vector128&lt;T&gt; and the SIMD family: their bodies are emitted inline, never
    /// transpiled), so ordering a T by it would reach a method that is never emitted — a gap
    /// from inside a synthesized GenericComparer&lt;T&gt;, and from the inline BinarySearch
    /// compare a direct call to a symbol nothing ever defines.
    ///
    /// The <see cref="NonIntrinsic"/> rule for the ordering half — spelled against BOTH tests
    /// Reach's cut uses, not just the name table (a closed generic intrinsic is caught only by
    /// the second).</summary>
    internal static MethodInfo? TranspiledTypedCompareTo(ClassInfo c) =>
        EffectiveTypedCompareTo(c) is { } m
        && !CoreIntrinsics.IsIntrinsicType(m.DeclaringClass.FullName)
        && m.DeclaringClass.IntrinsicCppName is null
            ? m
            : null;

    /// <summary>Resolves the interface methods needed to enumerate an
    /// arbitrary <c>IEnumerable&lt;T&gt;</c> for <c>string.Join</c>/<c>Concat</c>:
    /// the closed <c>IEnumerable&lt;T&gt;.GetEnumerator</c>, the boxed
    /// <c>IEnumerator&lt;T&gt;.get_Current</c>, and the non-generic
    /// <c>IEnumerator.MoveNext</c> and <c>IDisposable.Dispose</c> (inherited by
    /// <c>IEnumerator&lt;T&gt;</c>).
    /// Each is dispatched on its declaring *interface* type-info, so only the
    /// element type T is needed — the concrete operand class never appears here.
    /// Returns null if the BCL enumeration interfaces are not loaded (no CoreLib).</summary>
    internal EnumerationMethods? EnumerationDispatch(TypeDesc elem)
    {
        // Any IEnumerable<char> enumeration can receive a string at runtime (a
        // full-length string-backed ReadOnlyMemory<char> surfaces the string object
        // itself), so wire String's dispatch map. Idempotent — NoteStringInterfaces
        // sets its state before calling back in here for the char triple.
        if (elem is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Char })
            NoteStringInterfaces();
        var idx = TypeIndex();
        if (!idx.TryGetValue(("System.Collections.Generic", "IEnumerable`1"), out var enCands)
            || !idx.TryGetValue(("System.Collections.Generic", "IEnumerator`1"), out var erCands))
            return null;

        var ienumerable = Instantiate(enCands[0].Item1, enCands[0].Item2, new[] { elem });
        EnsureCompleted(ienumerable);
        var ienumerator = Instantiate(erCands[0].Item1, erCands[0].Item2, new[] { elem });
        EnsureCompleted(ienumerator);

        var getEnum = ienumerable.Methods.FirstOrDefault(
            m => m.Name == "GetEnumerator" && m.Signature.ParameterTypes.Length == 0);
        var getCur = ienumerator.Methods.FirstOrDefault(m => m.Name == "get_Current");
        // MoveNext is declared on the non-generic IEnumerator that IEnumerator<T>
        // extends; find it among the closed enumerator's (already completed)
        // interface map rather than re-resolving the non-generic type by name.
        var moveNext = ienumerator.Interfaces
            .FirstOrDefault(i => i.FullName == "System.Collections.IEnumerator")
            ?.Methods.FirstOrDefault(m => m.Name == "MoveNext" && m.Signature.ParameterTypes.Length == 0);
        var dispose = ienumerator.Interfaces
            .FirstOrDefault(i => i.FullName == "System.IDisposable")
            ?.Methods.FirstOrDefault(m => m.Name == "Dispose" && m.Signature.ParameterTypes.Length == 0);

        if (getEnum is null || getCur is null || moveNext is null || dispose is null)
            return null;
        return new EnumerationMethods(getEnum, getCur, moveNext, dispose);
    }

    /// <summary>The interface methods an inline enumeration loop dispatches; see
    /// <see cref="EnumerationDispatch"/>.</summary>
    internal readonly record struct EnumerationMethods(
        MethodInfo GetEnumerator, MethodInfo GetCurrent, MethodInfo MoveNext, MethodInfo Dispose);

    /// <summary>Marks the three enumeration interface methods used so each allocated
    /// IEnumerable&lt;T&gt; collection's enumerator impl is emitted, and notes the
    /// three interface types referenced so their C++ struct typedefs exist — the
    /// Join/Concat dual path over an operand that may be an array names
    /// <c>IEnumerator&lt;T&gt;*</c> in its (runtime-dead-for-arrays but still compiled)
    /// enumerate branch even when no managed enumerator is ever allocated.</summary>
    private void ReachEnumeration(EnumerationMethods ed)
    {
        ReachUsedVirtual(ed.GetEnumerator);
        ReachUsedVirtual(ed.GetCurrent);
        ReachUsedVirtual(ed.MoveNext);
        NoteReferencedType(ed.GetEnumerator.DeclaringClass);
        NoteReferencedType(ed.GetCurrent.DeclaringClass);
        NoteReferencedType(ed.MoveNext.DeclaringClass);
    }

    /// <summary><see cref="ReachEnumeration"/> for a lowered foreach (the Join/Concat/
    /// AppendJoin and task-combinator loops), which also disposes its enumerator.</summary>
    private void ReachForEach(EnumerationMethods ed)
    {
        ReachEnumeration(ed);
        ReachUsedVirtual(ed.Dispose);
        NoteReferencedType(ed.Dispose.DeclaringClass);
    }

    /// <summary>Resolves the non-generic <c>System.Collections.IEnumerable</c> + its
    /// parameterless <c>GetEnumerator</c>, marks the dispatch used (so an array's map emits
    /// the non-generic <c>GetEnumerator</c> thunk that wraps the array in a fresh
    /// <c>SZArrayEnumerable&lt;object&gt;</c>) and notes the interface type (so its type-info
    /// is emitted). Lets <c>System.Array.GetEnumerator()</c> lower to a dispatch on the
    /// array's own SZArray map instead of a compile-time wrap.
    /// Null when the non-generic enumeration interface isn't loaded (no CoreLib).</summary>
    internal (ClassInfo Itf, MethodInfo GetEnumerator)? ReachNonGenericArrayEnumerator()
    {
        if (!TypeIndex().TryGetValue(("System.Collections", "IEnumerable"), out var cands)
            || !cands[0].Item1.ClassMap.TryGetValue(cands[0].Item2, out var itf))
            return null;
        var ge = itf.Methods.FirstOrDefault(
            m => m.Name == "GetEnumerator" && m.Signature.ParameterTypes.Length == 0);
        if (ge is null || ge.VtableSlot < 0)
            return null;
        ReachUsedVirtual(ge);
        NoteReferencedType(itf);
        return (itf, ge);
    }

    internal (ClassInfo Itf, MethodInfo Clone)? ReachArrayCloneInterface()
    {
        if (FindClassByFullName("System.ICloneable") is not { } itf)
            return null;
        var clone = itf.EnsureMembers().Methods.FirstOrDefault(m => m.Name == "Clone"
            && !m.IsStatic && m.Signature.ParameterTypes.Length == 0);
        if (clone is null || clone.VtableSlot < 0)
            return null;
        NoteArrayInterfaceDispatch(itf);
        ReachUsedVirtual(clone);
        NoteReferencedType(itf);
        return (itf, clone);
    }

    /// <summary>The support-shim type <paramref name="ns"/>.<paramref name="name"/>, or a
    /// hard failure naming the remedy. The transpiler synthesizes types out of
    /// Dn2Cpp.Runtime.dll on demand, and every such lowering has a tempting silent
    /// fallback: skip the wiring, emit slightly different C++. The program then
    /// transpiles, compiles and links, and dies at run time on the first construct that
    /// needed the shim. Fail here instead, whichever way the shim went missing — a CLI
    /// installed without its sibling shim, an old bundle, a stale shim that predates the
    /// type. <paramref name="need"/> names the construct that demanded it, so the
    /// message says what will not work rather than only what is absent.</summary>
    private List<(Module Module, TypeDefinitionHandle Handle)> RequireShimType(string ns, string name, string need)
    {
        if (TypeIndex().TryGetValue((ns, name), out var cands) && cands.Count > 0)
            return cands;
        throw new NotSupportedException(
            $"Dn2Cpp.Runtime.dll (dn2cpp's managed support shim) is not loaded, but {need} needs "
            + $"{ns}.{name}. Pass Dn2Cpp.Runtime.dll with -r, or place it next to the dn2cpp executable.");
    }

    internal MethodInfo ConsoleStandardStreamFactory()
    {
        const string Need = "opening a standard console stream";
        var (module, handle) = RequireShimType("Dn2Cpp.Runtime", "Dn2CppConsoleStream", Need)[0];
        if (!module.ClassMap.TryGetValue(handle, out var cls))
            throw new NotSupportedException("Dn2Cpp.Runtime.Dn2CppConsoleStream is unavailable in the loaded shim.");
        var factory = cls.EnsureMembers().Methods.FirstOrDefault(m => m.Name == "Open"
            && m.IsStatic && m.Rva != 0 && m.Signature.ParameterTypes is
                [{ Primitive: PrimitiveTypeCode.Int32 }, { Primitive: PrimitiveTypeCode.Int32 }]);
        if (factory is null || cls.BaseClass is null)
            throw new NotSupportedException("Opening a standard console stream requires the real CoreLib and a matching Dn2Cpp.Runtime.dll.");
        Reach(factory);
        DrainReachability();
        return factory;
    }

    private bool _usesConsoleOutWriter;

    // A formatting callback can be discovered as late as body lowering. Check
    // the input references up front so the route cannot change between writes
    // or passes. Exposing Out makes its monitor and NewLine observable. Buffer
    // overloads also need the writer, so all stdout calls must share its lock.
    private bool MayAccessConsoleOut()
    {
        foreach (var module in Modules)
        {
            var reader = module.Reader;
            foreach (var handle in reader.TypeReferences)
            {
                var type = reader.GetTypeReference(handle);
                if (!reader.StringComparer.Equals(type.Name, "Console")
                    || !reader.StringComparer.Equals(type.Namespace, "System"))
                    continue;
                foreach (var reference in reader.MemberReferences)
                {
                    var member = reader.GetMemberReference(reference);
                    if (member.Parent != handle)
                        continue;
                    string name = reader.GetString(member.Name);
                    if (name is "get_Out" or "SetOut" || name is "Write" or "WriteLine"
                        && IsConsoleBufferWrite(member.DecodeMethodSignature(SigProvider, GenericContext.Empty)))
                        return true;
                }
            }
        }
        return false;
    }

    private static bool IsConsoleBufferWrite(MethodSignature<TypeDesc> signature) =>
        signature.ParameterTypes is [{ Kind: TypeKind.SZArray }, ..]
        || signature.ParameterTypes is [var buffer] && CoreIntrinsics.IsCharSpan(buffer);

    private MethodInfo ConsoleWriterMethod(string name, MethodSignature<TypeDesc>? signature = null)
    {
        var (module, handle) = RequireShimType("Dn2Cpp.Runtime", "Dn2CppConsoleWriter", "console text output")[0];
        if (!module.ClassMap.TryGetValue(handle, out var owner) || owner.BaseClass is null)
            throw new NotSupportedException("Console text output requires CoreLib and a matching Dn2Cpp.Runtime.dll.");
        var method = owner.EnsureMembers().Methods.FirstOrDefault(m => m.IsStatic && m.Name == name && m.Rva != 0
            && (signature is { } sig ? SameParameterTypes(m.Signature, sig) : m.Signature.ParameterTypes.Length == 0))
            ?? throw new NotSupportedException($"Console.{name} requires a matching Dn2Cpp.Runtime.dll.");
        if (!Reachable.Contains(method))
        {
            Reach(method);
            DrainIfIdle();
        }
        return method;
    }

    // Discovery and lowering must agree on both the receiver and the virtual
    // slot. A formatter or writer override may itself redirect either stream.
    internal (MethodInfo? Getter, MethodInfo Target)? ConsoleWriterCall(string name, MethodSignature<TypeDesc> signature)
    {
        if (name is "get_Out" or "SetOut" or "SetError" || name == "get_Error" && signature.ReturnType.Class is not null)
            return (null, ConsoleWriterMethod(name, signature));
        if (!_usesConsoleOutWriter || name is not ("Write" or "WriteLine"))
            return null;
        if (signature.ParameterTypes is [{ IsString: true }, { Kind: TypeKind.SZArray }])
            return (null, ConsoleWriterMethod(name + "Format", signature));

        var getter = ConsoleWriterMethod("get_Out");
        var writer = FindClassByFullName("System.IO.TextWriter");
        var method = writer?.EnsureMembers().Methods.FirstOrDefault(m => m.IsVirtual && m.Name == name
            && SameParameterTypes(m.Signature, signature))
            ?? throw new NotSupportedException($"Console.{name} requires the matching TextWriter overload in CoreLib.");
        if (!_usedVirtualDecls.Contains(method) || !Reachable.Contains(method))
        {
            Reach(method);
            ReachUsedVirtual(method);
            DrainIfIdle();
        }
        return (getter, method);
    }

    /// <summary>The Console.WriteLine overloads the interpreter binds, with the suffix that
    /// names the runtime functions of each.</summary>
    internal static readonly (string Suffix, TypeDesc[] Parameters)[] InterpretedConsoleRows =
    {
        ("str", new[] { TypeDesc.MakePrimitive(PrimitiveTypeCode.String) }),
        ("empty", Array.Empty<TypeDesc>()),
        ("i4", new[] { TypeDesc.MakePrimitive(PrimitiveTypeCode.Int32) }),
        ("i8", new[] { TypeDesc.MakePrimitive(PrimitiveTypeCode.Int64) }),
        ("r8", new[] { TypeDesc.MakePrimitive(PrimitiveTypeCode.Double) }),
        ("bool", new[] { TypeDesc.MakePrimitive(PrimitiveTypeCode.Boolean) }),
    };

    /// <summary>The body of such a row in a patchable image whose compiled calls go through
    /// the current writer. Null in any other, whose rows write directly as its calls do.</summary>
    internal MethodInfo? InterpretedConsoleWrite(TypeDesc[] parameters) => _hotUpdateBase && _usesConsoleOutWriter
        ? ConsoleWriterMethod("InterpretedWriteLine", new MethodSignature<TypeDesc>(default,
            TypeDesc.MakePrimitive(PrimitiveTypeCode.Void), parameters.Length, 0, parameters.ToImmutableArray()))
        : null;

    internal MethodInfo StringBuilderFormatWithTempSpace(TypeDesc valueType)
    {
        var (module, handle) = RequireShimType("Dn2Cpp.Runtime", "StringBuilderFormat",
            "StringBuilder interpolation with a temporary buffer")[0];
        var methods = module.Reader.GetTypeDefinition(handle).GetMethods();
        var template = methods.Single(h => module.Reader.StringComparer.Equals(module.Reader.GetMethodDefinition(h).Name, "Append"));
        var method = InstantiateMethodOnClass(module.ClassMap[handle], module, template, new[] { valueType });
        Reach(method);
        DrainReachability();
        return method;
    }

    internal MethodInfo SingleJoinHelper()
    {
        const string missing = "Joining Single values requires Dn2Cpp.Runtime.StringJoin.Single from the matching Dn2Cpp.Runtime.dll.";
        if (!TypeIndex().TryGetValue(("Dn2Cpp.Runtime", "StringJoin"), out var candidates))
            throw new NotSupportedException(missing);
        foreach (var (module, handle) in candidates)
        {
            if (module.AssemblyName != "Dn2Cpp.Runtime" || !module.ClassMap.TryGetValue(handle, out var owner))
                continue;
            var join = owner.EnsureMembers().Methods.FirstOrDefault(m => m.Name == "Single" && m.IsStatic && m.Rva != 0
                && m.Signature.ReturnType.IsString && m.Signature.ParameterTypes is [{ IsString: true }, { Class: { } values }]
                && values.Context.TypeArgs is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Single }]
                && GenericDefFullName(values) == "System.Collections.Generic.IEnumerable");
            if (join is not null)
            {
                Reach(join);
                DrainReachability();
                return join;
            }
        }
        throw new NotSupportedException(missing);
    }

    /// <summary>The closed <c>Dn2Cpp.Runtime.SZArrayEnumerable&lt;elem&gt;</c> wrapper
    /// and its <c>(elem[])</c> constructor, instantiated, completed, allocated and
    /// fully reached (so its interface-dispatch tables are emitted). The emit-time
    /// boundary (a <c>T[]</c> used where <c>IEnumerable&lt;T&gt;</c> is expected) calls
    /// this to box the array into a real managed enumerable; reaching it during body
    /// compilation is fine — the emit fixpoint picks up the newly-reachable wrapper
    /// methods (same pattern the generic-on-first-use discovery relies on). A missing
    /// or stale shim throws (see RequireShimType): without the wrapper the array would
    /// carry no interface map and the first dispatch through it would abort at run time.</summary>
    internal (ClassInfo Cls, MethodInfo Ctor) SZArrayEnumerableFor(TypeDesc elem)
    {
        const string Need = "exposing an array as a collection interface";
        var cands = RequireShimType("Dn2Cpp.Runtime", "SZArrayEnumerable`1", Need);
        var (mod, tdh) = cands[0];
        var cls = Instantiate(mod, tdh, new[] { elem });
        EnsureCompleted(cls);
        var ctor = cls.Methods.FirstOrDefault(
            m => m.Name == ".ctor" && m.Signature.ParameterTypes is [{ Kind: TypeKind.SZArray }]);
        if (ctor is null)
            throw new NotSupportedException(
                "Dn2Cpp.Runtime.SZArrayEnumerable`1 has no (T[]) constructor: the loaded "
                + "Dn2Cpp.Runtime.dll is stale or does not match this dn2cpp. It is needed for "
                + Need + ".");
        ReachAllocatedType(cls);
        Reach(ctor);
        // ReachAllocatedType wires the wrapper's impl of every interface slot the
        // program actually dispatches (the consumer's foreach / Count / indexer /
        // Contains callvirts already marked those decls used-virtual in the scan, and
        // the wrapper's closed interfaces are the same Instantiate-deduped instances).
        // So only the used members are reached — the size-changing IList<T> members
        // (Add/Insert/Remove/...) stay unreached unless the program dispatches them,
        // and an unused IList<T>.Contains doesn't drag EqualityComparer<T> in.
        foreach (var itf in cls.Interfaces)
            NoteReferencedType(itf);
        // Reaching happens during emit (after the initial scan), so drain the scan
        // queue now to pull in the transitive closure of the just-reached wrapper
        // members (e.g. Contains -> IndexOf -> EqualityComparer<T>); the emit fixpoint
        // then compiles them.
        DrainReachability();
        return (cls, ctor);
    }

    /// <summary>If <paramref name="handle"/> is a <c>Task.WhenAll</c>/<c>WhenAny</c>
    /// call whose single parameter is an <c>IEnumerable&lt;Task&lt;T&gt;&gt;</c> (the
    /// non-array combinator overload — the emit lowers it to an inline interface-
    /// enumeration loop), returns the closed element task type whose enumeration must
    /// be reached, and whether the call is <c>WhenAny</c>; null otherwise. Handles both
    /// the generic (MethodSpec) and non-generic (MemberRef) forms.</summary>
    private (TypeDesc Elem, bool WhenAny)? TaskCombinatorEnumerableElement(Module module, EntityHandle handle, GenericContext ctx)
    {
        // The name gates are pure metadata-string reads (MethodSpec/MemberRef parent
        // and method name); they must be checked BEFORE the signature decode below,
        // because that decode is not free — it MINTS the closed generics its parameter
        // and return types name (AGENTS.md: "a signature read is a decode, and a decode
        // grows Compilation.Classes"). This helper runs for EVERY call token the scan
        // sees, and the overwhelming majority are not Task.WhenAll/WhenAny; decoding
        // each one's signature only to reject it mints specializations nothing else
        // references — including, when the scanned body belongs to an open generic
        // definition (ctx binds a slot to its own !0), the OPEN definition of a callee's
        // declaring type (e.g. SettingValue<!0> from a `callvirt SettingValue<!0>::get_Value`),
        // which then reaches the struct emitter as a placeholder-typed layout and throws
        // on a bare `!0`. Gate first, decode only on a real match.
        string? declName;
        string methodName;
        if (handle.Kind == HandleKind.MethodSpecification)
        {
            var msName = module.Reader.GetMethodSpecification((MethodSpecificationHandle)handle);
            declName = MethodSpecParentTypeName(module, msName);
            methodName = MethodSpecMethodName(module, msName);
        }
        else if (handle.Kind == HandleKind.MemberReference)
        {
            var mr = module.Reader.GetMemberReference((MemberReferenceHandle)handle);
            declName = MemberRefParentTypeName(module, (MemberReferenceHandle)handle);
            methodName = module.Reader.GetString(mr.Name);
        }
        else
            return null;

        if (!IsTaskCombinator(declName, methodName))
            return null;

        MethodSignature<TypeDesc> sig;
        if (handle.Kind == HandleKind.MethodSpecification)
        {
            var ms = module.Reader.GetMethodSpecification((MethodSpecificationHandle)handle);
            var margs = ms.DecodeSignature(SigProvider, ctx);
            var mctx = new GenericContext(System.Array.Empty<TypeDesc>(), margs.ToArray());
            sig = ms.Method.Kind == HandleKind.MethodDefinition
                ? module.Reader.GetMethodDefinition((MethodDefinitionHandle)ms.Method).DecodeSignature(SigProvider, mctx)
                : module.Reader.GetMemberReference((MemberReferenceHandle)ms.Method).DecodeMethodSignature(SigProvider, mctx);
        }
        else
            sig = module.Reader.GetMemberReference((MemberReferenceHandle)handle).DecodeMethodSignature(SigProvider, ctx);
        return TaskCombinatorEnumerableElement(methodName, sig);
    }

    private static bool IsTaskCombinator(string? owner, string name) =>
        owner == "System.Threading.Tasks.Task" && name is "WhenAll" or "WhenAny";

    private (TypeDesc Elem, bool WhenAny)? TaskCombinatorEnumerableElement(string name, MethodSignature<TypeDesc> sig) =>
        sig.ParameterTypes is [{ Kind: TypeKind.Class, Class: { } col }]
            && GenericDefFullName(col) == "System.Collections.Generic.IEnumerable"
            && col.Context.TypeArgs.Length == 1
            ? (col.Context.TypeArgs[0], name == "WhenAny")
            : null;

    private void ReachTaskExceptionSequence(string name, MethodSignature<TypeDesc> signature)
    {
        if (CoreIntrinsics.TaskExceptionSequenceElement(name, signature) is { } element
            && EnumerationDispatch(element) is { } enumeration)
            ReachForEach(enumeration);
    }

    private void ReachTaskCombinatorEnumeration((TypeDesc Elem, bool WhenAny) tc)
    {
        if (EnumerationDispatch(tc.Elem) is not { } ted)
            return;
        ReachForEach(ted);
        // WhenAny's loop compares the source's type-info with the
        // exact List<TTask> one, whose two-task rule .NET keeps. An
        // open or canonical element never reaches an emitted test.
        if (tc.WhenAny && !ContainsGenericVar(tc.Elem) && !ContainsCanonPlaceholder(tc.Elem)
            && ListOf(tc.Elem) is { } taskList)
            NoteTypeIdentityClosure(TypeDesc.MakeClass(taskList), keepSeed: false);
    }

    /// <summary>The closed <c>List&lt;T&gt;</c> for an element type, or null if List`1 is
    /// not loaded (no CoreLib). Only instantiated, never completed: callers want its
    /// type-info identity.</summary>
    internal ClassInfo? ListOf(TypeDesc elem)
    {
        if (!TypeIndex().TryGetValue(("System.Collections.Generic", "List`1"), out var cands))
            return null;
        var (mod, tdh) = cands[0];
        return Instantiate(mod, tdh, new[] { elem });
    }

    /// <summary>The C++ type-info symbol of System.OperationCanceledException once
    /// <see cref="ReachCancellationException"/> has emitted it, else null.</summary>
    internal string? CanceledExceptionTypeInfoName { get; private set; }
    internal FieldInfo? CanceledExceptionTokenField { get; private set; }

    /// <summary>The Task field on the exception a canceled await or wait synthesizes.</summary>
    internal FieldInfo? TaskCanceledExceptionTaskField { get; private set; }

    /// <summary>Force-reaches System.OperationCanceledException and
    /// System.Threading.Tasks.TaskCanceledException (type-info + base chain) when a
    /// program uses cancellation, so a CANCELED task / ThrowIfCancellationRequested can
    /// be registered to throw objects catchable by a typed
    /// <c>catch (OperationCanceledException)</c> even if the program itself only
    /// catches <c>Exception</c>.</summary>
    internal void ReachCancellationException()
    {
        if (CanceledExceptionTypeInfoName is not null)
            return;
        var corelib = Modules.FirstOrDefault(m => m.AssemblyName == "System.Private.CoreLib")
            ?? Modules.FirstOrDefault(m => m.AssemblyName == "mscorlib");
        if (corelib is null || RawMetadataDefinition(corelib, "System.OperationCanceledException") is not { } oce
            || !corelib.ClassMap.TryGetValue(oce, out var cls))
            return;
        // Runtime token access uses the real field offset and allocation extent,
        // including when no managed constructor or getter makes layout reachable.
        NoteForceEmit(cls);
        NoteReferencedType(cls);
        ReachAllocatedType(cls);
        CanceledExceptionTokenField = cls.Fields.FirstOrDefault(field => !field.IsStatic
            && field.Name == "_cancellationToken" && CppTypes.Of(field.Type) == "Dn2CppCancelToken")
            ?? throw new NotSupportedException("OperationCanceledException requires its CancellationToken storage field");
        CanceledExceptionTypeInfoName = cls.CppTypeInfoName;
        // TCE derives from OCE, so reaching it here keeps `catch (OperationCanceled
        // Exception)` matching a canceled task through the emitted base chain.
        if (RawMetadataDefinition(corelib, "System.Threading.Tasks.TaskCanceledException") is { } definition
            && corelib.ClassMap.TryGetValue(definition, out var tce))
        {
            // A synthesized TCE needs its inherited OCE storage, not a shell.
            NoteForceEmit(tce);
            NoteReferencedType(tce);
            ReachAllocatedType(tce);
            TaskCanceledExceptionTaskField = tce.Fields.FirstOrDefault(field => !field.IsStatic
                && field.Name == "_canceledTask" && CppTypes.Of(field.Type) == "Dn2CppTask*")
                ?? throw new NotSupportedException("TaskCanceledException requires its Task storage field");
        }
    }

    internal static bool IsBareParameterlessCtor(MethodInfo m) =>
        m.Name == ".ctor"
        && (m.Handle.IsNil
            ? !m.IsStatic && (m.Attributes & MethodAttributes.RTSpecialName) != 0
                && m.Signature.ParameterTypes.Length == 0 && m.Signature.Header.CallingConvention != SignatureCallingConvention.VarArgs
            : new RawConstructor(m.Module.Reader, m.Handle).IsBareDefault);

    internal static MethodInfo? ParameterlessCtor(ClassInfo c) =>
        c.EnsureMembers().Methods.LastOrDefault(IsBareParameterlessCtor);

    /// <summary>The loader-selected parameterless instance ctor when it is also
    /// <b>public</b>, or null. The generic factory <c>Activator.CreateInstance&lt;T&gt;()</c>
    /// (and <c>new T()</c> off it) reflects through <c>RuntimeType.CreateInstanceOfT</c>,
    /// which binds ONLY a public loader-selected parameterless ctor: a type whose last bare
    /// parameterless ctor is non-public (<c>Task&lt;T&gt;</c>'s internal ctor, a type with a
    /// private ctor) is uninstantiable there and yields a run-time
    /// <c>MissingMethodException</c>.</summary>
    internal static MethodInfo? PublicParameterlessCtor(ClassInfo c) =>
        ParameterlessCtor(c) is { IsPublic: true } ctor ? ctor : null;

    /// <summary>Reaches <paramref name="c"/>'s implementation of the virtual or
    /// interface slot declared by <paramref name="decl"/>, if it provides one.</summary>
    private void ReachVirtualImpl(ClassInfo c, MethodInfo decl)
    {
        _virtualCandidatePairs++;
        EnsureCompleted(c);   // the override lives in its vtable / interface impls
        if (decl.DeclaringClass.IsInterface)
        {
            if (ImplementsInterface(c, decl.DeclaringClass)
                && ResolveItfImplOrNull(c, decl) is { } impl)
            {
                // An integer primitive's ISpanFormattable::TryFormat impl
                // is lowered inline (dn2cpp_try_format_int|uint_c — see MethodCompiler /
                // TryEmitValueConstrained), so don't reach the real body even when the byte/
                // int is boxed (an allocated value type) and TryFormat is a used virtual slot.
                // The real body pulls in the whole System.Number.TryFormat* subtree (the
                // dominant remaining self-host cascade, reached from SRM SignatureDecoder).
                // The SAME row ReachConstrainedImpl and TryEmitValueConstrained ask, so
                // this boxed-dispatch cut cannot drift from the constrained one.
                if (CoreIntrinsics.CvIntegerTryFormat.Matches(impl.DeclaringClass.FullName, impl.Name))
                    return;
                // A sub-word integer's Object::ToString /
                // IFormattable::ToString impl is likewise never needed via a *boxed* value —
                // dn2cpp_object_tostring formats a boxed Byte/SByte/Int16/UInt16 directly from
                // its type-info (the handwritten dn2cpp_*_type carry a nullptr tostring slot),
                // so the real Byte.ToString body is dead. The direct-call edge is cut
                // in ResolveCallTarget, but a boxed sub-word + the Object.ToString used-virtual
                // slot still reached it here, re-rooting the same Number-format subtree onto
                // SRM SignatureDecoder.CheckHeader. Cut it so that cascade fully collapses.
                // The same row the boxed-ToString mouths ask; the row's predicate gates on the
                // NAME itself before delegating to IsInlineLoweredPrimitiveMember, which
                // covers Parse/TryParse/TryFormat too and would over-cut this slot.
                if (CoreIntrinsics.CvBoxedSubWordToString.Matches(impl.DeclaringClass.FullName, impl.Name))
                    return;
                // An enum's ISpanFormattable::TryFormat impl (inherited from System.Enum),
                // reached as a used virtual slot on a BOXED enum (EnumConverter.ConvertTo ->
                // Enum.System.ISpanFormattable.TryFormat). The real body pulls in
                // Enum.TryFormatPrimitiveDefault -> GetEnumInfo -> GetEnumValuesAndNames (an
                // InternalCall with no IL), so it must not enter the tree. Both mouths are
                // routed: the constrained one (interpolation) by TryEmitValueConstrained, the
                // boxed one by the enum interface map's slot, which CppEmitter points at
                // dn2cpp_enum_box_try_format rather than at the dispatch trap.
                if (CoreIntrinsics.CvEnumTryFormat.Matches(impl.DeclaringClass.FullName, impl.Name))
                    return;
                Reach(impl);
                return;
            }
            // The exact interface missed. It may still be dispatched on this receiver
            // through generic variance, which the runtime resolves and this closure did
            // not — the one asymmetry that turns a tree-shake into a null slot.
            ReachVariantItfImpl(c, decl);
            // …or through the SZArray reference-element fallback rules, whose dispatch is
            // again more generous than exact + variant.
            ReachArrayWrapperItfImpl(c, decl);
            return;
        }
        // Class virtual: the override sits at decl's slot in c's (longer) vtable,
        // which preserves base slot order. Only meaningful when c derives from the
        // declaring type.
        if (ClassVirtualTarget(c, decl) is { } over)
            Reach(over);
    }

    internal static MethodInfo? ClassVirtualTarget(ClassInfo receiver, MethodInfo declaration) =>
        DerivesFromOrIs(receiver, declaration.DeclaringClass)
            && declaration.VtableSlot >= 0 && declaration.VtableSlot < receiver.Vtable.Count
            ? receiver.Vtable[declaration.VtableSlot] : null;

    /// <summary>Reaches <paramref name="c"/>'s implementation of an interface slot it
    /// satisfies only through <b>generic variance</b>: a request for the covariant
    /// <c>ICovariant&lt;Animal&gt;</c> is served by an implemented
    /// <c>ICovariant&lt;Cat&gt;</c>, and a request for the contravariant
    /// <c>IContravariant&lt;Cat&gt;</c> by an implemented
    /// <c>IContravariant&lt;Animal&gt;</c>.
    ///
    /// <para>The mirror of the runtime's <c>dn2cpp_itf_variant_match</c>, and it has to
    /// be: the runtime resolves a variant dispatch against the receiver's real interface
    /// row, so an implementation this closure does not reach becomes a <em>null slot</em>
    /// the emitter fills in and the program jumps through. Reachability must be at least
    /// as generous as dispatch, never less. The per-argument test (<see cref="RefAssignable"/>)
    /// recurses when an argument is itself a variant instantiation
    /// (<c>ICovariant&lt;ICovariant&lt;Cat&gt;&gt;</c> to
    /// <c>ICovariant&lt;ICovariant&lt;Animal&gt;&gt;</c>), each nested level re-applying its
    /// own definition's mask — and the runtime side recurses identically, so the two accept
    /// exactly the same set at every depth.</para>
    ///
    /// <para>The correspondence is by <b>row index</b>, not signature: an interface
    /// method's <see cref="MethodInfo.VtableSlot"/> is its row within its own interface,
    /// and two instantiations of one generic definition have identical row order — which
    /// is the invariant the runtime's dispatch already rests on. A <c>SigKey</c> match
    /// cannot work here by construction: variance is precisely the case where the
    /// signatures differ (<c>Get():Cat</c> vs <c>Get():Animal</c>).</para>
    ///
    /// <para>Pre-filtered on the request being a closed generic whose definition declares
    /// an <c>in</c>/<c>out</c> parameter, so the used-virtual × allocated-type cross
    /// product this sits in is untouched for everything else.</para></summary>
    private void ReachVariantItfImpl(ClassInfo c, MethodInfo decl)
    {
        var want = decl.DeclaringClass;
        if (want.Context.TypeArgs.Length == 0)
            return;
        int mask = GenericVarianceMask(want);
        if (mask == 0)
            return;
        int row = decl.VtableSlot;
        if (row < 0)
            return;
        // Collect first, reach after: a Reach can complete classes and grow the model,
        // and the closure walk below is over the interface graph, not over Classes.
        List<MethodInfo>? impls = null;
        foreach (var have in GetInterfaceClosure(c).Ordered)
        {
            if (have == want || !VariantMatches(have, want, mask))
                continue;
            have.EnsureMembers();   // the interface's declarations ARE its rows
            var rows = have.Methods;
            if (row >= rows.Count)
                continue;
            if (ResolveItfImplOrNull(c, rows[row]) is { } impl)
                (impls ??= new List<MethodInfo>()).Add(impl);
        }
        if (impls is null)
            return;
        foreach (var impl in impls)
            Reach(impl);
    }

    /// <summary>Reaches the <c>Dn2Cpp.Runtime.SZArrayEnumerable&lt;A&gt;</c> wrapper's
    /// implementation of an interface slot that only the runtime's reference-element
    /// SZArray rules can land on — the dispatch arms of
    /// <c>dn2cpp_resolve_interface_walk</c> that exact matching and generic variance
    /// (<see cref="ReachVariantItfImpl"/>) cannot see. Two arms, mirroring the runtime
    /// exactly; like the variant mirror, reachability must be at least as generous as
    /// dispatch, or the served row holds a slot nothing filled and the dispatch is a
    /// null-pointer call:
    /// <list type="bullet">
    /// <item>the <b>covariant-element</b> arm: a request for one of the five SZArray
    /// generic collection interfaces (<c>DN2CPP_TF_ARRAY_GEN_ITF</c>) at element E is
    /// served for an A[] whose element A is reference-covariant to E — the CLR's
    /// array-interface rule (<c>FieldInfo[]</c> as the invariant
    /// <c>ICollection&lt;MemberInfo&gt;</c>), which lands on the wrapper's thunks
    /// both through the fallback table and through the canonical alias rows a shared
    /// body probes (<c>ICollection&lt;__CnRef&gt;</c> on <c>ti_arr_FieldInfo</c>);</item>
    /// <item>the <b>ref-erased</b> arm (<c>DN2CPP_TF_REF_ERASED_ITF</c>, stamped on
    /// <c>SZArrayEnumerable&lt;object&gt;</c> only): any instantiation of an
    /// implemented generic-interface definition whose arguments are ALL reference
    /// types is answered by the object-keyed row — the shape the shared fallback
    /// table and the enumerator it hands back are dispatched through.</item>
    /// </list>
    /// The correspondence is by row index, exactly as in
    /// <see cref="ReachVariantItfImpl"/> (variant and erased requests are precisely
    /// where signatures differ). Value-type elements/arguments never match either arm
    /// — a value-element array is answered by its own eagerly-wired per-element map
    /// (the value loop in <see cref="ExpandArrayEnumerableMaps"/>), an exact row the
    /// plain reach closure already fills, so the fallback arms never serve it.</summary>
    private void ReachArrayWrapperItfImpl(ClassInfo c, MethodInfo decl)
    {
        if (GenericDefFullName(c) is not "Dn2Cpp.Runtime.SZArrayEnumerable"
            || c.Context.TypeArgs is not [{ } elem] || elem.IsCanonPlaceholder)
            return;
        var want = decl.DeclaringClass;
        var wa = want.Context.TypeArgs;
        if (wa.Length == 0)
            return;
        bool allRefArgs = true;
        foreach (var a in wa)
        {
            if (ContainsCanonPlaceholder(a))
                return; // canonical alias rows share the concrete rows' slot pools
            allRefArgs &= IsReferenceArg(a);
        }
        int row = decl.VtableSlot;
        if (row < 0)
            return;
        bool serves =
            // ref-erased arm: the object wrapper answers any all-reference-argument
            // instantiation of a definition it implements (the walk below is the
            // implemented-definition filter).
            (elem.IsObject && allRefArgs)
            // covariant-element arm: the five SZArray collection definitions, one
            // reference argument, element reference-covariant to it. RefAssignable is
            // the transpiler's mirror of the runtime's dn2cpp_array_elem_assignable —
            // the reference half of dn2cpp_array_elem_covariant (the fallback arm
            // rejects value elements before asking, so the primitive/enum equivalence
            // breadth never applies there).
            || (wa.Length == 1 && IsReferenceArg(elem) && IsReferenceArg(wa[0])
                && GenericDefFullName(want) is "System.Collections.Generic.IEnumerable"
                    or "System.Collections.Generic.ICollection"
                    or "System.Collections.Generic.IList"
                    or "System.Collections.Generic.IReadOnlyList"
                    or "System.Collections.Generic.IReadOnlyCollection"
                && RefAssignable(elem, wa[0]));
        if (!serves)
            return;
        // Collect first, reach after — same discipline as ReachVariantItfImpl.
        List<MethodInfo>? impls = null;
        foreach (var have in GetInterfaceClosure(c).Ordered)
        {
            if (have == want
                || have.Module != want.Module || have.Handle != want.Handle
                || have.Context.TypeArgs.Length != wa.Length)
                continue;
            have.EnsureMembers();   // the interface's declarations ARE its rows
            var rows = have.Methods;
            if (row >= rows.Count)
                continue;
            if (ResolveItfImplOrNull(c, rows[row]) is { } impl)
                (impls ??= new List<MethodInfo>()).Add(impl);
        }
        if (impls is null)
            return;
        foreach (var impl in impls)
            Reach(impl);
    }

    /// <summary>Whether an implemented interface <paramref name="have"/> satisfies a
    /// request for <paramref name="want"/> under <paramref name="want"/>'s definition's
    /// per-parameter variance (see <see cref="GenericVarianceMask"/>): same definition,
    /// same arity, and every argument assignable in the direction its parameter declares
    /// (<c>out</c> forward, <c>in</c> backward, invariant exactly).</summary>
    private bool VariantMatches(ClassInfo have, ClassInfo want, int mask)
    {
        if (have.Module != want.Module || have.Handle != want.Handle)
            return false;
        var ha = have.Context.TypeArgs;
        var wa = want.Context.TypeArgs;
        if (ha.Length == 0 || ha.Length != wa.Length || ha.Length > MaxVarianceParams)
            return false;
        for (int i = 0; i < ha.Length; i++)
        {
            bool ok = ((mask >> (2 * i)) & 3) switch
            {
                VarianceCovariant => RefAssignable(ha[i], wa[i]),
                VarianceContravariant => RefAssignable(wa[i], ha[i]),
                _ => SameTypeArg(ha[i], wa[i]),
            };
            if (!ok)
                return false;
        }
        return true;
    }

    /// <summary>CLR reference-assignability between two closed type arguments — what the
    /// runtime's <c>dn2cpp_array_elem_assignable</c> decides. A value-type (or canonical
    /// placeholder) argument is invariant: an exact match only, which is also what the CLR
    /// says — variance applies to reference types alone.
    ///
    /// <para>Nested variance: when <paramref name="to"/> is itself a variant interface
    /// instantiation, an argument may be assignable to it by variance rather than by exact
    /// identity — either because it IS an instantiation of the same variant definition whose
    /// arguments sit the right way round (<c>ICovariant&lt;Cat&gt;</c> to
    /// <c>ICovariant&lt;Animal&gt;</c>), or because it IMPLEMENTS one
    /// (<c>Box&lt;Cat&gt;</c> to <c>ICovariant&lt;Animal&gt;</c>). This method recurses into
    /// <see cref="VariantMatches"/> for that, closing the mutual recursion — depth bounded by
    /// the finite type-argument nesting. It mirrors the runtime's variant tail on
    /// <c>dn2cpp_array_elem_assignable</c> exactly; the two must accept the same set, or a
    /// runtime match the closure did not reach lands the slot on the trap stub.</para></summary>
    private bool RefAssignable(TypeDesc from, TypeDesc to)
    {
        if (SameTypeArg(from, to))
            return true;
        if (!IsReferenceArg(from) || !IsReferenceArg(to))
            return false;
        if (to.IsObject)
            return true;
        if (from.Kind is TypeKind.SZArray or TypeKind.MDArray && to.Kind is TypeKind.SZArray or TypeKind.MDArray)
        {
            // T[] converts to a rank-one T[*], but not the reverse.
            int sourceRank = from.Kind == TypeKind.SZArray ? 1 : from.Rank;
            int targetRank = to.Kind == TypeKind.SZArray ? 1 : to.Rank;
            if (sourceRank != targetRank || (from.Kind == TypeKind.MDArray && to.Kind == TypeKind.SZArray))
                return false;
            var se = from.Element!;
            var de = to.Element!;
            return RefAssignable(se, de) || (ReducedArrayInteger(se) is { } code && code == ReducedArrayInteger(de));
        }
        // String signatures use a primitive descriptor; its interfaces live on the
        // CoreLib class just like those of other reference types.
        var fc = from.IsString ? FindClassByFullName("System.String") : from.Class;
        var tc = to.IsString ? FindClassByFullName("System.String") : to.Class;
        if (fc is null || tc is null)
            return false;
        if (DerivesFromOrIs(fc, tc) || ImplementsInterface(fc, tc))
            return true;
        // `to` variant? Then `from` may match it by variance. Gate on the mask (the same
        // pre-filter dn2cpp_itf_is_variant is on the runtime side) so exact-match arguments
        // pay nothing. Two shapes, mirroring the runtime walk: `from` is itself an
        // instantiation of `to`'s definition, or it implements one somewhere in its
        // interface closure.
        int vmask = GenericVarianceMask(tc);
        if (vmask == 0)
            return false;
        if (VariantMatches(fc, tc, vmask))
            return true;
        foreach (var itf in GetInterfaceClosure(fc).Ordered)
        {
            if (VariantMatches(itf, tc, vmask))
                return true;
        }
        return false;
    }

    // Mirrors dn2cpp_prim_elem_class: signed/unsigned pairs (including an enum's
    // underlying type) are interchangeable only as array elements, not as generic arguments.
    private static PrimitiveTypeCode? ReducedArrayInteger(TypeDesc t)
    {
        if (t.IsCanonPlaceholder)
            return null;
        var code = t.Kind == TypeKind.Primitive ? t.Primitive
            : t.Class is { IsEnum: true } e ? e.EnumUnderlying : PrimitiveTypeCode.Void;
        return code switch
        {
            PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte => PrimitiveTypeCode.SByte,
            PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16 => PrimitiveTypeCode.Int16,
            PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 => PrimitiveTypeCode.Int32,
            PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 => PrimitiveTypeCode.Int64,
            PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr => PrimitiveTypeCode.IntPtr,
            _ => null,
        };
    }

    /// <summary>Exact type-argument identity, decided by the same mangle the
    /// instantiation cache keys on — two arguments that mangle alike ARE one type.
    /// Routed through the cache's own element comparer so the two answers
    /// cannot drift, and no mangle strings are built per ask.</summary>
    internal static bool SameTypeArg(TypeDesc a, TypeDesc b) =>
        TypeArgsComparer.ElementEquals(a, b);

    /// <summary>Whether two methods have one <see cref="MethodInfo.SigKey"/>, one generic arity
    /// and the same classes in the key: it spells F&lt;int&gt;(int) like F(int), and a nested type
    /// without the type around it.</summary>
    private static bool SameSignature(MethodInfo a, MethodInfo b)
    {
        if (a.SigKey != b.SigKey || a.Context.MethodArgs.Length != b.Context.MethodArgs.Length
            || !SameClass(a.Signature.ReturnType, b.Signature.ReturnType))
            return false;
        for (int i = 0; i < a.Signature.ParameterTypes.Length; i++)
            if (!SameClass(a.Signature.ParameterTypes[i], b.Signature.ParameterTypes[i]))
                return false;
        return true;

        static bool SameClass(TypeDesc x, TypeDesc y)
        {
            while (x.Element is { } inner && y.Element is { } other)
                (x, y) = (inner, other);
            return x.Kind != TypeKind.Class || y.Kind != TypeKind.Class || SameTypeArg(x, y);
        }
    }

    /// <summary>Whether a closed type argument is a reference type, so variance may move
    /// it. A canonical-generics placeholder is deliberately NOT one: it stands for a whole
    /// layout group, and letting the probe cross between the canonical and the real world
    /// would reach bodies neither of them dispatches.</summary>
    private static bool IsReferenceArg(TypeDesc t) => !t.IsCanonPlaceholder && t.Kind switch
    {
        TypeKind.Class => t.Class is { IsValueType: false, IsEnum: false },
        TypeKind.SZArray or TypeKind.MDArray or TypeKind.External => true,
        TypeKind.Primitive => t.Primitive is PrimitiveTypeCode.Object or PrimitiveTypeCode.String,
        _ => false,
    };

    internal const int VarianceCovariant = 1;      // `out T`
    internal const int VarianceContravariant = 2;  // `in T`
    /// <summary>Type parameters the 2-bits-per-parameter variance mask can carry
    /// (int32 / 2 bits). Nothing in the BCL comes close; a wider definition simply
    /// reports "no variance" and keeps the exact-match behavior.</summary>
    internal const int MaxVarianceParams = 16;

    private readonly Dictionary<(int Module, int Token), int> _varianceMasks = new();

    /// <summary>The generic definition's per-parameter variance, 2 bits per parameter
    /// (parameter <c>i</c> at bits <c>2i</c>): 0 invariant, 1 <c>out</c>, 2 <c>in</c>.
    /// 0 for a definition with no variant parameter — which is the pre-filter every caller
    /// leans on, so it is cached per definition rather than re-read from metadata.
    /// The same encoding the emitter stamps on the definition's type-info for the
    /// runtime.</summary>
    internal int GenericVarianceMask(ClassInfo cls)
    {
        if (cls.GenericArity == 0 || cls.Context.TypeArgs.Length == 0)
            return 0;
        var key = (cls.Module.Index, SRME.GetToken(cls.Handle));
        if (_varianceMasks.TryGetValue(key, out var cached))
            return cached;
        int mask = 0;
        try
        {
            var reader = cls.Module.Reader;
            foreach (var gph in reader.GetTypeDefinition(cls.Handle).GetGenericParameters())
            {
                var gp = reader.GetGenericParameter(gph);
                if (gp.Index >= MaxVarianceParams)
                    continue;
                int v = (gp.Attributes & GenericParameterAttributes.VarianceMask) switch
                {
                    GenericParameterAttributes.Covariant => VarianceCovariant,
                    GenericParameterAttributes.Contravariant => VarianceContravariant,
                    _ => 0,
                };
                mask |= v << (2 * gp.Index);
            }
        }
        catch (Exception e) when (!IsMustEscape(e))
        {
            mask = 0;   // unreadable metadata -> no variance, exact matching only
        }
        _varianceMasks[key] = mask;
        return mask;
    }

    /// <summary>The suffix of the runtime helper that decides <c>castclass</c> and
    /// <c>isinst</c> for the type-info of <paramref name="t"/>. No type-info names a sealed
    /// type as its base, so that target takes one compare; any other class takes the base
    /// chain. The empty suffix is the full rule, for everything the runtime also matches
    /// another way: arrays, interfaces, variant delegates, Nullable, Array, ValueType and
    /// the types whose type-info the runtime defines.</summary>
    internal string TypeTestSuffix(TypeDesc t)
    {
        if (t.Kind == TypeKind.Primitive)
            return IsExactRuntimeType(t) ? "_sealed" : "";
        if (t is not { Kind: TypeKind.Class, Class: { IsInterface: false } cls }
            || GenericVarianceMask(cls) != 0
            || CoreIntrinsics.RuntimeTypeInfoSymbol(cls) is not null
            || cls.FullName is "System.Array" or "System.ValueType"
            || GenericDefFullName(cls) == "System.Nullable")
            return "";
        return IsExactRuntimeType(t) ? "_sealed" : "_class";
    }

    internal static bool DerivesFromOrIs(ClassInfo c, ClassInfo baseCls)
    {
        for (var b = c; b is not null; b = b.BaseClass)
            if (b == baseCls)
                return true;
        return false;
    }

    internal bool ImplementsInterface(ClassInfo c, ClassInfo itf) =>
        GetInterfaceClosure(c).Members.Contains(itf);

    // Match the emitted interface-table order: exact rows precede variant rows.
    internal MethodInfo? DelegateInterfaceTarget(ClassInfo receiver, MethodInfo declaration,
        IReadOnlyList<ClassInfo> interfaces)
    {
        var owner = declaration.DeclaringClass;
        if (interfaces.Contains(owner))
            return ResolveItfImplOrNull(receiver, declaration);
        int mask = GenericVarianceMask(owner);
        int slot = declaration.VtableSlot;
        if (mask == 0 || slot < 0)
            return null;
        foreach (var have in interfaces)
            if (VariantMatches(have, owner, mask) && slot < have.Methods.Count)
                return ResolveItfImplOrNull(receiver, have.Methods[slot]);
        return null;
    }

    /// <summary>Whether <paramref name="c"/> implements an instantiation of the
    /// definition of interface <paramref name="itf"/>.</summary>
    internal bool ImplementsInterfaceDefinition(ClassInfo c, ClassInfo itf)
    {
        foreach (var i in GetInterfaceClosure(c).Ordered)
            if (i.Module == itf.Module && i.Handle == itf.Handle)
                return true;
        return false;
    }

    // Comparer interfaces can be added after shape completion. A compilation-wide
    // version also invalidates closures that read the changed type as an ancestor.
    private int _interfaceClosureVersion;

    private InterfaceClosure GetInterfaceClosure(ClassInfo c)
    {
        // Shape reads only: an unfinished node makes this a temporary snapshot.
        // First-visit DFS order preserves candidate and reach order independently
        // of HashSet enumeration, including diamonds and inherited interfaces.
        if (c.InterfaceClosureCache is { } cached && cached.Version == _interfaceClosureVersion)
            return cached;
        var stack = new Stack<ClassInfo>();
        bool ready = PushDirectInterfaces(stack, c);
        var closure = new InterfaceClosure(_interfaceClosureVersion);
        while (stack.Count > 0)
        {
            var i = stack.Pop();
            if (!closure.Members.Add(i))
                continue;
            closure.Ordered.Add(i);
            ready &= PushDirectInterfaces(stack, i);
        }
        if (ready)
            c.InterfaceClosureCache = closure;
        return closure;
    }

    /// <summary>Pushes every interface directly implemented by <paramref name="x"/>
    /// or any class in its base chain onto <paramref name="stack"/>. Returns true
    /// when every base-chain node read was <see cref="ClassInfo.ShapeReady"/> — the
    /// closure-cache validity bit (a not-yet-completed specialization's interface
    /// list and base link are still to come, so a closure read through one is
    /// provisional and must not be stored).</summary>
    private static bool PushDirectInterfaces(Stack<ClassInfo> stack, ClassInfo x)
    {
        bool ready = true;
        for (var b = x; b is not null; b = b.BaseClass)
        {
            ready &= b.ShapeReady;
            foreach (var i in b.Interfaces)
                stack.Push(i);
        }
        return ready;
    }

    /// <summary>Resolves <paramref name="c"/>'s body for an interface method as
    /// ECMA-335 II.12.2 builds an interface map. Walking from <paramref name="c"/>,
    /// a level's MethodImpl wins, then a public virtual name-and-signature match
    /// on a level that lists the interface. A level that does not list it matches by
    /// name only the members its abstract base has no class method for, and otherwise
    /// contributes by overriding the class slot the selected body occupies.
    /// With no class body, the most specific interface override applies. A
    /// non-virtual member is never overridden: its slot holds its own body.</summary>
    internal MethodInfo? ResolveItfImplOrNull(ClassInfo c, MethodInfo itfMethod) =>
        ResolveItfImplOrNull(c, itfMethod, out _);

    /// <summary>The class method <paramref name="c"/>'s interface map selects for a virtual
    /// interface method, which can be abstract, or null where no class implements it.</summary>
    internal MethodInfo? ItfClassMethodOrNull(ClassInfo c, MethodInfo itfMethod)
    {
        var declaring = itfMethod.DeclaringClass;
        List<ClassInfo>? listing = null;
        MethodInfo? hit = null;
        for (var b = c; b is not null && hit is null; b = b.BaseClass)
        {
            b.EnsureMembers();
            hit = ExplicitInterfaceImplOrNull(b, itfMethod);
            if (hit is null && LevelListsInterface(b, declaring))
            {
                (listing ??= new List<ClassInfo>()).Add(b);
                hit = PublicVirtualImplOrNull(b, b, itfMethod);
            }
            else if (hit is null && AbstractBaseImplementing(b, declaring) is { } open
                && PublicVirtualImplOrNull(b, b, itfMethod) is { } own
                && ItfClassMethodOrNull(open, itfMethod) is null)
                hit = own;
        }
        // A listing level with an empty inherited slot fills it from the
        // public virtuals it inherits, base-most listing level first.
        if (hit is null && listing is not null)
            for (int i = listing.Count - 1; i >= 0 && hit is null; i--)
            {
                var stop = i + 1 < listing.Count ? listing[i + 1] : null;
                for (var b = listing[i].BaseClass; b is not null && b != stop && hit is null; b = b.BaseClass)
                    hit = PublicVirtualImplOrNull(b, listing[i], itfMethod);
            }
        // A type that does not implement the interface has no listing level;
        // any same-signature body answers.
        if (hit is null && listing is null)
            for (var b = c; b is not null && hit is null; b = b.BaseClass)
                if (b.MethodsNamed(itfMethod.Name) is { } named)
                    foreach (var m in named)
                        if (!m.IsStatic && m.Rva != 0 && SameSignature(m, itfMethod))
                        {
                            hit = m;
                            break;
                        }
        return hit;
    }

    /// <summary><see cref="ResolveItfImplOrNull(ClassInfo, MethodInfo)"/>, also
    /// reporting through <paramref name="ambiguous"/> that a null answer comes
    /// from sibling interface overrides with no most specific one: a call through
    /// that slot throws AmbiguousImplementationException rather than binding a
    /// body.</summary>
    internal MethodInfo? ResolveItfImplOrNull(ClassInfo c, MethodInfo itfMethod, out bool ambiguous)
    {
        ambiguous = false;
        if (!itfMethod.IsVirtual)
            return itfMethod.IsStatic || itfMethod.Rva == 0 ? null : itfMethod;
        if (ItfClassMethodOrNull(c, itfMethod) is { } hit)
            return ClassSlotBodyOrNull(c, hit);
        if (itfMethod.IsStatic)
            return null;
        // A derived interface's reabstraction, or sibling overrides with no most
        // specific one, leave the slot without a body.
        if (DerivedInterfaceImplOrNull(c, itfMethod, out ambiguous) is { } derived)
            return derived.IsAbstract ? null : derived;
        if (ambiguous)
            return null;
        // No class in the hierarchy provides an implementation. If the interface
        // method itself is a *default interface method* — a concrete (non-abstract)
        // instance body declared on the interface — the CLR binds the dispatch to
        // that default. Return it so the implementing type's interface slot points at
        // the default body rather than a null one, which would fault on dispatch (a
        // class that inherits an interface's default without overriding it, e.g.
        // ConsoleBackend inheriting IEmitBackend.ExternallyAllocatedClasses's default).
        // A truly abstract slot (Rva == 0) has no default and stays null.
        if (!itfMethod.IsStatic && !itfMethod.IsAbstract && itfMethod.Rva != 0)
            return itfMethod;
        return null;
    }

    /// <summary>The explicit body that the most specific interface deriving from
    /// <paramref name="itfMethod"/>'s declaring interface supplies for
    /// <paramref name="c"/>. Its MethodImpl row belongs to the derived interface,
    /// not to the implementing class. The selected interface derives from every
    /// other candidate; metadata order cannot decide between sibling overrides,
    /// which answer null and set <paramref name="ambiguous"/>.</summary>
    private MethodInfo? DerivedInterfaceImplOrNull(ClassInfo c, MethodInfo itfMethod, out bool ambiguous)
    {
        var candidates = new List<(ClassInfo Interface, MethodInfo Body)>();
        foreach (var itf in GetInterfaceClosure(c).Ordered)
        {
            if (itf == itfMethod.DeclaringClass
                || !ImplementsInterface(itf, itfMethod.DeclaringClass))
                continue;
            itf.EnsureMembers();
            if (ExplicitInterfaceImplOrNull(itf, itfMethod) is { } body)
                candidates.Add((itf, body));
        }
        return SelectMostSpecificInterfaceOverride(candidates, out ambiguous)?.Body;
    }

    // An abstract redeclaration still hides base overrides. Only the caller
    // decides whether the selected declaration supplies a callable body.
    private (ClassInfo Interface, TBody Body)? SelectMostSpecificInterfaceOverride<TBody>(
        List<(ClassInfo Interface, TBody Body)> candidates, out bool ambiguous)
    {
        ambiguous = false;
        (ClassInfo Interface, TBody Body)? selected = null;
        foreach (var candidate in candidates)
        {
            bool shadowed = false;
            foreach (var other in candidates)
                if (other.Interface != candidate.Interface
                    && ImplementsInterface(other.Interface, candidate.Interface))
                {
                    shadowed = true;
                    break;
                }
            if (shadowed)
                continue;
            if (selected is not null)
            {
                ambiguous = true;
                return null;
            }
            selected = candidate;
        }
        return selected;
    }

    internal static MethodInfo? ExplicitInterfaceImplOrNull(ClassInfo owner, MethodInfo declaration)
    {
        if (owner.ExplicitInterfaceImpls.TryGetValue(declaration, out var direct))
            return direct;
        // A signature decode can instantiate classes. Finish enumerating the
        // MethodImpl map before comparing signatures so that growth cannot
        // invalidate the walk.
        List<KeyValuePair<MethodInfo, MethodInfo>>? matches = null;
        foreach (var kv in owner.ExplicitInterfaceImpls)
            if (kv.Key.DeclaringClass.FullName == declaration.DeclaringClass.FullName
                && kv.Key.Name == declaration.Name)
                (matches ??= new List<KeyValuePair<MethodInfo, MethodInfo>>()).Add(kv);
        if (matches is not null)
            foreach (var kv in matches)
                if (SameSignature(kv.Key, declaration))
                    return kv.Value;
        return null;
    }

    /// <summary>Whether <paramref name="level"/>'s own InterfaceImpl rows name
    /// <paramref name="itf"/> or an interface inheriting it. Only such a level
    /// maps the interface by name; a base's listing does not count.</summary>
    private bool LevelListsInterface(ClassInfo level, ClassInfo itf)
    {
        foreach (var listed in level.Interfaces)
            if (listed == itf || ImplementsInterface(listed, itf))
                return true;
        return false;
    }

    /// <summary>The base of <paramref name="level"/> when it is abstract and implements
    /// <paramref name="itf"/>. Only such a base leaves members open to the methods of
    /// <paramref name="level"/>; below any other the interface map is settled.</summary>
    private ClassInfo? AbstractBaseImplementing(ClassInfo level, ClassInfo itf) =>
        level.BaseClass is { IsAbstract: true } open && ImplementsInterface(open, itf) ? open : null;

    // Only a public virtual can implement an interface method by name. An
    // abstract one still names the class slot a subclass fills. Substitution can
    // make methods alike (F(object) beside F(T) at T = object), so the definitions
    // decide wherever both spell, the interface method through the interface list
    // of level: a closed-equal method of another definition implements nothing, and
    // the caller's walk goes on to a base. Without class type arguments on level the
    // closed signatures already compare the definitions.
    private MethodInfo? PublicVirtualImplOrNull(ClassInfo owner, ClassInfo level, MethodInfo itfMethod)
    {
        MethodInfo? undecided = null;
        string? shape = null;
        if (owner.MethodsNamed(itfMethod.Name) is { } named)
            foreach (var m in named)
            {
                if (m.IsStatic || !m.IsVirtual || !m.IsPublic || (m.Rva == 0 && !m.IsAbstract)
                    || !SameSignature(m, itfMethod))
                    continue;
                bool? same = level.Context.TypeArgs.Length == 0 ? null
                    : SameDefinitionShape(shape ??= InterfaceMethodShape(level, itfMethod), DefinitionShape(level, m));
                if (same == true)
                    return m;
                if (same is null)
                    undecided ??= m;
            }
        return undecided;
    }

    /// <summary>The body <paramref name="c"/>'s vtable holds in the class slot
    /// <paramref name="body"/> owns: an interface map records the slot, so an
    /// override below the mapping level replaces the body, and an abstract slot
    /// binds none.</summary>
    private static MethodInfo? ClassSlotBodyOrNull(ClassInfo c, MethodInfo body)
    {
        int slot = ClassSlotOf(body);
        if (slot >= 0 && slot < c.Vtable.Count && c.Vtable[slot] is { } current)
            return current;
        return body.IsAbstract ? null : body;
    }

    /// <summary>The class slot <paramref name="body"/> owns, or -1.</summary>
    internal static int ClassSlotOf(MethodInfo body)
    {
        var owner = body.DeclaringClass;
        int slot = body.VtableSlot;
        return !owner.IsInterface && body.IsVirtual && slot >= 0
            && slot < owner.SlotOwners.Count && owner.SlotOwners[slot] == body ? slot : -1;
    }

    // ---- third-party custom async task types ----
    //
    // A library in the GDTask / UniTask mould declares its own task-like type
    // ([AsyncMethodBuilder(typeof(AsyncGDTaskMethodBuilder))] readonly struct GDTask)
    // and its own compiler builder. Transpiling that IL like any other is fatal twice
    // over:
    //
    //   * It cannot work. The builder's Start<TSM> is a `constrained. !!TSM callvirt
    //     IAsyncStateMachine::MoveNext` with no lowering, and its AwaitUnsafeOnCompleted
    //     closes the library's whole promise/pool machinery over every compiler-generated
    //     state machine in the program.
    //   * Termination is owed to on-demand member decode (CompleteMembers). GDTask<T>
    //     declares `GDTask<(bool IsCanceled, T Result)> SuppressCancellationThrow()` —
    //     the self-referential-signature shape — so eagerly decoding every method
    //     signature at completion would instantiate GDTask<(bool,X)>, then
    //     GDTask<(bool,(bool,X))>, without end, from `-r GDTask.dll` alone, no call
    //     required. On demand, an uncalled method's signature is never decoded, so
    //     the deeper GDTask never exists — for every generic, adopted or not.
    //
    // Adoption is still what makes the FIRST bullet go away, and it is still worth its
    // keep: the task type, its builder and its awaiter become IntrinsicCppName-mapped, so
    // CompleteShape leaves them empty shells — exactly as it already does for the BCL's
    // Task family, and for exactly the reason its comment there gives — and their members
    // are served from the intrinsic tables rather than their IL.
    //
    // The mapping follows the BCL member names and exact signature shapes required by
    // the async method and await patterns. An adopted type therefore answers to a BCL
    // dispatch key and every existing Task/ValueTask intrinsic case fires unchanged.
    // A member OUTSIDE that contract (GDTask.DelayFrame, .Forget(), .Status) has no BCL
    // counterpart, so a program that reaches one cannot run adopted at all. A MemberRef
    // pre-scan therefore
    // DECLINES the adoption of any assembly whose task/builder/awaiter is referenced
    // cross-assembly outside the mapped contract, and its real IL transpiles through the
    // general pipeline instead — the same route --no-adopt-async takes by hand. The scan
    // cannot see a same-assembly call (a MethodDef has no MemberRef row), so that one
    // still fails loud at emit naming the adoption and the manual opt-out; it is never
    // silently miscompiled.
    //
    // Discovery is best-effort and never throws: a shape that cannot be mapped is simply
    // not adopted and transpiles through the general pipeline. Throwing here would turn `-r` of any
    // assembly carrying an unmappable task-like type into a hard error even for a program
    // that never touches it.

    /// <summary>Registers every <c>[AsyncMethodBuilder]</c>-attributed task-like type in
    /// the loaded modules — with its builder and awaiter — in <see cref="_adoptedAsync"/>,
    /// then stamps the non-generic forms. Every ClassInfo that exists at this point is
    /// non-generic (Pass 1 holds the templates back) and no specialization has been
    /// created yet, so this loop plus <see cref="Instantiate"/>'s stamp cover every form.</summary>
    private void AdoptCustomAsyncTaskTypes()
    {
        // Validate the opt-out list BEFORE using it: a typo that silently fell back
        // to adoption would surface much later as the maximally confusing
        // "<Task type>::<member> has no intrinsic mapping".
        foreach (string name in _noAdoptAsync)
            if (!Modules.Any(m => string.Equals(m.AssemblyName, name, StringComparison.OrdinalIgnoreCase)))
                throw new NotSupportedException(
                    $"--no-adopt-async {name}: no loaded assembly has that simple name "
                    + $"(loaded: {string.Join(", ", Modules.Select(m => m.AssemblyName))})");
        var modules = Modules.Select(module => new RawAsyncModule
        {
            Index = module.Index, AssemblyName = module.AssemblyName, Reader = module.Reader,
        }).ToArray();
        RawAsyncModule RawModule(Module module) => modules.First(raw => raw.Index == module.Index);
        (RawAsyncModule Module, TypeDefinitionHandle Handle)? ResolveRawType(RawAsyncModule raw, TypeReferenceHandle handle)
        {
            var module = Modules.First(value => value.Index == raw.Index);
            var (owner, definition) = TemplateOrClassDef(ResolveTypeRef(module, handle));
            return owner is null ? null : (RawModule(owner), definition);
        }
        (RawAsyncModule Module, TypeDefinitionHandle Handle)? ResolveRawSerialized(string name)
        {
            var resolved = ResolveSerializedTypeDefinition(name);
            return resolved is { } value ? (RawModule(value.Module), value.Handle) : null;
        }
        var classifier = new RawAsyncAdoption(modules, ResolveRawType, ResolveRawSerialized,
            AttributeTypeName, Console.Error.WriteLine);
        foreach (var candidate in classifier.Classify(_noAdoptAsync))
            foreach (var row in candidate.Rows)
                _adoptedAsync.TryAdd((row.Module.Index, row.Handle), row.Mapping);
        if (_adoptedAsync.Count == 0)
            return;
        foreach (var cls in Classes)
            if (cls.IntrinsicCppName is null && AdoptedAsyncCpp(cls.Module, cls.Handle) is { } icn)
            {
                cls.IntrinsicCppName = icn;
                // Same rule as the intrinsic by-value case in Pass 1: a mapping with no
                // trailing '*' is a struct.
                if (!icn.EndsWith('*'))
                    cls.IsValueType = true;
            }
    }

    /// <summary>The C++ runtime struct an adopted async task-family type lowers to, or
    /// null. Probed by <see cref="Instantiate"/> for the closed forms.</summary>
    internal string? AdoptedAsyncCpp(Module module, TypeDefinitionHandle handle) =>
        _adoptedAsync.TryGetValue((module.Index, handle), out var v) ? v.Cpp : null;

    /// <summary>The BCL intrinsic dispatch key an adopted async task-family type's members
    /// answer to (its task/builder/awaiter member names are the BCL's), or null.</summary>
    public string? AdoptedAsyncKey(ClassInfo cls) =>
        _adoptedAsync.TryGetValue((cls.Module.Index, cls.Handle), out var v) ? v.Key : null;

    /// <summary>Whether <paramref name="cls"/> is an adopted task type through which a
    /// program can compare the tasks of two calls: a class, or a struct with an AsTask.
    /// Only .NET's own builders give several calls one task.</summary>
    public bool AdoptedTaskShowsIdentity(ClassInfo cls) =>
        AdoptedAsyncKey(cls) is { } key
        && (key == "System.Threading.Tasks.Task"
            || RawAsyncAdoption.HasMethodNamed(cls.Module.Reader,
                cls.Module.Reader.GetTypeDefinition(cls.Handle), "AsTask"));

    /// <summary>Whether this compilation adopted any custom async task type at all — the
    /// cheap guard the per-call-site dispatch probes take before doing any work.</summary>
    public bool HasAdoptedAsync => _adoptedAsync.Count > 0;

    /// <summary>The (module, TypeDef) a serialized attribute type name — <c>"Ns.B`1,
    /// TheAssembly, Version=..."</c> — names, or null when it is not a loaded type.
    /// <see cref="TypeIndex"/> is keyed on the RAW name (arity backtick included), which is
    /// exactly what an open generic builder serializes as.</summary>
    private (Module Module, TypeDefinitionHandle Handle)? ResolveSerializedTypeDefinition(string serialized)
    {
        int comma = serialized.IndexOf(',');
        string full = (comma >= 0 ? serialized[..comma] : serialized).Trim();
        if (full.Contains('+'))
            return null; // a nested builder: not a shape any real library uses
        int dot = full.LastIndexOf('.');
        var key = dot >= 0 ? (full[..dot], full[(dot + 1)..]) : ("", full);
        return TypeIndex().TryGetValue(key, out var c) && c.Count > 0 ? c[0] : null;
    }

    /// <summary>Whether a TypeDef's base is System.ValueType (a struct), from raw metadata
    /// — Pass 1.5 runs before Pass 2's base-type scan sets <see cref="ClassInfo.IsValueType"/>.</summary>
    internal static bool IsValueTypeDef(MetadataReader reader, TypeDefinition td) => td.BaseType switch
    {
        { IsNil: false, Kind: HandleKind.TypeDefinition } b =>
            TypeFullName(reader, (TypeDefinitionHandle)b) == "System.ValueType",
        { IsNil: false, Kind: HandleKind.TypeReference } b =>
            TypeRefFullName(reader, (TypeReferenceHandle)b) == "System.ValueType",
        _ => false,
    };

    /// <summary>The underlying type of the enum declared at <paramref name="handle"/>, or null
    /// for any other type. Its value__ field is a primitive whatever the type arguments, so an
    /// open definition has one too.</summary>
    internal static PrimitiveTypeCode? EnumStorage(Module module, TypeDefinitionHandle handle)
    {
        var reader = module.Reader;
        var td = reader.GetTypeDefinition(handle);
        string? parent = td.BaseType switch
        {
            { IsNil: false, Kind: HandleKind.TypeDefinition } b => TypeFullName(reader, (TypeDefinitionHandle)b),
            { IsNil: false, Kind: HandleKind.TypeReference } b => TypeRefFullName(reader, (TypeReferenceHandle)b),
            _ => null,
        };
        if (parent != "System.Enum")
            return null;
        foreach (var handleOfField in td.GetFields())
        {
            var field = reader.GetFieldDefinition(handleOfField);
            if ((field.Attributes & FieldAttributes.Static) != 0)
                continue;
            var signature = reader.GetBlobReader(field.Signature);
            signature.ReadSignatureHeader();
            return (PrimitiveTypeCode)signature.ReadSignatureTypeCode();
        }
        return null;
    }

    /// <summary>The kind bits of an open generic DEFINITION at <paramref name="handle"/> in
    /// <paramref name="m"/> — interface/abstract/sealed from its <see cref="TypeAttributes"/>,
    /// value-type from its base — for a SYNTHETIC <c>gendef_</c> handle to answer
    /// <c>Type.IsInterface</c>/<c>IsAbstract</c>/<c>IsValueType</c>/<c>IsSealed</c>.
    /// Used for a same-assembly open def a bare <c>typeof</c> named but no closed
    /// instantiation minted a natural gendef for; the cross-assembly (<c>External</c>) case
    /// has no ClassInfo to open and stays <see cref="GenericDefKind.Unknown"/>.</summary>
    public static GenericDefKind ResolveOpenGenericDefKind(Module m, TypeDefinitionHandle handle)
    {
        var reader = m.Reader;
        var td = reader.GetTypeDefinition(handle);
        var kind = GenericDefKind.Unknown;
        if ((td.Attributes & TypeAttributes.ClassSemanticsMask) == TypeAttributes.Interface)
            kind |= GenericDefKind.Interface | GenericDefKind.Abstract;   // an interface is abstract
        else if ((td.Attributes & TypeAttributes.Abstract) != 0)
            kind |= GenericDefKind.Abstract;
        if ((td.Attributes & TypeAttributes.Sealed) != 0)
            kind |= GenericDefKind.Sealed;
        if (IsValueTypeDef(reader, td))
            kind |= GenericDefKind.ValueType;
        bool isDelegate = td.BaseType switch
        {
            { IsNil: false, Kind: HandleKind.TypeDefinition } b =>
                CoreIntrinsicTypeMaps.IsDelegateBaseType(TypeFullName(reader, (TypeDefinitionHandle)b)),
            { IsNil: false, Kind: HandleKind.TypeReference } b =>
                CoreIntrinsicTypeMaps.IsDelegateBaseType(TypeRefFullName(reader, (TypeReferenceHandle)b)),
            _ => false,
        };
        if (isDelegate)
            kind |= GenericDefKind.Delegate;
        if (IsByRefLikeType(reader, td))
            kind |= GenericDefKind.ByRefLike;
        if (!td.GetDeclaringType().IsNil)
            kind |= GenericDefKind.Nested;
        for (var enclosing = td.GetDeclaringType(); !enclosing.IsNil;)
        {
            var outer = reader.GetTypeDefinition(enclosing);
            var visibility = outer.Attributes & TypeAttributes.VisibilityMask;
            if (visibility is not (TypeAttributes.Public or TypeAttributes.NestedPublic))
                kind |= GenericDefKind.HiddenEnclosing;
            enclosing = outer.GetDeclaringType();
        }
        return kind;
    }

    /// <summary>The declared type-parameter names of the generic definition at
    /// <paramref name="handle"/> in <paramref name="m"/>, comma-joined in declaration order
    /// ("TKey,TValue"), or null when the type declares none or its metadata is unreadable.
    /// Stamped on the <c>gendef_</c> handle so <c>Type.ToString()</c> spells
    /// <c>List`1[T]</c> as real .NET does; the names are display text only — dn2cpp
    /// materializes no <c>Type</c> for a type parameter. Ordinal-sorted by
    /// <see cref="GenericParameter.Index"/>, since metadata order is not guaranteed.</summary>
    public static string? GenericParamNames(Module m, TypeDefinitionHandle handle)
    {
        try
        {
            var reader = m.Reader;
            var byIndex = new SortedDictionary<int, string>();
            foreach (var gph in reader.GetTypeDefinition(handle).GetGenericParameters())
            {
                var gp = reader.GetGenericParameter(gph);
                string n = reader.GetString(gp.Name);
                // The names go into a C string literal; a metadata identifier is not
                // obliged to be one, so a name that cannot be spelled degrades the whole
                // list rather than emitting text that does not compile.
                foreach (char ch in n)
                    if (ch < ' ' || ch == '"' || ch == '\\')
                        return null;
                byIndex[gp.Index] = n;
            }
            return byIndex.Count == 0 ? null : string.Join(",", byIndex.Values);
        }
        catch (Exception e) when (!IsMustEscape(e))
        {
            return null;   // unreadable metadata -> ToString degrades to the bare FullName
        }
    }

    /// <summary>The SUBSTITUTION-INVARIANT ancestry of the open generic definition at
    /// <paramref name="handle"/>: its nearest ancestor class that names no type parameter —
    /// non-generic, or closed over fixed arguments (<c>class D&lt;T&gt; : B&lt;int&gt;</c>) —
    /// and every such interface in its transitive closure.
    ///
    /// <para>Substitution cannot touch a type that names no type parameter, so this set is
    /// identical for the definition and for every closed instantiation of it. That identity
    /// is what lets a <c>gendef_</c> shell carry the rows and answer
    /// <c>Type.IsAssignableFrom</c>; a relation spelled in the definition's own parameters
    /// (<c>IEnumerable&lt;T&gt;</c> ← <c>List&lt;&gt;</c>) stays False because no row can
    /// name one. A closed entry (<c>B&lt;int&gt;</c>) is materialized once, by the wiring
    /// pass (<paramref name="materialize"/>, Compilation.WireTypeofOpenGenericDefAncestry)
    /// — a reflected-over definition observably needs those type-infos, so its rows must
    /// not depend on unrelated code happening to instantiate them. Every later read is
    /// lookup-only and finds what the wiring minted; a close absent even then degrades to
    /// the walk stepping past it, the same monotone subset the emitter's definedness
    /// filter makes.</para>
    ///
    /// <para>The nearest invariant ancestor becomes the shell's base pointer, and its
    /// interface closure also joins the shell's own rows for interface enumeration.
    /// Definition metadata order precedes that ancestor's closure order, so the emitted
    /// row order is a pure function of the input.</para></summary>
    internal (ClassInfo? Base, List<ClassInfo> Interfaces) OpenGenericDefAncestry(
        Module m, TypeDefinitionHandle handle, bool materialize = false)
    {
        var itfs = new List<ClassInfo>();
        var seen = new HashSet<(int, TypeDefinitionHandle)>();
        ClassInfo? nearest = null;
        Module? node = m;
        var nodeHandle = handle;
        while (node is { } nm)
        {
            CollectArgumentFreeInterfaces(nm, nodeHandle, itfs, seen, materialize);
            var rawBase = BaseTypeHandleOf(nm, nodeHandle);
            var (bm, bh) = ResolveTypeDefRefSpec(nm, rawBase);
            if (bm is null)
                break;
            if (GenericArityOf(bm, bh) != 0)
            {
                if (ClosedInvariantClass(nm, rawBase, materialize) is { } closed)
                {
                    nearest = closed;
                    break;
                }
                node = bm;
                nodeHandle = bh;
                continue;
            }
            bm.ClassMap.TryGetValue(bh, out nearest);
            break;
        }
        if (nearest is not null)
            foreach (var itf in GetInterfaceClosure(nearest).Ordered)
                if (!itfs.Contains(itf))
                    itfs.Add(itf);
        return (nearest, itfs);
    }

    /// <summary>The by-NAME entry to <see cref="OpenGenericDefAncestry"/>, for a definition
    /// reached as a bare <c>typeof(D&lt;&gt;)</c> (no ClassInfo, only the backtick name).
    /// A name no loaded module declares yields an empty ancestry — the same degrade
    /// <see cref="OpenGenericDefFactsByName"/> makes.</summary>
    internal (ClassInfo? Base, List<ClassInfo> Interfaces) OpenGenericDefAncestryByName(
        string defName, bool materialize = false) =>
        OpenGenericDefHandleByName(defName) is { } d
            ? OpenGenericDefAncestry(d.Module, d.Handle, materialize)
            : (null, new List<ClassInfo>());

    /// <summary>Appends every substitution-invariant interface reachable from
    /// <paramref name="handle"/>'s own interface list: non-generic ones, closed ones over
    /// fixed arguments (<c>I&lt;string&gt;</c>), and — recursing THROUGH the
    /// generic entries either way — a generic interface's closure can still hold
    /// argument-free members (<c>IEnumerable&lt;T&gt;</c> is an <c>IEnumerable</c>).</summary>
    private void CollectArgumentFreeInterfaces(Module m, TypeDefinitionHandle handle,
        List<ClassInfo> itfs, HashSet<(int, TypeDefinitionHandle)> seen, bool materialize)
    {
        if (!seen.Add((m.Index, handle)))
            return;
        var reader = m.Reader;
        InterfaceImplementationHandleCollection impls;
        try
        {
            impls = reader.GetTypeDefinition(handle).GetInterfaceImplementations();
        }
        catch (Exception e) when (!IsMustEscape(e))
        {
            return;
        }
        foreach (var iih in impls)
        {
            var raw = reader.GetInterfaceImplementation(iih).Interface;
            var (im, ih) = ResolveTypeDefRefSpec(m, raw);
            if (im is null)
                continue;
            if (GenericArityOf(im, ih) != 0)
            {
                if (ClosedInvariantClass(m, raw, materialize) is { } closed && !itfs.Contains(closed))
                    itfs.Add(closed);
                CollectArgumentFreeInterfaces(im, ih, itfs, seen, materialize);
            }
            else if (im.ClassMap.TryGetValue(ih, out var itf) && !itfs.Contains(itf))
                itfs.Add(itf);
        }
    }

    private static EntityHandle BaseTypeHandleOf(Module m, TypeDefinitionHandle handle)
    {
        try
        {
            return m.Reader.GetTypeDefinition(handle).BaseType;
        }
        catch (Exception e) when (!IsMustEscape(e))
        {
            return default;
        }
    }

    private static int GenericArityOf(Module m, TypeDefinitionHandle handle)
    {
        try
        {
            return m.Reader.GetTypeDefinition(handle).GetGenericParameters().Count;
        }
        catch (Exception e) when (!IsMustEscape(e))
        {
            return 0;
        }
    }

    /// <summary>A TypeDefOrRefOrSpec resolved to the (module, TypeDef) of its DEFINITION.
    /// A TypeSpec is read off the signature BLOB rather than decoded: its GENERICINST names
    /// the open template, which is exactly what an argument-free walk wants, and decoding it
    /// would instantiate a specialization the load set never asked for. Null module when the
    /// load set does not carry the target.</summary>
    private (Module?, TypeDefinitionHandle) ResolveTypeDefRefSpec(Module m, EntityHandle h)
    {
        switch (h.IsNil ? HandleKind.Blob : h.Kind)
        {
            case HandleKind.TypeDefinition:
                return (m, (TypeDefinitionHandle)h);
            case HandleKind.TypeReference:
                return TemplateOrClassDef(ResolveTypeRef(m, (TypeReferenceHandle)h));
            case HandleKind.TypeSpecification:
                try
                {
                    var blob = m.Reader.GetBlobReader(
                        m.Reader.GetTypeSpecification((TypeSpecificationHandle)h).Signature);
                    var tc = blob.ReadSignatureTypeCode();
                    if (tc == SignatureTypeCode.GenericTypeInstance)
                        tc = blob.ReadSignatureTypeCode();
                    if (tc != SignatureTypeCode.TypeHandle)
                        return (null, default);
                    var inner = blob.ReadTypeHandle();
                    // A GENERICINST names a TypeDef or TypeRef; anything else is not a
                    // shape this walk can open, and re-entering would not terminate.
                    return inner.Kind == HandleKind.TypeSpecification
                        ? (null, default)
                        : ResolveTypeDefRefSpec(m, inner);
                }
                catch (Exception e) when (!IsMustEscape(e))
                {
                    return (null, default);
                }
            default:
                return (null, default);
        }
    }

    /// <summary>The ClassInfo of a substitution-invariant closed TypeSpec — a GENERICINST
    /// whose blob names no VAR/MVAR, e.g. <c>B&lt;int&gt;</c> under
    /// <c>class D&lt;T&gt; : B&lt;int&gt;</c>. With <paramref name="materialize"/> the
    /// decode runs the real provider and MINTS the close (the wiring pass, inside the emit
    /// fixpoint); without it the decode answers from the existing instance table only, so
    /// a close nothing minted yields null instead of a fresh shell — the post-fixpoint
    /// emitter reads must not grow the emit set. The VAR/MVAR probe walks the signature
    /// grammar, so only a genuine parameter occurrence disqualifies — a compressed-integer
    /// byte (an arg count of 19, say) cannot collide with the codes.</summary>
    private ClassInfo? ClosedInvariantClass(Module m, EntityHandle h, bool materialize)
    {
        if (h.IsNil || h.Kind != HandleKind.TypeSpecification)
            return null;
        try
        {
            var spec = m.Reader.GetTypeSpecification((TypeSpecificationHandle)h);
            if (spec.DecodeSignature(ParameterMentionProbe.Instance, null))
                return null;
            if (materialize)
            {
                var d = spec.DecodeSignature(SigProvider, null);
                return d.Kind != TypeKind.Class ? null : d.Class;
            }
            var lookup = new LookupOnlySignatureProvider(this);
            var t = spec.DecodeSignature(lookup, null);
            return lookup.Missed || t.Kind != TypeKind.Class ? null : t.Class;
        }
        catch (Exception e) when (!IsMustEscape(e))
        {
            return null;
        }
    }

    /// <summary>A <see cref="SignatureProvider"/> whose GENERICINST arm answers from
    /// <see cref="InstancesFor"/> instead of <see cref="Instantiate"/>: a hit returns the
    /// existing close, a miss sets <see cref="Missed"/> and the caller discards the decode.
    /// Everything else delegates to the real provider.</summary>
    private sealed class LookupOnlySignatureProvider : ISignatureTypeProvider<TypeDesc, object?>
    {
        private readonly Compilation _c;
        internal bool Missed;

        internal LookupOnlySignatureProvider(Compilation c) => _c = c;

        public TypeDesc GetGenericInstantiation(TypeDesc genericType, ImmutableArray<TypeDesc> typeArguments)
        {
            if (!Missed && genericType.Kind == TypeKind.Template
                && _c.InstancesFor(genericType.TemplateModule!, genericType.TemplateHandle)
                     .TryGetValue(typeArguments.ToArray(), out var cls))
                return TypeDesc.MakeClass(cls);
            Missed = true;
            return genericType;
        }

        public TypeDesc GetPrimitiveType(PrimitiveTypeCode typeCode) => _c.SigProvider.GetPrimitiveType(typeCode);
        public TypeDesc GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            _c.SigProvider.GetTypeFromDefinition(reader, handle, rawTypeKind);
        public TypeDesc GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            _c.SigProvider.GetTypeFromReference(reader, handle, rawTypeKind);
        public TypeDesc GetSZArrayType(TypeDesc elementType) => _c.SigProvider.GetSZArrayType(elementType);
        public TypeDesc GetArrayType(TypeDesc elementType, ArrayShape shape) => _c.SigProvider.GetArrayType(elementType, shape);
        public TypeDesc GetByReferenceType(TypeDesc elementType) => _c.SigProvider.GetByReferenceType(elementType);
        public TypeDesc GetPointerType(TypeDesc elementType) => _c.SigProvider.GetPointerType(elementType);
        public TypeDesc GetFunctionPointerType(MethodSignature<TypeDesc> signature) => _c.SigProvider.GetFunctionPointerType(signature);
        public TypeDesc GetGenericMethodParameter(object? genericContext, int index) =>
            _c.SigProvider.GetGenericMethodParameter(genericContext, index);
        public TypeDesc GetGenericTypeParameter(object? genericContext, int index) =>
            _c.SigProvider.GetGenericTypeParameter(genericContext, index);
        public TypeDesc GetModifiedType(TypeDesc modifier, TypeDesc unmodifiedType, bool isRequired) => unmodifiedType;
        public TypeDesc GetPinnedType(TypeDesc elementType) => elementType;
        public TypeDesc GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
    }

    /// <summary>Decodes to "does this signature mention a VAR/MVAR anywhere?" — the
    /// substitution-invariance test <see cref="ClosedInvariantClass"/> runs before the
    /// real decode. Stateless; composites OR their children, leaves are false.</summary>
    private sealed class ParameterMentionProbe : ISignatureTypeProvider<bool, object?>
    {
        internal static readonly ParameterMentionProbe Instance = new();

        public bool GetGenericTypeParameter(object? genericContext, int index) => true;
        public bool GetGenericMethodParameter(object? genericContext, int index) => true;

        public bool GetGenericInstantiation(bool genericType, ImmutableArray<bool> typeArguments)
        {
            if (genericType)
                return true;
            foreach (bool arg in typeArguments)
                if (arg)
                    return true;
            return false;
        }

        public bool GetFunctionPointerType(MethodSignature<bool> signature)
        {
            if (signature.ReturnType)
                return true;
            foreach (bool p in signature.ParameterTypes)
                if (p)
                    return true;
            return false;
        }

        public bool GetPrimitiveType(PrimitiveTypeCode typeCode) => false;
        public bool GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => false;
        public bool GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => false;
        public bool GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
        public bool GetSZArrayType(bool elementType) => elementType;
        public bool GetArrayType(bool elementType, ArrayShape shape) => elementType;
        public bool GetByReferenceType(bool elementType) => elementType;
        public bool GetPointerType(bool elementType) => elementType;
        public bool GetModifiedType(bool modifier, bool unmodifiedType, bool isRequired) => modifier || unmodifiedType;
        public bool GetPinnedType(bool elementType) => elementType;
    }

    /// <summary>A TypeDef's arity-stripped full name (<c>GDTask`1</c> -> "GodotTask.GDTask"),
    /// the key the intrinsic maps use.</summary>
    private static string DefFullName(MetadataReader reader, TypeDefinition td)
    {
        string ns = reader.GetString(td.Namespace);
        string nm = StripArity(reader.GetString(td.Name));
        return string.IsNullOrEmpty(ns) ? nm : ns + "." + nm;
    }

    /// <summary>True if the type carries IsByRefLikeAttribute (a C# ref struct).
    /// Such types are never boxed, so their virtual slots are never dispatched.</summary>
    private static bool IsByRefLikeType(MetadataReader reader, TypeDefinition td)
    {
        foreach (var cah in td.GetCustomAttributes())
        {
            var ca = reader.GetCustomAttribute(cah);
            if (AttributeTypeName(reader, ca) == "System.Runtime.CompilerServices.IsByRefLikeAttribute")
                return true;
        }
        return false;
    }

    /// <summary>The full name of a custom attribute's type (its constructor's
    /// declaring type), resolving both the MethodDef (within-assembly) and MemberRef
    /// (cross-assembly) constructor forms; null if it can't be resolved. Internal:
    /// the Godot backend's attribute probes ([Export]/[Signal]) share this instead
    /// of carrying their own copies of the two-form resolution.</summary>
    internal static string? AttributeTypeName(MetadataReader reader, CustomAttribute ca) =>
        ca.Constructor.Kind switch
        {
            HandleKind.MethodDefinition =>
                TypeFullName(reader, reader.GetMethodDefinition((MethodDefinitionHandle)ca.Constructor).GetDeclaringType()),
            HandleKind.MemberReference =>
                reader.GetMemberReference((MemberReferenceHandle)ca.Constructor).Parent switch
                {
                    { Kind: HandleKind.TypeReference } p => TypeRefFullName(reader, (TypeReferenceHandle)p),
                    { Kind: HandleKind.TypeDefinition } p => TypeFullName(reader, (TypeDefinitionHandle)p),
                    _ => null,
                },
            _ => null,
        };

    /// <summary>True when the field carries [System.ThreadStaticAttribute] (a BCL
    /// attribute DecodeCustomAttributes drops unless user code typeof-names it, and this
    /// read must work regardless — so detected by name). Used to emit the static field
    /// as thread_local.</summary>
    private static bool HasThreadStatic(MetadataReader reader, FieldDefinition fd)
    {
        foreach (var cah in fd.GetCustomAttributes())
            if (AttributeTypeName(reader, reader.GetCustomAttribute(cah)) == "System.ThreadStaticAttribute")
                return true;
        return false;
    }

    /// <summary>Detects the interop attributes the transpiler honors on a method, in
    /// one walk over its custom attributes (both are matched by full name like
    /// [ThreadStatic] above, so neither attribute's declaring assembly needs to be
    /// loaded or referenced):
    ///
    /// <c>[UnmanagedCallersOnly]</c> — decodes its optional <c>EntryPoint</c> named
    /// field (the C symbol the method is exported under). The <c>CallConvs</c> named
    /// field is ignored: every supported target's default C calling convention already
    /// matches CallConvCdecl, the only convention the attribute is used with outside
    /// Windows-specific interop. A value blob that fails to decode still marks the
    /// method (address-only use needs no entry point).
    ///
    /// <c>[Dn2Cpp.Runtime.NativeImplementation(module[, entryPoint])]</c> — decodes
    /// the (module, entry point) P/Invoke import this method is the managed
    /// implementation of (see <see cref="NativeImpls"/>); the entry point defaults to
    /// the method's own name, mirroring [DllImport]'s default.</summary>
    private (bool IsUco, string? EntryPoint, (string Module, string Entry)? NativeImpl)
        ReadMethodInteropAttributes(Module module, MethodDefinition md)
    {
        var reader = module.Reader;
        bool isUco = false;
        string? ucoEntryPoint = null;
        (string Module, string Entry)? nativeImpl = null;
        foreach (var cah in md.GetCustomAttributes())
        {
            var ca = reader.GetCustomAttribute(cah);
            switch (AttributeTypeName(reader, ca))
            {
                case "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute":
                    isUco = true;
                    try
                    {
                        var val = ca.DecodeValue(AttrProvider);
                        foreach (var na in val.NamedArguments)
                            if (na.Name == "EntryPoint" && na.Value is string s)
                                ucoEntryPoint = s;
                    }
                    catch (Exception e) when (!IsMustEscape(e))
                    {
                        // An undecodable blob (exotic CallConvs encoding) still marks the
                        // method as a native entry point; it just exports no symbol.
                    }
                    break;
                case "Dn2Cpp.Runtime.NativeImplementationAttribute":
                    var niVal = ca.DecodeValue(AttrProvider);
                    if (niVal.FixedArguments.Length >= 1 && niVal.FixedArguments[0].Value is string niModule)
                        nativeImpl = (niModule,
                            niVal.FixedArguments.Length >= 2 && niVal.FixedArguments[1].Value is string niEntry
                                ? niEntry
                                : reader.GetString(md.Name));
                    break;
            }
        }
        return (isUco, ucoEntryPoint, nativeImpl);
    }

    /// <summary>A field's decoded <c>[MarshalAs]</c> descriptor: the
    /// <c>UnmanagedType</c> itself, its <c>SizeConst</c> (-1 when absent), and a
    /// <c>ByValArray</c>'s optional <c>ArraySubType</c>. <c>Kind</c> is <c>default</c> (0)
    /// when the field carries no descriptor — <c>UnmanagedType</c> has no 0-valued member,
    /// so the zero is unambiguous.</summary>
    internal readonly record struct FieldMarshalDesc(
        System.Runtime.InteropServices.UnmanagedType Kind,
        int SizeConst,
        System.Runtime.InteropServices.UnmanagedType ArraySubType);

    /// <summary>Decodes a field's marshalling-descriptor blob (ECMA-335 §II.23.4). The blob
    /// is the UnmanagedType byte, followed — for the two INLINE forms — by a compressed
    /// element/character count:
    /// <list type="bullet">
    /// <item><c>ByValArray</c> (0x1E): compressed SizeConst, then an optional compressed
    /// element UnmanagedType.</item>
    /// <item><c>ByValTStr</c> (0x17): compressed SizeConst.</item>
    /// </list>
    /// Every other kind is the bare byte as far as this reader is concerned; a trailing
    /// blob it does not model (LPArray's parameter/flags tail, a custom marshaller's type
    /// names) is left unread, because the KIND alone is what decides the shape and a
    /// half-understood tail is worse than none.
    ///
    /// <para>A malformed or unreadable blob degrades to "no descriptor", which is the
    /// conservative answer in both directions: the P/Invoke layout emitter lays the field
    /// out normally, and the marshalled-size model treats the field by its declared type —
    /// neither invents an inline extent nobody wrote.</para></summary>
    private static FieldMarshalDesc ReadFieldMarshal(MetadataReader reader, FieldDefinition fd)
    {
        try
        {
            var bh = fd.GetMarshallingDescriptor();
            if (bh.IsNil)
                return default;
            var blob = reader.GetBlobReader(bh);
            if (blob.Length == 0)
                return default;
            var kind = (System.Runtime.InteropServices.UnmanagedType)blob.ReadByte();
            int sizeConst = -1;
            var sub = default(System.Runtime.InteropServices.UnmanagedType);
            if (kind is System.Runtime.InteropServices.UnmanagedType.ByValArray
                or System.Runtime.InteropServices.UnmanagedType.ByValTStr
                && blob.RemainingBytes > 0)
            {
                sizeConst = blob.ReadCompressedInteger();
                if (kind == System.Runtime.InteropServices.UnmanagedType.ByValArray
                    && blob.RemainingBytes > 0)
                    sub = (System.Runtime.InteropServices.UnmanagedType)blob.ReadCompressedInteger();
            }
            return new FieldMarshalDesc(kind, sizeConst, sub);
        }
        catch (Exception e) when (!IsMustEscape(e))
        {
            return default;
        }
    }

    /// <summary>The SizeConst (element count N) of a field's
    /// <c>[MarshalAs(UnmanagedType.ByValArray, SizeConst = N)]</c> descriptor — the field is
    /// an inline fixed-length array laid out contiguously inside its declaring struct — or
    /// -1 when the field carries no ByValArray descriptor (a normal field) or one without an
    /// explicit SizeConst. Kept as its own accessor over <see cref="ReadFieldMarshal"/>
    /// because it is what the P/Invoke <c>tn_</c> layout emitter reads, and that reader must
    /// not start seeing the other descriptor kinds: they are shapes it does not lay out.</summary>
    private static int ByValArraySizeOf(in FieldMarshalDesc d) =>
        d.Kind == System.Runtime.InteropServices.UnmanagedType.ByValArray ? d.SizeConst : -1;

    /// <summary>A custom attribute applied to a reflected element, resolved to its
    /// attribute class + constructor and its decoded positional/named arguments. Only
    /// attribute types built into the program are produced: defined in a loaded
    /// non-framework module (the app module or a user library pulled in with -r), or
    /// framework-declared and requested by a user type token or CoreLib's field
    /// nullability reader.</summary>
    internal sealed class DecodedAttribute
    {
        public required ClassInfo AttrClass;
        public required MethodInfo Ctor;
        public required ImmutableArray<CustomAttributeTypedArgument<TypeDesc>> Fixed;
        public required ImmutableArray<CustomAttributeNamedArgument<TypeDesc>> Named;
    }

    /// <summary>Decodes the custom attributes applied to one reflected element (a type,
    /// member or assembly), keeping only attribute types built into the program — defined
    /// in a loaded non-framework module — whose value blob decodes. A same-module
    /// attribute's ctor is a MethodDefinition; a cross-module one (e.g. an app element
    /// carrying a library-defined attribute) is a MemberReference resolved against the
    /// loaded modules. A BCL/compiler attribute (its class lives in a framework assembly)
    /// is skipped either way, matching the IL2CPP-managed-stripping bound: only
    /// attributes built into the program are reflectable, with bounded metadata demands.
    /// A framework-declared attribute type that a reachable USER-module body names with
    /// typeof, or an attribute read there asks for by a type argument
    /// (<see cref="IsUserTypeofNamedFrameworkType"/>), is kept too: the naming is
    /// the statically visible evidence that the program reflects over that BCL attribute
    /// (`GetCustomAttributes(typeof(DescriptionAttribute), false)` — Thrive's EnumHelper
    /// over [Description] enum fields), and the naming is what bounds the keep — an
    /// indiscriminate framework keep would decode + reach every Nullable/CompilerGenerated
    /// row on every reflected element. CoreLib's field nullability reader also admits
    /// its annotation rows by provider and name. Other framework attributes stay dropped
    /// (its element reflects an empty set where real .NET reports the row — the same
    /// managed-stripping divergence as before, asserted by the reflect-types gate's
    /// framework-attribute section). The row filter runs before decoding the blob so
    /// decoding mints no instantiation or type-info for a row that never renders.</summary>
    internal List<DecodedAttribute> DecodeCustomAttributes(Module module, CustomAttributeHandleCollection handles,
        AttributeRows filter = AttributeRows.All)
    {
        var result = new List<DecodedAttribute>();
        foreach (var cah in handles)
            if (DecodeCustomAttribute(module, cah, filter) is { } attribute)
                result.Add(attribute);
        return result;
    }

    private DecodedAttribute? DecodeCustomAttribute(Module module, CustomAttributeHandle handle, AttributeRows filter)
    {
        var ca = module.Reader.GetCustomAttribute(handle);
        bool fieldNullability = ReadsFieldNullabilityRow(module, ca);
        if (filter == AttributeRows.FieldNullability && !fieldNullability
            || filter == AttributeRows.NullableContext && (!fieldNullability || ca.Parent.Kind != HandleKind.TypeDefinition
                || AttributeTypeName(module.Reader, ca) != NullableContextAttributeName))
            return null;
        bool scopedFrameworkRow = _selectedConverterAttributes.Contains((module, handle));
        // A bound filter is a CLR identity, not a full name. Its admission
        // and the eventual factory must resolve the same external declaration.
        MethodInfo? ctor = ResolveAttributeConstructor(module, ca.Constructor, fieldNullability, scopedFrameworkRow,
            exactScope: _boundAttributeFilters.Count != 0);
        if (ctor is null
            || (IsFrameworkAssemblyName(ctor.DeclaringClass.Module.AssemblyName)
                && !fieldNullability && !scopedFrameworkRow && !IsUserTypeofNamedFrameworkType(ctor.DeclaringClass.FullName))
            || filter == AttributeRows.ReachedConstructors && !Reachable.Contains(ctor)
            || (filter == AttributeRows.Bound || filter == AttributeRows.FieldNullabilityOrBound && !fieldNullability)
                && !Admits(_boundAttributeFilters, ctor.DeclaringClass))
            return null;
        CustomAttributeValue<TypeDesc> val;
        try { val = ca.DecodeValue(AttrProvider); }
        catch (Exception e) when (!IsMustEscape(e)) { return null; }
        return new DecodedAttribute
        {
            AttrClass = ctor.DeclaringClass,
            Ctor = ctor,
            Fixed = val.FixedArguments,
            Named = val.NamedArguments,
        };
    }

    private MethodInfo? ResolveAttributeConstructor(Module module, EntityHandle handle,
        bool fieldNullability = false, bool scopedFrameworkRow = false, bool exactScope = false) => handle.Kind switch
    {
        HandleKind.MethodDefinition => module.MethodMap.GetValueOrDefault((MethodDefinitionHandle)handle),
        HandleKind.MemberReference => ResolveAttrCtorRef(module, (MemberReferenceHandle)handle, fieldNullability, scopedFrameworkRow, exactScope),
        _ => null,
    };

    /// <summary>Resolves a custom attribute's constructor MemberReference to the loaded
    /// attribute class's matching .ctor. Two parent shapes reach here. A TypeReference is
    /// the cross-module case (an app element carrying a library-defined attribute): the
    /// parent's full name is looked up across the loaded modules. A TypeSpecification is a
    /// generic attribute — <c>[MyAttr&lt;int&gt;]</c>, C# 11 — whose ctor is referenced
    /// through the closed instantiation even inside its own assembly, because that is how a
    /// closed generic's member is always referenced; it decodes to the specialization's own
    /// ClassInfo, which is what the attribute type has to be (the type argument is part of
    /// the attribute's identity: <c>MyAttr&lt;int&gt;</c> and <c>MyAttr&lt;string&gt;</c>
    /// are different attributes, and each closed form carries its own type-info symbol, so
    /// the runtime's pointer-identity match works unchanged). The ctor is then picked by
    /// decoded parameter arity + type shape. Null when the class isn't loaded or no overload
    /// matches.</summary>
    private MethodInfo? ResolveAttrCtorRef(Module module, MemberReferenceHandle handle, bool fieldNullability,
        bool scopedFrameworkRow, bool exactScope)
    {
        ClassInfo cls;
        MethodSignature<TypeDesc> sig;
        try
        {
            var reader = module.Reader;
            var mr = reader.GetMemberReference(handle);
            if (mr.Parent.Kind == HandleKind.TypeSpecification)
            {
                // An attribute application carries no generic context of its own — an
                // attribute argument is a constant, and the parent TypeSpec is closed — so
                // the empty context is the whole context. Decoding it interns the closed
                // ClassInfo (Instantiate), whose members are pulled on demand: the overload
                // scan below reads them, so complete it first.
                if (reader.GetTypeSpecification((TypeSpecificationHandle)mr.Parent)
                        .DecodeSignature(SigProvider, GenericContext.Empty) is not { Class: { } spec })
                    return null;
                cls = spec;
                EnsureCompleted(cls);
                sig = mr.DecodeMethodSignature(SigProvider, cls.Context);
            }
            else if (mr.Parent.Kind == HandleKind.TypeReference)
            {
                // Early-out on the resolution scope: a BCL/compiler attribute (the
                // overwhelmingly common MemberReference case — Nullable/CompilerGenerated/…)
                // is skipped before resolving its declaring type unless observed by
                // a user type token or the field nullability reader.
                var tref = reader.GetTypeReference((TypeReferenceHandle)mr.Parent);
                if (!fieldNullability && !scopedFrameworkRow && tref.ResolutionScope.Kind == HandleKind.AssemblyReference
                    && IsFrameworkAssemblyName(reader.GetString(
                        reader.GetAssemblyReference((AssemblyReferenceHandle)tref.ResolutionScope).Name))
                    // The name-set probe is behind the emptiness test so the common
                    // framework row (empty set) still skips without composing a name.
                    && !(_userTypeofNamedFrameworkTypes.Count != 0
                        && IsUserTypeofNamedFrameworkType(
                            TypeRefFullName(reader, (TypeReferenceHandle)mr.Parent))))
                    return null;
                string full = TypeRefFullName(reader, (TypeReferenceHandle)mr.Parent);
                // Keep the recorded assembly identity across forwarding facades.
                var found = exactScope || fieldNullability || scopedFrameworkRow
                    || _strippingLevel.UsesTypeWideRetention() && full == DebuggerProxyRetention.AttributeName
                    ? ResolveTypeRef(module, (TypeReferenceHandle)mr.Parent)?.Class : FindClassByFullName(full);
                if (found is null)
                    return null;
                cls = found;
                sig = mr.DecodeMethodSignature(SigProvider, cls.Context);
            }
            else
            {
                return null;
            }
        }
        catch (Exception e) when (!IsMustEscape(e))
        {
            // An unresolvable/undecodable REFERENCE just contributes no attribute.
            return null;
        }
        // The overload scan sits outside that catch, and has to. It reads a candidate's
        // signature, and a read is a decode (MethodInfo.Signature) — of the program's own
        // metadata, where a failure is a real failure rather than a dangling reference to
        // someone else's. Left inside, it would be swallowed and the attribute would silently
        // contribute nothing instead of failing the transpile. (Only
        // the .ctors are decoded: the name test short-circuits ahead of the signature.)
        foreach (var m in cls.Methods)
        {
            if (m.Name != ".ctor" || m.IsStatic
                || m.Signature.ParameterTypes.Length != sig.ParameterTypes.Length)
                continue;
            bool match = true;
            for (int i = 0; i < sig.ParameterTypes.Length && match; i++)
                match = m.Signature.ParameterTypes[i].ToString() == sig.ParameterTypes[i].ToString();
            if (match)
                return m;
        }
        return null;
    }

    /// <summary>N for a <c>[InlineArray(N)]</c> struct, or 0 if the type is not an
    /// inline array. The attribute's single fixed argument is the element count —
    /// the struct's one declared field provides storage for N contiguous elements
    /// (params-<c>ReadOnlySpan</c> lowering).</summary>
    private static int InlineArrayLength(MetadataReader reader, TypeDefinition td)
    {
        foreach (var cah in td.GetCustomAttributes())
        {
            var ca = reader.GetCustomAttribute(cah);
            if (AttributeTypeName(reader, ca) != "System.Runtime.CompilerServices.InlineArrayAttribute")
                continue;
            // Decode the value blob directly (ECMA-335 II.23.3): a 0x0001 prolog
            // then the single int32 fixed arg (length). Avoids needing a full
            // ICustomAttributeTypeProvider just for one int.
            var br = reader.GetBlobReader(ca.Value);
            if (br.Length < 6 || br.ReadUInt16() != 0x0001)
                continue;
            int n = br.ReadInt32();
            if (n > 0)
                return n;
        }
        return 0;
    }

    private static string TypeFullName(MetadataReader reader, TypeDefinitionHandle h)
    {
        var td = reader.GetTypeDefinition(h);
        string ns = reader.GetString(td.Namespace);
        string nm = reader.GetString(td.Name);
        return string.IsNullOrEmpty(ns) ? nm : ns + "." + nm;
    }

    private static string TypeRefFullName(MetadataReader reader, TypeReferenceHandle h)
    {
        var tr = reader.GetTypeReference(h);
        string ns = reader.GetString(tr.Namespace);
        string nm = reader.GetString(tr.Name);
        return string.IsNullOrEmpty(ns) ? nm : ns + "." + nm;
    }

    /// <summary>Drains pending generic specializations to a fixpoint. Body codegen
    /// (<see cref="MethodCompiler.Compile"/>) can resolve a generic type the
    /// discovery scan never instantiated (e.g. a local/cast type), which appends a
    /// fresh <see cref="ClassInfo"/> and enqueues it for completion. Completing one
    /// can enqueue more (its base/field TypeSpecs), so loop until the queue empties.
    /// Returns true if anything was completed (i.e. emission must re-scan).
    ///
    /// <para>Shape only, like the drain inside <see cref="DrainReachability"/> — the queue
    /// says a type was named, not that anything uses it. Callers that go on to read a
    /// drained class's methods pull them (<see cref="EnsureCompleted"/>).</para></summary>
    public bool CompletePendingSpecializations()
    {
        bool any = false;
        while (PendingCount > 0)
        {
            CompleteShape(DequeuePending());
            any = true;
        }
        return any;
    }

    /// <summary>Decodes one method's signature: the single decode point, which is why the
    /// bound's breadcrumb and the shape drain both belong here rather than at any of the
    /// hundreds of places that read a signature.</summary>
    internal void DecodeSignature(MethodInfo m)
    {
        var saved = _decodingMember;
        // The bound's attribution. It sits at the single decode point so EVERY decode is
        // covered — including the ones no member loop makes (an override scan forcing a
        // SigKey, an emitted reflection row). Saved and restored rather than nulled: a decode can fire
        // from inside CompleteShape's field loop, whose own breadcrumb must survive it.
        _decodingMember = (m.DeclaringClass, m.Name, false);
        try
        {
            m.Signature = m.Module.Reader.GetMethodDefinition(m.Handle)
                .DecodeSignature(SigProvider, m.Context);
            ModelCensus.SignaturesDecoded++;
        }
        finally
        {
            _decodingMember = saved;
        }
        // Outside the finally — and this line is what makes the deferral sound rather than
        // merely cheap. The decode may have NAMED closed generics that did not exist yet
        // (SignatureProvider.GetGenericInstantiation calls Instantiate), and a fresh
        // specialization is a SHELL until its shape is completed: IsValueType false, no
        // fields, no base. The caller is about to hand these very descriptors to
        // CppTypes.Of, which spells a pointer when IsValueType is false — so it would not
        // fail, it would quietly emit `t_Span_int32*` where `t_Span_int32` belongs. Every
        // decode the eager model made already sat inside one of the pipeline's drains; this
        // one sits nowhere, so it brings its own.
        //
        // (Outside, because a decode that threw has nothing to shape for, and because a
        // throw out of the drain must not displace the decode's — that one is actionable.)
        CompletePendingSpecializations();
    }

    /// <summary>Decodes one field's type — the field half of <see cref="DecodeSignature"/>, and
    /// the same shape for the same reasons: one decode point, so the bound's breadcrumb and the
    /// shape drain belong here rather than at any of the dozens of places that read a field type.
    ///
    /// <para>The breadcrumb is <c>IsField: true</c>: a field type is decoded
    /// when something asks, so the ask has a context and the reach chain can point at it. What
    /// stays true is that the ask can come from a place no chain reaches — the emit-set closure
    /// asks every emitted class for its layout, and a layout is not a call.</para></summary>
    internal void DecodeFieldType(FieldInfo f)
    {
        var saved = _decodingMember;
        _decodingMember = (f.DeclaringClass, f.Name, true);
        try
        {
            f.Type = f.DeclaringClass.Module.Reader.GetFieldDefinition(f.Handle)
                .DecodeSignature(SigProvider, f.DeclaringClass.Context);
            ModelCensus.FieldTypesDecoded++;
        }
        finally
        {
            _decodingMember = saved;
        }
        // The same load-bearing line DecodeSignature ends on, and for the same reason: this
        // decode may have NAMED closed generics that did not exist, and the caller is about to
        // hand the descriptor it just got to CppTypes, which spells a shell as a pointer rather
        // than failing. A field type is the one place that would be hardest to see — the shell
        // would become a `t_Foo*` member where a `t_Foo` belongs, and the struct would be the
        // wrong SIZE.
        CompletePendingSpecializations();
    }

    /// <summary>Populates what a specialization <em>is</em>: its base, the kind flags that
    /// follow from that base, its layout attributes, its interfaces and its fields.
    ///
    /// <para>This half stays eager — the drain runs it on every instantiation, exactly as
    /// the old single-stage completion did — because every reader that merely <em>names</em>
    /// a type reads it, and a shell answering those with defaults would not fail loudly, it
    /// would quietly emit the wrong thing: <see cref="CppTypes.Of"/> spells a pointer when
    /// <see cref="ClassInfo.IsValueType"/> is false, a struct with no
    /// <see cref="ClassInfo.Fields"/> lays out at size zero, and
    /// <c>GodotBackend.IsExportedGodotClass</c> walks <see cref="ClassInfo.BaseClass"/> to
    /// decide whether a class registers with ClassDB at all. Keeping shape eager makes
    /// that entire class of bug unrepresentable rather than merely unlikely.</para>
    ///
    /// <para>Base and interface signatures can name more specializations. Field
    /// types stay deferred except for enum storage. Methods are populated by
    /// <see cref="CompleteMembers"/>.</para></summary>
    private void CompleteShape(ClassInfo spec)
    {
        if (spec.ShapeCompleted)
            return;
        // The flag goes up BEFORE the base/interface fill below, so from here until
        // the interface loop closes there is a window where ShapeReady is true but
        // Interfaces is still filling. The InterfaceClosureCache (ImplementsInterface)
        // relies on ImplementsInterface never being asked inside this window: every
        // caller is a reacher/assignability helper unreachable from CompleteShape's
        // call tree (the decodes below reach Instantiate/ResolveTypeRef, never a
        // dispatch resolver). If one ever becomes reachable, a closure read through
        // the half-filled list would be cached as final — move the flag or gate the
        // cache on it then.
        spec.ShapeCompleted = true;
        // A Task-family generic (e.g. AsyncTaskMethodBuilder<int>) lowers to a
        // runtime struct; its members are emitted inline as intrinsics. Decoding
        // its real fields would instantiate the TPL's internal closed generics
        // (Task<T>, scheduler state, …) and drag the whole BCL in, so leave the
        // shell empty — and close the member tier too, so nothing ever pulls it.
        if (spec.IntrinsicCppName is not null)
        {
            spec.MembersCompleted = true;
            // Reference forms (Task<T> -> "Dn2CppTask*") stay reference types;
            // the value forms (builder/awaiter) are structs embedded by value.
            spec.IsValueType = !spec.IntrinsicCppName.EndsWith('*');
            if (IsTypedGCHandle(spec))
                CompleteTypedGCHandleInterfaces(spec);
            if (CoreIntrinsics.IsTaskLifecycleOwner(spec) || spec.FullName == "System.Threading.Tasks.TaskScheduler"
                || CoreIntrinsics.IsTaskCompletionSourceOwner(spec) || CoreIntrinsics.IsTaskFactoryOwner(spec))
                CompleteTaskLifecycleMembers(spec);
            return;
        }
        var module = spec.Module;
        var reader = module.Reader;
        var td = reader.GetTypeDefinition(spec.Handle);
        ReadShapeAttributes(spec, td);
        ReadClassLayout(spec, td);
        var ctx = spec.Context;

        if (!td.BaseType.IsNil)
        {
            if (td.BaseType.Kind == HandleKind.TypeDefinition)
            {
                spec.BaseClass = module.ClassMap[(TypeDefinitionHandle)td.BaseType];
                // Same within-assembly TypeDef base case as the non-generic path:
                // derive the kind flags from the base, so a generic corlib value
                // type (e.g. Span<T>) is recognized as such.
                switch (spec.BaseClass.FullName)
                {
                    case "System.ValueType": spec.IsValueType = true; break;
                    case "System.Enum": spec.IsEnum = true; break;
                    case "System.MulticastDelegate" or "System.Delegate": spec.IsDelegate = true; break;
                }
            }
            else if (td.BaseType.Kind == HandleKind.TypeSpecification)
            {
                var bt = reader.GetTypeSpecification((TypeSpecificationHandle)td.BaseType).DecodeSignature(SigProvider, ctx);
                if (bt.Kind == TypeKind.Class)
                    spec.BaseClass = bt.Class;
            }
            else if (td.BaseType.Kind == HandleKind.TypeReference)
            {
                var baseRef = reader.GetTypeReference((TypeReferenceHandle)td.BaseType);
                string bn = reader.GetString(baseRef.Name);
                string bns = reader.GetString(baseRef.Namespace);
                if (bns == "System" && bn == "ValueType") spec.IsValueType = true;
                else if (bns == "System" && bn == "Enum") spec.IsEnum = true;
                else if (bns == "System" && bn is "MulticastDelegate" or "Delegate")
                {
                    spec.IsDelegate = true;
                    if (ResolveTypeRef(module, (TypeReferenceHandle)td.BaseType) is { Kind: TypeKind.Class } cbt)
                        spec.BaseClass = cbt.Class;
                }
                else if (ResolveTypeRef(module, (TypeReferenceHandle)td.BaseType) is { Kind: TypeKind.Class } cbt)
                    spec.BaseClass = cbt.Class;
                else if (ResolveTypeRef(module, (TypeReferenceHandle)td.BaseType) is null
                         && !(bns == "System" && bn == "Object"))
                    // Unloaded cross-assembly base — same External-BCL-exception
                    // ancestor bookkeeping as the Pass-2 non-generic path.
                    spec.ExternalBaseName = TypeRefFullName(reader, (TypeReferenceHandle)td.BaseType);
            }
        }

        foreach (var fdh in td.GetFields())
        {
            var fd = reader.GetFieldDefinition(fdh);
            ModelCensus.FieldsSpec++;
            spec.Fields.Add(ReadFieldInfo(spec, fdh, fd));
        }

        // Base and interface decodes keep the attribution of the member that
        // requested this shape for expansion-limit diagnostics.
        foreach (var iih in td.GetInterfaceImplementations())
        {
            var ii = reader.GetInterfaceImplementation(iih);
            var it = ii.Interface.Kind switch
            {
                HandleKind.TypeDefinition => TypeDesc.MakeClass(module.ClassMap[(TypeDefinitionHandle)ii.Interface]),
                HandleKind.TypeSpecification => reader.GetTypeSpecification((TypeSpecificationHandle)ii.Interface).DecodeSignature(SigProvider, ctx),
                HandleKind.TypeReference => ResolveTypeRef(module, (TypeReferenceHandle)ii.Interface) ?? TypeDesc.MakeExternal("?"),
                _ => throw new NotSupportedException($"{spec.FullName}: unsupported interface kind"),
            };
            if (it.Kind == TypeKind.Class)
                spec.Interfaces.Add(it.Class!);
        }
        // An enum's underlying integer type, read as Pass 2 reads a non-generic enum's: its
        // instance field's type, a primitive, so this one decode mints nothing.
        NoteEnumStorage(spec);
        ApplyPreservation(spec);
    }

    private static void ReadShapeAttributes(ClassInfo cls, TypeDefinition td)
    {
        var reader = cls.Module.Reader;
        cls.IsByRefLike = IsByRefLikeType(reader, td);
        cls.InlineArrayLength = InlineArrayLength(reader, td);
    }

    private static void ReadClassLayout(ClassInfo cls, TypeDefinition td)
    {
        cls.IsExplicitLayout = (td.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.ExplicitLayout;
        cls.IsAutoLayout = (td.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.AutoLayout;
        var typeLayout = td.GetLayout();
        cls.LayoutPack = typeLayout.PackingSize;
        cls.LayoutSize = typeLayout.Size;
        cls.LayoutCharSetUnicode =
            (td.Attributes & TypeAttributes.StringFormatMask) == TypeAttributes.UnicodeClass;
    }

    // FieldInfo.Type uses the declaring class's context on first read. Decoding
    // here could instantiate a deeper specialization through an unused field.
    private static FieldInfo ReadFieldInfo(ClassInfo cls, FieldDefinitionHandle handle, FieldDefinition fd)
    {
        var reader = cls.Module.Reader;
        var fm = ReadFieldMarshal(reader, fd);
        return new FieldInfo
        {
            DeclaringClass = cls,
            Name = reader.GetString(fd.Name),
            Handle = handle,
            IsStatic = (fd.Attributes & FieldAttributes.Static) != 0,
            IsLiteral = (fd.Attributes & FieldAttributes.Literal) != 0,
            IsThreadStatic = HasThreadStatic(reader, fd),
            ByValArraySize = ByValArraySizeOf(fm),
            MarshalAs = fm.Kind,
            MarshalSizeConst = fm.SizeConst,
            MarshalArraySubType = fm.ArraySubType,
            ExplicitOffset = fd.GetOffset(),
            Attributes = fd.Attributes,
        };
    }

    private static void NoteEnumStorage(ClassInfo cls)
    {
        if (!cls.IsEnum)
            return;
        var field = cls.Fields.FirstOrDefault(f => !f.IsStatic && !f.IsLiteral && f.Name == "value__");
        if (field?.Type is not { Kind: TypeKind.Primitive, Primitive:
            PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte or
            PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16 or
            PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 or
            PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 } underlying)
            throw new NotSupportedException($"Enum {cls.FullName} has no supported value__ type.");
        cls.EnumUnderlying = underlying.Primitive;
    }

    /// <summary>Populates what a specialization can <em>do</em>: its methods, the vtable
    /// built from them, and its explicit interface implementations. Pulled, never pushed —
    /// <see cref="EnsureCompleted"/> is the only way in, and a specialization nothing
    /// reaches never arrives here.
    ///
    /// <para>That is the whole of the model tree-shake: most specializations in a real
    /// corpus have no reachable method, and their members would otherwise be decoded, held,
    /// and never once looked at. Splitting them off costs nothing, because the reachable set
    /// is discovered by resolving calls, and resolving a call is itself a pull: a method
    /// cannot become reachable without its declaring class having been completed.
    /// Reachability and completion therefore stay in step on their own.</para>
    ///
    /// <para>It is also what makes a self-deepening member signature terminate. Decoding a
    /// signature instantiates the types it names, so a member like
    /// <c>GDTask&lt;T&gt;.SuppressCancellationThrow() -&gt; GDTask&lt;(bool, T)&gt;</c> would
    /// recurse without end if the drain decoded <em>their</em> members in turn — with
    /// nothing calling it, <c>-r GDTask.dll</c> alone being enough. A deeper instantiation
    /// is a shell instead, and a shell nothing reaches decodes nothing, so the recursion has
    /// no step to take. The depth bound remains for the shapes that still do: a generic that
    /// <em>calls</em> itself deeper, and a field whose type does.</para></summary>
    internal void CompleteMembers(ClassInfo spec)
    {
        if (spec.MembersCompleted)
            return;
        // Members are decoded against the shape's generic context and the vtable is built on
        // the base's, so the shape has to exist first. (For an intrinsic shell CompleteShape
        // closes the member tier as well — hence the second check rather than an else.)
        CompleteShape(spec);
        if (spec.MembersCompleted)
            return;
        if (spec.BuildingMembers)
            throw new InvalidOperationException($"Recursive member completion for {spec.FullName}");

        spec.BuildingMembers = true;
        _memberTableDepth++;
        try
        {
            // Explicit MethodImpl declarations and implicit overrides both need
            // the base's final slots. Only follow inheritance, never signatures.
            if (spec.BaseClass is { } parent)
                EnsureCompleted(parent);
            BuildSpecializedMembers(spec);
            spec.MembersCompleted = true;
            VerifyCanonicalLink(spec);
        }
        finally
        {
            _memberTableDepth--;
            spec.BuildingMembers = false;
        }

        if (_memberTableDepth == 0 && _deferredPreservation is { } pending)
        {
            _deferredPreservation = null;
            foreach (var cls in pending)
                ApplyPreservation(cls);
        }
        ApplyPreservation(spec);
        NoteSharedClassMembers(spec);
    }

    private void BuildSpecializedMembers(ClassInfo spec)
    {
        _membersCompletedOrder.Add(spec);
        var module = spec.Module;
        var reader = module.Reader;
        var td = reader.GetTypeDefinition(spec.Handle);
        var ctx = spec.Context;
        var methods = spec.Methods;
        var byTemplate = spec.MethodByTemplate;

        foreach (var mdh in td.GetMethods())
        {
            var md = reader.GetMethodDefinition(mdh);
            if (md.GetGenericParameters().Count > 0)
                continue; // generic method inside a generic type: not modeled;
                          // skip so closed BCL generics still load
            // No signature is decoded here — see MethodInfo.Signature. So completing a
            // specialization instantiates none of the generics its members merely NAME, and
            // a member whose signature names a deeper instantiation of its own declaring type
            // mints nothing at all until something asks that member for its signature. What
            // this loop must get right is Context: it is the whole of what the deferred decode
            // needs, and it is set right here, at construction.
            ModelCensus.MethodsSpec++;
            var mi = new MethodInfo
            {
                DeclaringClass = spec,
                Name = reader.GetString(md.Name),
                Handle = mdh,
                Module = module,
                Attributes = md.Attributes,
                ImplAttributes = md.ImplAttributes,
                Rva = md.RelativeVirtualAddress,
                Context = ctx,
                PInvoke = ReadPInvoke(module, md),
            };
            methods.Add(mi);
            byTemplate[mdh] = mi;
        }

        PopulateMethodImpls(spec, td, module, ctx);
        BuildVtableForSpecialization(spec);
    }

    private void BuildVtableForSpecialization(ClassInfo spec)
    {
        if (spec.IsInterface)
        {
            int slot = 0;
            foreach (var m in spec.Methods)
                m.VtableSlot = slot++;
            return;
        }

        var owners = new List<MethodInfo>();
        var impls = new List<MethodInfo?>();
        if (spec.BaseClass is not null)
        {
            owners.AddRange(spec.BaseClass.SlotOwners);
            impls.AddRange(spec.BaseClass.Vtable);
        }

        AssignClassVirtualSlots(spec, owners, impls);
        spec.SlotOwners = owners;
        spec.Vtable = impls;
    }

    private static void AssignClassVirtualSlots(ClassInfo cls, List<MethodInfo> owners, List<MethodInfo?> impls)
    {
        // Substitution can make a new slot look like an inherited override target.
        int inherited = owners.Count;
        var classOverrides = ClassOverrideDecls(cls);
        foreach (var m in cls.Methods)
        {
            if (!m.IsVirtual)
                continue;
            int slot = ExplicitBaseSlot(cls, m, classOverrides, owners.Count);
            if (slot < 0 && !m.IsNewSlot)
                slot = ImplicitBaseSlot(cls, m, owners, inherited);
            if (slot < 0)
            {
                slot = owners.Count;
                owners.Add(m);
                impls.Add(null);
            }
            owners[slot] = m;
            impls[slot] = m.IsAbstract ? null : m;
            m.VtableSlot = slot;
        }
    }

    /// <summary>The explicit <c>.override</c> rows of <paramref name="cls"/> whose
    /// declaration is a <b>class</b> virtual rather than an interface method, as
    /// body → declaration. Null when the class has none, which is the overwhelming
    /// majority — the vtable builders skip the lookup entirely then.</summary>
    private static Dictionary<MethodInfo, MethodInfo>? ClassOverrideDecls(ClassInfo cls)
    {
        Dictionary<MethodInfo, MethodInfo>? map = null;
        foreach (var kv in cls.ExplicitInterfaceImpls)
            if (!kv.Key.DeclaringClass.IsInterface)
                (map ??= new Dictionary<MethodInfo, MethodInfo>())[kv.Value] = kv.Key;
        return map;
    }

    /// <summary>The base-class vtable slot an explicit <c>.override</c> row binds
    /// <paramref name="m"/> to, or -1 when no row does.
    ///
    /// <para>This is what makes a <b>covariant return</b> override dispatch. Roslyn
    /// compiles <c>override Dog Clone()</c> against <c>virtual Animal Clone()</c> as a
    /// <c>newslot</c> virtual carrying a MethodImpl row that names the base declaration —
    /// it must, because the runtime's implicit override matching is signature-exact and
    /// the return type has narrowed. The implicit scan therefore cannot see the override
    /// (it skips <c>newslot</c>, and the signatures differ anyway), the method claims a
    /// fresh slot of its own, and a call through the base type keeps dispatching the base
    /// body: not a crash, a silently wrong answer. The row IS the binding, so read it.</para>
    ///
    /// <para>The slot is the declaration's own — a derived vtable preserves base slot
    /// order, the same invariant <see cref="ReachVirtualImpl"/>'s class arm rests on. The
    /// row also covers a plain explicit override of a base class virtual (legal IL, rare
    /// in C#), and it is checked BEFORE the implicit scan so an explicit row always
    /// wins.</para></summary>
    private static int ExplicitBaseSlot(
        ClassInfo cls, MethodInfo m, Dictionary<MethodInfo, MethodInfo>? classOverrides, int slotCount)
    {
        if (classOverrides is null || !classOverrides.TryGetValue(m, out var decl))
            return -1;
        if (decl.DeclaringClass == cls || !DerivesFromOrIs(cls, decl.DeclaringClass))
            return -1;
        return decl.VtableSlot >= 0 && decl.VtableSlot < slotCount ? decl.VtableSlot : -1;
    }

    /// <summary>The inherited slot a non-newslot virtual <paramref name="m"/> of
    /// <paramref name="cls"/> overrides implicitly, or -1 when it opens a slot of its own.
    ///
    /// <para>The CLR binds an implicit override to the most derived PARENT slot of the
    /// same name and signature, compared on the generic definitions. Only the first
    /// <paramref name="inherited"/> slots are candidates: substitution can give one of the
    /// class's own new slots the override's signature (<c>virtual M(T)</c> beside
    /// <c>override M(object)</c> at <c>T = object</c>). When substitution makes several
    /// inherited slots match, the definitions decide, so <c>override M(T)</c> keeps
    /// binding a base's <c>M(T)</c> beside its <c>M(object)</c>; a <c>new virtual</c>
    /// hider matches on the definitions too and stays the most derived match.</para></summary>
    private static int ImplicitBaseSlot(ClassInfo cls, MethodInfo m, List<MethodInfo> owners, int inherited)
    {
        int slot = -1;
        bool several = false;
        for (int i = inherited - 1; i >= 0; i--)
        {
            if (owners[i].Name != m.Name || owners[i].SigKey != m.SigKey)
                continue;
            if (slot >= 0)
            {
                several = true;
                break;
            }
            slot = i;
        }
        if (!several || DefinitionShape(cls, m) is not { } shape)
            return slot;
        for (int i = slot; i >= 0; i--)
        {
            if (owners[i].Name == m.Name && owners[i].SigKey == m.SigKey
                && DefinitionShape(cls, owners[i]) == shape)
            {
                return i;
            }
        }
        return slot;
    }

    /// <summary>The parameter and return types of <paramref name="m"/> as the definition
    /// of <paramref name="cls"/> names them: a type parameter of <paramref name="cls"/>
    /// spells <c>!n</c>, and an ancestor's spells the argument the extends chain of
    /// <paramref name="cls"/> passes it, so two methods substitution merely made alike
    /// differ. Null when a link of the chain has no metadata row. Reads metadata only,
    /// so it creates no class.</summary>
    private static string? DefinitionShape(ClassInfo cls, MethodInfo m) =>
        m.Handle.IsNil ? null : DefinitionShape(cls, m.DeclaringClass, m.Handle);

    /// <summary>Whether two <see cref="DefinitionShape(ClassInfo, MethodInfo)"/> spellings
    /// name one definition signature; null when either is missing, where only the closed
    /// signatures can decide.</summary>
    private static bool? SameDefinitionShape(string? a, string? b) =>
        a is null || b is null ? null : a == b;

    /// <summary><see cref="DefinitionShape(ClassInfo, MethodInfo)"/> of template
    /// <paramref name="template"/> declared on <paramref name="owner"/>, which is
    /// <paramref name="cls"/> or one of its base types.</summary>
    private static string? DefinitionShape(ClassInfo cls, ClassInfo owner, MethodDefinitionHandle template)
    {
        string[] args = [];
        for (ClassInfo? c = cls; !ReferenceEquals(c, owner); c = c.BaseClass)
        {
            if (c is null || c.Handle.IsNil || BaseTypeArguments(c, args) is not { } baseArgs)
                return null;
            args = baseArgs;
        }
        return ShapeOf(owner.Module.Reader.GetMethodDefinition(template)
            .DecodeSignature(DefinitionShapeProvider.Instance, args));
    }

    /// <summary>The parameter and return types of interface method
    /// <paramref name="itfMethod"/> in the spelling <see cref="DefinitionShape(ClassInfo, MethodInfo)"/>
    /// gives the members of <paramref name="level"/>: the interface's type parameters
    /// spell the arguments the InterfaceImpl rows of <paramref name="level"/>, or of its
    /// nearest base that lists the interface, pass them, directly or through an interface
    /// inheriting the declaring one. Null when no row leads there.</summary>
    private string? InterfaceMethodShape(ClassInfo level, MethodInfo itfMethod)
    {
        if (itfMethod.Handle.IsNil)
            return null;
        string[]? args = [];
        for (ClassInfo? c = level; c is { Handle.IsNil: false } && args is not null; c = c.BaseClass)
        {
            if (ListedInterfaceArguments(c, args, itfMethod.DeclaringClass) is { } listed)
                return ShapeOf(itfMethod.Module.Reader.GetMethodDefinition(itfMethod.Handle)
                    .DecodeSignature(DefinitionShapeProvider.Instance, listed));
            args = BaseTypeArguments(c, args);
        }
        return null;
    }

    /// <summary>The type arguments the InterfaceImpl rows of <paramref name="type"/> pass
    /// <paramref name="itf"/>, directly or through an interface inheriting it, spelled with
    /// <paramref name="args"/> for the type parameters of <paramref name="type"/>.</summary>
    private string[]? ListedInterfaceArguments(ClassInfo type, string[] args, ClassInfo itf)
    {
        if (type.Handle.IsNil)
            return null;
        var reader = type.Module.Reader;
        foreach (var iih in reader.GetTypeDefinition(type.Handle).GetInterfaceImplementations())
        {
            var row = reader.GetInterfaceImplementation(iih).Interface;
            if (ListedInterface(type, row) is not { } listed
                || (listed != itf && !ImplementsInterface(listed, itf))
                || InstantiationArguments(reader, row, args) is not { } rowArgs)
                continue;
            if (listed == itf)
                return rowArgs;
            if (ListedInterfaceArguments(listed, rowArgs, itf) is { } inherited)
                return inherited;
        }
        return null;
    }

    /// <summary>The closed interface an InterfaceImpl row of <paramref name="type"/> names,
    /// as the shape completion of <paramref name="type"/> decoded it.</summary>
    private ClassInfo? ListedInterface(ClassInfo type, EntityHandle row) => row.Kind switch
    {
        HandleKind.TypeDefinition => GetClass(type.Module, (TypeDefinitionHandle)row),
        HandleKind.TypeReference => ResolveTypeRef(type.Module, (TypeReferenceHandle)row)?.Class,
        HandleKind.TypeSpecification => type.Module.Reader.GetTypeSpecification((TypeSpecificationHandle)row)
            .DecodeSignature(SigProvider, type.Context).Class,
        _ => null,
    };


    /// <summary>A method reference's parameter and return types in the spelling of
    /// <see cref="DefinitionShape"/>: the reference names the definition's signature, so
    /// its parent's type parameters spell <c>!n</c>.</summary>
    private static string MemberRefShape(MemberReference mr) =>
        ShapeOf(mr.DecodeMethodSignature(DefinitionShapeProvider.Instance, Array.Empty<string>()));

    private static string ShapeOf(MethodSignature<string> sig)
    {
        var parts = new string[sig.ParameterTypes.Length];
        for (int i = 0; i < parts.Length; i++)
            parts[i] = sig.ParameterTypes[i];
        return "(" + string.Join(",", parts) + "):" + sig.ReturnType;
    }

    /// <summary>The type arguments the definition of <paramref name="cls"/> passes its
    /// base, spelled with <paramref name="args"/> for its own type parameters: empty for
    /// a non-generic base, null for a base blob that is no generic instantiation.</summary>
    private static string[]? BaseTypeArguments(ClassInfo cls, string[] args)
    {
        var reader = cls.Module.Reader;
        return InstantiationArguments(reader, reader.GetTypeDefinition(cls.Handle).BaseType, args);
    }

    /// <summary>The type arguments of <paramref name="type"/>, spelled with
    /// <paramref name="args"/> for the type parameters in scope: empty for a type
    /// definition or reference, null for a specification that is no generic
    /// instantiation.</summary>
    private static string[]? InstantiationArguments(MetadataReader reader, EntityHandle type, string[] args)
    {
        if (type.Kind != HandleKind.TypeSpecification)
            return [];
        var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)type).Signature);
        if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance
            || blob.ReadSignatureTypeCode() != SignatureTypeCode.TypeHandle)
        {
            return null;
        }
        blob.ReadTypeHandle();
        var decoder = new System.Reflection.Metadata.Ecma335.SignatureDecoder<string, string[]>(
            DefinitionShapeProvider.Instance, reader, args);
        var result = new string[blob.ReadCompressedInteger()];
        for (int i = 0; i < result.Length; i++)
            result[i] = decoder.DecodeType(ref blob);
        return result;
    }

    /// <summary>Spells a signature against the generic definitions: a primitive by its
    /// type code, any other type by its full metadata name with <c>/</c> between nesting
    /// levels, and a class type parameter as its context argument, or <c>!n</c> past the
    /// context. Custom modifiers drop, as they do from <see cref="MethodInfo.SigKey"/>.</summary>
    private sealed class DefinitionShapeProvider : ISignatureTypeProvider<string, string[]>
    {
        internal static readonly DefinitionShapeProvider Instance = new();

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => "#" + (int)typeCode;

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            var td = reader.GetTypeDefinition(handle);
            string name = reader.GetString(td.Name);
            var outer = td.GetDeclaringType();
            if (!outer.IsNil)
                return GetTypeFromDefinition(reader, outer, rawTypeKind) + "/" + name;
            string ns = reader.GetString(td.Namespace);
            return ns.Length == 0 ? name : ns + "." + name;
        }

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var tr = reader.GetTypeReference(handle);
            string name = reader.GetString(tr.Name);
            if (tr.ResolutionScope.Kind == HandleKind.TypeReference)
                return GetTypeFromReference(reader, (TypeReferenceHandle)tr.ResolutionScope, rawTypeKind) + "/" + name;
            string ns = reader.GetString(tr.Namespace);
            return ns.Length == 0 ? name : ns + "." + name;
        }

        public string GetTypeFromSpecification(MetadataReader reader, string[] genericContext,
            TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments)
        {
            var parts = new string[typeArguments.Length];
            for (int i = 0; i < parts.Length; i++)
                parts[i] = typeArguments[i];
            return genericType + "<" + string.Join(",", parts) + ">";
        }

        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[" + shape.Rank + "]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";
        public string GetGenericTypeParameter(string[] genericContext, int index) =>
            index < genericContext.Length ? genericContext[index] : "!" + index;
        public string GetGenericMethodParameter(string[] genericContext, int index) => "!!" + index;
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
        public string GetPinnedType(string elementType) => elementType;
    }

    private long _reflectionSummaryMs;
    private ReflectionCoreContracts? _reflectionCoreContracts;
    internal ReflectionCoreContracts ReflectionContracts =>
        _reflectionCoreContracts ??= new ReflectionCoreContracts(Modules.Select(m => m.Reader));

    private ReflectionSummarizer GetReflectionSummarizer(Module module) =>
        module.ReflectionSummarizer ??= new ReflectionSummarizer(module.Reader, module.PE, ReflectionContracts)
            { RecordsResults = GeneratesIL(module) };


    /// <summary>Summarizes the reflection values of a scanned definition once. A summary
    /// reads raw metadata only, so computing it decodes nothing in the model and cannot
    /// change what the scan reaches.</summary>
    private void SummarizeReflection(MethodInfo m, MethodBodyBlock body, List<Instruction> insns)
    {
        var module = m.Module;
        if (module.ReflectionSummaries.ContainsKey(m.Handle))
            return;
        long start = Environment.TickCount64;
        module.ReflectionSummaries.Add(m.Handle, GetReflectionSummarizer(module).Summarize(m.Handle, body, insns));
        _reflectionSummaryMs += Environment.TickCount64 - start;
    }

    /// <summary>Reports the reflection summaries: a <see cref="Timing"/> line, and with
    /// <see cref="EnvKnobs.DumpReflectionSummary"/> every summary that holds a site, by
    /// module, method token and IL offset, then the unknown-operand tallies.</summary>
    internal void ReportReflectionSummaries()
    {
        int summaries = 0, interpreted = 0, sites = 0;
        foreach (var module in Modules)
            foreach (var summary in module.ReflectionSummaries.Values)
            {
                summaries++;
                if (summary.Interpreted)
                    interpreted++;
                sites += summary.Sites.Length;
            }
        Timing.ReflectionSummaries(summaries, interpreted, sites, _reflectionSummaryMs);
        if (!EnvKnobs.BoolIsOne(EnvKnobs.DumpReflectionSummary))
            return;
        var reasons = new int[(int)UnknownReason.Unreached + 1];
        int overBudget = 0, stackShape = 0, maxTerms = 0, known = 0;
        foreach (var module in Modules)
        {
            var tokens = new List<int>();
            foreach (var handle in module.ReflectionSummaries.Keys)
                tokens.Add(SRME.GetToken(handle));
            tokens.Sort();
            foreach (int token in tokens)
            {
                var handle = (MethodDefinitionHandle)SRME.EntityHandle(token);
                var summary = module.ReflectionSummaries[handle];
                if (summary.Sites.Length == 0 && summary.ArraySearchSites.Length == 0)
                    continue;
                if (summary.OverBudget)
                    overBudget++;
                if (summary.StackShapeMismatch)
                    stackShape++;
                if (summary.Terms.Length > maxTerms)
                    maxTerms = summary.Terms.Length;
                foreach (var site in summary.Sites)
                {
                    bool any = false;
                    for (int i = -1; i < site.Operands.Length; i++)
                    {
                        var operand = i < 0 ? site.Receiver : site.Operands[i];
                        if (operand.Unknown < 0)
                            continue;
                        reasons[(int)summary.Unknowns[operand.Unknown].Reason]++;
                        any = true;
                    }
                    if (!any)
                        known++;
                }
                var method = module.Reader.GetMethodDefinition(handle);
                var text = new System.Text.StringBuilder();
                summary.Render(text, module.Reader, module.AssemblyName + " "
                    + RawSignatureProvider.TypeDefinitionName(module.Reader, method.GetDeclaringType()) + "::"
                    + module.Reader.GetString(method.Name) + " 0x" + token.ToString("x8"));
                Console.Error.Write(text.ToString());
            }
        }
        var tally = new System.Text.StringBuilder("reflection-summary totals summaries ").Append(summaries)
            .Append(" interpreted ").Append(interpreted).Append(" sites ").Append(sites)
            .Append(" all-known ").Append(known).Append(" over-budget ").Append(overBudget)
            .Append(" stack-shape ").Append(stackShape).Append(" max-terms ").Append(maxTerms)
            .Append(" unknown-operands");
        for (int r = 0; r < reasons.Length; r++)
            if (reasons[r] > 0)
                tally.Append(' ').Append(((UnknownReason)r).ToString()).Append('=').Append(reasons[r]);
        Console.Error.WriteLine(tally.ToString());
    }

    // The body ILDiet gives a method it keeps for its signature only:
    // ldc.i4 0x494C4454; pop; ldnull; throw.
    private static readonly byte[] ILDietStubBody = { 0x20, 0x54, 0x44, 0x4C, 0x49, 0x26, 0x14, 0x7A };

    private static bool IsILDietStub(MethodBodyBlock body)
    {
        var il = body.GetILReader();
        if (il.Length != ILDietStubBody.Length)
            return false;
        for (int i = 0; i < ILDietStubBody.Length; i++)
            if (il.ReadByte() != ILDietStubBody[i])
                return false;
        return true;
    }

    /// <summary>Decodes the tokens of a reachable method body: materializes
    /// generic instantiations referenced only in IL and follows call/newobj/
    /// ldftn edges so the reachable set grows transitively.</summary>
    private void ScanBodyForGenerics(MethodInfo m)
    {
        _currentScan = m;
        if (!FieldNullabilityDataUsed && ReadsFieldNullability(m))
            FieldNullabilityDataUsed = true;
        // --trim-godot-classes: whether this body is a USER naming site — anything
        // outside the registry's own module. GodotSharp-internal mentions of engine
        // wrappers never release (counting them cascades back to the full set).
        bool trimUserSite = _godotClassTrim is not null && m.Module != _trimRegistryModule;
        var module = m.Module;
        var reader = module.Reader;
        var body = module.PE.GetMethodBody(m.Rva);
        // Both IL decode and edge resolution can surface unsupported constructs;
        // report them with the offending method and its predecessor (reachability)
        // chain so a failure deep in the BCL points back at the app call site.
        // The pending `constrained.` prefix type for the next callvirt.
        TypeDesc? constrained = null;
        EntityHandle constrainedHandle = default;
        // The most recent `ldtoken <type>` operand, pending a
        // RuntimeHelpers.RunClassConstructor call (the typeof(T).TypeHandle chain
        // keeps the token live across the intermediate GetTypeFromHandle /
        // get_TypeHandle calls, so this window persists until the next ldtoken).
        TypeDesc? lastLdtokenType = null;
        if (IsILDietStub(body))
            throw new InvalidOperationException(
                $"{m.DeclaringClass.FullName}::{m.Name} is admitted, but ILDiet kept only its signature: "
                + "ILDiet's retained set must contain every body reachability admits");
        try
        {
            // The lowered body's completion catch registers OperationCanceledException;
            // unreached, a canceled body would settle its task faulted.
            if (m.IsRuntimeAsync || m.Name == "FromAsyncCoreLogic" && CoreIntrinsics.IsTaskFactoryApmBody(m))
                ReachCancellationException();
            ReachArraySortFactory(m);
            var insns = ILDecoder.Decode(body.GetILBytes()!.ToImmutableArrayCompat());
            NoteMediumBodyTypes(m, body);
            SummarizeReflection(m, body, insns);
            // Dead arms contribute no edges. Live, elided operands still participate in the scan.
            var liveness = GetBranchLiveness(m, insns, body);
            NoteStaticTypeofMetadata(m, insns, body, liveness);
            HashSet<int>? entries = null;
            List<ConstantFold>? folds = null;
            for (int index = 0; index < insns.Count; index++)
            {
                var insn = insns[index];
                if (liveness is not null && !liveness.LiveAt(insn.Offset))
                    continue;
                // Skip non-entity tokens (ldstr carries a UserString handle).
                if (insn.Token == 0 || (uint)insn.Token >> 24 == 0x70)
                    continue;
                var handle = SRME.EntityHandle(insn.Token);
                NoteMediumOperand(module, handle, m.Context);
                if (_dormantEmbeddedOwners.Count != 0
                    && handle.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification
                    && ResolveTypeTokenForScan(module, handle, m.Context) is { } descriptorType)
                    NoteEmbeddedTypeUse(descriptorType);
                if (handle.Kind == HandleKind.MethodSpecification && ContainsInvalidInitializers())
                    foreach (var argument in reader.GetMethodSpecification((MethodSpecificationHandle)handle)
                        .DecodeSignature(SigProvider, m.Context))
                        NoteTypeLoad(m, argument);

                switch (insn.OpCode)
                {
                    case ILOpCode.Constrained:
                        constrainedHandle = handle;
                        constrained = ResolveTypeTokenForScan(module, handle, m.Context);
                        continue;
                    case ILOpCode.Ldtoken:
                        // Track type tokens for the RunClassConstructor edge below.
                        // Field tokens (static array initializers) are not types.
                        if (handle.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference
                            or HandleKind.TypeSpecification)
                        {
                            lastLdtokenType = ResolveTypeTokenForScan(module, handle, m.Context);
                            NoteTypeLoad(m, lastLdtokenType);
                            RetainFrameworkTokenConstructor(module, lastLdtokenType);
                            if (lastLdtokenType is { Kind: TypeKind.Class, Class: { IsInterface: true } named } && GeneratesIL(module))
                                ReachAccessedMembers(named, System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.All);
                            // Framework-attribute keep-set record (consumed by
                            // DecodeCustomAttributes): a USER-module body's typeof over a
                            // FRAMEWORK-module class is the evidence that the program can
                            // reflect over it. Recorded for every named class, attribute
                            // or not — membership is only ever tested against attribute
                            // ctors' declaring classes, and testing attribute-hood here
                            // would cost a base-chain shape walk per token.
                            if (IsUserModule(module)
                                && lastLdtokenType is { Kind: TypeKind.Class, Class: { } ltc }
                                && IsFrameworkAssemblyName(ltc.Module.AssemblyName))
                                NoteUserTypeofFrameworkType(ltc.FullName);
                            // --trim-godot-classes release trigger: typeof(Sprite2D)
                            // names the wrapper (and a generic token's arguments).
                            if (trimUserSite)
                                TrimNoteNamedType(lastLdtokenType);
                            // Runtime-instantiation trigger record: typeof over an
                            // OPEN generic definition is the only static mouth that
                            // hands MakeGenericType a definition handle, so its
                            // presence in reachable IL is what scopes the $CnAny
                            // template pass to definitions the program can name.
                            if (lastLdtokenType is { } lot
                                && OpenGenericDefinitionKey(lot) is { } odn
                                && _typeofOpenGenericDefSeen.Add(odn))
                                _typeofOpenGenericDefNames.Add(odn);
                        }
                        else if ((handle.Kind == HandleKind.FieldDefinition
                                || handle.Kind == HandleKind.MemberReference
                                && reader.GetMemberReference((MemberReferenceHandle)handle).GetKind() == MemberReferenceKind.Field)
                            && ResolveFieldClass(m, handle) is { } fieldOwner)
                        {
                            string fieldName = handle.Kind == HandleKind.FieldDefinition
                                ? reader.GetString(reader.GetFieldDefinition((FieldDefinitionHandle)handle).Name)
                                : reader.GetString(reader.GetMemberReference((MemberReferenceHandle)handle).Name);
                            if (IsUserModule(fieldOwner.Module)
                                && EnsureShape(fieldOwner).Fields.FirstOrDefault(f => f.Name == fieldName) is { } field)
                                NoteDynamicDependencySource(field.DeclaringClass, field.Handle);
                        }
                        continue;
                    case ILOpCode.Castclass:
                    case ILOpCode.Isinst:
                    case ILOpCode.Newarr:
                        // --trim-godot-classes release trigger: `(T)GetNode(...)`,
                        // `x is T` / `x as T`, and `new T[n]` all name T — for a cast
                        // that naming is precisely what makes the ancestor-wrapper
                        // fallback sound (a testable type is a named type, so it is
                        // released and the test answers as the true class would).
                        // Resolved only when the trim is armed; the discovery switch
                        // below then runs unchanged (a TypeSpec token was decoded
                        // there before this case existed, and still is).
                        if (trimUserSite)
                            TrimNoteNamedType(ResolveTypeTokenForScan(module, handle, m.Context));
                        break;
                    case ILOpCode.Call:
                    case ILOpCode.Callvirt:
                    case ILOpCode.Ldftn:
                    case ILOpCode.Ldvirtftn:
                    {
                        NoteObfuscationCall(module, handle, m.Context);
                        if (!_boxedToStringUsed
                            && (insn.OpCode is ILOpCode.Callvirt or ILOpCode.Ldvirtftn
                                    && (constrained is null || CppTypes.KindOf(constrained) == StackKind.Ref)
                                    && IsObjectToStringTarget(module, handle)
                                || FormatsObjectArgument(module, handle, m.Context)))
                            NoteBoxedToStringDispatch();
                        if (insn.OpCode is ILOpCode.Ldftn or ILOpCode.Ldvirtftn
                            && handle.Kind == HandleKind.MemberReference
                            && TryRuntimeObjectFunction(module, (MemberReferenceHandle)handle,
                                prepare: true) is { } objectFunction
                            && insn.OpCode == ILOpCode.Ldvirtftn && objectFunction.Name is "Equals" or "GetHashCode")
                            NoteObjectEqualityDispatch();
                        // A method pointer to a static method runs the initializer before
                        // the method does, wherever the pointer is invoked, and a delegate
                        // bound to a value type's instance method runs it when invoked.
                        if (insn.OpCode != ILOpCode.Ldvirtftn
                            && ResolveInitializerTriggerClass(module, handle, m.Context,
                                constrainedCall: constrained is not null
                                    && insn.OpCode is ILOpCode.Call or ILOpCode.Callvirt or ILOpCode.Ldftn) is
                                { IsBeforeFieldInit: false, IntrinsicCppName: null } callCls)
                            ReachCctor(callCls);

                        // The member NAME gates the parent-name read
                        // (CoreIntrinsics.ScanNeedsParentTypeName, whose set is the scan
                        // rows' names UNION the RunClassConstructor mouth — read the
                        // invariant at its definition before touching it): only that
                        // handful of member names ever consults the parent (the
                        // IsDynamicCodegenMember namespace-prefilter precedent), so
                        // every other call site skips building the parent full-name
                        // string. Both are raw metadata-name reads — neither resolves
                        // nor decodes anything, so what gets decoded (and in what
                        // order) is unchanged. Hoisted to this scope so the
                        // get_CompareInfo site below reuses them instead of recomputing.
                        if (!_runtimeArrayInitialize && handle.Kind == HandleKind.MemberReference
                            && insn.OpCode is ILOpCode.Call or ILOpCode.Callvirt or ILOpCode.Ldftn or ILOpCode.Ldvirtftn
                            && module.Reader.StringComparer.Equals(
                                module.Reader.GetMemberReference((MemberReferenceHandle)handle).Name, "Initialize")
                            && IsArrayInitializeRef(module, (MemberReferenceHandle)handle))
                            _runtimeArrayInitialize = true;
                        string? mrName = null, mrParent = null;
                        if (handle.Kind == HandleKind.MemberReference)
                        {
                            mrName = module.Reader.GetString(module.Reader.GetMemberReference((MemberReferenceHandle)handle).Name);
                            if (CoreIntrinsics.ScanNeedsParentTypeName(mrName))
                                mrParent = MemberRefParentTypeName(module, (MemberReferenceHandle)handle);
                        }
                        if (insn.OpCode is ILOpCode.Call or ILOpCode.Callvirt && mrName is not null)
                        {
                            // Object-rooted equality on an object-typed receiver — the emit
                            // lowers it to dn2cpp_object_equals / _gethashcode, which answer
                            // from the type-info slots. This is the only "used slot" mark
                            // there can be for the pair: their declaring type is intrinsic,
                            // so they own no vtable slot to mark. (Free here — the name and
                            // the parent are already read.) MarkThenResolve: the token goes
                            // on to ResolveCallTarget below exactly as it would have.
                            if (CoreIntrinsics.ScObjectEqualityDispatch.Matches(mrParent, mrName))
                            {
                                NoteObjectEqualityDispatch();
                                if (insn.OpCode == ILOpCode.Call && mrParent == "System.ValueType")
                                    ReachBaseValueCall(m.DeclaringClass, mrName!);
                            }
                            // The emitter lowers a call to Enum.HasFlag itself,
                            // so don't reach the real body — it pulls in GetMethodTable/
                            // InternalCall. (Checked here to reuse the name/parent reads;
                            // no name above matches "HasFlag", so the order is unchanged.)
                            // EffectThenSkipResolve with an empty effect: the skip is the
                            // whole action.
                            if (CoreIntrinsics.ScEnumHasFlag.Matches(mrParent, mrName))
                            {
                                constrained = null;
                                continue;
                            }
                            // RuntimeHelpers.RunClassConstructor through the MemberRef
                            // mouth — a user-module call site. The in-CoreLib mouth is a
                            // MethodDef token and takes the resolved-target arm below
                            // (`t is { Name: "RunClassConstructor", … }`); this mouth
                            // cannot reuse it, because ResolveCallTarget nulls an
                            // intrinsic-mapped parent (RuntimeHelpers) before that arm is
                            // reached. Same effect as that arm: reach the ldtoken'd
                            // type's cctor body so the __ensure wrapper the emit
                            // intrinsic lowers the call to (MethodCompiler.EmitIntrinsic.
                            // EnumArray's RunClassConstructor case) carries a real body;
                            // that case rejects an unreached one as a broken invariant.
                            // EffectThenSkipResolve, like the MethodDef arm.
                            // "RunClassConstructor" is clause (b)
                            // of CoreIntrinsics.ScanNeedsParentTypeName — drop it there
                            // and mrParent is never read, so this arm never fires.
                            if (mrName == "RunClassConstructor"
                                && mrParent == "System.Runtime.CompilerServices.RuntimeHelpers")
                            {
                                if (lastLdtokenType is { Kind: TypeKind.Class, Class: { } rcc }
                                    && rcc.EnsureMembers().StaticCctor is not null)
                                    ReachCctor(rcc);
                                constrained = null;
                                continue;
                            }
                        }
                        // A delegate over Object::Equals/GetHashCode binds the helper a call
                        // lowers to (MethodCompiler's ldvirtftn arm): the same dispatch.
                        else if (!_objectEqualityDispatched && insn.OpCode == ILOpCode.Ldvirtftn
                            && IsObjectEqualityFtn(module, handle))
                            NoteObjectEqualityDispatch();
                        // The same mark, for the shape the block above cannot see: a body of
                        // the loaded CoreLib calling Object::Equals/GetHashCode names them
                        // with a MethodDef token (same module), not a MemberRef. Read behind
                        // the flag, so this costs one type-name read per call site only until
                        // the first such site — and after it only at a value type's `call`,
                        // which may be the base call whose field walk must be reached.
                        else if ((!_objectEqualityDispatched
                                || insn.OpCode == ILOpCode.Call && m.DeclaringClass.IsValueType)
                            && insn.OpCode is ILOpCode.Call or ILOpCode.Callvirt
                            && handle.Kind == HandleKind.MethodDefinition)
                        {
                            var omd = module.Reader.GetMethodDefinition((MethodDefinitionHandle)handle);
                            // The row's own name half, asked first: composing the
                            // declaring type's full name is what costs here, and the
                            // shared predicate is why this is the same member set as the
                            // row's, not a copy of it.
                            string oname = module.Reader.GetString(omd.Name);
                            if (CoreIntrinsics.IsObjectEqualityMemberName(oname))
                            {
                                string? oparent = MethodDefParentTypeName(module, (MethodDefinitionHandle)handle);
                                if (CoreIntrinsics.ScObjectEqualityDispatch.Matches(oparent, oname))
                                {
                                    NoteObjectEqualityDispatch();
                                    if (insn.OpCode == ILOpCode.Call && oparent == "System.ValueType")
                                        ReachBaseValueCall(m.DeclaringClass, oname);
                                }
                            }
                        }
                        NoteReflectionCall(module, handle, m.Context, insn.OpCode);
                        var t = ResolveCallTarget(module, handle, m.Context);
                        if (t is { ConstantMode: not ConstantMode.None }
                            && TryFoldConstantCall(m, t, insns, index, body, constrained is not null, ref entries, ref folds))
                            continue;
                        if (t is null && insn.OpCode is ILOpCode.Ldftn or ILOpCode.Ldvirtftn
                            && handle.Kind == HandleKind.MemberReference)
                            RejectTypedGCHandleAddress(module, (MemberReferenceHandle)handle, m.Context);
                        // A bodyless P/Invoke with a registered managed native
                        // implementation: the call site lowers to a direct call to the
                        // implementation (MethodCompiler.EmitNativeImplCall), so reach
                        // it and the initializer it triggers here — the Reach(t) below
                        // no-ops on Rva == 0.
                        if (t is { Rva: 0, PInvoke: { } tpinv } && NativeImplFor(tpinv) is { } timpl
                            && !ReferenceEquals(timpl, m))
                            ReachEntered(timpl);
                        // An async builder's Start, or an async iterator builder's
                        // MoveNext, lowers to a direct call of the state machine's
                        // MoveNext, which triggers the machine's initializer.
                        if (t is { Name: "MoveNext" } && handle.Kind == HandleKind.MethodSpecification
                            && IsStateMachineDriverSpec(module, (MethodSpecificationHandle)handle, m.Context))
                            ReachRootInitializer(t);
                        // --trim-godot-classes, the scan-side CUT: the registry
                        // cctor's per-class allocate lambdas are deferred here
                        // instead of reached; an unrecognized shape falls through
                        // to the ordinary Reach below (kept, never cut).
                        if (insn.OpCode == ILOpCode.Ldftn && t is not null
                            && TrimTryDeferRegistryLambda(m, t))
                        {
                            constrained = null;
                            continue;
                        }
                        // --trim-godot-classes release trigger: a user call site's
                        // generic arguments (GetNode<Sprite2D>, a method on
                        // Godot.Collections.Array<Sprite2D>) name engine wrappers.
                        if (trimUserSite)
                            TrimNoteCallSite(module, handle, m.Context);
                        // Retain the selected address and its entry initializer, not the interface slot.
                        if (insn.OpCode == ILOpCode.Ldftn && constrained is { } self
                            && t is { IsStatic: true, IsVirtual: true, DeclaringClass.IsInterface: true })
                        {
                            if (ResolveStaticVirtualAddress(self, t) is { } target)
                                ReachEntered(target);
                            constrained = null;
                            continue;
                        }
                        // Comparer<T>.Default: the row's lowering names the comparer object in
                        // place of the getter, and an address binds the getter's replay of it.
                        if (t is not null && CoreIntrinsics.MdComparerDefault.Matches(t))
                        {
                            if (insn.OpCode == ILOpCode.Ldftn)
                                NoteCallableBody(t, address: true);
                            else
                                ReachDefaultComparer(t);
                            constrained = null;
                            continue;
                        }
                        // Activator.CreateInstance<T>() -> synthesized `new T()`:
                        // the real reflection body is cut (ResolveCallTarget returns null
                        // above), so reach T's parameterless ctor — and, for a reference
                        // type, mark it allocated so its type-info/vtable emit. Mirrors
                        // the Comparer<T>.Default edge.
                        if (handle.Kind == HandleKind.MethodSpecification
                            && IsActivatorCreateInstanceSpec(module, (MethodSpecificationHandle)handle))
                        {
                            ReachActivatorCreateInstance(module.Reader.GetMethodSpecification((MethodSpecificationHandle)handle)
                                .DecodeSignature(SigProvider, m.Context).ToArray());
                            constrained = null;
                            continue;
                        }
                        // RuntimeHelpers.RunClassConstructor(typeof(T).TypeHandle)
                        // lowers at emit to T's idempotent __ensure wrapper (see the
                        // intrinsic in MethodCompiler): reach T's cctor body here so
                        // the wrapper is not empty, and skip the real reflection body.
                        if (t is { Name: "RunClassConstructor", DeclaringClass.FullName: "System.Runtime.CompilerServices.RuntimeHelpers" })
                        {
                            if (lastLdtokenType is { Kind: TypeKind.Class, Class: { } lcc }
                                && lcc.EnsureMembers().StaticCctor is { } lccc)
                                Reach(lccc);
                            constrained = null;
                            continue;
                        }
                        // Keep the residual shortcut's cut in sync with emission;
                        // the admitted endian family instead reaches the real DIM.
                        if (t is not null && insn.OpCode == ILOpCode.Call
                            && constrained is { Kind: TypeKind.Primitive, IsCanonPlaceholder: false }
                            && IsInterceptedReadBigEndian(t))
                        {
                            constrained = null;
                            continue;
                        }
                        if (t is not null && insn.OpCode == ILOpCode.Call
                            && constrained is { Kind: TypeKind.Class, Class: { } checkedSelf }
                            && CoreIntrinsics.Integer128CheckedInterfaceTarget(t) is { } checkedTarget)
                        {
                            ResolveInteger128CheckedInterface(module, constrainedHandle,
                                checkedSelf, checkedTarget, t.Context.MethodArgs);
                            constrained = null;
                            continue;
                        }
                        // `constrained. Int128 call INumberBase<TSelf>::CreateTruncating<TOther>`
                        // (System.Number.ParseBinaryInteger<TInteger> -> Int128.Parse): emit
                        // lowers the whole call inline to the sign/zero-extending widening (the
                        // interface-mediated Create* arm -> TranslateGenericIntrinsic), and the
                        // static-virtual member's DEFAULT interface body branches to
                        // TOther.TryConvertToTruncating — an InternalCall with no IL. So its
                        // body must NOT enter the tree; cut the ordinary Reach(t) edge below,
                        // exactly as the ReadBigEndian cut above does for its DIM. `t` is the
                        // resolved INumberBase<Int128>::CreateTruncating, so match the SAME row
                        // the call-site cut asks (Compilation.Resolve's MethodSpec arm) and the
                        // emit route asks (CreateTargetPrimitiveName) on the CONSTRAINED type's
                        // name + the member name — the constrained cut cannot drift from either.
                        // cut ⟹ route.
                        if (t is not null && insn.OpCode == ILOpCode.Call
                            && constrained is { Kind: TypeKind.Class, Class: { } i128scn }
                            && t.DeclaringClass.IsInterface
                            && CoreIntrinsics.MsInt128CreateConversion.Matches(i128scn.FullName, t.Name))
                        {
                            constrained = null;
                            continue;
                        }
                        if (insn.OpCode == ILOpCode.Call && t is not null
                            && TryResolveBinaryIntegerEndianCall(constrained, t) is { } endianBody)
                        {
                            ReachIntrinsicTypeMethod(endianBody);
                            constrained = null;
                            continue;
                        }
                        if (insn.OpCode == ILOpCode.Call && t is not null
                            && TryResolvePrimitiveParseCall(constrained, t) is { } parseBody)
                        {
                            ReachIntrinsicTypeMethod(parseBody);
                            constrained = null;
                            continue;
                        }
                        if (insn.OpCode == ILOpCode.Call && t is not null
                            && TryResolvePrimitiveWideConversionCall(constrained, t) is { } wideConversion)
                        {
                            ReachIntrinsicTypeMethod(wideConversion);
                            constrained = null;
                            continue;
                        }
                        if (insn.OpCode == ILOpCode.Call && t is not null
                            && TryResolveSimdAlignmentCall(module, handle, m.Context, constrainedHandle, constrained, t) is { } alignmentBody)
                        {
                            ReachIntrinsicTypeMethod(alignmentBody);
                            constrained = null;
                            continue;
                        }
                        // An ambiguous static slot emits a throw, so neither its
                        // default body nor either competing override is a call edge.
                        if (insn.OpCode == ILOpCode.Call
                            && constrained is { Kind: TypeKind.Class, Class: { } staticSelf }
                            && t is { IsStatic: true, DeclaringClass.IsInterface: true })
                        {
                            if (staticSelf.Context.TypeArgs.Length > 0)
                                EnsureCompleted(staticSelf);
                            if (!ContainsCanonPlaceholder(staticSelf))
                            {
                                ResolveStaticVirtualImpl(staticSelf, t, out bool staticAmbiguous);
                                if (staticAmbiguous)
                                {
                                    constrained = null;
                                    continue;
                                }
                            }
                        }
                        if (t is not null)
                        {
                            if (insn.OpCode == ILOpCode.Call
                                || insn.OpCode == ILOpCode.Ldftn && IsReflectedTemplateInstanceTarget(m, t))
                                ReachCallFromReflectedTemplateBody(m, t);
                            else
                                Reach(t);
                            if ((insn.OpCode == ILOpCode.Ldftn
                                    || insn.OpCode == ILOpCode.Ldvirtftn && (!t.IsVirtual || BindsOwnBody(t)))
                                && ReplacesReachableBody(t))
                                NoteCallableBody(t, address: true);
                            // A virtual/interface dispatch reaches the actual
                            // override in each allocated reference type, not the
                            // whole dispatchable surface. A callvirt constrained to
                            // a concrete VALUE primitive is not a dispatch at all:
                            // the emit side always devirtualizes it to the
                            // type-specialized op (TryEmitValueConstrained) or fails
                            // loudly — it never boxes and never touches an interface
                            // slot — so it must not cross the slot with every
                            // allocated type (a generic ISpanFormattable helper
                            // closed over int would otherwise drag every boxed
                            // struct's TryFormat body, e.g. Half's float-formatting
                            // cascade, into the tree). A width-preserving integer
                            // canon placeholder is the same story — its group holds
                            // only integers/enums, which the shared body either
                            // devirtualizes or taints back to concrete trials. The
                            // reference primitives (Object/String, including the
                            // reference canon placeholder) keep the cross-product:
                            // those deref to a real dispatch.
                            if ((insn.OpCode == ILOpCode.Callvirt || insn.OpCode == ILOpCode.Ldvirtftn)
                                && t.IsVirtual
                                && !(insn.OpCode == ILOpCode.Callvirt
                                     && constrained is { Kind: TypeKind.Primitive, Primitive: not (PrimitiveTypeCode.Object or PrimitiveTypeCode.String) }))
                                ReachUsedVirtual(t);
                            // A generic virtual method has no vtable slot; its dispatch
                            // goes through a per-instantiation type-switch dispatcher whose
                            // override cases are reached here (see ReachUsedGvm).
                            // A shared trial either binds a constrained call directly
                            // or taints before dispatch, so it cannot consume a dispatcher.
                            // A value-type constrained call reaches its direct body below.
                            if ((insn.OpCode == ILOpCode.Callvirt || insn.OpCode == ILOpCode.Ldvirtftn)
                                && IsGvmCall(t) && !IsCanonicalMethod(m)
                                && !(insn.OpCode == ILOpCode.Callvirt
                                     && constrained is { Kind: TypeKind.Class, Class.IsValueType: true }))
                                ReachUsedGvm(t, bindingSite: insn.OpCode == ILOpCode.Ldvirtftn);
                        }
                        // Array.Sort<T>(…, IComparer<T>) dispatches T's comparer via a
                        // transpiler-emitted thunk, not an IL callvirt — and Array
                        // is intrinsic-mapped so ResolveCallTarget returns null (above).
                        // Mark IComparer<T>.Compare used so each allocated comparer's
                        // Compare impl is emitted; otherwise the interface slot is nullptr.
                        if (handle.Kind == HandleKind.MethodSpecification)
                            ReachSortComparerCompare(module, (MethodSpecificationHandle)handle, m.Context);
                        // The non-generic counterpart of the sort-comparer reach above: the
                        // Array.Sort/BinarySearch(Array, …) overloads (System.Array is intrinsic-
                        // mapped, so ResolveCallTarget returned null and no callvirt marked the
                        // element order used) and Comparer.Compare / IComparer.Compare (the
                        // body-intercepted Comparer.Compare + its inline route). Mark non-generic
                        // System.IComparable (and IComparer for the comparer overloads) used and lay
                        // down their type-infos.
                        if (insn.OpCode is ILOpCode.Call or ILOpCode.Callvirt
                            && handle.Kind is HandleKind.MemberReference or HandleKind.MethodDefinition)
                            ReachNonGenericOrderingReferences(module, handle);
                        // Array.{Index,LastIndex}Of<T> / a MemoryExtensions span scan
                        // compares its elements in an emitted loop — same devirtualized
                        // EqualityComparer<T>.Default the Dictionary key path uses, and
                        // just as invisible to the MemberRef comparer hook below (these
                        // are MethodSpecs of an intrinsic type). Reach T's equality.
                        if (handle.Kind == HandleKind.MethodSpecification)
                            ReachElementScanEquality(module, (MethodSpecificationHandle)handle, m.Context);
                        if (insn.OpCode is ILOpCode.Call or ILOpCode.Callvirt or ILOpCode.Ldftn or ILOpCode.Ldvirtftn
                            && handle.Kind is HandleKind.MemberReference or HandleKind.MethodDefinition
                            && (handle.Kind == HandleKind.MemberReference
                                ? module.Reader.GetString(module.Reader.GetMemberReference((MemberReferenceHandle)handle).Name)
                                : module.Reader.GetString(module.Reader.GetMethodDefinition((MethodDefinitionHandle)handle).Name))
                                is ("IndexOf" or "LastIndexOf" or "GetValue") and var arrayMember
                            && CallTargetTypeName(module, handle) == "System.Array")
                        {
                            if (arrayMember == "GetValue")
                                _arrayGetValueUsed = true;
                            else
                                NoteNonGenericArraySearch(m, insn.Offset);
                        }
                        // A custom (non-Task) awaiter that genuinely suspends —
                        // AwaitOnCompleted/AwaitUnsafeOnCompleted resolves only to
                        // MoveNext above; also reach the awaiter's OnCompleted and the
                        // synthesized System.Action delegate type.
                        if (handle.Kind == HandleKind.MethodSpecification)
                            ReachCustomAwaiterContinuation(module, (MethodSpecificationHandle)handle, m.Context);
                        // ThreadPool.UnsafeQueueUserWorkItem(IThreadPoolWorkItem, bool)
                        // lowers to a pool item calling Execute through the interface
                        // table at run time — no IL callvirt edge, so mark the slot
                        // used here (ThreadPool is intrinsic; ResolveCallTarget
                        // returned null above).
                        if (handle.Kind is HandleKind.MemberReference or HandleKind.MethodDefinition)
                        {
                            ReachThreadPoolWorkItemExecute(module, handle, m.Context);
                            ReachSynchronizationContextPost(module, handle);
                        }
                        NoteTaskSchedulerDispatch(m, handle, insns, index, body, ref entries);
                        // A dispatch through (I)EqualityComparer<T> — the GetHashCode/
                        // Equals a Dictionary/HashSet runs on its key — devirtualizes at
                        // emit to the key's type-specialized op. For a
                        // value-type (struct) key that means calling the struct's own
                        // GetHashCode / IEquatable<T>.Equals override, so reach those here
                        // — gated on the comparer dispatch, the genuine key-use site, so a
                        // struct merely boxed elsewhere doesn't drag its equality in.
                        if (handle.Kind == HandleKind.MemberReference
                            && module.Reader.GetMemberReference((MemberReferenceHandle)handle).Parent.Kind == HandleKind.TypeSpecification)
                        {
                            var cmpParent = module.Reader.GetTypeSpecification(
                                (TypeSpecificationHandle)module.Reader.GetMemberReference((MemberReferenceHandle)handle).Parent)
                                .DecodeSignature(SigProvider, m.Context);
                            if (cmpParent is { Kind: TypeKind.Class, Class: { } cmpCls })
                                ReachComparerKeyEquality(cmpCls);
                        }
                        if (handle.Kind == HandleKind.MethodSpecification)
                        {
                            var fms = module.Reader.GetMethodSpecification((MethodSpecificationHandle)handle);
                            string? specOwner = MethodSpecParentTypeName(module, fms);
                            string specName = MethodSpecMethodName(module, fms);
                            if (IsMinMaxThrow(specOwner, specName))
                                ReachMinMaxBoundFormatting(fms.DecodeSignature(SigProvider, m.Context).ToArray());
                            if (specOwner == "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler"
                                && specName == "AppendFormatted"
                                && fms.DecodeSignature(SigProvider, m.Context).ToArray() is [{ Kind: TypeKind.Class, Class: { } fc }, ..]
                                && EnsureShape(fc).IsValueType)
                            {
                                // AppendFormatted<T> invokes a struct's IFormattable
                                // implementation directly even without a format string.
                                if (InterpolationFormatter(fc) is { } formatter)
                                    ReachEntered(formatter);
                                else
                                {
                                    if (EffectiveToString(fc) is { } fts)
                                        ReachEntered(fts);
                                    if (EffectiveToStringFormat(fc) is { } ftsf)
                                        ReachEntered(ftsf);
                                }
                            }
                            // string.Join<T>(sep, IEnumerable<T>) / Concat<T>(IEnumerable<T>)
                            // and StringBuilder.AppendJoin<T> over an operand not statically
                            // an array or a List<T> emit an interface-enumeration loop, not an
                            // IL callvirt — so the intrinsic GetEnumerator/MoveNext/Current/
                            // Dispose edges are invisible to ResolveCallTarget above.
                            // Reach those interface methods so each *allocated*
                            // IEnumerable<T> collection's enumerator impl is emitted
                            // (use-site gated on the spec).
                            if (IsGenericJoinCall(specOwner, specName))
                                ReachJoinEnumeration(fms.DecodeSignature(SigProvider, m.Context).ToArray());
                        }
                        // The string-element non-generic overloads — Join(string,
                        // IEnumerable<string>) / Concat(IEnumerable<string>) — are a
                        // plain MemberReference (not a spec), so the spec branch above
                        // misses them. When such a call's signature carries a generic
                        // (IEnumerable<string>) operand, the emit may lower it to the
                        // same interface-enumeration loop, so reach string enumeration
                        // (gated on the IEnumerable param, not every Concat).
                        if (handle.Kind == HandleKind.MemberReference
                            && MemberRefParentTypeName(module, (MemberReferenceHandle)handle) == "System.String")
                        {
                            var smr = module.Reader.GetMemberReference((MemberReferenceHandle)handle);
                            if (IsStringJoinCall("System.String", module.Reader.GetString(smr.Name)))
                                ReachStringJoinEnumeration(smr.DecodeMethodSignature(SigProvider, m.Context));
                        }
                        // Task.WhenAll/WhenAny over an IEnumerable<Task<T>> (List, a
                        // LINQ result, …) emits an inline interface-enumeration loop to
                        // materialize the inputs. Like the Join path this is
                        // invisible to ResolveCallTarget (Task is intrinsic-mapped, so
                        // the edge above is null) — reach the element task's enumeration
                        // so each allocated source collection's enumerator impl is
                        // emitted (gated on the combinator call's IEnumerable operand).
                        if (insn.OpCode == ILOpCode.Call
                            && TaskCombinatorEnumerableElement(module, handle, m.Context) is { } tc)
                            ReachTaskCombinatorEnumeration(tc);
                        if (insn.OpCode is ILOpCode.Call or ILOpCode.Ldftn)
                            NoteCompletedTaskRuntimeType(module, handle);
                        // A program touching CancellationTokenSource / CancellationToken
                        // can produce a CANCELED task / ThrowIfCancellationRequested,
                        // which throws an OperationCanceledException built in the runtime
                        // — force-reach that type so it is catchable by a typed clause.
                        // An unwrapping Run also classifies an OCE thrown by its
                        // outer delegate, even without a CancellationToken API call.
                        string? callOwner = CallTargetTypeName(module, handle);
                        if (IsCancellationType(callOwner)
                            || callOwner == "System.Threading.Tasks.Task" && CanceledExceptionTypeInfoName is null
                                && CallTargetMethodName(module, handle) == "Run" && TaskRunUnwraps(module, handle, m.Context))
                            ReachCancellationException();
                        // Async Task/ValueTask builders turn an OperationCanceledException
                        // passed to SetException into a CANCELED task. The lowering tests
                        // against the real exception type-info, so force-reach/register it
                        // even when cancellation is produced without a token API call.
                        if (IsAsyncTaskBuilderSetException(module, handle, m.Context))
                            ReachCancellationException();
                        // Internal FromCanceled(OCE) may be called without a token API
                        // edge. The native capture still needs the emitted token layout.
                        if (CallTargetMethodName(module, handle) is "FromCanceled" and var canceledName
                            && IsCanceledTaskFactory(callOwner, canceledName))
                            ReachCancellationException();
                        // TaskCompletionSource(<T>).SetCanceled/TrySetCanceled builds the
                        // same runtime OperationCanceledException — same force-reach. The
                        // generic TCS<T> is a TypeSpec MemberRef (invisible to
                        // CallTargetTypeName), so key on the cheap member-name check first
                        // and decode the parent only then.
                        if (handle.Kind == HandleKind.MemberReference
                            && module.Reader.GetMemberReference((MemberReferenceHandle)handle) is var tcsmr
                            && module.Reader.GetString(tcsmr.Name) is ("SetCanceled" or "TrySetCanceled") and var tcsName
                            && (IsCompletionSourceCancel(MemberRefParentTypeName(module, (MemberReferenceHandle)handle), tcsName)
                                || (tcsmr.Parent.Kind == HandleKind.TypeSpecification
                                    && module.Reader.GetTypeSpecification((TypeSpecificationHandle)tcsmr.Parent)
                                           .DecodeSignature(SigProvider, m.Context)
                                        is { Kind: TypeKind.Class, Class: { } tcscls }
                                    && IsCompletionSourceCancel(GenericDefFullName(tcscls), tcsName))))
                            ReachCancellationException();
                        // `new ValueTask(source, token)` initialized IN PLACE lowers to
                        // ldloca + `call .ctor`, not newobj — the same source-backed
                        // bridge, dispatching GetResult/OnCompleted through the source's
                        // interface table, and just as invisible to ResolveCallTarget
                        // (ValueTask is intrinsic). Reach the same slots the newobj form
                        // does; the bridge no-ops on every other ctor shape and on every
                        // other type, so this only pays a name compare per call site.
                        if (insn.OpCode == ILOpCode.Call && IsCtorToken(module, handle))
                            ReachValueTaskSourceBridge(module, handle, m.Context);
                        // A constrained call/callvirt on a value type whose target is an
                        // interface or Object/ValueType virtual emits a direct call to the
                        // struct's implementation — reach it so it is transpiled.
                        if (insn.OpCode == ILOpCode.Callvirt && constrained is { } cn)
                            ReachConstrainedImpl(module, handle, cn, m.Context);
                        // The `call` (not callvirt) analogue: a static-abstract interface
                        // member invoked via `constrained. call` (generic math / Linq's
                        // IMinMaxCalc comparers / class-typed operator implementors)
                        // devirtualizes to the constrained type's static impl, which must
                        // therefore be transpiled. `t` is the resolved (substituted)
                        // interface method, so match its SigKey against the type's static
                        // methods. Mirrors the emit-side admission: value types plus
                        // placeholder-free reference classes — interfaces included, since
                        // an interface type argument carries its own explicit static
                        // impls (a no-impl interface resolves to null and reaches nothing).
                        if (insn.OpCode == ILOpCode.Call
                            && constrained is { Kind: TypeKind.Class, Class: { } scn }
                            && t is { IsStatic: true } && t.DeclaringClass.IsInterface)
                        {
                            // A generic struct comparer (e.g. Linq's MinCalc<T>) arrives
                            // unspecialized from ResolveTypeTokenForScan, so its IsValueType
                            // flag (set only by CompleteShape's ValueType-base scan)
                            // is still false — complete it first. Restricted to generic
                            // specializations: a non-generic struct (e.g. Int128) is already
                            // field-populated + flagged by pass 2, and re-completing it would
                            // duplicate its fields.
                            if (scn.Context.TypeArgs.Length > 0)
                                EnsureCompleted(scn);
                            if (scn.IsValueType || !ContainsCanonPlaceholder(scn))
                                ReachStaticVirtualImpl(scn, t);
                        }
                        // The integer-primitive twin of the arm above, mirroring the
                        // emit-side admission (ConstrainedStaticVirtualSelf): a
                        // constrained TSelf closed to one of the eight integer widths
                        // resolves against its CoreLib struct. Reach() itself cuts an
                        // impl on an intrinsic type (the word-size structs — emit routes
                        // those through the intrinsic tables), and the sub-word
                        // inline-lowered member set (Parse/TryParse and the format
                        // family) is excluded here exactly as emit excludes it from the
                        // direct call — so only the members emit direct-calls (the
                        // sub-word types' plain-named real bodies: Clamp, Max, …) enter
                        // the tree. Emit's remaining fallback, the member's default
                        // interface body, is reached by the ordinary Reach(t) edge above.
                        if (insn.OpCode == ILOpCode.Call
                            && constrained is { Kind: TypeKind.Primitive, Primitive: var cpc, IsCanonPlaceholder: false }
                            && t is { IsStatic: true } && t.DeclaringClass.IsInterface
                            && CoreIntrinsics.PrimitiveIntegerFullName(cpc) is { } cpn
                            && FindClassByFullName(cpn) is { } pcls
                            && ResolveStaticVirtualImpl(pcls, t, out _) is { } pimpl
                            && !CoreIntrinsics.IsInlineLoweredPrimitiveMember(pimpl.DeclaringClass.FullName, pimpl.Name))
                            Reach(pimpl);
                        constrained = null;
                        continue; // edge handled; next instruction
                    }
                    case ILOpCode.Newobj:
                    {
                        NoteObfuscationCall(module, handle, m.Context);
                        var ctor = ResolveCallTarget(module, handle, m.Context);
                        if (ctor is not null)
                        {
                            // An exception newobj is intercepted at EMIT time so the base
                            // Dn2CppExceptionObject prefix (type/message/inner) is seeded
                            // by the transpiler, not by the real Exception(string) ctor.
                            // For System.Exception itself and runtime-raised BCL exceptions
                            // that leaves the transpiled ctor body unused; for a user-defined
                            // derived exception the emit-side path DirectCalls this body after
                            // seeding the prefix, so its `Result = code;` writes reach the
                            // derived struct. Reaching it either way keeps the exception
                            // type-info + base chain + GetType path emitting unchanged.
                            Reach(ctor);
                            ReachAllocatedType(ctor.DeclaringClass);
                        }
                        else
                            // The IValueTaskSource-backed ValueTask ctor (intrinsic
                            // ValueTask, so ResolveCallTarget returned null): its
                            // emit dispatches GetResult/OnCompleted through the
                            // source's interface table at run time — reach those
                            // slots + the continuation delegate type here.
                            ReachValueTaskSourceBridge(module, handle, m.Context);
                        continue;
                    }
                    case ILOpCode.Box:
                    {
                        // Boxing a value type allocates its boxed form on the heap;
                        // the box can then be dispatched through an interface
                        // (e.g. a List<T>.Enumerator struct boxed as IEnumerator<T>
                        // by foreach over IEnumerable<T>). Mark it allocated so its
                        // used interface/virtual slots are reached and its interface
                        // dispatch table is emitted — a value type is otherwise
                        // dispatched only via direct constrained calls.
                        // A specialization learns it is a value type with its shape,
                        // which a box may be the first to ask for. The box of a
                        // Nullable<T> is a boxed T (or null), so T is what is allocated
                        // and what the box's slots dispatch on.
                        if (ResolveTypeTokenForScan(module, handle, m.Context) is { Kind: TypeKind.Class } boxedType
                            && EnsureShape(boxedType.Class!) is { IsValueType: true } bc)
                        {
                            var held = NullableUnderlying(boxedType) is { Kind: TypeKind.Class } nt
                                && EnsureShape(nt.Class!) is { IsValueType: true } nu ? nu : bc;
                            ReachValueBox(held);
                            // A boxed struct dispatches its ToString through the
                            // type-info's tostring slot wherever the box is formatted: a
                            // callvirt, a method group, string.Join or a formatting call.
                            // A non-framework struct's override is reached at the box. A
                            // framework struct's is reached once the program formats some
                            // object: framework structs are boxed far more often than
                            // formatted. Primitives are excluded — the runtime
                            // formats boxed primitives directly, and their real ToString
                            // pulls culture/Calli.
                            if (IsUserModule(held.Module) && EffectiveToString(held) is { } heldToString)
                                Reach(heldToString);
                        }
                        continue;
                    }
                    case ILOpCode.Ldfld:
                    case ILOpCode.Ldflda:
                    case ILOpCode.Stfld:
                    case ILOpCode.Ldsfld:
                    case ILOpCode.Ldsflda:
                    case ILOpCode.Stsfld:
                    {
                        // A static field access on a type that is never allocated
                        // still needs the declaring type emitted and its static
                        // initializer run — e.g. List<T>'s empty-list fast path
                        // returns SZGenericArrayEnumerator<T>.Empty, a static field
                        // on a type reached only here. Without this the field/type
                        // C++ symbol is undeclared (it never enters the
                        // signature-driven emit set) and the static stays
                        // zero-inited. Reaching the .cctor declares a reachable
                        // method on the type (so it is emitted) and, if the .cctor
                        // allocates the type, pulls its layout + used virtual slots.
                        // Intrinsic/bounded declaring types are cut by ReachCctor ->
                        // Reach, so this does not drag their initializers in.
                        bool isStatic = insn.OpCode is ILOpCode.Ldsfld or ILOpCode.Ldsflda or ILOpCode.Stsfld;
                        if (ResolveFieldClass(m, handle) is { } fc)
                        {
                            string name = handle.Kind == HandleKind.MemberReference
                                ? reader.GetString(reader.GetMemberReference((MemberReferenceHandle)handle).Name)
                                : reader.GetString(reader.GetFieldDefinition((FieldDefinitionHandle)handle).Name);
                            NoteTypeContracts(fc);
                            if (EnsureShape(fc).Fields.FirstOrDefault(f => f.Name == name) is { } field)
                            {
                                NoteTypeContracts(field.Type);
                                NoteDynamicDependencySource(field.DeclaringClass, field.Handle);
                            }
                            if (isStatic)
                                ReachCctor(ReflectionStaticFieldOwner(fc, name));
                        }
                        if (isStatic)
                            continue;
                        break;
                    }
                }

                switch (handle.Kind)
                {
                    case HandleKind.TypeSpecification:
                    {
                        var ts = reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(SigProvider, m.Context);
                        // --trim-godot-classes release trigger: a generic type
                        // token's arguments (initobj/ldflda/… over
                        // Godot.Collections.Array<Sprite2D>) name engine wrappers.
                        if (trimUserSite)
                            TrimNoteNamedType(ts);
                        break;
                    }
                    case HandleKind.MemberReference:
                    {
                        var mr = reader.GetMemberReference((MemberReferenceHandle)handle);
                        if (mr.Parent.Kind == HandleKind.TypeSpecification)
                        {
                            var mrp = reader.GetTypeSpecification((TypeSpecificationHandle)mr.Parent).DecodeSignature(SigProvider, m.Context);
                            if (trimUserSite)   // as above: the member's declaring type arguments
                                TrimNoteNamedType(mrp);
                        }
                        break;
                    }
                    case HandleKind.MethodSpecification:
                        ResolveMethodSpec(module, (MethodSpecificationHandle)handle, m.Context);
                        if (trimUserSite)   // as above: the instantiation's arguments
                            TrimNoteCallSite(module, handle, m.Context);
                        break;
                }
            }
            if (folds is not null)
                (_constantFolds ??= new())[m] = folds;
            // After the edges, so the instantiations this body names exist when its
            // reflection sites probe for them.
            if (module.ReflectionSummaries.TryGetValue(m.Handle, out var reflectionSummary))
                ApplyReflectionSummary(m, reflectionSummary, liveness);
        }
        // Filtered, like every other broad catch (see Compilation.IsMustEscape): this arm
        // does not swallow, but it RE-WRAPS — and a re-wrap is a downgrade. An
        // InstantiationBoundException IS a NotSupportedException, so an unfiltered catch
        // here rethrows the bound as a plain one, and every `when (!IsMustEscape(e))`
        // upstream then reads it as an ordinary unsupported-shape report: the mode that
        // records those as gap rows and keeps draining would carry on feeding the very
        // overrun the bound exists to stop. It would also decorate twice — the bound's own
        // message already carries InstantiationDriver's `[chain: …]`.
        catch (NotSupportedException ex) when (!IsMustEscape(ex))
        {
            throw new NotSupportedException($"{m.DeclaringClass.FullName}.{m.Name}: {ex.Message} [chain: {ReachChain(m)}]");
        }
    }
}

/// <summary>The reachable-method set, plus the append-only log of its admissions.
///
/// <para>The log is what lets a consumer act on what is new since it last looked
/// instead of re-deriving the whole answer: <c>CppEmitter.CompileReachableBodies</c>
/// drains it by cursor each round rather than re-walking every class. It is a wrapper
/// around the set rather than a second field beside it precisely so an admission
/// cannot land in one and not the other — <see cref="Add"/> is the only way in, and a
/// new reach path gets logged whether or not its author knew the log existed.</para>
///
/// <para>A log entry records that the method was admitted at that point, not that it
/// is a member now: <see cref="Remove"/> exists (<c>FinalizeSharedGenerics</c> evicts
/// the canonical methods no real user binds to, and <c>Compilation.Reach</c>'s
/// scan-less re-admission path evicts before re-adding). So a cursor consumer must
/// re-test <see cref="Contains"/> before acting — and may then forget the entry, since
/// a re-admission appends a fresh one.</para></summary>
internal sealed class ReachableSet : IEnumerable<MethodInfo>
{
    private readonly HashSet<MethodInfo> _set = new();
    private readonly List<MethodInfo> _order = new();

    /// <summary>Admissions in order, including any since removed (see the remarks).</summary>
    internal IReadOnlyList<MethodInfo> Order => _order;

    internal bool Add(MethodInfo m)
    {
        if (!_set.Add(m))
            return false;
        _order.Add(m);
        return true;
    }

    internal bool Contains(MethodInfo m) => _set.Contains(m);

    internal bool Remove(MethodInfo m) => _set.Remove(m);

    internal int Count => _set.Count;

    /// <summary>The set's own struct enumerator, so a <c>foreach</c> over this binds to it
    /// rather than to the boxing <see cref="IEnumerable{T}"/> one the LINQ surface needs.</summary>
    public HashSet<MethodInfo>.Enumerator GetEnumerator() => _set.GetEnumerator();

    IEnumerator<MethodInfo> IEnumerable<MethodInfo>.GetEnumerator() => _set.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => _set.GetEnumerator();
}
