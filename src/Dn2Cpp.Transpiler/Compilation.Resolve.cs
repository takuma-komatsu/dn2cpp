using System.Reflection;
using System.Reflection.Metadata;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

internal sealed partial class Compilation
{
    // These address-only targets never enter Classes, TypeIndex or metadata walks.
    private ClassInfo? _runtimeObjectFunctionOwner;
    private readonly Dictionary<string, MethodInfo> _runtimeObjectFunctions = new(StringComparer.Ordinal);

    internal bool IsRuntimeObjectFunction(MethodInfo method) => _runtimeObjectFunctionOwner is not null
        && ReferenceEquals(method.DeclaringClass, _runtimeObjectFunctionOwner)
        && method.IsSynthetic && method.Handle.IsNil;

    internal MethodInfo ResolveFunctionMemberRef(Module module, MemberReferenceHandle handle, GenericContext context) =>
        TryResolveMemberRefMethod(module, handle, context) ?? TryRuntimeObjectFunction(module, handle)
        ?? ResolveMemberRefMethod(module, handle, context);

    // A typed GCHandle<T> is an intrinsic shell: every call lowers at its site, and
    // no member has a body or symbol that a delegate or method pointer could name.
    private static NotSupportedException TypedGCHandleAddressRefusal(ClassInfo owner, string name) =>
        new($"{owner.FullName}::{name}: typed GCHandle<T> members are lowered only at call sites; "
            + "taking a member's address is not supported, so call it from a lambda instead");

    private void RejectTypedGCHandleAddress(Module module, MemberReferenceHandle handle, GenericContext context)
    {
        var reader = module.Reader;
        var reference = reader.GetMemberReference(handle);
        if (reference.Parent.Kind == HandleKind.TypeSpecification
            && reader.GetTypeSpecification((TypeSpecificationHandle)reference.Parent).DecodeSignature(SigProvider, context)
                is { Kind: TypeKind.Class, Class: { } owner }
            && IsTypedGCHandle(owner))
            throw TypedGCHandleAddressRefusal(owner, reader.GetString(reference.Name));
    }

    private MethodInfo? TryRuntimeObjectFunction(Module module, MemberReferenceHandle handle,
        bool prepare = false)
    {
        var reader = module.Reader;
        var member = reader.GetMemberReference(handle);
        string name = reader.GetString(member.Name);
        if (name is not ("ToString" or "Equals" or "GetHashCode")
            || member.Parent.Kind != HandleKind.TypeReference
            || !IsRuntimeSystemTypeReference(module, (TypeReferenceHandle)member.Parent, "Object")
            || ResolveTypeRef(module, (TypeReferenceHandle)member.Parent) is not null)
            return null;
        var blob = reader.GetBlobReader(member.Signature);
        var header = blob.ReadSignatureHeader();
        if (header.Kind != SignatureKind.Method || !header.IsInstance || header.HasExplicitThis
            || header.IsGeneric || header.CallingConvention != SignatureCallingConvention.Default)
            return null;
        int count = blob.ReadCompressedInteger();
        int expectedCount = name == "Equals" ? 1 : 0;
        var result = blob.ReadSignatureTypeCode();
        var expectedResult = name == "ToString" ? SignatureTypeCode.String
            : name == "Equals" ? SignatureTypeCode.Boolean : SignatureTypeCode.Int32;
        if (count != expectedCount || result != expectedResult
            || (count == 1 && blob.ReadSignatureTypeCode() != SignatureTypeCode.Object)
            || blob.RemainingBytes != 0)
            return null;
        if (_runtimeObjectFunctions.TryGetValue(name, out var cached))
            return cached;
        // Serial address-load scans prepare targets before body workers, including
        // late emission drains. Workers must only consume the cached targets.
        if (Phase == EmitPhase.Emission && !prepare)
            throw new InvalidOperationException($"runtime Object function {name} was not prepared before emission");
        _runtimeObjectFunctionOwner ??= new ClassInfo
        {
            Namespace = "System", Name = "Object", Module = AppModule, Handle = default,
            IntrinsicCppName = "Dn2CppObject",
        };
        var signature = new MethodSignature<TypeDesc>(header,
            TypeDesc.MakePrimitive(name == "ToString" ? PrimitiveTypeCode.String
                : name == "Equals" ? PrimitiveTypeCode.Boolean : PrimitiveTypeCode.Int32),
            count, 0, count == 0 ? System.Collections.Immutable.ImmutableArray<TypeDesc>.Empty
                : System.Collections.Immutable.ImmutableArray.Create(TypeDesc.MakePrimitive(PrimitiveTypeCode.Object)));
        if (!CoreIntrinsics.IsObjectVirtualFunctionShape(name, signature))
            throw new InvalidOperationException($"runtime Object function {name} has an invalid signature");
        var target = new MethodInfo
        {
            DeclaringClass = _runtimeObjectFunctionOwner, Name = name, Module = AppModule, Handle = default,
            Signature = signature, Attributes = MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.NewSlot,
            Context = GenericContext.Empty, IsSynthetic = true,
        };
        _runtimeObjectFunctions.Add(name, target);
        return target;
    }

    // ---- call-target resolution: token -> MethodInfo, and its foldable views ----

    /// <summary>Resolves a call/newobj/ldftn target to a MethodInfo, or null
    /// when it is an intrinsic / external (TypeRef-based) reference.</summary>
    private MethodInfo? ResolveCallTarget(Module module, EntityHandle handle, GenericContext ctx)
    {
        if (TryResolveTaskFactoryApm(module, handle, ctx) is { } apm) return apm;
        switch (handle.Kind)
        {
            case HandleKind.MethodDefinition:
            {
                var h = (MethodDefinitionHandle)handle;
                if (!module.MethodMap.TryGetValue(h, out var mi))
                    return null;
                CoreIntrinsics.ValidateTaskLifecycle(mi);
                CoreIntrinsics.ValidateThreadingPrivate(mi);
                CoreIntrinsics.ValidateConcreteVectorElement(mi);
                CoreIntrinsics.ValidateVectorFloatingPointTernary(mi);
                CoreIntrinsics.ValidateVectorLog(mi);
                CoreIntrinsics.ValidateVectorMagnitude(mi);
                CoreIntrinsics.ValidateScalarNumericLeaf(mi);
                CoreIntrinsics.ValidateBinaryIntegerEndianBody(mi);
                CoreIntrinsics.ValidatePrimitiveParseBody(mi);
                CoreIntrinsics.ValidateDecimalBinaryBody(mi);
                CoreIntrinsics.ValidatePrimitiveWideConversionBody(mi);
                CoreIntrinsics.ValidateVectorAlignment(mi);
                CoreIntrinsics.ValidateConcreteVectorWrapper(mi);
                CoreIntrinsics.ValidateVectorAsCallable(mi);
                if (CoreIntrinsics.BrPrimitiveBigMul.Matches(mi)
                    || CoreIntrinsics.BrNativeIntegerEndian.Matches(mi)
                    || CoreIntrinsics.BrNativeIntegerParse.Matches(mi)) return mi;
                NoteObfuscationMethod(mi);
                CoreIntrinsics.ValidateKnownConstantCallable(mi);
                // System.Exception::get_Message is cut as intrinsic (below), but a call to
                // it — even the non-virtual base.Message inside an override — means the
                // used-virtual × allocated-type cross product must reach every allocated
                // exception type's get_Message override, so `ex.Message` on a base-typed
                // receiver (which folds to the dispatching runtime helper) finds it. Over-
                // reaching on the non-virtual form is harmless.
                ReachExceptionGetMessage(mi);
                if (CoreIntrinsics.IsTaskExceptionSetterName(mi.Name)
                    && CoreIntrinsics.IsTaskCompletionSourceDefinition(mi.Module,
                        mi.Module.Reader.GetMethodDefinition(h).GetDeclaringType()))
                    ReachTaskExceptionSequence(mi.Name, mi.Signature);
                if (CoreIntrinsics.MdMemberInfoProperty.Matches(mi)
                    || CoreIntrinsics.MdTypeAttributeFlags.Matches(mi))
                    ReachUsedVirtual(mi);
                CoreIntrinsics.ValidateDelegateCallableBody(mi);
                if (CoreIntrinsics.BrDelegateCallable.Matches(mi)) return mi;
                if (CoreIntrinsics.IsWaitHandleTimeoutConversion(mi)
                    || CoreIntrinsics.IsDateTimeCultureManagedBody(mi)
                    || CoreIntrinsics.IsTextInfoTitleCaseBody(mi)
                    || CoreIntrinsics.IsTextInfoCasing(mi)
                    || CoreIntrinsics.IsReflectionManagedBody(mi)
                    || CoreIntrinsics.IsInvariantCompareInfoGetter(mi)
                    || CoreIntrinsics.IsRuntimeTypeHandleCopy(mi)
                    || CoreIntrinsics.IsRuntimeTypeIntroducedMethodsFactory(mi)
                    || CoreIntrinsics.IsAmbiguousMatchExceptionFactory(mi)
                    || CoreIntrinsics.IsTaskManagedForwarder(mi)
                    || CoreIntrinsics.IsTaskAddException(mi)
                    || CoreIntrinsics.IsTaskFinish(mi)
                    || CoreIntrinsics.IsTaskSchedulerOperation(mi)
                    || CoreIntrinsics.IsInterpolationStaticHelper(mi)
                    || CoreIntrinsics.IsScalarNumericLeaf(mi)
                    || CoreIntrinsics.IsBinaryIntegerEndianBody(mi)
                    || CoreIntrinsics.IsPrimitiveParseBody(mi)
                    || CoreIntrinsics.IsDecimalBinaryBody(mi)
                    || CoreIntrinsics.IsPrimitiveWideConversionBody(mi)
                    || CoreIntrinsics.IsVectorAlignmentManagedBody(mi)
                    || CoreIntrinsics.IsConcreteVectorWrapper(mi)
                    || CoreIntrinsics.IsResourceManagerDefaultType(mi)
                    || CoreIntrinsics.IsPrimitiveElementHelper(mi)
                    || CoreIntrinsics.IsStringNullTerminatedLength(mi)
                    || CoreIntrinsics.IsSearchValuesShuffle(mi)
                    || CoreIntrinsics.IsWaitHandleRawWaitWrapper(mi)
                    || CoreIntrinsics.IsCancellationInvoke(mi)
                    || CoreIntrinsics.IsKnownConstant(mi)
                    || CoreIntrinsics.IsMemberNotFoundExceptionFactory(mi)
                    || CoreIntrinsics.IsNullableTypeQuery(mi)
                    || CoreIntrinsics.IsMemberMetadataDefinitionBase(mi)
                    || CoreIntrinsics.IsCustomAttributeDataConstructorBase(mi)
                    || CoreIntrinsics.BrCoreClrTypeMaterialization.Matches(mi)
                    || CoreIntrinsics.BrNullableReboxing.Matches(mi)
                    || CoreIntrinsics.BrCustomAttributeDataMember.Matches(mi)
                    || CoreIntrinsics.BrRuntimeTypeCacheGenericDefinition.Matches(mi)
                    || CoreIntrinsics.BrRuntimeTypeHandleDeclaringType.Matches(mi)
                    || CoreIntrinsics.BrRuntimeTypeHandleConstructName.Matches(mi)
                    || CoreIntrinsics.BrCoreClrActivationInfo.Matches(mi)
                    || CoreIntrinsics.BrRuntimeTypeDefaultStructCtor.Matches(mi)
                    || CoreIntrinsics.BrRuntimeTypeCreateInstanceOfT.Matches(mi)
                    || CoreIntrinsics.BrRuntimeTypeActualEnum.Matches(mi)
                    || CoreIntrinsics.BrRuntimeTypeDefaultCtor.Matches(mi)
                    || CoreIntrinsics.BrRuntimeTypeGenericFactory.Matches(mi)
                    || CoreIntrinsics.BrStringRawByteReference.Matches(mi)
                    || CoreIntrinsics.BrArrayNativeLength.Matches(mi)
                    || CoreIntrinsics.BrGCHandleCheckUninitialized.Matches(mi)
                    || CoreIntrinsics.BrActivatorNamed.Matches(mi)
                    || CoreIntrinsics.BrActivatorDefault.Matches(mi))
                    return mi;
                // Intrinsic-mapped types are emitted inline, not transpiled, so
                // an intra-assembly call into one (e.g. corelib's Span<T> ->
                // ThrowHelper) is not a reachability edge.
                //
                // This cut deliberately takes ONE of the two intrinsic-type tests —
                // the name table — while the emit route's MethodDefinition arm
                // (MethodCompiler.TranslateCall) also intercepts on
                // ClassInfo.IntrinsicCppName, which additionally catches a nested
                // intrinsic (StringBuilder.ChunkEnumerator) and an
                // adopted async task type. So the cut is NARROWER than the route:
                // route-without-cut, the safe direction of the intercept invariant
                // (AGENTS.md — bloat, never a link error). And here it is not even
                // bloat: the resolved edge dies one asker later, at the drain —
                // Compilation.Reach tests IntrinsicCppName itself and returns before
                // scanning any IL — so the kept edge reaches nothing, compiles
                // nothing, and emits nothing. Widening this cut to the route's
                // two-part test leaves the emitted output byte-identical; widen it
                // only if the drain's guard ever moves.
                // Non-floating primitive Equals(object) is lowered inline. Ask its
                // shape-aware row before the broad intrinsic-type cut so MethodDef
                // calls use the same predicate as their emit route.
                if (CoreIntrinsics.MdPrimitiveEqualsObject.Matches(mi))
                    return null;
                if (CoreIntrinsics.MdIntrinsicType.Matches(mi))
                    return null;
                // A static member of a platform-ISA facade (Sse2, Lzcnt.X64, AdvSimd, …),
                // reached intra-CoreLib: every call is lowered at its site (the same row's
                // arm in MethodCompiler.TranslateCall), so the [Intrinsic] stub body — a
                // self-recursive call the JIT would have replaced — is never an edge.
                if (CoreIntrinsics.MdPlatformIsa.Matches(mi))
                    return null;
                // The sub-word integers' ToString/Parse/TryParse/TryFormat are lowered inline
                // at every call site (the MemberRef branch, the MethodDefinition arm of
                // MethodCompiler.TranslateCall, and the constrained static-virtual dispatch),
                // so their real bodies must NOT be a reachability edge: they reach
                // System.Number.Format*/ParseBinaryInteger and with it the whole numeric
                // formatting/parsing subtree — the biggest remaining console self-host
                // cascade, also reached from SRM's SignatureDecoder.CheckHeader via
                // Byte.TryFormat.
                //
                // ONE predicate names the member set here and at the emit route, so the two
                // askers cannot disagree about which overloads are lowered. A hand-kept
                // second list drifts, and the drift is silent: a list here shorter than the
                // MemberRef arm's keeps an intra-CoreLib TryParse's real body — and the
                // whole ParseBinaryInteger cascade behind it — in the tree, while the
                // identical cross-assembly call is cut.
                //
                // (No wide Int32/UInt32/Int64/UInt64 arm belongs here: those four ARE
                // intrinsic types, so the IsIntrinsicType test above has already returned
                // null for every member of them. The sub-word four are not intrinsic
                // types, which is the whole reason this predicate exists.)
                if (CoreIntrinsics.MdInlinePrimitive.Matches(mi))
                    return null;
                // System.Collections.Comparer.Compare(object,object) is body-intercepted: its
                // real IL (`x as IComparable` -> ArgumentException / CompareInfo, which a boxed
                // primitive cannot satisfy) is NOT a reachability edge. The emit route
                // (MethodCompiler.TranslateCall) and the synthesized body both lower it to
                // dn2cpp_object_compare — the SAME predicate names the member at both askers.
                if (CoreIntrinsics.MdComparerCompare.Matches(mi))
                    return null;
                // The intra-CoreLib runtime primitives lowered inline at every MethodDefinition
                // call site (GC's finalizer/collect/KeepAlive entry points, SpanHelpers.Memmove,
                // Marshal's errno slot + UTF-8 decoder, NativeLibrary.GetSymbol,
                // Interop.GetRandomBytes, the entry-assembly InternalCall): their real
                // FCall/InternalCall/QCall bodies must NOT be a reachability edge.
                //
                // ONE predicate names the member set here and at the emit route
                // (MethodCompiler.TranslateCall -> EmitRuntimePrimitive), so the two askers
                // cannot disagree about which overloads are lowered — and cannot disagree in
                // KIND either: a cut by NAME against a route matching the SIGNATURE deletes
                // the body of an overload upstream adds to one of these families and lowers
                // nothing in its place — a declined route does not fail, it falls through to
                // EmitManagedCall. The transpile SUCCEEDS and the C++ link does not, on an
                // undefined symbol with no cause attached.
                //
                // The predicate is name-keyed, and the emitter is total over it (an unmodeled
                // shape throws there rather than falling out the bottom) — see
                // CoreIntrinsics.LoweredRuntimePrimitive for why a loud throw, not a
                // fall-through, is the right remedy for THIS arm's families.
                if (CoreIntrinsics.MdRuntimePrimitive.Matches(mi))
                    return null;
                // Framework EventSource tracing guards (`if (Log.IsEnabled()) Log.Event(…)`
                // in ConcurrentDictionary's lock path, ArrayPool's Rent/Return, ...):
                // EventSource.IsEnabled() is folded to false and the provider's event
                // methods to no-ops (TryEmitEventSourceNoOp); the provider singleton is
                // never instantiated (its .cctor is skipped in ReachCctor). So neither is
                // a reachability edge — cutting them keeps the EventSource
                // manifest/finalizer cascade (Guid/HexConverter/reflection/
                // ResourceManager/ICU) out of the tree.
                //
                // DEAD in this chain: EventSource is an s_intrinsicTypes member, so the
                // MdIntrinsicType row above has already answered null for every member of
                // it. Kept at its position because the row is real — the emit chain asks
                // it AHEAD of its own intrinsic-type route, where it does fire.
                if (CoreIntrinsics.MdEventSourceIsEnabled.Matches(mi))
                    return null;
                if (CoreIntrinsics.MdFrameworkEventSourceProvider.Matches(mi))
                    return null;
                // Const-folded getters (see CoreIntrinsics.ConstFoldedGetter) are
                // emitted as constants, never as calls. The edge must not exist:
                // GlobalizationMode.get_Invariant's real body reads Settings..cctor
                // -> LoadAppLocalIcu -> InitICUFunctions, the ICU-loading icall
                // cascade, and RuntimeFeature's dynamic-code probes read an
                // AppContext switch defaulting to true — wrong for a native binary.
                if (CoreIntrinsics.MdConstFoldedGetter.Matches(mi))
                    return null;
                // Const-folded string-returning calls (see
                // CoreIntrinsics.ConstFoldedStringCall) are emitted as literals, never as
                // calls. These are the Windows-CoreLib TimeZoneInfo display-name
                // internals, whose real bodies reach User32.LoadString and
                // CultureInfo.get_Parent. Unlike the getters above, BranchLiveness cannot
                // reach them at all: the win-x64 GetUtcStandardDisplayName is guarded by
                // TimeZoneInfo.get_Invariant (not in the fold table) and wraps its
                // registry read in a `using (RegistryKey)`, so every dead offset sits
                // inside an exception region — the one shape BranchLiveness bails on by
                // design. The POSIX body of the same name folds itself and does not need
                // this row; it matches it anyway, harmlessly, on the same constant.
                if (CoreIntrinsics.MdConstFoldedStringCall.Matches(mi))
                    return null;
                // Regex.Compile is folded to a dead null factory
                // (TryEmitRegexCompileFold — its const-folded dynamic-code guard is
                // false, so RegexOptions.Compiled degrades to the interpreter, the
                // IL2CPP/NativeAOT posture). Not a reachability edge; cutting it plus
                // the backstop over the compiled-regex classes themselves — which
                // CoreIntrinsics.LoweredRuntimePrimitive now names, so the same predicate
                // cuts them here and fails loudly at the emit route — keeps RegexCompiler
                // and the whole System.Reflection.Emit closure out of the tree. Cut and
                // route share the row (name + IsStatic), so they cannot disagree.
                if (CoreIntrinsics.MdRegexCompileFold.Matches(mi))
                    return null;
                // The System.Environment OVERLOADS lowered to a dn2cpp_env_* /
                // _process_path / _environment_* helper are not a reachability edge: their
                // real bodies are the Kernel32/registry P/Invoke branch (reached
                // intra-corelib from AppContextConfigHelper <- SafeFileHandle..cctor on the
                // real file-I/O path), the Interop.Sys QCall for the host's cached startup
                // path, the _Exit InternalCall plus CLR shutdown plumbing, and the
                // fail-fast InternalCall — the last of these an overload FAMILY, since the
                // public pair forwards to the internal three-argument form, that to a
                // StackCrawlMark forwarder, and that to the InternalCall no native binary
                // can call (reached intra-corelib from ExecutionContext.OnValuesChanged).
                //
                // The SAME predicate answers the emit route — a private list here is how
                // a member gets cut with no MethodDefinition route to lower it.
                //
                // The row's TypeGate is deliberate, and it is not a second list: invoking
                // the predicate unconditionally would allocate a sig-thunk closure per
                // MethodDef call in the innermost scan loop, so the gate short-circuits
                // every non-Environment callee out before it. The predicate re-tests the
                // type name itself; a duplicated type name cannot drift, a duplicated
                // MEMBER SET is what can.
                if (CoreIntrinsics.MdToolProcess.Matches(mi))
                    return null;
                if (CoreIntrinsics.MdEnvMember.Matches(mi))
                    return null;
                // Admitting these bodies reaches AES and PBKDF2 imports nothing defines;
                // MethodCompiler.TranslateCall throws at the site through the same row.
                if (CoreIntrinsics.MdAbsentWinZipAes.Matches(mi))
                    return null;
                // SerializationInfo.ThrowIfDeserializationInProgress is a no-op (no
                // BinaryFormatter deserialization ever runs in a dn2cpp binary; see the
                // MethodDefinition intercept in MethodCompiler.TranslateCall). Its real
                // body pulls AsyncLocal<bool> -> ExecutionContext.GetLocalValue ->
                // Thread internals, so it must NOT be a reachability edge.
                if (CoreIntrinsics.MdDeserializationGuard.Matches(mi))
                    return null;
                // ExecutionContext.Capture() is lowered to the null "nothing to flow"
                // encoding (see the MethodDef intercept in MethodCompiler.TranslateCall);
                // its real body reads Thread._executionContext on the intrinsic Thread
                // model (no transpiled struct), so it must NOT be a reachability edge.
                // Reached from the thread-pool work-item schedulers
                // (ThreadPoolValueTaskSource.QueueToThreadPool) on the file-backed
                // async path.
                if (CoreIntrinsics.MdExecutionContextCapture.Matches(mi))
                    return null;
                if (CoreIntrinsics.MdExecutionContextRun.Matches(mi))
                    return null;
                // SynchronizationContext.get_Current / SetSynchronizationContext are
                // the same shape — lowered to the per-thread runtime slot
                // (dn2cpp_sync_ctx_get/set; see the intercepts in
                // MethodCompiler.TranslateCall); the real bodies read/write
                // Thread._synchronizationContext on the intrinsic Thread model.
                // get_Current is reached from ManualResetValueTaskSourceCore.
                // OnCompleted's scheduling-context capture arm via the
                // IValueTaskSource bridge.
                if (CoreIntrinsics.MdSyncContextSlot.Matches(mi))
                    return null;
                // The non-generic MemoryMarshal.GetArrayDataReference(Array) reached
                // intra-CoreLib: its real body is RuntimeHelpers.GetMethodTable BaseSize
                // pointer math, and GetMethodTable is a member of the intrinsic type
                // RuntimeHelpers with no mapping — so an uncut edge is not bloat, it is
                // a loud transpile failure at the first CoreLib body that steps on it
                // (Marshal.UnsafeAddrOfPinnedArrayElement). The emit route
                // (MethodCompiler.TranslateCall) asks THIS SAME row.
                if (CoreIntrinsics.MdMemoryMarshalArrayData.Matches(mi))
                    return null;
                if (CoreIntrinsics.MdMarshalStructureToPtr.Matches(mi))
                    return null;
                return mi;
            }
            case HandleKind.MethodSpecification:
            {
                RejectVectorValueMethodSpecification(module, (MethodSpecificationHandle)handle, ctx);
                RejectScalarNumericLeafMethodSpecification(module, (MethodSpecificationHandle)handle, ctx);
                RejectVectorAlignmentMethodSpecification(module, (MethodSpecificationHandle)handle, ctx);
                RejectVectorLerpMethodSpecification(module, (MethodSpecificationHandle)handle, ctx);
                RejectVectorLogMethodSpecification(module, (MethodSpecificationHandle)handle, ctx);
                RejectConcreteVectorWrapperMethodSpecification(module, (MethodSpecificationHandle)handle, ctx);
                if (TryResolveGuardedVectorAsSpecForScan(module, (MethodSpecificationHandle)handle, ctx) is { } vectorAs)
                    return vectorAs;
                if (TryResolveVectorMagnitudeSpecForScan(module, (MethodSpecificationHandle)handle, ctx) is { } vectorMagnitude)
                    return vectorMagnitude;
                if (TryResolveGenericVectorEstimateSpec(module, (MethodSpecificationHandle)handle, ctx) is { } genericEstimate)
                    return genericEstimate;
                // A generic method on an intrinsic-mapped type (e.g. Unsafe.Add<T>)
                // is emitted inline, not transpiled, so it is not a reachability
                // edge. The spec's method is a MemberRef when the call
                // crosses assemblies and a MethodDef when it stays within one
                // (e.g. corelib's Span<T> -> Unsafe.Add<T>).
                var ms = module.Reader.GetMethodSpecification((MethodSpecificationHandle)handle);
                if (TryResolveVectorAlignedSpec(module, (MethodSpecificationHandle)handle, ctx) is { } aligned)
                    return aligned;
                if (TryResolveVectorManagedThrowSpec(module, (MethodSpecificationHandle)handle, ctx) is { } vectorGuard)
                    return vectorGuard;
                if (TryResolveRangeThrowManagedSpec(module, (MethodSpecificationHandle)handle, ctx) is { } rangeThrow)
                    return rangeThrow;
                if (IsKnownConstantSpec(module, ms))
                    return ResolveMethodSpec(module, (MethodSpecificationHandle)handle, ctx);
                // AsyncTaskMethodBuilder.Start<TSM> / .AwaitUnsafeOnCompleted are
                // emitted inline. Both drive TSM.MoveNext (Start synchronously,
                // AwaitUnsafeOnCompleted by registering it as a continuation), so
                // their reachability edge is that MoveNext; nothing else.
                // AsyncIteratorMethodBuilder names the synchronous driver MoveNext<TSM>
                // rather than Start<TSM> — same shape, same edge.
                if (IsAsyncBuilderSpec(module, ms, ctx))
                {
                    var margs = ms.DecodeSignature(SigProvider, ctx).ToArray();
                    return MethodSpecMethodName(module, ms) switch
                    {
                        "Start" or "MoveNext" when margs.Length > 0 => StateMachineMoveNext(margs[0]),
                        "AwaitUnsafeOnCompleted" when margs.Length > 0 => StateMachineMoveNext(margs[^1]),
                        _ => null,
                    };
                }
                // Each row below is the SAME row the emit route asks
                // (MethodCompiler.TranslateCall's MethodSpecification arm), referenced here
                // at THIS chain's own position — the descriptor registry is a shared truth
                // source, not a shared walk order (see NameKeyedIntercept). The method name
                // is read once: it is a pure reader.GetString, no decode.
                if (MethodSpecParentTypeName(module, ms) is { } pn)
                {
                    // MethodSpecMethodName always answers (it degrades to "" for a handle
                    // kind that names no method), so it is read into a local rather than
                    // pattern-matched: `is { }` on a non-nullable string would read as a
                    // null case that exists.
                    string msName = MethodSpecMethodName(module, ms);
                    if (CoreIntrinsics.IsIntrinsicType(pn)
                        // MemoryExtensions.Contains/IndexOf/SequenceEqual are emitted inline
                        // as a scalar loop; their real SIMD bodies pull in
                        // Unsafe.BitCast / IsBitwiseEquatable, so they must NOT be a
                        // reachability edge.
                        || CoreIntrinsics.MsMemoryExtScan.Matches(pn, msName)
                        // ContainsAny[Except] are emitted inline only in their
                        // SearchValues<T> 2-arg shape (a runtime set scan), so only that
                        // overload is cut here; the [Last]IndexOfAnyExcept forms are all
                        // inline scalar scans (row above) — their real SIMD bodies
                        // miscompute, they must NOT be a reachability edge either. The row
                        // owns the name set; the shape test is the one shared call to
                        // IsMemoryExtSearchValuesForm, which the emit route makes too (it
                        // needs this asker's own generic context, so it cannot be a row).
                        || (CoreIntrinsics.MsMemoryExtSearchValues.Matches(pn, msName)
                            && IsMemoryExtSearchValuesForm(module, ms, ctx))
                        // Enum reflection-lite: GetValues/GetNames/GetName/Parse/
                        // TryParse/IsDefined are lowered inline from the (name, value)
                        // table; their real bodies route through the reflection metadata
                        // stack (ArrayPool/EventSource/Calli), so they are NOT an edge.
                        || CoreIntrinsics.MsEnumStatics.Matches(pn, msName)
                        || CoreIntrinsics.IsBuilderFormattingSpec(module, ms, pn, msName)
                        // Activator.CreateInstance<T>() is lowered inline to `new T()`;
                        // its real body reflects, so it is not an edge — the
                        // scan reaches T's ctor + allocated type instead (see below).
                        || CoreIntrinsics.MsActivatorCreateInstance.Matches(pn, msName)
                        // GC array allocation uses the non-moving runtime's ordinary arrays,
                        // not CoreCLR's type-handle/QCall allocation path.
                        || CoreIntrinsics.MsGcAllocateArray.Matches(pn, msName)
                        // VectorMath.Min/Max<...> is folded to a zero vector (its
                        // ISimdVector.LessThan body is the SIMD carve-out); the dead vector
                        // fast path is never a reachability edge. The route is
                        // EmitManagedCall's fold, which asks the same row.
                        || CoreIntrinsics.MsVectorMathMinMax.Matches(pn, msName)
                        // Marshal.{SizeOf,PtrToStructure,StructureToPtr,OffsetOf}<T>
                        // are lowered inline to sizeof / a value copy /
                        // offsetof; their real bodies reflect / P-Invoke into the marshaller,
                        // so they are NOT a reachability edge.
                        // Marshal.GetFunctionPointerForDelegate<T>/GetDelegateForFunctionPointer<T>
                        // lower to the generated per-delegate-type thunk-pool helpers; their
                        // real bodies are QCalls into the native marshaller, so they are NOT
                        // a reachability edge either.
                        || CoreIntrinsics.MsMarshalGenerics.Matches(pn, msName)
                        // INumberBase<T>.CreateTruncating/CreateChecked/CreateSaturating<TOther>
                        // on a concrete integer primitive: lowered inline to a
                        // numeric cast. The real bodies route through INumberBase TryConvert*
                        // (an InternalCall), so they are NOT a reachability edge. The 32/64-bit
                        // targets already cut via IsIntrinsicType; this covers the sub-word
                        // primitive targets (Byte/SByte/Int16/UInt16) that aren't intrinsic types.
                        || CoreIntrinsics.MsCreateConversion.Matches(pn, msName)
                        // Int128/UInt128.CreateTruncating<TOther> — transpiled structs, not
                        // primitives, so the row above misses them; their real body branches to
                        // TOther.TryConvertToTruncating (an InternalCall), so it is NOT an edge.
                        // Lowered inline to the sign/zero-extending widening.
                        || CoreIntrinsics.MsInt128CreateConversion.Matches(pn, msName))
                        return null;
                }
                // A generic method on a base-image type the patch converter never
                // loads (e.g. Counter.Echo<int>): like any external member it is not
                // a reachability edge — the base image carries the instantiation (a
                // hotupdate-refs.txt method root) and --emit-patch binds it as a
                // MethodSpecification import. Mirror the non-generic external-call
                // cut (TryResolveMemberRefMethod): an unloaded TypeRef declaring type
                // → null. In the normal pipeline the type resolves, so this is a
                // no-op and ResolveMethodSpec runs unchanged.
                if (ms.Method.Kind == HandleKind.MemberReference)
                {
                    var mm = module.Reader.GetMemberReference((MemberReferenceHandle)ms.Method);
                    if (mm.Parent.Kind == HandleKind.TypeReference
                        && ResolveTypeRef(module, (TypeReferenceHandle)mm.Parent)?.Class is null)
                        return null;
                }
                return ResolveMethodSpec(module, (MethodSpecificationHandle)handle, ctx);
            }
            case HandleKind.MemberReference:
            {
                if (TryResolveTaskLifecycleReference(module, (MemberReferenceHandle)handle, ctx) is { } taskPromise) return taskPromise;
                if (TryResolveDelegateCallableReference(module, (MemberReferenceHandle)handle, ctx) is { } delegateBody) return delegateBody;
                if (TryResolveNullableTypeQuery(module, (MemberReferenceHandle)handle, ctx) is { } query) return query;
                ValidateNumericMemberRefOwner(module, (MemberReferenceHandle)handle, ctx);
                if (TryResolveScalarNumericLeafReference(module, (MemberReferenceHandle)handle, ctx) is { } scalarNumericLeaf) return scalarNumericLeaf;
                if (TryResolveUnsupportedAlignedReference(module, (MemberReferenceHandle)handle, ctx) is { } unsupportedAligned) return unsupportedAligned;
                if (TryResolveVectorAlignmentReference(module, (MemberReferenceHandle)handle, ctx) is { } alignment) return alignment;
                if (TryResolveConcreteVectorWrapperReference(module, (MemberReferenceHandle)handle, ctx) is { } concreteWrapper) return concreteWrapper;
                RejectBareVectorAsReference(module, (MemberReferenceHandle)handle, ctx);
                var mr = module.Reader.GetMemberReference((MemberReferenceHandle)handle);
                string mrName = module.Reader.GetString(mr.Name);
                if (CoreIntrinsics.IsTaskExceptionSetterName(mrName)
                    && DeclaringDefinitionOf(module, handle) is { } exceptionOwner
                    && CoreIntrinsics.IsTaskCompletionSourceDefinition(exceptionOwner.Module, exceptionOwner.Handle))
                    ReachTaskExceptionSequence(mrName, mr.DecodeMethodSignature(SigProvider, ctx));
                if (FeatureGuardReferenceValue(module, mr, mrName) is not null)
                    return null;
                if (mr.Parent.Kind == HandleKind.TypeSpecification)
                {
                    var parent = module.Reader.GetTypeSpecification((TypeSpecificationHandle)mr.Parent).DecodeSignature(SigProvider, ctx);
                    if (parent.Kind == TypeKind.SZArray || parent.Kind == TypeKind.MDArray)
                        return null; // array intrinsics
                    // A member on a closed generic instantiation of a base-image
                    // type (hot-update patch converter): the type is monomorphized
                    // in the base image, not transpiled here — like any external
                    // member, it is not a reachability edge.
                    if (parent.Kind == TypeKind.ExternalGeneric)
                        return null;
                    // A member on a generic Task-family async type (Task<T>,
                    // AsyncTaskMethodBuilder<T>, TaskAwaiter<T>) is emitted inline,
                    // not transpiled.
                    if (parent is { Kind: TypeKind.Class, Class.IntrinsicCppName: not null })
                        return null;
                    // Span<T>/ReadOnlySpan<T> instance bulk methods (Clear/Fill/CopyTo/
                    // ToArray) are emitted inline as element loops; their real
                    // SpanHelpers/Buffer.Memmove bodies must NOT be a reachability edge.
                    if (parent is { Kind: TypeKind.Class, Class: { } sc }
                        && GenericDefFullName(sc) is "System.Span" or "System.ReadOnlySpan"
                        && mrName is "Clear" or "Fill" or "CopyTo" or "TryCopyTo" or "ToArray")
                        return null;
                    return ResolveMemberRefMethod(module, (MemberReferenceHandle)handle, ctx);
                }
                // Every cut below probes the same MemberReference's parent type
                // name; read it once (a pure metadata read).
                string? mrParent = MemberRefParentTypeName(module, (MemberReferenceHandle)handle);
                if (CoreIntrinsics.IsThreadingPrivateName(mrParent, mrName))
                    return ResolveMemberRefMethod(module, (MemberReferenceHandle)handle, ctx);
                if (mrParent == "System.Threading.WaitHandle" && mrName == "ToTimeoutMilliseconds")
                {
                    var helper = ResolveMemberRefMethod(module, (MemberReferenceHandle)handle, ctx);
                    if (CoreIntrinsics.IsWaitHandleTimeoutConversion(helper)) return helper;
                }
                if (TryResolveTextInfoCasingReference(module, (MemberReferenceHandle)handle, ctx) is { } textCasing)
                    return textCasing;
                if (CoreIntrinsics.IsDateTimeCultureMemberName(mrParent, mrName)
                    && (mr.Parent.Kind == HandleKind.TypeDefinition
                        || mr.Parent.Kind == HandleKind.TypeReference
                            && ResolveTypeRef(module, (TypeReferenceHandle)mr.Parent)?.Class is not null))
                {
                    var helper = ResolveMemberRefMethod(module, (MemberReferenceHandle)handle, ctx);
                    if (CoreIntrinsics.IsDateTimeCultureManagedBody(helper)) return helper;
                }
                if (mrParent == "System.Threading.CancellationTokenSource" && mrName == "Invoke")
                {
                    var helper = ResolveMemberRefMethod(module, (MemberReferenceHandle)handle, ctx);
                    if (CoreIntrinsics.IsCancellationInvoke(helper)) return helper;
                }
                if (mrParent == "System.Threading.WaitHandle"
                    && mrName is "WaitMultipleIgnoringSyncContext" or "WaitMultipleIgnoringSyncContextCore"
                        or "<WaitMultipleIgnoringSyncContext>g____PInvoke|2_0")
                {
                    var helper = ResolveMemberRefMethod(module, (MemberReferenceHandle)handle, ctx);
                    if (CoreIntrinsics.IsWaitHandleRawWaitWrapper(helper) || CoreIntrinsics.IsWaitHandleRawWaitImport(helper))
                        return helper;
                }
                if (mrParent == "System.String" && mrName is "GetRawStringDataAsUInt8" or "wcslen")
                {
                    var helper = ResolveMemberRefMethod(module, (MemberReferenceHandle)handle, ctx);
                    if (CoreIntrinsics.IsStringPrivateEntryPoint(helper)) return helper;
                }
                if (mrParent == "System.Buffers.SearchValues" && mrName == "ShuffleNativeModified")
                {
                    var helper = ResolveMemberRefMethod(module, (MemberReferenceHandle)handle, ctx);
                    if (CoreIntrinsics.IsSearchValuesShuffle(helper)) return helper;
                }
                if (mrParent == "System.RuntimeTypeHandle" && mrName == "CreateInstanceForAnotherGenericParameter")
                {
                    var helper = ResolveMemberRefMethod(module, (MemberReferenceHandle)handle, ctx);
                    if (CoreIntrinsics.BrRuntimeTypeGenericFactory.Matches(helper)) return helper;
                }
                if (mrParent == "System.Array" && mrName == "get_NativeLength")
                {
                    var helper = ResolveMemberRefMethod(module, (MemberReferenceHandle)handle, ctx);
                    if (CoreIntrinsics.BrArrayNativeLength.Matches(helper)) return helper;
                }
                if (mrParent == "System.Runtime.InteropServices.GCHandle" && mrName == "CheckUninitialized")
                {
                    var helper = ResolveMemberRefMethod(module, (MemberReferenceHandle)handle, ctx);
                    if (CoreIntrinsics.BrGCHandleCheckUninitialized.Matches(helper)) return helper;
                }
                if (mrParent == "System.Resources.ResourceManager" && mrName == "IsDefaultType")
                {
                    var helper = ResolveMemberRefMethod(module, (MemberReferenceHandle)handle, ctx);
                    if (CoreIntrinsics.IsResourceManagerDefaultType(helper)) return helper;
                }
                if (mrParent == "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler"
                    && CoreIntrinsics.IsInterpolationStaticHelperName(mrName))
                {
                    var helper = ResolveMemberRefMethod(module, (MemberReferenceHandle)handle, ctx);
                    if (CoreIntrinsics.IsInterpolationStaticHelper(helper)) return helper;
                }
                // Some cuts below need the OVERLOAD, not just the name — an intercept that
                // lowers one overload of a method must not cut the edge to the others.
                // Decode the signature at most once per token, and only once a cut whose
                // parent-name test already matched actually asks: a decode is not free (it
                // mints the closed generics the signature names; see AGENTS.md).
                MethodSignature<TypeDesc>? mrSig = null;
                MethodSignature<TypeDesc> Sig() => mrSig ??= mr.DecodeMethodSignature(SigProvider, GenericContext.Empty);
                // Resolve the TypeRef parent to recognize nested intrinsic types such as Lock.Scope.
                // The same resolve-and-test also cuts every member of a platform-ISA facade
                // referenced cross-assembly (an app's Sse2.Add, Lzcnt.X64.LeadingZeroCount,
                // AdvSimd.IsSupported): the MemberRef arm has no MethodInfo for the
                // MdPlatformIsa row, so this is its cut half, paired with the
                // post-resolution MdPlatformIsa reference in MethodCompiler.TranslateCall.
                if (mr.Parent.Kind == HandleKind.TypeReference
                    && ResolveTypeRef(module, (TypeReferenceHandle)mr.Parent)?.Class is { } pc
                    && (pc.IntrinsicCppName is not null || pc.PlatformIsa is not null))
                    return null;
                // Non-generic Enum reflection statics taking a runtime Type
                // (GetNames/GetName/IsDefined/Parse/TryParse/GetUnderlyingType/GetValues) —
                // the per-enum runtime table; the generic Enum.*<T> forms are cut in the
                // MethodSpecification case above. ONE predicate, shared with the emit route.
                if (CoreIntrinsics.MrEnumStatics.Matches(mrParent, mrName, Sig))
                    return null;
                // SynchronizationContext.get_Current / SetSynchronizationContext — the
                // per-thread runtime slot; instance members (Post/Send) transpile.
                if (CoreIntrinsics.MrSyncContextSlot.Matches(mrParent, mrName, Sig))
                    return null;
                // ExecutionContext capture is represented by null across all pool hops.
                if (CoreIntrinsics.MrExecutionContextCapture.Matches(mrParent, mrName, Sig))
                    return null;
                if (CoreIntrinsics.MrExecutionContextRun.Matches(mrParent, mrName, Sig))
                    return null;
                // NativeMemory's C-heap wrappers / memset / memmove — InternalCall /
                // P-Invoke into the unmanaged allocator, never an edge.
                if (CoreIntrinsics.MrNativeMemory.Matches(mrParent, mrName, Sig))
                    return null;
                // The non-generic MemoryMarshal.GetArrayDataReference(Array) overload only
                // (GenericParameterCount == 0); the generic form is a MethodSpecification.
                if (CoreIntrinsics.MrMemoryMarshalArrayData.Matches(mrParent, mrName, Sig))
                    return null;
                // The Marshal surface (heap alloc/free/copy, SizeOf / PtrToStructure /
                // StructureToPtr / OffsetOf, the cached last-error slot, the CoTaskMem
                // reallocators, the PtrToString / StringTo / ZeroFree decoders/encoders,
                // the typed Read*/Write* accessors). Real bodies reflect
                // / P-Invoke / FCall. ONE predicate, shared with the emit route: there is
                // no second copy of the name set to drift.
                if (CoreIntrinsics.MrMarshalInterop.Matches(mrParent, mrName, Sig))
                    return null;
                // The System.GC CUT family (shape-gated: SuppressFinalize / ReRegisterForFinalize
                // / GetTotalAllocatedBytes take one arg,
                // WaitForPendingFinalizers / GetAllocatedBytesForCurrentThread none). The
                // predicate is shared with the emit route, so the two cannot disagree about
                // which overloads are lowered. KeepAlive is EMIT-ONLY (route-without-cut), so
                // the resolver deliberately does NOT reference MrGcKeepAlive — its real body
                // must stay in the tree. SpanHelpers.Memmove (-> std::memmove) is cut just below.
                if (CoreIntrinsics.MrGc.Matches(mrParent, mrName, Sig))
                    return null;
                // Object.Finalize(): the compiler-generated base call in a C# destructor's
                // finally block; the MemberRef form (own-code destructors compiled against a
                // BCL that is not loaded, e.g. the GDExtension pipeline) is not an edge.
                if (CoreIntrinsics.MrObjectFinalize.Matches(mrParent, mrName, Sig))
                    return null;
                // SpanHelpers.Memmove — reach-only belt to the MethodDefinition
                // RuntimePrimitive route (SpanHelpers is internal, so no cross-assembly
                // MemberRef occurs; the emitter never sees this MemberRef shape).
                if (CoreIntrinsics.MrSpanHelpersMemmove.Matches(mrParent, mrName, Sig))
                    return null;
                // Buffer.BlockCopy / ByteLength / Get/SetByte -> dn2cpp_buffer_* — their real
                // bodies reach the Array.NativeLength / GetElementSize InternalCalls, and
                // Get/SetByte's the non-generic MemoryMarshal.GetArrayDataReference(Array).
                if (CoreIntrinsics.MrBufferExtent.Matches(mrParent, mrName, Sig))
                    return null;
                // Encoding.GetString (Encoding / UTF8Encoding / UnicodeEncoding) — cutting it
                // collapses the whole String.CreateStringFromEncoding -> SIMD UTF-8 transcode
                // subtree. Name+type cut (reach) / name gate + shape-total-throw (emit). The
                // encoding-creation path (get_UTF8 / get_Unicode) is deliberately NOT cut.
                if (CoreIntrinsics.MrEncodingGetString.Matches(mrParent, mrName, Sig))
                    return null;
                // The MemoryExtensions.ToUpperInvariant/ToLowerInvariant OVERLOADS lowered
                // inline to the runtime BMP invariant fold are NOT a reachability edge — the
                // real bodies reach GlobalizationMode.get_Invariant -> LoadICU /
                // InitICUFunctions. The SAME predicate answers the emit route, which is the
                // point: a cut on the NAME with a route testing the SHAPE lets an overload
                // the route declines fall through to a body the cut already deleted
                // — an undefined symbol at C++ LINK time, not a transpile error.
                if (CoreIntrinsics.MrSpanCaseFold.Matches(mrParent, mrName, Sig))
                    return null;
                // The System.IO.Path / System.IO.File OVERLOADS the call site lowers inline to
                // a dn2cpp_path_* / dn2cpp_file_* helper are not a reachability edge — the
                // emitter never calls their real bodies, which pull in the file-I/O +
                // globalization cascade (the biggest self-host gap cut, and what keeps the
                // transpiler's own build off it).
                //
                // The SAME predicate answers the emit route (MethodCompiler.TranslateCall), and
                // that is the whole point: the two cannot disagree about which overloads are
                // lowered. Cutting an edge the emitter does NOT lower is not a transpile error
                // — it is a call emitted against a body nothing put in the tree, i.e. an
                // undefined symbol at C++ LINK time, discovered long after the transpile said
                // it succeeded. Every overload the predicate declines (the ReadOnlySpan<char>
                // Path ops, params Combine, the Encoding File overloads) IS an edge and
                // transpiles from real BCL IL.
                if (CoreIntrinsics.MrIoMember.Matches(mrParent, mrName, Sig))
                    return null;
                // The System.Environment OVERLOADS lowered to a dn2cpp_env_* / _process_path /
                // _environment_* helper are not a reachability edge: their real bodies are the
                // Kernel32/registry P/Invoke branch, the _Exit InternalCall plus CLR shutdown
                // plumbing, and the CLR fail-fast InternalCall.
                //
                // The SAME predicate answers the emit route. A cut on the NAME against a
                // SIGNATURE-matched emit table drops an overload like
                // GetEnvironmentVariable(string, EnvironmentVariableTarget) in the gap —
                // body deleted, shape declined, the call lands on EmitIntrinsic's throw
                // with the fallback already gone — and disagrees with the MethodDefinition
                // arm below, which gates by shape: the intra-CoreLib call transpiles, the
                // identical cross-assembly one does not.
                if (CoreIntrinsics.MrToolProcess.Matches(mrParent, mrName, Sig))
                    return null;
                if (CoreIntrinsics.MrEnvMember.Matches(mrParent, mrName, Sig))
                    return null;
                // AppContext.BaseDirectory -> the running executable's directory; its real
                // getter falls back to Assembly.GetEntryAssembly()?.Location, unanswerable
                // in a native binary. Only this member; the switch/data accessors transpile.
                if (CoreIntrinsics.MrAppContextBaseDir.Matches(mrParent, mrName, Sig))
                    return null;
                // Directory.Exists / GetCurrentDirectory / SetCurrentDirectory. (CreateDirectory
                // is deliberately NOT cut — callers deref the returned DirectoryInfo, so its
                // real body transpiles, matching the intra-CoreLib MethodDef path.)
                if (CoreIntrinsics.MrDirectory.Matches(mrParent, mrName, Sig))
                    return null;
                // Byte/SByte/Int16/UInt16 ToString/Parse/TryParse/TryFormat are lowered inline
                // to dn2cpp_int_to_string / dn2cpp_format_int|uint / dn2cpp_try_format_int|uint_c
                // and the width-parameterized NumberStyles engine (mirroring Int32/Int64, which
                // are intrinsic types). The sub-word primitives are NOT intrinsic types, so
                // without this their real System.Number.Format*/ParseBinaryInteger bodies are a
                // reachability edge dragging in the whole numeric-formatting/parsing subtree
                // (NumberFormatInfo / Math.DivRem / IUtfChar.CastFrom / Buffer.BulkMove /
                // FastAllocateString) — the biggest remaining console-self-host cascade.
                //
                // The SAME predicate names the member set at the emit route, and at the
                // constrained static-virtual dispatch and its reach twin. Unlike Path/File
                // these deliberately do NOT fall through — the fall-through IS the cascade the
                // cut exists to avoid — so the emit table covers CoreLib's whole surface and
                // an overload beyond it fails loudly, naming the shape.
                if (CoreIntrinsics.MrInlinePrimitive.Matches(mrParent, mrName, Sig))
                    return null;
                // Non-floating primitive Equals(object), shape-keyed so Equals(T) is not cut.
                if (CoreIntrinsics.MrPrimitiveEqualsObject.Matches(mrParent, mrName, Sig))
                    return null;
                // System.Collections.Comparer.Compare — body-intercepted, cut here so the real
                // IL's `x as IComparable`/CompareInfo/throw subtree is not a reachability edge; the
                // emit route lowers it to dn2cpp_object_compare. Same predicate as the MethodDef arm
                // and MethodCompiler.TranslateCall.
                if (CoreIntrinsics.MrComparerCompare.Matches(mrParent, mrName, Sig))
                    return null;
                // The WIDE integer primitives' TryFormat (span-write formatter). They are
                // intrinsic types, so their members are already cut; this is the belt to that
                // braces, and it exists because SRM's SignatureDecoder.CheckHeader reaches
                // Byte.TryFormat from dn2cpp's own Compilation.Build — the dominant remaining
                // console-self-host cascade if the real System.Number.TryFormat* body (
                // TryFormatUInt32 / Int32ToHexChars / UInt32ToDecChars→Math.DivRem /
                // NumberFormatInfo getters / IUtfChar.CastFrom / Span.TryCopyTo→Buffer.BulkMove /
                // FastAllocateString / UInt32.LeadingZeroCount) were ever an edge.
                if (CoreIntrinsics.MrWideIntTryFormat.Matches(mrParent, mrName, Sig))
                    return null;
                // Const-folded getters referenced cross-assembly (the MemberRef form
                // of the CoreIntrinsics.ConstFoldedGetter cut in the MethodDefinition
                // branch): RuntimeFeature's public dynamic-code probes arrive this
                // way from Regex/STJ under --auto-ref. The call site folds to a
                // constant, so the getter body is never needed.
                if (CoreIntrinsics.MrConstFoldedGetter.Matches(mrParent, mrName, Sig))
                    return null;
                // TextWriter.Write/WriteLine must stay reachable for virtual dispatch.
                // Only a statically known Console.Error receiver takes the emit fast path.
                // System.Exception::get_Message: cut as intrinsic (TryResolveMemberRefMethod
                // returns null for the intrinsic parent), but reach the used-virtual so a
                // base-typed `ex.Message` dispatches the derived override — the MemberRef
                // form of the MethodDef reach above. Resolve the real base MethodInfo (the
                // non-Try resolver does so even for an intrinsic parent) to cross it.
                if (mrParent == "System.Exception" && mrName == "get_Message")
                {
                    try { ReachExceptionGetMessage(ResolveMemberRefMethod(module, (MemberReferenceHandle)handle, ctx)); }
                    catch (NotSupportedException e) when (!IsMustEscape(e)) { }
                    return null;
                }
                // Non-generic parent: reach the real method when it resolves to a
                // loaded (non-intrinsic) BCL type; otherwise treat as intrinsic.
                if ((CoreIntrinsics.IsMemberInfoPropertyName(mrParent, mrName)
                        || CoreIntrinsics.IsTypeAttributeFlagsName(mrParent, mrName))
                    && (mr.Parent.Kind == HandleKind.TypeDefinition
                        || mr.Parent.Kind == HandleKind.TypeReference
                            && ResolveTypeRef(module, (TypeReferenceHandle)mr.Parent)?.Class is not null))
                {
                    var property = ResolveMemberRefMethod(module, (MemberReferenceHandle)handle, ctx);
                    if (CoreIntrinsics.MdMemberInfoProperty.Matches(property)
                        || CoreIntrinsics.MdTypeAttributeFlags.Matches(property))
                    {
                        ReachUsedVirtual(property);
                        return null;
                    }
                }
                MethodInfo? resolved = TryResolveMemberRefMethod(
                    module, (MemberReferenceHandle)handle, ctx);
                if (resolved is not null)
                    NoteObfuscationMethod(resolved);
                if (resolved is not null
                    && (resolved.DeclaringClass.FullName == "System.Runtime.InteropServices.NativeLibrary"
                        || CoreIntrinsics.IsCultureInfoBaseConstructor(resolved)
                        || mrName == "GetTypeCode" && CoreIntrinsics.PrimitiveGetTypeCodeOwner(mrParent) is not null)
                    && CoreIntrinsics.MdRuntimePrimitive.Matches(resolved))
                    return null;
                return resolved;
            }
            default:
                return null;
        }
    }

    /// <summary>Reaches <c>System.Exception::get_Message</c> as a used-virtual when
    /// <paramref name="mi"/> is it, so the used × allocated cross product pulls every
    /// allocated exception type's get_Message override (ArgumentException's paramName
    /// append, FileNotFoundException's lazy build). A no-op for any other method.</summary>
    private void ReachExceptionGetMessage(MethodInfo mi)
    {
        if (mi.DeclaringClass.FullName == "System.Exception" && mi.Name == "get_Message")
            ReachUsedVirtual(mi);
    }

    /// <summary>Resolves (instantiating on first use) the closed generic method
    /// referenced by a MethodSpec, in the caller's generic context.</summary>
    public MethodInfo ResolveMethodSpec(Module module, MethodSpecificationHandle handle, GenericContext callerCtx)
    {
        RejectVectorValueMethodSpecification(module, handle, callerCtx);
        RejectScalarNumericLeafMethodSpecification(module, handle, callerCtx);
        var unsupportedAlignedSpec = module.Reader.GetMethodSpecification(handle);
        if (unsupportedAlignedSpec.Method.Kind == HandleKind.MemberReference
            && TryResolveUnsupportedAlignedReference(module, (MemberReferenceHandle)unsupportedAlignedSpec.Method, callerCtx) is not null)
            throw UnsupportedAlignedReferenceUnsupported();
        RejectVectorAlignmentMethodSpecification(module, handle, callerCtx);
        RejectVectorLerpMethodSpecification(module, handle, callerCtx);
        RejectVectorLogMethodSpecification(module, handle, callerCtx);
        RejectConcreteVectorWrapperMethodSpecification(module, handle, callerCtx);
        if (TryResolveGuardedVectorAsSpec(module, handle, callerCtx) is { } vectorAs)
            return vectorAs;
        if (TryResolveVectorMagnitudeSpec(module, handle, callerCtx) is { } vectorMagnitude)
            return vectorMagnitude;
        if (TryResolveGenericVectorEstimateSpec(module, handle, callerCtx) is { } genericEstimate)
            return genericEstimate;
        var reader = module.Reader;
        var ms = reader.GetMethodSpecification(handle);
        var methodArgs = ms.DecodeSignature(SigProvider, callerCtx).ToArray();

        MethodDefinitionHandle templateHandle;
        ClassInfo declClass;
        Module defModule;
        if (ms.Method.Kind == HandleKind.MethodDefinition)
        {
            // A generic method on a non-generic type: the template MethodDef and
            // its declaring class live in the calling module.
            templateHandle = (MethodDefinitionHandle)ms.Method;
            defModule = module;
            var declType = reader.GetMethodDefinition(templateHandle).GetDeclaringType();
            if (!module.ClassMap.TryGetValue(declType, out declClass!))
                throw new NotSupportedException("Generic methods on generic types are not supported yet");
        }
        else if (ms.Method.Kind == HandleKind.MemberReference)
        {
            // A generic method referenced via a MemberRef. The parent is either a
            // closed generic type (TypeSpec — e.g. Container<int>.Map<U>) or a
            // non-generic type (TypeRef — e.g. another assembly's Lib.Echo<T>).
            // Resolve the declaring class, then instantiate the open method template
            // in a context binding both the class type args (empty for a non-generic
            // type) and the method type args.
            var mr = reader.GetMemberReference((MemberReferenceHandle)ms.Method);
            declClass = mr.Parent.Kind switch
            {
                HandleKind.TypeSpecification =>
                    reader.GetTypeSpecification((TypeSpecificationHandle)mr.Parent).DecodeSignature(SigProvider, callerCtx).Class
                    ?? throw new NotSupportedException("Generic method's declaring type did not resolve to a class"),
                HandleKind.TypeReference =>
                    ResolveTypeRef(module, (TypeReferenceHandle)mr.Parent)?.Class
                    ?? throw new NotSupportedException(
                        $"Generic method's declaring type {MemberRefParentTypeName(module, (MemberReferenceHandle)ms.Method)} did not resolve to a loaded class"),
                HandleKind.TypeDefinition =>
                    ResolveTypeDefMemberRefClass(module, (TypeDefinitionHandle)mr.Parent),
                _ => throw new NotSupportedException(
                    $"Generic method via MemberRef with a {mr.Parent.Kind} parent is not supported yet"),
            };
            if (declClass.GenericArity > 0)
                EnsureCompleted(declClass);
            defModule = declClass.Module;
            string mname = reader.GetString(mr.Name);
            // Decode the wanted parameter signature with an empty context so method/
            // type generic parameters stay as GenVar placeholders — the same form the
            // candidate templates decode to below, giving an apples-to-apples key that
            // disambiguates overloads differing only by a delegate parameter's arity
            // (e.g. Select(Func<T,R>) vs Select(Func<T,int,R>)).
            var wantParams = mr.DecodeMethodSignature(SigProvider, GenericContext.Empty).ParameterTypes;
            int paramCount = wantParams.Length;
            string wantKey = ParameterIdentityKey(wantParams);
            templateHandle = FindGenericMethodTemplate(defModule, declClass.Handle, mname, methodArgs.Length, paramCount, wantKey)
                ?? throw new NotSupportedException(
                    $"{declClass.FullName}: no generic method {mname}<{methodArgs.Length}>/{paramCount}");
        }
        else
        {
            throw new NotSupportedException(
                $"Generic method instantiation via {ms.Method.Kind} is not supported yet");
        }

        var resolved = InstantiateMethodOnClass(declClass, defModule, templateHandle, methodArgs);
        if (declClass.FullName == "System.Numerics.Vector" && resolved.Name == "SquareRoot"
            && ms.Method.Kind == HandleKind.MemberReference)
        {
            // The generic template lookup alone does not verify the referenced return type.
            var reference = reader.GetMemberReference((MemberReferenceHandle)ms.Method);
            if (reference.Parent.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference)
                || !CoreIntrinsics.ReadHomogeneousVectorSignature(reader.GetBlobReader(reference.Signature), 1, out int token)
                || TypeDefinitionOf(module, (token & 3) == 0
                    ? SRME.TypeDefinitionHandle(token >> 2) : SRME.TypeReferenceHandle(token >> 2)) is not { } identity
                || identity.Module != resolved.Module || identity.Handle != resolved.Signature.ReturnType.Class?.Handle)
                throw new NotSupportedException("Vector.SquareRoot requires its exact generic CoreLib reference");
        }
        if (CoreIntrinsics.IsKnownConstantName(declClass.FullName, resolved.Name))
            ValidateKnownConstantSpec(module, ms, resolved, callerCtx);
        if (declClass.FullName == "System.Globalization.DateTimeFormatInfo"
            && defModule.AssemblyName == "System.Private.CoreLib"
            && CoreIntrinsics.IsDateTimeFormatInfoSpanName(resolved.Name))
        {
            if (!CoreIntrinsics.IsDateTimeFormatInfoSpan(resolved)
                || methodArgs is not [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Char or PrimitiveTypeCode.Byte }])
                throw new NotSupportedException("DateTimeFormatInfo TChar accessor requires its exact Char or Byte signature");
            if (ms.Method.Kind == HandleKind.MemberReference)
            {
                var reference = reader.GetMemberReference((MemberReferenceHandle)ms.Method);
                var signature = reference.DecodeMethodSignature(SigProvider,
                    new GenericContext(declClass.Context.TypeArgs, methodArgs));
                if (!CoreIntrinsics.IsDateTimeFormatInfoSpanSignature(reader.GetBlobReader(reference.Signature))
                    || !CoreIntrinsics.IsDateTimeFormatInfoSpanDecodedSignature(signature, defModule))
                    throw new NotSupportedException("DateTimeFormatInfo TChar accessor requires its exact MethodSpec MemberRef signature");
            }
        }
        ValidateRangeThrowManagedSpec(module, ms, resolved, callerCtx);
        ValidateVectorManagedThrowSpec(module, ms, resolved, callerCtx);
        ValidateInteger128CheckedSpec(module, ms, resolved);
        return resolved;
    }

    /// <summary>Instantiates a generic-method template (<paramref name="templateHandle"/>,
    /// defined in <paramref name="defModule"/>) on the closed declaring class
    /// <paramref name="declClass"/> at <paramref name="methodArgs"/>, caching by the
    /// (class, template, args) triple. Shared by <see cref="ResolveMethodSpec"/> (the IL
    /// MethodSpec path) and the generic-virtual override resolver (which instantiates a
    /// subtype's override at the same method args without an IL token).</summary>
    private MethodInfo InstantiateMethodOnClass(
        ClassInfo declClass, Module defModule, MethodDefinitionHandle templateHandle, TypeDesc[] methodArgs)
    {
        var md = defModule.Reader.GetMethodDefinition(templateHandle);
        if (defModule.Reader.StringComparer.Equals(md.Name, "Lerp")
            && CoreIntrinsics.IsVectorEstimateOwnerName(declClass.FullName))
            throw new NotSupportedException("Vector Lerp requires a nongeneric floating-point declaration");
        ValidateVectorMagnitudeInstantiation(declClass, defModule, templateHandle, methodArgs);
        ValidateGenericVectorEstimateInstantiation(declClass, defModule, templateHandle, methodArgs);
        ValidateGuardedVectorAsInstantiation(declClass, defModule, templateHandle, methodArgs);

        // Key on the closed declaring class plus the method template and its args,
        // so Container<int>.Map<int> and Container<string>.Map<int> stay distinct.
        var byKey = MethodInstancesFor(defModule, templateHandle);
        var mkey = (declClass.CppName, methodArgs);
        if (byKey.TryGetValue(mkey, out var existing))
        {
            string methodName = defModule.Reader.GetString(md.Name);
            if ((methodName == "As" || CoreIntrinsics.VectorAliasElementCode(methodName) != 0)
                && declClass.FullName == "System.Numerics.Vector")
            {
                if (!CoreIntrinsics.IsVectorAsFamilyCallable(existing) || existing.Name != methodName
                    || existing.DeclaringClass != declClass || existing.Module != defModule || existing.Handle != templateHandle
                    || existing.Context.MethodArgs.Length != methodArgs.Length) throw GuardedVectorAsUnsupported();
                for (int index = 0; index < methodArgs.Length; index++)
                    if (!SameTypeArg(existing.Context.MethodArgs[index], methodArgs[index])) throw GuardedVectorAsUnsupported();
            }
            if (CoreIntrinsics.IsVectorSelectionName(methodName)
                && CoreIntrinsics.IsVectorEstimateOwnerName(declClass.FullName)
                && (!(CoreIntrinsics.IsVectorMagnitude(existing) || CoreIntrinsics.IsVectorMagnitudeManagedGuard(existing))
                    || existing.Name != methodName || existing.DeclaringClass != declClass
                    || existing.Module != defModule || existing.Handle != templateHandle
                    || !SameTypeArg(existing.Context.MethodArgs[0], methodArgs[0])))
                throw VectorMagnitudeUnsupported();
            if (defModule.Reader.StringComparer.Equals(md.Name, "MultiplyAddEstimate")
                && CoreIntrinsics.IsVectorEstimateOwnerName(declClass.FullName)
                && (!CoreIntrinsics.IsGenericVectorEstimate(existing)
                    || existing.DeclaringClass != declClass || existing.Module != defModule || existing.Handle != templateHandle
                    || existing.Context.MethodArgs[0].Class != methodArgs[0].Class))
                throw GenericVectorEstimateUnsupported();
            return existing;
        }

        // The method dimension nests independently of the class dimension —
        // `M<T>() => M<List<T>>()` deepens its method arguments forever on a
        // non-generic class — so it feeds the same depth measure and the same bound.
        int depth = 1 + MaxArgDepth(methodArgs);
        if (depth > MaxGenericArgDepth)
            MaxGenericArgDepth = depth;
        CheckInstantiationBound(depth, declClass.FullName + "::"
            + defModule.Reader.GetString(md.Name)
            + "<" + string.Join(", ", methodArgs.Select(a => a.ToString())) + ">");

        var ctx = new GenericContext(declClass.Context.TypeArgs, methodArgs);
        ModelCensus.MethodsGenericInst++;
        // No decoded signature here either (MethodInfo.Signature): nothing reads it until
        // after the initializer has closed, at which point mi.Context IS ctx — so the
        // deferred decode needs no hand-fed local context. Callers that need the decode to
        // happen (and to fail) inside their own try still get it: they ask, with
        // EnsureSignature.
        var mi = new MethodInfo
        {
            DeclaringClass = declClass,
            Name = defModule.Reader.GetString(md.Name),
            Handle = templateHandle,
            Module = defModule,
            Attributes = md.Attributes,
            ImplAttributes = md.ImplAttributes,
            Rva = md.RelativeVirtualAddress,
            Context = ctx,
            PInvoke = ReadPInvoke(defModule, md),
            NameSuffix = "__" + string.Join("_", methodArgs.Select(MangleArg)),
            ReadableNameSuffix = string.Concat(methodArgs.Select(
                a => "_Tis" + ReadableMethodArg(a))),
        };
        byKey.Add(mkey, mi);
        _methodInstanceCount++;
        _methodInstanceOrder.Add(mi);
        declClass.EnsureMembers().Methods.Add(mi); // emitted (and scanned) alongside the declaring class
        ApplyPreservationToInstantiatedMethod(mi);
        return mi;
    }

    /// <summary>Resolves a <c>constrained. call</c> to a static-abstract interface
    /// member (.NET 7+ static virtuals) to the concrete static body on the constrained
    /// value type <paramref name="scc"/>. Two shapes:
    /// <list type="bullet">
    /// <item>Non-generic member (e.g. an <c>IMinMaxCalc&lt;T&gt;</c> comparer's
    /// <c>Compare</c>): the closed callee's name+params+return resolves the body
    /// directly.</item>
    /// <item>Generic member (e.g.
    /// <c>IndexOfAnyAsciiSearcher.IResultMapper&lt;T,int&gt;.FirstIndex&lt;TVector&gt;</c>):
    /// the body is a generic method on the (now closed) value type, which dn2cpp does not
    /// add to <see cref="ClassInfo.Methods"/> up front, so a <see cref="MethodInfo.SigKey"/>
    /// scan finds nothing. Resolve its open template like a generic-virtual override
    /// (<c>ReachUsedGvm</c>): match by name + generic/parameter arity + the interface
    /// template's open parameter signature, then instantiate at the callee's method
    /// args.</item>
    /// </list>
    /// Without a body on the type, the most specific derived interface's explicit
    /// body binds. Returns null when neither provides one (the caller then either
    /// falls through to the member's own default body — a `static virtual` with an
    /// implementation — or surfaces the existing precise diagnostic). An ambiguous
    /// result must throw rather than fall through to a default. Shared by the
    /// emit side (<c>MethodCompiler.EmitManagedCall</c>) and reachability
    /// (<see cref="ReachStaticVirtualImpl"/>) so both pick the identical instantiation.</summary>
    internal MethodInfo? ResolveStaticVirtualImpl(ClassInfo scc, MethodInfo callee, out bool ambiguous)
    {
        ambiguous = false;
        // An intrinsic-mapped TSelf (decimal, …) keeps its explicit implementations
        // invisible here: their IL bodies are cut, and their dotted metadata names
        // ("System.Numerics.INumberBase<System.Decimal>.get_Zero") appear in no
        // per-type intrinsic table. Leaving them unresolved routes the call to the
        // member's default interface body / the generic-math table, which lower these
        // members from the interface side. Implicitly-named members (op_Addition, …)
        // still resolve through the SigKey scan below and hit the per-type tables.
        bool sccIntrinsic = CoreIntrinsics.IsIntrinsicType(scc.FullName) || scc.IntrinsicCppName is not null;

        // Likewise, a member carrying a default interface body stays on that default
        // for an intrinsic-mapped TSelf even when the type shadows it with a plainly-
        // named specialization (Decimal.CreateChecked<TOther>): the shadow's IL body
        // is cut like every intrinsic-type body, while the default forwards to
        // abstract members the tables do lower — identical results. A shadow whose
        // result differs from the default resolves below to its per-type lowering.
        if (sccIntrinsic && callee.Rva != 0
            && !CoreIntrinsics.IntrinsicImplDiffersFromDefault(scc.FullName, callee.Name))
            return null;

        // Non-generic static-abstract member: name+params+return resolves it directly.
        if (callee.Context.MethodArgs.Length == 0)
        {
            // An explicit static interface implementation ("static int IFoo<Bar>.M(…)")
            // carries the dotted metadata name, invisible to the SigKey scan below; its
            // .override row lands in ExplicitInterfaceImpls (PopulateMethodImpls), so
            // probe that map first — the static analogue of ResolveItfImplOrNull.
            // (e.g. Half implements IBinaryFloatParseAndFormatInfo<Half> explicitly;
            // Number.FormatFloat / TryParseFloat dispatch every parse/format
            // parameter through it.)
            for (var c = scc; !sccIntrinsic && c is not null; c = c.BaseClass)
            {
                if (c.ExplicitInterfaceImpls.TryGetValue(callee, out var direct) && direct.IsStatic)
                    return direct;
                foreach (var kv in c.ExplicitInterfaceImpls)
                    if (kv.Value.IsStatic
                        && kv.Key.DeclaringClass.FullName == callee.DeclaringClass.FullName
                        && kv.Key.Name == callee.Name
                        && kv.Key.SigKey == callee.SigKey)
                        return kv.Value;
            }
            for (var c = scc; c is not null; c = c.BaseClass)
            {
                var m = c.Methods.FirstOrDefault(x => x.IsStatic && x.Rva != 0
                    && x.Name == callee.Name && x.SigKey == callee.SigKey);
                if (m is not null)
                    return m;
            }
            // Without a class body, the most specific derived interface's explicit
            // body replaces the declaration's own default.
            if (!sccIntrinsic && DerivedInterfaceImplOrNull(scc, callee, out ambiguous) is { IsAbstract: false } derived)
                return derived;
            return null;
        }

        // Generic static-abstract member. The interface template and the struct's open
        // template both decode (in the empty context) to the same `!0&,…,!!0` key — the
        // struct closes the interface's element type with its own first type parameter —
        // so the interface template's open parameter signature finds the struct body.
        // A static explicit body's dotted metadata name ("Ns.IItf<T>.Name") matches
        // too. Intrinsic-mapped TSelf suppresses the MethodImpl and dotted-name
        // lookups, as described above.
        var openParams = callee.Module.Reader.GetMethodDefinition(callee.Handle)
            .DecodeSignature(SigProvider, GenericContext.Empty).ParameterTypes;
        string wantKey = ParameterIdentityKey(openParams);
        for (var c = scc; c is not null; c = c.BaseClass)
        {
            var tmpl = !sccIntrinsic ? FindInterfaceGenericMethodImpl(c, callee) : null;
            tmpl ??= FindGenericMethodTemplate(c.Module, c.Handle, callee.Name,
                callee.Context.MethodArgs.Length, openParams.Length, wantKey,
                sccIntrinsic ? null : callee.DeclaringClass, callee.IsStatic);
            if (tmpl is { } selected)
                return InstantiateMethodOnClass(c, c.Module, selected, callee.Context.MethodArgs);
        }
        if (!sccIntrinsic && FindDerivedInterfaceGenericMethodTemplate(scc, callee, out ambiguous) is { } inherited)
            return InstantiateMethodOnClass(inherited.Interface, inherited.Interface.Module,
                inherited.Body, callee.Context.MethodArgs);
        return null;
    }

    internal MethodInfo? ResolveStaticVirtualAddress(TypeDesc self, MethodInfo declaration)
    {
        if (self is not { Kind: TypeKind.Class, Class: { } owner }
            || ContainsCanonPlaceholder(self) || IsCanonicalMethod(declaration))
            return null;
        if (owner.Context.TypeArgs.Length > 0)
            EnsureCompleted(owner);
        // Static intrinsic calls may use a substitute lowering. An address
        // must instead identify the actual method.
        if (CoreIntrinsics.IsIntrinsicType(owner.FullName) || owner.IntrinsicCppName is not null)
            return null;

        var target = ResolveStaticVirtualImpl(owner, declaration, out bool ambiguous);
        return ambiguous ? null : target ?? (declaration.Rva != 0 ? declaration : null);
    }

    /// <summary>Finds the open generic-method template (MethodDef) on a type
    /// definition by name, method generic-parameter count and parameter count —
    /// for instantiating a generic method on a closed generic type. When
    /// several overloads collide on (name, genArity, paramCount), <paramref
    /// name="wantKey"/> (the wanted parameter signature, decoded with an empty
    /// context) breaks the tie so overloads differing only by a delegate
    /// parameter's arity — e.g. Select(Func&lt;T,R&gt;) vs Select(Func&lt;T,int,R&gt;)
    /// — bind to the right one instead of the first defined. For an interface
    /// member, <paramref name="explicitItf"/> also admits the dotted explicit
    /// bodies whose qualifier names exactly that interface, and
    /// <paramref name="isStatic"/> keeps bodies of the slot's kind.</summary>
    private MethodDefinitionHandle? FindGenericMethodTemplate(
        Module mod, TypeDefinitionHandle classDef, string name, int genArity, int paramCount,
        string? wantKey = null, ClassInfo? explicitItf = null, bool? isStatic = null)
    {
        // The lazy per-TypeDef index limits signature decoding to matching names.
        // An exact signature key wins over any arity-only match, so an explicit
        // body for a sibling overload never displaces a plain exact match. Among
        // equal keys, explicit bodies precede plain ones.
        var reader = mod.Reader;
        var idx = TypeDefMethodNames(mod, classDef);
        MethodDefinitionHandle? firstDotted = null;
        MethodDefinitionHandle? firstPlain = null;
        bool HasMethodImplBody(MethodDefinitionHandle body)
        {
            foreach (var row in reader.GetTypeDefinition(classDef).GetMethodImplementations())
                if (reader.GetMethodImplementation(row).MethodBody == body)
                    return true;
            return false;
        }
        int Match(MethodDefinitionHandle mh)
        {
            var md = reader.GetMethodDefinition(mh);
            if (md.GetGenericParameters().Count != genArity
                || (isStatic is { } s && ((md.Attributes & MethodAttributes.Static) != 0) != s))
                return 0;
            // Decode with an empty context: generic parameters remain open.
            var ps = md.DecodeSignature(SigProvider, GenericContext.Empty).ParameterTypes;
            if (ps.Length != paramCount)
                return 0;
            return wantKey is null || ParameterIdentityKey(ps) == wantKey ? 2 : 1;
        }
        if (explicitItf is not null)
        {
            var (itfName, itfArity) = TypeDefSimpleName(explicitItf);
            foreach (var (mname, mh) in idx.Dotted)
            {
                if (mname == name || !mname.EndsWith("." + name, StringComparison.Ordinal)
                    || !QualifierNamesInterface(mname.AsSpan(0, mname.Length - name.Length - 1), itfName, itfArity))
                    continue;
                // A mapped body belongs only to the declaration its row selects.
                if (HasMethodImplBody(mh))
                    continue;
                int match = Match(mh);
                if (match == 2)
                    return mh;
                if (match == 1)
                    firstDotted ??= mh;
            }
        }
        if (idx.ByName.TryGetValue(name, out var exact))
            foreach (var mh in exact)
            {
                int match = Match(mh);
                if (match == 2)
                    return mh;
                if (match == 1)
                    firstPlain ??= mh;
            }
        // A MethodImpl rejected for this slot cannot re-enter by dotted-name arity.
        // Plain bodies retain the fallback for signature representation differences.
        return wantKey is null ? firstDotted ?? firstPlain : firstPlain;
    }

    /// <summary>A type definition's simple metadata name without its arity suffix,
    /// and that suffix's own generic arity (an enclosing type's parameters excluded).</summary>
    private static (string Name, int Arity) TypeDefSimpleName(ClassInfo c)
    {
        var reader = c.Module.Reader;
        string name = reader.GetString(reader.GetTypeDefinition(c.Handle).Name);
        int tick = name.IndexOf('`');
        if (tick < 0)
            return (name, 0);
        int arity = 0;
        for (int i = tick + 1; i < name.Length && name[i] >= '0' && name[i] <= '9'; i++)
            arity = arity * 10 + (name[i] - '0');
        return (name[..tick], arity);
    }

    /// <summary>Whether an explicit implementation's qualifier
    /// ("Ns.Outer&lt;A&gt;.IItf&lt;B, C&gt;") names the interface: its last segment
    /// has the interface's simple name and as many top-level type arguments as
    /// the interface's own arity. Type arguments may contain dots and commas.</summary>
    private static bool QualifierNamesInterface(ReadOnlySpan<char> qualifier, string itfName, int itfArity)
    {
        int segment = 0;
        int depth = 0;
        for (int i = 0; i < qualifier.Length; i++)
        {
            char ch = qualifier[i];
            if (ch is '<' or '(' or '[')
                depth++;
            else if (ch is '>' or ')' or ']')
                depth--;
            else if (ch == '.' && depth == 0)
                segment = i + 1;
        }
        var last = qualifier[segment..];
        int open = last.IndexOf('<');
        var simple = open < 0 ? last : last[..open];
        if (!simple.SequenceEqual(itfName.AsSpan()))
            return false;
        int args = 0;
        if (open >= 0)
        {
            args = 1;
            depth = 0;
            for (int i = open + 1; i < last.Length; i++)
            {
                char ch = last[i];
                if (ch is '<' or '(' or '[')
                    depth++;
                else if (ch is '>' or ')' or ']')
                    depth--;
                else if (ch == ',' && depth == 0)
                    args++;
            }
        }
        return args == itfArity;
    }

    /// <summary>Visits <paramref name="owner"/>'s MethodImpl rows whose body is a
    /// MethodDef until <paramref name="visit"/> returns true. A reference assembly or
    /// a canonical placeholder world can carry rows naming members dn2cpp does not
    /// model; such a row is skipped, while every real app-module row stays strict.</summary>
    private bool AnyMethodImpl(ClassInfo owner, Func<MethodImplementation, bool> visit)
    {
        var reader = owner.Module.Reader;
        foreach (var mih in reader.GetTypeDefinition(owner.Handle).GetMethodImplementations())
        {
            try
            {
                var impl = reader.GetMethodImplementation(mih);
                if (impl.MethodBody.Kind == HandleKind.MethodDefinition && visit(impl))
                    return true;
            }
            catch (NotSupportedException e) when (!IsMustEscape(e)
                && (owner.Module != AppModule || ContainsCanonPlaceholder(owner)))
            {
            }
        }
        return false;
    }

    /// <summary>Finds the body a MethodImpl row binds to an instantiated interface
    /// generic method. The declaration identifies the slot independently of the
    /// body's metadata name or its position among plainly named methods.</summary>
    private MethodDefinitionHandle? FindInterfaceGenericMethodImpl(ClassInfo owner, MethodInfo slot)
    {
        var reader = owner.Module.Reader;
        MethodDefinitionHandle? found = null;
        AnyMethodImpl(owner, impl =>
        {
            if (impl.MethodDeclaration.Kind == HandleKind.MethodDefinition)
            {
                if (owner.Module != slot.Module
                    || (MethodDefinitionHandle)impl.MethodDeclaration != slot.Handle)
                    return false;
            }
            else if (impl.MethodDeclaration.Kind == HandleKind.MemberReference)
            {
                var mr = reader.GetMemberReference((MemberReferenceHandle)impl.MethodDeclaration);
                if (reader.GetString(mr.Name) != slot.Name)
                    return false;
                var decl = ResolveMethodImplParent(owner, impl.MethodDeclaration);
                if (decl is null || decl.FullName != slot.DeclaringClass.FullName)
                    return false;
                // Keep method variables open: M<T>(T) and M<T>(int)
                // are different slots even when this call uses T=int.
                var sig = mr.DecodeMethodSignature(SigProvider,
                    new GenericContext(decl.Context.TypeArgs, Array.Empty<TypeDesc>()));
                var target = slot.Module.Reader.GetMethodDefinition(slot.Handle)
                    .DecodeSignature(SigProvider,
                        new GenericContext(slot.DeclaringClass.Context.TypeArgs, Array.Empty<TypeDesc>()));
                if (sig.GenericParameterCount != target.GenericParameterCount
                    || sig.ParameterTypes.Length != target.ParameterTypes.Length
                    || !SameTypeArg(sig.ReturnType, target.ReturnType))
                    return false;
                for (int i = 0; i < sig.ParameterTypes.Length; i++)
                    if (!SameTypeArg(sig.ParameterTypes[i], target.ParameterTypes[i]))
                        return false;
                // Substitution can make different definition slots alike. A sole
                // explicit body must not replace a sibling slot's default either.
                if (DefinitionShape(slot.DeclaringClass, slot) is { } shape
                    && MemberRefShape(mr) != shape)
                    return false;
            }
            else
            {
                return false;
            }
            var body = (MethodDefinitionHandle)impl.MethodBody;
            var md = reader.GetMethodDefinition(body);
            if (md.GetDeclaringType() != owner.Handle
                || md.GetGenericParameters().Count != slot.Context.MethodArgs.Length
                || ((md.Attributes & MethodAttributes.Static) != 0) != slot.IsStatic)
                return false;
            found = body;
            return true;
        });
        return found;
    }

    private ClassInfo? ResolveMethodImplParent(ClassInfo owner, EntityHandle declaration)
    {
        var reader = owner.Module.Reader;
        if (declaration.Kind == HandleKind.MethodDefinition)
            return GetClass(owner.Module,
                reader.GetMethodDefinition((MethodDefinitionHandle)declaration).GetDeclaringType());
        if (declaration.Kind != HandleKind.MemberReference)
            return null;
        var parent = reader.GetMemberReference((MemberReferenceHandle)declaration).Parent;
        return parent.Kind switch
        {
            HandleKind.TypeDefinition => GetClass(owner.Module, (TypeDefinitionHandle)parent),
            HandleKind.TypeReference => ResolveTypeRef(owner.Module, (TypeReferenceHandle)parent)?.Class,
            HandleKind.TypeSpecification => reader.GetTypeSpecification((TypeSpecificationHandle)parent)
                .DecodeSignature(SigProvider, owner.Context).Class,
            _ => null,
        };
    }

    /// <summary>Per-TypeDef method-name index for <see cref="FindGenericMethodTemplate"/>.
    /// Built lazily on the first template lookup against a TypeDef, from one
    /// pass over its method rows reading only their metadata names — decode-free, and
    /// never stale because TypeDef metadata is immutable. Per-name lists are in metadata
    /// row order; <see cref="Dotted"/> carries dotted names in row order for the
    /// explicit-implementation suffix match.</summary>
    private sealed class TypeDefMethodNameIndexEntry
    {
        public readonly Dictionary<string, List<MethodDefinitionHandle>> ByName = new();
        public readonly List<(string Name, MethodDefinitionHandle Handle)> Dotted = new();
    }

    private readonly Dictionary<(int Module, int Token), TypeDefMethodNameIndexEntry> _typeDefMethodNames = new();

    private TypeDefMethodNameIndexEntry TypeDefMethodNames(Module mod, TypeDefinitionHandle classDef)
    {
        var key = (mod.Index, SRME.GetToken(classDef));
        if (_typeDefMethodNames.TryGetValue(key, out var idx))
            return idx;
        idx = new TypeDefMethodNameIndexEntry();
        var reader = mod.Reader;
        foreach (var mh in reader.GetTypeDefinition(classDef).GetMethods())
        {
            string mname = reader.GetString(reader.GetMethodDefinition(mh).Name);
            if (!idx.ByName.TryGetValue(mname, out var list))
                idx.ByName[mname] = list = new List<MethodDefinitionHandle>();
            list.Add(mh);
            if (mname.IndexOf('.') >= 0)
                idx.Dotted.Add((mname, mh));
        }
        _typeDefMethodNames.Add(key, idx);
        return idx;
    }

    /// <summary>Resolves a field reference whose parent is either a closed
    /// generic instance (MemberRef with a TypeSpec parent) or a type in another
    /// assembly (TypeRef parent — e.g. a value-type field like Vector2.X reached
    /// through a referenced shim assembly).</summary>
    public (ClassInfo, FieldInfo) ResolveMemberRefField(Module module, MemberReferenceHandle handle, GenericContext callerCtx)
    {
        var reader = module.Reader;
        var mr = reader.GetMemberReference(handle);
        ClassInfo cls;
        if (mr.Parent.Kind == HandleKind.TypeSpecification)
        {
            var parent = reader.GetTypeSpecification((TypeSpecificationHandle)mr.Parent).DecodeSignature(SigProvider, callerCtx);
            cls = parent.Class!;
        }
        else if (mr.Parent.Kind == HandleKind.TypeReference)
        {
            var tr = ResolveTypeRef(module, (TypeReferenceHandle)mr.Parent);
            if (tr?.Class == null)
                throw new NotSupportedException($"External type reference in field MemberRef (parent {mr.Parent.Kind} token 0x{SRME.GetToken(mr.Parent):X8}) could not be resolved");
            cls = tr.Class;
        }
        else
        {
            throw new NotSupportedException($"Unsupported field MemberRef parent kind: {mr.Parent.Kind}");
        }

        // Fields are shape, not members: the drain would have decoded them, but a token
        // resolved mid-scan can name a class whose turn in the queue has not come. Shape
        // is all this needs — decoding its methods to read a field would be gratuitous.
        if (cls.GenericArity > 0)
            CompleteShape(cls);
        string name = reader.GetString(mr.Name);
        var fld = cls.Fields.FirstOrDefault(f => f.Name == name) ?? ResolveTaskDefaultResultField(cls, name);
        if (fld is not null && CoreIntrinsics.IsTaskDefaultResultField(cls, name)
            && (!CoreIntrinsics.IsTaskDefaultResultSignature(reader.GetBlobReader(mr.Signature))
                || mr.DecodeFieldSignature(SigProvider, cls.Context).Class != cls))
            throw new NotSupportedException("Task<TResult>.s_defaultResultTask requires its self-typed CoreLib field signature");
        // Adopted task-role types are intrinsic memberless shells. Their contract admits
        // one self-typed static CompletedTask; builders and awaiters admit no fields.
        if (fld is null && name == "CompletedTask"
            && AdoptedAsyncKey(cls) is "System.Threading.Tasks.Task"
                                      or "System.Threading.Tasks.ValueTask"
            && mr.DecodeFieldSignature(SigProvider, cls.Context) is
                { Kind: TypeKind.Class, Class: { } fieldClass } fieldType
            && ReferenceEquals(fieldClass, cls))
        {
            fld = new FieldInfo
            {
                DeclaringClass = cls,
                Name = name,
                Type = fieldType,
                IsStatic = true,
            };
        }
        if (fld is null)
            throw new NotSupportedException(
                $"field '{name}' not found on {cls.FullName} "
                + $"(fields: {string.Join(", ", cls.Fields.Select(f => f.Name))})");
        if (cls.FullName == "System.Resources.ResourceManager")
        {
            CoreIntrinsics.ValidateResourceManagerField(fld);
            if (mr.Parent.Kind != HandleKind.TypeReference
                || !CoreIntrinsics.IsResourceManagerHeaderFieldSignature(reader.GetBlobReader(mr.Signature)))
                throw new NotSupportedException("ResourceManager field access requires its unmodified named CoreLib owner and Int32 field signature");
            var owner = reader.GetTypeReference((TypeReferenceHandle)mr.Parent);
            if (owner.ResolutionScope.Kind != HandleKind.AssemblyReference
                || !reader.StringComparer.Equals(owner.Namespace, "System.Resources")
                || !reader.StringComparer.Equals(owner.Name, "ResourceManager"))
                throw new NotSupportedException("ResourceManager field access requires its unmodified named CoreLib owner and Int32 field signature");
        }
        return (cls, fld);
    }

    // The native Task layout omits the TPL fields. Bind this static from its
    // real definition only when a body reads it, keeping unrelated shells empty.
    internal static FieldInfo? ResolveTaskDefaultResultField(ClassInfo owner, string name)
    {
        if (!CoreIntrinsics.IsTaskDefaultResultField(owner, name)) return null;
        var reader = owner.Module.Reader;
        foreach (var handle in reader.GetTypeDefinition(owner.Handle).GetFields())
        {
            var field = reader.GetFieldDefinition(handle);
            if (reader.StringComparer.Equals(field.Name, name)
                && field.Attributes == (FieldAttributes.Assembly | FieldAttributes.Static | FieldAttributes.InitOnly)
                && !HasThreadStatic(reader, field)
                && CoreIntrinsics.IsTaskDefaultResultSignature(reader.GetBlobReader(field.Signature), owner.Handle))
                return new FieldInfo { DeclaringClass = owner, Name = name, Handle = handle,
                    Attributes = field.Attributes, IsStatic = true, Type = TypeDesc.MakeClass(owner) };
        }
        return null;
    }

    private static ClassInfo ResolveTypeDefMemberRefClass(Module module, TypeDefinitionHandle handle)
    {
        if (module.ClassMap.TryGetValue(handle, out var cls))
            return cls;
        string name = TypeFullName(module.Reader, handle);
        if (module.GenericTemplates.Contains(handle))
            throw new NotSupportedException($"MemberRef parent '{name}' is an open generic definition; use a TypeSpecification parent");
        throw new NotSupportedException($"Same-module MemberRef parent '{name}' could not be resolved");
    }

    internal MethodInfo? TryResolveNullableTypeQuery(Module module, MemberReferenceHandle handle, GenericContext context)
    {
        var reader = module.Reader;
        var member = reader.GetMemberReference(handle);
        if (!CoreIntrinsics.IsNullableTypeQueryName(reader.GetString(member.Name))
            || MemberRefParentTypeName(module, handle) is not ("System.Type" or "System.RuntimeType")
            || member.Parent.Kind == HandleKind.TypeReference && ResolveTypeRef(module, (TypeReferenceHandle)member.Parent)?.Class is null)
            return null;
        var method = ResolveMemberRefMethod(module, handle, context);
        return CoreIntrinsics.IsNullableTypeQuery(method) ? method : null;
    }

    /// <summary>Resolves a MemberRef on a closed generic instance, a loaded external
    /// type, or a same-module non-generic definition.</summary>
    public MethodInfo ResolveMemberRefMethod(Module module, MemberReferenceHandle handle, GenericContext callerCtx)
    {
        ValidateNumericMemberRefOwner(module, handle, callerCtx);
        if (TryResolveScalarNumericLeafReference(module, handle, callerCtx) is { } scalarNumericLeaf) return scalarNumericLeaf;
        if (TryResolveUnsupportedAlignedReference(module, handle, callerCtx) is { } unsupportedAligned) return unsupportedAligned;
        if (TryResolveVectorAlignmentReference(module, handle, callerCtx) is { } alignment) return alignment;
        if (TryResolveConcreteVectorWrapperReference(module, handle, callerCtx) is { } concreteWrapper) return concreteWrapper;
        RejectBareVectorAsReference(module, handle, callerCtx);
        if (TryResolveConcreteVectorElementReference(module, handle, callerCtx) is { } concreteElement) return concreteElement;
        if (TryResolveVectorEstimateReference(module, handle, callerCtx) is { } vectorEstimate) return vectorEstimate;
        RejectUninstantiatedVectorMagnitudeReference(module, handle, callerCtx);
        if (TryResolveVectorLogReference(module, handle, callerCtx) is { } vectorLog) return vectorLog;
        var reader = module.Reader;
        var mr = reader.GetMemberReference(handle);
        ClassInfo cls;
        bool typeRefParent = false;
        if (mr.Parent.Kind == HandleKind.TypeSpecification)
        {
            var parent = reader.GetTypeSpecification((TypeSpecificationHandle)mr.Parent).DecodeSignature(SigProvider, callerCtx);
            cls = parent.Class!;
        }
        else if (mr.Parent.Kind == HandleKind.TypeReference)
        {
            // Memo probe before the parent even resolves: a TypeRef parent is
            // context-independent, so the token alone fixes the answer.
            if (_memberRefMethodsByTypeRef.TryGetValue((module.Index, SRME.GetToken(handle)), out var hitByRef))
                return hitByRef;
            typeRefParent = true;
            var tr = ResolveTypeRef(module, (TypeReferenceHandle)mr.Parent);
            if (tr?.Class == null)
                throw new NotSupportedException($"External type reference in MemberRef (parent {mr.Parent.Kind} token 0x{SRME.GetToken(mr.Parent):X8}) could not be resolved");
            cls = tr.Class;
        }
        else if (mr.Parent.Kind == HandleKind.TypeDefinition)
        {
            cls = ResolveTypeDefMemberRefClass(module, (TypeDefinitionHandle)mr.Parent);
        }
        else
        {
            throw new NotSupportedException($"Unsupported MemberRef parent kind: {mr.Parent.Kind}");
        }

        string name = reader.GetString(mr.Name);
        // A raw MVAR in a value-method reference depends on the caller context,
        // which the general MemberRef cache deliberately does not include.
        if (CoreIntrinsics.IsVectorValueCandidate(cls, name))
            return ResolveVectorValueReference(module, handle, callerCtx);
        if (CoreIntrinsics.IsVectorManagedCountCandidate(cls, name))
            return ResolveVectorManagedCountReference(module, handle, callerCtx);
        if (name == "Equals" && cls.Context.TypeArgs is [{ Kind: TypeKind.Class, Class: { } vectorArgument }]
            && (CoreIntrinsics.IsVectorExplicitOwner(vectorArgument) || CoreIntrinsics.IsFixedVectorValueOwner(vectorArgument)))
        {
            EnsureShape(vectorArgument);
            EnsureShape(cls);
            // Canonical placeholders are speculative owners, not numeric admission.
            // The fixed value trial taints before dispatch; concrete calls revalidate.
            if (CoreIntrinsics.IsVectorValueCallableEquatable(cls, vectorArgument)
                || CoreIntrinsics.IsVectorManagedEquatableCandidate(cls, vectorArgument)
                || !ContainsCanonPlaceholder(vectorArgument)
                    && CoreIntrinsics.IsFixedVectorValueEquatableCandidate(cls, vectorArgument))
                ValidateVectorValueConstrained(module, handle, callerCtx, vectorArgument);
        }
        // Return types distinguish the conversion siblings. Raw context validation
        // precedes the general MemberRef cache, which omits method arguments.
        if (name == "op_Explicit" && (CoreIntrinsics.IsVectorExplicitOwner(cls)
            || VectorValueNamedOwner(module, mr.Parent)))
        {
            if (!CoreIntrinsics.IsVectorExplicitOwner(cls))
                throw new NotSupportedException("Vector<T>.op_Explicit requires its genuine CoreLib owner");
            EnsureShape(cls);
            var referenceContext = new GenericContext(cls.Context.TypeArgs, callerCtx.MethodArgs);
            var signature = mr.DecodeMethodSignature(SigProvider, referenceContext);
            if (mr.Parent.Kind != HandleKind.TypeSpecification)
                throw new NotSupportedException("Vector<T>.op_Explicit requires a closed owner");
            var parent = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)mr.Parent).Signature);
            if (!ReadVectorForwardingReferenceType(module, ref parent, callerCtx, cls) || parent.RemainingBytes != 0)
                throw new NotSupportedException("Vector<T>.op_Explicit requires an unmodified owner");
            return ResolveVectorExplicit(cls, signature, reader.GetBlobReader(mr.Signature), module, referenceContext);
        }
        if (!typeRefParent
            && _memberRefMethodsBySpec.TryGetValue((module.Index, SRME.GetToken(handle), cls), out var hitBySpec))
            return hitBySpec;

        if (cls.GenericArity > 0)
            EnsureCompleted(cls); // members may be needed before the queue drains
        var sig = mr.DecodeMethodSignature(SigProvider, cls.Context);
        int argc = sig.ParameterTypes.Length;
        // Name-indexed: same candidates in the same order as the full Methods
        // scan, and Signature (a decode on first read) is still consulted only for
        // same-name candidates — exactly the set a full scan's short-circuit decodes.
        // A reference names a declaration of its own generic arity: an instantiation a
        // MethodSpec appended answers no nongeneric reference, so a shell's declared
        // overload materializes instead. A shell holds only the overloads something has
        // named, so a member there answers only a reference it matches exactly. No
        // reference materializes a shell constructor: newobj lowers the ones the runtime
        // models, and naming another would leave a symbol no translation unit defines.
        int arity = sig.GenericParameterCount;
        var named = cls.MethodsNamed(name);
        var candidates = named is null
            ? new List<MethodInfo>()
            : named.Where(x => x.Signature.ParameterTypes.Length == argc && GenericParameterCount(x) == arity).ToList();
        if (name != ".ctor"
            && (candidates.Count == 0 || IsMethodShell(cls) && !HasExactCandidate(candidates, sig.ParameterTypes, sig.ReturnType))
            && MaterializeShellMethods(cls, name))
            candidates = cls.MethodsNamed(name)!
                .Where(x => x.Signature.ParameterTypes.Length == argc && GenericParameterCount(x) == arity).ToList();
        if (candidates.Count == 0)
            throw IsTypedGCHandle(cls) ? TypedGCHandleAddressRefusal(cls, name)
                : new NotSupportedException($"{cls.FullName}: no method {name}/{argc}");
        // A single same-arity candidate is the common case; only when overloads
        // collide on name+arity (e.g. String.Concat(string, string) vs
        // Concat(object, object)) do we disambiguate by parameter types so the
        // exact MemberRef signature wins. Fall back to the first candidate when
        // no structural match (cross-module representational differences).
        MethodInfo resolved;
        if (candidates.Count == 1)
        {
            resolved = candidates[0];
        }
        else
        {
            string want = ParameterIdentityKey(sig.ParameterTypes);
            // Conversion operators (op_Implicit/op_Explicit) overload on RETURN type
            // alone — every overload shares the same single parameter type — so a
            // params-only match binds the first-declared one (e.g. a struct-returning
            // conversion once bound the int-returning op_Implicit, then cast the int
            // to a pointer -> segfault). Prefer a candidate that matches both the
            // parameter types AND the return type; fall back to params-only, then the
            // first candidate (cross-module return-type representational differences).
            var exact = candidates.Where(x => ParameterIdentityKey(x.Signature.ParameterTypes) == want
                                              && SameTypeArg(x.Signature.ReturnType, sig.ReturnType)).ToList();
            if (exact.Count > 1)
            {
                // Substitution can make overloads alike that their definitions tell apart
                // (Visit(T) beside Visit(object) at T = object); the reference names the
                // definition's signature.
                string shape = MemberRefShape(mr);
                resolved = exact.FirstOrDefault(x => DefinitionShape(cls, x) == shape) ?? exact[0];
            }
            else
            {
                resolved = exact.Count == 1 ? exact[0]
                    : candidates.FirstOrDefault(x => ParameterIdentityKey(x.Signature.ParameterTypes) == want) ?? candidates[0];
            }
        }
        if (name == "GetTypeCode" && CoreIntrinsics.PrimitiveGetTypeCodeOwner(cls.FullName) is not null
            && (mr.Parent.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference)
                || CoreIntrinsics.PrimitiveGetTypeCodeReceiver(resolved) is null
                || !CoreIntrinsics.IsPrimitiveGetTypeCodeSignature(resolved.Module, sig, reader.GetBlobReader(mr.Signature))))
            throw new NotSupportedException("Primitive GetTypeCode requires its exact CoreLib declaration and reference");
        if (resolved.Rva == 0 && resolved.IsStatic && resolved.PInvoke is null)
            ValidateUnsafeAccessorReference(module, mr, resolved, sig);
        if (DelegateCallableBodyContract.IsName(cls.FullName, name)
            && !CoreIntrinsics.IsDelegateCallableReference(resolved, sig, reader.GetBlobReader(mr.Signature)))
            throw new NotSupportedException("Delegate callable member requires its exact CoreLib reference and declaration");
        if (CoreIntrinsics.IsThreadingPrivateName(cls.FullName, name)
            && (!CoreIntrinsics.IsThreadingPrivate(resolved)
                || mr.Parent.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference)
                || !CoreIntrinsics.IsThreadingPrivateSignature(reader.GetBlobReader(mr.Signature), name)
                || !CoreIntrinsics.IsThreadingPrivateDecodedSignature(sig, name)))
            throw new NotSupportedException($"{cls.Name}.{name} requires its exact CoreLib reference and declaration");
        if (CoreIntrinsics.IsDateTimeManagedBody(resolved)
            && !CoreIntrinsics.IsDateTimeManagedBodyReference(resolved, sig, reader.GetBlobReader(mr.Signature)))
            throw new NotSupportedException("DateTime arithmetic member requires its exact CoreLib reference and declaration");
        if (CoreIntrinsics.IsDateTimeLeapSecondSupport(resolved)
            && !CoreIntrinsics.IsDateTimeLeapSecondSupportReference(resolved, sig, reader.GetBlobReader(mr.Signature)))
            throw new NotSupportedException("DateTime leap-second capability requires its exact CoreLib reference and declaration");
        if (cls.FullName == "System.Globalization.DateTimeFormatInfo"
            && CoreIntrinsics.IsDateTimeFormatInfoSupportedName(name)
            && candidates.Any(m => CoreIntrinsics.IsDateTimeFormatInfoManagedBody(m) || CoreIntrinsics.IsDateTimeFormatInfoBoundary(m))
            && !CoreIntrinsics.IsDateTimeFormatInfoReference(resolved, sig, reader.GetBlobReader(mr.Signature)))
            throw new NotSupportedException("DateTimeFormatInfo member requires its exact CoreLib reference and declaration");
        if (CoreIntrinsics.IsKnownConstantName(cls.FullName, name))
            ValidateKnownConstantReference(module, mr, resolved, callerCtx);
        if (CoreIntrinsics.IsRuntimeTypeHandleGetAttributes(resolved)
            || CoreIntrinsics.IsRuntimeTypeAttributeFlagsOverride(resolved)
            || CoreIntrinsics.MdTypeAttributeFlags.Matches(resolved))
        {
            // The general single-candidate path does not prove an incoming native ABI.
            bool helper = resolved.IsStatic;
            if (!RuntimeTypeAttributeMemberRefShape(reader, mr, helper)
                || sig.GenericParameterCount != 0
                || sig.ParameterTypes.Length != (helper ? 1 : 0)
                || sig.ReturnType is not { Kind: TypeKind.Class, Class: { FullName: "System.Reflection.TypeAttributes", IsEnum: true } result }
                || result.Module != resolved.Module
                || (helper && (sig.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
                    || parameter.Module != resolved.Module)))
                throw new NotSupportedException("RuntimeType attribute query requires its exact MemberRef signature");
        }
        if (CoreIntrinsics.IsRuntimeTypeHandleHasElementType(resolved)
            || CoreIntrinsics.IsRuntimeTypeHasElementTypeOverride(resolved))
        {
            bool helper = resolved.IsStatic;
            var blob = reader.GetBlobReader(mr.Signature);
            bool shape = blob.RemainingBytes >= 3 && blob.ReadByte() == (helper ? 0 : 0x20)
                && blob.ReadCompressedInteger() == (helper ? 1 : 0)
                && blob.ReadByte() == (byte)SignatureTypeCode.Boolean;
            if (shape && helper)
                shape = blob.RemainingBytes >= 2 && blob.ReadByte() == 0x12
                    && !blob.ReadTypeHandle().IsNil;
            if (!shape || blob.RemainingBytes != 0 || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
                || (helper && (sig.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
                    || parameter.Module != resolved.Module)))
                throw new NotSupportedException("RuntimeType element-presence query requires its exact MemberRef signature");
        }
        if (CoreIntrinsics.IsRuntimeTypeHandleIsArray(resolved)
            || CoreIntrinsics.IsRuntimeTypeIsArrayOverride(resolved))
        {
            bool helper = resolved.IsStatic;
            var blob = reader.GetBlobReader(mr.Signature);
            bool shape = blob.RemainingBytes >= 3 && blob.ReadByte() == (helper ? 0 : 0x20)
                && blob.ReadCompressedInteger() == (helper ? 1 : 0)
                && blob.ReadByte() == (byte)SignatureTypeCode.Boolean;
            if (shape && helper)
                shape = blob.RemainingBytes >= 2 && blob.ReadByte() == 0x12
                    && !blob.ReadTypeHandle().IsNil;
            if (!shape || blob.RemainingBytes != 0 || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
                || (helper && (sig.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
                    || parameter.Module != resolved.Module)))
                throw new NotSupportedException("RuntimeType array query requires its exact MemberRef signature");
        }
        if (CoreIntrinsics.IsRuntimeTypeHandleIsByRef(resolved)
            || CoreIntrinsics.IsRuntimeTypeIsByRefOverride(resolved))
        {
            bool helper = resolved.IsStatic;
            var blob = reader.GetBlobReader(mr.Signature);
            bool shape = blob.RemainingBytes >= 3 && blob.ReadByte() == (helper ? 0 : 0x20)
                && blob.ReadCompressedInteger() == (helper ? 1 : 0)
                && blob.ReadByte() == (byte)SignatureTypeCode.Boolean;
            if (shape && helper)
                shape = blob.RemainingBytes >= 2 && blob.ReadByte() == 0x12
                    && !blob.ReadTypeHandle().IsNil;
            if (!shape || blob.RemainingBytes != 0 || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
                || (helper && (sig.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
                    || parameter.Module != resolved.Module)))
                throw new NotSupportedException("RuntimeType by-reference query requires its exact MemberRef signature");
        }
        if (CoreIntrinsics.IsRuntimeTypeHandleIsPrimitive(resolved)
            || CoreIntrinsics.IsRuntimeTypeIsPrimitiveOverride(resolved))
        {
            bool helper = resolved.IsStatic;
            var blob = reader.GetBlobReader(mr.Signature);
            bool shape = blob.RemainingBytes >= 3 && blob.ReadByte() == (helper ? 0 : 0x20)
                && blob.ReadCompressedInteger() == (helper ? 1 : 0)
                && blob.ReadByte() == (byte)SignatureTypeCode.Boolean;
            if (shape && helper)
                shape = blob.RemainingBytes >= 2 && blob.ReadByte() == 0x12
                    && !blob.ReadTypeHandle().IsNil;
            if (!shape || blob.RemainingBytes != 0 || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
                || (helper && (sig.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
                    || parameter.Module != resolved.Module)))
                throw new NotSupportedException("RuntimeType primitive query requires its exact MemberRef signature");
        }
        if (CoreIntrinsics.IsRuntimeTypeHandleIsPointer(resolved)
            || CoreIntrinsics.IsRuntimeTypeIsPointerOverride(resolved))
        {
            bool helper = resolved.IsStatic;
            var blob = reader.GetBlobReader(mr.Signature);
            bool shape = blob.RemainingBytes >= 3 && blob.ReadByte() == (helper ? 0 : 0x20)
                && blob.ReadCompressedInteger() == (helper ? 1 : 0)
                && blob.ReadByte() == (byte)SignatureTypeCode.Boolean;
            if (shape && helper)
                shape = blob.RemainingBytes >= 2 && blob.ReadByte() == 0x12
                    && !blob.ReadTypeHandle().IsNil;
            if (!shape || blob.RemainingBytes != 0 || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
                || (helper && (sig.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
                    || parameter.Module != resolved.Module)))
                throw new NotSupportedException("RuntimeType pointer query requires its exact MemberRef signature");
        }
        if (CoreIntrinsics.IsRuntimeTypeHandleGetElementType(resolved)
            || CoreIntrinsics.IsRuntimeTypeElementTypeOverride(resolved))
        {
            bool helper = resolved.IsStatic;
            if (!RuntimeTypeReferenceQueryMemberRefShape(reader, mr, helper)
                || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Class, Class: { } result }
                || result.FullName != (helper ? "System.RuntimeType" : "System.Type")
                || result.Module != resolved.Module
                || (helper && (sig.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
                    || parameter.Module != resolved.Module)))
                throw new NotSupportedException("RuntimeType element query requires its exact MemberRef signature");
        }
        if (CoreIntrinsics.IsRuntimeTypeHandleGetModule(resolved)
            || CoreIntrinsics.IsRuntimeTypeModuleGetter(resolved)
            || CoreIntrinsics.IsRuntimeTypeGetRuntimeModule(resolved))
        {
            bool helper = resolved.IsStatic;
            bool publicGetter = CoreIntrinsics.IsRuntimeTypeModuleGetter(resolved);
            if (!RuntimeTypeReferenceQueryMemberRefShape(reader, mr, helper)
                || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Class, Class: { } result }
                || result.FullName != (publicGetter ? "System.Reflection.Module" : "System.Reflection.RuntimeModule")
                || result.Module != resolved.Module
                || (helper && (sig.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
                    || parameter.Module != resolved.Module)))
                throw new NotSupportedException("RuntimeType module query requires its exact MemberRef signature");
        }
        if (CoreIntrinsics.IsRuntimeTypeTypeCode(resolved))
        {
            if (!RuntimeTypeAttributeMemberRefShape(reader, mr, helper: false)
                || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Class, Class: { FullName: "System.TypeCode", IsEnum: true,
                    EnumUnderlying: PrimitiveTypeCode.Int32 } result }
                || result.Module != resolved.Module)
                throw new NotSupportedException("RuntimeType type-code query requires its exact MemberRef signature");
        }
        if (CoreIntrinsics.IsRuntimeTypeEnumName(resolved))
        {
            var blob = reader.GetBlobReader(mr.Signature);
            if (blob.RemainingBytes != 4 || blob.ReadByte() != 0x20 || blob.ReadByte() != 1
                || blob.ReadByte() != (byte)SignatureTypeCode.String || blob.ReadByte() != (byte)SignatureTypeCode.Object)
                throw new NotSupportedException("RuntimeType enum name query requires its exact MemberRef signature");
        }
        if (CoreIntrinsics.IsRuntimeTypeEnumDefined(resolved))
        {
            var blob = reader.GetBlobReader(mr.Signature);
            if (blob.RemainingBytes != 4 || blob.ReadByte() != 0x20 || blob.ReadByte() != 1
                || blob.ReadByte() != (byte)SignatureTypeCode.Boolean || blob.ReadByte() != (byte)SignatureTypeCode.Object)
                throw new NotSupportedException("RuntimeType enum defined query requires its exact MemberRef signature");
        }
        if (CoreIntrinsics.IsNullableTypeQuery(resolved)
            && (sig.Header.RawValue != 0x20 || sig.GenericParameterCount != 0 || sig.ParameterTypes.Length != 0
                || !SameTypeArg(sig.ReturnType, resolved.Signature.ReturnType)))
            throw new NotSupportedException("Nullable type query requires its declared instance signature");
        if (name == "get_Constructor" && candidates.Any(CoreIntrinsics.IsCustomAttributeDataConstructorBase))
        {
            if (!CoreIntrinsics.IsCustomAttributeDataConstructorSignature(reader.GetBlobReader(mr.Signature))
                || sig.Header.RawValue != 0x20 || sig.GenericParameterCount != 0 || sig.ParameterTypes.Length != 0
                || sig.ReturnType != resolved.Signature.ReturnType
                || !CoreIntrinsics.IsCustomAttributeDataConstructorBase(resolved))
                throw new NotSupportedException("CustomAttributeData constructor query requires its exact MemberRef signature");
        }
        if (name == "GetCustomAttributes" && candidates.Any(CoreIntrinsics.IsCustomAttributeDataMember)
            && (CoreIntrinsics.BrCustomAttributeDataMember.Matches(resolved)
                || sig.ParameterTypes is [{ Kind: TypeKind.Class, Class.FullName: "System.Reflection.MemberInfo" }]))
        {
            if (!CoreIntrinsics.IsCustomAttributeDataMemberSignature(reader.GetBlobReader(mr.Signature))
                || sig.Header.RawValue != 0 || sig.GenericParameterCount != 0
                || sig.ReturnType != resolved.Signature.ReturnType
                || sig.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { FullName: "System.Reflection.MemberInfo" } member }]
                || member.Module != resolved.Module || !CoreIntrinsics.BrCustomAttributeDataMember.Matches(resolved))
                throw new NotSupportedException("CustomAttributeData member query requires its exact MemberRef signature");
        }
        if (name == "CreateInstanceFrom" && candidates.Any(CoreIntrinsics.IsActivatorFrom)
            && sig.ParameterTypes.Length is 2 or 3 or 8)
        {
            if (!CoreIntrinsics.IsActivatorFromSignature(reader.GetBlobReader(mr.Signature))
                || !CoreIntrinsics.IsActivatorFromDecodedSignature(sig, resolved.Module)
                || !CoreIntrinsics.IsActivatorFrom(resolved))
                throw new NotSupportedException("Activator path activation requires its exact MemberRef signature");
        }
        if (name is "CreateBinaryFormatter" or "Deserialize" && candidates.Any(CoreIntrinsics.IsResourceFormatterAccessor))
        {
            bool constructor = name == "CreateBinaryFormatter";
            if (!ResourceFormatterContract.IsAccessorSignature(reader, reader.GetBlobReader(mr.Signature), constructor)
                || !CoreIntrinsics.IsResourceFormatterDecodedSignature(sig, resolved.Module, constructor)
                || !CoreIntrinsics.IsResourceFormatterAccessor(resolved))
                throw new NotSupportedException("ResourceReader formatter accessor requires its exact MemberRef signature");
        }
        if (name == DefaultPrincipalContract.AccessorName && candidates.Any(CoreIntrinsics.IsDefaultPrincipalAccessor))
        {
            if (!DefaultPrincipalContract.IsAccessorSignature(reader.GetBlobReader(mr.Signature))
                || sig.Header.RawValue != 0 || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object }
                || sig.ParameterTypes is not [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object }]
                || !CoreIntrinsics.IsDefaultPrincipalAccessor(resolved))
                throw new NotSupportedException("default principal accessor requires its exact MemberRef signature");
        }
        if (name == "ExecuteAssembly" && candidates.Any(CoreIntrinsics.IsAppDomainExecuteAssembly)
            && (CoreIntrinsics.IsAppDomainExecuteAssembly(resolved)
                || (sig.Header.RawValue == 0 && sig.ParameterTypes.Length == 2)
                || sig.ParameterTypes is [{ Kind: TypeKind.Class, Class.FullName: "System.Reflection.Assembly" }, _]))
        {
            if (!CoreIntrinsics.IsAppDomainExecuteAssemblySignature(reader.GetBlobReader(mr.Signature))
                || sig.Header.RawValue != 0 || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 }
                || sig.ParameterTypes is not [
                    { Kind: TypeKind.Class, Class: { FullName: "System.Reflection.Assembly", IsValueType: false } assembly },
                    { Kind: TypeKind.SZArray, Element: { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.String } }]
                || assembly.Module != resolved.Module || !CoreIntrinsics.IsAppDomainExecuteAssembly(resolved))
                throw new NotSupportedException("AppDomain assembly execution requires its exact MemberRef signature");
        }
        if (name is ".ctor" or "Finalize" && candidates.Any(CoreIntrinsics.IsGen2GcCallbackRefusal))
        {
            if (!CoreIntrinsics.IsGen2GcCallbackSignature(reader.GetBlobReader(mr.Signature), name)
                || !CoreIntrinsics.IsGen2GcCallbackDecodedSignature(sig, resolved.Module, name)
                || !CoreIntrinsics.IsGen2GcCallbackRefusal(resolved))
                throw new NotSupportedException("Gen2GcCallback requires its exact MemberRef signature");
        }
        if (name == "IsDefaultType" && candidates.Any(CoreIntrinsics.IsResourceManagerDefaultType))
        {
            if (!CoreIntrinsics.IsResourceManagerDefaultTypeSignature(reader.GetBlobReader(mr.Signature))
                || !CoreIntrinsics.IsResourceManagerDefaultTypeDecodedSignature(sig)
                || !CoreIntrinsics.IsResourceManagerDefaultType(resolved))
                throw new NotSupportedException("ResourceManager IsDefaultType requires its exact MemberRef signature");
        }
        if (CoreIntrinsics.IsInterpolationStaticHelperName(name) && candidates.Any(CoreIntrinsics.IsInterpolationStaticHelper))
        {
            if (!CoreIntrinsics.IsInterpolationStaticHelperSignature(name, reader.GetBlobReader(mr.Signature))
                || !CoreIntrinsics.IsInterpolationStaticHelperDecodedSignature(name, sig, resolved.Module)
                || !CoreIntrinsics.IsInterpolationStaticHelper(resolved))
                throw new NotSupportedException($"DefaultInterpolatedStringHandler {name} requires its exact MemberRef signature");
        }
        if (name == "DecDivMod1E9" && candidates.Any(CoreIntrinsics.IsDecimalDivMod))
        {
            if (!CoreIntrinsics.IsDecimalDivModSignature(reader.GetBlobReader(mr.Signature))
                || !CoreIntrinsics.IsDecimalDivModDecodedSignature(sig, resolved.DeclaringClass)
                || !CoreIntrinsics.IsDecimalDivMod(resolved))
                throw new NotSupportedException("Decimal.DecDivMod1E9 requires its exact MemberRef signature");
        }
        if (name is "WaitMultipleIgnoringSyncContext" or "WaitMultipleIgnoringSyncContextCore"
            && candidates.Any(CoreIntrinsics.IsWaitHandleRawWaitWrapper))
        {
            if (!IsWaitHandleRawWaitReference(module, reader.GetBlobReader(mr.Signature), resolved)
                || !CoreIntrinsics.IsWaitHandleRawWaitWrapperDecodedSignature(sig, resolved.Module, name)
                || !CoreIntrinsics.IsWaitHandleRawWaitWrapper(resolved))
                throw new NotSupportedException("WaitHandle raw wait wrapper requires its exact ReadOnlySpan<IntPtr> signature");
        }
        if (name == "<WaitMultipleIgnoringSyncContext>g____PInvoke|2_0"
            && candidates.Any(CoreIntrinsics.IsWaitHandleRawWaitImport))
        {
            if (!CoreIntrinsics.IsWaitHandleRawWaitImportSignature(reader.GetBlobReader(mr.Signature))
                || !CoreIntrinsics.IsWaitHandleRawWaitImport(resolved))
                throw new NotSupportedException("WaitHandle raw wait import requires its exact IntPtr pointer signature");
        }
        if (name == "Invoke" && candidates.Any(CoreIntrinsics.IsCancellationInvoke))
        {
            if (!IsCancellationInvokeReference(module, reader.GetBlobReader(mr.Signature), resolved)
                || !CoreIntrinsics.IsCancellationInvokeDecodedSignature(sig, resolved.Module)
                || !CoreIntrinsics.IsCancellationInvoke(resolved))
                throw new NotSupportedException("Cancellation callback Invoke requires its exact Delegate, Object, CancellationTokenSource signature");
        }
        if (name == "ShuffleNativeModified" && candidates.Any(CoreIntrinsics.IsSearchValuesShuffle))
        {
            if (!IsSearchValuesShuffleReference(module, reader.GetBlobReader(mr.Signature), resolved)
                || !CoreIntrinsics.IsSearchValuesShuffleDecodedSignature(sig, resolved.Module)
                || !CoreIntrinsics.IsSearchValuesShuffle(resolved))
                throw new NotSupportedException("SearchValues shuffle requires its exact Vector128<Byte> signature");
        }
        if (name is "GetRawStringDataAsUInt8" or "wcslen" && candidates.Any(CoreIntrinsics.IsStringPrivateEntryPoint))
        {
            if (!CoreIntrinsics.IsStringPrivateEntryPointSignature(name, reader.GetBlobReader(mr.Signature))
                || !CoreIntrinsics.IsStringPrivateEntryPointDecodedSignature(name, sig)
                || !CoreIntrinsics.IsStringPrivateEntryPoint(resolved))
                throw new NotSupportedException("String private entry point requires its exact byte-reference or UTF-16 pointer signature");
        }
        if (name == "VerifyCultureName" && candidates.Any(CoreIntrinsics.IsCultureInfoNameValidator))
        {
            if (!CoreIntrinsics.IsCultureInfoNameValidatorSignature(reader.GetBlobReader(mr.Signature))
                || !CoreIntrinsics.IsCultureInfoNameValidatorDecodedSignature(sig)
                || !CoreIntrinsics.IsCultureInfoNameValidator(resolved))
                throw new NotSupportedException("CultureInfo name validation requires its exact String, Boolean signature");
        }
        if (name == "get_CompareInfo" && candidates.Any(CoreIntrinsics.IsInvariantCompareInfoGetter))
        {
            if (!CoreIntrinsics.IsInvariantCompareInfoGetterSignature(reader.GetBlobReader(mr.Signature))
                || !CoreIntrinsics.IsInvariantCompareInfoGetterDecodedSignature(sig, resolved.Module)
                || !CoreIntrinsics.IsInvariantCompareInfoGetter(resolved))
                throw new NotSupportedException("Invariant CompareInfo requires its exact MemberRef signature");
        }
        if ((CoreIntrinsics.IsNativeIntegerParseCandidate(cls.FullName, name)
                || BinaryIntegerEndianContract.IsNativeOwner(cls.FullName)
                    && BinaryIntegerEndianContract.IsLeafCandidate(cls.FullName, name))
            && !CoreIntrinsics.IsNativeIntegerReference(resolved, sig, reader.GetBlobReader(mr.Signature)))
            throw new NotSupportedException("Native integer entry point requires its exact CoreLib reference and declaration");
        if (name == "OnProcessExit" && candidates.Any(CoreIntrinsics.IsAppContextOnProcessExit))
        {
            if (!CoreIntrinsics.IsAppContextOnProcessExitSignature(reader.GetBlobReader(mr.Signature))
                || sig.Header.RawValue != 0 || sig.GenericParameterCount != 0
                || sig.ParameterTypes.Length != 0 || !sig.ReturnType.IsVoid
                || !CoreIntrinsics.IsAppContextOnProcessExit(resolved))
                throw new NotSupportedException("AppContext process-exit hook requires its exact MemberRef signature");
        }
        if (name == "GetUtf8Name" && candidates.Any(CoreIntrinsics.IsRuntimeTypeHandleUtf8Name))
        {
            if (!CoreIntrinsics.IsRuntimeTypeHandleUtf8NameSignature(reader.GetBlobReader(mr.Signature))
                || sig.Header.RawValue != 0 || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Class,
                    Class: { FullName: "System.MdUtf8String", IsValueType: true } result }
                || result.Module != resolved.Module
                || sig.ParameterTypes is not [{ Kind: TypeKind.Class,
                    Class: { FullName: "System.RuntimeType", IsValueType: false } type }]
                || type.Module != resolved.Module || !CoreIntrinsics.IsRuntimeTypeHandleUtf8Name(resolved))
                throw new NotSupportedException("RuntimeTypeHandle UTF8-name query requires its exact MemberRef signature");
        }
        if (name == "ContainsGenericVariables" && candidates.Any(CoreIntrinsics.IsRuntimeTypeHandleContainsGenericVariablesStatic)
            && (CoreIntrinsics.IsRuntimeTypeHandleContainsGenericVariablesStatic(resolved) || sig.ParameterTypes.Length != 0))
        {
            if (!CoreIntrinsics.IsRuntimeTypeHandleContainsGenericVariablesStaticSignature(reader.GetBlobReader(mr.Signature))
                || sig.Header.RawValue != 0 || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
                || sig.ParameterTypes is not [{ Kind: TypeKind.Class,
                    Class: { FullName: "System.RuntimeType", IsValueType: false } type }]
                || type.Module != resolved.Module || !CoreIntrinsics.IsRuntimeTypeHandleContainsGenericVariablesStatic(resolved))
                throw new NotSupportedException("RuntimeTypeHandle static generic-variable query requires its exact MemberRef signature");
        }
        if (name == "GetFields" && candidates.Any(CoreIntrinsics.IsRuntimeTypeHandleFields)
            && (CoreIntrinsics.IsRuntimeTypeHandleFields(resolved)
                || sig.ParameterTypes is [{ Kind: TypeKind.Class, Class.FullName: "System.RuntimeType" }, _, _]))
        {
            if (!CoreIntrinsics.IsRuntimeTypeHandleFieldsSignature(reader.GetBlobReader(mr.Signature))
                || sig.Header.RawValue != 0 || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
                || sig.ParameterTypes is not [
                    { Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType", IsValueType: false } type },
                    var buffer, { Kind: TypeKind.ByRef, Element: { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 } }]
                || type.Module != resolved.Module || !CoreIntrinsics.IsRuntimeTypeFieldsSpan(buffer, resolved.Module)
                || !CoreIntrinsics.IsRuntimeTypeHandleFields(resolved))
                throw new NotSupportedException("RuntimeTypeHandle fields query requires its exact MemberRef signature");
        }
        if (name == "GetArgumentTypesFromFunctionPointer" && candidates.Any(CoreIntrinsics.IsRuntimeTypeHandleFunctionPointerArguments)
            && (CoreIntrinsics.IsRuntimeTypeHandleFunctionPointerArguments(resolved) || sig.ParameterTypes.Length == 1))
        {
            if (!CoreIntrinsics.IsRuntimeTypeHandleFunctionPointerArgumentsSignature(reader.GetBlobReader(mr.Signature))
                || sig.Header.RawValue != 0 || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.SZArray, Element: { Kind: TypeKind.Class,
                    Class: { FullName: "System.Type", IsValueType: false } element } }
                || element.Module != resolved.Module
                || sig.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } type }]
                || type.Module != resolved.Module || !CoreIntrinsics.IsRuntimeTypeHandleFunctionPointerArguments(resolved))
                throw new NotSupportedException("RuntimeTypeHandle function-pointer argument query requires its exact MemberRef signature");
        }
        if (name == "GetInterfaces" && candidates.Any(CoreIntrinsics.IsRuntimeTypeHandleInterfaces)
            && (CoreIntrinsics.IsRuntimeTypeHandleInterfaces(resolved) || sig.ParameterTypes.Length == 1))
        {
            if (!CoreIntrinsics.IsRuntimeTypeHandleInterfacesSignature(reader.GetBlobReader(mr.Signature))
                || sig.Header.RawValue != 0 || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.SZArray, Element: { Kind: TypeKind.Class,
                    Class: { FullName: "System.Type", IsValueType: false } element } }
                || element.Module != resolved.Module
                || sig.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } type }]
                || type.Module != resolved.Module || !CoreIntrinsics.IsRuntimeTypeHandleInterfaces(resolved))
                throw new NotSupportedException("RuntimeTypeHandle interfaces query requires its exact MemberRef signature");
        }
        if (name == "GetIntroducedMethods" && candidates.Any(CoreIntrinsics.IsRuntimeTypeIntroducedMethodsFactory))
        {
            if (!CoreIntrinsics.IsRuntimeTypeIntroducedMethodsFactorySignature(reader.GetBlobReader(mr.Signature))
                || sig.Header.RawValue != 0 || sig.GenericParameterCount != 0
                || sig.ReturnType != resolved.Signature.ReturnType || sig.ParameterTypes.Length != 1
                || sig.ParameterTypes[0] != resolved.Signature.ParameterTypes[0]
                || !CoreIntrinsics.IsRuntimeTypeIntroducedMethodsFactory(resolved))
                throw new NotSupportedException("RuntimeTypeHandle introduced-method factory requires its exact MemberRef signature");
        }
        if (name == "<GetGenericTypeDefinition>g__CacheGenericDefinition|50_0"
            && candidates.Any(CoreIntrinsics.IsRuntimeTypeCacheGenericDefinition))
        {
            if (!CoreIntrinsics.IsRuntimeTypeCacheGenericDefinitionSignature(reader.GetBlobReader(mr.Signature))
                || sig.Header.RawValue != 0x20 || sig.GenericParameterCount != 0 || sig.ParameterTypes.Length != 0
                || sig.ReturnType != resolved.Signature.ReturnType
                || !CoreIntrinsics.BrRuntimeTypeCacheGenericDefinition.Matches(resolved))
                throw new NotSupportedException("RuntimeTypeCache generic-definition helper requires its exact MemberRef signature");
        }
        if (name == "GetDeclaringType" && candidates.Any(CoreIntrinsics.IsRuntimeTypeHandleDeclaringType))
        {
            if (!CoreIntrinsics.IsRuntimeTypeHandleDeclaringTypeSignature(reader.GetBlobReader(mr.Signature))
                || sig.Header.RawValue != 0 || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } result }
                || sig.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } parameter }]
                || result != parameter || result.Module != resolved.Module
                || !CoreIntrinsics.BrRuntimeTypeHandleDeclaringType.Matches(resolved))
                throw new NotSupportedException("RuntimeTypeHandle declaring-type query requires its exact MemberRef signature");
        }
        if (name == "ConstructName" && candidates.Any(CoreIntrinsics.IsRuntimeTypeHandleConstructName))
        {
            if (!CoreIntrinsics.IsRuntimeTypeHandleConstructNameSignature(reader.GetBlobReader(mr.Signature))
                || sig.Header.RawValue != 0x20 || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.String }
                || sig.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { FullName: "System.TypeNameFormatFlags",
                    IsEnum: true, EnumUnderlying: PrimitiveTypeCode.Int32 } flags }]
                || flags.Module != resolved.Module || !CoreIntrinsics.BrRuntimeTypeHandleConstructName.Matches(resolved))
                throw new NotSupportedException("RuntimeTypeHandle name construction requires its exact MemberRef signature");
        }
        if (name == "GetActivationInfo" && candidates.Any(CoreIntrinsics.IsCoreClrActivationInfo)
            && (CoreIntrinsics.BrCoreClrActivationInfo.Matches(resolved)
                || sig.ParameterTypes.FirstOrDefault()?.Class?.FullName == "System.RuntimeType"
                || sig.ParameterTypes is [{ },
                    { Kind: TypeKind.ByRef, Element.Kind: TypeKind.Pointer },
                    { Kind: TypeKind.ByRef, Element.Kind: TypeKind.Pointer },
                    { Kind: TypeKind.ByRef, Element.Kind: TypeKind.Pointer },
                    { Kind: TypeKind.ByRef, Element.Kind: TypeKind.Pointer },
                    { Kind: TypeKind.ByRef, Element: { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean } }]))
        {
            if (!CoreIntrinsics.IsCoreClrActivationInfoSignature(reader.GetBlobReader(mr.Signature))
                || sig.Header.RawValue != 0 || sig.GenericParameterCount != 0
                || sig.ParameterTypes[0] is not { Kind: TypeKind.Class, Class: { FullName: "System.RuntimeType" } type }
                || type.Module != resolved.Module || !CoreIntrinsics.BrCoreClrActivationInfo.Matches(resolved))
                throw new NotSupportedException("CoreCLR activation-info bridge requires its exact MemberRef signature");
        }
        if (name == "CallDefaultStructConstructor" && candidates.Any(CoreIntrinsics.IsRuntimeTypeDefaultStructCtor))
        {
            if (!CoreIntrinsics.IsRuntimeTypeDefaultStructCtorSignature(reader.GetBlobReader(mr.Signature))
                || sig.Header.RawValue != 0x20 || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Void }
                || sig.ParameterTypes is not [{ Kind: TypeKind.ByRef,
                    Element: { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Byte } }]
                || !CoreIntrinsics.BrRuntimeTypeDefaultStructCtor.Matches(resolved))
                throw new NotSupportedException("RuntimeType in-place construction requires its exact MemberRef signature");
        }
        if (name == "CreateInstanceOfT" && candidates.Any(CoreIntrinsics.IsRuntimeTypeCreateInstanceOfT))
        {
            if (!CoreIntrinsics.IsRuntimeTypeCreateInstanceOfTSignature(reader.GetBlobReader(mr.Signature))
                || sig.Header.RawValue != 0x20 || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object }
                || sig.ParameterTypes.Length != 0 || !CoreIntrinsics.BrRuntimeTypeCreateInstanceOfT.Matches(resolved))
                throw new NotSupportedException("RuntimeType generic-caller construction requires its exact MemberRef signature");
        }
        if (name == "CreateInstanceForAnotherGenericParameter" && candidates.Any(CoreIntrinsics.IsRuntimeTypeGenericFactory))
        {
            if (!CoreIntrinsics.IsRuntimeTypeGenericFactorySignature(reader.GetBlobReader(mr.Signature), out _, out _)
                || !CoreIntrinsics.IsRuntimeTypeGenericFactoryDecodedSignature(sig, resolved.Module)
                || !CoreIntrinsics.BrRuntimeTypeGenericFactory.Matches(resolved))
                throw new NotSupportedException("RuntimeType generic factory requires its exact RuntimeType operands");
        }
        if (name == "get_NativeLength" && candidates.Any(CoreIntrinsics.IsArrayNativeLength))
        {
            if (!CoreIntrinsics.IsArrayNativeLengthSignature(reader.GetBlobReader(mr.Signature))
                || !CoreIntrinsics.IsArrayNativeLengthDecodedSignature(sig)
                || !CoreIntrinsics.BrArrayNativeLength.Matches(resolved))
                throw new NotSupportedException("System.Array.get_NativeLength requires its exact MemberRef signature");
        }
        if (name == "CheckUninitialized" && candidates.Any(CoreIntrinsics.IsGCHandleCheckUninitialized))
        {
            if (!CoreIntrinsics.IsGCHandleCheckUninitializedSignature(reader.GetBlobReader(mr.Signature))
                || !CoreIntrinsics.IsGCHandleCheckUninitializedDecodedSignature(sig)
                || !CoreIntrinsics.BrGCHandleCheckUninitialized.Matches(resolved))
                throw new NotSupportedException("System.Runtime.InteropServices.GCHandle.CheckUninitialized requires its exact MemberRef signature");
        }
        if (name == "CreateInstanceDefaultCtor" && candidates.Any(CoreIntrinsics.IsRuntimeTypeDefaultCtor))
        {
            if (!CoreIntrinsics.IsRuntimeTypeDefaultCtorSignature(reader.GetBlobReader(mr.Signature))
                || sig.Header.RawValue != 0x20 || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object }
                || sig.ParameterTypes is not [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean },
                    { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }]
                || !CoreIntrinsics.BrRuntimeTypeDefaultCtor.Matches(resolved))
                throw new NotSupportedException("RuntimeType default construction requires its exact MemberRef signature");
        }
        if (name == "CreateInstance" && candidates.Any(CoreIntrinsics.IsActivatorNamed)
            && (CoreIntrinsics.BrActivatorNamed.Matches(resolved)
                || (sig.ParameterTypes.Length is 2 or 3 or 8
                    && sig.ReturnType is { Kind: TypeKind.Class, Class.FullName: "System.Runtime.Remoting.ObjectHandle" })
                || sig.ParameterTypes.Length is 2 or 3 or 8 && sig.ParameterTypes[0].IsString))
        {
            if (!CoreIntrinsics.IsActivatorNamedSignature(reader.GetBlobReader(mr.Signature))
                || !CoreIntrinsics.IsActivatorNamedDecodedSignature(sig, resolved.Module)
                || !CoreIntrinsics.BrActivatorNamed.Matches(resolved))
                throw new NotSupportedException("Named Activator construction requires its exact MemberRef signature");
        }
        if (name == "CreateInstance" && candidates.Any(CoreIntrinsics.IsActivatorDefault)
            && !sig.ParameterTypes[0].IsString && sig.ParameterTypes[1].Kind != TypeKind.SZArray)
        {
            // Named Boolean and other near-misses must not fall back to an unrelated same-arity overload.
            if (!CoreIntrinsics.IsActivatorDefaultSignature(reader.GetBlobReader(mr.Signature))
                || sig.Header.RawValue != 0 || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object }
                || sig.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { FullName: "System.Type" } type },
                    { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean },
                    { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }]
                || type.Module != resolved.Module || !CoreIntrinsics.BrActivatorDefault.Matches(resolved))
                throw new NotSupportedException("Activator default construction requires its exact MemberRef signature");
        }
        if (name == "IsAssignableFrom" && candidates.Any(CoreIntrinsics.IsRuntimeTypeAssignableFrom))
        {
            // Arity fallback must not reinterpret an unknown source as the TypeInfo sibling.
            // That legitimate overload remains managed IL, not an additional adapter.
            if (!RuntimeTypeAssignableFromMemberRefShape(reader, mr)
                || sig.Header.RawValue != 0x20 || sig.GenericParameterCount != 0
                || sig.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
                || sig.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { FullName: "System.Type" or "System.Reflection.TypeInfo" } argument }]
                || argument.Module != resolved.Module
                || !SameTypeArg(sig.ParameterTypes[0], resolved.Signature.ParameterTypes[0]))
                throw new NotSupportedException("RuntimeType assignability query requires its exact MemberRef signature");
        }
        if (typeRefParent)
            _memberRefMethodsByTypeRef[(module.Index, SRME.GetToken(handle))] = resolved;
        else
            _memberRefMethodsBySpec[(module.Index, SRME.GetToken(handle), cls)] = resolved;
        return resolved;
    }

    private readonly Dictionary<(ClassInfo Owner, MethodDefinitionHandle Definition), MethodInfo> _vectorExplicitMethods = new();

    private bool ReadVectorForwardingReferenceType(Module module, ref BlobReader blob, GenericContext context, ClassInfo owner) =>
        owner.Context.TypeArgs is [var element]
        && ReadVectorValueInstantiation(module, ref blob, owner, 0x11)
        && ReadVectorValueElement(module, ref blob, context, element);

    private bool IsCancellationInvokeReference(Module module, BlobReader blob, MethodInfo target)
    {
        if (!CoreIntrinsics.IsCancellationInvoke(target)
            || !CoreIntrinsics.TryReadCancellationInvokeSignature(module, blob, out var callback, out var source))
            return false;
        bool Owned(EntityHandle handle, TypeDesc expected)
        {
            if (expected.Class is not { } definition) return false;
            var type = handle.Kind == HandleKind.TypeReference
                ? ResolveTypeRef(module, (TypeReferenceHandle)handle)
                : GetTypeDescForDefinition(module, (TypeDefinitionHandle)handle);
            return type is { Kind: TypeKind.Class, Class: { } cls }
                && cls.Module == definition.Module && cls.Handle == definition.Handle;
        }
        return Owned(callback, target.Signature.ParameterTypes[0]) && Owned(source, target.Signature.ParameterTypes[2]);
    }

    private bool IsWaitHandleRawWaitReference(Module module, BlobReader blob, MethodInfo target)
    {
        if (!CoreIntrinsics.IsWaitHandleRawWaitWrapper(target)
            || target.Signature.ParameterTypes[0].Class is not { } expected
            || !CoreIntrinsics.TryReadWaitHandleRawWaitWrapperSignature(target.Name, blob, out var span, out int count)
            || count != target.Signature.ParameterTypes.Length)
            return false;
        if (span.Kind == HandleKind.TypeReference
            ? SRME.GetRowNumber((TypeReferenceHandle)span) > module.Reader.TypeReferences.Count
            : SRME.GetRowNumber((TypeDefinitionHandle)span) > module.Reader.TypeDefinitions.Count)
            return false;
        var type = span.Kind == HandleKind.TypeReference
            ? ResolveTypeRef(module, (TypeReferenceHandle)span)
            : GetTypeDescForDefinition(module, (TypeDefinitionHandle)span);
        if (type is null) return false;
        return type.Kind == TypeKind.Template
            ? type.TemplateModule == expected.Module && type.TemplateHandle == expected.Handle
            : type.Kind == TypeKind.Class && type.Class is { } cls && cls.Module == expected.Module && cls.Handle == expected.Handle;
    }

    private bool IsSearchValuesShuffleReference(Module module, BlobReader blob, MethodInfo target)
    {
        if (!CoreIntrinsics.IsSearchValuesShuffle(target)
            || target.Signature.ReturnType.Class is not { } expected
            || !CoreIntrinsics.TryReadSearchValuesShuffleSignature(module, blob, out var result, out var first, out var second))
            return false;
        bool Owned(EntityHandle handle)
        {
            var type = handle.Kind == HandleKind.TypeReference
                ? ResolveTypeRef(module, (TypeReferenceHandle)handle)
                : GetTypeDescForDefinition(module, (TypeDefinitionHandle)handle);
            if (type is null) return false;
            return type.Kind == TypeKind.Template
                ? type.TemplateModule == expected.Module && type.TemplateHandle == expected.Handle
                : type.Kind == TypeKind.Class && type.Class is { } cls && cls.Module == expected.Module && cls.Handle == expected.Handle;
        }
        return Owned(result) && Owned(first) && Owned(second);
    }

    private MethodInfo ResolveVectorExplicit(ClassInfo owner, MethodSignature<TypeDesc> signature, BlobReader reference,
        Module module, GenericContext context)
    {
        if (signature.ReturnType is { Kind: TypeKind.Class, Class: { } result })
            EnsureShape(result);
        if (!CoreIntrinsics.IsVectorExplicitSignature(signature, owner)
            || reference.RemainingBytes < 2 || reference.ReadByte() != 0 || reference.ReadByte() != 1
            || !ReadVectorForwardingReferenceType(module, ref reference, context, signature.ReturnType.Class!)
            || !ReadVectorForwardingReferenceType(module, ref reference, context, owner) || reference.RemainingBytes != 0)
            throw new NotSupportedException("Vector<T>.op_Explicit requires its exact supported CoreLib reference");
        // Intrinsic generic shells deliberately have no member catalog. Resolve only
        // the requested conversion declaration without reopening their IL or metadata.
        var reader = owner.Module.Reader;
        foreach (var handle in reader.GetTypeDefinition(owner.Handle).GetMethods())
        {
            var definition = reader.GetMethodDefinition(handle);
            if (!reader.StringComparer.Equals(definition.Name, "op_Explicit"))
                continue;
            var key = (owner, handle);
            if (!_vectorExplicitMethods.TryGetValue(key, out var method))
            {
                method = new MethodInfo
                {
                    DeclaringClass = owner, Name = "op_Explicit", Handle = handle,
                    Module = owner.Module, Context = owner.Context,
                    Attributes = definition.Attributes, ImplAttributes = definition.ImplAttributes,
                    Rva = definition.RelativeVirtualAddress, PInvoke = ReadPInvoke(owner.Module, definition),
                };
            }
            if (method.DeclaringClass != owner || method.Module != owner.Module || method.Handle != handle)
                throw new NotSupportedException("Vector<T>.op_Explicit cache identity changed");
            if ((CoreIntrinsics.IsVectorExplicit(method) || CoreIntrinsics.IsVectorManagedForwarder(method))
                && SameTypeArg(signature.ReturnType, method.Signature.ReturnType))
            {
                _vectorExplicitMethods.TryAdd(key, method);
                return method;
            }
        }
        throw new NotSupportedException($"Vector<T>.op_Explicit requires its exact supported CoreLib declaration (ResolveVectorExplicit: {owner.FullName} -> {signature.ReturnType})");
    }

    // These RuntimeType queries validate their exact MemberRef. A failed resolution is a
    // refusal of the bound reference, never a cue to fall back to the intrinsic table.
    private static bool IsRuntimeTypeQueryReference(string? owner, string name) => owner switch
    {
        "System.RuntimeTypeHandle" => name is "GetAttributes" or "HasElementType" or "IsArray" or "IsByRef"
            or "IsPrimitive" or "IsPointer" or "GetElementType" or "GetModule",
        "System.RuntimeType" => name is "GetAttributeFlagsImpl" or "HasElementTypeImpl" or "IsArrayImpl"
            or "IsByRefImpl" or "IsPrimitiveImpl" or "IsPointerImpl" or "GetElementType" or "get_Module"
            or "GetRuntimeModule" or "GetTypeCodeImpl" or "GetEnumName" or "IsEnumDefined" or "IsAssignableFrom",
        _ => false,
    };

    private static bool RuntimeTypeAssignableFromMemberRefShape(MetadataReader reader, MemberReference member)
    {
        var blob = reader.GetBlobReader(member.Signature);
        if (blob.RemainingBytes < 5 || blob.ReadByte() != 0x20 || blob.ReadByte() != 1
            || blob.ReadByte() != (byte)SignatureTypeCode.Boolean || blob.ReadByte() != 0x12)
            return false;
        blob.ReadCompressedInteger();
        return blob.RemainingBytes == 0;
    }

    private static bool RuntimeTypeAttributeMemberRefShape(MetadataReader reader, MemberReference member, bool helper)
    {
        var blob = reader.GetBlobReader(member.Signature);
        if (blob.RemainingBytes < 3 || blob.ReadByte() != (helper ? 0 : 0x20)
            || blob.ReadCompressedInteger() != (helper ? 1 : 0) || blob.ReadByte() != 0x11)
            return false;
        blob.ReadCompressedInteger(); // The attribute/type-code enum is encoded as a value type.
        if (helper)
        {
            if (blob.RemainingBytes < 2 || blob.ReadByte() != 0x12)
                return false;
            blob.ReadCompressedInteger(); // RuntimeType is encoded as a reference type.
        }
        return blob.RemainingBytes == 0;
    }

    private static bool RuntimeTypeReferenceQueryMemberRefShape(MetadataReader reader, MemberReference member, bool helper)
    {
        var blob = reader.GetBlobReader(member.Signature);
        if (blob.RemainingBytes < 3 || blob.ReadByte() != (helper ? 0 : 0x20)
            || blob.ReadCompressedInteger() != (helper ? 1 : 0) || blob.ReadByte() != 0x12)
            return false;
        blob.ReadCompressedInteger(); // The return is encoded as a reference type.
        if (helper)
        {
            if (blob.RemainingBytes < 2 || blob.ReadByte() != 0x12)
                return false;
            blob.ReadCompressedInteger();
        }
        return blob.RemainingBytes == 0;
    }

    // Display names omit the defining assembly; overload keys use the model's type identity.
    private static string ParameterIdentityKey(IEnumerable<TypeDesc> types) =>
        string.Join(",", types.Select(MangleArg));

    // The exact match ResolveMemberRefMethod's disambiguation prefers.
    private static bool HasExactCandidate(List<MethodInfo> candidates, IEnumerable<TypeDesc> parameters, TypeDesc returnType)
    {
        string want = ParameterIdentityKey(parameters);
        foreach (var candidate in candidates)
            if (ParameterIdentityKey(candidate.Signature.ParameterTypes) == want
                && SameTypeArg(candidate.Signature.ReturnType, returnType))
                return true;
        return false;
    }

    /// <summary>Best-effort resolution of a non-generic MemberRef call to a real
    /// loaded method — e.g. a BCL method whose IL lives in a CoreLib passed with
    /// -r. Returns null when the parent type is intrinsic-mapped, not loaded, or
    /// the member cannot be matched, so callers fall back to intrinsics.</summary>
    public MethodInfo? TryResolveMemberRefMethod(Module module, MemberReferenceHandle handle, GenericContext callerCtx)
    {
        if (TryResolveTaskLifecycleReference(module, handle, callerCtx) is { } taskPromise) return taskPromise;
        if (TryResolveDelegateCallableReference(module, handle, callerCtx) is { } delegateBody) return delegateBody;
        ValidateNumericMemberRefOwner(module, handle, callerCtx);
        if (TryResolveScalarNumericLeafReference(module, handle, callerCtx) is { } scalarNumericLeaf) return scalarNumericLeaf;
        if (TryResolveUnsupportedAlignedReference(module, handle, callerCtx) is { } unsupportedAligned) return unsupportedAligned;
        if (TryResolveVectorAlignmentReference(module, handle, callerCtx) is { } alignment) return alignment;
        if (TryResolveConcreteVectorWrapperReference(module, handle, callerCtx) is { } concreteWrapper) return concreteWrapper;
        RejectBareVectorAsReference(module, handle, callerCtx);
        if (TryResolveConcreteVectorElementReference(module, handle, callerCtx) is { } concreteElement) return concreteElement;
        if (TryResolveVectorEstimateReference(module, handle, callerCtx) is { } vectorEstimate) return vectorEstimate;
        RejectUninstantiatedVectorMagnitudeReference(module, handle, callerCtx);
        if (TryResolveVectorLogReference(module, handle, callerCtx) is { } vectorLog) return vectorLog;
        var reader = module.Reader;
        var mr = reader.GetMemberReference(handle);
        if (mr.Parent.Kind is not (HandleKind.TypeReference or HandleKind.TypeDefinition))
            return null;
        string? full = MemberRefParentTypeName(module, handle);
        // The lowering and its callable replay need the exact definition, not the owner name.
        if (reader.StringComparer.Equals(mr.Name, "GetTypeCode")
            && CoreIntrinsics.PrimitiveGetTypeCodeOwner(full) is not null)
            return ResolveMemberRefMethod(module, handle, callerCtx);
        if (full == "System.Globalization.CultureInfo" && reader.StringComparer.Equals(mr.Name, ".ctor")
            && (mr.Parent.Kind == HandleKind.TypeDefinition
                || ResolveTypeRef(module, (TypeReferenceHandle)mr.Parent)?.Class is not null))
        {
            var constructor = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsCultureInfoBaseConstructor(constructor)) return constructor;
        }
        if (ReflectionManagedBodyContract.IsName(full, reader.GetString(mr.Name))
            && (mr.Parent.Kind == HandleKind.TypeDefinition
                || ResolveTypeRef(module, (TypeReferenceHandle)mr.Parent)?.Class is not null))
        {
            var method = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsReflectionManagedBody(method)) return method;
        }
        if (CoreIntrinsics.IsThreadingPrivateName(full, reader.GetString(mr.Name)))
            return ResolveMemberRefMethod(module, handle, callerCtx);
        if (reader.StringComparer.Equals(mr.Name, "IsKnownConstant")
            && full == "System.Runtime.CompilerServices.RuntimeHelpers")
            return CoreIntrinsics.ValidateKnownConstantCallable(ResolveMemberRefMethod(module, handle, callerCtx));
        if (full == "System.Decimal" && reader.StringComparer.Equals(mr.Name, "DecDivMod1E9"))
        {
            var divide = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsDecimalDivMod(divide)
                && CoreIntrinsics.IsDecimalDivModSignature(reader.GetBlobReader(mr.Signature))
                && CoreIntrinsics.IsDecimalDivModDecodedSignature(mr.DecodeMethodSignature(SigProvider, callerCtx), divide.DeclaringClass))
                return divide;
            throw new NotSupportedException("Decimal.DecDivMod1E9 requires its exact CoreLib reference and declaration");
        }
        if (CoreIntrinsicTypeMaps.IsPrimitiveBigMulOwner(full) && reader.StringComparer.Equals(mr.Name, "BigMul"))
        {
            var multiply = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsPrimitiveBigMulReference(multiply, mr.DecodeMethodSignature(SigProvider, callerCtx), reader.GetBlobReader(mr.Signature)))
                return multiply;
            throw new NotSupportedException("Primitive BigMul requires its exact CoreLib reference and declaration");
        }
        // An unloaded owner still uses existing intrinsic fallbacks, including
        // public DateTime constructors; a managed body needs a loaded declaration.
        if (full == "System.Threading.WaitHandle" && reader.StringComparer.Equals(mr.Name, "ToTimeoutMilliseconds"))
        {
            var helper = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsWaitHandleTimeoutConversion(helper)) return helper;
        }
        if (TryResolveTextInfoCasingReference(module, handle, callerCtx) is { } textCasing) return textCasing;
        if (CoreIntrinsics.IsDateTimeCultureMemberName(full, reader.GetString(mr.Name))
            && (mr.Parent.Kind == HandleKind.TypeDefinition
                || ResolveTypeRef(module, (TypeReferenceHandle)mr.Parent)?.Class is not null))
        {
            var method = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsDateTimeCultureManagedBody(method) || CoreIntrinsics.IsDateTimeFormatInfoBoundary(method)
                || CoreIntrinsics.IsDateTimeLeapSecondSupport(method))
                return method;
        }
        if (TryResolveNullableTypeQuery(module, handle, callerCtx) is { } query) return query;
        if (full == "System.Reflection.CustomAttributeData" && reader.StringComparer.Equals(mr.Name, "get_Constructor"))
        {
            var constructor = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsCustomAttributeDataConstructorBase(constructor))
                return constructor;
        }
        if (CoreIntrinsicTypeMaps.IsMemberMetadataDefinitionOwner(full)
            && reader.StringComparer.Equals(mr.Name, "HasSameMetadataDefinitionAs"))
        {
            try
            {
                var identity = ResolveMemberRefMethod(module, handle, callerCtx);
                if (CoreIntrinsics.IsMemberMetadataDefinition(identity))
                    return identity;
            }
            catch (NotSupportedException e) when (!IsMustEscape(e)) { }
        }
        if (full == "System.Type" && reader.StringComparer.Equals(mr.Name, "CreateGetMemberWithSameMetadataDefinitionAsNotFoundException"))
        {
            try
            {
                var factory = ResolveMemberRefMethod(module, handle, callerCtx);
                if (CoreIntrinsics.IsMemberNotFoundExceptionFactory(factory))
                    return factory;
            }
            catch (NotSupportedException e) when (!IsMustEscape(e)) { }
        }
        if (full == "System.Threading.CancellationTokenSource" && reader.StringComparer.Equals(mr.Name, "Invoke"))
        {
            var callback = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsCancellationInvoke(callback))
                return callback;
        }
        if (full == "System.Threading.WaitHandle"
            && (reader.StringComparer.Equals(mr.Name, "WaitMultipleIgnoringSyncContext")
                || reader.StringComparer.Equals(mr.Name, "WaitMultipleIgnoringSyncContextCore")
                || reader.StringComparer.Equals(mr.Name, "<WaitMultipleIgnoringSyncContext>g____PInvoke|2_0")))
        {
            var wait = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsWaitHandleRawWaitWrapper(wait) || CoreIntrinsics.IsWaitHandleRawWaitImport(wait))
                return wait;
        }
        if (full == "System.Buffers.SearchValues" && reader.StringComparer.Equals(mr.Name, "ShuffleNativeModified"))
        {
            var shuffle = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsSearchValuesShuffle(shuffle))
                return shuffle;
        }
        if (full == "System.String" && (reader.StringComparer.Equals(mr.Name, "GetRawStringDataAsUInt8")
            || reader.StringComparer.Equals(mr.Name, "wcslen")))
        {
            var helper = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsStringPrivateEntryPoint(helper)) return helper;
        }
        if (full == "System.Runtime.CompilerServices.RuntimeHelpers"
            && (reader.StringComparer.Equals(mr.Name, "IsPrimitiveType")
                || reader.StringComparer.Equals(mr.Name, "CanPrimitiveWiden")))
        {
            try
            {
                var predicate = ResolveMemberRefMethod(module, handle, callerCtx);
                if (CoreIntrinsics.IsPrimitiveElementHelper(predicate))
                    return predicate;
            }
            catch (NotSupportedException e) when (!IsMustEscape(e)) { }
        }
        if (full == "System.ThrowHelper" && reader.StringComparer.Equals(mr.Name, "GetAmbiguousMatchException"))
        {
            try
            {
                var factory = ResolveMemberRefMethod(module, handle, callerCtx);
                if (CoreIntrinsics.IsAmbiguousMatchExceptionFactory(factory))
                    return factory;
            }
            catch (NotSupportedException e) when (!IsMustEscape(e)) { }
        }
        if (full == "System.Activator" && reader.StringComparer.Equals(mr.Name, "CreateInstanceFrom"))
        {
            var blob = reader.GetBlobReader(mr.Signature);
            var header = blob.ReadSignatureHeader();
            if (header.IsGeneric)
                blob.ReadCompressedInteger();
            if (blob.ReadCompressedInteger() is 2 or 3 or 8)
            {
                var activation = ResolveMemberRefMethod(module, handle, callerCtx);
                if (CoreIntrinsics.IsActivatorFrom(activation))
                    return activation;
            }
        }
        if (full == "System.Resources.ResourceReader"
            && (reader.StringComparer.Equals(mr.Name, "CreateBinaryFormatter") || reader.StringComparer.Equals(mr.Name, "Deserialize")))
        {
            var formatter = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsResourceFormatterAccessor(formatter))
                return formatter;
        }
        if (full == "System.AppDomain" && reader.StringComparer.Equals(mr.Name, DefaultPrincipalContract.AccessorName))
        {
            var principal = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsDefaultPrincipalAccessor(principal))
                return principal;
        }
        if (full == "System.AppDomain" && reader.StringComparer.Equals(mr.Name, "ExecuteAssembly"))
        {
            var execute = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsAppDomainExecuteAssembly(execute))
                return execute;
        }
        if (full == "System.Resources.ResourceManager" && reader.StringComparer.Equals(mr.Name, "IsDefaultType"))
        {
            var helper = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsResourceManagerDefaultType(helper))
                return helper;
        }
        if (full == "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler"
            && CoreIntrinsics.IsInterpolationStaticHelperName(reader.GetString(mr.Name)))
        {
            var helper = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsInterpolationStaticHelper(helper))
                return helper;
        }
        if (full is "System.Globalization.DateTimeFormatInfo" or "System.Globalization.CultureInfo"
            && reader.StringComparer.Equals(mr.Name, "get_CompareInfo"))
        {
            var compare = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsInvariantCompareInfoGetter(compare)) return compare;
        }
        if (full == "System.AppContext" && reader.StringComparer.Equals(mr.Name, "OnProcessExit"))
        {
            var exit = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsAppContextOnProcessExit(exit))
                return exit;
        }
        if (full == "System.RuntimeTypeHandle" && reader.StringComparer.Equals(mr.Name, "ContainsGenericVariables"))
        {
            var variables = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsRuntimeTypeHandleContainsGenericVariablesStatic(variables)
                || CoreIntrinsics.IsRuntimeTypeHandleContainsGenericVariables(variables))
                return variables;
        }
        if (full == "System.RuntimeTypeHandle" && reader.StringComparer.Equals(mr.Name, "GetUtf8Name"))
        {
            var utf8Name = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsRuntimeTypeHandleUtf8Name(utf8Name))
                return utf8Name;
        }
        if (full == "System.RuntimeTypeHandle" && reader.StringComparer.Equals(mr.Name, "GetFields"))
        {
            var fields = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsRuntimeTypeHandleFields(fields))
                return fields;
        }
        if (full == "System.RuntimeTypeHandle" && reader.StringComparer.Equals(mr.Name, "GetArgumentTypesFromFunctionPointer"))
        {
            var arguments = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsRuntimeTypeHandleFunctionPointerArguments(arguments))
                return arguments;
        }
        if (full == "System.RuntimeTypeHandle" && reader.StringComparer.Equals(mr.Name, "GetInterfaces"))
        {
            var interfaces = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsRuntimeTypeHandleInterfaces(interfaces))
                return interfaces;
        }
        if (full == "System.RuntimeTypeHandle" && reader.StringComparer.Equals(mr.Name, "GetIntroducedMethods")
            && CoreIntrinsics.IsRuntimeTypeIntroducedMethodsFactorySignature(reader.GetBlobReader(mr.Signature)))
        {
            var factory = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.IsRuntimeTypeIntroducedMethodsFactory(factory))
                return factory;
        }
        if (full == "System.RuntimeTypeHandle" && reader.StringComparer.Equals(mr.Name, "CopyRuntimeTypeHandles"))
        {
            try
            {
                var copy = ResolveMemberRefMethod(module, handle, callerCtx);
                if (CoreIntrinsics.IsRuntimeTypeHandleCopy(copy))
                    return copy;
            }
            catch (NotSupportedException e) when (!IsMustEscape(e)) { }
        }
        if (full == "System.Reflection.CustomAttributeData" && reader.StringComparer.Equals(mr.Name, "GetCustomAttributes")
            && CoreIntrinsics.IsCustomAttributeDataMemberSignature(reader.GetBlobReader(mr.Signature)))
        {
            var attributes = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.BrCustomAttributeDataMember.Matches(attributes))
                return attributes;
        }
        if (full == "RuntimeTypeCache"
            && reader.StringComparer.Equals(mr.Name, "<GetGenericTypeDefinition>g__CacheGenericDefinition|50_0")
            && CoreIntrinsics.IsRuntimeTypeCacheGenericDefinitionSignature(reader.GetBlobReader(mr.Signature)))
        {
            var definition = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.BrRuntimeTypeCacheGenericDefinition.Matches(definition))
                return definition;
        }
        if (full == "System.RuntimeTypeHandle" && reader.StringComparer.Equals(mr.Name, "GetDeclaringType")
            && CoreIntrinsics.IsRuntimeTypeHandleDeclaringTypeSignature(reader.GetBlobReader(mr.Signature)))
        {
            var declaring = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.BrRuntimeTypeHandleDeclaringType.Matches(declaring))
                return declaring;
        }
        if (full == "System.RuntimeTypeHandle" && reader.StringComparer.Equals(mr.Name, "ConstructName")
            && CoreIntrinsics.IsRuntimeTypeHandleConstructNameSignature(reader.GetBlobReader(mr.Signature)))
        {
            var naming = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.BrRuntimeTypeHandleConstructName.Matches(naming))
                return naming;
        }
        if (full == "System.RuntimeTypeHandle" && reader.StringComparer.Equals(mr.Name, "GetActivationInfo")
            && CoreIntrinsics.IsCoreClrActivationInfoSignature(reader.GetBlobReader(mr.Signature)))
        {
            var bridge = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.BrCoreClrActivationInfo.Matches(bridge))
                return bridge;
        }
        if (full == "System.RuntimeType" && reader.StringComparer.Equals(mr.Name, "CallDefaultStructConstructor")
            && CoreIntrinsics.IsRuntimeTypeDefaultStructCtorSignature(reader.GetBlobReader(mr.Signature)))
        {
            var factory = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.BrRuntimeTypeDefaultStructCtor.Matches(factory))
                return factory;
        }
        if (full == "System.RuntimeType" && reader.StringComparer.Equals(mr.Name, "CreateInstanceOfT")
            && CoreIntrinsics.IsRuntimeTypeCreateInstanceOfTSignature(reader.GetBlobReader(mr.Signature)))
        {
            var factory = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.BrRuntimeTypeCreateInstanceOfT.Matches(factory))
                return factory;
        }
        if (full == "System.RuntimeTypeHandle" && reader.StringComparer.Equals(mr.Name, "CreateInstanceForAnotherGenericParameter"))
        {
            var factory = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.BrRuntimeTypeGenericFactory.Matches(factory))
                return factory;
        }
        if (full == "System.Array" && reader.StringComparer.Equals(mr.Name, "get_NativeLength"))
        {
            var helper = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.BrArrayNativeLength.Matches(helper)) return helper;
        }
        if (full == "System.Runtime.InteropServices.GCHandle" && reader.StringComparer.Equals(mr.Name, "CheckUninitialized"))
        {
            var helper = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.BrGCHandleCheckUninitialized.Matches(helper)) return helper;
        }
        if (full == "System.RuntimeType" && reader.StringComparer.Equals(mr.Name, "CreateInstanceDefaultCtor")
            && CoreIntrinsics.IsRuntimeTypeDefaultCtorSignature(reader.GetBlobReader(mr.Signature)))
        {
            var factory = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.BrRuntimeTypeDefaultCtor.Matches(factory))
                return factory;
        }
        if (full == "System.Activator" && reader.StringComparer.Equals(mr.Name, "CreateInstance"))
        {
            var blob = reader.GetBlobReader(mr.Signature);
            var header = blob.ReadSignatureHeader();
            if (header.IsGeneric)
                blob.ReadCompressedInteger();
            if (blob.ReadCompressedInteger() is 2 or 3 or 8)
            {
                var named = ResolveMemberRefMethod(module, handle, callerCtx);
                if (CoreIntrinsics.BrActivatorNamed.Matches(named))
                    return named;
            }
        }
        if (full == "System.Activator" && reader.StringComparer.Equals(mr.Name, "CreateInstance")
            && CoreIntrinsics.IsActivatorDefaultSignature(reader.GetBlobReader(mr.Signature)))
        {
            var factory = ResolveMemberRefMethod(module, handle, callerCtx);
            if (CoreIntrinsics.BrActivatorDefault.Matches(factory))
                return factory;
        }
        if (full == "System.RuntimeMethodHandle"
            && (reader.StringComparer.Equals(mr.Name, "ReboxFromNullable")
                || reader.StringComparer.Equals(mr.Name, "ReboxToNullable")))
        {
            try
            {
                var rebox = ResolveMemberRefMethod(module, handle, callerCtx);
                if (CoreIntrinsics.BrNullableReboxing.Matches(rebox))
                    return rebox;
            }
            catch (NotSupportedException e) when (!IsMustEscape(e)) { }
        }
        if (full == "System.Reflection.MethodInfo" && reader.StringComparer.Equals(mr.Name, "get_GenericParameterCount"))
        {
            try
            {
                var getter = ResolveMemberRefMethod(module, handle, callerCtx);
                if (CoreIntrinsics.IsMethodGenericParameterCount(getter))
                    return getter;
            }
            catch (NotSupportedException e) when (!IsMustEscape(e)) { }
        }
        if (full == "System.RuntimeTypeHandle"
            && (reader.StringComparer.Equals(mr.Name, "GetFirstIntroducedMethod")
                || reader.StringComparer.Equals(mr.Name, "GetNextIntroducedMethod")
                || reader.StringComparer.Equals(mr.Name, "GetRuntimeType")
                || reader.StringComparer.Equals(mr.Name, "GetRuntimeTypeChecked")
                || reader.StringComparer.Equals(mr.Name, "IsSZArray")
                || reader.StringComparer.Equals(mr.Name, "IsFunctionPointer")
                || reader.StringComparer.Equals(mr.Name, "IsUnmanagedFunctionPointer")
                || reader.StringComparer.Equals(mr.Name, "IsGenericVariable")
                || reader.StringComparer.Equals(mr.Name, "GetToken")
                || reader.StringComparer.Equals(mr.Name, "GetAttributes")
                || reader.StringComparer.Equals(mr.Name, "HasElementType")
                || reader.StringComparer.Equals(mr.Name, "IsArray")
                || reader.StringComparer.Equals(mr.Name, "IsByRef")
                || reader.StringComparer.Equals(mr.Name, "IsPrimitive")
                || reader.StringComparer.Equals(mr.Name, "IsPointer")
                || reader.StringComparer.Equals(mr.Name, "GetElementType")
                || reader.StringComparer.Equals(mr.Name, "IsTypeDefinition")
                || reader.StringComparer.Equals(mr.Name, "GetAssembly")
                || reader.StringComparer.Equals(mr.Name, "GetModule")
                || reader.StringComparer.Equals(mr.Name, "GetInstantiationInternal")
                || reader.StringComparer.Equals(mr.Name, "GetInstantiationPublic")
                || reader.StringComparer.Equals(mr.Name, "GetGenericVariableIndex")
                || reader.StringComparer.Equals(mr.Name, "ContainsGenericVariables")
                || reader.StringComparer.Equals(mr.Name, "GetConstraints")
                || reader.StringComparer.Equals(mr.Name, "MakePointer")
                || reader.StringComparer.Equals(mr.Name, "MakeByRef")
                || reader.StringComparer.Equals(mr.Name, "MakeSZArray")
                || reader.StringComparer.Equals(mr.Name, "MakeArray")
                || reader.StringComparer.Equals(mr.Name, "Instantiate")
                || reader.StringComparer.Equals(mr.Name, "GetGCHandle")
                || reader.StringComparer.Equals(mr.Name, "FreeGCHandle")
                || reader.StringComparer.Equals(mr.Name, "VerifyInterfaceIsImplemented")
                || reader.StringComparer.Equals(mr.Name, "GetMethodAt")
                || reader.StringComparer.Equals(mr.Name, "GetInterfaceMethodImplementation")
                || reader.StringComparer.Equals(mr.Name, "GetNumVirtuals")
                || reader.StringComparer.Equals(mr.Name, "GetNumVirtualsAndStaticVirtuals")
                || reader.StringComparer.Equals(mr.Name, ".ctor")
                || reader.StringComparer.Equals(mr.Name, "GetRuntimeTypeFromHandle")
                || reader.StringComparer.Equals(mr.Name, "GetRuntimeTypeFromHandleMaybeNull")
                || reader.StringComparer.Equals(mr.Name, "GetRuntimeTypeFromHandleSlow")
                || reader.StringComparer.Equals(mr.Name, "CompareCanonicalHandles")
                || reader.StringComparer.Equals(mr.Name, "SatisfiesConstraints")
                || reader.StringComparer.Equals(mr.Name, "GetDeclaringMethodForGenericParameter")
                || reader.StringComparer.Equals(mr.Name, "IsCollectible")))
        {
            try
            {
                var enumeration = ResolveMemberRefMethod(module, handle, callerCtx);
                if (CoreIntrinsics.IsCoreClrIntroducedMethodEnumeration(enumeration)
                    || CoreIntrinsics.IsCoreClrTypeMaterialization(enumeration)
                    || CoreIntrinsics.IsCoreClrCanonicalTypeComparison(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleAccessor(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleIsSZArray(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleFunctionPointerPredicate(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleIsGenericVariable(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleGetToken(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleGetAttributes(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleHasElementType(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleIsArray(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleIsByRef(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleIsPrimitive(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleIsPointer(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleGetElementType(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleIsTypeDefinition(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleGetAssembly(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleGetModule(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleInstantiation(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleGenericVariableIndex(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleContainsGenericVariables(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleContainsGenericVariablesStatic(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleUtf8Name(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleConstraints(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleMakeCompound(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleMakeArray(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleInstantiate(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeHandleConstructor(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeCacheHandleBridge(enumeration)
                    || CoreIntrinsics.IsRuntimeTypeInterfaceCheck(enumeration)
                    || CoreIntrinsics.IsCoreClrVirtualSlotCount(enumeration)
                    || CoreIntrinsics.IsCoreClrMethodSlotLookup(enumeration)
                    || CoreIntrinsics.IsCoreClrConstraintCheck(enumeration)
                    || CoreIntrinsics.IsCoreClrDeclaringMethodBridge(enumeration)
                    || CoreIntrinsics.IsCoreClrTypeCollectibilityImport(enumeration))
                    return enumeration;
            }
            catch (NotSupportedException e) when (!IsMustEscape(e)
                && !IsRuntimeTypeQueryReference(full, reader.GetString(mr.Name))) { }
        }
        if (full is not null && CoreIntrinsics.IsIntrinsicType(full))
            return null;
        ClassInfo? parentCls = mr.Parent.Kind == HandleKind.TypeDefinition
            ? module.ClassMap.GetValueOrDefault((TypeDefinitionHandle)mr.Parent)
            : ResolveTypeRef(module, (TypeReferenceHandle)mr.Parent)?.Class;
        if (parentCls is null)
            return null;
        // An intrinsic-mapped type whose bare full name isn't in s_intrinsicTypes —
        // notably a nested intrinsic value type like Lock.Scope (resolved via the
        // enclosing type). Its members route through the intrinsic table, not its IL.
        if (parentCls.IntrinsicCppName is not null)
            return null;
        try
        {
            return ResolveMemberRefMethod(module, handle, callerCtx);
        }
        catch (NotSupportedException e) when (!IsMustEscape(e)
            && !IsRuntimeTypeQueryReference(full, reader.GetString(mr.Name)))
        {
            return null;
        }
    }

    /// <summary>The declaring-type full name of a call/newobj target, resolving the
    /// MemberRef / MethodSpec / MethodDef forms; null if unresolved.</summary>
    private string? CallTargetTypeName(Module module, EntityHandle handle) => handle.Kind switch
    {
        HandleKind.MemberReference => MemberRefParentTypeName(module, (MemberReferenceHandle)handle),
        HandleKind.MethodSpecification =>
            MethodSpecParentTypeName(module, module.Reader.GetMethodSpecification((MethodSpecificationHandle)handle)),
        HandleKind.MethodDefinition => MethodDefParentTypeName(module, (MethodDefinitionHandle)handle),
        _ => null,
    };

    /// <summary>The called method's own name for a Call/Callvirt token, across the same handle
    /// kinds as <see cref="CallTargetTypeName"/> — a raw metadata-name read, resolving nothing.</summary>
    private string? CallTargetMethodName(Module module, EntityHandle handle) => handle.Kind switch
    {
        HandleKind.MemberReference =>
            module.Reader.GetString(module.Reader.GetMemberReference((MemberReferenceHandle)handle).Name),
        HandleKind.MethodSpecification =>
            MethodSpecMethodName(module, module.Reader.GetMethodSpecification((MethodSpecificationHandle)handle)),
        HandleKind.MethodDefinition =>
            module.Reader.GetString(module.Reader.GetMethodDefinition((MethodDefinitionHandle)handle).Name),
        _ => null,
    };

    private readonly HashSet<string> _featureGuardGetterNames = new(StringComparer.Ordinal);

    // MemberRefs have no property attributes. Bind their owner (including a generic
    // TypeSpec) to the definition without instantiating the type while testing liveness.
    internal bool? FeatureGuardReferenceValue(Module module, MemberReference reference, string name) =>
        _featureGuardGetterNames.Contains(name)
        && FeatureGuardMetadata.IsStaticBooleanSignature(module.Reader, reference.Signature)
        && TypeDefinitionOf(module, reference.Parent) is { } owner
        && owner.Module.FeatureGuardGetters.TryGetValue((owner.Handle, name), out var getter)
            ? owner.Module.FeatureGuardValue(getter) : null;

    private readonly bool _fastLinq;

    /// <summary>The <see cref="CoreIntrinsics.ConstFoldedGetter"/> constant as this
    /// compilation folds it. The table alone decides which getters fold, so the cut
    /// rows stay pure; every reader of the folded value asks here, so the call-site
    /// constant, the <see cref="BranchLiveness"/> verdict and the generic virtual
    /// overrides a true makes optional
    /// (<see cref="CoreIntrinsics.OptionalGvmOverrides"/>) cannot disagree.
    ///
    /// Enumerable.IsSizeOptimized selects System.Linq's size- or speed-optimized
    /// variant from an AppContext switch a transpiled binary leaves unset, so the
    /// unfolded getter keeps both variants reachable. The table's true is NativeAOT's
    /// default (UseSizeOptimizedLinq); <c>--fast-linq</c> folds false, CoreCLR's
    /// default behavior. README's "LINQ variant" lists where the two differ.</summary>
    internal bool? ConstFoldedGetter(string declType, string name) =>
        _fastLinq && name == "get_IsSizeOptimized" && declType == "System.Linq.Enumerable"
            ? false
            : CoreIntrinsics.ConstFoldedGetter(declType, name);

    /// <summary><see cref="CoreIntrinsics.ConstFoldedGetterValue"/> with this
    /// compilation's constant.</summary>
    internal bool? ConstFoldedGetterValue(MethodInfo method) =>
        ConstFoldedGetter(method.DeclaringClass.FullName, method.Name) ?? method.FeatureGuardValue;

    /// <summary>The folded compile-time constant for a call token targeting a
    /// const-folded getter (see <see cref="CoreIntrinsics.ConstFoldedGetter"/>),
    /// or null for any other call. Works on raw metadata only — it must
    /// not resolve or reach the target — and name-checks before touching the
    /// declaring type so the per-call-site probe stays cheap. The const-folded table
    /// is asked first and always wins; the platform-ISA fold only answers a
    /// <c>get_IsSupported</c> that table has no row for, so a row it gains by that
    /// name can never be shadowed.</summary>
    internal bool? ConstFoldedCallTarget(Module module, int token)
    {
        if (token == 0 || (uint)token >> 24 == 0x70)
            return null;
        var handle = SRME.EntityHandle(token);
        switch (handle.Kind)
        {
            case HandleKind.MethodDefinition:
            {
                var h = (MethodDefinitionHandle)handle;
                string name = module.Reader.GetString(module.Reader.GetMethodDefinition(h).Name);
                if (CoreIntrinsics.IsConstFoldedGetterName(name)
                    && MethodDefParentTypeName(module, h) is { } declType
                    && ConstFoldedGetter(declType, name) is { } folded)
                    return folded;
                if (module.FeatureGuardValue(h) is { } guard)
                    return guard;
                // Only an exact CoreLib definition grants this capability verdict;
                // a namesake MemberRef cannot prune code before its declaration binds.
                if (name == "get_SystemSupportsLeapSeconds"
                    && CoreIntrinsics.IsDateTimeLeapSecondSupportDefinition(module.Reader, h))
                    return false;
                return name == "get_IsSupported" ? PlatformIsaGetterFold(module, handle) : null;
            }
            case HandleKind.MemberReference:
            {
                var h = (MemberReferenceHandle)handle;
                var reference = module.Reader.GetMemberReference(h);
                string name = module.Reader.GetString(reference.Name);
                if (CoreIntrinsics.IsConstFoldedGetterName(name)
                    && MemberRefParentTypeName(module, h) is { } declType
                    && ConstFoldedGetter(declType, name) is { } folded)
                    return folded;
                if (FeatureGuardReferenceValue(module, reference, name) is { } guard)
                    return guard;
                return name == "get_IsSupported" ? PlatformIsaGetterFold(module, handle) : null;
            }
            default:
                return null;
        }
    }

    /// <summary>The <see cref="BranchLiveness"/> verdict for a <c>get_IsSupported</c> call
    /// token: the platform-ISA fold (<see cref="CoreIntrinsics.IsaGetterFold"/>) when the
    /// parent is a facade, null for every other <c>IsSupported</c> (the portable
    /// <c>Vector128&lt;T&gt;.IsSupported</c> requires closed element authority and is not
    /// folded by this raw-metadata probe). Keyed on the
    /// QUALIFIED parent name because a nested facade's bare name (<c>X64</c>) names
    /// nothing; raw metadata reads only, no resolution.</summary>
    private static bool? PlatformIsaGetterFold(Module module, EntityHandle callTarget) =>
        CallTargetQualifiedTypeName(module, callTarget) is { } q
        && CoreIntrinsics.PlatformIsaFamily(q) is { } f
            ? CoreIntrinsics.IsaGetterFold(f)
            : null;

    /// <summary>The CLR qualified name (<c>Ns.Outer+Leaf</c>) of a call token's parent
    /// type, from metadata alone: a MethodDef walks <c>TypeDefinition.GetDeclaringType</c>,
    /// a MemberRef walks <c>TypeReference.ResolutionScope</c> while it is a TypeReference.
    /// Null for a parent that is not a plain type row (a TypeSpec, a MethodSpec).</summary>
    private static string? CallTargetQualifiedTypeName(Module module, EntityHandle callTarget)
    {
        var reader = module.Reader;
        switch (callTarget.Kind)
        {
            case HandleKind.MethodDefinition:
            {
                var td = reader.GetTypeDefinition(
                    reader.GetMethodDefinition((MethodDefinitionHandle)callTarget).GetDeclaringType());
                string chain = reader.GetString(td.Name);
                for (var dh = td.GetDeclaringType(); !dh.IsNil; dh = td.GetDeclaringType())
                {
                    td = reader.GetTypeDefinition(dh);
                    chain = reader.GetString(td.Name) + "+" + chain;
                }
                string ns = reader.GetString(td.Namespace);
                return string.IsNullOrEmpty(ns) ? chain : ns + "." + chain;
            }
            case HandleKind.MemberReference:
            {
                var mr = reader.GetMemberReference((MemberReferenceHandle)callTarget);
                if (mr.Parent.Kind != HandleKind.TypeReference)
                    return null;
                var tr = reader.GetTypeReference((TypeReferenceHandle)mr.Parent);
                string chain = reader.GetString(tr.Name);
                while (tr.ResolutionScope.Kind == HandleKind.TypeReference)
                {
                    tr = reader.GetTypeReference((TypeReferenceHandle)tr.ResolutionScope);
                    chain = reader.GetString(tr.Name) + "+" + chain;
                }
                string ns = reader.GetString(tr.Namespace);
                return string.IsNullOrEmpty(ns) ? chain : ns + "." + chain;
            }
            default:
                return null;
        }
    }

    /// <summary>Classifies a call token for the typeof-equality fold's identity window
    /// (<c>typeof(A) ==/!= typeof(B)</c> feeding a branch — see
    /// <see cref="BranchLiveness"/>). Raw metadata-name reads only, name gate
    /// first, so probing a call site costs one string read; both the MemberRef
    /// arm (the common cross-assembly case) and the MethodDef arm (the loaded
    /// CoreLib's own bodies name Type's operators with MethodDef tokens) are
    /// covered, like <see cref="ConstFoldedCallTarget"/>.</summary>
    internal TypeIdentityCall ClassifyTypeIdentityCall(Module module, int token)
    {
        if (token == 0 || (uint)token >> 24 == 0x70)
            return TypeIdentityCall.None;
        var handle = SRME.EntityHandle(token);
        string? name;
        string? declType;
        switch (handle.Kind)
        {
            case HandleKind.MethodDefinition:
            {
                var h = (MethodDefinitionHandle)handle;
                name = module.Reader.GetString(module.Reader.GetMethodDefinition(h).Name);
                if (name is not ("GetTypeFromHandle" or "op_Equality" or "op_Inequality"))
                    return TypeIdentityCall.None;
                declType = MethodDefParentTypeName(module, h);
                break;
            }
            case HandleKind.MemberReference:
            {
                var h = (MemberReferenceHandle)handle;
                name = module.Reader.GetString(module.Reader.GetMemberReference(h).Name);
                if (name is not ("GetTypeFromHandle" or "op_Equality" or "op_Inequality"))
                    return TypeIdentityCall.None;
                declType = MemberRefParentTypeName(module, h);
                break;
            }
            default:
                return TypeIdentityCall.None;
        }
        if (declType != "System.Type")
            return TypeIdentityCall.None;
        return name switch
        {
            "GetTypeFromHandle" => TypeIdentityCall.GetTypeFromHandle,
            "op_Equality" => TypeIdentityCall.OpEquality,
            _ => TypeIdentityCall.OpInequality,
        };
    }

    /// <summary>The compile-time verdict for <c>typeof(A) == typeof(B)</c>
    /// over two ldtoken type tokens, or null when it must stay a runtime
    /// <c>dn2cpp_type_equals</c>. THE one shared predicate for the fold: both the
    /// reachability scanner and the emitter feed it (via the identical
    /// <see cref="BranchLiveness.ComputeCached"/> callbacks — memoized, so the
    /// scan's fill is the verdict the compiles read), which is what keeps the
    /// cut and the route in lockstep — never give one side a private variant.
    ///
    /// Null (no fold) whenever a side is open, unresolved, External, or carries a
    /// canonical placeholder (a shared body must not bake a per-instantiation
    /// answer — the poisoned-typeof taint then forces per-instantiation bodies,
    /// where the tokens are concrete and the verdict returns). Wrong sharing is
    /// worse than no fold. Decidable tokens compare by a kind-prefixed key of
    /// their own (<see cref="TypeIdentityKey"/>) — deliberately NOT
    /// <see cref="MangleArg"/> itself, whose future changes this fold must not
    /// silently track — with corlib's primitive TypeDefs/TypeRefs normalized
    /// through <see cref="WellKnownPrimitive"/> so <c>typeof(bool)</c> (a
    /// TypeRef resolving to the Boolean class) and a substituted
    /// <c>typeof(T)</c> (the interned Boolean primitive) agree.
    /// Disabled wholesale in the hot-update world (see <see cref="_hotUpdatePosture"/>).</summary>
    internal bool? TypeEqualityVerdict(Module module, int tokenA, int tokenB, GenericContext ctx)
    {
        if (_hotUpdatePosture)
            return null;
        if (FoldableTypeIdentityKey(module, tokenA, ctx) is not { } a
            || FoldableTypeIdentityKey(module, tokenB, ctx) is not { } b)
            return null;
        return a == b;
    }

    /// <summary>The identity key of one ldtoken operand for the typeof-equality fold, or
    /// null when the type is not statically decidable (which makes the whole
    /// comparison stay dynamic).</summary>
    private string? FoldableTypeIdentityKey(Module module, int token, GenericContext ctx)
    {
        if (token == 0 || (uint)token >> 24 == 0x70)
            return null;
        var handle = SRME.EntityHandle(token);
        if (handle.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference
            or HandleKind.TypeSpecification))
            return null;
        TypeDesc? t;
        try
        {
            t = ResolveTypeTokenForScan(module, handle, ctx);
        }
        catch (Exception ex) when (!IsMustEscape(ex)
                                   && ex is NotSupportedException or InvalidOperationException)
        {
            return null;
        }
        return t is null ? null : TypeIdentityKey(t);
    }

    /// <summary>The canonical identity key of a closed type for the typeof-equality fold,
    /// or null for anything the fold must not decide. Only discriminating
    /// kinds participate: a primitive, a closed placeholder-free class (with
    /// corlib's own primitive-backing TypeDefs normalized to their primitive),
    /// and an SZ array over those. Everything else — External (not loaded),
    /// generic variables, templates, byref/pointer, MD arrays — answers null:
    /// their identity is not the transpiler's to assert.
    ///
    /// <para>The key is a private internal string, never emitted, and each
    /// kind carries its own prefix so the spaces cannot cross: a
    /// global-namespace user class named <c>Int32</c> has CppName "Int32",
    /// and an unprefixed key would equate it with the int primitive — folding
    /// <c>typeof(global::Int32) == typeof(int)</c> to TRUE while the runtime
    /// (type-info pointer identity) answers false, a silent wrong-arm prune.
    /// The SZArray suffix rides on the element's own prefixed key, so
    /// <c>p:Int32[]</c> and <c>c:Int32[]</c> stay distinct too.</para></summary>
    private static string? TypeIdentityKey(TypeDesc t)
    {
        if (t.IsCanonPlaceholder)
            return null;
        switch (t.Kind)
        {
            case TypeKind.Primitive:
                return "p:" + t.Primitive;
            case TypeKind.Class:
            {
                var c = t.Class!;
                if (WellKnownPrimitive(c.FullName) is { } prim)
                    return "p:" + prim.Primitive;
                if (ContainsCanonPlaceholder(c))
                    return null;
                // An unspecialized generic (template-shaped ClassInfo) has no
                // closed identity to compare.
                if (c.GenericArity != 0 && c.Context.TypeArgs.Length != c.GenericArity)
                    return null;
                return "c:" + c.CppName;
            }
            case TypeKind.SZArray:
                return TypeIdentityKey(t.Element!) is { } elem ? elem + "[]" : null;
            default:
                return null;
        }
    }

    /// <summary>Whether a call token names a constructor — a pure name compare off the
    /// metadata, decoding nothing.</summary>
    private static bool IsCtorToken(Module module, EntityHandle handle) => handle.Kind switch
    {
        HandleKind.MemberReference =>
            module.Reader.GetString(module.Reader.GetMemberReference((MemberReferenceHandle)handle).Name) == ".ctor",
        HandleKind.MethodDefinition =>
            module.Reader.GetString(module.Reader.GetMethodDefinition((MethodDefinitionHandle)handle).Name) == ".ctor",
        _ => false,
    };

    /// <summary>Full name of a MemberRef's parent type when it is a plain
    /// TypeReference or same-module TypeDefinition; null for a TypeSpec.</summary>
    public string? MemberRefParentTypeName(Module module, MemberReferenceHandle handle)
    {
        var mr = module.Reader.GetMemberReference(handle);
        if (mr.Parent.Kind == HandleKind.TypeDefinition)
        {
            var handleDef = (TypeDefinitionHandle)mr.Parent;
            return module.ClassMap.TryGetValue(handleDef, out var cls)
                ? ReflectionTypeName(cls) : TypeFullName(module.Reader, handleDef);
        }
        if (mr.Parent.Kind != HandleKind.TypeReference)
            return null;
        var tr = module.Reader.GetTypeReference((TypeReferenceHandle)mr.Parent);
        string ns = module.Reader.GetString(tr.Namespace);
        string nm = module.Reader.GetString(tr.Name);
        return string.IsNullOrEmpty(ns) ? nm : ns + "." + nm;
    }

    /// <summary>The CLR built-in value types whose boxed form
    /// <c>dn2cpp_object_tostring</c> formats directly in the runtime. Their managed
    /// ToString pulls culture/Calli, so a boxed-format site must never reach it —
    /// the runtime already handles them.</summary>
    private static readonly HashSet<string> s_runtimeFormattedPrimitives = new()
    {
        "System.Boolean", "System.Byte", "System.SByte", "System.Int16", "System.UInt16",
        "System.Int32", "System.UInt32", "System.Int64", "System.UInt64", "System.IntPtr",
        "System.UIntPtr", "System.Single", "System.Double", "System.Char", "System.Decimal",
        "System.TimeSpan", "System.DateTime", "System.DateTimeOffset",
    };

    private static bool IsRuntimeFormattedPrimitive(ClassInfo c) => s_runtimeFormattedPrimitives.Contains(c.FullName);

    /// <summary>Whether a call target is an Object-receiver formatting method
    /// (Console.Write/WriteLine, String.Concat/Format) — the sites that format a
    /// boxed struct via its ToString.</summary>
    private bool IsObjectFormattingCall(Module module, EntityHandle handle)
    {
        if (handle.Kind != HandleKind.MemberReference)
            return false;
        var mr = module.Reader.GetMemberReference((MemberReferenceHandle)handle);
        string name = module.Reader.GetString(mr.Name);
        return MemberRefParentTypeName(module, (MemberReferenceHandle)handle) switch
        {
            "System.Console" => name is "Write" or "WriteLine",
            "System.String" => name is "Concat" or "Format",
            _ => false,
        };
    }

    /// <summary>Full name of the type that declares a MethodDef (the
    /// within-assembly case, e.g. a corelib method calling another corelib
    /// method).</summary>
    public string? MethodDefParentTypeName(Module module, MethodDefinitionHandle handle)
    {
        var md = module.Reader.GetMethodDefinition(handle);
        var td = module.Reader.GetTypeDefinition(md.GetDeclaringType());
        string ns = module.Reader.GetString(td.Namespace);
        string nm = module.Reader.GetString(td.Name);
        return string.IsNullOrEmpty(ns) ? nm : ns + "." + nm;
    }

    /// <summary>The arity-stripped full name of a class's open generic
    /// definition (e.g. an <c>AsyncTaskMethodBuilder&lt;int&gt;</c>
    /// specialization -> "System.Runtime.CompilerServices.AsyncTaskMethodBuilder");
    /// the plain <see cref="ClassInfo.FullName"/> for a non-generic class.</summary>
    public string GenericDefFullName(ClassInfo cls)
    {
        if (cls.GenericArity == 0)
            return cls.FullName;
        if (cls.GenericDefFullNameCache is { } cached)
            return cached;
        var td = cls.Module.Reader.GetTypeDefinition(cls.Handle);
        string ns = cls.Module.Reader.GetString(td.Namespace);
        string nm = cls.Module.Reader.GetString(td.Name);
        int tick = nm.IndexOf('`');
        if (tick >= 0)
            nm = nm.Substring(0, tick);
        return cls.GenericDefFullNameCache = string.IsNullOrEmpty(ns) ? nm : ns + "." + nm;
    }

    /// <summary>The dispatch key of an intrinsic class by its own identity only. A nested
    /// intrinsic (e.g. StringBuilder.ChunkEnumerator) decodes to a bare
    /// simple FullName that collides with other nested types and is not what the
    /// (declType, name) switch keys on, so resolve its enclosing type from metadata and
    /// return the enclosing-qualified name (<see cref="CoreIntrinsics.NestedDispatchName"/>).
    /// A top-level / non-registered type returns its plain FullName unchanged.</summary>
    internal string NestedIntrinsicDispatchName(ClassInfo cls)
    {
        try
        {
            var td = cls.Module.Reader.GetTypeDefinition(cls.Handle);
            if (td.GetDeclaringType() is { IsNil: false } dh)
            {
                var decl = cls.Module.Reader.GetTypeDefinition(dh);
                string encNs = cls.Module.Reader.GetString(decl.Namespace);
                string encNm = cls.Module.Reader.GetString(decl.Name);
                string encFull = string.IsNullOrEmpty(encNs) ? encNm : encNs + "." + encNm;
                if (CoreIntrinsics.IsIntrinsicNested(encFull, cls.Name))
                    return CoreIntrinsics.NestedDispatchName(encFull, cls.Name);
            }
        }
        catch (Exception e) when (!IsMustEscape(e))
        { /* unreadable metadata -> fall back to FullName */ }
        return cls.FullName;
    }

    /// <summary>The intrinsic dispatch key direct calls of an intrinsic-mapped class's
    /// members lower through when the class's own name is not that key: a closed generic's
    /// definition name, an adopted async type's BCL key, a nested intrinsic's
    /// enclosing-qualified name. Null for every other class.</summary>
    internal string? IntrinsicOwnerKey(ClassInfo cls)
    {
        if (cls.IntrinsicCppName is null)
            return null;
        if (cls.GenericArity > 0)
            return AdoptedAsyncKey(cls) ?? GenericDefFullName(cls);
        string key = AdoptedAsyncKey(cls) ?? NestedIntrinsicDispatchName(cls);
        return key == cls.FullName ? null : key;
    }

    /// <summary>The closed specialization a MethodSpec's (or MemberRef's) parent
    /// TypeSpec decodes to, when that parent is a Task-family async type modeled
    /// by a runtime struct; null otherwise. Used to route both reachability
    /// and codegen of generic async members (Start, AwaitUnsafeOnCompleted) to
    /// intrinsics instead of transpiling the TPL.</summary>
    public ClassInfo? TaskFamilyMethodSpecParent(Module module, MethodSpecification ms, GenericContext ctx)
    {
        if (ms.Method.Kind != HandleKind.MemberReference)
            return null;
        var mr = module.Reader.GetMemberReference((MemberReferenceHandle)ms.Method);
        if (mr.Parent.Kind != HandleKind.TypeSpecification)
            return null;
        var parent = module.Reader.GetTypeSpecification((TypeSpecificationHandle)mr.Parent).DecodeSignature(SigProvider, ctx);
        return parent is { Kind: TypeKind.Class, Class.IntrinsicCppName: not null } ? parent.Class : null;
    }

    /// <summary>The method name a MethodSpec instantiates (whether its method is
    /// a MemberRef or a MethodDef).</summary>
    public string MethodSpecMethodName(Module module, MethodSpecification ms) => ms.Method.Kind switch
    {
        HandleKind.MemberReference =>
            module.Reader.GetString(module.Reader.GetMemberReference((MemberReferenceHandle)ms.Method).Name),
        HandleKind.MethodDefinition =>
            module.Reader.GetString(module.Reader.GetMethodDefinition((MethodDefinitionHandle)ms.Method).Name),
        _ => "",
    };

    /// <summary>Whether a MethodSpec targets a generic method on
    /// AsyncTaskMethodBuilder — i.e. Start / AwaitUnsafeOnCompleted — in either
    /// its generic (<c>AsyncTaskMethodBuilder&lt;T&gt;</c>, TypeSpec parent) or
    /// non-generic (<c>async Task</c>, TypeRef parent) form. These are emitted
    /// inline. AsyncIteratorMethodBuilder (the `async IAsyncEnumerable&lt;T&gt;`
    /// driver) is always non-generic, and names its synchronous driver
    /// MoveNext&lt;TSM&gt; where the others name it Start&lt;TSM&gt;.</summary>
    public bool IsAsyncBuilderSpec(Module module, MethodSpecification ms, GenericContext ctx) =>
        TaskFamilyMethodSpecParent(module, ms, ctx) is not null
        || MethodSpecParentTypeName(module, ms)
            is "System.Runtime.CompilerServices.AsyncTaskMethodBuilder"
            or "System.Runtime.CompilerServices.AsyncValueTaskMethodBuilder"
            or "System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder"
            or "System.Runtime.CompilerServices.AsyncIteratorMethodBuilder"
            or "System.Runtime.CompilerServices.AsyncVoidMethodBuilder"
        // An adopted third-party builder in its NON-generic form (`async GDTask`):
        // the spec's parent is a TypeRef/MethodDef, which the TypeSpec-only probe above
        // does not see. The generic form (`async GDTask<T>`) already qualifies there, its
        // parent TypeSpec being IntrinsicCppName-mapped. Only an adopted BUILDER counts:
        // admitting any adopted type would swallow a generic method on the task type
        // itself — the shape Task.FromResult<T> / WhenAll<T> / TaskFactory.StartNew<T>
        // take — into the async lowering, which has no case for it.
        || (HasAdoptedAsync && MethodSpecParentClass(module, ms) is { } pc
            && AdoptedAsyncKey(pc)
                is "System.Runtime.CompilerServices.AsyncTaskMethodBuilder"
                or "System.Runtime.CompilerServices.AsyncValueTaskMethodBuilder");

    /// <summary>Whether a MethodSpec is an async builder's synchronous driver, Start&lt;TSM&gt;
    /// or an async iterator builder's MoveNext&lt;TSM&gt;, which lowers to a direct call of
    /// the state machine's MoveNext.</summary>
    private bool IsStateMachineDriverSpec(Module module, MethodSpecificationHandle msh, GenericContext ctx)
    {
        var ms = module.Reader.GetMethodSpecification(msh);
        return MethodSpecMethodName(module, ms) is "Start" or "MoveNext" && IsAsyncBuilderSpec(module, ms, ctx);
    }

    /// <summary>The class owning the generic method a MethodSpec instantiates, for the
    /// TypeRef (cross-assembly) and MethodDef (within-assembly) parent forms — the two
    /// shapes <see cref="TaskFamilyMethodSpecParent"/> (TypeSpec parents only) cannot
    /// see. Null for a TypeSpec parent, or when the parent is not a loaded type.
    /// <para>The MethodDef arm resolves the DECLARING TYPE, not the method: a MethodSpec
    /// always instantiates a generic method, and Pass 2 files those under
    /// <see cref="Module.GenericMethodTemplates"/> rather than <see cref="Module.MethodMap"/>
    /// — so a MethodMap lookup here silently returns null for every within-assembly
    /// spec.</para></summary>
    private ClassInfo? MethodSpecParentClass(Module module, MethodSpecification ms) => ms.Method.Kind switch
    {
        HandleKind.MemberReference =>
            module.Reader.GetMemberReference((MemberReferenceHandle)ms.Method).Parent is
                { Kind: HandleKind.TypeReference } p
                ? ResolveTypeRef(module, (TypeReferenceHandle)p)?.Class : null,
        HandleKind.MethodDefinition =>
            module.ClassMap.TryGetValue(
                module.Reader.GetMethodDefinition((MethodDefinitionHandle)ms.Method).GetDeclaringType(),
                out var cls) ? cls : null,
        _ => null,
    };

    /// <summary>The state-machine MoveNext method that AsyncTaskMethodBuilder
    /// .Start&lt;TStateMachine&gt; drives. Start runs the machine synchronously, so
    /// this call is its only reachability/codegen effect.</summary>
    public MethodInfo? StateMachineMoveNext(TypeDesc stateMachineArg)
    {
        if (stateMachineArg is not { Kind: TypeKind.Class, Class: { } sm })
            return null;
        // A generic state machine arrives as a shell; complete it. A non-generic
        // one is already populated by the main model passes — completing it again
        // would duplicate its fields/methods.
        if (sm.GenericArity > 0)
            EnsureCompleted(sm);
        return sm.Methods.FirstOrDefault(m => m.Name == "MoveNext" && m.Signature.ParameterTypes.Length == 0);
    }

    /// <summary>The continuation-registering method of a <em>custom</em> (non-Task)
    /// awaiter that genuinely suspends — <c>UnsafeOnCompleted</c>
    /// (ICriticalNotifyCompletion) for the unsafe-await path, else <c>OnCompleted</c>
    /// (INotifyCompletion): a 1-arg instance method taking a <c>System.Action</c>.
    /// The async lowering registers a synthesized Action-over-MoveNext continuation
    /// through it (<see cref="ReachCustomAwaiterContinuation"/> + the emit). Null for
    /// an intrinsic Task/Yield/ValueTask awaiter (those take the dedicated resume
    /// paths) or when the awaiter exposes no such method.</summary>
    public MethodInfo? CustomAwaiterOnCompleted(TypeDesc awaiterType, bool preferUnsafe)
    {
        if (awaiterType is not { Kind: TypeKind.Class, Class: { } awaiter }
            || awaiter.IntrinsicCppName is not null) // Task/Yield/ValueTask awaiter
            return null;
        if (awaiter.GenericArity > 0)
            EnsureCompleted(awaiter);
        // A class/struct awaiter registers through its own body. An *interface*
        // awaiter (a GetAwaiter whose declared return type is an awaiter
        // interface deriving from INotifyCompletion) exposes only the abstract
        // declaration — on itself or an inherited interface — and the emit
        // dispatches it through the interface table, so the body requirement is
        // dropped and the interface closure is walked.
        MethodInfo? FindOn(ClassInfo cls, string n, bool needBody) => cls.Methods.FirstOrDefault(m =>
            !m.IsStatic && m.Name == n && (!needBody || m.Rva != 0)
            && m.Signature.ParameterTypes is [{ Kind: TypeKind.Class, Class.IsDelegate: true }]);
        MethodInfo? Find(string n)
        {
            if (!awaiter.IsInterface)
                return FindOn(awaiter, n, needBody: true);
            var seen = new HashSet<ClassInfo>();
            var queue = new Queue<ClassInfo>();
            queue.Enqueue(awaiter);
            while (queue.Count > 0)
            {
                var itf = queue.Dequeue();
                if (!seen.Add(itf))
                    continue;
                if (itf.GenericArity > 0)
                    EnsureCompleted(itf);
                if (FindOn(itf, n, needBody: false) is { } decl)
                    return decl;
                foreach (var inherited in itf.Interfaces)
                    queue.Enqueue(inherited);
            }
            return null;
        }
        string primary = preferUnsafe ? "UnsafeOnCompleted" : "OnCompleted";
        string secondary = preferUnsafe ? "OnCompleted" : "UnsafeOnCompleted";
        return Find(primary) ?? Find(secondary);
    }

    /// <summary>For an <c>AwaitOnCompleted</c>/<c>AwaitUnsafeOnCompleted</c> over a
    /// custom (non-Task) awaiter, the emit synthesizes a <c>System.Action</c> wrapping
    /// the boxed state machine's MoveNext and calls the awaiter's
    /// OnCompleted/UnsafeOnCompleted. Neither edge is visible to
    /// <see cref="ResolveCallTarget"/> (the spec resolves only to MoveNext, and the
    /// Action is heap-built by the emit, never by IL <c>newobj</c>), so reach them
    /// here: the awaiter's continuation method, and System.Action as an allocated
    /// delegate type so its struct/type-info/invoker are emitted.</summary>
    private void ReachCustomAwaiterContinuation(Module module, MethodSpecificationHandle msh, GenericContext ctx)
    {
        var ms = module.Reader.GetMethodSpecification(msh);
        if (!IsAsyncBuilderSpec(module, ms, ctx))
            return;
        string? nm = MethodSpecMethodName(module, ms);
        if (nm is not ("AwaitOnCompleted" or "AwaitUnsafeOnCompleted"))
            return;
        var margs = ms.DecodeSignature(SigProvider, ctx).ToArray();
        if (margs.Length == 0) return;
        NoteCapturingTaskAwait(margs[0]);
        if (CustomAwaiterOnCompleted(margs[0], preferUnsafe: nm == "AwaitUnsafeOnCompleted") is not { } onCompleted)
            return;
        // An interface-declared registration method (interface-typed awaiter) is
        // dispatched through the interface table: mark the slot used so every
        // allocated implementing type wires + reaches its body.
        if (onCompleted.DeclaringClass.IsInterface)
            ReachUsedVirtual(onCompleted);
        else
            Reach(onCompleted);
        if (onCompleted.Signature.ParameterTypes is [{ Kind: TypeKind.Class, Class: { IsDelegate: true } action }])
        {
            if (action.GenericArity > 0)
                EnsureCompleted(action);
            if (action.Methods.FirstOrDefault(mm => mm.Name == "Invoke") is { } inv)
                Reach(inv);
            ReachAllocatedType(action);
        }
    }

    internal MethodInfo? SynchronizationContextPost { get; private set; }

    // An installed managed context can receive await callbacks without an IL
    // callvirt or a newobj for its delegate at the suspension site.
    private void ReachSynchronizationContextPost(Module module, EntityHandle handle)
    {
        if (SynchronizationContextPost is not null
            || CallTargetMethodName(module, handle) != SetSynchronizationContextName
            || CallTargetTypeName(module, handle) != SynchronizationContextType)
            return;
        ClassInfo? context = null;
        if (handle.Kind == HandleKind.MemberReference)
        {
            var reference = module.Reader.GetMemberReference((MemberReferenceHandle)handle);
            if (reference.Parent.Kind == HandleKind.TypeReference)
                context = ResolveTypeRef(module, (TypeReferenceHandle)reference.Parent)?.Class;
        }
        else if (module.MethodMap.TryGetValue((MethodDefinitionHandle)handle, out var setter))
            context = setter.DeclaringClass;
        ReachSynchronizationContextPost(context);
    }

    private const string SetSynchronizationContextName = "SetSynchronizationContext";
    private const string SynchronizationContextType = "System.Threading.SynchronizationContext";

    private void ReachSynchronizationContextPost(ClassInfo? context)
    {
        if (SynchronizationContextPost is not null || context is not { Module.AssemblyName: "System.Private.CoreLib" })
            return;
        var post = context.Methods.FirstOrDefault(m => m.Name == "Post" && m.IsVirtual && m.VtableSlot >= 0
            && m.Signature.ReturnType.IsVoid && m.Signature.ParameterTypes is
            [{ Kind: TypeKind.Class, Class: { IsDelegate: true, FullName: "System.Threading.SendOrPostCallback" } },
             { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object }]);
        if (post is null)
            return;
        SynchronizationContextPost = post;
        var callback = post.Signature.ParameterTypes[0].Class!;
        ReachUsedVirtual(post);
        NoteReferencedType(context);
        ReachAllocatedType(callback);
        if (callback.Methods.FirstOrDefault(m => m.Name == "Invoke") is { } invoke)
            Reach(invoke);
    }

    /// <summary>For a call to <c>ThreadPool.UnsafeQueueUserWorkItem(IThreadPoolWorkItem,
    /// bool)</c> — a MethodDef intra-corelib (ThreadPoolValueTaskSource.QueueToThreadPool)
    /// or a MemberRef from another assembly — mark the interface's <c>Execute</c> slot
    /// used so every allocated work-item type wires + reaches its Execute body, and note
    /// the interface type so its type-info symbol exists. The emit lowers the call to
    /// <c>dn2cpp_threadpool_queue_workitem</c>, which dispatches Execute through the
    /// interface table at run time — invisible to the ordinary callvirt reach.</summary>
    private void ReachThreadPoolWorkItemExecute(Module module, EntityHandle handle, GenericContext ctx)
    {
        MethodSignature<TypeDesc> sig;
        if (handle.Kind == HandleKind.MethodDefinition
            && module.MethodMap.TryGetValue((MethodDefinitionHandle)handle, out var mi))
        {
            if (!IsThreadPoolWorkItemQueue(mi.DeclaringClass.FullName, mi.Name))
                return;
            sig = mi.Signature;
        }
        else if (handle.Kind == HandleKind.MemberReference)
        {
            if (MemberRefParentTypeName(module, (MemberReferenceHandle)handle) != ThreadPoolType)
                return;
            var mr = module.Reader.GetMemberReference((MemberReferenceHandle)handle);
            if (!IsThreadPoolWorkItemQueue(ThreadPoolType, module.Reader.GetString(mr.Name)))
                return;
            sig = mr.DecodeMethodSignature(SigProvider, ctx);
        }
        else
            return;
        ReachThreadPoolWorkItemExecute(sig);
    }

    private const string ThreadPoolType = "System.Threading.ThreadPool";

    private static bool IsThreadPoolWorkItemQueue(string? owner, string name) =>
        owner == ThreadPoolType && name == "UnsafeQueueUserWorkItem";

    private void ReachThreadPoolWorkItemExecute(MethodSignature<TypeDesc> sig)
    {
        if (sig.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { IsInterface: true } itf },
                                       { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }])
            return;
        if (itf.Methods.FirstOrDefault(mm =>
                mm.Name == "Execute" && !mm.IsStatic && mm.Signature.ParameterTypes.Length == 0)
            is not { VtableSlot: >= 0 } exec)
            return;
        ReachUsedVirtual(exec);
        NoteReferencedType(itf);
    }

    /// <summary>The <c>GetStatus(short)</c> / <c>GetResult(short)</c> /
    /// <c>OnCompleted(Action&lt;object&gt;, object, short, flags)</c> members of a
    /// (closed) <c>IValueTaskSource(&lt;T&gt;)</c>
    /// interface, or null when the shape doesn't match. Shared by the
    /// IValueTaskSource-backed <c>new ValueTask(source, token)</c> bridge's reach
    /// (<see cref="ReachValueTaskSourceBridge"/>) and emit sides.</summary>
    internal (MethodInfo GetStatus, MethodInfo GetResult, MethodInfo OnCompleted)? ValueTaskSourceMembers(ClassInfo itf)
    {
        if (itf.GenericArity > 0)
            EnsureCompleted(itf);
        var getStatus = itf.Methods.FirstOrDefault(m =>
            m.Name == "GetStatus" && !m.IsStatic && m.Signature.ParameterTypes.Length == 1);
        var getResult = itf.Methods.FirstOrDefault(m =>
            m.Name == "GetResult" && !m.IsStatic && m.Signature.ParameterTypes.Length == 1);
        var onCompleted = itf.Methods.FirstOrDefault(m =>
            m.Name == "OnCompleted" && !m.IsStatic && m.Signature.ParameterTypes.Length == 4
            && m.Signature.ParameterTypes[0] is { Kind: TypeKind.Class, Class.IsDelegate: true });
        if (getStatus is null || getResult is null || onCompleted is null
            || getStatus.VtableSlot < 0 || getResult.VtableSlot < 0 || onCompleted.VtableSlot < 0)
            return null;
        return (getStatus, getResult, onCompleted);
    }

    /// <summary>For an IValueTaskSource-backed <c>new ValueTask(&lt;T&gt;)(source,
    /// token)</c> — a TypeSpec-parented MemberRef (the generic form) or a MethodDef
    /// on the non-generic ValueTask — the emit bridges the source onto a pending
    /// runtime task whose status and completion paths dispatch the interface's
    /// GetStatus / GetResult / OnCompleted through the source's interface table and
    /// invoke a runtime-built
    /// Action&lt;object&gt;-shaped continuation delegate. None of those edges is an
    /// IL call site, so reach them here: the three interface slots (so every allocated
    /// source type wires + reaches its impls) and the Action&lt;object&gt; delegate
    /// type as allocated (the runtime stamps its type-info on the bridge delegate,
    /// and the source's own continuation-invoke IL calls through it).</summary>
    private void ReachValueTaskSourceBridge(Module module, EntityHandle handle, GenericContext ctx)
    {
        MethodSignature<TypeDesc> sig;
        if (handle.Kind == HandleKind.MemberReference)
        {
            var mr = module.Reader.GetMemberReference((MemberReferenceHandle)handle);
            if (mr.Parent.Kind == HandleKind.TypeSpecification)
            {
                if (module.Reader.GetTypeSpecification((TypeSpecificationHandle)mr.Parent).DecodeSignature(SigProvider, ctx)
                        is not { Kind: TypeKind.Class, Class: { } vcls }
                    || GenericDefFullName(vcls) != "System.Threading.Tasks.ValueTask")
                    return;
                sig = mr.DecodeMethodSignature(SigProvider, vcls.Context);
            }
            // The NON-generic ValueTask's source-backed ctor written by an app assembly
            // is a TypeRef-parented MemberRef, which the TypeSpec probe above does not
            // see (it only matches the generic ValueTask<T>). Every `async
            // IAsyncEnumerable<T>` iterator emits one, in its DisposeAsync.
            else if (mr.Parent.Kind == HandleKind.TypeReference
                     && MemberRefParentTypeName(module, (MemberReferenceHandle)handle)
                        == "System.Threading.Tasks.ValueTask")
                sig = mr.DecodeMethodSignature(SigProvider, ctx);
            else
                return;
        }
        else if (handle.Kind == HandleKind.MethodDefinition
                 && module.MethodMap.TryGetValue((MethodDefinitionHandle)handle, out var mi)
                 && mi.DeclaringClass.FullName == "System.Threading.Tasks.ValueTask"
                 && mi.Name == ".ctor")
            sig = mi.Signature;
        else
            return;
        ReachValueTaskSourceBridge(sig);
    }

    private void ReachValueTaskSourceBridge(MethodSignature<TypeDesc> sig)
    {
        if (sig.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { IsInterface: true } itf },
                                       { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int16 }])
            return;
        if (ValueTaskSourceMembers(itf) is not { } members)
            return;
        ReachUsedVirtual(members.GetStatus);
        ReachUsedVirtual(members.GetResult);
        ReachUsedVirtual(members.OnCompleted);
        ReachCancellationException();
        NoteReferencedType(itf);
        if (members.OnCompleted.Signature.ParameterTypes[0] is { Kind: TypeKind.Class, Class: { } action })
        {
            if (action.GenericArity > 0)
                EnsureCompleted(action);
            if (action.Methods.FirstOrDefault(mm => mm.Name == "Invoke") is { } inv)
                Reach(inv);
            ReachAllocatedType(action);
        }
    }

    /// <summary>Whether a call is a Task or ValueTask builder's
    /// <c>SetException(Exception)</c>. A generic builder's MemberRef parent is a
    /// TypeSpec, so the plain parent-name helper cannot identify it.</summary>
    private bool IsAsyncTaskBuilderSetException(
        Module module, EntityHandle handle, GenericContext ctx)
    {
        if (CallTargetMethodName(module, handle) != "SetException")
            return false;
        if (IsAsyncTaskBuilderName(CallTargetTypeName(module, handle)))
            return true;
        ClassInfo? cls = null;
        if (handle.Kind == HandleKind.MemberReference)
        {
            var mr = module.Reader.GetMemberReference((MemberReferenceHandle)handle);
            cls = mr.Parent.Kind switch
            {
                HandleKind.TypeReference =>
                    ResolveTypeRef(module, (TypeReferenceHandle)mr.Parent)?.Class,
                HandleKind.TypeSpecification =>
                    module.Reader.GetTypeSpecification((TypeSpecificationHandle)mr.Parent)
                        .DecodeSignature(SigProvider, ctx).Class,
                _ => null,
            };
        }
        else if (handle.Kind == HandleKind.MethodDefinition)
        {
            var md = module.Reader.GetMethodDefinition((MethodDefinitionHandle)handle);
            module.ClassMap.TryGetValue(md.GetDeclaringType(), out cls);
        }
        return cls is not null && IsAsyncTaskBuilder(cls);
    }

    private static bool IsAsyncTaskBuilderName(string? name) =>
        name is "System.Runtime.CompilerServices.AsyncTaskMethodBuilder"
            or "System.Runtime.CompilerServices.AsyncValueTaskMethodBuilder"
            or "System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder";

    // A Task or ValueTask builder, generic or not, or an adopted one.
    private bool IsAsyncTaskBuilder(ClassInfo cls) =>
        IsAsyncTaskBuilderName(GenericDefFullName(cls))
        || HasAdoptedAsync && AdoptedAsyncKey(cls) is
            "System.Runtime.CompilerServices.AsyncTaskMethodBuilder"
            or "System.Runtime.CompilerServices.AsyncValueTaskMethodBuilder";

    /// <summary>The body a <c>constrained.&lt;cls&gt; callvirt callee</c> on a value type
    /// devirtualizes to, or null when the type provides none.
    ///
    /// <para><b>THE resolution</b> — the emit route (MethodCompiler.EmitConstrainedCall)
    /// and the reachability cut (ReachConstrainedImpl) both ask this and nothing else, so
    /// <c>cut ⟹ route</c> holds by construction. A second copy that drifted would either
    /// dangle a mangled name at C++ link time or, worse, call a different body than the one
    /// reachability transpiled.</para>
    ///
    /// <para>The typed <c>IEquatable&lt;T&gt;::Equals(!0)</c> /
    /// <c>IComparable&lt;T&gt;::CompareTo(!0)</c> slots are answered first: the erased
    /// <c>!0</c> makes the signature walk match the struct's <c>Equals(object)</c> override
    /// instead of the typed overload the interface dispatch must reach (SRM's
    /// Symbolic.BitVector has both). The non-generic <c>System.IComparable</c> (no type
    /// args, boxed argument) keeps the signature path.</para></summary>
    internal MethodInfo? ConstrainedImplOf(ClassInfo cls, MethodInfo callee) =>
        ConstrainedImplOf(cls, callee, out _);

    /// <summary><see cref="ConstrainedImplOf(ClassInfo, MethodInfo)"/>, also reporting
    /// through <paramref name="ambiguous"/> that a null answer comes from sibling
    /// interface overrides with no most specific one.</summary>
    internal MethodInfo? ConstrainedImplOf(ClassInfo cls, MethodInfo callee, out bool ambiguous)
    {
        ambiguous = false;
        EnsureCompleted(cls);
        if (callee.DeclaringClass.IsInterface && !callee.IsVirtual)
            return callee.IsStatic || callee.Rva == 0 ? null : callee;
        // A generic virtual method binds per instantiation, as its dispatcher's case
        // for the type does.
        if (callee.DeclaringClass.IsInterface && IsGvmCall(callee))
        {
            // Through variance the slot is the implemented instantiation's, its default
            // body included.
            var slot = NewGvmDispatch(callee, callSite: false);
            if (!ImplementsInterface(cls, callee.DeclaringClass))
            {
                if (VariantInterfaceGvmOrNull(slot, cls) is not { } variant)
                    return null;
                slot = variant;
            }
            if (InterfaceGvmCaseOrNull(slot, cls, out ambiguous) is { } gvmImpl)
                return gvmImpl;
            return ambiguous || slot.Gvm.IsAbstract || slot.Gvm.Rva == 0 ? null : slot.Gvm;
        }
        if (callee.DeclaringClass is { IsInterface: true } itf
            && itf.Context.TypeArgs is [{ Kind: TypeKind.Class, Class: { } selfArg }]
            && selfArg == cls
            && callee.Signature.ParameterTypes.Length == 1)
        {
            switch (GenericDefFullName(itf))
            {
                case "System.IEquatable" when callee.Name == "Equals"
                    && EffectiveTypedEquals(cls) is { } teq:
                    return teq;
                case "System.IComparable" when callee.Name == "CompareTo"
                    && EffectiveTypedCompareTo(cls) is { } tct:
                    return tct;
            }
        }
        if (DeclaredImplOf(cls, callee) is { } direct)
            return direct;
        if (!callee.DeclaringClass.IsInterface)
            return null;
        // Variance converts some instantiations and not others (IIn<object>, never IIn<int>,
        // serves IIn<string>); the slot is the one dispatch through a box binds.
        if (!ImplementsInterface(cls, callee.DeclaringClass)
            && FirstVariantInterfaceOrNull(cls, callee.DeclaringClass) is { } variantItf
            && CorrespondingSlotOrNull(variantItf, callee) is { } variantSlot)
            return DeclaredImplOf(cls, variantSlot)
                ?? (ResolveItfImplOrNull(cls, variantSlot, out ambiguous) is { DeclaringClass.IsInterface: true } variantBody
                    ? variantBody
                    : null);
        // The callee names a DIFFERENT instantiation of an interface the type implements —
        // legal through variance (`struct S : I<object>` invoked as `I<string>::M` for a
        // contravariant `I<in T>`), or the one a placeholder receiver stands for (`S<CnRef>`
        // for `S<object> : I<object>`), and the exact-slot probe above maps no name for it.
        // Re-ask against the slot the type really declares. Matching name + parameter COUNT
        // instead would pick whichever same-named overload metadata happened to order first.
        MethodInfo? found = null;
        foreach (var slot in VariantInterfaceSlots(cls, callee))
        {
            if (DeclaredImplOf(cls, slot) is not { } impl || ReferenceEquals(impl, found))
                continue;
            // A placeholder stands for several instantiations (int and an int-backed enum
            // share one width), so only a real instantiation can pick among their bodies;
            // the shared trial taints on the null.
            if (found is not null
                && (ContainsCanonPlaceholder(callee.DeclaringClass) || ContainsCanonPlaceholder(cls)))
                return null;
            if (found is not null)
                throw new NotSupportedException(
                    $"constrained callvirt: {cls.FullName} implements several instantiations of "
                    + $"{callee.DeclaringClass.FullName} whose {callee.Name} slots bind to different "
                    + "bodies — the variance-compatible one cannot be told apart here");
            found = impl;
        }
        if (found is not null || !ImplementsInterface(cls, callee.DeclaringClass))
            return found;
        return ResolveItfImplOrNull(cls, callee, out ambiguous) is { DeclaringClass.IsInterface: true } body
            ? body
            : null;
    }

    /// <summary>The implementation <paramref name="cls"/> or one of its bases declares for
    /// the EXACT slot <paramref name="target"/>: the .override row first (an explicit
    /// implementation's dotted metadata name is invisible to the signature scan), then a
    /// full name+signature match — <see cref="MethodInfo.SigKey"/> covers the parameter
    /// types and the return type, and one MethodDef row is one generic arity. Per level, so
    /// a derived level's match outranks a base's. A virtual class slot holds its own method
    /// or an override, never a non-virtual or new-slot method of the same signature.
    ///
    /// <para>An interface slot maps by name only a public virtual method (ECMA-335
    /// II.12.2), and only for an interface <paramref name="cls"/> implements: another
    /// instantiation (variance, or an interface a placeholder receiver relates to none)
    /// binds through <see cref="VariantInterfaceSlots"/>. Substitution can make methods
    /// alike (F(object) beside F(X) at X = object), so where <paramref name="cls"/> has
    /// type arguments the definitions decide, the interface method spelled through the
    /// interface list of <paramref name="cls"/>.</para></summary>
    private MethodInfo? DeclaredImplOf(ClassInfo cls, MethodInfo target)
    {
        bool interfaceSlot = target.DeclaringClass.IsInterface;
        bool mapsByName = !interfaceSlot || ImplementsInterface(cls, target.DeclaringClass);
        string? shape = null;
        for (var c = cls; c is not null; c = c.BaseClass)
        {
            EnsureCompleted(c);
            if (c.ExplicitInterfaceImpls.TryGetValue(target, out var em))
                return em;
            if (!mapsByName || c.MethodsNamed(target.Name) is not { } named)
                continue;
            MethodInfo? undecided = null;
            foreach (var x in named)
            {
                if (x.IsStatic || x.Rva == 0 || x.SigKey != target.SigKey)
                    continue;
                if (!interfaceSlot)
                {
                    if (!target.IsVirtual || ReferenceEquals(x, target) || (x.IsVirtual && !x.IsNewSlot))
                        return x;
                    continue;
                }
                if (!x.IsVirtual || !x.IsPublic)
                    continue;
                bool? same = cls.Context.TypeArgs.Length == 0 ? null
                    : SameDefinitionShape(shape ??= InterfaceMethodShape(cls, target), DefinitionShape(cls, x));
                if (same == true)
                    return x;
                if (same is null)
                    undecided ??= x;
            }
            if (undecided is not null)
                return undecided;
        }
        return null;
    }

    /// <summary>The slots of the interfaces <paramref name="cls"/> actually implements that
    /// correspond to <paramref name="callee"/> on a DIFFERENT instantiation of the same
    /// interface definition. Correspondence is the shared MethodDef row, which is exact:
    /// same name, same parameter count, same generic arity, same declaration order.
    /// The DAG walk reads shape only (<c>Interfaces</c>); members are pulled for the few
    /// nodes that are instantiations of the callee's own definition, never for the rest.
    /// </summary>
    private List<MethodInfo> VariantInterfaceSlots(ClassInfo cls, MethodInfo callee)
    {
        var slots = new List<MethodInfo>();
        var def = callee.DeclaringClass;
        var seen = new HashSet<ClassInfo>();
        var pending = new Stack<ClassInfo>();
        for (var b = cls; b is not null; b = b.BaseClass)
            foreach (var i in b.Interfaces)
                pending.Push(i);
        while (pending.Count > 0)
        {
            var i = pending.Pop();
            if (!seen.Add(i))
                continue;
            foreach (var up in i.Interfaces)
                pending.Push(up);
            if (ReferenceEquals(i, def) || i.Handle != def.Handle || i.Module != def.Module)
                continue;
            if (CorrespondingSlotOrNull(i, callee) is { } slot)
                slots.Add(slot);
        }
        return slots;
    }

    /// <summary>The slot of interface instantiation <paramref name="i"/> that shares
    /// <paramref name="callee"/>'s MethodDef row, the exact correspondence between two
    /// instantiations of one definition.</summary>
    private MethodInfo? CorrespondingSlotOrNull(ClassInfo i, MethodInfo callee)
    {
        EnsureCompleted(i);
        if (i.MethodByTemplate.TryGetValue(callee.Handle, out var slot))
            return slot;
        return i.Methods.FirstOrDefault(m => m.Handle == callee.Handle);
    }

    /// <summary>Full name of the type owning the (generic) method a MethodSpec
    /// instantiates, resolving whether the spec's method is a MemberRef
    /// (cross-assembly) or a MethodDef (within-assembly).</summary>
    public string? MethodSpecParentTypeName(Module module, MethodSpecification ms) => ms.Method.Kind switch
    {
        HandleKind.MemberReference => MemberRefParentTypeName(module, (MemberReferenceHandle)ms.Method),
        HandleKind.MethodDefinition => MethodDefParentTypeName(module, (MethodDefinitionHandle)ms.Method),
        _ => null,
    };

    public MethodInfo? ResolveMethodHandle(Module module, EntityHandle handle, GenericContext ctx, ClassInfo? currentClass = null)
    {
        switch (handle.Kind)
        {
            case HandleKind.MethodDefinition:
                var h = (MethodDefinitionHandle)handle;
                if (currentClass != null && currentClass.GenericArity > 0 && currentClass.MethodByTemplate.TryGetValue(h, out var inst))
                    return inst;
                return module.MethodMap.TryGetValue(h, out var mi) ? mi : null;
            case HandleKind.MethodSpecification:
                return ResolveMethodSpec(module, (MethodSpecificationHandle)handle, ctx);
            case HandleKind.MemberReference:
                return ResolveMemberRefMethod(module, (MemberReferenceHandle)handle, ctx);
            default:
                return null;
        }
    }

    /// <summary>The loaded definition declaring the method a call-family token names,
    /// read off the token's metadata alone: nothing is instantiated or decoded. Null
    /// when the declaring type is neither a loaded definition nor an instantiation of
    /// one (an array accessor, an unloaded reference).</summary>
    internal (Module Module, TypeDefinitionHandle Handle)? DeclaringDefinitionOf(Module module, EntityHandle method)
    {
        var reader = module.Reader;
        switch (method.Kind)
        {
            case HandleKind.MethodDefinition:
                return (module, reader.GetMethodDefinition((MethodDefinitionHandle)method).GetDeclaringType());
            case HandleKind.MethodSpecification:
                var generic = reader.GetMethodSpecification((MethodSpecificationHandle)method).Method;
                return DeclaringDefinitionOf(module, generic);
            case HandleKind.MemberReference:
                var parent = reader.GetMemberReference((MemberReferenceHandle)method).Parent;
                return parent.Kind == HandleKind.MethodDefinition
                    ? DeclaringDefinitionOf(module, parent)
                    : TypeDefinitionOf(module, parent);
            default:
                return null;
        }
    }

    internal (Module Module, TypeDefinitionHandle Handle)? TypeDefinitionOf(Module module, EntityHandle type)
    {
        switch (type.Kind)
        {
            case HandleKind.TypeDefinition:
                return (module, (TypeDefinitionHandle)type);
            case HandleKind.TypeReference:
                return TemplateOrClassDef(ResolveTypeRef(module, (TypeReferenceHandle)type)) is ({ } m, var h)
                    ? (m, h)
                    : null;
            case HandleKind.TypeSpecification:
                var blob = module.Reader.GetBlobReader(
                    module.Reader.GetTypeSpecification((TypeSpecificationHandle)type).Signature);
                if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
                    return null;
                blob.ReadSignatureTypeCode();
                return TypeDefinitionOf(module, blob.ReadTypeHandle());
            default:
                return null;
        }
    }
}
