using System.Reflection.Metadata;

namespace Dn2Cpp;

// THE INTERCEPT DESCRIPTOR REGISTRY — what it guarantees, and what it does not.
//
// Every intercepted BCL member set below is written down here once, as a row: a pure
// predicate plus the cut kind, the emit arm, and (for the scan) the continuation kind.
// Each asker references the row it needs AT ITS OWN CHAIN POSITION — there is no shared
// walk, and unifying the orders would change which line answers a token, and with it the
// emitted bytes. What that buys is one spelling per member set, so two copies cannot
// diverge silently until the C++ linker reports an undefined symbol.
//
// What it does NOT buy:
//
//   * A row does not FORCE both of its askers to reference it. Wiring a new row into
//     only the resolver still compiles and still passes the self-check, re-creating the
//     cut-without-route failure. The registry makes that visible — each row's doc
//     comment names its askers — not impossible.
//   * VerifyInterceptRegistry sees only the tables' own structure. WHICH CALL SITES
//     REFERENCE WHICH ROW lives in Compilation.Resolve.cs, Compilation.Reachability.cs
//     and MethodCompiler.Call.cs, and no walk over an array of rows can decide it.
//   * Not every intercept is a row: the non-pure predicates, the receiver-side
//     route-without-cut tests, the argument-rewriting intercepts, the per-instance
//     halves of the bounded and dynamic-codegen sets, and the RunClassConstructor mouth
//     ScanNeedsParentTypeName carries are each written out at their site with a comment
//     naming their counterpart. The rule for telling them apart is in AGENTS.md and
//     docs/ARCHITECTURE.md §4-B.
//
// What actually CATCHES a cut ⟹ route violation is CppEmitter.AssertCalledBodiesEmitted,
// at transpile time, and only if the corpus walks the orphaned call — a net, not a proof.

/// <summary>What the reachability asker does with a call token a descriptor row
/// matches. The row carries this beside the emit arm so the one-directional
/// invariant between the two askers — cut ⟹ route (AGENTS.md) — is a property of
/// the ROW rather than of two lists kept in step by hand: a member set cannot be
/// cut without the same row naming the arm that lowers its orphaned calls.</summary>
internal enum InterceptCutKind
{
    /// <summary>No reachability action — the row only routes the call at emit; the
    /// real body stays in the tree.
    ///
    /// <para><b>A cut resolver must NEVER reference a CutKind.None row.</b> Route-without-cut
    /// is mere bloat (a body transpiled that nothing calls); cutting a row that says None is
    /// a SILENT MISCOMPILE, because what these rows route is precisely the lowering whose
    /// real body must survive. <see cref="CoreIntrinsics.MrGcKeepAlive"/> is the case to
    /// hold in mind: cut its body and the liveness barrier GC.KeepAlive exists to provide
    /// disappears — an empty transpiled body is inlinable and -O2 erases it. Nothing fails;
    /// the C++ compiles, links, and collects an object that was supposed to be
    /// pinned.</para></summary>
    None,
    /// <summary>The edge to the real body is deleted (<c>ResolveCallTarget</c>
    /// answers null), so the emit arm must lower every call the cut orphans.</summary>
    Cut,
    /// <summary>The method stays reachable — its vtable slot stays a real
    /// pointer — but its IL is never scanned; the emitter synthesizes the body
    /// in its place.</summary>
    BodyReplace,
    /// <summary>The subtree behind the body is cut and the call site is neutralized or
    /// trapped. Every asker goes through <c>Compilation.IsBoundedMethod</c> — the merge
    /// point, which unions the core row with the backend's
    /// <c>IEmitBackend.AdditionalBoundedMethods</c> and the CLI's <c>--cut</c> specs.
    /// Deliberately NOT <see cref="CoreIntrinsics.IsBoundedMethod"/>: that is the static
    /// core half only, and reading it as the whole bounded set silently under-reports a
    /// backend's cuts.</summary>
    Bounded,
}

/// <summary>What the reachability SCAN (<c>Compilation.ScanBodyForGenerics</c>) does with
/// a call token a row matches, and how its loop continues afterwards. The scan is not the
/// resolver: it walks a body's tokens and, for a handful of members, records a use or
/// reaches something the IL does not name BEFORE deciding whether to ask
/// <c>ResolveCallTarget</c> at all. The two continuations are not interchangeable — one
/// keeps the ordinary call edge, the other replaces it — so the row spells out which rather
/// than leaving it implied by where the <c>continue</c> sits.</summary>
internal enum InterceptScanEffect
{
    /// <summary>The row has no reachability-scan action at all (every row outside
    /// <see cref="CoreIntrinsics.ScanIntercepts"/>).</summary>
    None,
    /// <summary>The scan records the use and then RESOLVES the token as it would
    /// have anyway — the ordinary call edge is untouched. The mark is pure
    /// addition, so a row carrying this continuation never cuts
    /// (<see cref="InterceptCutKind.None"/>).</summary>
    MarkThenResolve,
    /// <summary>The scan performs its effect and SKIPS resolution entirely —
    /// <c>constrained = null; continue;</c>, the scan-side shape of a cut. The
    /// effect may touch Compilation state (reach a type, mark a slot), which is
    /// exactly why the effect BODY stays at the call site: a row is pure, and a
    /// predicate the innermost scan loop asks must stay that way.</summary>
    EffectThenSkipResolve,
}

/// <summary>Which emit arm lowers a matched call. One member per route. The two
/// dispatch switches over this enum — <c>MethodCompiler.TryEmitMethodDefIntercept</c>
/// and <c>MethodCompiler.TryEmitMemberRefIntercept</c> — each carry a case
/// for the arms whose mouth IS that funnel and end in a THROWING DEFAULT, so a row
/// minted without an arm, or routed through the funnel that does not own its arm,
/// fails the first transpile that matches it rather than falling through to
/// <c>EmitManagedCall</c> and naming a body the cut deleted.
///
/// <para>Neither switch is exhaustive over this enum, by design: an arm with no case in
/// either funnel is DOCUMENTARY — it names a mouth outside both (a whole synthesized body,
/// a call-site arm deep inside <c>EmitManagedCall</c>, a position that is itself semantics,
/// a lowering that lives in the C++ runtime) — and the throwing default is what enforces
/// that. Each is marked below.</para>
///
/// <para><see cref="Unspecified"/> is the zero value on purpose. A row constructed without
/// naming an arm must not silently acquire whichever member happens to sit first;
/// <see cref="CoreIntrinsics.VerifyInterceptRegistry"/> rejects it and both funnels'
/// throwing default catches it.</para></summary>
internal enum InterceptEmitArm
{
    /// <summary>No arm named — never valid on a row, and the zero value for exactly
    /// that reason: a default-initialized arm must be REJECTED rather than aliasing a
    /// real route. Asserted by <see cref="CoreIntrinsics.VerifyInterceptRegistry"/>.</summary>
    Unspecified,
    /// <summary><c>MethodCompiler.EmitPInvokeCall</c> refuses the absent ICU PAL
    /// unless an explicit native binding or managed implementation supplies it.</summary>
    AbsentGlobalizationNativeThrow,
    /// <summary><c>MethodCompiler.EmitPInvokeCall</c> refuses CoreLib's CoreCLR
    /// entry points unless an explicit binding or managed implementation supplies them.</summary>
    AbsentCoreClrQCallThrow,
    /// <summary><c>MethodCompiler.EmitRuntimePrimitive</c> — total over
    /// <see cref="CoreIntrinsics.LoweredRuntimePrimitive"/>: an unmodeled shape
    /// leaves through its throw, never through <c>EmitManagedCall</c>.</summary>
    RuntimePrimitive,
    /// <summary><c>MethodCompiler.TryEmitEventSourceNoOp</c> — EventSource.IsEnabled
    /// folds to false (the provider-member fold behind the same method stays a
    /// separate, non-pure route: it needs the ClassInfo).</summary>
    EventSourceNoOp,
    /// <summary><c>MethodCompiler.TryEmitRegexCompileFold</c> — a dead null
    /// RegexRunnerFactory.</summary>
    RegexCompileFold,
    /// <summary><c>MethodCompiler.TryEmitConstFoldedGetter</c> — the call site
    /// pushes the folded constant.</summary>
    ConstFoldedGetter,
    /// <summary><c>MethodCompiler.TryEmitConstFoldedStringCall</c> — the call site
    /// discards the arguments and pushes the folded string literal
    /// (<see cref="CoreIntrinsics.ConstFoldedStringCall"/>). Distinct from
    /// <see cref="ConstFoldedGetter"/> because that one pushes an int32 and pops
    /// nothing: these are not zero-argument getters.</summary>
    ConstFoldedStringCall,
    /// <summary>SerializationInfo.ThrowIfDeserializationInProgress — discard the
    /// arguments; no BinaryFormatter deserialization ever runs here.</summary>
    DeserializationGuardNoOp,
    /// <summary>The System.Environment surface — <c>EmitIntrinsic</c> under the
    /// literal type key.</summary>
    EnvIntrinsic,
    /// <summary>The companion tool launcher, lowered to the native spawn/wait helper.</summary>
    ToolProcess,
    /// <summary>The WinZip AES factories — discard the arguments and emit
    /// <c>dn2cpp_throw_platform_not_supported</c>
    /// (<c>Compilation.AbsentWinZipAesThrowMessage</c>).</summary>
    AbsentWinZipAesThrow,
    /// <summary>Selectively inline-lowered primitive members from
    /// <see cref="CoreIntrinsics.IsInlineLoweredPrimitiveMember"/> and
    /// <see cref="CoreIntrinsics.LoweredPrimitiveEqualsObject"/> —
    /// <c>EmitIntrinsic</c> under the declaring type.</summary>
    InlinePrimitive,
    /// <summary>System.Collections.Comparer.Compare — <c>EmitIntrinsic</c> (lowers
    /// to dn2cpp_object_compare). TWO mouths share this arm: the call site (the
    /// MethodDef/MemberRef funnels) and the BODY, which <c>CppEmitter</c>
    /// synthesizes from the same intrinsic lowering (<c>CompileCoreIntrinsicWrapper</c>)
    /// so the IComparer.Compare interface slot points at the boxed-object order.
    /// One arm because it is one lowering, reached twice.</summary>
    ComparerCompare,
    /// <summary>Comparer&lt;T&gt;.Default — <c>MethodCompiler.EmitComparerDefault</c>
    /// allocates the comparer the real getter would create; a body the getter's own
    /// symbol needs replays the same allocation.</summary>
    ComparerDefault,
    /// <summary>ExecutionContext.Capture() — push the null "nothing to flow"
    /// encoding every consumer already handles.</summary>
    ExecutionContextCaptureNull,
    /// <summary>ExecutionContext.Run/RunInternal — invoke ContextCallback directly.</summary>
    ExecutionContextRunDirect,
    /// <summary>SynchronizationContext's thread-slot statics —
    /// <c>EmitIntrinsic</c> under the literal type key (the per-thread
    /// dn2cpp_sync_ctx_get/set slot).</summary>
    SyncContextSlot,
    /// <summary>A member of an intrinsic-mapped type
    /// (<see cref="CoreIntrinsics.IsIntrinsicType"/>) — <c>EmitIntrinsic</c>
    /// under the declaring type.</summary>
    IntrinsicDispatch,
    /// <summary>MemoryExtensions.ToUpperInvariant/ToLowerInvariant over char
    /// spans (<see cref="CoreIntrinsics.LoweredSpanCaseFold"/>) — the runtime
    /// BMP invariant fold (dn2cpp_span_case_invariant), built inline at the
    /// call site.</summary>
    SpanCaseFold,
    /// <summary>The System.IO.Path / System.IO.File overloads a dn2cpp_path_* /
    /// dn2cpp_file_* helper models (<see cref="CoreIntrinsics.LoweredIoMember"/>)
    /// — <c>EmitIoIntrinsic</c>. The row is boolean; WHICH lowering to emit is
    /// re-asked from the predicate by the arm, whose second call reads the
    /// caller's memoized signature thunk, not a second decode.</summary>
    IoIntrinsic,
    /// <summary>The WIDE integer primitives' (Int32/UInt32/Int64/UInt64)
    /// TryFormat belt — <c>EmitIntrinsic</c> under the declaring type.</summary>
    WideTryFormat,
    /// <summary><c>System.Type.GetAttributeFlagsImpl</c> — reads native
    /// <c>ilAttrs</c> on runtime handles and dispatches through the resolved
    /// slot on managed <c>Type</c> subclasses.</summary>
    TypeAttributeFlags,
    /// <summary><c>EmitIntrinsic(declType, name, Sig())</c> — the many BCL
    /// members lowered inline to the intrinsic table under their own declaring
    /// type (SynchronizationContext slot statics, NativeMemory, Marshal, the
    /// non-generic MemoryMarshal.GetArrayDataReference, Buffer.BlockCopy,
    /// AppContext.BaseDirectory, Directory). Their emit is byte-identical, so
    /// one arm serves them all.</summary>
    IntrinsicUnderDeclType,
    /// <summary><c>EmitIntrinsic(declType, name, mr.DecodeMethodSignature(
    /// SigProvider, null))</c> — the Enum reflection statics decode their signature in the NULL
    /// generic context (not the caller's memoized thunk), exactly as the
    /// pre-descriptor call sites did.</summary>
    IntrinsicUnderDeclTypeNullCtx,
    /// <summary>The System.GC surface lowered inline to the dn2cpp_gc_* /
    /// dn2cpp_keep_alive helpers — the arm dispatches by member name+shape over
    /// the whole family (SuppressFinalize / ReRegisterForFinalize /
    /// WaitForPendingFinalizers / GetAllocatedBytesForCurrentThread /
    /// GetTotalAllocatedBytes / KeepAlive). Shared by the cut
    /// row (<see cref="CoreIntrinsics.MrGc"/>) and the emit-only KeepAlive row
    /// (<see cref="CoreIntrinsics.MrGcKeepAlive"/> — route-without-cut).</summary>
    GcFamily,
    /// <summary>Object.Finalize() — the base call a C# destructor's finally block
    /// emits; a pure no-op, pop the receiver and discard.</summary>
    ObjectFinalizeNoOp,
    /// <summary>Encoding.GetString — <c>TryEmitEncodingGetString</c>, which is
    /// TOTAL over the modeled decoder shapes (an unmodeled shape leaves through
    /// its own throw, never a fall-through), so the arm cannot decline.</summary>
    EncodingGetString,
    /// <summary>A generic method lowered inline —
    /// <c>MethodCompiler.TranslateGenericIntrinsic(parentTypeName, methodName,
    /// specHandle)</c>. Every MethodSpecification-arm row routes here; the arm
    /// discriminates on the same (parent type, method name) pair the row matched
    /// on, so one arm serves them all.
    ///
    /// <para>DOCUMENTARY: the MethodSpecification mouth is its own arm of
    /// <c>MethodCompiler.TranslateCall</c>'s token-shape switch, not one of the two
    /// descriptor funnels, so this arm has no case in either and routing a row
    /// through one hits its throwing default.</para></summary>
    GenericIntrinsic,
    /// <summary>A SIMD vector min/max whose only callers are accelerated paths left
    /// dead by the folded <c>IsHardwareAccelerated</c> —
    /// <c>MethodCompiler.EmitZeroVectorFold</c> yields a zero vector.
    ///
    /// <para>DOCUMENTARY: a direct call reaches it from <c>EmitManagedCall</c> after
    /// the MethodSpecification mouth resolves the token.</para></summary>
    ZeroVectorFold,
    /// <summary>An integer primitive's TryFormat reached through a constrained or
    /// boxed dispatch — <c>MethodCompiler.TryEmitValueConstrained</c>, which routes
    /// it back to the concrete integer type's <c>EmitIntrinsic</c> TryFormat case.
    /// TOTAL over <see cref="CoreIntrinsics.LoweredIntegerTryFormat"/>: the reach
    /// cut is by NAME over all eight widths, so an unmodeled overload SHAPE leaves
    /// through the arm's throw, never through the ordinary constrained call.
    ///
    /// <para>DOCUMENTARY: <c>TryEmitValueConstrained</c> runs ahead of the token-shape
    /// switch (it must consume the pending <c>constrained.</c> prefix), so this arm has
    /// no case in either descriptor funnel.</para></summary>
    ConstrainedTryFormat,
    /// <summary>A boxed sub-word integer's ToString slot. There is no transpiler-side route
    /// and there cannot be one: the value is formatted by the C++ runtime's
    /// <c>dn2cpp_object_tostring</c> straight from the type-info, which is why the
    /// handwritten <c>dn2cpp_*_type</c> carry a nullptr tostring slot.
    ///
    /// <para>DOCUMENTARY: the lowering is in the C++ runtime, not in the transpiler at
    /// all.</para></summary>
    BoxedToStringSlot,
    /// <summary>An enum's <c>ISpanFormattable.TryFormat</c> reached through a constrained
    /// or boxed dispatch. The BOXED mouth (an interface slot on a boxed enum —
    /// <c>EnumConverter.ConvertTo</c>) is a plain-name cut: the impl is
    /// <c>System.Enum.System.ISpanFormattable.TryFormat</c>, so cutting its reach edge
    /// leaves the enum's ISpanFormattable itable slot a trap stub (unreached impls degrade
    /// to <c>dn2cpp_itf_slot_missing[_named]</c> — CppEmitter.TypeMetadataEmitter), never a
    /// dangling symbol, exactly as the integer boxed cut does. The CONSTRAINED mouth
    /// (<c>{enum}</c> interpolation lowered through DefaultInterpolatedStringHandler —
    /// <c>constrained. &lt;enum&gt; callvirt ISpanFormattable::TryFormat</c>) IS routed:
    /// <c>MethodCompiler.TryEmitValueConstrained</c> boxes the enum and formats it via
    /// <c>dn2cpp_enum_format</c> + <c>dn2cpp_string_try_copy_to_span</c>. The reach body
    /// pulls in Enum.TryFormatPrimitiveDefault → GetEnumInfo → GetEnumValuesAndNames (an
    /// InternalCall with no IL), so it must not enter the tree on either mouth.
    ///
    /// <para>DOCUMENTARY: like <see cref="ConstrainedTryFormat"/>, the constrained route
    /// lives in <c>TryEmitValueConstrained</c> ahead of the token-shape switch, and the
    /// boxed mouth has no transpiler route at all (the itable trap stub is its degrade), so
    /// this arm has no case in either descriptor funnel.</para></summary>
    ConstrainedEnumTryFormat,

    // The three arms below belong to the SCAN rows. Each names a mouth deliberately NOT
    // routed through the registry, so the arm is documentary — it records where the
    // lowering lives, which keeps a scan-side cut from reading as a cut with nothing
    // behind it.

    /// <summary>Enum.HasFlag — lowered inline to a bit test at the TOP of
    /// <c>MethodCompiler.TranslateCall</c>, ahead of the constrained handling and
    /// carrying a <c>_constrained = null</c> side effect. That POSITION is
    /// semantics — the arm must run before anything else can consume the pending
    /// prefix — so the emit mouth stays written out there rather than becoming a
    /// registry reference; this arm names it.</summary>
    EnumHasFlagBitTest,
    /// <summary>An Object/ValueType-rooted Equals/GetHashCode — lowered to
    /// <c>dn2cpp_object_equals</c> / <c>dn2cpp_object_gethashcode</c>, which answer
    /// from the type-info slots. The scan row marks the dispatch used
    /// (<c>NoteObjectEqualityDispatch</c>): this pair's declaring type is intrinsic,
    /// so it owns no vtable slot to mark instead. The row's non-generic
    /// <c>System.Collections.IEqualityComparer</c> arm names a second mouth: the
    /// interface dispatch in <c>MethodCompiler.EmitManagedCall</c> answers a null
    /// receiver (the <c>EqualityComparer&lt;T&gt;.Default</c> sentinel escaped as an
    /// object — Tuple's structural trio) with these same helpers.</summary>
    ObjectEqualityHelper,

    // The arms below belong to the BodyReplace/Bounded rows. None is a case in the two
    // emit funnels, deliberately: each lowers at a site the funnels never reach — a whole
    // synthesized BODY, or a call-site arm sitting in EmitManagedCall well past the
    // token-shape switch. Routing one of these rows through a funnel hits its throwing
    // default, as intended.

    /// <summary>A synthesized System.Net.Http body —
    /// <c>MethodCompiler.CompileHttpShimBody</c>, emitted under the intercepted
    /// method's OWN symbol so a virtual slot (<c>CppEmitter.RenderVtable</c>) points
    /// at a real body. Which body (the DnHttp transport forward, the
    /// client-certificate refusal, or its constant-Manual getter twin) is decided by
    /// re-asking the same two pure predicates the row's own <c>Extra</c> is built
    /// from — never a separate list.</summary>
    HttpShimBody,
    PrimitiveBigMulBody,
    NativeIntegerEndianBody,
    NativeIntegerParseBody,
    InvariantCompareInfoInitializerBody,
    OrdinalStringComparerGetterBody,
    StringRawByteReferenceBody,
    UnsupportedAlignedDefaultBody,
    /// <summary>A synthesized System.Enum instance ToString/GetTypeCode body —
    /// <c>MethodCompiler.CompileEnumInstanceFormatBody</c>, emitted under the
    /// intercepted method's OWN symbol so EVERY mouth resolves to it: a direct
    /// <c>callvirt System.Enum::ToString()</c> on a System.Enum-typed receiver, a
    /// <c>System.IFormattable/IConvertible</c> itable slot on a boxed enum
    /// (<c>CppEmitter.RenderInterfaceTable</c>), and a boxed constrained dispatch.
    /// BodyReplace, not Cut, precisely because the itable slot points at the real body's
    /// symbol — a Cut would leave it a trap stub and the interface-cast form would fail. The
    /// real IL (ToStringInlined -> GetEnumInfo -> GetEnumValuesAndNames, an InternalCall,
    /// plus the RuntimeType-cache cascade) is never scanned. The body itself calls only
    /// runtime helpers
    /// (<c>dn2cpp_object_tostring</c> / <c>dn2cpp_enum_format</c> /
    /// <c>dn2cpp_type_get_type_code</c>), which dispatch on the boxed enum's runtime
    /// type, so one synthesized body serves every enum.</summary>
    EnumInstanceFormatBody,
    EnumStaticFormatBody,
    /// <summary>Inherited lifetime wrappers and their protected base implementations.</summary>
    LifetimeDisposeBody,
    /// <summary>Delegate.Clone's callable slot uses the same shallow-copy helper as a direct call.</summary>
    DelegateCloneBody,
    DelegateCallableBody,
    CoreClrTypeMaterializationBody,
    NullableReboxingBody,
    ActivatorNamedBody,
    ActivatorDefaultBody,
    RuntimeTypeDefaultCtorBody,
    RuntimeTypeGenericFactoryBody,
    ArrayNativeLengthBody,
    GCHandleCheckUninitializedBody,
    RuntimeTypeCreateInstanceOfTBody,
    RuntimeTypeActualEnumBody,
    RuntimeTypeHandleConstructNameBody,
    RuntimeTypeHandleDeclaringTypeBody,
    RuntimeTypeCacheGenericDefinitionBody,
    CustomAttributeDataMemberBody,
    RuntimeAssemblyCollectibilityBody,
    CoreClrActivationInfoBody,
    RuntimeTypeDefaultStructCtorBody,
    /// <summary>A user-supplied C++ body (<c>MethodCompiler.CompileInlineCppBody</c>) under
    /// the method's own symbol, alone in its translation unit.</summary>
    InlineCppBody,
    DelegateCloneBinding,
    ArrayCloneBinding,
    /// <summary>SafeHandle lifetime calls and bindings recognize the runtime SafeWaitHandle layout.
    /// Route-only in MethodCompiler.Call and ldvirtftn; ordinary bodies remain reachable.</summary>
    SafeWaitHandleBase,
    /// <summary>A bounded method's call site: drop the arguments and push the
    /// default result (null / zero / nothing-for-void) —
    /// <c>MethodCompiler.EmitManagedCall</c>. The ldftn mouth
    /// (<c>MethodCompiler</c>'s address-taken arm) mirrors it with a
    /// shape-preserving no-op stub, because a cut body has no symbol to
    /// address.</summary>
    BoundedNeutralize,
    /// <summary>The base Stream async funnels: bounded body, but the call site is
    /// REWRITTEN rather than neutralized —
    /// <c>MethodCompiler.TryEmitStreamSyncOverAsyncFunnel</c> dispatches
    /// synchronously through the <c>Read</c>/<c>Write</c> slot and hands back a
    /// completed Task. Its reach half is a second edge, not a cut: the slot the
    /// rewrite dispatches through has to be REACHED, and in a program that only ever
    /// awaits its stream nothing else names it.</summary>
    StreamSyncOverAsyncRewrite,
    /// <summary>The dynamic-code-generation surface: the call site emits
    /// <c>dn2cpp_throw_platform_not_supported</c> naming the member (the NativeAOT
    /// posture), and the ldftn mouth a stub that throws the same. Unlike
    /// <see cref="BoundedNeutralize"/> this must fail LOUDLY — reaching it at run
    /// time is a real unsupported-feature error, not runtime-dead plumbing.</summary>
    DynamicCodegenThrow,
    /// <summary>The absent socket / name-resolution platform layer: every call /
    /// ldftn / ldvirtftn / newobj site emits
    /// <c>dn2cpp_throw_platform_not_supported</c> naming the member
    /// (<c>Compilation.AbsentNetworkPalThrowMessage</c>). Loud for the same reason
    /// <see cref="DynamicCodegenThrow"/> is — a caller that wants a connected socket
    /// cannot proceed without one, so the zero <see cref="BoundedNeutralize"/> would
    /// push is a lie it would then dereference — and loud for one reason more: the
    /// alternative to cutting this surface is not a wrong answer but an UNDEFINED
    /// SYMBOL at C++ link time, because <c>libSystem.Native</c> is a runtime-provided
    /// P/Invoke module and nothing implements its socket half.
    ///
    /// <para>DOCUMENTARY, like the five arms above it: the lowering is a call-site arm
    /// in <c>MethodCompiler.EmitManagedCall</c> plus the three address/allocation
    /// mouths, none of which is one of the two descriptor funnels.</para></summary>
    AbsentNetworkPalThrow,
    /// <summary>A static member of a CoreLib platform-ISA facade
    /// (<c>ClassInfo.PlatformIsa</c> is stamped) — <c>MethodCompiler.EmitPlatformIsaCall</c>,
    /// total over the predicate: <c>IsSupported</c> pushes the runtime capability token
    /// (a lowered family) or constant 0; an instruction of a lowered family calls its
    /// <c>dn2cpp_isa_*</c> helper; an instruction of an unlowered family throws
    /// PlatformNotSupportedException, as real .NET does when <c>IsSupported</c> is false.
    /// Nothing leaves through <c>EmitManagedCall</c>: the real bodies are
    /// <c>[Intrinsic]</c> self-recursive stubs the JIT would have replaced.</summary>
    PlatformIsa,
}

/// <summary>One MethodDefinition-arm intercept: the single truth source both askers
/// consult about one intercepted member set. The reachability cut
/// (<c>Compilation.ResolveCallTarget</c>) and the emit route
/// (<c>MethodCompiler.TranslateCall</c>) each test <see cref="Matches"/> on the SAME
/// row, so the member set cannot drift between them — the "ask ONE pure predicate from
/// both askers" rule (AGENTS.md) as a struct instead of a discipline.
///
/// <para>A row is referenced by each asker AT ITS OWN CHAIN POSITION; there is no shared
/// walk order. The two chains order their tests differently and the order is load-bearing —
/// the reach chain's intrinsic-type test preempts rows the emit chain must still ask — so
/// hoisting both askers onto one ordered walk would change which line answers a token, and
/// with it the decode trace and the emitted bytes.</para>
///
/// <para>Gate discipline: <see cref="TypeGate"/>/<see cref="NameGate"/> are plain strings
/// compared BEFORE <see cref="Extra"/> is invoked, because the askers sit in the innermost
/// per-call-token loops — a row must cost string compares, not a delegate call, for the
/// overwhelming majority of tokens. <see cref="Extra"/> must be a static lambda, so the
/// delegate is allocated once at class init and a row is stateless; a per-call closure over
/// the <c>MethodInfo</c> ARGUMENT (a signature thunk) is fine, since it is confined to
/// tokens the gates already admitted. <see cref="Extra"/> may read <c>mi.Signature</c> only
/// behind those gates: a signature read is a decode, and a decode mints the closed generics
/// the signature names (AGENTS.md).</para>
///
/// <para>MemberReference-arm rows get a context type of their own — (declaring-type name,
/// member name, per-asker signature thunk): that arm has no MethodInfo, and its two askers
/// must keep their distinct memoized thunks (reach decodes under
/// <c>GenericContext.Empty</c>, emit under <c>_method.Context</c>).</para></summary>
internal readonly struct MethodDefIntercept
{
    /// <summary>What the reachability asker does with a matched token.</summary>
    public readonly InterceptCutKind CutKind;

    /// <summary>The emit arm that lowers a matched call.</summary>
    public readonly InterceptEmitArm EmitArm;

    /// <summary>Declaring-type full name, or null when the member set spans types
    /// (then <see cref="Extra"/> carries the whole test, e.g. a shared
    /// name-keyed predicate).</summary>
    public readonly string? TypeGate;

    /// <summary>Method name, or null when the set has several (then
    /// <see cref="Extra"/> tests the names).</summary>
    public readonly string? NameGate;

    /// <summary>The rest of the pure predicate — a static lambda, invoked only
    /// after both gates pass. Null when the gates ARE the whole test.</summary>
    public readonly Func<MethodInfo, bool>? Extra;

    public MethodDefIntercept(InterceptCutKind cutKind, InterceptEmitArm emitArm,
        string? typeGate = null, string? nameGate = null, Func<MethodInfo, bool>? extra = null)
    {
        CutKind = cutKind;
        EmitArm = emitArm;
        TypeGate = typeGate;
        NameGate = nameGate;
        Extra = extra;
    }

    /// <summary>The one question both askers ask. Pure: reads names and flags off
    /// the MethodInfo (and, behind the gates, its signature) — never Compilation
    /// state, which is what keeps it askable from the reachability scan.</summary>
    public bool Matches(MethodInfo mi)
    {
        if (TypeGate is not null && mi.DeclaringClass.FullName != TypeGate)
            return false;
        if (NameGate is not null && mi.Name != NameGate)
            return false;
        return Extra is null || Extra(mi);
    }
}

/// <summary>One MemberReference-arm intercept: the single truth source both askers
/// consult about one intercepted member set, exactly like
/// <see cref="MethodDefIntercept"/> — but the MemberReference arm has no
/// <c>MethodInfo</c>, so its context is (declaring-type full name, member name,
/// signature thunk). The thunk is each asker's own per-token memoized thunk, passed
/// through untouched: reach decodes under <c>GenericContext.Empty</c>, emit under
/// <c>_method.Context</c>, and the two must stay distinct — a signature read is a
/// decode, and a decode mints the closed generics the signature names (AGENTS.md),
/// so unifying the thunks would move decodes between the askers.
///
/// <para>Rows are referenced by each asker AT ITS OWN CHAIN POSITION, never via a
/// shared walk — the same contract as the MethodDefinition arm (see
/// <see cref="MethodDefIntercept"/> on why the chain orders must not be
/// unified).</para>
///
/// <para>Gate discipline as on the MethodDefinition rows:
/// <see cref="TypeGate"/>/<see cref="NameGate"/> are plain strings compared BEFORE
/// <see cref="Extra"/> is invoked, <see cref="Extra"/> must be a static lambda, and
/// it may call the signature thunk only behind a name test (its own or the
/// gates').</para></summary>
internal readonly struct MemberRefIntercept
{
    /// <summary>What the reachability asker does with a matched token.
    /// <see cref="InterceptCutKind.None"/> marks a route-without-cut row — the
    /// emitter lowers the call but the real body stays in the tree — which the
    /// resolver must NOT reference.</summary>
    public readonly InterceptCutKind CutKind;

    /// <summary>The emit arm that lowers a matched call.</summary>
    public readonly InterceptEmitArm EmitArm;

    /// <summary>Declaring-type full name, or null when the member set spans
    /// types (then <see cref="Extra"/> carries the type test).</summary>
    public readonly string? TypeGate;

    /// <summary>Member name, or null when the set has several (then
    /// <see cref="Extra"/> tests the names).</summary>
    public readonly string? NameGate;

    /// <summary>The rest of the pure predicate — a static lambda over
    /// (declaring-type name, member name, signature thunk), invoked only after
    /// both gates pass. Null when the gates ARE the whole test.</summary>
    public readonly Func<string?, string, Func<MethodSignature<TypeDesc>>, bool>? Extra;

    public MemberRefIntercept(InterceptCutKind cutKind, InterceptEmitArm emitArm,
        string? typeGate = null, string? nameGate = null,
        Func<string?, string, Func<MethodSignature<TypeDesc>>, bool>? extra = null)
    {
        CutKind = cutKind;
        EmitArm = emitArm;
        TypeGate = typeGate;
        NameGate = nameGate;
        Extra = extra;
    }

    /// <summary>The one question both askers ask. Pure — names and, behind the
    /// gates, the thunked signature; never Compilation state.</summary>
    public bool Matches(string? declType, string name, Func<MethodSignature<TypeDesc>> sig)
    {
        if (TypeGate is not null && declType != TypeGate)
            return false;
        if (NameGate is not null && name != NameGate)
            return false;
        return Extra is null || Extra(declType, name, sig);
    }
}

/// <summary>One intercept whose whole question is a (declaring-type name, member
/// name) pair — the third descriptor shape, serving the askers that never
/// hold a <c>MethodInfo</c> and never need a signature: the MethodSpecification arm,
/// the constrained/virtual arm, and the reachability scan. Same contract as
/// <see cref="MethodDefIntercept"/>/<see cref="MemberRefIntercept"/>: both askers
/// test the SAME row, so the intercepted member set cannot drift between the
/// reachability cut and the emit route.
///
/// <para><b>What the pair MEANS differs per table, and the difference is
/// load-bearing.</b> In <see cref="CoreIntrinsics.MethodSpecIntercepts"/> it is read off
/// the TOKEN — the MethodSpec's parent type name and method name, before any resolution. In
/// <see cref="CoreIntrinsics.ConstrainedVirtualIntercepts"/> it is read off the RESOLVED
/// IMPL, because those askers only have a question once the slot has been bound. In
/// <see cref="CoreIntrinsics.ScanIntercepts"/> it is read off the RAW TOKEN under both
/// handle kinds a scanned body can name these members with (MemberReference and
/// MethodDefinition), before resolution, because for two of its three rows the whole point
/// is that resolution never happens. A row therefore belongs to exactly one table; asking a
/// MethodSpec row about a resolved impl is a category error even when the strings line
/// up.</para>
///
/// <para>Gate discipline as on the other two shapes: <see cref="TypeGate"/> and
/// <see cref="NameGate"/> are plain strings compared BEFORE <see cref="Extra"/> is
/// invoked, and <see cref="Extra"/> must be a static lambda. There is no signature
/// thunk here at all — nothing on either arm may decode from a row, which is what
/// keeps these rows askable from the innermost reachability scan.</para></summary>
internal readonly struct NameKeyedIntercept
{
    /// <summary>What the reachability asker does with a matched pair.</summary>
    public readonly InterceptCutKind CutKind;

    /// <summary>The emit arm that lowers a matched call.</summary>
    public readonly InterceptEmitArm EmitArm;

    /// <summary>What the reachability SCAN does with a matched token, and how its
    /// loop continues afterwards. <see cref="InterceptScanEffect.None"/> on every
    /// row outside <see cref="CoreIntrinsics.ScanIntercepts"/> — the scan is a third
    /// asker, not a rename of the cut.</summary>
    public readonly InterceptScanEffect ScanEffect;

    /// <summary>Declaring-type full name, or null when the member set spans types
    /// (then <see cref="Extra"/> carries the type test).</summary>
    public readonly string? TypeGate;

    /// <summary>Member name, or null when the set has several (then
    /// <see cref="Extra"/> tests the names).</summary>
    public readonly string? NameGate;

    /// <summary>The rest of the pure predicate — a static lambda over
    /// (declaring-type name, member name), invoked only after both gates pass.
    /// Null when the gates ARE the whole test.</summary>
    public readonly Func<string?, string, bool>? Extra;

    public NameKeyedIntercept(InterceptCutKind cutKind, InterceptEmitArm emitArm,
        string? typeGate = null, string? nameGate = null,
        Func<string?, string, bool>? extra = null,
        InterceptScanEffect scanEffect = InterceptScanEffect.None)
    {
        CutKind = cutKind;
        EmitArm = emitArm;
        TypeGate = typeGate;
        NameGate = nameGate;
        Extra = extra;
        ScanEffect = scanEffect;
    }

    /// <summary>The one question both askers ask. Pure — two names and, behind the
    /// gates, whatever static table <see cref="Extra"/> consults; never Compilation
    /// state and never a decode.</summary>
    public bool Matches(string? declType, string name)
    {
        if (TypeGate is not null && declType != TypeGate)
            return false;
        if (NameGate is not null && name != NameGate)
            return false;
        return Extra is null || Extra(declType, name);
    }
}

/// <summary>The body a member gets where its own symbol must exist without a call token
/// (an address, a delegate, a reflected invoke) although its calls lower inline. A
/// <see cref="CallableIntercept"/> row names exactly one kind; an asker passes the kinds
/// it handles as a mask, and an unmatched member reads as <see cref="None"/>.</summary>
[Flags]
internal enum CallableBody
{
    None = 0,
    /// <summary>The row selects no body; it binds, marks a slot or names an owner, and the
    /// body is the one <c>Compilation.NoteCallableBody</c> resolves for any member.</summary>
    Ordinary = 1 << 0,
    /// <summary><c>Compilation.Reach</c> registers the call lowering as the body
    /// (<c>MethodCompiler.CompileCoreIntrinsicWrapper</c>) and never scans the IL.</summary>
    LoweringWrapper = 1 << 1,
    /// <summary>As <see cref="LoweringWrapper"/>; the body replays the generic intrinsic's
    /// token-free lowering from the instantiation's own type arguments.</summary>
    TokenFreeGenericWrapper = 1 << 2,
    /// <summary>Reach scans the member's own IL although its type is intrinsic, and the body
    /// emitter compiles that IL without offering the type's lowering.</summary>
    RealBody = 1 << 3,
    /// <summary>As <see cref="RealBody"/>, except that the body emitter offers the type's
    /// lowering first and compiles the IL when the lowering declines.</summary>
    ForwardedRealBody = 1 << 4,
    /// <summary>As <see cref="ForwardedRealBody"/>, but reach scans the IL only for the body
    /// an address or a reflected invoke needs.</summary>
    AddressedRealBody = 1 << 5,
    /// <summary>An address or a reflected invoke gets a forwarder over the P/Invoke lowering
    /// a call site gets.</summary>
    ImportForwarder = 1 << 6,
    /// <summary>The member's cut row replays as its body wherever reflection or retention
    /// reaches it without a call token.</summary>
    CutReplay = 1 << 7,
    /// <summary>No callable exists; taking the address fails with the row's
    /// <see cref="CallableIntercept.Refusal"/>.</summary>
    Refused = 1 << 8,
    /// <summary>The member's own IL forwards a vector conversion; reach transpiles it ahead
    /// of every other body test.</summary>
    VectorForwarder = 1 << 9,
    /// <summary>The member's own IL behind the type guards
    /// <c>Compilation.ResolveGuardedVectorAsGuards</c> reaches.</summary>
    VectorAsGuard = 1 << 10,
    /// <summary>The member's own IL behind
    /// <c>Compilation.ResolveVectorMagnitudeManagedGuard</c>.</summary>
    VectorMagnitudeGuard = 1 << 11,
    /// <summary>The member's own IL behind
    /// <c>Compilation.ResolveGenericVectorEstimateGuard</c>.</summary>
    VectorEstimateGuard = 1 << 12,
}

/// <summary>How a virtual method group (<c>ldvirtftn</c>) binds a member whose receiver has no
/// ordinary vtable slot for it. Each value is one arm of the ldvirtftn chain in
/// <c>MethodCompiler</c>, which keeps its position among the chain's other arms.</summary>
internal enum CallableBinding
{
    /// <summary>The receiver's vtable or interface slot.</summary>
    Slot,
    /// <summary>RuntimeType is sealed and its native header has no CoreCLR virtual slots, so
    /// the group binds the member's own callable.</summary>
    SealedRuntimeType,
    /// <summary>As <see cref="SealedRuntimeType"/>; the raw getter returns an assembly or
    /// module identity that only a delegate erases.</summary>
    SealedRuntimeTypeIdentity,
    /// <summary>Type's nullable queries select the runtime helper per receiver.</summary>
    NullableTypeQuery,
    /// <summary>CustomAttributeData.Constructor binds the runtime attribute-data address.</summary>
    AttributeDataConstructor,
    /// <summary>MemberInfo's metadata-definition comparison binds the runtime comparison.</summary>
    MemberMetadataDefinition,
    /// <summary>The final typed Equals of a vector value box, which has no ordinary vtable,
    /// binds the exact body behind the boxed-receiver adapter.</summary>
    VectorValueEquals,
    /// <summary>Array.GetEnumerator binds the non-generic IEnumerable slot each array thunks.</summary>
    ArrayEnumerator,
    /// <summary>TaskScheduler.TryDequeue binds the scheduler's own dequeue address.</summary>
    TaskSchedulerDequeue,
    /// <summary>A reflection member with a managed body: a receiver without a vtable binds
    /// the RuntimeType fallback.</summary>
    ReflectionManagedFallback,
    /// <summary>IEqualityComparer&lt;T&gt;'s Equals and GetHashCode: the default comparer's
    /// interface relation carries no slots, as each callvirt lowers through the comparer
    /// dispatch, so a receiver without a map binds the EqualityComparer&lt;T&gt; member.</summary>
    DefaultEqualityComparer,
}

/// <summary>What <c>Compilation.Reach</c> records beside a lowering wrapper it registers.</summary>
internal enum CallableEffect
{
    None,
    /// <summary>The invariant CompareInfo factory the getter's lowering names.</summary>
    InvariantCompareInfoFactory,
    /// <summary>The exception holder Task.AddException's lowering fills.</summary>
    TaskExceptionHolder,
    /// <summary>The full-scalar case conversion called by a TextInfo string wrapper.</summary>
    TextInfoCasing,
}

/// <summary>Which member tables list a retained member of an owner whose metadata holds only
/// modeled rows: an opaque owner, or an intrinsic type-info a program references.</summary>
internal enum OpaqueRow
{
    None,
    /// <summary>An opaque owner's member table lists the member.</summary>
    Listed,
    /// <summary>As <see cref="Listed"/>; where the owner's referenced intrinsic type-info has
    /// a helper table, that table lists the member too.</summary>
    IntrinsicHelper,
}

/// <summary>How the runtime's named-lookup hook lists a member of a runtime-owned reflection
/// or scheduler type-info, which carries no emitted member table.</summary>
internal enum NamedRuntimeRow
{
    None,
    /// <summary>Listed once a lookup keeps the member's row.</summary>
    Kept,
    /// <summary>Listed whenever the member is retained.</summary>
    Retained,
    /// <summary>As <see cref="Retained"/>; the getter's property row is listed with the
    /// runtime type-info in place of a named row.</summary>
    Property,
}

/// <summary>The runtime reflection class whose override in a member's slot stands for the
/// member. Interned reflection receivers have no allocation site, so no allocated type
/// reaches the override through the slot.</summary>
internal sealed class RuntimeSlotOverride
{
    public readonly string Namespace;
    public readonly string Name;

    /// <summary>Which member of the class in the slot is the override.</summary>
    public readonly Func<MethodInfo, bool> Target;

    /// <summary>Whether dispatching the slot reaches the override; otherwise only a virtual
    /// delegate's reported method does.</summary>
    public readonly bool ReachedByDispatch;

    public RuntimeSlotOverride(string @namespace, string name, Func<MethodInfo, bool> target,
        bool reachedByDispatch = true)
    {
        Namespace = @namespace;
        Name = name;
        Target = target;
        ReachedByDispatch = reachedByDispatch;
    }
}

/// <summary>How a reflected invoke reaches a member's runtime override, whose native receiver
/// has no generated vtable: a receiver of <see cref="RuntimeType"/> enters the helper, any
/// other receiver dispatches the slot.</summary>
internal sealed class ReflectedSlot
{
    /// <summary>The address of the runtime type-info whose instances take the helper.</summary>
    public readonly string RuntimeType;

    /// <summary>The runtime symbol the invoke enters, or null for the managed override's body;
    /// a slot without an override's body keeps its ordinary invoker.</summary>
    public readonly Func<MethodInfo, string>? Helper;

    public ReflectedSlot(string runtimeType, Func<MethodInfo, string>? helper = null)
    {
        RuntimeType = runtimeType;
        Helper = helper;
    }
}

/// <summary>One callable intercept: how an address, a delegate binding or a reflected invoke
/// treats a member whose calls lower inline, or which runtime override stands for its slot. The row is the single place that names the
/// member for those paths; each asker reads the facet it needs from
/// <see cref="CoreIntrinsics.CallableIntercepts"/>.
///
/// <para>Gate discipline as on <see cref="MethodDefIntercept"/>: <see cref="TypeGate"/> and
/// <see cref="NameGate"/> are compared before <see cref="Extra"/>, a static predicate that
/// reads names, flags, signatures and metadata but never Compilation state.</para></summary>
internal readonly struct CallableIntercept
{
    /// <summary>The body kind, exactly one flag.</summary>
    public readonly CallableBody Body;

    /// <summary>How ldvirtftn binds the member.</summary>
    public readonly CallableBinding Binding;

    /// <summary>Set when a reflected invoke marks the member's virtual slot, as it does for
    /// every member of a type that carries reflected slots, and enters the runtime override
    /// as the slot names.</summary>
    public readonly ReflectedSlot? ReflectedSlot;

    /// <summary>Which opaque member tables list the member once it is retained.</summary>
    public readonly OpaqueRow Opaque;

    public readonly RuntimeSlotOverride? RuntimeOverride;

    /// <summary>What reach records beside a <see cref="CallableBody.LoweringWrapper"/>.</summary>
    public readonly CallableEffect Effect;

    /// <summary>Whether a retention sweep keeps only the member's signature, since no call
    /// needs its body and the body has no lowering. A call still reaches the body.</summary>
    public readonly bool SignatureOnly;

    /// <summary>Whether the runtime's member catalog answers a lookup of the member with a
    /// row that dispatches on any receiver, so neither an emitted row nor a binding of the
    /// member's own body stands in for it.</summary>
    public readonly bool RuntimeCatalog;

    /// <summary>How the runtime's named-lookup hook lists the member; such a row names its
    /// owner in <see cref="TypeGate"/>.</summary>
    public readonly NamedRuntimeRow NamedRow;

    /// <summary>The intrinsic-mapped type whose dispatch the member's callable replays, for a
    /// member declared outside the intrinsic type table.</summary>
    public readonly string? IntrinsicOwner;

    /// <summary>What a <see cref="CallableBody.Refused"/> address would require.</summary>
    public readonly string? Refusal;

    /// <summary>The tag a <see cref="CallableBody.TokenFreeGenericWrapper"/> body carries.</summary>
    public readonly string? WrapperTag;

    /// <summary>Declaring-type full name, or null when <see cref="Extra"/> tests the type.</summary>
    public readonly string? TypeGate;

    /// <summary>Method name, or null when <see cref="Extra"/> tests the names.</summary>
    public readonly string? NameGate;

    /// <summary>The rest of the pure predicate, invoked only after both gates pass.</summary>
    public readonly Func<MethodInfo, bool>? Extra;

    public CallableIntercept(CallableBody body, CallableBinding binding = CallableBinding.Slot,
        ReflectedSlot? reflectedSlot = null, OpaqueRow opaque = OpaqueRow.None,
        RuntimeSlotOverride? runtimeOverride = null, CallableEffect effect = CallableEffect.None,
        bool signatureOnly = false, bool runtimeCatalog = false,
        NamedRuntimeRow namedRow = NamedRuntimeRow.None, string? intrinsicOwner = null,
        string? refusal = null, string? wrapperTag = null, string? typeGate = null,
        string? nameGate = null, Func<MethodInfo, bool>? extra = null)
    {
        Body = body;
        Binding = binding;
        ReflectedSlot = reflectedSlot;
        Opaque = opaque;
        RuntimeOverride = runtimeOverride;
        Effect = effect;
        SignatureOnly = signatureOnly;
        RuntimeCatalog = runtimeCatalog;
        NamedRow = namedRow;
        IntrinsicOwner = intrinsicOwner;
        Refusal = refusal;
        WrapperTag = wrapperTag;
        TypeGate = typeGate;
        NameGate = nameGate;
        Extra = extra;
    }

    public bool Matches(MethodInfo mi)
    {
        if (TypeGate is not null && mi.DeclaringClass.FullName != TypeGate)
            return false;
        if (NameGate is not null && mi.Name != NameGate)
            return false;
        return Extra is null || Extra(mi);
    }
}

internal static partial class CoreIntrinsics
{
    // The native handle path and generated subclass vtables share these getters.
    public static readonly MethodDefIntercept MdMemberInfoProperty = new(
        InterceptCutKind.Cut, InterceptEmitArm.IntrinsicUnderDeclType,
        extra: static method => IsMemberInfoProperty(method));

    public static readonly MethodDefIntercept MdTypeAttributeFlags = new(
        InterceptCutKind.Cut, InterceptEmitArm.TypeAttributeFlags,
        extra: static method => IsTypeAttributeFlags(method));

    /// <summary>The intra-CoreLib runtime primitives
    /// (<see cref="LoweredRuntimePrimitive"/>) — cut by NAME over whole overload
    /// families; the arm is total over the predicate, so an unmodeled shape
    /// throws instead of naming a body the cut deleted. Parameterless GC.Collect
    /// additionally shares the exact MemberRef fast-path shape so address-taking
    /// replays that cut without suppressing the validating overload bodies.</summary>
    public static readonly MethodDefIntercept MdRuntimePrimitive = new(
        InterceptCutKind.Cut, InterceptEmitArm.RuntimePrimitive,
        extra: static mi => LoweredRuntimePrimitive(mi.DeclaringClass.FullName, mi.Name)
            || IsInvariantCompareInfoGetter(mi)
            || IsDateTimeFormatInfoBoundary(mi)
            || IsTaskLifecycleNative(mi)
            || IsThreadingPrivate(mi)
            || IsDateTimeLeapSecondSupport(mi)
            || IsCultureInfoBaseConstructor(mi)
            || IsCoreClrGcMemoryQuery(mi)
            || IsCoreClrFinalizerWorker(mi)
            || IsCoreClrGcSettingsLeaf(mi)
            || IsCoreClrIntroducedMethodEnumeration(mi)
            || IsCoreClrMethodDescQuery(mi)
            || IsCoreClrJitCounter(mi)
            || IsRuntimeConstructorInvokerMember(mi)
            || IsCoreClrFieldDescOperation(mi)
            || IsCoreClrCanonicalTypeComparison(mi)
            || IsRuntimeTypeHandleAccessor(mi)
            || IsRuntimeTypeHandleIsSZArray(mi)
            || IsRuntimeTypeHandleFunctionPointerPredicate(mi)
            || IsRuntimeTypeHandleIsGenericVariable(mi)
            || IsRuntimeTypeHandleGetToken(mi)
            || IsRuntimeTypeHandleGetAttributes(mi)
            || IsRuntimeTypeHandleHasElementType(mi)
            || IsRuntimeTypeHandleIsArray(mi)
            || IsRuntimeTypeHandleIsByRef(mi)
            || IsRuntimeTypeHandleIsPrimitive(mi)
            || IsRuntimeTypeHandleIsPointer(mi)
            || IsRuntimeTypeHandleGetElementType(mi)
            || IsRuntimeTypeHandleIsTypeDefinition(mi)
            || IsRuntimeTypeHandleGetAssembly(mi)
            || IsRuntimeTypeHandleGetModule(mi)
            || IsRuntimeTypeHandleInstantiation(mi)
            || IsRuntimeTypeHandleInterfaces(mi)
            || IsActivatorFrom(mi)
            || IsDefaultPrincipalAccessor(mi)
            || IsResourceFormatterAccessor(mi)
            || IsAppDomainExecuteAssembly(mi)
            || IsInt128Checked(mi)
            || IsUInt128Checked(mi)
            || IsDecimalDivMod(mi)
            || IsVectorExplicit(mi)
            || IsConcreteVectorElement(mi)
            || IsVectorFloatingPointTernary(mi)
            || IsVectorLog(mi)
            || IsVectorMagnitude(mi)
            || IsVectorValueMethod(mi)
            || IsAppContextOnProcessExit(mi)
            || IsRuntimeTypeHandleFunctionPointerArguments(mi)
            || IsRuntimeTypeHandleFields(mi)
            || IsRuntimeTypeHandleGenericVariableIndex(mi)
            || IsRuntimeTypeHandleContainsGenericVariables(mi)
            || IsRuntimeTypeHandleContainsGenericVariablesStatic(mi)
            || IsRuntimeTypeHandleUtf8Name(mi)
            || IsRuntimeTypeHandleConstraints(mi)
            || IsRuntimeTypeHandleMakeCompound(mi)
            || IsRuntimeTypeHandleMakeArray(mi)
            || IsRuntimeTypeGenericParameterPosition(mi)
            || IsRuntimeTypeHandleInstantiate(mi)
            || (IsRuntimeTypeArrayRank(mi) || IsRuntimeTypeEnumName(mi) || IsRuntimeTypeEnumDefined(mi) || IsRuntimeTypeAssignableFrom(mi) || IsRuntimeTypeTypeCode(mi))
            || PrimitiveGetTypeCodeReceiver(mi) is not null
            || IsRuntimeTypeMakeGenericType(mi)
            || IsRuntimeTypeHandleConstructor(mi)
            || IsRuntimeTypeCacheHandleBridge(mi)
            || IsRuntimeTypeInterfaceCheck(mi)
            || IsCoreClrVirtualSlotCount(mi)
            || IsCoreClrMethodSlotLookup(mi)
            || IsMethodGenericParameterCount(mi)
            || IsRuntimeNullableTypeQuery(mi)
            || IsMemberMetadataDefinitionOverride(mi)
            || IsCoreClrConstraintCheck(mi)
            || IsRuntimeTypeDeclaringMethod(mi)
            || IsCoreClrDeclaringMethodBridge(mi)
            || IsCoreClrSignatureBlobParser(mi)
            || IsCoreClrTypeMaterialization(mi) && mi.Rva == 0);

    // Nullable.GetUnderlyingType first asks the virtual IsGenericTypeDefinition property.
    internal static bool IsNullableTypeQueryName(string name) => name is "GetNullableUnderlyingType" or "get_IsGenericTypeDefinition";

    internal static bool IsNullableTypeQueryBase(MethodInfo method) =>
        method.DeclaringClass.FullName == "System.Type" && IsNullableTypeQuery(method);

    internal static bool IsRuntimeNullableTypeQuery(MethodInfo method) =>
        method.DeclaringClass.FullName == "System.RuntimeType" && IsNullableTypeQuery(method);

    internal static string NullableTypeQueryHelper(MethodInfo method) => method.Name == "GetNullableUnderlyingType"
        ? "dn2cpp_runtime_type_nullable_underlying" : "dn2cpp_runtime_type_is_generic_definition";

    internal static bool IsNullableTypeQuery(MethodInfo method)
    {
        if (!IsNullableTypeQueryName(method.Name)
            || method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName is not ("System.Type" or "System.RuntimeType")
            || method.Rva == 0 || method.PInvoke is not null)
            return false;
        var attributes = System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual
            | System.Reflection.MethodAttributes.HideBySig;
        if (method.DeclaringClass.FullName == "System.Type") attributes |= System.Reflection.MethodAttributes.NewSlot;
        if (method.Name == "get_IsGenericTypeDefinition") attributes |= System.Reflection.MethodAttributes.SpecialName;
        if (method.Attributes != attributes || method.ImplAttributes != System.Reflection.MethodImplAttributes.IL)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && (method.Name == "get_IsGenericTypeDefinition"
                ? signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
                : signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.Type" } result }
                    && result.Module == method.Module);
    }

    // A facade-only program can still query native typeof handles without loading Type's vtable.
    internal static bool IsExternalNullableTypeQuery(Module module, MemberReference member)
    {
        var reader = module.Reader;
        if (!reader.StringComparer.Equals(member.Name, "GetNullableUnderlyingType")
            || member.Parent.Kind != HandleKind.TypeReference
            || !Compilation.IsRuntimeSystemTypeReference(module, (TypeReferenceHandle)member.Parent, "Type"))
            return false;
        var signature = reader.GetBlobReader(member.Signature);
        return signature.RemainingBytes >= 4 && signature.ReadByte() == 0x20 && signature.ReadCompressedInteger() == 0
            && signature.ReadByte() == 0x12 && signature.ReadTypeHandle() == member.Parent && signature.RemainingBytes == 0;
    }

    internal static bool IsMemberMetadataDefinition(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.Name != "HasSameMetadataDefinitionAs"
            || !CoreIntrinsicTypeMaps.IsMemberMetadataDefinitionOwner(method.DeclaringClass.FullName))
            return false;
        var signature = method.Signature;
        return CoreIntrinsicTypeMaps.IsMemberMetadataDefinitionMethod(method.Module.AssemblyName,
            method.DeclaringClass.FullName, method.Name,
            method.IsVirtual && !method.IsAbstract
                && (method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask) == System.Reflection.MethodAttributes.Public,
            (method.Attributes & System.Reflection.MethodAttributes.Final) != 0,
            !method.IsStatic && signature.Header.RawValue == 0x20, signature.GenericParameterCount,
            method.Rva != 0 && (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) == 0,
            method.PInvoke is not null || (method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0,
            signature.ParameterTypes.Length, signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean },
            signature.ParameterTypes.Length == 1 && signature.ParameterTypes[0] is
                { Kind: TypeKind.Class, Class: { FullName: "System.Reflection.MemberInfo", Module.AssemblyName: "System.Private.CoreLib" } }
                ? "System.Reflection.MemberInfo" : null);
    }

    internal static bool IsCustomAttributeDataConstructorBase(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.Reflection.CustomAttributeData"
            || method.Name != "get_Constructor" || method.Rva == 0 || method.PInvoke is not null
            || method.Attributes != (System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.HideBySig
                | System.Reflection.MethodAttributes.SpecialName | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.NewSlot)
            || method.ImplAttributes != System.Reflection.MethodImplAttributes.IL
            || !IsCustomAttributeDataConstructorSignature(method.Module.Reader.GetBlobReader(
                method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.Reflection.ConstructorInfo" } result }
            && result.Module == method.Module;
    }

    internal static bool IsCustomAttributeDataConstructorSignature(BlobReader blob) =>
        blob.RemainingBytes >= 4 && blob.ReadByte() == 0x20 && blob.ReadByte() == 0
        && blob.ReadByte() == 0x12 && blob.TryReadCompressedInteger(out int token)
        && (token >> 2) != 0 && (token & 3) != 3 && blob.RemainingBytes == 0;

    internal static bool IsMemberMetadataDefinitionBase(MethodInfo method) =>
        method.DeclaringClass.FullName == "System.Reflection.MemberInfo" && IsMemberMetadataDefinition(method);

    // The IEqualityComparer<T> members a callvirt lowers through the comparer dispatch.
    internal static bool IsGenericEqualityComparerMember(MethodInfo method) =>
        !method.IsStatic && method.Name is ("Equals" or "GetHashCode") && method.DeclaringClass.IsInterface
        && IsCoreLibCollectionOfOne(method.DeclaringClass, "IEqualityComparer`1");

    internal static bool IsComparerDefaultGetter(MethodInfo method) =>
        method.IsStatic && method.Name == "get_Default" && !method.DeclaringClass.IsInterface
        && IsCoreLibCollectionOfOne(method.DeclaringClass, "Comparer`1");

    private static bool IsCoreLibCollectionOfOne(ClassInfo owner, string name)
    {
        if (owner.GenericArity != 1 || owner.Handle.IsNil || owner.Module.AssemblyName != "System.Private.CoreLib")
            return false;
        var reader = owner.Module.Reader;
        var definition = reader.GetTypeDefinition(owner.Handle);
        return reader.StringComparer.Equals(definition.Namespace, "System.Collections.Generic")
            && reader.StringComparer.Equals(definition.Name, name);
    }

    internal static bool IsMemberMetadataDefinitionOverride(MethodInfo method) =>
        method.DeclaringClass.FullName != "System.Reflection.MemberInfo" && IsMemberMetadataDefinition(method);

    // The public lookup validates null; this factory only reads the name and returns an exception.
    internal static bool IsMemberNotFoundExceptionFactory(MethodInfo method)
    {
        if (method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.FullName != "System.Type"
            || method.Name != "CreateGetMemberWithSameMetadataDefinitionAsNotFoundException")
            return false;
        var signature = method.Signature;
        static string? Shape(TypeDesc type) => type is
            { Kind: TypeKind.Class, Class: { Module.AssemblyName: "System.Private.CoreLib" } cls }
                ? cls.FullName : null;
        return CoreIntrinsicTypeMaps.IsMemberNotFoundExceptionFactoryMethod(
            method.DeclaringClass.Module.AssemblyName, method.DeclaringClass.FullName, method.Name,
            (method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask) == System.Reflection.MethodAttributes.FamANDAssem,
            method.IsStatic && !method.IsVirtual && !method.IsAbstract && signature.Header.RawValue == 0,
            signature.GenericParameterCount,
            method.Rva != 0 && (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) == 0,
            method.PInvoke is not null || (method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0,
            signature.ParameterTypes.Length, Shape(signature.ReturnType),
            signature.ParameterTypes.Length == 1 ? Shape(signature.ParameterTypes[0]) : null);
    }

    // These enum-code helpers preserve the input IL's masks and RVA widening table.
    internal static bool IsPrimitiveElementHelper(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.Runtime.CompilerServices.RuntimeHelpers"
            || method.Name is not ("IsPrimitiveType" or "CanPrimitiveWiden"))
            return false;
        int arity = method.Name == "IsPrimitiveType" ? 1 : 2;
        var signature = method.Signature;
        var blob = method.Module.Reader.GetBlobReader(method.Module.Reader.GetMethodDefinition(method.Handle).Signature);
        bool unmodified = blob.ReadByte() == 0 && blob.ReadCompressedInteger() == arity
            && blob.ReadByte() == (byte)SignatureTypeCode.Boolean;
        EntityHandle elementHandle = default;
        for (int i = 0; unmodified && i < arity; i++)
        {
            unmodified = blob.ReadByte() == 0x11;
            if (!unmodified) break;
            var handle = blob.ReadTypeHandle();
            unmodified = handle.Kind == HandleKind.TypeDefinition && (i == 0 || handle == elementHandle);
            elementHandle = handle;
        }
        unmodified &= blob.RemainingBytes == 0;
        bool byteElements = signature.ParameterTypes.Length == arity;
        foreach (var parameter in signature.ParameterTypes)
            byteElements &= parameter is { Kind: TypeKind.Class, Class: { FullName: "System.Reflection.CorElementType",
                IsEnum: true, EnumUnderlying: PrimitiveTypeCode.Byte } element }
                && element.Module == method.Module && element.Handle == elementHandle;
        return CoreIntrinsicTypeMaps.IsPrimitiveElementHelperMethod(method.Module.AssemblyName,
            method.DeclaringClass.FullName, method.Name,
            (method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask) == System.Reflection.MethodAttributes.Assembly,
            method.IsStatic && !method.IsVirtual && !method.IsAbstract && signature.Header.RawValue == 0,
            signature.GenericParameterCount,
            method.Rva != 0 && (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) == 0,
            method.PInvoke is not null || (method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0,
            signature.ParameterTypes.Length,
            unmodified && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean },
            byteElements);
    }

    // Factories retain their getter/formatting order and return an exception, not a throw sink.
    internal static bool IsAmbiguousMatchExceptionFactory(MethodInfo method)
    {
        if (method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.FullName != "System.ThrowHelper"
            || method.Name != "GetAmbiguousMatchException")
            return false;
        var signature = method.Signature;
        static string? Shape(TypeDesc type) => type is
            { Kind: TypeKind.Class, Class: { Module.AssemblyName: "System.Private.CoreLib" } cls }
                ? cls.FullName : null;
        return CoreIntrinsicTypeMaps.IsAmbiguousMatchExceptionFactoryMethod(
            method.DeclaringClass.Module.AssemblyName, method.DeclaringClass.FullName, method.Name,
            (method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask) == System.Reflection.MethodAttributes.Assembly,
            method.IsStatic && !method.IsVirtual && !method.IsAbstract && signature.Header.RawValue == 0,
            signature.GenericParameterCount,
            method.Rva != 0 && (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) == 0,
            method.PInvoke is not null || (method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0,
            signature.ParameterTypes.Length, Shape(signature.ReturnType),
            signature.ParameterTypes.Length == 1 ? Shape(signature.ParameterTypes[0]) : null);
    }

    // Keep the real value-type factory and its constructor's existing VM boundary.
    internal static bool IsRuntimeTypeIntroducedMethodsFactory(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "GetIntroducedMethods")
            return false;
        if (!IsRuntimeTypeIntroducedMethodsFactorySignature(method.Module.Reader.GetBlobReader(
            method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        var signature = method.Signature;
        bool result = signature.ReturnType is { Kind: TypeKind.Class, Class: {
                FullName: "IntroducedMethodEnumerator", IsValueType: true, GenericArity: 0 } value }
            && value.Module == method.Module
            && method.Module.Reader.GetTypeDefinition(value.Handle).GetDeclaringType() == method.DeclaringClass.Handle;
        bool parameter = signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: {
                FullName: "System.RuntimeType", IsValueType: false } type }]
            && type.Module == method.Module;
        return CoreIntrinsicTypeMaps.IsRuntimeTypeIntroducedMethodsFactoryMethod(
            method.Module.AssemblyName, method.DeclaringClass.FullName, method.Name,
            method.Attributes == (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig),
            signature.Header.RawValue == 0, signature.GenericParameterCount,
            method.Rva != 0 && method.ImplAttributes == System.Reflection.MethodImplAttributes.IL,
            method.PInvoke is not null, signature.ParameterTypes.Length, result, parameter);
    }

    internal static bool IsRuntimeTypeIntroducedMethodsFactorySignature(BlobReader blob) =>
        blob.RemainingBytes >= 6 && blob.ReadByte() == 0 && blob.ReadByte() == 1
        && blob.ReadByte() == 0x11 && blob.TryReadCompressedInteger(out int result)
        && result > 0 && (result >> 2) != 0 && (result & 3) != 3
        && blob.RemainingBytes >= 2 && blob.ReadByte() == 0x12
        && blob.TryReadCompressedInteger(out int parameter) && parameter > 0
        && (parameter >> 2) != 0 && (parameter & 3) != 3 && blob.RemainingBytes == 0;

    // These managed copies consume the supported Value/TypeHandle APIs, not VM fields.
    internal static bool IsRuntimeTypeHandleCopy(MethodInfo method)
    {
        if (method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle"
            || method.Name != "CopyRuntimeTypeHandles")
            return false;
        var signature = method.Signature;
        return CoreIntrinsicTypeMaps.IsRuntimeTypeHandleCopyMethod(
            method.DeclaringClass.Module.AssemblyName, method.DeclaringClass.FullName, method.Name,
            (method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask) == System.Reflection.MethodAttributes.Assembly,
            method.IsStatic && signature.Header.RawValue == 0, signature.GenericParameterCount,
            method.Rva != 0 && (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) == 0,
            method.PInvoke is not null || (method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0,
            signature.ParameterTypes.Length, RuntimeTypeHandleCopyType(signature.ReturnType),
            signature.ParameterTypes.Length > 0 ? RuntimeTypeHandleCopyType(signature.ParameterTypes[0]) : null,
            signature.ParameterTypes.Length > 1 ? RuntimeTypeHandleCopyType(signature.ParameterTypes[1]) : null);
    }

    private static string? RuntimeTypeHandleCopyType(TypeDesc type)
    {
        if (type is { Kind: TypeKind.ByRef, Element: { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 } })
            return "System.Int32&";
        if (type is { Kind: TypeKind.SZArray, Element: { } element })
        {
            if (element is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.IntPtr }) return "System.IntPtr[]";
            if (IsCoreLibMethodDescType(element, "System.Type")) return "System.Type[]";
            if (IsCoreLibMethodDescType(element, "System.RuntimeTypeHandle")) return "System.RuntimeTypeHandle[]";
        }
        if (type is { Kind: TypeKind.Class, Class: { Module.AssemblyName: "System.Private.CoreLib" } span }
            && !span.Handle.IsNil && span.Context.TypeArgs is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.IntPtr }])
        {
            var reader = span.Module.Reader;
            var definition = reader.GetTypeDefinition(span.Handle);
            if (definition.GetDeclaringType().IsNil && reader.StringComparer.Equals(definition.Namespace, "System"))
            {
                if (reader.StringComparer.Equals(definition.Name, "Span`1")) return "System.Span<System.IntPtr>";
                if (reader.StringComparer.Equals(definition.Name, "ReadOnlySpan`1")) return "System.ReadOnlySpan<System.IntPtr>";
            }
        }
        return null;
    }

    internal static bool IsRuntimeTypeHandleConstructName(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "ConstructName"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null || method.ImplAttributes != System.Reflection.MethodImplAttributes.IL)
            return false;
        if (!IsRuntimeTypeHandleConstructNameSignature(method.Module.Reader.GetBlobReader(
            method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.String }
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.TypeNameFormatFlags",
                IsEnum: true, EnumUnderlying: PrimitiveTypeCode.Int32 } flags }]
            && flags.Module == method.Module;
    }

    internal static bool IsRuntimeTypeHandleConstructNameSignature(BlobReader blob) =>
        blob.RemainingBytes >= 5 && blob.ReadByte() == 0x20 && blob.ReadByte() == 1
        && blob.ReadByte() == (byte)SignatureTypeCode.String && blob.ReadByte() == 0x11
        && blob.TryReadCompressedInteger(out int typeToken) && typeToken > 0 && (typeToken >> 2) != 0
        && (typeToken & 3) != 3 && blob.RemainingBytes == 0;

    public static readonly MethodDefIntercept BrRuntimeTypeHandleConstructName = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.RuntimeTypeHandleConstructNameBody,
        typeGate: "System.RuntimeTypeHandle", nameGate: "ConstructName", extra: static m => IsRuntimeTypeHandleConstructName(m));

    internal static bool IsCustomAttributeDataMember(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.Reflection.CustomAttributeData" || method.Name != "GetCustomAttributes"
            || method.Attributes != (System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null || method.ImplAttributes != System.Reflection.MethodImplAttributes.IL)
            return false;
        if (!IsCustomAttributeDataMemberSignature(method.Module.Reader.GetBlobReader(
            method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        var signature = method.Signature;
        if (signature.Header.RawValue != 0 || signature.GenericParameterCount != 0
            || signature.ReturnType is not { Kind: TypeKind.Class, Class: { } list }
            || list.Module != method.Module || list.Handle.IsNil
            || list.Context.TypeArgs is not [{ Kind: TypeKind.Class, Class: { } element }]
            || element != method.DeclaringClass
            || signature.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { FullName: "System.Reflection.MemberInfo" } member }]
            || member.Module != method.Module)
            return false;
        var reader = list.Module.Reader;
        var definition = reader.GetTypeDefinition(list.Handle);
        return definition.GetDeclaringType().IsNil
            && reader.StringComparer.Equals(definition.Namespace, "System.Collections.Generic")
            && reader.StringComparer.Equals(definition.Name, "IList`1");
    }

    internal static bool IsCustomAttributeDataMemberSignature(BlobReader blob) =>
        blob.RemainingBytes >= 10 && blob.ReadByte() == 0 && blob.ReadByte() == 1
        && blob.ReadByte() == 0x15 && blob.ReadByte() == 0x12
        && blob.TryReadCompressedInteger(out int listToken) && listToken > 0
        && (listToken >> 2) != 0 && (listToken & 3) != 3
        && blob.RemainingBytes >= 5 && blob.ReadByte() == 1 && blob.ReadByte() == 0x12
        && blob.TryReadCompressedInteger(out int elementToken) && elementToken > 0
        && (elementToken >> 2) != 0 && (elementToken & 3) != 3
        && blob.RemainingBytes >= 2 && blob.ReadByte() == 0x12
        && blob.TryReadCompressedInteger(out int memberToken) && memberToken > 0
        && (memberToken >> 2) != 0 && (memberToken & 3) != 3 && blob.RemainingBytes == 0;

    public static readonly MethodDefIntercept BrCustomAttributeDataMember = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.CustomAttributeDataMemberBody,
        typeGate: "System.Reflection.CustomAttributeData", nameGate: "GetCustomAttributes", extra: static m => IsCustomAttributeDataMember(m));

    public static readonly MethodDefIntercept BrModuleAttributeData = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.CustomAttributeDataMemberBody,
        typeGate: "System.Reflection.RuntimeCustomAttributeData", nameGate: "GetCustomAttributesInternal",
        extra: static m => m.DeclaringClass.Module == m.Module && !m.IsSynthetic && m.PInvoke is null
            && ReflectionManagedBodyContract.IsDefinition(m.Module.Reader, m.Handle, m.DeclaringClass.FullName, m.Name));

    public static readonly MethodDefIntercept BrAttributeArguments = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.CustomAttributeDataMemberBody,
        typeGate: "System.Reflection.RuntimeCustomAttributeData", nameGate: "get_ConstructorArguments",
        extra: IsReflectionManagedBody);

    public static readonly MethodDefIntercept BrRuntimeAssemblyCollectibility = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.RuntimeAssemblyCollectibilityBody,
        typeGate: "System.Reflection.RuntimeAssembly", nameGate: "get_IsCollectible", extra: IsReflectionManagedBody);

    internal static bool IsRuntimeTypeCacheGenericDefinition(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "RuntimeTypeCache"
            || method.Name != "<GetGenericTypeDefinition>g__CacheGenericDefinition|50_0"
            || method.Attributes != (System.Reflection.MethodAttributes.Private | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || method.ImplAttributes != System.Reflection.MethodImplAttributes.NoInlining)
            return false;
        if (!IsRuntimeTypeCacheGenericDefinitionSignature(method.Module.Reader.GetBlobReader(
            method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } result }
            && result.Module == method.Module
            && method.Module.Reader.GetTypeDefinition(method.DeclaringClass.Handle).GetDeclaringType() == result.Handle;
    }

    internal static bool IsRuntimeTypeCacheGenericDefinitionSignature(BlobReader blob) =>
        blob.RemainingBytes >= 4 && blob.ReadByte() == 0x20 && blob.ReadByte() == 0
        && blob.ReadByte() == 0x12 && blob.TryReadCompressedInteger(out int token)
        && token > 0 && (token >> 2) != 0 && (token & 3) != 3 && blob.RemainingBytes == 0;

    public static readonly MethodDefIntercept BrRuntimeTypeCacheGenericDefinition = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.RuntimeTypeCacheGenericDefinitionBody,
        typeGate: "RuntimeTypeCache", nameGate: "<GetGenericTypeDefinition>g__CacheGenericDefinition|50_0",
        extra: static m => IsRuntimeTypeCacheGenericDefinition(m));

    internal static bool IsRuntimeTypeHandleDeclaringType(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "GetDeclaringType"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null || method.ImplAttributes != System.Reflection.MethodImplAttributes.IL)
            return false;
        if (!IsRuntimeTypeHandleDeclaringTypeSignature(method.Module.Reader.GetBlobReader(
            method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } result }
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
            && result == parameter && result.Module == method.Module;
    }

    internal static bool IsRuntimeTypeHandleDeclaringTypeSignature(BlobReader blob) =>
        blob.RemainingBytes >= 6 && blob.ReadByte() == 0 && blob.ReadByte() == 1
        && blob.ReadByte() == 0x12 && blob.TryReadCompressedInteger(out int resultToken)
        && resultToken > 0 && (resultToken >> 2) != 0 && (resultToken & 3) != 3
        && blob.RemainingBytes >= 2 && blob.ReadByte() == 0x12
        && blob.TryReadCompressedInteger(out int parameterToken) && parameterToken > 0
        && (parameterToken >> 2) != 0 && (parameterToken & 3) != 3
        && blob.RemainingBytes == 0;

    public static readonly MethodDefIntercept BrRuntimeTypeHandleDeclaringType = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.RuntimeTypeHandleDeclaringTypeBody,
        typeGate: "System.RuntimeTypeHandle", nameGate: "GetDeclaringType", extra: static m => IsRuntimeTypeHandleDeclaringType(m));

    // Validate nested signatures beyond the pointer-shaped ABI, including raw modifiers.
    internal static bool IsCoreClrActivationInfo(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "GetActivationInfo"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null || method.ImplAttributes != System.Reflection.MethodImplAttributes.IL)
            return false;
        if (!IsCoreClrActivationInfoSignature(method.Module.Reader.GetBlobReader(
            method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Void }
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } type },
                { Kind: TypeKind.ByRef, Element: { Kind: TypeKind.Pointer, Element.IsVoid: true } },
                { Kind: TypeKind.ByRef, Element: { Kind: TypeKind.Pointer, Element.IsVoid: true } },
                { Kind: TypeKind.ByRef, Element: { Kind: TypeKind.Pointer, Element.IsVoid: true } },
                { Kind: TypeKind.ByRef, Element: { Kind: TypeKind.Pointer, Element.IsVoid: true } },
                { Kind: TypeKind.ByRef, Element: { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean } }]
            && type.Module == method.Module;
    }

    internal static bool IsCoreClrActivationInfoSignature(BlobReader blob)
    {
        if (blob.RemainingBytes < 5 || blob.ReadByte() != 0 || blob.ReadByte() != 6
            || blob.ReadByte() != (byte)SignatureTypeCode.Void || blob.ReadByte() != 0x12
            || !blob.TryReadCompressedInteger(out int typeToken) || typeToken <= 0 || (typeToken >> 2) == 0 || (typeToken & 3) == 3)
            return false;
        // ref managed object(void*), ref void*, ref managed void(object),
        // ref managed void(byte&), ref bool. No modifiers, varargs or trailing types.
        ReadOnlySpan<byte> suffix = [0x10, 0x1b, 0, 1, 0x1c, 0x0f, 1, 0x10, 0x0f, 1,
            0x10, 0x1b, 0, 1, 1, 0x1c, 0x10, 0x1b, 0, 1, 1, 0x10, 5, 0x10, 2];
        if (blob.RemainingBytes != suffix.Length)
            return false;
        foreach (byte value in suffix)
            if (blob.ReadByte() != value)
                return false;
        return true;
    }

    public static readonly MethodDefIntercept BrCoreClrActivationInfo = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.CoreClrActivationInfoBody,
        typeGate: "System.RuntimeTypeHandle", nameGate: "GetActivationInfo", extra: static m => IsCoreClrActivationInfo(m));

    internal static bool IsRuntimeTypeDefaultStructCtor(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || method.Name != "CallDefaultStructConstructor"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || method.ImplAttributes != System.Reflection.MethodImplAttributes.IL)
            return false;
        if (!IsRuntimeTypeDefaultStructCtorSignature(method.Module.Reader.GetBlobReader(
            method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Void }
            && signature.ParameterTypes is [{ Kind: TypeKind.ByRef,
                Element: { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Byte } }];
    }

    internal static bool IsRuntimeTypeDefaultStructCtorSignature(BlobReader blob) =>
        blob.RemainingBytes == 5 && blob.ReadByte() == 0x20 && blob.ReadByte() == 1
        && blob.ReadByte() == (byte)SignatureTypeCode.Void && blob.ReadByte() == (byte)SignatureTypeCode.ByReference
        && blob.ReadByte() == (byte)SignatureTypeCode.Byte;

    public static readonly MethodDefIntercept BrRuntimeTypeDefaultStructCtor = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.RuntimeTypeDefaultStructCtorBody,
        typeGate: "System.RuntimeType", nameGate: "CallDefaultStructConstructor", extra: static m => IsRuntimeTypeDefaultStructCtor(m));

    internal static bool IsRuntimeTypeCreateInstanceOfT(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || method.Name != "CreateInstanceOfT"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || method.ImplAttributes != System.Reflection.MethodImplAttributes.IL)
            return false;
        if (!IsRuntimeTypeCreateInstanceOfTSignature(method.Module.Reader.GetBlobReader(
            method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object }
            && signature.ParameterTypes.Length == 0;
    }

    internal static bool IsRuntimeTypeCreateInstanceOfTSignature(BlobReader blob) =>
        blob.RemainingBytes == 3 && blob.ReadByte() == 0x20 && blob.ReadByte() == 0
        && blob.ReadByte() == (byte)SignatureTypeCode.Object;

    public static readonly MethodDefIntercept BrRuntimeTypeCreateInstanceOfT = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.RuntimeTypeCreateInstanceOfTBody,
        typeGate: "System.RuntimeType", nameGate: "CreateInstanceOfT", extra: static m => IsRuntimeTypeCreateInstanceOfT(m));

    internal static bool IsRuntimeTypeActualEnum(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib" || method.IsSynthetic || method.Handle.IsNil
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "get_IsActualEnum"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.HideBySig
                | System.Reflection.MethodAttributes.SpecialName)
            || method.Rva == 0 || method.PInvoke is not null
            || method.ImplAttributes != System.Reflection.MethodImplAttributes.IL)
            return false;
        var blob = method.Module.Reader.GetBlobReader(method.Module.Reader.GetMethodDefinition(method.Handle).Signature);
        return blob.RemainingBytes == 3 && blob.ReadByte() == 0x20 && blob.ReadByte() == 0
            && blob.ReadByte() == (byte)SignatureTypeCode.Boolean;
    }

    /// <summary>Concrete enum identity reads the native enum flag; the CoreCLR
    /// MethodTable parent comparison is never scanned.</summary>
    public static readonly MethodDefIntercept BrRuntimeTypeActualEnum = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.RuntimeTypeActualEnumBody,
        typeGate: "System.RuntimeType", nameGate: "get_IsActualEnum", extra: static m => IsRuntimeTypeActualEnum(m));

    /// <summary>Replaces only the managed RuntimeType-object wrappers, never the
    /// private QCall handle ABI. Every callable route executes the same native factory.</summary>
    public static readonly MethodDefIntercept BrRuntimeTypeGenericFactory = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.RuntimeTypeGenericFactoryBody,
        typeGate: "System.RuntimeTypeHandle", nameGate: "CreateInstanceForAnotherGenericParameter",
        extra: static m => IsRuntimeTypeGenericFactory(m));

    /// <summary>One owned runtime leaf with a callable body over the native representation.</summary>
    public static readonly MethodDefIntercept BrArrayNativeLength = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.ArrayNativeLengthBody,
        typeGate: "System.Array", nameGate: "get_NativeLength", extra: static m => IsArrayNativeLength(m));

    /// <summary>One owned runtime leaf with a callable body over the native representation.</summary>
    public static readonly MethodDefIntercept BrGCHandleCheckUninitialized = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.GCHandleCheckUninitializedBody,
        typeGate: "System.Runtime.InteropServices.GCHandle", nameGate: "CheckUninitialized", extra: static m => IsGCHandleCheckUninitialized(m));

    /// <summary>An <c>[Dn2Cpp.Runtime.InlineCpp]</c> method: its C++ body replaces the IL,
    /// which is never scanned, and call sites learn nothing from that IL.</summary>
    public static readonly MethodDefIntercept BrInlineCpp = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.InlineCppBody, extra: static m => m.InlineCppBody is not null);

    internal static bool IsRuntimeTypeDefaultCtor(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || method.Name != "CreateInstanceDefaultCtor"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || method.ImplAttributes != System.Reflection.MethodImplAttributes.IL)
            return false;
        if (!IsRuntimeTypeDefaultCtorSignature(method.Module.Reader.GetBlobReader(
            method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object }
            && signature.ParameterTypes is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean },
                { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }];
    }

    internal static bool IsRuntimeTypeDefaultCtorSignature(BlobReader blob) =>
        blob.RemainingBytes == 5 && blob.ReadByte() == 0x20 && blob.ReadByte() == 2
        && blob.ReadByte() == (byte)SignatureTypeCode.Object
        && blob.ReadByte() == (byte)SignatureTypeCode.Boolean
        && blob.ReadByte() == (byte)SignatureTypeCode.Boolean;

    public static readonly MethodDefIntercept BrRuntimeTypeDefaultCtor = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.RuntimeTypeDefaultCtorBody,
        typeGate: "System.RuntimeType", nameGate: "CreateInstanceDefaultCtor", extra: static m => IsRuntimeTypeDefaultCtor(m));

    internal static bool IsActivatorNamed(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.Activator" || method.Name != "CreateInstance"
            || method.DeclaringClass.Handle.IsNil || method.Handle.IsNil
            || method.Attributes != (System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig | System.Reflection.MethodAttributes.RequireSecObject)
            || method.Rva == 0 || method.PInvoke is not null
            || method.ImplAttributes != System.Reflection.MethodImplAttributes.IL)
            return false;
        var owner = method.Module.Reader.GetTypeDefinition(method.DeclaringClass.Handle);
        if (!owner.GetDeclaringType().IsNil
            || !method.Module.Reader.StringComparer.Equals(owner.Namespace, "System")
            || !method.Module.Reader.StringComparer.Equals(owner.Name, "Activator")
            || !IsActivatorNamedSignature(method.Module.Reader.GetBlobReader(
                method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        return IsActivatorNamedDecodedSignature(method.Signature, method.Module);
    }

    internal static bool IsActivatorNamedDecodedSignature(MethodSignature<TypeDesc> signature, Module module)
    {
        if (signature.Header.RawValue != 0 || signature.GenericParameterCount != 0
            || signature.ReturnType is not { Kind: TypeKind.Class, Class: { FullName: "System.Runtime.Remoting.ObjectHandle", IsValueType: false } result }
            || result.Module != module) return false;
        var ps = signature.ParameterTypes;
        if (ps is [{ IsString: true }, { IsString: true }]
            or [{ IsString: true }, { IsString: true }, { Kind: TypeKind.SZArray, Element: { IsObject: true } }]) return true;
        return ps is [{ IsString: true }, { IsString: true },
                { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean },
                { Kind: TypeKind.Class, Class: { FullName: "System.Reflection.BindingFlags",
                    IsEnum: true, EnumUnderlying: PrimitiveTypeCode.Int32 } flags },
                { Kind: TypeKind.Class, Class: { FullName: "System.Reflection.Binder", IsValueType: false } binder },
                { Kind: TypeKind.SZArray, Element: { IsObject: true } },
                { Kind: TypeKind.Class, Class: { FullName: "System.Globalization.CultureInfo", IsValueType: false } culture },
                { Kind: TypeKind.SZArray, Element: { IsObject: true } }]
            && flags.Module == module && binder.Module == module && culture.Module == module;
    }

    internal static bool IsActivatorNamedSignature(BlobReader blob)
    {
        static bool Named(ref BlobReader reader, byte marker) => reader.RemainingBytes > 1
            && reader.ReadByte() == marker && reader.TryReadCompressedInteger(out int token)
            && token > 0 && (token >> 2) != 0 && (token & 3) != 3;
        if (blob.RemainingBytes < 6 || blob.ReadByte() != 0) return false;
        int count = blob.ReadByte();
        if (count is not (2 or 3 or 8) || !Named(ref blob, 0x12)
            || blob.RemainingBytes < 2 || blob.ReadByte() != (byte)SignatureTypeCode.String
            || blob.ReadByte() != (byte)SignatureTypeCode.String) return false;
        if (count == 2) return blob.RemainingBytes == 0;
        if (count == 3) return blob.RemainingBytes == 2
            && blob.ReadByte() == (byte)SignatureTypeCode.SZArray
            && blob.ReadByte() == (byte)SignatureTypeCode.Object;
        return blob.RemainingBytes > 0 && blob.ReadByte() == (byte)SignatureTypeCode.Boolean
            && Named(ref blob, 0x11) && Named(ref blob, 0x12)
            && blob.RemainingBytes >= 2 && blob.ReadByte() == (byte)SignatureTypeCode.SZArray
            && blob.ReadByte() == (byte)SignatureTypeCode.Object && Named(ref blob, 0x12)
            && blob.RemainingBytes == 2 && blob.ReadByte() == (byte)SignatureTypeCode.SZArray
            && blob.ReadByte() == (byte)SignatureTypeCode.Object;
    }

    public static readonly MethodDefIntercept BrActivatorNamed = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.ActivatorNamedBody,
        typeGate: "System.Activator", nameGate: "CreateInstance", extra: static m => IsActivatorNamed(m));

    internal static bool IsActivatorDefault(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.Activator" || method.Name != "CreateInstance"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        if (!IsActivatorDefaultSignature(method.Module.Reader.GetBlobReader(
            method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object }
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.Type" } type },
                { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean },
                { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }]
            && type.Module == method.Module;
    }

    internal static bool IsActivatorDefaultSignature(BlobReader blob)
    {
        if (blob.RemainingBytes < 7 || blob.ReadByte() != 0 || blob.ReadByte() != 3
            || blob.ReadByte() != (byte)SignatureTypeCode.Object || blob.ReadByte() != 0x12)
            return false;
        blob.ReadCompressedInteger();
        return blob.RemainingBytes == 2 && blob.ReadByte() == (byte)SignatureTypeCode.Boolean
            && blob.ReadByte() == (byte)SignatureTypeCode.Boolean;
    }

    public static readonly MethodDefIntercept BrActivatorDefault = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.ActivatorDefaultBody,
        typeGate: "System.Activator", nameGate: "CreateInstance", extra: static m => IsActivatorDefault(m));

    internal static bool IsNullableReboxing(MethodInfo method)
    {
        if (method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.FullName != "System.RuntimeMethodHandle"
            || method.Name is not ("ReboxFromNullable" or "ReboxToNullable")
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return CoreIntrinsicTypeMaps.IsNullableReboxingMethod(
            method.DeclaringClass.Module.AssemblyName, method.DeclaringClass.FullName, method.Name,
            (method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask) == System.Reflection.MethodAttributes.Assembly,
            method.IsStatic && signature.Header.RawValue == 0, signature.GenericParameterCount,
            method.Rva != 0, (method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0,
            signature.ParameterTypes.Length, signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object },
            signature.ParameterTypes.Length > 0 && signature.ParameterTypes[0] is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object },
            signature.ParameterTypes.Length > 1 && IsCoreLibMethodDescType(signature.ParameterTypes[1], "System.RuntimeType"));
    }

    public static readonly MethodDefIntercept BrNullableReboxing = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.NullableReboxingBody,
        typeGate: "System.RuntimeMethodHandle", extra: static m => IsNullableReboxing(m));

    internal static bool IsCoreClrTypeMaterialization(MethodInfo method)
    {
        if (method.DeclaringClass.FullName != "System.RuntimeTypeHandle"
            || method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.Name is not ("GetRuntimeType" or "GetRuntimeTypeFromHandle"
                or "GetRuntimeTypeFromHandleMaybeNull" or "GetRuntimeTypeFromHandleSlow"))
            return false;
        if ((method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
            | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        var access = method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask;
        bool pinvoke = (method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0;
        if (pinvoke && method.PInvoke is not { ModuleName: "QCall",
            RawEntryPoint: "RuntimeTypeHandle_GetRuntimeTypeFromHandleSlow" })
            return false;
        return CoreIntrinsicTypeMaps.IsCoreClrTypeMaterializationMethod(
            method.DeclaringClass.Module.AssemblyName, method.DeclaringClass.FullName, method.Name,
            access == System.Reflection.MethodAttributes.Assembly, method.IsPrivate,
            method.IsStatic && !signature.Header.IsInstance, signature.GenericParameterCount,
            method.Rva != 0 && (method.ImplAttributes & System.Reflection.MethodImplAttributes.InternalCall) == 0,
            pinvoke, signature.ParameterTypes.Length, CoreClrTypeMaterializationType(signature.ReturnType),
            signature.ParameterTypes.Length > 0 ? CoreClrTypeMaterializationType(signature.ParameterTypes[0]) : null,
            signature.ParameterTypes.Length > 1 ? CoreClrTypeMaterializationType(signature.ParameterTypes[1]) : null);
    }

    private static string? CoreClrTypeMaterializationType(TypeDesc type)
    {
        if (type.IsVoid) return "System.Void";
        if (type is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.IntPtr }) return "System.IntPtr";
        if (type is { Kind: TypeKind.Pointer, Element: { } element }
            && IsCoreLibMethodDescType(element, "System.Runtime.CompilerServices.MethodTable"))
            return "System.Runtime.CompilerServices.MethodTable*";
        return type is { Kind: TypeKind.Class, Class.Module.AssemblyName: "System.Private.CoreLib" }
            ? type.Class.FullName : null;
    }

    public static readonly MethodDefIntercept BrCoreClrTypeMaterialization = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.CoreClrTypeMaterializationBody,
        typeGate: "System.RuntimeTypeHandle",
        extra: static m => m.Rva != 0 && IsCoreClrTypeMaterialization(m));

    // CoreCLR MethodDesc queries do not consume dn2cpp's reflection member rows.
    internal static bool IsCoreClrMethodDescQuery(MethodInfo method)
    {
        if (method.DeclaringClass.FullName != "System.RuntimeMethodHandle"
            || method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.Name is not ("GetAttributes" or "GetImplAttributes" or "GetMethodTable"
                or "GetSlot" or "GetMethodDef" or "GetUtf8NameInternal" or "HasMethodInstantiation"
                or "GetStubIfNeededInternal" or "GetMethodFromCanonical" or "IsGenericMethodDefinition"
                or "IsTypicalMethodDefinition" or "GetGenericParameterCount" or "IsDynamicMethod"
                or "GetResolver" or "IsConstructor" or "GetLoaderAllocatorInternal" or "IsAsyncMethod")
            || !method.IsStatic || method.Rva != 0
            || (method.ImplAttributes & System.Reflection.MethodImplAttributes.InternalCall) == 0)
            return false;
        bool isPrivate = method.Name is "GetMethodTable" or "GetUtf8NameInternal"
            or "GetStubIfNeededInternal" or "IsTypicalMethodDefinition"
            or "GetGenericParameterCount" or "GetLoaderAllocatorInternal";
        var visibility = method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask;
        if (visibility != (isPrivate ? System.Reflection.MethodAttributes.Private : System.Reflection.MethodAttributes.Assembly))
            return false;
        var signature = method.Signature;
        bool hasType = method.Name is "GetStubIfNeededInternal" or "GetMethodFromCanonical";
        if (signature.Header.IsInstance || signature.GenericParameterCount != 0
            || signature.ParameterTypes.Length != (hasType ? 2 : 1)
            || !IsCoreLibMethodDescType(signature.ParameterTypes[0],
                method.Name is "GetImplAttributes" or "IsTypicalMethodDefinition"
                    ? "System.IRuntimeMethodInfo" : "System.RuntimeMethodHandleInternal")
            || hasType && !IsCoreLibMethodDescType(signature.ParameterTypes[1], "System.RuntimeType"))
            return false;
        var result = signature.ReturnType;
        return method.Name switch
        {
            "GetAttributes" => IsCoreLibMethodDescType(result, "System.Reflection.MethodAttributes"),
            "GetImplAttributes" => IsCoreLibMethodDescType(result, "System.Reflection.MethodImplAttributes"),
            "GetMethodTable" => result.Kind == TypeKind.Pointer && result.Element is { } table
                && IsCoreLibMethodDescType(table, "System.Runtime.CompilerServices.MethodTable"),
            "GetUtf8NameInternal" => result is { Kind: TypeKind.Pointer, Element.IsVoid: true },
            "GetSlot" or "GetMethodDef" or "GetGenericParameterCount" =>
                result is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 },
            "GetStubIfNeededInternal" or "GetMethodFromCanonical" =>
                IsCoreLibMethodDescType(result, "System.RuntimeMethodHandleInternal"),
            "GetResolver" => IsCoreLibMethodDescType(result, "System.Resolver"),
            "GetLoaderAllocatorInternal" => IsCoreLibMethodDescType(result, "System.Reflection.LoaderAllocator"),
            _ => result is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
        };
    }

    // A native constructor handle replaces RuntimeConstructorInfo's managed storage,
    // so the CoreCLR invokers' state members have no body to call.
    internal static bool IsRuntimeConstructorInvokerMember(MethodInfo method)
    {
        if (method.DeclaringClass.FullName != "System.Reflection.RuntimeConstructorInfo"
            || method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.Name is not ("ComputeAndUpdateInvocationFlags" or "get_Signature" or "ThrowNoInvokeException")
            || method.IsStatic || method.IsVirtual || method.Rva == 0 || method.PInvoke is not null
            || (method.Attributes & (System.Reflection.MethodAttributes.MemberAccessMask
                | System.Reflection.MethodAttributes.PinvokeImpl)) != System.Reflection.MethodAttributes.Assembly
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        if (!signature.Header.IsInstance || signature.GenericParameterCount != 0 || signature.ParameterTypes.Length != 0)
            return false;
        var result = signature.ReturnType;
        return method.Name switch
        {
            "ComputeAndUpdateInvocationFlags" => IsCoreLibMethodDescType(result, "System.Reflection.InvocationFlags"),
            "get_Signature" => IsCoreLibMethodDescType(result, "System.Signature"),
            _ => result.IsVoid,
        };
    }

    internal static bool IsMathOverflowHelper(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.FullName != "System.Math"
            || method.Name != "ThrowNegateTwosCompOverflow"
            || !method.IsStatic || method.IsVirtual || method.Rva == 0
            || method.PInvoke is not null
            || (method.Attributes & (System.Reflection.MethodAttributes.MemberAccessMask
                | System.Reflection.MethodAttributes.PinvokeImpl)) != System.Reflection.MethodAttributes.Assembly
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0 && signature.ReturnType.IsVoid;
    }

    // FieldDesc addresses and RtFieldInfo are not native FieldInfo metadata handles.
    internal static bool IsCoreClrFieldDescOperation(MethodInfo method)
    {
        if (method.DeclaringClass.FullName != "System.RuntimeFieldHandle"
            || method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.Name is not ("GetUtf8NameInternal" or "GetAttributes"
                or "GetApproxDeclaringMethodTable" or "IsFastPathSupported"
                or "GetInstanceFieldOffset" or "GetStaticFieldAddress" or "GetToken"
                or "GetStaticFieldForGenericType" or "AcquiresContextFromThis"
                or "GetLoaderAllocatorInternal")
            || !method.IsStatic || method.Rva != 0 || method.PInvoke is not null
            || (method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall))
                != System.Reflection.MethodImplAttributes.InternalCall)
            return false;
        bool isPrivate = method.Name is "GetUtf8NameInternal" or "GetApproxDeclaringMethodTable"
            or "GetStaticFieldForGenericType" or "GetLoaderAllocatorInternal";
        if ((method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask)
            != (isPrivate ? System.Reflection.MethodAttributes.Private : System.Reflection.MethodAttributes.Assembly))
            return false;
        var signature = method.Signature;
        bool genericStatic = method.Name == "GetStaticFieldForGenericType";
        if (signature.Header.RawValue != 0 || signature.GenericParameterCount != 0
            || signature.ParameterTypes.Length != (genericStatic ? 2 : 1))
            return false;
        var first = signature.ParameterTypes[0];
        if (method.Name == "GetToken")
        {
            if (first is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.IntPtr }) return false;
        }
        else if (!IsCoreLibMethodDescType(first,
            method.Name is "IsFastPathSupported" or "GetInstanceFieldOffset" or "GetStaticFieldAddress"
                ? "System.Reflection.RtFieldInfo" : "System.RuntimeFieldHandleInternal"))
            return false;
        if (genericStatic && !IsCoreClrMethodTablePointer(signature.ParameterTypes[1]))
            return false;
        var result = signature.ReturnType;
        return method.Name switch
        {
            "GetUtf8NameInternal" => result is { Kind: TypeKind.Pointer, Element.IsVoid: true },
            "GetAttributes" => IsCoreLibMethodDescType(result, "System.Reflection.FieldAttributes"),
            "GetApproxDeclaringMethodTable" => IsCoreClrMethodTablePointer(result),
            "IsFastPathSupported" or "AcquiresContextFromThis" =>
                result is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean },
            "GetInstanceFieldOffset" or "GetToken" =>
                result is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 },
            "GetStaticFieldAddress" => result is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.IntPtr },
            "GetStaticFieldForGenericType" => IsCoreLibMethodDescType(result, "System.RuntimeFieldHandleInternal"),
            "GetLoaderAllocatorInternal" => IsCoreLibMethodDescType(result, "System.Reflection.LoaderAllocator"),
            _ => false,
        };
    }

    internal static bool IsRuntimeTypeHandleConstructor(MethodInfo method)
    {
        if (method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != ".ctor"
            || (method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask)
                != System.Reflection.MethodAttributes.Assembly
            || (method.Attributes & (System.Reflection.MethodAttributes.SpecialName | System.Reflection.MethodAttributes.RTSpecialName))
                != (System.Reflection.MethodAttributes.SpecialName | System.Reflection.MethodAttributes.RTSpecialName)
            || method.IsStatic || method.Rva == 0 || method.PInvoke is not null
            || (method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ReturnType.IsVoid && signature.ParameterTypes.Length == 1
            && IsCoreLibMethodDescType(signature.ParameterTypes[0], "System.RuntimeType");
    }

    // Method arity lives on the native member row, independently of its definition view.
    internal static bool IsMethodGenericParameterCount(MethodInfo method)
    {
        const System.Reflection.MethodAttributes required = System.Reflection.MethodAttributes.Virtual
            | System.Reflection.MethodAttributes.NewSlot | System.Reflection.MethodAttributes.CheckAccessOnOverride
            | System.Reflection.MethodAttributes.SpecialName;
        if (method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.FullName != "System.Reflection.MethodInfo"
            || method.Name != "get_GenericParameterCount"
            || (method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask)
                != System.Reflection.MethodAttributes.Assembly
            || (method.Attributes & required) != required
            || (method.Attributes & (System.Reflection.MethodAttributes.Static | System.Reflection.MethodAttributes.Final
                | System.Reflection.MethodAttributes.Abstract | System.Reflection.MethodAttributes.PinvokeImpl)) != 0
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 };
    }

    // CoreCLR slot counts do not describe native dispatch or reflection-row layouts.
    internal static bool IsCoreClrVirtualSlotCount(MethodInfo method)
    {
        if (method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle"
            || method.Name is not ("GetNumVirtuals" or "GetNumVirtualsAndStaticVirtuals")
            || (method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask)
                != System.Reflection.MethodAttributes.Assembly
            || !method.IsStatic || method.PInvoke is not null
            || (method.Attributes & (System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.Abstract | System.Reflection.MethodAttributes.PinvokeImpl)) != 0)
            return false;
        bool internalCall = method.Name == "GetNumVirtuals";
        if ((method.Rva == 0) != internalCall
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall))
                != (internalCall ? System.Reflection.MethodImplAttributes.InternalCall : 0))
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 }
            && signature.ParameterTypes.Length == 1
            && IsCoreLibMethodDescType(signature.ParameterTypes[0], "System.RuntimeType");
    }

    // CoreCLR lookup results are MethodDesc values, not native reflection rows.
    internal static bool IsCoreClrMethodSlotLookup(MethodInfo method)
    {
        if (method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle"
            || method.Name is not ("GetMethodAt" or "GetInterfaceMethodImplementation")
            || (method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask)
                != System.Reflection.MethodAttributes.Assembly
            || method.Rva == 0 || method.PInvoke is not null
            || (method.Attributes & (System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.Abstract | System.Reflection.MethodAttributes.PinvokeImpl)) != 0
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        bool at = method.Name == "GetMethodAt";
        var signature = method.Signature;
        return method.IsStatic == at && signature.Header.RawValue == (at ? 0 : 0x20)
            && signature.GenericParameterCount == 0 && signature.ParameterTypes.Length == 2
            && IsCoreLibMethodDescType(signature.ReturnType, "System.RuntimeMethodHandleInternal")
            && IsCoreLibMethodDescType(signature.ParameterTypes[0], at ? "System.RuntimeType" : "System.RuntimeTypeHandle")
            && (at ? signature.ParameterTypes[1] is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 }
                : IsCoreLibMethodDescType(signature.ParameterTypes[1], "System.RuntimeMethodHandleInternal"));
    }

    // The managed interface check consumes native type identities, not QCall handles.
    internal static bool IsRuntimeTypeInterfaceCheck(MethodInfo method)
    {
        if (method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle"
            || method.Name != "VerifyInterfaceIsImplemented"
            || (method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask)
                != System.Reflection.MethodAttributes.Assembly
            || (method.Attributes & (System.Reflection.MethodAttributes.Static | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.Abstract | System.Reflection.MethodAttributes.PinvokeImpl)) != 0
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ReturnType.IsVoid && signature.ParameterTypes.Length == 1
            && IsCoreLibMethodDescType(signature.ParameterTypes[0], "System.RuntimeTypeHandle");
    }

    // These wrappers allocate cache slots owned by a CoreCLR LoaderAllocator.
    internal static bool IsRuntimeTypeCacheHandleBridge(MethodInfo method)
    {
        if (method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle"
            || method.Name is not ("GetGCHandle" or "FreeGCHandle")
            || (method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask)
                != System.Reflection.MethodAttributes.Assembly
            || method.IsStatic || method.Rva == 0 || method.PInvoke is not null
            || (method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.IntPtr }
            && signature.ParameterTypes.Length == 1
            && (method.Name == "GetGCHandle"
                ? IsCoreLibMethodDescType(signature.ParameterTypes[0], "System.Runtime.InteropServices.GCHandleType")
                : signature.ParameterTypes[0] is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.IntPtr });
    }

    // The native handle stores TypeInfo identity, not CoreCLR's m_type field.
    internal static bool IsRuntimeTypeHandleAccessor(MethodInfo method)
    {
        if (method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle"
            || method.Name is not ("GetRuntimeType" or "GetRuntimeTypeChecked")
            || (method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask)
                != System.Reflection.MethodAttributes.Assembly
            || method.IsStatic || method.Rva == 0 || method.PInvoke is not null
            || (method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && IsCoreLibMethodDescType(signature.ReturnType, "System.RuntimeType");
    }

    // SZ-array identity is native metadata; rank one alone also includes T[*].
    internal static bool IsRuntimeTypeHandleIsSZArray(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "IsSZArray"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
            && parameter.Module == method.Module;
    }

    // Function-pointer flags read the signature companion, not CoreCLR type-handle storage.
    internal static bool IsRuntimeTypeHandleFunctionPointerPredicate(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle"
            || method.Name is not ("IsFunctionPointer" or "IsUnmanagedFunctionPointer")
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.PInvoke is not null)
            return false;
        bool managed = method.Name == "IsFunctionPointer";
        if ((method.Rva != 0) != managed
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall))
                != (managed ? 0 : System.Reflection.MethodImplAttributes.InternalCall))
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
            && parameter.Module == method.Module;
    }

    // Retain these sealed getters' IL without indexing a CoreCLR-only virtual slot.
    internal static bool IsRuntimeTypeFunctionPointerGetter(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name is not ("get_IsFunctionPointer" or "get_IsUnmanagedFunctionPointer")
            || method.Attributes != (System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig | System.Reflection.MethodAttributes.SpecialName)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean };
    }

    // Only a formal identity is generic; compounds do not inherit their element's flag.
    internal static bool IsRuntimeTypeHandleIsGenericVariable(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "IsGenericVariable"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva != 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall))
                != System.Reflection.MethodImplAttributes.InternalCall)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
            && parameter.Module == method.Module;
    }

    internal static bool IsRuntimeTypeGenericParameterGetter(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "get_IsGenericParameter"
            || method.Attributes != (System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig | System.Reflection.MethodAttributes.SpecialName)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean };
    }

    // Element presence uses the native category, not availability of element metadata.
    internal static bool IsRuntimeTypeHandleHasElementType(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "HasElementType"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall))
                != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
            && parameter.Module == method.Module;
    }

    internal static bool IsRuntimeTypeHasElementTypeOverride(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "HasElementTypeImpl"
            || method.Attributes != (System.Reflection.MethodAttributes.Family | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean };
    }

    // Array identity uses the native category, independently of element metadata precision.
    internal static bool IsRuntimeTypeHandleIsArray(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "IsArray"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall))
                != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
            && parameter.Module == method.Module;
    }

    internal static bool IsRuntimeTypeIsArrayOverride(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "IsArrayImpl"
            || method.Attributes != (System.Reflection.MethodAttributes.Family | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean };
    }

    // By-reference identity is the outer signature kind, not an element or IsByRefLike flag.
    internal static bool IsRuntimeTypeHandleIsByRef(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "IsByRef"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall))
                != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
            && parameter.Module == method.Module;
    }

    internal static bool IsRuntimeTypeIsByRefOverride(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "IsByRefImpl"
            || method.Attributes != (System.Reflection.MethodAttributes.Family | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean };
    }

    // Primitive identity uses the existing native flag, not an element or enum underlying type.
    internal static bool IsRuntimeTypeHandleIsPrimitive(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "IsPrimitive"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.Handle.IsNil || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall))
                != 0)
            return false;
        var signature = method.Signature;
        var blob = method.Module.Reader.GetBlobReader(method.Module.Reader.GetMethodDefinition(method.Handle).Signature);
        if (blob.RemainingBytes < 5 || blob.ReadByte() != 0 || blob.ReadByte() != 1
            || blob.ReadByte() != (byte)SignatureTypeCode.Boolean || blob.ReadByte() != 0x12)
            return false;
        var parameterHandle = blob.ReadTypeHandle();
        return blob.RemainingBytes == 0 && parameterHandle.Kind == HandleKind.TypeDefinition && !parameterHandle.IsNil
            && signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
            && parameter.Module == method.Module && parameter.Handle == parameterHandle;
    }

    internal static bool IsRuntimeTypeIsPrimitiveOverride(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "IsPrimitiveImpl"
            || method.Attributes != (System.Reflection.MethodAttributes.Family | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.Handle.IsNil || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        var blob = method.Module.Reader.GetBlobReader(method.Module.Reader.GetMethodDefinition(method.Handle).Signature);
        return blob.RemainingBytes == 3 && blob.ReadByte() == 0x20 && blob.ReadByte() == 0
            && blob.ReadByte() == (byte)SignatureTypeCode.Boolean
            && signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean };
    }

    // Pointer identity is the outer signature kind, not a native integer or element type.
    internal static bool IsRuntimeTypeHandleIsPointer(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "IsPointer"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.Handle.IsNil || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall))
                != 0)
            return false;
        var signature = method.Signature;
        var blob = method.Module.Reader.GetBlobReader(method.Module.Reader.GetMethodDefinition(method.Handle).Signature);
        if (blob.RemainingBytes < 5 || blob.ReadByte() != 0 || blob.ReadByte() != 1
            || blob.ReadByte() != (byte)SignatureTypeCode.Boolean || blob.ReadByte() != 0x12)
            return false;
        var parameterHandle = blob.ReadTypeHandle();
        return blob.RemainingBytes == 0 && parameterHandle.Kind == HandleKind.TypeDefinition && !parameterHandle.IsNil
            && signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
            && parameter.Module == method.Module && parameter.Handle == parameterHandle;
    }

    internal static bool IsRuntimeTypeIsPointerOverride(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "IsPointerImpl"
            || method.Attributes != (System.Reflection.MethodAttributes.Family | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.Handle.IsNil || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        var blob = method.Module.Reader.GetBlobReader(method.Module.Reader.GetMethodDefinition(method.Handle).Signature);
        return blob.RemainingBytes == 3 && blob.ReadByte() == 0x20 && blob.ReadByte() == 0
            && blob.ReadByte() == (byte)SignatureTypeCode.Boolean
            && signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean };
    }

    // Native element handles bypass the CoreCLR handle materialization sequence.
    internal static bool IsRuntimeTypeHandleGetElementType(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "GetElementType"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall))
                != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } result }
            && result.Module == method.Module
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
            && parameter.Module == method.Module;
    }

    internal static bool IsRuntimeTypeElementTypeOverride(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "GetElementType"
            || method.Attributes != (System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.Type" } result }
            && result.Module == method.Module;
    }

    // Retained queries use the existing recorded-or-synthesized native attribute policy.
    internal static bool IsRuntimeTypeHandleGetAttributes(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "GetAttributes"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva != 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall))
                != System.Reflection.MethodImplAttributes.InternalCall)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.Reflection.TypeAttributes", IsEnum: true } result }
            && result.Module == method.Module
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
            && parameter.Module == method.Module;
    }

    internal static bool IsRuntimeTypeAttributeFlagsOverride(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "GetAttributeFlagsImpl"
            || method.Attributes != (System.Reflection.MethodAttributes.Family | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.Reflection.TypeAttributes", IsEnum: true } result }
            && result.Module == method.Module;
    }

    // Retained queries use the public native token policy, including unstamped rows.
    internal static bool IsRuntimeTypeHandleGetToken(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "GetToken"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva != 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall))
                != System.Reflection.MethodImplAttributes.InternalCall)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 }
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
            && parameter.Module == method.Module;
    }

    internal static bool IsRuntimeTypeMetadataTokenGetter(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "get_MetadataToken"
            || method.Attributes != (System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig | System.Reflection.MethodAttributes.SpecialName)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 };
    }

    // Keep the sealed getter IL; only its CoreCLR element-kind helper is cut.
    internal static bool IsRuntimeTypeHandleIsTypeDefinition(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "IsTypeDefinition"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall))
                != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
            && parameter.Module == method.Module;
    }

    internal static bool IsRuntimeTypeDefinitionGetter(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "get_IsTypeDefinition"
            || method.Attributes != (System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig | System.Reflection.MethodAttributes.SpecialName)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean };
    }

    // Module identity is a native object, not a CoreCLR cache or object layout.
    internal static bool IsRuntimeTypeHandleGetModule(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "GetModule"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.Reflection.RuntimeModule" } result }
            && result.Module == method.Module
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
            && parameter.Module == method.Module;
    }

    // This sealed getter keeps its IL while binding to the native RuntimeType receiver.
    internal static bool IsRuntimeTypeModuleGetter(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "get_Module"
            || method.Attributes != (System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig | System.Reflection.MethodAttributes.SpecialName)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.Reflection.Module" } result }
            && result.Module == method.Module;
    }

    // The internal accessor keeps its IL and managed RuntimeModule return ABI.
    internal static bool IsRuntimeTypeGetRuntimeModule(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "GetRuntimeModule"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.Reflection.RuntimeModule" } result }
            && result.Module == method.Module;
    }

    // Assembly identity is a native object, not a CoreCLR cache or object layout.
    internal static bool IsRuntimeTypeHandleGetAssembly(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "GetAssembly"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.Reflection.RuntimeAssembly" } result }
            && result.Module == method.Module
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
            && parameter.Module == method.Module;
    }

    // This sealed getter keeps its IL while binding to the native RuntimeType receiver.
    internal static bool IsRuntimeTypeAssemblyGetter(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "get_Assembly"
            || method.Attributes != (System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig | System.Reflection.MethodAttributes.SpecialName)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.Reflection.Assembly" } result }
            && result.Module == method.Module;
    }

    // Positions belong to native formal contexts, not CoreCLR generic-variable handles.
    internal static bool IsRuntimeTypeHandleGenericVariableIndex(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "GetGenericVariableIndex"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 };
    }

    // File activation stops at the existing AOT LoadFrom capability boundary.
    internal static bool IsActivatorFrom(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.Activator" || method.Name != "CreateInstanceFrom"
            || method.DeclaringClass.Handle.IsNil || method.Handle.IsNil
            || method.Attributes != (System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || method.ImplAttributes != System.Reflection.MethodImplAttributes.IL)
            return false;
        var owner = method.Module.Reader.GetTypeDefinition(method.DeclaringClass.Handle);
        if (!owner.GetDeclaringType().IsNil
            || !method.Module.Reader.StringComparer.Equals(owner.Namespace, "System")
            || !method.Module.Reader.StringComparer.Equals(owner.Name, "Activator")
            || !IsActivatorFromSignature(method.Module.Reader.GetBlobReader(
                method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        return IsActivatorFromDecodedSignature(method.Signature, method.Module);
    }

    internal static bool IsActivatorFromDecodedSignature(MethodSignature<TypeDesc> signature, Module module) =>
        signature.ParameterTypes.Length is 2 or 3 or 8 && IsActivatorNamedDecodedSignature(signature, module);

    internal static bool IsActivatorFromSignature(BlobReader blob)
    {
        var shape = blob;
        return blob.RemainingBytes >= 6 && blob.ReadByte() == 0
            && blob.ReadByte() is 2 or 3 or 8 && IsActivatorNamedSignature(shape);
    }

    internal static bool IsResourceFormatterAccessor(MethodInfo method) =>
        method.Name is "CreateBinaryFormatter" or "Deserialize"
        && method.Module.AssemblyName == "System.Private.CoreLib"
        && method.DeclaringClass.Module == method.Module
        && method.DeclaringClass.FullName == "System.Resources.ResourceReader"
        && !method.DeclaringClass.Handle.IsNil && !method.Handle.IsNil
        && (int)method.Attributes == 0x91 && (int)method.ImplAttributes == 0
        && method.Rva == 0 && method.PInvoke is null
        && method.Module.Reader.GetMethodDefinition(method.Handle).GetDeclaringType() == method.DeclaringClass.Handle
        && ResourceFormatterContract.IsAccessor(method.Module.Reader, method.Handle)
        && IsResourceFormatterDecodedSignature(method.Signature, method.Module, method.Name == "CreateBinaryFormatter");

    internal static bool IsResourceFormatterDecodedSignature(MethodSignature<TypeDesc> signature, Module module, bool constructor) =>
        signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
        && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object }
        && (constructor ? signature.ParameterTypes.Length == 0
            : signature.ParameterTypes is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object },
                { Kind: TypeKind.Class, Class: { FullName: "System.IO.Stream" } stream }] && stream.Module == module);

    internal static bool IsDefaultPrincipalAccessor(MethodInfo method) =>
        method.Name == DefaultPrincipalContract.AccessorName
        && (int)method.Attributes == 0x93 && (int)method.ImplAttributes == 0
        && method.Rva == 0 && method.PInvoke is null
        && method.DeclaringClass.FullName == "System.AppDomain"
        && DefaultPrincipalContract.IsAccessor(method.Module.Reader, method.Handle)
        && method.Signature.Header.RawValue == 0 && method.Signature.GenericParameterCount == 0
        && method.Signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object }
        && method.Signature.ParameterTypes is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object }];

    internal static bool IsAppDomainExecuteAssembly(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.AppDomain" || method.Name != "ExecuteAssembly"
            || method.DeclaringClass.Handle.IsNil || method.Handle.IsNil
            || method.Attributes != (System.Reflection.MethodAttributes.Private | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || method.ImplAttributes != System.Reflection.MethodImplAttributes.IL)
            return false;
        var owner = method.Module.Reader.GetTypeDefinition(method.DeclaringClass.Handle);
        if (!owner.GetDeclaringType().IsNil
            || !method.Module.Reader.StringComparer.Equals(owner.Namespace, "System")
            || !method.Module.Reader.StringComparer.Equals(owner.Name, "AppDomain")
            || !IsAppDomainExecuteAssemblySignature(method.Module.Reader.GetBlobReader(
                method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 }
            && signature.ParameterTypes is [
                { Kind: TypeKind.Class, Class: { FullName: "System.Reflection.Assembly", IsValueType: false } assembly },
                { Kind: TypeKind.SZArray, Element: { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.String } }]
            && assembly.Module == method.Module;
    }

    internal static bool IsAppDomainExecuteAssemblySignature(BlobReader blob) =>
        blob.RemainingBytes >= 7 && blob.ReadByte() == 0 && blob.ReadByte() == 2
        && blob.ReadByte() == (byte)SignatureTypeCode.Int32 && blob.ReadByte() == 0x12
        && blob.TryReadCompressedInteger(out int assembly) && assembly > 0
        && (assembly >> 2) != 0 && (assembly & 3) != 3
        && blob.RemainingBytes == 2 && blob.ReadByte() == (byte)SignatureTypeCode.SZArray
        && blob.ReadByte() == (byte)SignatureTypeCode.String;

    // CoreCLR shutdown orchestration is not a native process-exit registration.
    internal static bool IsAppContextOnProcessExit(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.AppContext" || method.Name != "OnProcessExit"
            || method.DeclaringClass.Handle.IsNil || method.Handle.IsNil
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || method.ImplAttributes != System.Reflection.MethodImplAttributes.IL)
            return false;
        var owner = method.Module.Reader.GetTypeDefinition(method.DeclaringClass.Handle);
        if (!owner.GetDeclaringType().IsNil
            || !method.Module.Reader.StringComparer.Equals(owner.Namespace, "System")
            || !method.Module.Reader.StringComparer.Equals(owner.Name, "AppContext")
            || !IsAppContextOnProcessExitSignature(method.Module.Reader.GetBlobReader(
                method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0 && signature.ReturnType.IsVoid;
    }

    internal static bool IsAppContextOnProcessExitSignature(BlobReader blob) =>
        blob.RemainingBytes == 3 && blob.ReadByte() == 0 && blob.ReadByte() == 0
        && blob.ReadByte() == (byte)SignatureTypeCode.Void;

    internal static bool IsRuntimeTypeHandleUtf8Name(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "GetUtf8Name"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.Handle.IsNil || method.PInvoke is not null
            || method.ImplAttributes != System.Reflection.MethodImplAttributes.IL)
            return false;
        if (!IsRuntimeTypeHandleUtf8NameSignature(method.Module.Reader.GetBlobReader(
            method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Class,
                Class: { FullName: "System.MdUtf8String", IsValueType: true } result }
            && result.Module == method.Module
            && signature.ParameterTypes is [{ Kind: TypeKind.Class,
                Class: { FullName: "System.RuntimeType", IsValueType: false } type }]
            && type.Module == method.Module;
    }

    internal static bool IsRuntimeTypeHandleUtf8NameSignature(BlobReader blob) =>
        blob.RemainingBytes >= 6 && blob.ReadByte() == 0 && blob.ReadByte() == 1
        && blob.ReadByte() == 0x11 && blob.TryReadCompressedInteger(out int result)
        && result > 0 && (result >> 2) != 0 && (result & 3) != 3
        && blob.RemainingBytes >= 2 && blob.ReadByte() == 0x12
        && blob.TryReadCompressedInteger(out int type) && type > 0
        && (type >> 2) != 0 && (type & 3) != 3 && blob.RemainingBytes == 0;

    internal static bool IsRuntimeTypeHandleContainsGenericVariablesStatic(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "ContainsGenericVariables"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva != 0 || method.Handle.IsNil || method.PInvoke is not null
            || method.ImplAttributes != System.Reflection.MethodImplAttributes.InternalCall)
            return false;
        if (!IsRuntimeTypeHandleContainsGenericVariablesStaticSignature(method.Module.Reader.GetBlobReader(
            method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
            && signature.ParameterTypes is [{ Kind: TypeKind.Class,
                Class: { FullName: "System.RuntimeType", IsValueType: false } type }]
            && type.Module == method.Module;
    }

    internal static bool IsRuntimeTypeHandleContainsGenericVariablesStaticSignature(BlobReader blob) =>
        blob.RemainingBytes >= 5 && blob.ReadByte() == 0 && blob.ReadByte() == 1
        && blob.ReadByte() == 0x02 && blob.ReadByte() == 0x12
        && blob.TryReadCompressedInteger(out int type) && type > 0
        && (type >> 2) != 0 && (type & 3) != 3 && blob.RemainingBytes == 0;

    // Generic-variable queries use native type structure after managed handle validation.
    internal static bool IsRuntimeTypeHandleContainsGenericVariables(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "ContainsGenericVariables"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean };
    }

    // Constraint payloads use native formal metadata, not CoreCLR type variables.
    internal static bool IsRuntimeTypeHandleConstraints(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "GetConstraints"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.SZArray, Element: { Kind: TypeKind.Class, Class: { FullName: "System.Type" } element } }
            && element.Module == method.Module;
    }

    // RuntimeType is sealed, but its native Type header has no CoreCLR virtual slots.
    internal static bool IsRuntimeTypeMakeCompound(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name is not ("MakePointerType" or "MakeByRefType")
            || method.Attributes != (System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.Type" } result }
            && result.Module == method.Module;
    }

    // Compound types share native interned identities after managed handle validation.
    internal static bool IsRuntimeTypeHandleMakeCompound(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle"
            || method.Name is not ("MakePointer" or "MakeByRef")
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } result }
            && result.Module == method.Module;
    }

    // Array wrappers use the existing native AOT policy after checked-handle validation.
    internal static bool IsRuntimeTypeHandleMakeArray(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle"
            || method.Name is not ("MakeSZArray" or "MakeArray")
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } result }
            && result.Module == method.Module
            && (method.Name == "MakeSZArray" ? signature.ParameterTypes.Length == 0
                : signature.ParameterTypes is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 }]);
    }

    // Keep the real rank guard while avoiding absent CoreCLR virtual slots.
    internal static bool IsRuntimeTypeMakeArray(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "MakeArrayType"
            || method.Attributes != (System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.Type" } result }
            && result.Module == method.Module
            && (signature.ParameterTypes.Length == 0
                || signature.ParameterTypes is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 }]);
    }

    internal static bool IsRuntimeTypeGenericParameterPosition(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "get_GenericParameterPosition"
            || method.Attributes != (System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig | System.Reflection.MethodAttributes.SpecialName)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 };
    }

    internal static bool IsRuntimeTypeHandleFields(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "GetFields"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.Handle.IsNil || method.PInvoke is not null
            || method.ImplAttributes != System.Reflection.MethodImplAttributes.IL)
            return false;
        if (!IsRuntimeTypeHandleFieldsSignature(method.Module.Reader.GetBlobReader(
            method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
            && signature.ParameterTypes is [
                { Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType", IsValueType: false } type },
                var buffer, { Kind: TypeKind.ByRef, Element: { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 } }]
            && type.Module == method.Module && IsRuntimeTypeFieldsSpan(buffer, method.Module);
    }

    internal static bool IsRuntimeTypeFieldsSpan(TypeDesc type, Module module)
    {
        if (type is not { Kind: TypeKind.Class, Class: { IsValueType: true, IsByRefLike: true } span }
            || span.Module != module || span.Handle.IsNil
            || span.Context.TypeArgs is not [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.IntPtr }])
            return false;
        var reader = module.Reader;
        var definition = reader.GetTypeDefinition(span.Handle);
        return definition.GetDeclaringType().IsNil
            && reader.StringComparer.Equals(definition.Namespace, "System")
            && reader.StringComparer.Equals(definition.Name, "Span`1");
    }

    internal static bool IsRuntimeTypeHandleFieldsSignature(BlobReader blob) =>
        blob.RemainingBytes >= 12 && blob.ReadByte() == 0 && blob.ReadByte() == 3
        && blob.ReadByte() == 0x02 && blob.ReadByte() == 0x12
        && blob.TryReadCompressedInteger(out int type) && type > 0 && (type >> 2) != 0 && (type & 3) != 3
        && blob.RemainingBytes >= 7 && blob.ReadByte() == 0x15 && blob.ReadByte() == 0x11
        && blob.TryReadCompressedInteger(out int span) && span > 0 && (span >> 2) != 0 && (span & 3) != 3
        && blob.RemainingBytes == 4 && blob.ReadByte() == 1 && blob.ReadByte() == 0x18
        && blob.ReadByte() == 0x10 && blob.ReadByte() == 0x08;

    internal static bool IsRuntimeTypeHandleFunctionPointerArguments(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "GetArgumentTypesFromFunctionPointer"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.Handle.IsNil || method.PInvoke is not null
            || method.ImplAttributes != System.Reflection.MethodImplAttributes.IL)
            return false;
        if (!IsRuntimeTypeHandleFunctionPointerArgumentsSignature(method.Module.Reader.GetBlobReader(
            method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.SZArray, Element: { Kind: TypeKind.Class,
                Class: { FullName: "System.Type", IsValueType: false } element } }
            && element.Module == method.Module
            && signature.ParameterTypes is [{ Kind: TypeKind.Class,
                Class: { FullName: "System.RuntimeType", IsValueType: false } type }]
            && type.Module == method.Module;
    }

    internal static bool IsRuntimeTypeHandleFunctionPointerArgumentsSignature(BlobReader blob) =>
        blob.RemainingBytes >= 7 && blob.ReadByte() == 0 && blob.ReadByte() == 1
        && blob.ReadByte() == 0x1d && blob.ReadByte() == 0x12
        && blob.TryReadCompressedInteger(out int result) && result > 0
        && (result >> 2) != 0 && (result & 3) != 3
        && blob.RemainingBytes >= 2 && blob.ReadByte() == 0x12
        && blob.TryReadCompressedInteger(out int parameter) && parameter > 0
        && (parameter >> 2) != 0 && (parameter & 3) != 3 && blob.RemainingBytes == 0;

    internal static bool IsRuntimeTypeHandleInterfaces(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "GetInterfaces"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.Handle.IsNil || method.PInvoke is not null
            || method.ImplAttributes != System.Reflection.MethodImplAttributes.IL)
            return false;
        if (!IsRuntimeTypeHandleInterfacesSignature(method.Module.Reader.GetBlobReader(
            method.Module.Reader.GetMethodDefinition(method.Handle).Signature)))
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.SZArray, Element: { Kind: TypeKind.Class,
                Class: { FullName: "System.Type", IsValueType: false } element } }
            && element.Module == method.Module
            && signature.ParameterTypes is [{ Kind: TypeKind.Class,
                Class: { FullName: "System.RuntimeType", IsValueType: false } type }]
            && type.Module == method.Module;
    }

    internal static bool IsRuntimeTypeHandleInterfacesSignature(BlobReader blob) =>
        blob.RemainingBytes >= 7 && blob.ReadByte() == 0 && blob.ReadByte() == 1
        && blob.ReadByte() == 0x1d && blob.ReadByte() == 0x12
        && blob.TryReadCompressedInteger(out int result) && result > 0
        && (result >> 2) != 0 && (result & 3) != 3
        && blob.RemainingBytes >= 2 && blob.ReadByte() == 0x12
        && blob.TryReadCompressedInteger(out int parameter) && parameter > 0
        && (parameter >> 2) != 0 && (parameter & 3) != 3 && blob.RemainingBytes == 0;

    // The managed wrappers differ in array identity, not argument materialization.
    internal static bool IsRuntimeTypeHandleInstantiation(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle"
            || method.Name is not ("GetInstantiationInternal" or "GetInstantiationPublic")
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.SZArray, Element: { Kind: TypeKind.Class, Class: { } element } }
            && element.Module == method.Module
            && element.FullName == (method.Name == "GetInstantiationInternal" ? "System.RuntimeType" : "System.Type");
    }

    // The retained override uses native array metadata, not CoreCLR virtual slots.
    internal static bool IsRuntimeTypeArrayRank(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "GetArrayRank"
            || method.Attributes != (System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 };
    }

    // The direct and replayed calls on already intrinsic-mapped primitive value types
    // return the same code as the static type classification, without reading the value.
    internal static PrimitiveTypeCode? PrimitiveGetTypeCodeOwner(string? owner) =>
        owner is not null && IsIntrinsicType(owner)
        && CoreIntrinsicTypeMaps.WellKnownPrimitiveCode(owner) is { } code
        && code is >= PrimitiveTypeCode.Boolean and <= PrimitiveTypeCode.Double ? code : null;

    internal static PrimitiveTypeCode? PrimitiveGetTypeCodeReceiver(MethodInfo method)
    {
        var owner = method.DeclaringClass;
        if (method.Name != "GetTypeCode" || PrimitiveGetTypeCodeOwner(owner.FullName) is not { } primitive
            || !IsScalarNumericLeafOwner(owner) || !owner.IsSealed || method.Module != owner.Module
            || method.Handle.IsNil || method.IsSynthetic || method.Rva == 0 || method.PInvoke is not null
            || method.Context.TypeArgs.Length != 0 || method.Context.MethodArgs.Length != 0
            || method.Attributes != (System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Final
                | System.Reflection.MethodAttributes.Virtual | System.Reflection.MethodAttributes.HideBySig
                | System.Reflection.MethodAttributes.NewSlot)
            || method.ImplAttributes != System.Reflection.MethodImplAttributes.IL)
            return null;
        var reader = method.Module.Reader;
        var definition = reader.GetMethodDefinition(method.Handle);
        return definition.GetDeclaringType() == owner.Handle && definition.RelativeVirtualAddress == method.Rva
            && IsPrimitiveGetTypeCodeSignature(method.Module, method.Signature, reader.GetBlobReader(definition.Signature))
            ? primitive : null;
    }

    internal static bool IsPrimitiveGetTypeCodeSignature(Module core, MethodSignature<TypeDesc> signature, BlobReader blob) =>
        signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
        && signature.ParameterTypes.Length == 0
        && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.TypeCode", IsEnum: true,
            EnumUnderlying: PrimitiveTypeCode.Int32, Handle.IsNil: false } result }
        && result.Module == core
        && blob.RemainingBytes >= 4 && blob.ReadByte() == 0x20 && blob.ReadByte() == 0
        && blob.ReadByte() == 0x11 && blob.TryReadCompressedInteger(out int token)
        && (token >> 2) != 0 && (token & 3) <= 1 && blob.RemainingBytes == 0;

    // Native type classification does not use CoreCLR's RuntimeTypeCache.
    internal static bool IsRuntimeTypeTypeCode(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "GetTypeCodeImpl"
            || method.Attributes != (System.Reflection.MethodAttributes.Family | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.Handle.IsNil || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        var blob = method.Module.Reader.GetBlobReader(method.Module.Reader.GetMethodDefinition(method.Handle).Signature);
        if (blob.RemainingBytes < 4 || blob.ReadByte() != 0x20 || blob.ReadByte() != 0
            || blob.ReadByte() != 0x11)
            return false;
        blob.ReadCompressedInteger();
        return blob.RemainingBytes == 0
            && signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.TypeCode", IsEnum: true,
                EnumUnderlying: PrimitiveTypeCode.Int32 } result }
            && result.Module == method.Module;
    }

    // Runtime Types use the shared native relation, not CoreCLR handles or cast caches.
    internal static bool IsRuntimeTypeAssignableFrom(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "IsAssignableFrom"
            || method.Attributes != (System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        var blob = method.Module.Reader.GetBlobReader(method.Module.Reader.GetMethodDefinition(method.Handle).Signature);
        if (blob.RemainingBytes < 5 || blob.ReadByte() != 0x20 || blob.ReadByte() != 1
            || blob.ReadByte() != (byte)SignatureTypeCode.Boolean || blob.ReadByte() != 0x12)
            return false;
        blob.ReadCompressedInteger();
        return blob.RemainingBytes == 0
            && signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.Type" } argument }]
            && argument.Module == method.Module;
    }

    // The public override uses native AOT reflection, not CoreCLR's type loader.
    internal static bool IsRuntimeTypeMakeGenericType(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "MakeGenericType"
            || method.Attributes != (System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.Type" } result }
            && result.Module == method.Module
            && signature.ParameterTypes is [{ Kind: TypeKind.SZArray, Element: { Kind: TypeKind.Class, Class: { FullName: "System.Type" } element } }]
            && element.Module == method.Module;
    }

    // These managed siblings enter CoreCLR's instantiating loader after handle validation.
    internal static bool IsRuntimeTypeHandleInstantiate(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "Instantiate"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        if (signature.Header.RawValue != 0x20 || signature.GenericParameterCount != 0
            || signature.ReturnType is not { Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } result }
            || result.Module != method.Module || signature.ParameterTypes.Length != 1)
            return false;
        return signature.ParameterTypes[0] is { Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } scalar }
                && scalar.Module == method.Module
            || signature.ParameterTypes[0] is { Kind: TypeKind.SZArray, Element: { Kind: TypeKind.Class, Class: { FullName: "System.Type" } element } }
                && element.Module == method.Module;
    }

    // RuntimeType's public owner query uses native formal metadata, not its CoreCLR fields.
    internal static bool IsRuntimeTypeDeclaringMethod(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeType" || !method.DeclaringClass.IsSealed
            || method.Name != "get_DeclaringMethod"
            || method.Attributes != (System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual
                | System.Reflection.MethodAttributes.HideBySig | System.Reflection.MethodAttributes.SpecialName)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.Reflection.MethodBase" } result }
            && result.Module == method.Module;
    }

    // IRuntimeMethodInfo carries a CoreCLR MethodDesc, not a native reflection member row.
    internal static bool IsCoreClrDeclaringMethodBridge(MethodInfo method)
    {
        if (method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "GetDeclaringMethodForGenericParameter"
            || method.Attributes != (System.Reflection.MethodAttributes.Assembly | System.Reflection.MethodAttributes.Static
                | System.Reflection.MethodAttributes.HideBySig)
            || method.Rva == 0 || method.PInvoke is not null
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
            && parameter.Module == method.Module
            && signature.ReturnType is { Kind: TypeKind.Class, Class: { FullName: "System.IRuntimeMethodInfo" } result }
            && result.Module == method.Module;
    }

    // This managed bridge consumes CoreCLR private method contexts, not native reflection rows.
    internal static bool IsCoreClrConstraintCheck(MethodInfo method)
    {
        if (method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.FullName != "System.RuntimeTypeHandle"
            || method.Name != "SatisfiesConstraints"
            || (method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask)
                != System.Reflection.MethodAttributes.Assembly
            || !method.IsStatic || method.Rva == 0 || method.PInvoke is not null
            || (method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
            && signature.ParameterTypes.Length == 4
            && IsCoreLibMethodDescType(signature.ParameterTypes[0], "System.RuntimeType")
            && IsCoreLibMethodDescType(signature.ParameterTypes[1], "System.RuntimeType")
            && IsCoreLibMethodDescType(signature.ParameterTypes[2], "System.Reflection.RuntimeMethodInfo")
            && IsCoreLibMethodDescType(signature.ParameterTypes[3], "System.RuntimeType");
    }

    // FieldDesc context checks compare CoreCLR canonical MethodTables, not native Type identities.
    internal static bool IsCoreClrCanonicalTypeComparison(MethodInfo method)
    {
        if (method.DeclaringClass.FullName != "System.RuntimeTypeHandle"
            || method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.Name != "CompareCanonicalHandles"
            || (method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask)
                != System.Reflection.MethodAttributes.Assembly
            || !method.IsStatic || method.Rva != 0 || method.PInvoke is not null
            || (method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall))
                != System.Reflection.MethodImplAttributes.InternalCall)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
            && signature.ParameterTypes.Length == 2
            && IsCoreLibMethodDescType(signature.ParameterTypes[0], "System.RuntimeType")
            && IsCoreLibMethodDescType(signature.ParameterTypes[1], "System.RuntimeType");
    }

    // Native reflection reads decoded metadata; it does not construct CoreCLR Signature blobs.
    internal static bool IsCoreClrSignatureBlobParser(MethodInfo method)
    {
        if (method.DeclaringClass.FullName != "System.Signature"
            || method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.Name is not ("GetParameterOffsetInternal" or "GetTypeParameterOffsetInternal"
                or "GetCallingConventionFromFunctionPointerAtOffsetInternal")
            || !method.IsPrivate || !method.IsStatic || method.Rva != 0 || method.PInvoke is not null
            || (method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall))
                != System.Reflection.MethodImplAttributes.InternalCall)
            return false;
        var signature = method.Signature;
        if (signature.Header.RawValue != 0 || signature.GenericParameterCount != 0
            || signature.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 }
            || signature.ParameterTypes.Length != (method.Name == "GetTypeParameterOffsetInternal" ? 4 : 3)
            || signature.ParameterTypes[0] is not { Kind: TypeKind.Pointer, Element.IsVoid: true })
            return false;
        for (int i = 1; i < signature.ParameterTypes.Length; i++)
            if (signature.ParameterTypes[i] is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 })
                return false;
        return true;
    }

    private static bool IsCoreClrMethodTablePointer(TypeDesc type) =>
        type is { Kind: TypeKind.Pointer, Element: { } element }
            && IsCoreLibMethodDescType(element, "System.Runtime.CompilerServices.MethodTable");

    private static bool IsCoreLibMethodDescType(TypeDesc type, string name) =>
        type is { Kind: TypeKind.Class, Class.Module.AssemblyName: "System.Private.CoreLib" }
            && type.Class.FullName == name;

    // These leaves enumerate CoreCLR MethodDesc handles, not native reflection rows.
    internal static bool IsCoreClrIntroducedMethodEnumeration(MethodInfo method)
    {
        if (method.DeclaringClass.FullName != "System.RuntimeTypeHandle"
            || method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.Name is not ("GetFirstIntroducedMethod" or "GetNextIntroducedMethod")
            || !method.IsPrivate || !method.IsStatic || method.Rva != 0
            || (method.ImplAttributes & System.Reflection.MethodImplAttributes.InternalCall) == 0)
            return false;
        var signature = method.Signature;
        if (signature.GenericParameterCount != 0 || signature.ParameterTypes.Length != 1)
            return false;
        if (method.Name == "GetFirstIntroducedMethod")
            return signature.ReturnType is { Kind: TypeKind.Class, Class: {
                    FullName: "System.RuntimeMethodHandleInternal", Module.AssemblyName: "System.Private.CoreLib" } }
                && signature.ParameterTypes[0] is { Kind: TypeKind.Class, Class: {
                    FullName: "System.RuntimeType", Module.AssemblyName: "System.Private.CoreLib" } };
        return signature.ReturnType.IsVoid
            && signature.ParameterTypes[0] is { Kind: TypeKind.ByRef, Element: {
                Kind: TypeKind.Class, Class: { FullName: "System.RuntimeMethodHandleInternal",
                    Module.AssemblyName: "System.Private.CoreLib" } } };
    }

    internal static bool IsCoreClrJitCounter(MethodInfo method)
    {
        if (method.DeclaringClass.FullName != "System.Runtime.JitInfo"
            || method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || method.Name is not ("GetCompiledMethodCount" or "GetCompiledILBytes" or "GetCompilationTimeInTicks")
            || !(method.Name == "GetCompilationTimeInTicks" ? method.IsPrivate : method.IsPublic)
            || !method.IsStatic || method.Rva != 0 || method.Handle.IsNil
            || (method.ImplAttributes & System.Reflection.MethodImplAttributes.InternalCall) == 0)
            return false;
        // The raw static int64(bool) blob; decoding here would mutate the model.
        var reader = method.Module.Reader;
        var blob = reader.GetBlobReader(reader.GetMethodDefinition(method.Handle).Signature);
        return blob.RemainingBytes == 4 && blob.ReadByte() == 0 && blob.ReadByte() == 1
            && blob.ReadByte() == (byte)SignatureTypeCode.Int64 && blob.ReadByte() == (byte)SignatureTypeCode.Boolean;
    }

    // This is CoreCLR's native-worker callback, not a managed finalizer API.
    // Match only its input declaration; neighboring GC methods keep their own routes.
    internal static bool IsCoreClrFinalizerWorker(MethodInfo method)
    {
        if (method.DeclaringClass.FullName != "System.GC" || method.Name != "RunFinalizers"
            || method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || !method.IsPrivate || !method.IsStatic)
            return false;
        var signature = method.Signature;
        return signature.GenericParameterCount == 0 && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.UInt32 };
    }

    // Public GetTotalMemory(bool) keeps its stabilization loop over this native query.
    internal static bool IsCoreClrGcMemoryQuery(MethodInfo method)
    {
        if (method.DeclaringClass.FullName != "System.GC" || method.Name != "GetTotalMemory"
            || method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || !method.IsPrivate || !method.IsStatic)
            return false;
        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.ParameterTypes.Length == 0
            && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int64 };
    }

    // Keep the public GCSettings setters' enum validation in CoreLib.
    internal static bool IsCoreClrGcSettingsLeaf(MethodInfo method)
    {
        if (method.DeclaringClass.FullName != "System.Runtime.GCSettings"
            || method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || !method.IsStatic || method.Rva != 0)
            return false;
        var signature = method.Signature;
        if (signature.Header.RawValue != 0 || signature.GenericParameterCount != 0)
            return false;
        return method.Name switch
        {
            "get_IsServerGC" => method.IsPublic && signature.ParameterTypes.Length == 0
                && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean },
            "GetGCLatencyMode" => method.IsPrivate && signature.ParameterTypes.Length == 0
                && IsGcSettingsEnum(signature.ReturnType, "System.Runtime.GCLatencyMode"),
            "SetGCLatencyMode" => method.IsPrivate && signature.ParameterTypes.Length == 1
                && IsGcSettingsEnum(signature.ParameterTypes[0], "System.Runtime.GCLatencyMode")
                && signature.ReturnType.Class is { Name: "SetLatencyModeStatus", IsEnum: true,
                    EnumUnderlying: PrimitiveTypeCode.Int32 } status && status.Module == method.Module
                && method.Module.Reader.GetTypeDefinition(status.Handle).GetDeclaringType() == method.DeclaringClass.Handle,
            "GetLOHCompactionMode" => method.IsPrivate && signature.ParameterTypes.Length == 0
                && IsGcSettingsEnum(signature.ReturnType, "System.Runtime.GCLargeObjectHeapCompactionMode"),
            "SetLOHCompactionMode" => method.IsPrivate && signature.ParameterTypes.Length == 1
                && IsGcSettingsEnum(signature.ParameterTypes[0], "System.Runtime.GCLargeObjectHeapCompactionMode")
                && signature.ReturnType.IsVoid,
            _ => false,
        };
    }

    private static bool IsGcSettingsEnum(TypeDesc type, string name) =>
        type.Class is { IsEnum: true, Module.AssemblyName: "System.Private.CoreLib" } cls
        && cls.FullName == name && cls.EnumUnderlying == PrimitiveTypeCode.Int32;

    /// <summary>EventSource.IsEnabled() folds to false, so the framework's
    /// `if (Log.IsEnabled()) Log.Event(…)` guards go dead and the EventSource
    /// manifest/finalizer cascade stays out of the tree. Only the bool-returning
    /// overloads: the sig read sits behind the gates.</summary>
    public static readonly MethodDefIntercept MdEventSourceIsEnabled = new(
        InterceptCutKind.Cut, InterceptEmitArm.EventSourceNoOp,
        typeGate: "System.Diagnostics.Tracing.EventSource", nameGate: "IsEnabled",
        extra: static mi => mi.Signature.ReturnType is
            { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean });

    /// <summary>Framework tracing bodies always stay cut. A direct call either
    /// uses the no-listener lowering or refuses an unsupported member.</summary>
    public static readonly MethodDefIntercept MdFrameworkEventSourceProvider = new(
        InterceptCutKind.Cut, InterceptEmitArm.EventSourceNoOp,
        extra: static mi => Compilation.IsFrameworkEventSourceProvider(mi.DeclaringClass));

    /// <summary>For a member matched by the no-listener arm, whether that arm
    /// can supply a callable body. The correlation GUID and PLINQ query ID compute
    /// real values even without a listener and have no valid zero substitute.</summary>
    internal static bool CanReplayFrameworkEventSourceNoOp(MethodInfo method)
    {
        var result = method.Signature.ReturnType;
        return result.IsVoid
            || result.Kind is not (TypeKind.ByRef or TypeKind.Pointer or TypeKind.GenericVar)
            && (method.DeclaringClass.FullName, method.Name) is not
                (("System.Linq.Parallel.PlinqEtwProvider", "NextQueryId")
                or ("System.Threading.Tasks.TplEventSource", "CreateGuidForTaskID"));
    }

    /// <summary>Regex.Compile folds to a dead null RegexRunnerFactory (its
    /// dynamic-code guard is const-folded false — the IL2CPP/NativeAOT posture),
    /// keeping RegexCompiler and the Reflection.Emit closure out of the tree.</summary>
    public static readonly MethodDefIntercept MdRegexCompileFold = new(
        InterceptCutKind.Cut, InterceptEmitArm.RegexCompileFold,
        typeGate: "System.Text.RegularExpressions.Regex", nameGate: "Compile",
        extra: static mi => mi.IsStatic);

    /// <summary>Const-folded capability getters (<see cref="ConstFoldedGetter"/>):
    /// the call site pushes the constant, so the edge must not exist.</summary>
    public static readonly MethodDefIntercept MdConstFoldedGetter = new(
        InterceptCutKind.Cut, InterceptEmitArm.ConstFoldedGetter,
        extra: static mi => ConstFoldedGetterValue(mi) is not null);

    /// <summary>Const-folded string-returning calls
    /// (<see cref="ConstFoldedStringCall"/>): the call site pushes the constant, so the
    /// edge must not exist. Both members are Windows-CoreLib TimeZoneInfo internals whose
    /// real bodies walk into User32.LoadString and CultureInfo.Parent — the globalization
    /// carve-out — and neither can be closed by admitting the module: the fold IS what
    /// invariant-globalization .NET answers. No TypeGate, matching MdConstFoldedGetter:
    /// the member set lives in the table, and a gate naming one type would become a lie
    /// the moment the table holds two.</summary>
    public static readonly MethodDefIntercept MdConstFoldedStringCall = new(
        InterceptCutKind.Cut, InterceptEmitArm.ConstFoldedStringCall,
        extra: static mi => mi.IsStatic
            && IsConstFoldedStringCallName(mi.Name)
            && ConstFoldedStringCall(mi.DeclaringClass.FullName, mi.Name) is not null);

    /// <summary>SerializationInfo.ThrowIfDeserializationInProgress is a no-op —
    /// no BinaryFormatter deserialization ever runs in a dn2cpp binary, and the
    /// real body pulls AsyncLocal&lt;bool&gt; → ExecutionContext.GetLocalValue →
    /// Thread internals.</summary>
    public static readonly MethodDefIntercept MdDeserializationGuard = new(
        InterceptCutKind.Cut, InterceptEmitArm.DeserializationGuardNoOp,
        typeGate: "System.Runtime.Serialization.SerializationInfo",
        nameGate: "ThrowIfDeserializationInProgress");

    /// <summary>The System.Environment overloads a dn2cpp_env_* helper models
    /// (<see cref="LoweredEnvMember"/>). The TypeGate duplicates the predicate's
    /// TYPE test on purpose: it keeps every non-Environment token from paying for
    /// the sig-thunk closure, and a duplicated type name cannot drift — a
    /// duplicated MEMBER SET is what can.</summary>
    public static readonly MethodDefIntercept MdEnvMember = new(
        InterceptCutKind.Cut, InterceptEmitArm.EnvIntrinsic,
        typeGate: "System.Environment",
        extra: static mi => LoweredEnvMember(mi.DeclaringClass.FullName, mi.Name, () => mi.Signature));

    // Both ResolveCallTarget and TranslateCall ask these rows; Process.Start's
    // host-only IL must never enter the self-hosted transpiler's reachability graph.
    public static readonly MethodDefIntercept MdToolProcess = new(
        InterceptCutKind.Cut, InterceptEmitArm.ToolProcess,
        typeGate: "Dn2Cpp.ToolProcess", nameGate: "Run",
        extra: static mi => LoweredToolProcess(mi.Signature));

    /// <summary>WinZipAesStream's static factories: ZipArchiveEntry's only edges into
    /// AES and PBKDF2. The runtime implements none of the cipher / key-derivation
    /// imports behind them, so an admitted body ends in an undefined symbol at C++ link
    /// time; the cut refuses where the BCL's own browser guard does. GetSaltSize stays
    /// real IL — central directory parsing calls it for an AES entry nobody opens.</summary>
    public static readonly MethodDefIntercept MdAbsentWinZipAes = new(
        InterceptCutKind.Cut, InterceptEmitArm.AbsentWinZipAesThrow,
        typeGate: "System.IO.Compression.WinZipAesStream",
        extra: static mi => mi.IsStatic && mi.Name is "CreateKey" or "Create" or "CreateAsync"
            && mi.DeclaringClass.Module.AssemblyName == "System.IO.Compression");

    private static bool LoweredToolProcess(MethodSignature<TypeDesc> sig) =>
        !sig.Header.IsInstance && sig.GenericParameterCount == 0
        && sig.ReturnType.Primitive == PrimitiveTypeCode.Int32
        && sig.ParameterTypes.Length == 2 && sig.ParameterTypes[0].IsString
        && sig.ParameterTypes[1] is { Kind: TypeKind.SZArray, Element: { } element }
        && element.IsString;

    /// <summary>The sub-word integers' ToString/Parse/TryParse/TryFormat and every scalar
    /// primitive's two CompareTo overloads and integer DivRem
    /// (<see cref="IsInlineLoweredPrimitiveMember"/>), lowered inline at every
    /// call site so the System.Number format/parse cascade stays out of the
    /// tree.</summary>
    public static readonly MethodDefIntercept MdInlinePrimitive = new(
        InterceptCutKind.Cut, InterceptEmitArm.InlinePrimitive,
        extra: static mi => IsInlineLoweredPrimitiveMember(mi.DeclaringClass.FullName, mi.Name));

    /// <summary>A non-floating primitive value type's <c>Equals(object)</c>
    /// (<see cref="LoweredPrimitiveEqualsObject"/>), lowered inline without admitting
    /// the typed <c>Equals(T)</c> sibling.</summary>
    public static readonly MethodDefIntercept MdPrimitiveEqualsObject = new(
        InterceptCutKind.Cut, InterceptEmitArm.InlinePrimitive,
        nameGate: "Equals",
        extra: static mi => LoweredPrimitiveEqualsObject(
            mi.DeclaringClass.FullName, mi.Name, () => mi.Signature));

    /// <summary>System.Collections.Comparer.Compare(object, object)
    /// (<see cref="LoweredComparerCompare"/>) — body-intercepted to
    /// dn2cpp_object_compare.</summary>
    public static readonly MethodDefIntercept MdComparerCompare = new(
        InterceptCutKind.Cut, InterceptEmitArm.ComparerCompare,
        extra: static mi => LoweredComparerCompare(mi.DeclaringClass.FullName, mi.Name));

    /// <summary>Comparer&lt;T&gt;.Default (<see cref="IsComparerDefaultGetter"/>). The real
    /// getter creates its comparer through reflection, so a call allocates the comparer
    /// class it would create (<c>Compilation.DefaultComparerClassFor</c>) instead, which
    /// can be stored and dispatched virtually.</summary>
    public static readonly MethodDefIntercept MdComparerDefault = new(
        InterceptCutKind.Cut, InterceptEmitArm.ComparerDefault,
        nameGate: "get_Default", extra: static mi => IsComparerDefaultGetter(mi));

    /// <summary>ExecutionContext.Capture overloads lower to the null "nothing to flow"
    /// encoding; their real bodies read Thread._executionContext on the intrinsic
    /// Thread model.</summary>
    public static readonly MethodDefIntercept MdExecutionContextCapture = new(
        InterceptCutKind.Cut, InterceptEmitArm.ExecutionContextCaptureNull,
        typeGate: "System.Threading.ExecutionContext", nameGate: "Capture");

    /// <summary>ExecutionContext flow is absent, so Run invokes its callback directly.</summary>
    public static readonly MethodDefIntercept MdExecutionContextRun = new(
        InterceptCutKind.Cut, InterceptEmitArm.ExecutionContextRunDirect,
        typeGate: "System.Threading.ExecutionContext",
        extra: static mi => mi.Name is "Run" or "RunInternal"
            && mi.Signature.ParameterTypes.Length == 3);

    /// <summary>SynchronizationContext's thread-slot statics — get_Current /
    /// SetSynchronizationContext read/write the per-thread runtime slot; the
    /// real bodies touch Thread._synchronizationContext on the intrinsic Thread
    /// model.</summary>
    public static readonly MethodDefIntercept MdSyncContextSlot = new(
        InterceptCutKind.Cut, InterceptEmitArm.SyncContextSlot,
        typeGate: "System.Threading.SynchronizationContext",
        extra: static mi => mi.Name is "get_Current" or "SetSynchronizationContext");

    /// <summary>The non-generic MemoryMarshal.GetArrayDataReference(Array) reached
    /// INTRA-CoreLib — Marshal.UnsafeAddrOfPinnedArrayElement and the ArrayMarshaller
    /// pinning shims call it this way, and its own body is RuntimeHelpers.GetMethodTable
    /// BaseSize pointer math with no mapping, so an uncut edge fails the transpile loudly.
    /// Same member set and lowering as <see cref="MrMemoryMarshalArrayData"/>; two rows
    /// because the two askers hold different context (a MethodInfo here, a name triple
    /// there). MemoryMarshal is not an intrinsic-mapped type, so
    /// <see cref="MdIntrinsicType"/> does not answer this token.</summary>
    public static readonly MethodDefIntercept MdMemoryMarshalArrayData = new(
        InterceptCutKind.Cut, InterceptEmitArm.IntrinsicUnderDeclType,
        typeGate: "System.Runtime.InteropServices.MemoryMarshal", nameGate: "GetArrayDataReference",
        extra: static mi => mi.Signature.GenericParameterCount == 0);

    /// <summary>The owned non-generic StructureToPtr body uses the same native copy
    /// as its MemberRef call. Retention and address-taking replay this row rather
    /// than reviving the CoreCLR MethodTable and marshalling-stub implementation.</summary>
    public static readonly MethodDefIntercept MdMarshalStructureToPtr = new(
        InterceptCutKind.Cut, InterceptEmitArm.IntrinsicUnderDeclType,
        typeGate: "System.Runtime.InteropServices.Marshal", nameGate: "StructureToPtr",
        extra: static mi => IsMarshalStructureToPtr(mi));

    /// <summary>A member of an intrinsic-mapped type
    /// (<see cref="IsIntrinsicType"/>): emitted inline, never transpiled, so an
    /// intra-assembly call into one is not a reachability edge.</summary>
    public static readonly MethodDefIntercept MdIntrinsicType = new(
        InterceptCutKind.Cut, InterceptEmitArm.IntrinsicDispatch,
        extra: static mi => IsIntrinsicType(mi.DeclaringClass.FullName)
            && !IsCoreClrTypeCollectibilityImport(mi) && !IsWaitHandleRawWaitImport(mi));

    /// <summary>Every static member of a CoreLib platform-ISA facade
    /// (<c>Sse2</c>, <c>Lzcnt.X64</c>, <c>AdvSimd.Arm64</c>, <c>PackedSimd</c>, …): the
    /// whole type is the member set, so the predicate is the <c>ClassInfo.PlatformIsa</c>
    /// stamp — a precomputed field, read without a decode, so the row stays pure. Nested
    /// facades have a bare <c>FullName</c> (<c>X64</c>), which is why no name gate can
    /// express this set. The MemberReference arm has no MethodInfo and therefore no row:
    /// its two askers (<c>Compilation.ResolveCallTarget</c>'s MemberRef arm and the
    /// post-resolution chain of <c>MethodCompiler.TranslateCall</c>) resolve the parent
    /// TypeRef to its ClassInfo and test the same stamp, each commented with the other
    /// — the documented non-pure-predicate shape (docs/ARCHITECTURE.md §4-B).</summary>
    public static readonly MethodDefIntercept MdPlatformIsa = new(
        InterceptCutKind.Cut, InterceptEmitArm.PlatformIsa,
        extra: static mi => mi.DeclaringClass.PlatformIsa is not null);

    /// <summary>Public SafeHandle lifetime members share the runtime-owned receiver boundary
    /// in direct calls, method-group binding and selected-method identity. The real bodies
    /// remain callable for SafeFileHandle and user subclasses.</summary>
    public static readonly MethodDefIntercept MdSafeHandleLifetime = new(
        InterceptCutKind.None, InterceptEmitArm.SafeWaitHandleBase,
        typeGate: "System.Runtime.InteropServices.SafeHandle",
        extra: static mi => mi.Name is "Dispose" or "Close"
            && !mi.IsStatic && mi.Signature.ReturnType.IsVoid
            && mi.Signature.ParameterTypes.Length == 0);

    public static readonly MethodDefIntercept MdArrayCloneBinding = new(
        InterceptCutKind.None, InterceptEmitArm.ArrayCloneBinding,
        typeGate: "System.Array",
        extra: static mi => mi.Name == "Clone" && mi.IsVirtual && !mi.IsStatic
            && mi.Signature.ParameterTypes.Length == 0);

    /// <summary>Delegate.Clone class bindings select the inherited class slot without a
    /// runtime vtable; a different explicit ICloneable slot remains independent.</summary>
    public static readonly MethodDefIntercept MdDelegateCloneBinding = new(
        InterceptCutKind.None, InterceptEmitArm.DelegateCloneBinding,
        extra: static mi => IsDelegateCloneSlot(mi));

    private static bool IsDelegateCloneSlot(MethodInfo method)
    {
        if (BrDelegateClone.Matches(method.DeclaringClass.FullName, method.Name))
            return method.IsVirtual;
        if (!method.IsVirtual || !method.DeclaringClass.IsDelegate || method.VtableSlot < 0)
            return false;
        int slot = method.VtableSlot;
        for (var owner = method.DeclaringClass; owner is not null; owner = owner.BaseClass)
        {
            if (!owner.MembersReady)
                return false;
            if (slot < owner.SlotOwners.Count
                && BrDelegateClone.Matches(owner.SlotOwners[slot].DeclaringClass.FullName, owner.SlotOwners[slot].Name))
                return true;
        }
        return false;
    }

    /// <summary>Every MethodDefinition-arm row — a REGISTRY, not a chain: the
    /// order here carries no meaning, because each asker references the rows it
    /// needs at its own chain position (see <see cref="MethodDefIntercept"/> on
    /// why the two chain orders must not be unified).</summary>
    public static readonly MethodDefIntercept[] MethodDefIntercepts =
    [
        MdMemberInfoProperty,
        MdTypeAttributeFlags,
        MdRuntimePrimitive,
        MdEventSourceIsEnabled,
        MdFrameworkEventSourceProvider,
        MdRegexCompileFold,
        MdConstFoldedGetter,
        MdConstFoldedStringCall,
        MdDeserializationGuard,
        MdEnvMember,
        MdToolProcess,
        MdAbsentWinZipAes,
        MdInlinePrimitive,
        MdPrimitiveEqualsObject,
        MdComparerCompare,
        MdComparerDefault,
        MdExecutionContextCapture,
        MdExecutionContextRun,
        MdSyncContextSlot,
        MdMemoryMarshalArrayData,
        MdMarshalStructureToPtr,
        MdIntrinsicType,
        MdPlatformIsa,
        MdSafeHandleLifetime,
        MdDelegateCloneBinding,
        MdArrayCloneBinding,
    ];

    /// <summary>First row in <paramref name="rows"/> matching
    /// <paramref name="mi"/>, or -1 — for an asker whose chain segment is a
    /// contiguous run of rows in one order.</summary>
    public static int FirstMethodDefMatch(MethodDefIntercept[] rows, MethodInfo mi)
    {
        for (int i = 0; i < rows.Length; i++)
            if (rows[i].Matches(mi))
                return i;
        return -1;
    }

    /// <summary>The Cut row answering an ALREADY-RESOLVED method — the ldftn arm, which
    /// resolves its token before asking, so a MethodDefinition row answers a
    /// cross-assembly token too. Taking the address of a cut member needs the row's emit
    /// arm replayed as the body (<see cref="Compilation.NoteInterceptFtnTarget"/>): a
    /// None / BodyReplace row keeps a symbol either way and must not be answered here.</summary>
    public static bool TryFindCutRow(MethodInfo mi, out MethodDefIntercept row)
    {
        int i = FirstMethodDefMatch(MethodDefIntercepts, mi);
        if (i >= 0 && MethodDefIntercepts[i].CutKind == InterceptCutKind.Cut)
        {
            row = MethodDefIntercepts[i];
            return true;
        }
        row = default;
        return false;
    }

    // These groups stay separate because callers interleave other checks and early
    // returns. Their order controls both diagnostics and lazy signature decoding.
    internal static void ValidateVectorMathDeclarations(MethodInfo method)
    {
        ValidateVectorFloatingPointTernary(method);
        ValidateVectorLog(method);
        ValidateVectorMagnitude(method);
    }

    internal static void ValidateScalarNumericDeclarations(MethodInfo method)
    {
        ValidateScalarNumericLeaf(method);
        ValidateBinaryIntegerEndianBody(method);
        ValidatePrimitiveParseBody(method);
        ValidateDecimalBinaryBody(method);
        ValidatePrimitiveWideConversionBody(method);
    }

    internal static void ValidateVectorWrapperDeclarations(MethodInfo method)
    {
        ValidateConcreteVectorWrapper(method);
        ValidateVectorAsCallable(method);
    }

    // Only scalar leaves have a listed opaque row. OpaqueRowOf must skip the
    // other predicates without decoding their signatures.
    internal static bool IsScalarNumericManagedBody(MethodInfo method) =>
        IsScalarNumericLeaf(method) || IsUnlistedNumericBody(method);

    private static bool IsUnlistedNumericBody(MethodInfo method) =>
        IsBinaryIntegerEndianBody(method)
        || IsPrimitiveParseBody(method)
        || IsDecimalBinaryBody(method)
        || IsPrimitiveWideConversionBody(method);

    /// <summary>The callable registry. Each asker walks only the rows carrying the facet it
    /// asks about (a body kind in its mask, a binding, a reflected slot, an owner) and takes
    /// the first match, so a row is invisible to askers of facets it lacks. Where rows
    /// overlap, the narrower row precedes the broader one it refines, and binding rows keep
    /// the order of their ldvirtftn arms. The askers are <c>Compilation.Reach</c>,
    /// <c>Compilation.NoteCallableBody</c>, <c>Compilation.InvokeTarget</c>, the ldvirtftn
    /// chain, <c>MethodCompiler.Compile</c>, <c>MethodCompiler.CompileCoreIntrinsicWrapper</c>,
    /// <c>MethodCompiler.NoteFtnTargetBody</c>, the body emitter (<see cref="CompilesOwnIl"/>)
    /// and the opaque member tables (<see cref="OpaqueRowOf"/>).</summary>
    public static readonly CallableIntercept[] CallableIntercepts =
    [
        new(CallableBody.ImportForwarder, extra: IsCoreClrTypeCollectibilityImport),
        new(CallableBody.ImportForwarder, extra: IsWaitHandleRawWaitImport),

        new(CallableBody.VectorForwarder, extra: IsVectorManagedForwarder),
        new(CallableBody.VectorAsGuard, opaque: OpaqueRow.Listed, extra: IsGuardedVectorAs),
        new(CallableBody.VectorMagnitudeGuard, extra: IsVectorMagnitudeManagedGuard),
        new(CallableBody.VectorEstimateGuard, opaque: OpaqueRow.Listed, extra: IsGenericVectorEstimate),

        // Retention and reflection cannot revive CoreCLR's native GC and JIT leaves.
        new(CallableBody.CutReplay, extra: IsCoreClrGcMemoryQuery),
        new(CallableBody.CutReplay, extra: IsCoreClrFinalizerWorker),
        new(CallableBody.CutReplay, extra: IsCoreClrGcSettingsLeaf),
        new(CallableBody.CutReplay, extra: IsCoreClrJitCounter),

        // Reflection-only roots need the native wrapper, not the opaque managed body.
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, effect: CallableEffect.InvariantCompareInfoFactory,
            extra: IsInvariantCompareInfoGetter),
        new(CallableBody.LoweringWrapper, effect: CallableEffect.TaskExceptionHolder, nameGate: "AddException",
            extra: static m => IsTaskAddException(m) && IsTaskLifecycleNative(m)),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleAccessor),
        new(CallableBody.LoweringWrapper, extra: IsRuntimeTypeHandleIsSZArray),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleFunctionPointerPredicate),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleIsGenericVariable),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleGetToken),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleGetAttributes),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleHasElementType),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleIsArray),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleIsByRef),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleIsPrimitive),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleIsPointer),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleGetElementType),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleIsTypeDefinition),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleGetAssembly),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleGetModule),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleInstantiation),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleInterfaces),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsActivatorFrom),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsDefaultPrincipalAccessor),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsResourceFormatterAccessor),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsAppDomainExecuteAssembly),
        new(CallableBody.LoweringWrapper, extra: IsGen2GcCallbackRefusal),
        new(CallableBody.LoweringWrapper, extra: IsGen2GcCallbackRegister),
        new(CallableBody.TokenFreeGenericWrapper, wrapperTag: "checked Int128 integer widening",
            extra: IsInt128Checked),
        new(CallableBody.TokenFreeGenericWrapper, wrapperTag: "checked UInt128 integer widening",
            extra: IsUInt128Checked),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsDateTimeFormatInfoBoundary),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, effect: CallableEffect.TextInfoCasing,
            extra: IsTextInfoCasing),
        new(CallableBody.LoweringWrapper, CallableBinding.SealedRuntimeType, opaque: OpaqueRow.Listed,
            extra: IsTextInfoNativeMember),
        new(CallableBody.LoweringWrapper, extra: IsCultureInfoBaseConstructor),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.IntrinsicHelper, extra: IsTaskLifecycleNative),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsThreadingPrivate),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsAppContextOnProcessExit),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleFunctionPointerArguments),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleFields),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleGenericVariableIndex),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleContainsGenericVariables),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleContainsGenericVariablesStatic),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleUtf8Name),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleConstraints),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleMakeCompound),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleMakeArray),
        new(CallableBody.LoweringWrapper, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeGenericParameterPosition),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleInstantiate),
        new(CallableBody.LoweringWrapper, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeArrayRank),
        new(CallableBody.LoweringWrapper, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeEnumName),
        new(CallableBody.LoweringWrapper, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeEnumDefined),
        new(CallableBody.LoweringWrapper, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeAssignableFrom),
        new(CallableBody.LoweringWrapper, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeTypeCode),
        new(CallableBody.LoweringWrapper, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeMakeGenericType),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleConstructor),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeCacheHandleBridge),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeInterfaceCheck),
        new(CallableBody.LoweringWrapper, CallableBinding.SealedRuntimeType, opaque: OpaqueRow.Listed,
            extra: IsRuntimeNullableTypeQuery),
        new(CallableBody.LoweringWrapper, extra: IsMemberMetadataDefinitionOverride),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsCoreClrVirtualSlotCount),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsCoreClrMethodSlotLookup),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsCoreClrConstraintCheck),
        new(CallableBody.LoweringWrapper, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeDeclaringMethod),
        new(CallableBody.LoweringWrapper, opaque: OpaqueRow.Listed, extra: IsCoreClrDeclaringMethodBridge),
        new(CallableBody.LoweringWrapper,
            extra: static m => BrInvariantCompareInfoCallback.Matches(m.DeclaringClass.FullName, m.Name)),

        // The other sealed RuntimeType overrides bind their ordinary callable.
        new(CallableBody.Ordinary, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeMakeCompound),
        new(CallableBody.Ordinary, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeMakeArray),
        new(CallableBody.Ordinary, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeFunctionPointerGetter),
        new(CallableBody.Ordinary, CallableBinding.SealedRuntimeTypeIdentity, extra: IsRuntimeTypeAssemblyGetter),
        new(CallableBody.Ordinary, CallableBinding.SealedRuntimeTypeIdentity, extra: IsRuntimeTypeModuleGetter),
        new(CallableBody.Ordinary, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeGenericParameterGetter),
        new(CallableBody.Ordinary, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeMetadataTokenGetter),
        new(CallableBody.Ordinary, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeAttributeFlagsOverride),
        new(CallableBody.Ordinary, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeHasElementTypeOverride),
        new(CallableBody.Ordinary, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeIsArrayOverride),
        new(CallableBody.Ordinary, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeIsByRefOverride),
        new(CallableBody.Ordinary, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeIsPrimitiveOverride),
        new(CallableBody.Ordinary, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeIsPointerOverride),
        new(CallableBody.Ordinary, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeElementTypeOverride),
        new(CallableBody.Ordinary, CallableBinding.SealedRuntimeType, extra: IsRuntimeTypeDefinitionGetter),

        // Members bound or invoked through their own slot. The reflection rows refine the
        // managed-body row after them.
        new(CallableBody.RealBody, CallableBinding.NullableTypeQuery,
            reflectedSlot: new("&dn2cpp_type_type", NullableTypeQueryHelper), opaque: OpaqueRow.Listed,
            extra: IsNullableTypeQueryBase),
        // Dispatch selects the nullable helper, not the override.
        new(CallableBody.Ordinary, nameGate: "GetNullableUnderlyingType",
            runtimeOverride: new("System", "RuntimeType", IsRuntimeNullableTypeQuery, reachedByDispatch: false),
            extra: IsNullableTypeQueryBase),
        new(CallableBody.Ordinary,
            runtimeOverride: new("System", "RuntimeType", IsRuntimeTypeAttributeFlagsOverride),
            extra: static m => MdTypeAttributeFlags.Matches(m)),
        new(CallableBody.RealBody, CallableBinding.AttributeDataConstructor, opaque: OpaqueRow.Listed,
            extra: IsCustomAttributeDataConstructorBase),
        new(CallableBody.RealBody, CallableBinding.MemberMetadataDefinition,
            extra: IsMemberMetadataDefinitionBase),
        new(CallableBody.Ordinary, CallableBinding.VectorValueEquals, nameGate: "Equals",
            extra: static m => (IsVectorValueMethod(m) || IsVectorManagedValueMethod(m))
                && m.Signature.ParameterTypes[0].Class == m.DeclaringClass),
        new(CallableBody.Ordinary, CallableBinding.ArrayEnumerator, typeGate: "System.Array",
            nameGate: "GetEnumerator", extra: static m => m.Signature.ParameterTypes.Length == 0),
        new(CallableBody.Ordinary, CallableBinding.DefaultEqualityComparer,
            extra: IsGenericEqualityComparerMember),
        new(CallableBody.Ordinary, CallableBinding.TaskSchedulerDequeue,
            reflectedSlot: new("&dn2cpp_threadpooltaskscheduler_type", static _ => "dn2cpp_taskscheduler_default_try_dequeue"),
            extra: IsTaskSchedulerDequeue),
        new(CallableBody.Ordinary, typeGate: "System.Reflection.TypeInfo", nameGate: "IsAssignableFrom",
            reflectedSlot: new("&dn2cpp_type_type"),
            runtimeOverride: new("System", "RuntimeType", IsReflectionManagedBody), extra: IsReflectionManagedBody),
        new(CallableBody.Ordinary, reflectedSlot: new("&dn2cpp_runtime_module_type"),
            runtimeOverride: new("System.Reflection", "RuntimeModule", IsReflectionManagedBody),
            extra: IsModuleAttributeDataSlot),
        new(CallableBody.Ordinary, reflectedSlot: new("&dn2cpp_customattributedata_type"),
            runtimeOverride: new("System.Reflection", "RuntimeCustomAttributeData", IsReflectionManagedBody),
            extra: IsAttributeArgumentsSlot),
        new(CallableBody.Ordinary, reflectedSlot: new("&dn2cpp_runtime_assembly_type"),
            runtimeOverride: new("System.Reflection", "RuntimeAssembly", IsReflectionManagedBody),
            extra: IsAssemblyCollectibilitySlot),
        new(CallableBody.RealBody, CallableBinding.ReflectionManagedFallback, opaque: OpaqueRow.Listed,
            extra: IsReflectionManagedBody),

        // Other members of intrinsic-mapped types whose own IL is the body.
        new(CallableBody.RealBody, extra: IsWaitHandleTimeoutConversion),
        new(CallableBody.RealBody, opaque: OpaqueRow.Listed, extra: IsDateTimeCultureManagedBody),
        new(CallableBody.RealBody, opaque: OpaqueRow.Listed, extra: IsTextInfoTitleCaseEntry),
        new(CallableBody.RealBody, extra: IsTextInfoTitleCaseBody),
        new(CallableBody.RealBody, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeHandleCopy),
        new(CallableBody.RealBody, opaque: OpaqueRow.Listed, extra: IsRuntimeTypeIntroducedMethodsFactory),
        new(CallableBody.RealBody, opaque: OpaqueRow.Listed, extra: IsAmbiguousMatchExceptionFactory),
        new(CallableBody.RealBody, opaque: OpaqueRow.IntrinsicHelper, extra: IsInterpolationStaticHelper),
        new(CallableBody.RealBody, opaque: OpaqueRow.Listed, extra: IsScalarNumericLeaf),
        new(CallableBody.RealBody, extra: IsUnlistedNumericBody),
        new(CallableBody.RealBody, opaque: OpaqueRow.Listed, extra: IsVectorAlignmentManagedBody),
        new(CallableBody.RealBody, opaque: OpaqueRow.Listed, extra: IsConcreteVectorWrapper),
        new(CallableBody.RealBody, opaque: OpaqueRow.Listed, extra: IsResourceManagerDefaultType),
        new(CallableBody.RealBody, opaque: OpaqueRow.Listed, extra: IsPrimitiveElementHelper),
        new(CallableBody.RealBody, opaque: OpaqueRow.Listed, extra: IsStringNullTerminatedLength),
        new(CallableBody.RealBody, opaque: OpaqueRow.Listed, extra: IsSearchValuesShuffle),
        new(CallableBody.RealBody, opaque: OpaqueRow.Listed, extra: IsWaitHandleRawWaitWrapper),
        new(CallableBody.RealBody, opaque: OpaqueRow.Listed, extra: IsCancellationInvoke),
        new(CallableBody.RealBody, opaque: OpaqueRow.Listed, extra: IsKnownConstant),
        new(CallableBody.RealBody, opaque: OpaqueRow.Listed, extra: IsVectorManagedThrowHelper),
        new(CallableBody.RealBody, opaque: OpaqueRow.Listed, extra: IsMemberNotFoundExceptionFactory),
        // TaskFactory's helper table lists FromAsync, not the APM steps behind it.
        new(CallableBody.ForwardedRealBody, opaque: OpaqueRow.Listed,
            extra: static m => m.Name != "FromAsync" && IsTaskFactoryApmBody(m)),
        new(CallableBody.ForwardedRealBody, opaque: OpaqueRow.IntrinsicHelper, extra: IsTaskManagedForwarder),
        new(CallableBody.AddressedRealBody,
            extra: static m => IsArrayRealBodyMember(m.DeclaringClass.FullName, m.Name, m.Signature)),

        new(CallableBody.Ordinary, opaque: OpaqueRow.IntrinsicHelper,
            intrinsicOwner: "System.Threading.Tasks.TaskCompletionSource", extra: IsTaskCompletionTransfer),
        // Opaque owners list these members; their bodies resolve as any member's do.
        new(CallableBody.Ordinary, opaque: OpaqueRow.Listed, extra: IsMathOverflowHelper),
        new(CallableBody.Ordinary, opaque: OpaqueRow.Listed, extra: IsCoreClrIntroducedMethodEnumeration),
        new(CallableBody.Ordinary, opaque: OpaqueRow.Listed, extra: IsCoreClrCanonicalTypeComparison),
        new(CallableBody.Ordinary, opaque: OpaqueRow.Listed, extra: IsCoreClrTypeMaterialization),
        // Marshal's external call cut supplies no callable symbol for an object accessor.
        new(CallableBody.Refused, refusal: "unsupported AsAny marshalling",
            extra: Compilation.IsLegacyAsAnyMarshalAccessor),
        // A type-wide sweep may retain the declaration, but no runtime body exists.
        new(CallableBody.Ordinary, signatureOnly: true, extra: static m => m.ConstantMode == ConstantMode.ConstEval),
        new(CallableBody.Ordinary, signatureOnly: true, extra: IsRuneNonInvariantCasingBody),
        new(CallableBody.Ordinary, signatureOnly: true, extra: Compilation.IsUnsupportedEncodingRangeGetString),
        new(CallableBody.Ordinary, signatureOnly: true, extra: Compilation.IsUnsupportedFixedCStrConversion),
        new(CallableBody.Ordinary, signatureOnly: true, extra: Compilation.IsCoreLibMarshalIsPinnable),
        new(CallableBody.Ordinary, signatureOnly: true, extra: Compilation.IsCoreLibMarshalHResultQCall),
        new(CallableBody.Ordinary, signatureOnly: true, extra: Compilation.IsUnsupportedMarshalTypeIdentifier),
        new(CallableBody.Ordinary, signatureOnly: true, extra: CoreLibBinderTrace.IsTelemetryWrapper),

        // The runtime's member catalog (g_meta_members in dn2cpp_system_reflection.cpp; keep
        // the two in step).
        new(CallableBody.Ordinary, runtimeCatalog: true, typeGate: "System.Object",
            extra: static m => IsObjectMemberRowName(m.Name) || m.Name == "MemberwiseClone"),
        new(CallableBody.Ordinary, runtimeCatalog: true, typeGate: "System.ValueType",
            extra: static m => m.Name is "ToString" or "Equals" or "GetHashCode"),
        new(CallableBody.Ordinary, runtimeCatalog: true, typeGate: "System.Exception",
            extra: static m => m.Name is "ToString" or "GetType"),
        new(CallableBody.Ordinary, runtimeCatalog: true, typeGate: "System.Reflection.MethodInfo",
            nameGate: "get_GenericParameterCount"),
        new(CallableBody.Ordinary, runtimeCatalog: true, typeGate: "System.Runtime.CompilerServices.Unsafe",
            nameGate: "SizeOf"),

        // The members the runtime's named-lookup hook lists.
        new(CallableBody.Ordinary, namedRow: NamedRuntimeRow.Kept, typeGate: "System.Type",
            nameGate: "GetNullableUnderlyingType", extra: IsNullableTypeQuery),
        new(CallableBody.Ordinary, namedRow: NamedRuntimeRow.Kept, typeGate: "System.RuntimeType",
            nameGate: "GetNullableUnderlyingType", extra: IsNullableTypeQuery),
        new(CallableBody.Ordinary, namedRow: NamedRuntimeRow.Kept, typeGate: "System.Reflection.TypeInfo",
            extra: IsReflectionManagedBody),
        new(CallableBody.Ordinary, namedRow: NamedRuntimeRow.Kept, typeGate: "System.Reflection.Module",
            nameGate: "GetCustomAttributesData", extra: IsReflectionManagedBody),
        new(CallableBody.Ordinary, namedRow: NamedRuntimeRow.Kept, typeGate: "System.Reflection.RuntimeModule",
            nameGate: "GetCustomAttributesData", extra: IsReflectionManagedBody),
        new(CallableBody.Ordinary, namedRow: NamedRuntimeRow.Kept, typeGate: "System.Reflection.CustomAttributeData",
            nameGate: "get_ConstructorArguments", extra: IsReflectionManagedBody),
        new(CallableBody.Ordinary, namedRow: NamedRuntimeRow.Kept, typeGate: "System.Reflection.RuntimeCustomAttributeData",
            nameGate: "get_ConstructorArguments", extra: IsReflectionManagedBody),
        new(CallableBody.Ordinary, namedRow: NamedRuntimeRow.Kept, typeGate: "System.Threading.Tasks.TaskScheduler",
            extra: static m => IsTaskSchedulerDequeue(m) || IsTaskSchedulerExecute(m)),
        new(CallableBody.Ordinary, namedRow: NamedRuntimeRow.Retained, typeGate: "System.Threading.Tasks.TaskFactory",
            nameGate: "FromAsync", extra: static m => m.DeclaringClass.GenericArity == 0 && IsTaskFactoryApmBody(m)
                && m.Module.Reader.GetMethodDefinition(m.Handle).GetGenericParameters().Count == 0),
        new(CallableBody.Ordinary, namedRow: NamedRuntimeRow.Retained, typeGate: "System.Type",
            extra: IsMemberNotFoundExceptionFactory),
        new(CallableBody.Ordinary, namedRow: NamedRuntimeRow.Property, typeGate: "System.Reflection.Assembly",
            nameGate: "get_IsCollectible", extra: IsReflectionManagedBody),
        new(CallableBody.Ordinary, namedRow: NamedRuntimeRow.Property, typeGate: "System.Reflection.RuntimeAssembly",
            nameGate: "get_IsCollectible", extra: IsReflectionManagedBody),
    ];

    /// <summary>The wrapper kinds <c>Compilation.Reach</c> registers instead of scanning IL.</summary>
    public const CallableBody WrapperBodies = CallableBody.LoweringWrapper | CallableBody.TokenFreeGenericWrapper;

    /// <summary>The vector guards, which reach and both compile entries resolve in row order.</summary>
    public const CallableBody VectorGuardBodies =
        CallableBody.VectorAsGuard | CallableBody.VectorMagnitudeGuard | CallableBody.VectorEstimateGuard;

    /// <summary>The first row whose kind is in <paramref name="kinds"/> and that matches
    /// <paramref name="mi"/>.</summary>
    public static bool TryFindCallable(MethodInfo mi, CallableBody kinds, out CallableIntercept row)
    {
        var rows = CallableIntercepts;
        for (int i = 0; i < rows.Length; i++)
        {
            if ((rows[i].Body & kinds) != 0 && rows[i].Matches(mi))
            {
                row = rows[i];
                return true;
            }
        }
        row = default;
        return false;
    }

    public static bool HasCallableBody(MethodInfo mi, CallableBody kinds) =>
        TryFindCallable(mi, kinds, out _);

    public static CallableBody CallableBodyOf(MethodInfo mi, CallableBody kinds) =>
        TryFindCallable(mi, kinds, out var row) ? row.Body : CallableBody.None;

    /// <summary>Whether the body emitter compiles <paramref name="mi"/>'s own IL without first
    /// offering its intrinsic type's lowering.</summary>
    public static bool CompilesOwnIl(MethodInfo mi) => HasCallableBody(mi,
        CallableBody.RealBody | CallableBody.VectorForwarder | CallableBody.VectorAsGuard
        | CallableBody.VectorEstimateGuard);

    public static CallableBinding CallableBindingOf(MethodInfo mi)
    {
        var rows = CallableIntercepts;
        for (int i = 0; i < rows.Length; i++)
            if (rows[i].Binding != CallableBinding.Slot && rows[i].Matches(mi))
                return rows[i].Binding;
        return CallableBinding.Slot;
    }

    public static bool HasReflectedSlot(MethodInfo mi) => ReflectedSlotOf(mi) is not null;

    /// <summary>Whether a retention sweep keeps <paramref name="mi"/>'s signature without
    /// binding a body: no callable exists, or no call needs the body.</summary>
    public static bool RetainsSignatureOnly(MethodInfo mi)
    {
        var rows = CallableIntercepts;
        for (int i = 0; i < rows.Length; i++)
            if ((rows[i].SignatureOnly || rows[i].Body == CallableBody.Refused) && rows[i].Matches(mi))
                return true;
        return false;
    }

    /// <summary>Whether a named-runtime row names <paramref name="owner"/>, so its members are
    /// asked without decoding any other owner's.</summary>
    public static bool OwnsNamedRuntimeRows(ClassInfo owner)
    {
        var rows = CallableIntercepts;
        for (int i = 0; i < rows.Length; i++)
            if (rows[i].NamedRow != NamedRuntimeRow.None && rows[i].TypeGate == owner.FullName)
                return true;
        return false;
    }

    public static NamedRuntimeRow NamedRuntimeRowOf(MethodInfo mi)
    {
        var rows = CallableIntercepts;
        for (int i = 0; i < rows.Length; i++)
            if (rows[i].NamedRow != NamedRuntimeRow.None && rows[i].Matches(mi))
                return rows[i].NamedRow;
        return NamedRuntimeRow.None;
    }

    public static bool RuntimeCatalogAnswers(MethodInfo mi)
    {
        var rows = CallableIntercepts;
        for (int i = 0; i < rows.Length; i++)
            if (rows[i].RuntimeCatalog && rows[i].Matches(mi))
                return true;
        return false;
    }

    public static ReflectedSlot? ReflectedSlotOf(MethodInfo mi)
    {
        var rows = CallableIntercepts;
        for (int i = 0; i < rows.Length; i++)
            if (rows[i].ReflectedSlot is { } slot && rows[i].Matches(mi))
                return slot;
        return null;
    }

    /// <summary>Which opaque member tables list <paramref name="mi"/>: the first callable
    /// row carrying the facet that matches.</summary>
    public static OpaqueRow OpaqueRowOf(MethodInfo mi)
    {
        var rows = CallableIntercepts;
        for (int i = 0; i < rows.Length; i++)
            if (rows[i].Opaque != OpaqueRow.None && rows[i].Matches(mi))
                return rows[i].Opaque;
        return OpaqueRow.None;
    }

    public static RuntimeSlotOverride? RuntimeOverrideOf(MethodInfo mi)
    {
        var rows = CallableIntercepts;
        for (int i = 0; i < rows.Length; i++)
            if (rows[i].RuntimeOverride is { } found && rows[i].Matches(mi))
                return found;
        return null;
    }

    public static string? CallableIntrinsicOwner(MethodInfo mi)
    {
        var rows = CallableIntercepts;
        for (int i = 0; i < rows.Length; i++)
            if (rows[i].IntrinsicOwner is { } owner && rows[i].Matches(mi))
                return owner;
        return null;
    }

    /// <summary>The row whose lowering a direct call of <paramref name="method"/> gets,
    /// for a body its own symbol needs without a call token: an address, a delegate, a
    /// reflection invoker or a retention sweep. Exactly one out row has a specified arm on
    /// success. The binding names the resolved definition, so the rows of the token a
    /// direct call would carry answer the definition's (type, name) pair: a closed generic
    /// method asks only the MethodSpecification rows, with <paramref name="owner"/> the
    /// generic definition's full name its parent spells. A call-token row routes the call
    /// whether or not it cuts the edge, so a route-only row is replayed too; the
    /// MethodDefinition rows that do not cut bind virtual slots, which keep their own
    /// calling conventions, as imports do. A virtual member binds a MemberReference row
    /// only where its callvirt lowers through the row whatever the receiver: a cut row
    /// leaves the member's slots no body, and a runtime-owned receiver carries no slot.</summary>
    public static bool TryFindCallableRow(MethodInfo method, string owner,
        out MethodDefIntercept definition, out MemberRefIntercept reference,
        out NameKeyedIntercept specification)
    {
        definition = default;
        reference = default;
        specification = default;
        var cls = method.DeclaringClass;
        bool callable = !method.IsAbstract && !method.Handle.IsNil
            && method.PInvoke is null && Compilation.IsFrameworkAssemblyName(cls.Module.AssemblyName);
        if (method.Context.MethodArgs.Length != 0)
        {
            if (!callable || method.IsVirtual)
                return false;
            foreach (var row in MethodSpecIntercepts)
            {
                if (row.Matches(owner, method.Name))
                {
                    specification = row;
                    return true;
                }
            }
            return false;
        }
        if (TryFindCutRow(method, out definition))
            return true;
        if (!callable || cls.GenericArity != 0)
            return false;
        bool slotless = method.IsVirtual && RuntimeOwnsTypeInfo(cls);
        foreach (var row in MemberRefIntercepts)
        {
            if (row.TypeGate is not null && row.TypeGate != cls.FullName
                || row.NameGate is not null && row.NameGate != method.Name
                || method.IsVirtual && row.CutKind != InterceptCutKind.Cut && !slotless)
                continue;
            if (row.Matches(cls.FullName, method.Name, method.SignatureThunk)
                && method.Signature.GenericParameterCount == 0)
            {
                reference = row;
                return true;
            }
        }
        return false;
    }

    // ---- MemberReference-arm rows ----

    /// <summary>Runtime TypeInfo declared-member queries use the carried member
    /// tables, since runtime Type handles have no managed vtable. The MemberRef
    /// emit route leaves the real bodies reachable.</summary>
    public static readonly MemberRefIntercept MrTypeInfoDeclaredMembers = new(
        InterceptCutKind.None, InterceptEmitArm.IntrinsicUnderDeclType,
        typeGate: "System.Reflection.TypeInfo",
        extra: static (_, n, sig) => sig().Header.IsInstance && (n switch
        {
            "get_DeclaredFields" or "get_DeclaredConstructors" => sig().ParameterTypes.Length == 0,
            "GetDeclaredMethods" => sig().ParameterTypes is [{ IsString: true }],
            _ => false,
        }));

    /// <summary>MemoryExtensions.ToUpperInvariant/ToLowerInvariant over char
    /// spans (<see cref="LoweredSpanCaseFold"/> — shape-keyed; any other overload
    /// falls through and transpiles from its real body). The TypeGate duplicates
    /// the predicate's TYPE test on purpose, as on <see cref="MdEnvMember"/>: a
    /// duplicated type name cannot drift, a duplicated MEMBER SET is what
    /// can.</summary>
    public static readonly MemberRefIntercept MrSpanCaseFold = new(
        InterceptCutKind.Cut, InterceptEmitArm.SpanCaseFold,
        typeGate: "System.MemoryExtensions",
        extra: static (dt, n, sig) => LoweredSpanCaseFold(dt, n, sig));

    /// <summary>The System.IO.Path / System.IO.File overloads a dn2cpp_path_* /
    /// dn2cpp_file_* helper models (<see cref="LoweredIoMember"/> — shape-keyed;
    /// every declined overload falls through and transpiles from its real BCL
    /// body). Boolean row; the emit arm re-asks the predicate for WHICH
    /// lowering.</summary>
    public static readonly MemberRefIntercept MrIoMember = new(
        InterceptCutKind.Cut, InterceptEmitArm.IoIntrinsic,
        extra: static (dt, n, sig) => LoweredIoMember(dt, n, sig) is not null);

    /// <summary>The System.Environment overloads a dn2cpp_env_* helper models
    /// (<see cref="LoweredEnvMember"/>) — the MemberRef twin of
    /// <see cref="MdEnvMember"/>, sharing its predicate and its TypeGate
    /// rationale.</summary>
    public static readonly MemberRefIntercept MrEnvMember = new(
        InterceptCutKind.Cut, InterceptEmitArm.EnvIntrinsic,
        typeGate: "System.Environment",
        extra: static (dt, n, sig) => LoweredEnvMember(dt, n, sig));

    public static readonly MemberRefIntercept MrToolProcess = new(
        InterceptCutKind.Cut, InterceptEmitArm.ToolProcess,
        typeGate: "Dn2Cpp.ToolProcess", nameGate: "Run",
        extra: static (dt, n, sig) => LoweredToolProcess(sig()));

    /// <summary>The sub-word integers' ToString/Parse/TryParse/TryFormat and every scalar
    /// primitive's two CompareTo overloads and integer DivRem
    /// (<see cref="IsInlineLoweredPrimitiveMember"/>) — the MemberRef twin of
    /// <see cref="MdInlinePrimitive"/>.</summary>
    public static readonly MemberRefIntercept MrInlinePrimitive = new(
        InterceptCutKind.Cut, InterceptEmitArm.InlinePrimitive,
        extra: static (dt, n, _) => IsInlineLoweredPrimitiveMember(dt, n));

    /// <summary>A non-floating primitive value type's <c>Equals(object)</c>
    /// (<see cref="LoweredPrimitiveEqualsObject"/>) — the MemberRef twin of
    /// <see cref="MdPrimitiveEqualsObject"/>.</summary>
    public static readonly MemberRefIntercept MrPrimitiveEqualsObject = new(
        InterceptCutKind.Cut, InterceptEmitArm.InlinePrimitive,
        nameGate: "Equals",
        extra: static (dt, n, sig) => LoweredPrimitiveEqualsObject(dt, n, sig));

    /// <summary>System.Collections.Comparer.Compare(object, object)
    /// (<see cref="LoweredComparerCompare"/>) — the MemberRef twin of
    /// <see cref="MdComparerCompare"/>.</summary>
    public static readonly MemberRefIntercept MrComparerCompare = new(
        InterceptCutKind.Cut, InterceptEmitArm.ComparerCompare,
        extra: static (dt, n, _) => LoweredComparerCompare(dt, n));

    /// <summary>The WIDE integer primitives' TryFormat (the span-write formatter) — the
    /// belt to the intrinsic-type braces, keeping the System.Number.TryFormat* cascade out
    /// of the tree.
    ///
    /// <para>Its four names are the eight of <see cref="LoweredIntegerTryFormat"/> minus the
    /// four sub-words of <see cref="MrInlinePrimitive"/>, written out rather than derived as
    /// that difference on purpose: the derivation would only hold while the sub-word row is
    /// asked FIRST on both askers, which would make a chain ORDER load-bearing for
    /// correctness — exactly the coupling the registry removes by letting each asker
    /// reference rows at its own position. Nothing can drift either way, since this is
    /// already one row both askers share.</para></summary>
    public static readonly MemberRefIntercept MrWideIntTryFormat = new(
        InterceptCutKind.Cut, InterceptEmitArm.WideTryFormat,
        nameGate: "TryFormat",
        extra: static (dt, _, _) =>
            dt is "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64");

    /// <summary>Const-folded capability getters referenced cross-assembly — the
    /// MemberRef twin of <see cref="MdConstFoldedGetter"/>, same predicate
    /// (<see cref="ConstFoldedGetter"/>) behind both. Only the CUT asks this row
    /// (the resolver has no MethodInfo); the emit mouth is the post-resolution
    /// <see cref="MdConstFoldedGetter"/> reference in
    /// <c>MethodCompiler.TranslateCall</c>, which shares the arm id — so this row
    /// deliberately has no case in the MemberRef emit funnel.</summary>
    public static readonly MemberRefIntercept MrConstFoldedGetter = new(
        InterceptCutKind.Cut, InterceptEmitArm.ConstFoldedGetter,
        extra: static (dt, n, _) =>
            IsConstFoldedGetterName(n) && dt is not null && ConstFoldedGetter(dt, n) is not null);

    // ---- MemberReference rows whose whole test is an inline name gate ----

    /// <summary>The non-generic Enum reflection statics taking a runtime Type
    /// (GetNames/GetName/IsDefined/Parse/TryParse/Format/GetUnderlyingType/GetValues/
    /// GetValuesAsUnderlyingType/ToObject) — lowered via the per-enum runtime table; the
    /// generic Enum.*&lt;T&gt; forms are a MethodSpecification, cut elsewhere. Name-only
    /// predicate (no signature decode on either asker); the emit arm decodes in the NULL
    /// context.
    ///
    /// <para>The emit arm (TryEmitEnumArrayIntrinsic) classifies Parse/TryParse and ToObject
    /// by argument TYPE rather than arity, so no wrong-shape route is possible: the span
    /// Parse overloads realize the span into a Dn2CppString and reuse the string path, and
    /// ToObject covers .NET's whole overload set (the eight integral forms + object).
    /// Format and ToObject use the intrinsic enum table, so cutting their managed bodies
    /// avoids the GetEnumInfo/GetEnumValuesAndNames and RuntimeType-cache reflection
    /// cascade.</para>
    ///
    /// <para>These are STATIC methods, so only the call-site pair reaches them: the
    /// constrained/virtual pair (a slot dispatch) and the scan pair (the enum type is a
    /// runtime Type argument, not a generic in the token) have nothing to wire.</para></summary>
    public static readonly MemberRefIntercept MrEnumStatics = new(
        InterceptCutKind.Cut, InterceptEmitArm.IntrinsicUnderDeclTypeNullCtx,
        typeGate: "System.Enum",
        extra: static (_, n, sig) => n is "GetNames" or "IsDefined"
            or "Parse" or "TryParse" or "Format" or "GetUnderlyingType" or "GetValues"
            or "GetValuesAsUnderlyingType" or "ToObject"
            || n == "GetName" && IsEnumPublicGetNameSignature(sig()));

    /// <summary>SynchronizationContext.get_Current / SetSynchronizationContext —
    /// the per-thread runtime slot (dn2cpp_sync_ctx_get/set). Instance members
    /// (Post/Send) transpile.</summary>
    public static readonly MemberRefIntercept MrSyncContextSlot = new(
        InterceptCutKind.Cut, InterceptEmitArm.IntrinsicUnderDeclType,
        typeGate: "System.Threading.SynchronizationContext",
        extra: static (_, n, _) => n is "get_Current" or "SetSynchronizationContext");

    /// <summary>The cross-assembly twin of <see cref="MdExecutionContextCapture"/>.</summary>
    public static readonly MemberRefIntercept MrExecutionContextCapture = new(
        InterceptCutKind.Cut, InterceptEmitArm.ExecutionContextCaptureNull,
        typeGate: "System.Threading.ExecutionContext", nameGate: "Capture");

    /// <summary>The cross-assembly twin of <see cref="MdExecutionContextRun"/>.</summary>
    public static readonly MemberRefIntercept MrExecutionContextRun = new(
        InterceptCutKind.Cut, InterceptEmitArm.ExecutionContextRunDirect,
        typeGate: "System.Threading.ExecutionContext",
        extra: static (_, n, sig) => n is "Run" or "RunInternal"
            && sig().ParameterTypes.Length == 3);

    /// <summary>NativeMemory's C-heap wrappers (Alloc/AllocZeroed/Free/Realloc,
    /// the Aligned* trio, the bulk Clear/Copy/Fill) → dn2cpp_native_* / memset /
    /// memmove.</summary>
    public static readonly MemberRefIntercept MrNativeMemory = new(
        InterceptCutKind.Cut, InterceptEmitArm.IntrinsicUnderDeclType,
        typeGate: "System.Runtime.InteropServices.NativeMemory",
        extra: static (_, n, _) => n is "Alloc" or "AllocZeroed" or "Free" or "Realloc"
            or "AlignedAlloc" or "AlignedFree" or "AlignedRealloc"
            or "Clear" or "Copy" or "Fill");

    /// <summary>The Marshal surface lowered inline (the 37-name family — heap
    /// alloc/free/copy, SizeOf/PtrToStructure/StructureToPtr/OffsetOf, the cached
    /// last-error slot, the CoTaskMem reallocators, the PtrToString / StringTo /
    /// ZeroFree decoders/encoders, the typed Read*/Write* accessors). One row, both
    /// askers — there is no second copy of this 37-name set anywhere.</summary>
    public static readonly MemberRefIntercept MrMarshalInterop = new(
        InterceptCutKind.Cut, InterceptEmitArm.IntrinsicUnderDeclType,
        typeGate: "System.Runtime.InteropServices.Marshal",
        extra: static (_, n, _) => n is "AllocHGlobal" or "FreeHGlobal" or "Copy"
            or "SizeOf" or "PtrToStructure" or "StructureToPtr" or "OffsetOf"
            or "GetLastWin32Error" or "GetLastPInvokeError" or "SetLastPInvokeError"
            or "ReAllocHGlobal" or "AllocCoTaskMem" or "ReAllocCoTaskMem" or "FreeCoTaskMem"
            or "PtrToStringUTF8" or "PtrToStringAnsi" or "PtrToStringUni"
            or "StringToHGlobalAnsi" or "StringToHGlobalUni"
            or "StringToCoTaskMemAnsi" or "StringToCoTaskMemUni" or "StringToCoTaskMemUTF8"
            or "ZeroFreeGlobalAllocAnsi" or "ZeroFreeGlobalAllocUnicode"
            or "ZeroFreeCoTaskMemAnsi" or "ZeroFreeCoTaskMemUnicode" or "ZeroFreeCoTaskMemUTF8"
            or "ReadByte" or "ReadInt16" or "ReadInt32" or "ReadInt64" or "ReadIntPtr"
            or "WriteByte" or "WriteInt16" or "WriteInt32" or "WriteInt64" or "WriteIntPtr");

    /// <summary>The non-generic MemoryMarshal.GetArrayDataReference(Array) overload
    /// only (GenericParameterCount == 0) → dn2cpp_pinned_data_addr; the generic
    /// GetArrayDataReference&lt;T&gt;(T[]) is a MethodSpecification, cut elsewhere.
    /// The signature thunk is called behind the name gate. The same member reached
    /// intra-CoreLib is <see cref="MdMemoryMarshalArrayData"/> — a different asker pair,
    /// hence a second row rather than a second list.</summary>
    public static readonly MemberRefIntercept MrMemoryMarshalArrayData = new(
        InterceptCutKind.Cut, InterceptEmitArm.IntrinsicUnderDeclType,
        typeGate: "System.Runtime.InteropServices.MemoryMarshal", nameGate: "GetArrayDataReference",
        extra: static (_, _, sig) => sig().GenericParameterCount == 0);

    /// <summary>The System.GC CUT family (shape-gated): SuppressFinalize /
    /// ReRegisterForFinalize / GetTotalAllocatedBytes take one argument;
    /// WaitForPendingFinalizers / GetAllocatedBytesForCurrentThread take none.
    /// Collect and GetTotalMemory retain their public IL wrappers.
    /// KeepAlive is deliberately NOT here —
    /// it is route-without-cut (<see cref="MrGcKeepAlive"/>), because an empty
    /// transpiled body is inlinable and -O2 would erase the liveness barrier it
    /// exists to provide. The shape gate lives inside the predicate; sig() is
    /// touched only for the named members, never for KeepAlive or an
    /// unrelated GC member.</summary>
    public static readonly MemberRefIntercept MrGc = new(
        InterceptCutKind.Cut, InterceptEmitArm.GcFamily,
        typeGate: "System.GC",
        extra: static (_, n, sig) => n switch
        {
            "SuppressFinalize" or "ReRegisterForFinalize"
                or "GetTotalAllocatedBytes" => sig().ParameterTypes.Length == 1,
            "WaitForPendingFinalizers" or "GetAllocatedBytesForCurrentThread" => sig().ParameterTypes.Length == 0,
            _ => false,
        });

    /// <summary>GC.KeepAlive(object) — EMIT-ONLY (route-without-cut): the emitter
    /// lowers it to the opaque dn2cpp_keep_alive barrier, but the real body stays
    /// in the tree (it must NOT be cut — an empty body the optimizer erases is the
    /// one thing KeepAlive exists to prevent). CutKind.None; the reachability
    /// resolver must never reference this row.</summary>
    public static readonly MemberRefIntercept MrGcKeepAlive = new(
        InterceptCutKind.None, InterceptEmitArm.GcFamily,
        typeGate: "System.GC", nameGate: "KeepAlive",
        extra: static (_, _, sig) => sig().ParameterTypes.Length == 1);

    /// <summary>Object.Finalize() — the compiler-generated base call in a C#
    /// destructor's finally; a pure no-op (pop the receiver).</summary>
    public static readonly MemberRefIntercept MrObjectFinalize = new(
        InterceptCutKind.Cut, InterceptEmitArm.ObjectFinalizeNoOp,
        typeGate: "System.Object", nameGate: "Finalize",
        extra: static (_, _, sig) => sig().ParameterTypes.Length == 0);

    /// <summary>SpanHelpers.Memmove → std::memmove. REACH-ONLY here: SpanHelpers
    /// is an internal CoreLib type, so a cross-assembly MemberRef to it does not
    /// occur; the MemberRef cut is the belt to the MethodDefinition
    /// RuntimePrimitive route (<see cref="LoweredRuntimePrimitive"/> names
    /// "System.SpanHelpers" => "Memmove"), which is where the in-CoreLib form is
    /// lowered. There is no MemberRef emit funnel case — the emitter never sees
    /// this shape — so the EmitArm is nominal (RuntimePrimitive documents the real
    /// mouth).</summary>
    public static readonly MemberRefIntercept MrSpanHelpersMemmove = new(
        InterceptCutKind.Cut, InterceptEmitArm.RuntimePrimitive,
        typeGate: "System.SpanHelpers", nameGate: "Memmove");

    /// <summary>Buffer's byte-granular surface over the one extent: BlockCopy →
    /// dn2cpp_buffer_blockcopy, ByteLength → dn2cpp_buffer_bytelength, Get/SetByte →
    /// dn2cpp_buffer_get/setbyte. BlockCopy's and ByteLength's real bodies reach the
    /// Array.NativeLength / GetCorElementTypeOfElementType / GetElementSize InternalCalls;
    /// Get/SetByte's reach the non-generic MemoryMarshal.GetArrayDataReference(Array),
    /// whose own body is RuntimeHelpers.GetMethodTable pointer math. Lowering them here
    /// rather than through that reference keeps the ELEMENT verdict at the emit site:
    /// Buffer must refuse a non-primitive element, and no header read answers that for an
    /// imprecise array handle. The refusal precedes every extent. Internal reference
    /// moves instead use the collector-aware move helper, including the CoreCLR
    /// batching body whose polling protocol does not belong to this runtime.</summary>
    public static readonly MemberRefIntercept MrBufferExtent = new(
        InterceptCutKind.Cut, InterceptEmitArm.IntrinsicUnderDeclType,
        typeGate: "System.Buffer",
        extra: static (_, n, _) => n is "BlockCopy" or "ByteLength" or "GetByte" or "SetByte"
            || IsBufferInternalReferenceMove(n));

    /// <summary>Encoding.GetString (Encoding / ASCIIEncoding / UTF8Encoding / UnicodeEncoding) —
    /// the core of the UTF-8-decode + SIMD cascade collapse. Symmetric and sound:
    /// reach = name cut, emit = name gate + shape-total-throw
    /// (<c>TryEmitEncodingGetString</c> has no false path). Name-only predicate;
    /// the shape check lives in the emit arm.</summary>
    public static readonly MemberRefIntercept MrEncodingGetString = new(
        InterceptCutKind.Cut, InterceptEmitArm.EncodingGetString,
        nameGate: "GetString",
        extra: static (dt, _, _) =>
            dt is "System.Text.Encoding" or "System.Text.ASCIIEncoding"
                or "System.Text.UTF8Encoding" or "System.Text.UnicodeEncoding");

    /// <summary>AppContext.BaseDirectory → the running executable's directory.
    /// Only this member; the type's switch/data accessors transpile as real
    /// IL.</summary>
    public static readonly MemberRefIntercept MrAppContextBaseDir = new(
        InterceptCutKind.Cut, InterceptEmitArm.IntrinsicUnderDeclType,
        typeGate: "System.AppContext", nameGate: "get_BaseDirectory");

    /// <summary>Directory.Exists / GetCurrentDirectory / SetCurrentDirectory —
    /// lowered via the runtime helpers; CreateDirectory is deliberately NOT here
    /// (callers deref the returned DirectoryInfo, so its real body transpiles).</summary>
    public static readonly MemberRefIntercept MrDirectory = new(
        InterceptCutKind.Cut, InterceptEmitArm.IntrinsicUnderDeclType,
        typeGate: "System.IO.Directory",
        extra: static (_, n, _) => n is "Exists" or "GetCurrentDirectory" or "SetCurrentDirectory");

    /// <summary>Every MemberReference-arm row — a REGISTRY, not a chain: order
    /// carries no meaning, each asker references the rows it needs at its own
    /// chain position (same contract as <see cref="MethodDefIntercepts"/>).</summary>
    public static readonly MemberRefIntercept[] MemberRefIntercepts =
    [
        MrTypeInfoDeclaredMembers,
        MrSpanCaseFold,
        MrIoMember,
        MrEnvMember,
        MrToolProcess,
        MrInlinePrimitive,
        MrPrimitiveEqualsObject,
        MrComparerCompare,
        MrWideIntTryFormat,
        MrConstFoldedGetter,
        MrEnumStatics,
        MrSyncContextSlot,
        MrExecutionContextCapture,
        MrExecutionContextRun,
        MrNativeMemory,
        MrMarshalInterop,
        MrMemoryMarshalArrayData,
        MrGc,
        MrGcKeepAlive,
        MrObjectFinalize,
        MrSpanHelpersMemmove,
        MrBufferExtent,
        MrEncodingGetString,
        MrAppContextBaseDir,
        MrDirectory,
    ];

    // ---- MethodSpecification-arm rows ----
    //
    // The rows below are the member sets the MethodSpec chains ask: a Cut row is asked by
    // both, a None row only by the emit route and the callable resolver.
    // A row here is (parent TYPE NAME of the MethodSpec token, its METHOD NAME) — read
    // off the token, before resolution. See NameKeyedIntercept on why that differs from
    // the ConstrainedVirtualIntercepts table below.

    /// <summary>MemoryMarshal's span-shaping generics, built directly from the span's
    /// fields: their real bodies use JIT intrinsics we don't model, and
    /// GetArrayDataReference&lt;T&gt; tail-calls the unmodeled Array overload. Route-only:
    /// the span types are intrinsic, so the real bodies name no edge to cut.</summary>
    public static readonly NameKeyedIntercept MsMemoryMarshalSpanShaping = new(
        InterceptCutKind.None, InterceptEmitArm.GenericIntrinsic,
        typeGate: "System.Runtime.InteropServices.MemoryMarshal",
        extra: static (_, n) => n is "GetArrayDataReference" or "GetReference" or "Cast"
            or "AsBytes" or "Read" or "Write" or "CreateSpan" or "CreateReadOnlySpan");

    /// <summary>CustomAttributeExtensions.GetCustomAttributes&lt;T&gt; hands back the
    /// filtered array retagged as T[], keeping the covariance a later cast to
    /// IEnumerable&lt;T&gt; needs. Route-only.</summary>
    public static readonly NameKeyedIntercept MsCustomAttributesOfT = new(
        InterceptCutKind.None, InterceptEmitArm.GenericIntrinsic,
        typeGate: "System.Reflection.CustomAttributeExtensions", nameGate: "GetCustomAttributes");

    /// <summary>The integer <c>PrimitiveTypeCode</c>s — the ten widths a generic-math
    /// conversion may target. The single source for both askers' Create* rows and for
    /// <c>MethodCompiler.IsIntegerPrimitive</c>, which forwards here: the reach chain
    /// used to spell the ten codes out while the emit chain called its own helper, two
    /// copies of one set with nothing making them agree.</summary>
    public static bool IsIntegerPrimitiveCode(PrimitiveTypeCode p) => p is
        PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte or
        PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16 or
        PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 or
        PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 or
        PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr;

    /// <summary>MemoryExtensions' scalar-lowered span scans: their real bodies
    /// vectorize through Unsafe.BitCast / IsBitwiseEquatable, untranspilable, so the
    /// call site emits a scalar loop and the real body must NOT be an edge.</summary>
    public static readonly NameKeyedIntercept MsMemoryExtScan = new(
        InterceptCutKind.Cut, InterceptEmitArm.GenericIntrinsic,
        typeGate: "System.MemoryExtensions",
        extra: static (_, n) => n is "Contains" or "IndexOf" or "LastIndexOf"
            or "SequenceEqual" or "StartsWith" or "EndsWith" or "IndexOfAny"
            or "LastIndexOfAny" or "IndexOfAnyExcept" or "LastIndexOfAnyExcept"
            or "Reverse" or "Sort");

    /// <summary>MemoryExtensions.ContainsAny/ContainsAnyExcept — lowered inline ONLY in
    /// their SearchValues&lt;T&gt; 2-arg shape (a runtime set scan). This row owns the
    /// NAME set; the shape test stays at both call sites as the one shared call to
    /// <c>Compilation.IsMemoryExtSearchValuesForm</c> — it needs the module, the spec and
    /// the asker's own generic context, so it is not pure and cannot live in a row. That
    /// is a shared PREDICATE CALL at two sites, not a second list: what drifts is a
    /// duplicated member set, and the member set is here.</summary>
    public static readonly NameKeyedIntercept MsMemoryExtSearchValues = new(
        InterceptCutKind.Cut, InterceptEmitArm.GenericIntrinsic,
        typeGate: "System.MemoryExtensions",
        extra: static (_, n) => n is "ContainsAny" or "ContainsAnyExcept");

    /// <summary>Enum's generic reflection statics — lowered inline from the per-enum
    /// (name, value) table; their real bodies route through the reflection metadata
    /// stack (ArrayPool/EventSource/Calli). The non-generic overloads taking a runtime
    /// Type are the MemberReference twin (<see cref="MrEnumStatics"/>) — note the sets
    /// differ (GetUnderlyingType/GetValues are non-generic-only), which is exactly why
    /// they are two rows and not one. Parse and TryParse appear in BOTH: the generic
    /// forms here, the runtime-Type forms there.</summary>
    public static readonly NameKeyedIntercept MsEnumStatics = new(
        InterceptCutKind.Cut, InterceptEmitArm.GenericIntrinsic,
        typeGate: "System.Enum",
        extra: static (_, n) => n is "GetValues" or "GetNames" or "GetName"
            or "Parse" or "TryParse" or "IsDefined");

    /// <summary>Marshal's generic blittable-marshalling statics: SizeOf/PtrToStructure/
    /// StructureToPtr/OffsetOf lower to sizeof / a value copy / offsetof, and the
    /// delegate/function-pointer pair to the generated per-delegate-type thunk-pool
    /// helpers. Their real bodies reflect or QCall into the native marshaller.</summary>
    public static readonly NameKeyedIntercept MsMarshalGenerics = new(
        InterceptCutKind.Cut, InterceptEmitArm.GenericIntrinsic,
        typeGate: "System.Runtime.InteropServices.Marshal",
        extra: static (_, n) => n is "SizeOf" or "PtrToStructure"
            or "StructureToPtr" or "OffsetOf"
            or "GetFunctionPointerForDelegate" or "GetDelegateForFunctionPointer");

    /// <summary>Activator.CreateInstance&lt;T&gt;() → <c>new T()</c>; its real body
    /// reflects, so it is not an edge — the scan reaches T's ctor instead.</summary>
    public static readonly NameKeyedIntercept MsActivatorCreateInstance = new(
        InterceptCutKind.Cut, InterceptEmitArm.GenericIntrinsic,
        typeGate: "System.Activator", nameGate: "CreateInstance");

    /// <summary>GC.Allocate[Uninitialized]Array&lt;T&gt;(length[, pinned]) →
    /// <c>new T[length]</c> ("uninitialized" is only a zero-fill optimization, so a
    /// zero-init array is always a valid result). The real worker reflects on
    /// typeof(T).TypeHandle, an InternalCall.</summary>
    public static readonly NameKeyedIntercept MsGcAllocateArray = new(
        InterceptCutKind.Cut, InterceptEmitArm.GenericIntrinsic,
        typeGate: "System.GC", extra: static (_, name) => name is "AllocateArray" or "AllocateUninitializedArray");

    // The fast path is real IL over the native builder's writable chunk. The fallback
    // formats into independent scratch space while a potentially reentrant formatter runs.
    public static readonly NameKeyedIntercept MsBuilderFormatWithTempSpace = new(
        InterceptCutKind.Cut, InterceptEmitArm.GenericIntrinsic,
        typeGate: "AppendInterpolatedStringHandler", nameGate: "AppendFormattedWithTempSpace");

    public static readonly NameKeyedIntercept MsEnumTryFormatUnconstrained = new(
        InterceptCutKind.Cut, InterceptEmitArm.GenericIntrinsic,
        typeGate: "System.Enum", nameGate: "TryFormatUnconstrained");

    /// <summary>INumberBase&lt;T&gt;.CreateTruncating/CreateChecked/CreateSaturating
    /// &lt;TOther&gt; on a concrete integer primitive: a pure numeric cast. The real
    /// bodies route through the INumberBase TryConvert* InternalCalls. The 32/64-bit
    /// targets already qualify via <see cref="IsIntrinsicType"/>; this row is what makes
    /// the sub-word targets (Byte/SByte/Int16/UInt16), which are NOT intrinsic types,
    /// dispatch too. Name-first so the type switch behind
    /// <c>Compilation.WellKnownPrimitive</c> only runs for the three names.</summary>
    public static readonly NameKeyedIntercept MsCreateConversion = new(
        InterceptCutKind.Cut, InterceptEmitArm.GenericIntrinsic,
        extra: static (dt, n) =>
            n is "CreateTruncating" or "CreateChecked" or "CreateSaturating"
            && dt is not null
            && Compilation.WellKnownPrimitive(dt) is { Kind: TypeKind.Primitive } cm
            && IsIntegerPrimitiveCode(cm.Primitive));

    /// <summary>Int128/UInt128.CreateTruncating&lt;TOther&gt; over an integer-primitive
    /// source. Int128/UInt128 are ordinary transpiled BCL structs (two ulong fields,
    /// {_lower, _upper} in little-endian declaration order), NOT primitives, so
    /// <see cref="MsCreateConversion"/>'s <c>WellKnownPrimitive</c> gate never matches
    /// them and their real bodies stay in the tree — where CreateTruncating branches to
    /// <c>TOther.TryConvertToTruncating</c>, an InternalCall with no IL (the
    /// <c>IBinaryInteger_Int32::TryConvertToTruncating</c> gap the Int128Converter/
    /// UInt128Converter parse paths reach via Newtonsoft/TypeDescriptor). Cut it; the
    /// route (TranslateGenericIntrinsic) lowers the widening — a sign/zero extension into
    /// {_lower, _upper} — inline for an integer-primitive source and loudly declines any
    /// other TOther (no general Int128 generic-math engine). Checked Int128 widening
    /// uses the separate exact closed-method authority; this name-keyed row does
    /// not admit checked or saturating conversions.</summary>
    public static readonly NameKeyedIntercept MsInt128CreateConversion = new(
        InterceptCutKind.Cut, InterceptEmitArm.GenericIntrinsic,
        extra: static (dt, n) =>
            n == "CreateTruncating" && dt is "System.Int128" or "System.UInt128");

    /// <summary>VectorMath.Min/Max over a SIMD vector. Its body dispatches the
    /// ISimdVector comparison InternalCalls of the SIMD carve-out, so the call is cut
    /// and folded to a zero vector after the MethodSpecification mouth resolves it.</summary>
    public static readonly NameKeyedIntercept MsVectorMathMinMax = new(
        InterceptCutKind.Cut, InterceptEmitArm.ZeroVectorFold,
        typeGate: "System.Runtime.Intrinsics.VectorMath",
        extra: static (_, n) => n is "Min" or "Max");

    /// <summary>Every MethodSpecification-arm row — a REGISTRY, not a chain: order
    /// carries no meaning, each asker references the rows it needs at its own chain
    /// position (same contract as <see cref="MethodDefIntercepts"/>).</summary>
    public static readonly NameKeyedIntercept[] MethodSpecIntercepts =
    [
        MsMemoryExtScan,
        MsMemoryExtSearchValues,
        MsEnumStatics,
        MsMarshalGenerics,
        MsActivatorCreateInstance,
        MsGcAllocateArray,
        MsBuilderFormatWithTempSpace,
        MsEnumTryFormatUnconstrained,
        MsCreateConversion,
        MsInt128CreateConversion,
        MsVectorMathMinMax,
        MsMemoryMarshalSpanShaping,
        MsCustomAttributesOfT,
    ];

    // ---- The constrained/virtual asker pair ----
    //
    // A SECOND asker pair, distinct from the call-site pair above: that one asks about a
    // CALL TOKEN, this one about a RESOLVED IMPL — a slot dispatch has already bound. It
    // has two mouths on each side:
    //
    //   reach: Compilation.ReachConstrainedImpl  (the `constrained.` prefix's target)
    //          Compilation.ReachVirtualImpl      (an interface slot on a boxed value)
    //   emit:  MethodCompiler.TryEmitValueConstrained (the interpolation hole's
    //          ISpanFormattable::TryFormat)
    //          the runtime's dn2cpp_object_tostring, which formats a boxed sub-word
    //          integer from its type-info because the handwritten dn2cpp_*_type carry
    //          a nullptr tostring slot — there is no transpiler-side route at all
    //
    // Every one of those mouths asks the SAME two predicates below — 8-wide TryFormat
    // (Byte..UInt64) and 4-wide ToString (the sub-words). None restates a name set, and
    // none may: a cut on one mouth paired with a route that lost a name on another fails as
    // an undefined symbol at C++ LINK time. Both predicates DERIVE their type set from
    // PrimitiveIntegerFullName / IsInlineLoweredPrimitiveMember, so there is no further
    // list to drift either.

    /// <summary>The <c>System.*</c> name of an integer primitive (the eight types whose
    /// TryFormat is lowered inline), or null for any non-integer primitive.
    /// Used to route a `constrained. callvirt ISpanFormattable::TryFormat` back to the
    /// concrete integer type's EmitIntrinsic case, by the static-virtual admission
    /// (<c>MethodCompiler.ConstrainedStaticVirtualSelf</c>) and by its reach-side twin —
    /// and it is the SOURCE OF THE EIGHT-TYPE SET that
    /// <see cref="LoweredIntegerTryFormat"/> tests against.
    ///
    /// <para>It lives here rather than on MethodCompiler because the reachability scan
    /// asks it too: a predicate both askers consult cannot sit inside one of
    /// them.</para></summary>
    public static string? PrimitiveIntegerFullName(PrimitiveTypeCode p) => p switch
    {
        PrimitiveTypeCode.Byte => "System.Byte",
        PrimitiveTypeCode.SByte => "System.SByte",
        PrimitiveTypeCode.Int16 => "System.Int16",
        PrimitiveTypeCode.UInt16 => "System.UInt16",
        PrimitiveTypeCode.Int32 => "System.Int32",
        PrimitiveTypeCode.UInt32 => "System.UInt32",
        PrimitiveTypeCode.Int64 => "System.Int64",
        PrimitiveTypeCode.UInt64 => "System.UInt64",
        _ => null,
    };

    /// <summary>An integer primitive's <c>TryFormat</c> — the span-write formatter, all
    /// EIGHT widths (Byte..UInt64). Reached as a `constrained. &lt;int&gt; callvirt
    /// ISpanFormattable::TryFormat` out of a `{value:fmt}` interpolation hole (Roslyn
    /// lowers those through DefaultInterpolatedStringHandler), or as an interface slot on
    /// a boxed integer. Lowered inline to dn2cpp_try_format_int|uint_c, so the real body must
    /// not be reached: it pulls in the whole System.Number.TryFormat* subtree.
    ///
    /// <para>EIGHT-wide, which is why <see cref="IsInlineLoweredPrimitiveMember"/> cannot
    /// serve: that predicate is FOUR-wide by construction — the sub-words are the ones whose
    /// whole ToString/Parse/TryParse/TryFormat family lowers inline, because Int32/Int64 and
    /// their unsigned twins are intrinsic types whose members never transpile anyway.</para>
    ///
    /// <para>The type set is DERIVED, not restated: a name is one of the eight exactly
    /// when <c>Compilation.WellKnownPrimitive</c> maps it to a code that
    /// <see cref="PrimitiveIntegerFullName"/> maps back. The name test sits behind the
    /// method-name gate, so the type switch runs only for a TryFormat.</para></summary>
    public static bool LoweredIntegerTryFormat(string? declType, string name) =>
        name == "TryFormat"
        && declType is not null
        && Compilation.WellKnownPrimitive(declType) is { Kind: TypeKind.Primitive } wk
        && PrimitiveIntegerFullName(wk.Primitive) is not null;

    /// <summary>A sub-word integer's <c>ToString</c> reached through a BOXED value —
    /// Object::ToString or IFormattable::ToString on a boxed Byte/SByte/Int16/UInt16.
    /// Never needed: dn2cpp_object_tostring formats such a value straight from its
    /// type-info (the handwritten dn2cpp_*_type carry a nullptr tostring slot), so the
    /// real Byte.ToString body is dead. The direct-call edge is cut on the call-site
    /// asker pair (<see cref="MrInlinePrimitive"/> / <see cref="MdInlinePrimitive"/>);
    /// this is the boxed-dispatch twin, without which a boxed sub-word plus a used
    /// Object.ToString virtual slot re-roots the whole Number-format subtree.
    ///
    /// <para><b>The name gate is this predicate's own and must stay here.</b>
    /// <see cref="IsInlineLoweredPrimitiveMember"/> answers true for the whole
    /// ToString/Parse/TryParse/TryFormat family, so delegating to it WITHOUT testing the
    /// name first would cut Parse/TryParse/TryFormat off this dispatch path as well —
    /// slots that are genuinely reached and whose bodies nothing here lowers.</para></summary>
    public static bool LoweredBoxedSubWordToString(string? declType, string name) =>
        name == "ToString" && IsInlineLoweredPrimitiveMember(declType, name);

    /// <summary>An integer primitive's ISpanFormattable/IUtf8SpanFormattable
    /// <c>TryFormat</c>, all eight widths (<see cref="LoweredIntegerTryFormat"/>).</summary>
    public static readonly NameKeyedIntercept CvIntegerTryFormat = new(
        InterceptCutKind.Cut, InterceptEmitArm.ConstrainedTryFormat,
        nameGate: "TryFormat",
        extra: static (dt, n) => LoweredIntegerTryFormat(dt, n));

    /// <summary>A boxed sub-word integer's Object/IFormattable <c>ToString</c>
    /// (<see cref="LoweredBoxedSubWordToString"/>).</summary>
    public static readonly NameKeyedIntercept CvBoxedSubWordToString = new(
        InterceptCutKind.Cut, InterceptEmitArm.BoxedToStringSlot,
        nameGate: "ToString",
        extra: static (dt, n) => LoweredBoxedSubWordToString(dt, n));

    /// <summary>An enum's ISpanFormattable::TryFormat impl reached as an interface slot on
    /// a BOXED enum (EnumConverter.ConvertTo). The resolved impl is inherited from
    /// System.Enum, so it is name-keyable — <c>System.Enum.System.ISpanFormattable.TryFormat</c>.
    /// This row is the boxed mouth only; the CONSTRAINED mouth (the enum reached through a
    /// `constrained. &lt;enum&gt; callvirt ISpanFormattable::TryFormat`, whose token names the
    /// interface method "TryFormat" over an arbitrary enum type name) cannot share this row —
    /// its predicate is non-pure (needs <c>ClassInfo.IsEnum</c>), so it is written out inline
    /// at <c>ReachConstrainedImpl</c> and <c>TryEmitValueConstrained</c> with a comment naming
    /// this counterpart. See <see cref="InterceptEmitArm.ConstrainedEnumTryFormat"/>.</summary>
    public static readonly NameKeyedIntercept CvEnumTryFormat = new(
        InterceptCutKind.Cut, InterceptEmitArm.ConstrainedEnumTryFormat,
        extra: static (dt, n) => CoreIntrinsicTypeMaps.IsEnumTryFormatMethod(dt, n));

    /// <summary>Every constrained/virtual-arm row. A REGISTRY, not a chain, like the two
    /// tables above — but note what the (declaring type, member name) pair MEANS here:
    /// it is read off the RESOLVED IMPL, not off a call token. These askers have no
    /// question until dispatch has bound the slot, so a row is asked with the concrete
    /// type the constrained receiver or the boxed value landed on. Rows are therefore
    /// NOT interchangeable with <see cref="MethodSpecIntercepts"/>, whose pair is a
    /// token's parent-type and method name before any resolution.</summary>
    public static readonly NameKeyedIntercept[] ConstrainedVirtualIntercepts =
    [
        CvIntegerTryFormat,
        CvBoxedSubWordToString,
        CvEnumTryFormat,
    ];

    // ---- The reachability SCAN's rows ----
    //
    // A THIRD asker, and it is not the resolver. Compilation.ScanBodyForGenerics walks a
    // reachable body's tokens and, for a handful of members, acts BEFORE deciding whether
    // to call ResolveCallTarget at all — either recording a use the IL does not otherwise
    // express, or reaching something the IL does not name and then skipping resolution.
    // Its emit counterparts are all deliberately un-migrated mouths (see the three
    // documentary arms on InterceptEmitArm), so what these rows buy is not a second
    // asker's agreement but the member sets written down once, beside the sets the other
    // askers share, rather than inline in a switch arm that connects them to nothing.
    //
    // The EFFECT of a matched row stays at the call site — it touches Compilation state,
    // and a predicate the innermost per-token loop asks must stay pure. The row carries the
    // member set, the continuation kind (InterceptScanEffect), and the arm that makes the
    // skip sound.

    /// <summary>The two Object-rooted equality members. Shared by
    /// <see cref="ScObjectEqualityDispatch"/>'s predicate and by the scan's
    /// MethodDefinition mouth, which must test the NAME before it composes the
    /// declaring type's full name — two more raw metadata reads and a concat that
    /// every call token in every reachable body would otherwise pay. That is a shared
    /// PREDICATE CALL at two sites, not a second list: the member set is here.</summary>
    public static bool IsObjectEqualityMemberName(string name) => name is "Equals" or "GetHashCode";

    /// <summary>An <c>Object</c>/<c>ValueType</c>-rooted Equals/GetHashCode call site:
    /// mark the object-equality dispatch used, then resolve the token as usual. The
    /// mark is the ONLY used-slot record there can be for this pair — their declaring
    /// type is intrinsic-mapped, so it owns no vtable slot — and it is what wires a
    /// boxed struct's structural equality into the type-info slots
    /// <c>dn2cpp_object_equals</c> answers from.
    ///
    /// <para>The NON-GENERIC <c>System.Collections.IEqualityComparer</c> carries the same
    /// two member names and is in the set for the same reason: its emitted dispatch
    /// (MethodCompiler.EmitManagedCall's interface arm) answers a null receiver — the
    /// <c>EqualityComparer&lt;T&gt;.Default</c> opaque identity, escaped into Tuple's
    /// structural trio as an object — with these very helpers, so a body holding such a
    /// call site can hand them a boxed element whose type-info slots must be wired.</para>
    ///
    /// <para>Cut kind None and continuation <see cref="InterceptScanEffect.MarkThenResolve"/>:
    /// this row adds, it does not replace. Whatever cutting happens to these tokens is
    /// <see cref="MdIntrinsicType"/>'s doing at the resolver, one asker over.</para>
    ///
    /// <para>The scan reaches this row through TWO mouths and both are needed: a
    /// MemberReference (an app or cross-assembly body naming Object::Equals) and a
    /// MethodDefinition (a body of the loaded CoreLib naming it in its own module). The
    /// second is guarded by a run-once flag at its call site — a scan-side optimisation,
    /// not part of the predicate.</para></summary>
    public static readonly NameKeyedIntercept ScObjectEqualityDispatch = new(
        InterceptCutKind.None, InterceptEmitArm.ObjectEqualityHelper,
        extra: static (dt, n) => IsObjectEqualityMemberName(n)
            && dt is "System.Object" or "System.ValueType"
                or "System.Collections.IEqualityComparer",
        scanEffect: InterceptScanEffect.MarkThenResolve);

    /// <summary>The Enum.HasFlag member name. Shared by <see cref="ScEnumHasFlag"/>'s
    /// predicate and by the two mouths that must test the NAME before composing the token's
    /// parent-type name — a string build every call token of every reachable body would
    /// otherwise pay. A shared PREDICATE CALL at three sites, not a second list. It is a
    /// predicate rather than a bare <c>NameGate</c> read for the same reason
    /// <see cref="IsObjectEqualityMemberName"/> is: an asker comparing a gate FIELD as a
    /// value silently stops matching the moment the row moves that name into
    /// <see cref="NameKeyedIntercept.Extra"/> — a legitimate widening that would kill the
    /// arm with no diagnostic.</summary>
    public static bool IsEnumHasFlagMemberName(string name) => name == "HasFlag";

    /// <summary>Enum.HasFlag — emitted inline as a bit test, so the real body must not
    /// be reached: it pulls in GetMethodTable and an InternalCall. Continuation
    /// <see cref="InterceptScanEffect.EffectThenSkipResolve"/> with no effect at all —
    /// the skip IS the whole action, the scan-side shape of a cut.
    ///
    /// <para>The emit mouth's POSITION is not a registry reference and must not become
    /// one: it sits at the top of <c>MethodCompiler.TranslateCall</c>, ahead of the
    /// constrained handling and with a <c>_constrained = null</c> side effect
    /// (<see cref="InterceptEmitArm.EnumHasFlagBitTest"/>). But the member SET it tests
    /// is this row — the mouth asks <see cref="NameKeyedIntercept.Matches"/> where it
    /// stands. Position stays hand-written; the question does not.</para></summary>
    public static readonly NameKeyedIntercept ScEnumHasFlag = new(
        InterceptCutKind.Cut, InterceptEmitArm.EnumHasFlagBitTest,
        typeGate: "System.Enum",
        extra: static (_, n) => IsEnumHasFlagMemberName(n),
        scanEffect: InterceptScanEffect.EffectThenSkipResolve);

    /// <summary>Every scan-arm row. A REGISTRY, not a chain, like the four tables above
    /// (<see cref="MethodDefIntercepts"/>, <see cref="MemberRefIntercepts"/>,
    /// <see cref="MethodSpecIntercepts"/>, <see cref="ConstrainedVirtualIntercepts"/>)
    /// — each row is referenced by the scan at its own position in
    /// <c>ScanBodyForGenerics</c>.
    ///
    /// <para>The HasFlag row's <c>continue</c> reuses the name/parent strings the scan
    /// already read for the object-equality row; the name sets are disjoint, so the order
    /// is an optimisation rather than a constraint. The real constraint lives one level
    /// up, in <see cref="ScanNeedsParentTypeName"/>: every name any of these sites can
    /// want must be in that prefilter, or the parent name is never read and the site
    /// never runs.</para></summary>
    public static readonly NameKeyedIntercept[] ScanIntercepts =
    [
        ScObjectEqualityDispatch,
        ScEnumHasFlag,
    ];

    /// <summary>Whether a call token's member NAME obliges the reachability scan to go
    /// on and read the token's PARENT TYPE name. A prefilter, and the reason it exists
    /// is cost: the parent read builds a string, the scan runs it per call token of
    /// every reachable body, and only this handful of names can ever want it.
    ///
    /// <para><b>INVARIANT — this set is a UNION OF TWO THINGS, and deriving it from
    /// the registry alone breaks the other.</b> It is:</para>
    /// <para>(a) the names of every <see cref="ScanIntercepts"/> row — Equals and
    /// GetHashCode (<see cref="ScObjectEqualityDispatch"/>), HasFlag
    /// (<see cref="ScEnumHasFlag"/>), get_CompareInfo
    /// (the exact getter route); plus</para>
    /// <para>(b) RunClassConstructor — the MemberRef mouth of the RuntimeHelpers.
    /// RunClassConstructor reach effect (reach the ldtoken'd type's cctor body so the
    /// __ensure wrapper the emit intrinsic lowers the call to is not a nullptr no-op).
    /// The in-CoreLib mouth is a MethodDef token and rides the resolved-target arm
    /// further down the scan; this name is what lets the user-module MemberRef mouth
    /// see its parent and fire at all.</para>
    /// <para>Drop (b) and emission rejects, as a broken invariant, such a call whose
    /// named type's initializer nothing else retains. That is why the union is written
    /// out in full rather than computed from <see cref="ScanIntercepts"/>.</para></summary>
    public static bool ScanNeedsParentTypeName(string name) => name is
        // (a) ScanIntercepts row names.
        "Equals" or "GetHashCode" or "HasFlag" or "get_CompareInfo"
        // (b) the MemberRef mouth of the RunClassConstructor reach effect.
        or "RunClassConstructor";

    // ---- The BodyReplace and Bounded rows ----
    //
    // The two cut kinds the call-site rows above never use. Their askers are not the
    // token-shape chains (ResolveCallTarget / TranslateCall's MethodDef-MemberRef-
    // MethodSpec switch) but the reachability DRAIN — Compilation.Reach, which decides
    // whether a method's IL is scanned at all — paired with an emit mouth that is a
    // whole synthesized BODY (CppEmitter) or a call-site arm deep inside
    // EmitManagedCall. Same contract as every table above: ONE row, both askers, so the
    // intercepted member set cannot drift between the cut and the route.
    //
    // A row here is (declaring-type full name, member name), read off the RESOLVED
    // METHOD — the drain holds a MethodInfo and the emitter a compiled body, so unlike
    // MethodSpecIntercepts there is no token to read and unlike ConstrainedVirtual-
    // Intercepts no slot to bind first.

    /// <summary>A System.Net.Http method whose real IL the reachability cut deletes and
    /// whose body the emitter synthesizes in its place
    /// (<see cref="IsBodyReplacedHttpMethod"/> — the union of the transport-override, the
    /// client-certificate-accessor and the system-proxy intercepts).
    ///
    /// <para><see cref="InterceptCutKind.BodyReplace"/>, and the distinction from
    /// <see cref="InterceptCutKind.Cut"/> is the whole point: the method stays
    /// REACHABLE, so <c>CppEmitter.RenderVtable</c> gives its virtual slot a real
    /// pointer and the abstract HttpMessageHandler dispatch lands on an emitted body.
    /// What is cut is the SCAN — <c>Compilation.Reach</c> never enqueues the real IL, so
    /// the SetupHandlerChain → connection-pool → socket/DNS/TLS/QUIC subtree (and the
    /// certificate setter's X509Store → keychain → ASN.1 → BigInteger one) never enters
    /// the tree. cut ⟹ route holds through the body, not through the call site: the
    /// synthesized body carries the method's own symbol, so no call site is orphaned and
    /// nothing names a symbol the cut deleted.</para>
    ///
    /// <para>Unlike its four neighbours this row carries no <c>dt is not null</c> guard,
    /// and does not need one: <see cref="IsBodyReplacedHttpMethod"/> takes a
    /// <c>string?</c> and answers false for null, whereas <see cref="IsBoundedMethod"/>
    /// and friends take a non-null <c>string</c> and the guard is what satisfies
    /// them.</para></summary>
    public static readonly NameKeyedIntercept BrHttpShim = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.HttpShimBody,
        extra: static (dt, n) => IsBodyReplacedHttpMethod(dt, n));

    /// <summary>Unsupported aligned-memory defaults retain a callable capability boundary.</summary>
    public static readonly MethodDefIntercept BrUnsupportedAlignedDefault = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.UnsupportedAlignedDefaultBody,
        extra: static m => IsUnsupportedAlignedDefault(m));

    /// <summary>The native String buffer supplies the byte reference without CLR inline-field access.</summary>
    public static readonly MethodDefIntercept BrStringRawByteReference = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.StringRawByteReferenceBody,
        typeGate: "System.String", nameGate: "GetRawStringDataAsUInt8",
        extra: static m => IsStringRawByteReference(m));

    /// <summary>Closed integer static formatters consume native enum metadata, not a CLR cache.</summary>
    public static readonly MethodDefIntercept BrEnumStaticFormat = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.EnumStaticFormatBody,
        typeGate: "System.Enum", nameGate: "ToString",
        extra: static m => IsEnumStaticFormatMethod(m));

    /// <summary>The System.Enum instance ToString/GetTypeCode family
    /// (<see cref="IsEnumInstanceFormatMethod"/>): real IL cut from the SCAN, body
    /// synthesized by <c>MethodCompiler.CompileEnumInstanceFormatBody</c> under the
    /// method's own symbol.
    ///
    /// <para><see cref="InterceptCutKind.BodyReplace"/>, not <see cref="InterceptCutKind.Cut"/>,
    /// and the distinction is load-bearing: an enum implements IFormattable/IConvertible, and
    /// its itable slot (<c>CppEmitter.RenderInterfaceTable</c>) points at the real body's
    /// symbol. A Cut would leave that slot a trap stub and
    /// <c>((IFormattable)someEnum).ToString(...)</c> would fail; keeping the method reachable
    /// gives the slot a real synthesized body. The SCAN is what is cut — <c>Compilation.Reach</c>
    /// never enqueues the real IL — so the GetEnumInfo/GetEnumValuesAndNames (InternalCall) +
    /// RuntimeType-cache cascade never enters the tree. cut ⟹ route holds through the
    /// body: every mouth (direct <c>callvirt System.Enum::ToString()</c>, the itable slot, a
    /// boxed constrained dispatch) resolves to that one symbol, so nothing names a deleted
    /// body. The synthesized body calls only runtime helpers that dispatch on the boxed enum's
    /// runtime type, so it reaches no managed edge — unlike <see cref="BrHttpShim"/> there is
    /// no <c>ReachXxxEdges</c> companion.</para></summary>
    public static readonly MethodDefIntercept BrEnumInstanceFormat = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.EnumInstanceFormatBody,
        typeGate: "System.Enum", extra: static m => IsEnumInstanceFormatMethod(m));

    /// <summary>The boxed and RuntimeType enum leaves read native type-info rather
    /// than CoreCLR MethodTable layout.</summary>
    public static readonly MethodDefIntercept BrEnumElementType = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.EnumInstanceFormatBody,
        typeGate: "System.Enum", nameGate: "InternalGetCorElementType",
        extra: static m => IsEnumRuntimeLeafMethod(m));

    /// <summary>The internal underlying-type query projects the runtime primitive
    /// element code, without CoreCLR MethodTable access.</summary>
    public static readonly MethodDefIntercept BrEnumUnderlyingType = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.EnumInstanceFormatBody,
        typeGate: "System.Enum", nameGate: "InternalGetUnderlyingType",
        extra: static m => IsEnumRuntimeLeafMethod(m));

    /// <summary>The scalar enum-name lookup uses native enum metadata rather than RuntimeType caches.</summary>
    public static readonly MethodDefIntercept BrEnumScalarGetName = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.EnumInstanceFormatBody,
        typeGate: "System.Enum", nameGate: "GetName",
        extra: static m => IsEnumRuntimeLeafMethod(m));

    /// <summary>Retains callable inherited disposal slots while replacing the runtime-only
    /// cleanup. Public wrappers dispatch Dispose(bool); a base bool call never redispatches.</summary>
    public static readonly NameKeyedIntercept BrLifetimeDispose = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.LifetimeDisposeBody,
        extra: static (dt, n) => dt == "System.Threading.WaitHandle" && n is "Dispose" or "Close"
            || dt == "System.Diagnostics.Tracing.EventSource" && n == "Dispose");

    /// <summary>The inherited ICloneable slot needs a callable body even though Delegate's
    /// managed layout is replaced by the runtime delegate representation.</summary>
    public static readonly NameKeyedIntercept BrDelegateClone = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.DelegateCloneBody,
        typeGate: "System.Delegate", nameGate: "Clone");

    // Retained bodies and ordinary calls use the same validated declaration.
    public static readonly MethodDefIntercept BrDelegateCallable = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.DelegateCallableBody,
        extra: static method => IsDelegateCallableBody(method));

    /// <summary>Primitive products share a callable replacement; native operands
    /// must use target-width halves instead of host-specialized CoreLib IL.</summary>
    public static readonly MethodDefIntercept BrPrimitiveBigMul = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.PrimitiveBigMulBody,
        nameGate: "BigMul", extra: static m => IsPrimitiveBigMul(m));

    /// <summary>Native endian reads retain a callable symbol but use the target's width.</summary>
    public static readonly MethodDefIntercept BrNativeIntegerEndian = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.NativeIntegerEndianBody,
        extra: static m => IsNativeIntegerEndian(m));

    /// <summary>Native parsing shares the NumberStyles engine with a target-sized output.</summary>
    public static readonly MethodDefIntercept BrNativeIntegerParse = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.NativeIntegerParseBody,
        extra: static m => IsNativeIntegerParse(m));

    /// <summary>Retained initialization uses the native culture identity and invariant
    /// comparison posture, not CultureInfo's incompatible managed fields or ICU handles.</summary>
    public static readonly MethodDefIntercept BrInvariantCompareInfoInitializer = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.InvariantCompareInfoInitializerBody,
        typeGate: "System.Globalization.CompareInfo", extra: static m => IsInvariantCompareInfoInitializer(m));

    // CoreLib's ordinal singleton supplies the StringComparer vtable and interface
    // implementations without reaching a culture-aware comparer or ICU.
    public static readonly MethodDefIntercept BrStringComparerCultureGetter = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.OrdinalStringComparerGetterBody,
        typeGate: "System.StringComparer", extra: static m =>
            (m.Name is "get_CurrentCulture" or "get_InvariantCulture") && IsStringComparerGetter(m));

    private static bool IsStringComparerGetter(MethodInfo m) =>
        m.IsStatic && m.Module.AssemblyName == "System.Private.CoreLib"
        && m.Rva != 0 && m.Signature.GenericParameterCount == 0
        && m.Signature.ParameterTypes.Length == 0 && m.Signature.ReturnType.Class == m.DeclaringClass;

    internal static MethodInfo OrdinalStringComparerGetter(ClassInfo owner) =>
        owner.MethodsNamed("get_Ordinal")?.FirstOrDefault(IsStringComparerGetter)
        ?? throw new NotSupportedException("The selected CoreLib must provide StringComparer.Ordinal.");

    /// <summary>CompareInfo instances use the synthetic invariant representation from
    /// CultureInfo.CompareInfo; deserialization preserves it without creating ICU state.</summary>
    public static readonly NameKeyedIntercept BrInvariantCompareInfoCallback = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.IntrinsicUnderDeclType,
        typeGate: "System.Globalization.CompareInfo",
        nameGate: "System.Runtime.Serialization.IDeserializationCallback.OnDeserialization");

    // Delegate and lifetime checks stay with each caller because their order differs.
    internal static bool IsCommonBodyReplacement(MethodInfo m) =>
        BrInvariantCompareInfoInitializer.Matches(m)
        || BrStringComparerCultureGetter.Matches(m)
        || BrPrimitiveBigMul.Matches(m)
        || BrNativeIntegerEndian.Matches(m)
        || BrNativeIntegerParse.Matches(m)
        || BrCoreClrTypeMaterialization.Matches(m)
        || BrNullableReboxing.Matches(m)
        || BrCustomAttributeDataMember.Matches(m)
        || BrModuleAttributeData.Matches(m)
        || BrAttributeArguments.Matches(m)
        || BrRuntimeAssemblyCollectibility.Matches(m)
        || IsRuntimeTypeBodyReplacement(m)
        || BrUnsupportedAlignedDefault.Matches(m)
        || BrStringRawByteReference.Matches(m)
        || BrArrayNativeLength.Matches(m)
        || BrGCHandleCheckUninitialized.Matches(m)
        || BrActivatorNamed.Matches(m)
        || BrActivatorDefault.Matches(m);

    internal static bool IsRuntimeTypeBodyReplacement(MethodInfo m) =>
        BrRuntimeTypeCacheGenericDefinition.Matches(m)
        || BrRuntimeTypeHandleDeclaringType.Matches(m)
        || BrRuntimeTypeHandleConstructName.Matches(m)
        || BrCoreClrActivationInfo.Matches(m)
        || BrRuntimeTypeDefaultStructCtor.Matches(m)
        || BrRuntimeTypeCreateInstanceOfT.Matches(m)
        || BrRuntimeTypeActualEnum.Matches(m)
        || BrRuntimeTypeDefaultCtor.Matches(m)
        || BrRuntimeTypeGenericFactory.Matches(m);

    /// <summary>The core BCL bounded set (<see cref="IsBoundedMethod"/>): body cut at
    /// reachability, call site neutralized to the default result.
    ///
    /// <para><b>This row is the CORE set only, and the asker that consults it merges two
    /// more.</b> <c>Compilation.IsBoundedMethod</c> unions this row with the backend's
    /// <c>IEmitBackend.AdditionalBoundedMethods</c> and the CLI's <c>--cut</c> specs —
    /// both per-instance, neither knowable from a static table — and every asker
    /// (<c>Compilation.Reach</c>, <c>MethodCompiler.EmitManagedCall</c>, the ldftn stub)
    /// asks THAT method, not this row directly. So the registry owns what a registry can
    /// own, the member set dn2cpp itself intercepts; the instance union stays where the
    /// instance state is. Reading this row as the whole bounded set would silently
    /// under-report a backend's cuts.</para></summary>
    public static readonly NameKeyedIntercept BdCoreBounded = new(
        InterceptCutKind.Bounded, InterceptEmitArm.BoundedNeutralize,
        extra: static (dt, n) => dt is not null && IsBoundedMethod(dt, n));

    /// <summary>The base Stream async funnels
    /// (<see cref="IsStreamSyncOverAsyncFunnel"/>): bounded — their bodies are in the
    /// core set and stay cut — but rewritten at the call site instead of neutralized,
    /// because the default they would otherwise get is a NULL Task and awaiting one is a
    /// nullptr dereference. This is a carve-out on
    /// <see cref="BdCoreBounded"/>, and BOTH askers need it: the emitter to rewrite, and
    /// <c>Compilation.Reach</c> to reach the sync slot the rewrite dispatches
    /// through.</summary>
    public static readonly NameKeyedIntercept BdStreamSyncFunnel = new(
        InterceptCutKind.Bounded, InterceptEmitArm.StreamSyncOverAsyncRewrite,
        extra: static (dt, n) => dt is not null && IsStreamSyncOverAsyncFunnel(dt, n));

    /// <summary>The dynamic-code-generation surface
    /// (<see cref="IsDynamicCodegenMember"/>): body cut at reachability, every call /
    /// ldftn / newobj site lowered to a catchable PlatformNotSupportedException naming
    /// the member.
    ///
    /// <para>Core-set only, for the same reason as <see cref="BdCoreBounded"/> though a
    /// different one in kind: <c>Compilation.IsDynamicCodegenMember</c> wraps this row in
    /// a namespace prefilter and keys it on the ARITY-STRIPPED open-definition name
    /// (<c>GenericDefFullName</c>), so that CallSite&lt;T&gt; / Expression&lt;TDelegate&gt;
    /// instantiations match their one entry. Both of those need the Compilation, so the
    /// askers go through that method; the row carries the name set.</para></summary>
    public static readonly NameKeyedIntercept BdDynamicCodegen = new(
        InterceptCutKind.Bounded, InterceptEmitArm.DynamicCodegenThrow,
        extra: static (dt, n) => dt is not null && IsDynamicCodegenMember(dt, n));

    /// <summary>The absent socket / name-resolution platform layer
    /// (<see cref="IsAbsentNetworkPalMember"/>): body cut at reachability, every call /
    /// ldftn / ldvirtftn / newobj site lowered to a catchable
    /// PlatformNotSupportedException naming the member.
    ///
    /// <para>Core-set only, exactly as <see cref="BdDynamicCodegen"/> is and for the same
    /// mechanical reason: <c>Compilation.IsAbsentNetworkPalMember</c> wraps this row in a
    /// namespace prefilter and keys it on the ARITY-STRIPPED open-definition name, and both
    /// of those need the Compilation, so the askers go through that method while the row
    /// carries the member set.</para>
    ///
    /// <para><b>It sits beside the dynamic-codegen row rather than in the bounded table
    /// because its failure direction is the loud one twice over.</b> A caller that asked for
    /// a connected socket cannot proceed without one, so <see cref="BoundedNeutralize"/>'s
    /// zero would be a null Task somebody awaits or a null Socket somebody configures — and,
    /// unlike every other row here, the alternative to cutting is not a wrong ANSWER at all:
    /// <c>libSystem.Native</c> is runtime-provided, so an admitted socket import lowers to a
    /// direct native call and the failure arrives as an undefined symbol at C++ link time
    /// (see <see cref="IsAbsentNetworkPalType"/>).</para></summary>
    public static readonly NameKeyedIntercept BdAbsentNetworkPal = new(
        InterceptCutKind.Bounded, InterceptEmitArm.AbsentNetworkPalThrow,
        extra: static (dt, n) => dt is not null && IsAbsentNetworkPalMember(dt, n));

    /// <summary>Every BodyReplace/Bounded row. A REGISTRY, not a chain, like the four
    /// tables above. <see cref="BdStreamSyncFunnel"/> overlaps
    /// <see cref="BdCoreBounded"/> because it is a carve-out on that row.</summary>
    public static readonly NameKeyedIntercept[] BoundedIntercepts =
    [
        BrHttpShim,
        BrLifetimeDispose,
        BrDelegateClone,
        BrInvariantCompareInfoCallback,
        BdCoreBounded,
        BdStreamSyncFunnel,
        BdDynamicCodegen,
        BdAbsentNetworkPal,
    ];

    // ---- The registry self-check ----
    //
    // It sees the STRUCTURE of a row: that an arm was named, that the gates are
    // well-formed, that the cut and scan kinds are ones the row's own table admits, that
    // no two rows in a table match exactly the same tokens.
    //
    // It CANNOT see whether a row is referenced by both of its askers — the invariant the
    // registry exists to serve — because that is a property of the CALL SITES in
    // Compilation.Resolve.cs, Compilation.Reachability.cs and MethodCompiler.Call.cs, not
    // of anything reachable from an array of rows. Wiring a row into only one asker still
    // compiles and still passes this check; what catches THAT is
    // CppEmitter.AssertCalledBodiesEmitted, and only if the corpus walks the orphaned call.

    /// <summary>Whether <see cref="VerifyInterceptRegistry"/> actually walks the tables.
    /// Debug arms it unconditionally; Release behind <c>DN2CPP_INTERCEPT_SELFCHECK=1</c>.
    /// Environment-driven is sound here for the reason a cap is (AGENTS.md): it can only
    /// turn a run into an abort or back, never change the C++ a successful transpile
    /// emits — every failure it reports is a malformed table, which is a transpiler bug,
    /// not bad input.</summary>
    private static bool RegistrySelfCheckEnabled
    {
        get
        {
#if DEBUG
            return true;
#else
            return EnvKnobs.BoolIsOne(EnvKnobs.InterceptSelfCheck);
#endif
        }
    }

    /// <summary>Bodyless ICU imports use the P/Invoke call and address-wrapper mouths.
    /// No managed body is cut. Compilation applies explicit native-binding policy
    /// after this metadata-only match; user declarations are never intercepted.</summary>
    public static readonly MethodDefIntercept PiAbsentGlobalizationNative = new(
        InterceptCutKind.None, InterceptEmitArm.AbsentGlobalizationNativeThrow,
        typeGate: "Globalization", extra: static m => IsCoreLibGlobalizationImport(m));

    /// <summary>QCall is CoreCLR's private runtime module, not an OS library.
    /// Its CoreLib declarations retain their bodies and metadata, but native calls
    /// need a supplied implementation. Actual OS imports use their ordinary route.</summary>
    public static readonly MethodDefIntercept PiAbsentCoreClrQCall = new(
        InterceptCutKind.None, InterceptEmitArm.AbsentCoreClrQCallThrow,
        extra: static m => m.Rva == 0
            && m.DeclaringClass.Module.AssemblyName == "System.Private.CoreLib"
            && m.PInvoke is { ModuleName: "QCall" });

    // An intrinsic owner does not replace this import's explicit native binding.
    internal static bool IsCoreClrTypeCollectibilityImport(MethodInfo method)
    {
        if (method.DeclaringClass.FullName != "System.RuntimeTypeHandle" || method.Name != "IsCollectible"
            || method.Module.AssemblyName != "System.Private.CoreLib"
            || method.DeclaringClass.Module != method.Module
            || method.Rva != 0 || !method.IsStatic
            || method.IsVirtual || method.IsAbstract
            || (method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask)
                != System.Reflection.MethodAttributes.Assembly
            || (method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) == 0
            || (method.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask
                | System.Reflection.MethodImplAttributes.ManagedMask | System.Reflection.MethodImplAttributes.InternalCall)) != 0
            || (method.ImplAttributes & System.Reflection.MethodImplAttributes.PreserveSig) == 0
            || method.PInvoke is not { ModuleName: "QCall", RawEntryPoint: "RuntimeTypeHandle_IsCollectible" })
            return false;
        var signature = method.Signature;
        if (signature.Header.RawValue != 0 || signature.GenericParameterCount != 0
            || signature.ParameterTypes is not [{ Kind: TypeKind.Class, Class: {
                FullName: "System.Runtime.CompilerServices.QCallTypeHandle", IsValueType: true, IsByRefLike: true } } parameter]
            || parameter.Class.Module != method.Module
            || signature.ReturnType is not { Kind: TypeKind.Class, Class: {
                Name: "BOOL", Namespace: "", IsEnum: true, EnumUnderlying: PrimitiveTypeCode.Int32 } result }
            || result.Module != method.Module || result.Handle.IsNil)
            return false;
        var reader = result.Module.Reader;
        var parent = reader.GetTypeDefinition(result.Handle).GetDeclaringType();
        if (parent.IsNil)
            return false;
        var owner = reader.GetTypeDefinition(parent);
        return owner.GetDeclaringType().IsNil && reader.StringComparer.Equals(owner.Namespace, "")
            && reader.StringComparer.Equals(owner.Name, "Interop");
    }

    private static bool IsCoreLibGlobalizationImport(MethodInfo method)
    {
        if (method.Rva != 0 || method.PInvoke is not { } import
            || method.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib"
            || import.ModuleName is not ("libSystem.Globalization.Native" or "System.Globalization.Native")
            || !import.RawEntryPoint.StartsWith("GlobalizationNative_", StringComparison.Ordinal))
            return false;
        var cls = method.DeclaringClass;
        if (cls.Handle.IsNil || cls.Namespace.Length != 0)
            return false;
        var reader = cls.Module.Reader;
        var parent = reader.GetTypeDefinition(cls.Handle).GetDeclaringType();
        if (parent.IsNil)
            return false;
        var owner = reader.GetTypeDefinition(parent);
        return owner.GetDeclaringType().IsNil
            && reader.StringComparer.Equals(owner.Namespace, "")
            && reader.StringComparer.Equals(owner.Name, "Interop");
    }

    /// <summary>Walks every descriptor table and throws on a malformed row. Called once per
    /// transpile from <c>Compilation.Build</c>; see the block comment above for the limit on
    /// what a table walk can decide.
    ///
    /// <para>An <see cref="InvalidOperationException"/> and not a
    /// <see cref="NotSupportedException"/>, deliberately: a malformed row is an internal
    /// invariant violation, so it crashes raw with its stack rather than being rendered
    /// as a polite <c>error:</c> line (AGENTS.md, the exception contract).</para></summary>
    public static void VerifyInterceptRegistry()
    {
        if (!RegistrySelfCheckEnabled)
            return;

        CheckRow(nameof(BrDelegateCallable), 0, BrDelegateCallable.EmitArm,
            BrDelegateCallable.TypeGate, BrDelegateCallable.NameGate);
        if (BrDelegateCallable.CutKind != InterceptCutKind.BodyReplace)
            throw new InvalidOperationException("Delegate members must retain callable bodies");

        CheckRow(nameof(BrInvariantCompareInfoInitializer), 0, BrInvariantCompareInfoInitializer.EmitArm,
            BrInvariantCompareInfoInitializer.TypeGate, BrInvariantCompareInfoInitializer.NameGate);
        if (BrInvariantCompareInfoInitializer.CutKind != InterceptCutKind.BodyReplace)
            throw new InvalidOperationException("Invariant CompareInfo initialization must retain a callable body");

        CheckRow(nameof(BrStringComparerCultureGetter), 0, BrStringComparerCultureGetter.EmitArm,
            BrStringComparerCultureGetter.TypeGate, BrStringComparerCultureGetter.NameGate);
        if (BrStringComparerCultureGetter.CutKind != InterceptCutKind.BodyReplace)
            throw new InvalidOperationException("StringComparer culture getters must retain callable bodies");

        CheckRow(nameof(BrPrimitiveBigMul), 0, BrPrimitiveBigMul.EmitArm,
            BrPrimitiveBigMul.TypeGate, BrPrimitiveBigMul.NameGate);
        if (BrPrimitiveBigMul.CutKind != InterceptCutKind.BodyReplace)
            throw new InvalidOperationException("Primitive BigMul must retain a callable target-width body");

        CheckRow(nameof(BrNativeIntegerEndian), 0, BrNativeIntegerEndian.EmitArm,
            BrNativeIntegerEndian.TypeGate, BrNativeIntegerEndian.NameGate);
        CheckRow(nameof(BrNativeIntegerParse), 0, BrNativeIntegerParse.EmitArm,
            BrNativeIntegerParse.TypeGate, BrNativeIntegerParse.NameGate);
        if (BrNativeIntegerEndian.CutKind != InterceptCutKind.BodyReplace
            || BrNativeIntegerParse.CutKind != InterceptCutKind.BodyReplace)
            throw new InvalidOperationException("Native integer operations must retain callable target-width bodies");

        CheckRow(nameof(BrCustomAttributeDataMember), 0, BrCustomAttributeDataMember.EmitArm,
            BrCustomAttributeDataMember.TypeGate, BrCustomAttributeDataMember.NameGate);
        CheckRow(nameof(BrModuleAttributeData), 0, BrModuleAttributeData.EmitArm,
            BrModuleAttributeData.TypeGate, BrModuleAttributeData.NameGate);
        CheckRow(nameof(BrAttributeArguments), 0, BrAttributeArguments.EmitArm,
            BrAttributeArguments.TypeGate, BrAttributeArguments.NameGate);
        CheckRow(nameof(BrRuntimeAssemblyCollectibility), 0, BrRuntimeAssemblyCollectibility.EmitArm,
            BrRuntimeAssemblyCollectibility.TypeGate, BrRuntimeAssemblyCollectibility.NameGate);
        if (BrCustomAttributeDataMember.CutKind != InterceptCutKind.BodyReplace
            || BrModuleAttributeData.CutKind != InterceptCutKind.BodyReplace
            || BrAttributeArguments.CutKind != InterceptCutKind.BodyReplace)
            throw new InvalidOperationException("Attribute-data member bridge must retain a callable body");
        CheckRow(nameof(BrRuntimeTypeCacheGenericDefinition), 0, BrRuntimeTypeCacheGenericDefinition.EmitArm,
            BrRuntimeTypeCacheGenericDefinition.TypeGate, BrRuntimeTypeCacheGenericDefinition.NameGate);
        if (BrRuntimeTypeCacheGenericDefinition.CutKind != InterceptCutKind.BodyReplace)
            throw new InvalidOperationException("Generic-definition cache helper must retain a callable body");
        CheckRow(nameof(BrRuntimeTypeHandleDeclaringType), 0, BrRuntimeTypeHandleDeclaringType.EmitArm,
            BrRuntimeTypeHandleDeclaringType.TypeGate, BrRuntimeTypeHandleDeclaringType.NameGate);
        if (BrRuntimeTypeHandleDeclaringType.CutKind != InterceptCutKind.BodyReplace)
            throw new InvalidOperationException("Declaring-type bridge must retain a callable body");
        CheckRow(nameof(BrRuntimeTypeHandleConstructName), 0, BrRuntimeTypeHandleConstructName.EmitArm,
            BrRuntimeTypeHandleConstructName.TypeGate, BrRuntimeTypeHandleConstructName.NameGate);
        if (BrRuntimeTypeHandleConstructName.CutKind != InterceptCutKind.BodyReplace)
            throw new InvalidOperationException("RuntimeTypeHandle name construction must remain callable");

        CheckRow(nameof(BrCoreClrActivationInfo), 0, BrCoreClrActivationInfo.EmitArm,
            BrCoreClrActivationInfo.TypeGate, BrCoreClrActivationInfo.NameGate);
        if (BrCoreClrActivationInfo.CutKind != InterceptCutKind.BodyReplace)
            throw new InvalidOperationException("CoreCLR activation-info refusal must remain callable");

        CheckRow(nameof(BrCoreClrTypeMaterialization), 0, BrCoreClrTypeMaterialization.EmitArm,
            BrCoreClrTypeMaterialization.TypeGate, BrCoreClrTypeMaterialization.NameGate);
        if (BrCoreClrTypeMaterialization.CutKind != InterceptCutKind.BodyReplace)
            throw new InvalidOperationException("CoreCLR type materialization must remain callable");

        CheckRow(nameof(BrUnsupportedAlignedDefault), 0, BrUnsupportedAlignedDefault.EmitArm,
            BrUnsupportedAlignedDefault.TypeGate, BrUnsupportedAlignedDefault.NameGate);
        if (BrUnsupportedAlignedDefault.CutKind != InterceptCutKind.BodyReplace)
            throw new InvalidOperationException("Unsupported aligned defaults must remain callable");

        CheckRow(nameof(BrStringRawByteReference), 0, BrStringRawByteReference.EmitArm,
            BrStringRawByteReference.TypeGate, BrStringRawByteReference.NameGate);
        if (BrStringRawByteReference.CutKind != InterceptCutKind.BodyReplace)
            throw new InvalidOperationException("String raw byte reference must remain callable");

        CheckRow(nameof(BrEnumStaticFormat), 0, BrEnumStaticFormat.EmitArm,
            BrEnumStaticFormat.TypeGate, BrEnumStaticFormat.NameGate);
        if (BrEnumStaticFormat.CutKind != InterceptCutKind.BodyReplace)
            throw new InvalidOperationException("Enum static formatting must remain callable");

        CheckRow(nameof(BrEnumInstanceFormat), 0, BrEnumInstanceFormat.EmitArm,
            BrEnumInstanceFormat.TypeGate, BrEnumInstanceFormat.NameGate);
        if (BrEnumInstanceFormat.CutKind != InterceptCutKind.BodyReplace)
            throw new InvalidOperationException("Enum instance formatting must remain callable");

        CheckRow(nameof(BrEnumElementType), 0, BrEnumElementType.EmitArm,
            BrEnumElementType.TypeGate, BrEnumElementType.NameGate);
        if (BrEnumElementType.CutKind != InterceptCutKind.BodyReplace)
            throw new InvalidOperationException("Enum element-type body must remain callable");

        CheckRow(nameof(BrEnumScalarGetName), 0, BrEnumScalarGetName.EmitArm,
            BrEnumScalarGetName.TypeGate, BrEnumScalarGetName.NameGate);
        if (BrEnumScalarGetName.CutKind != InterceptCutKind.BodyReplace)
            throw new InvalidOperationException("Enum scalar name body must remain callable");

        CheckRow(nameof(BrEnumUnderlyingType), 0, BrEnumUnderlyingType.EmitArm,
            BrEnumUnderlyingType.TypeGate, BrEnumUnderlyingType.NameGate);
        if (BrEnumUnderlyingType.CutKind != InterceptCutKind.BodyReplace)
            throw new InvalidOperationException("Enum underlying-type body must remain callable");

        CheckRow(nameof(BrInlineCpp), 0, BrInlineCpp.EmitArm, BrInlineCpp.TypeGate, BrInlineCpp.NameGate);
        if (BrInlineCpp.CutKind != InterceptCutKind.BodyReplace)
            throw new InvalidOperationException("Inline C++ methods must keep their own callable symbol");

        CheckRow(nameof(PiAbsentGlobalizationNative), 0, PiAbsentGlobalizationNative.EmitArm,
            PiAbsentGlobalizationNative.TypeGate, PiAbsentGlobalizationNative.NameGate);
        CheckCallSiteCutKind(nameof(PiAbsentGlobalizationNative), 0, PiAbsentGlobalizationNative.CutKind);
        CheckRow(nameof(PiAbsentCoreClrQCall), 0, PiAbsentCoreClrQCall.EmitArm,
            PiAbsentCoreClrQCall.TypeGate, PiAbsentCoreClrQCall.NameGate);
        CheckCallSiteCutKind(nameof(PiAbsentCoreClrQCall), 0, PiAbsentCoreClrQCall.CutKind);

        for (int i = 0; i < MethodDefIntercepts.Length; i++)
        {
            var r = MethodDefIntercepts[i];
            CheckRow("MethodDefIntercepts", i, r.EmitArm, r.TypeGate, r.NameGate);
            CheckCallSiteCutKind("MethodDefIntercepts", i, r.CutKind);
            for (int j = 0; j < i; j++)
            {
                var p = MethodDefIntercepts[j];
                if (p.Extra is null && r.Extra is null
                    && p.TypeGate == r.TypeGate && p.NameGate == r.NameGate)
                    throw Indistinguishable("MethodDefIntercepts", j, i, r.TypeGate, r.NameGate);
            }
        }

        for (int i = 0; i < MemberRefIntercepts.Length; i++)
        {
            var r = MemberRefIntercepts[i];
            CheckRow("MemberRefIntercepts", i, r.EmitArm, r.TypeGate, r.NameGate);
            CheckCallSiteCutKind("MemberRefIntercepts", i, r.CutKind);
            for (int j = 0; j < i; j++)
            {
                var p = MemberRefIntercepts[j];
                if (p.Extra is null && r.Extra is null
                    && p.TypeGate == r.TypeGate && p.NameGate == r.NameGate)
                    throw Indistinguishable("MemberRefIntercepts", j, i, r.TypeGate, r.NameGate);
            }
        }

        CheckCallableTable();
        CheckNameKeyedTable("MethodSpecIntercepts", MethodSpecIntercepts, false, false);
        CheckNameKeyedTable("ConstrainedVirtualIntercepts", ConstrainedVirtualIntercepts, false, false);
        CheckNameKeyedTable("ScanIntercepts", ScanIntercepts, true, false);
        CheckNameKeyedTable("BoundedIntercepts", BoundedIntercepts, false, true);
        // The platform-ISA table is static data the MdPlatformIsa row and the getter fold
        // read; its shape is checked with the rows for the same reason.
        CheckPlatformIsaTable();
    }

    /// <summary>The checks every row shape shares: an arm was named, and neither gate is
    /// an empty string (a null gate means "no gate"; an empty one is a typo that would
    /// match nothing and read as a live row).</summary>
    private static void CheckRow(string table, int i, InterceptEmitArm arm,
        string? typeGate, string? nameGate)
    {
        if (arm == InterceptEmitArm.Unspecified)
            throw new InvalidOperationException(
                $"intercept registry: {table}[{i}] names no emit arm "
                + "(InterceptEmitArm.Unspecified is the reject sentinel, never a route)");
        CheckGates(table, i, typeGate, nameGate);
    }

    private static void CheckGates(string table, int i, string? typeGate, string? nameGate)
    {
        if (typeGate is not null && typeGate.Length == 0)
            throw new InvalidOperationException(
                $"intercept registry: {table}[{i}] has an empty TypeGate "
                + "(use null for \"no gate\"; \"\" matches nothing)");
        if (nameGate is not null && nameGate.Length == 0)
            throw new InvalidOperationException(
                $"intercept registry: {table}[{i}] has an empty NameGate "
                + "(use null for \"no gate\"; \"\" matches nothing)");
    }

    /// <summary>A callable row names exactly one body kind and answers some asker; data that
    /// only one kind's asker reads sits only on that kind.</summary>
    private static void CheckCallableTable()
    {
        const string table = "CallableIntercepts";
        var rows = CallableIntercepts;
        for (int i = 0; i < rows.Length; i++)
        {
            var r = rows[i];
            int body = (int)r.Body;
            if (body == 0 || (body & (body - 1)) != 0)
                throw new InvalidOperationException(
                    $"intercept registry: {table}[{i}] names {r.Body}, not exactly one body kind");
            if (r.Body == CallableBody.Ordinary && r.Binding == CallableBinding.Slot && r.ReflectedSlot is null
                && r.Opaque == OpaqueRow.None && r.RuntimeOverride is null && r.IntrinsicOwner is null
                && !r.SignatureOnly && !r.RuntimeCatalog && r.NamedRow == NamedRuntimeRow.None)
                throw new InvalidOperationException(
                    $"intercept registry: {table}[{i}] selects no body, binding, slot, table, override, owner, retention or catalog row");
            if (r.NamedRow != NamedRuntimeRow.None && r.TypeGate is null)
                throw new InvalidOperationException(
                    $"intercept registry: {table}[{i}] lists a named runtime row without naming its owner");
            if (r.Effect != CallableEffect.None && r.Body != CallableBody.LoweringWrapper)
                throw new InvalidOperationException(
                    $"intercept registry: {table}[{i}] records an effect without a lowering wrapper");
            if ((r.Refusal is not null) != (r.Body == CallableBody.Refused))
                throw new InvalidOperationException(
                    $"intercept registry: {table}[{i}] pairs a refusal with the wrong body kind");
            if ((r.WrapperTag is not null) != (r.Body == CallableBody.TokenFreeGenericWrapper))
                throw new InvalidOperationException(
                    $"intercept registry: {table}[{i}] pairs a wrapper tag with the wrong body kind");
            if (r.IntrinsicOwner is { } owner && !IsIntrinsicType(owner))
                throw new InvalidOperationException(
                    $"intercept registry: {table}[{i}] names {owner}, which is not intrinsic-mapped");
            CheckGates(table, i, r.TypeGate, r.NameGate);
            for (int j = 0; j < i; j++)
            {
                var p = rows[j];
                if (p.Extra is null && r.Extra is null
                    && p.TypeGate == r.TypeGate && p.NameGate == r.NameGate)
                    throw Indistinguishable(table, j, i, r.TypeGate, r.NameGate);
            }
        }
    }

    /// <summary>The call-token tables answer a resolver that either deletes an edge or
    /// leaves it alone. BodyReplace and Bounded belong to the reachability DRAIN, whose
    /// rows live in <see cref="BoundedIntercepts"/>; one appearing here would be asked by
    /// a resolver that has no way to honour it.</summary>
    private static void CheckCallSiteCutKind(string table, int i, InterceptCutKind cut)
    {
        if (cut is not (InterceptCutKind.Cut or InterceptCutKind.None))
            throw new InvalidOperationException(
                $"intercept registry: {table}[{i}] carries cut kind {cut}, which belongs to "
                + "the reachability drain (BoundedIntercepts), not a call-token table");
    }

    /// <summary>The three name-keyed tables' shared walk. <paramref name="scanTable"/>
    /// demands a scan effect on every row and forbids one everywhere else — the scan is a
    /// third asker, not a rename of the cut, so a stray effect on a call-token row is a
    /// row filed in the wrong table. <paramref name="drainTable"/> flips the cut-kind
    /// admission the other way.</summary>
    private static void CheckNameKeyedTable(string table, NameKeyedIntercept[] rows,
        bool scanTable, bool drainTable)
    {
        for (int i = 0; i < rows.Length; i++)
        {
            var r = rows[i];
            CheckRow(table, i, r.EmitArm, r.TypeGate, r.NameGate);
            if (drainTable)
            {
                if (r.CutKind is not (InterceptCutKind.Bounded or InterceptCutKind.BodyReplace))
                    throw new InvalidOperationException(
                        $"intercept registry: {table}[{i}] carries cut kind {r.CutKind}; the "
                        + "drain table admits only Bounded and BodyReplace");
            }
            else
            {
                CheckCallSiteCutKind(table, i, r.CutKind);
            }
            if (scanTable != (r.ScanEffect != InterceptScanEffect.None))
                throw new InvalidOperationException(
                    $"intercept registry: {table}[{i}] has scan effect {r.ScanEffect}, which "
                    + (scanTable
                        ? "leaves a ScanIntercepts row with no continuation kind"
                        : "belongs to a ScanIntercepts row — the scan is a third asker, not "
                          + "a rename of the cut"));
            // MarkThenResolve is pure addition: it records a use and then resolves the
            // token as it would have anyway. A row that also CUT would be recording a use
            // of an edge it deletes in the same breath.
            if (r.ScanEffect == InterceptScanEffect.MarkThenResolve
                && r.CutKind != InterceptCutKind.None)
                throw new InvalidOperationException(
                    $"intercept registry: {table}[{i}] is MarkThenResolve but cuts "
                    + $"({r.CutKind}); a row that resolves the token as usual cannot also "
                    + "delete the edge");
            // Two rows deliberately OVERLAP in BoundedIntercepts (the carve-outs on
            // BdCoreBounded), so overlap is not the test — indistinguishability is. Two
            // rows with the same gates and no Extra match exactly the same tokens, which
            // makes the later one dead.
            for (int j = 0; j < i; j++)
            {
                var p = rows[j];
                if (p.Extra is null && r.Extra is null
                    && p.TypeGate == r.TypeGate && p.NameGate == r.NameGate)
                    throw Indistinguishable(table, j, i, r.TypeGate, r.NameGate);
            }
        }
    }

    private static InvalidOperationException Indistinguishable(string table, int j, int i,
        string? typeGate, string? nameGate) =>
        new($"intercept registry: {table}[{j}] and {table}[{i}] are indistinguishable "
            + $"(TypeGate={typeGate ?? "<null>"}, NameGate={nameGate ?? "<null>"}, no Extra "
            + "on either), so they match exactly the same tokens and one of them is dead");
}
