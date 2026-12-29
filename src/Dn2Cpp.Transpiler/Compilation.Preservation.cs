using System.Reflection.Metadata;
using PreserveKind = Dn2Cpp.PreservationReader.PreserveKind;
using PreservePolicy = Dn2Cpp.PreservationReader.PreservePolicy;

namespace Dn2Cpp;

internal sealed partial class Compilation
{
    private readonly IReadOnlyList<string> _projectRoots;
    private readonly IReadOnlyList<string> _linkXmlFiles;
    private readonly bool _hasEffectiveILDietPreservation;
    private readonly HashSet<string> _linkFeatures;
    private Dictionary<(int Module, TypeDefinitionHandle Type), PreservePolicy> _preservePolicies = new();
    private PreservationReader _preservationReader = null!;
    private HashSet<int> _dormantEmbeddedOwners = new();
    private readonly SortedSet<int> _pendingEmbeddedOwners = new();
    private readonly HashSet<ClassInfo> _embeddedOwnerShapes = new();
    private readonly HashSet<ClassInfo> _explicitReflectionKeep = new();
    private readonly HashSet<ClassInfo> _activatedConditionalPolicies = new();
    private bool _preservationSeedingActive;
    private int _memberTableDepth;
    private List<ClassInfo>? _deferredPreservation;
    private long _conditionalPreservePasses, _conditionalPreserveVisits;
    private long _conditionalPreserveChecks, _conditionalPreserveActivations;
    private readonly HashSet<(int Module, TypeDefinitionHandle Type)> _conditionalPreserveDefinitions = new();
    private readonly List<ClassInfo> _conditionalPreserveClasses = new();
    private readonly Dictionary<ClassInfo, int> _conditionalPreserveOrdinals = new();
    private readonly SortedSet<int> _conditionalPreservePending = new();
    private readonly HashSet<int> _conditionalPreserveDeferred = new();
    private int _conditionalPreserveClassCursor;
    private int _conditionalPreservePosition = -1;

    // A generic definition's rule applies to the instantiations the program mints, never
    // to one minted only by applying the rule (its signatures, or bodies only it admitted),
    // so preserve cannot expand a self-nesting generic. A program body that later names
    // such an instantiation, or reaches such a body, restores the rule for it.
    private readonly HashSet<MethodInfo> _preserveOnlyBodies = new();
    private readonly HashSet<ClassInfo> _preserveMintedInstances = new();
    private int _instancePreserveDepth;
    private bool _scanningBody, _scanningPreserveOnlyBody;

    private bool MintingFromPreserve => _instancePreserveDepth > 0 || _scanningPreserveOnlyBody
        || _decodingMember is { Spec: var decoding } && _preserveMintedInstances.Count > 0
            && _preserveMintedInstances.Contains(decoding);

    /// <summary>Records <paramref name="m"/> as admitted only by an instantiation's preserve
    /// rule, or restores a program edge to it; true when it must be scanned again.</summary>
    private bool NotePreserveReach(MethodInfo m)
    {
        if (MintingFromPreserve || !_scanningBody && _preserveMintedInstances.Count > 0
            && _preserveMintedInstances.Contains(m.DeclaringClass))
        {
            if (!Reachable.Contains(m))
                _preserveOnlyBodies.Add(m);
            return false;
        }
        return _preserveOnlyBodies.Count > 0 && _preserveOnlyBodies.Remove(m);
    }

    private readonly List<ClassInfo> _preserveRestored = new();

    private void NotePreserveMint(ClassInfo spec, bool minted)
    {
        if (!_preservationSeedingActive)
            return;
        if (minted)
        {
            if (MintingFromPreserve)
                _preserveMintedInstances.Add(spec);
        }
        else if (_scanningBody && !MintingFromPreserve && _preserveMintedInstances.Remove(spec))
            _preserveRestored.Add(spec);
    }

    /// <summary>Applies the rule to the instantiations program bodies named during the
    /// last scan, outside it, so no walk of the scan sees the model grow.</summary>
    private void ApplyRestoredPreservation()
    {
        for (int i = 0; i < _preserveRestored.Count; i++)
        {
            var spec = _preserveRestored[i];
            if (spec.ShapeReady)
                ApplyPreservation(spec);
        }
        _preserveRestored.Clear();
    }

    private void DiscoverPreservationPolicies()
    {
        var modules = Modules.Select(module => new PreservationModule
        {
            Index = module.Index, AssemblyName = module.AssemblyName, Reader = module.Reader, PE = module.PE,
            OriginalPath = OriginalAssemblyPaths[module.Index], IsTargetFramework = module.IsTargetFramework,
        }).ToList();
        _preservationReader = new PreservationReader(modules, _projectRoots, _linkXmlFiles, _linkFeatures.ToArray())
        {
            EffectiveLinkXmlPath = EffectivePreservationPath(),
        };
        _preservePolicies = _preservationReader.Read();
        _dormantEmbeddedOwners = _preservationReader.EmbeddedOwners();
        NoteEmbeddedOwnerUse(AppModule.Index);
        foreach (var (key, policy) in _preservePolicies)
        {
            if (policy.HasUnconditional) NoteEmbeddedOwnerUse(key.Module);
            if (policy.HasConditional) _conditionalPreserveDefinitions.Add(key);
        }
    }

    private string? EffectivePreservationPath()
    {
        if (_hasEffectiveILDietPreservation)
            return Path.GetFullPath(_linkXmlFiles[0]);
        // An explicit replay of an ILDiet generation uses the same resolved
        // selectors as the integrated driver. Other link.xml inputs stay independent.
        string adjacent = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(Modules[0].Path))!, "preservation.xml");
        foreach (string path in _linkXmlFiles)
            if (string.Equals(Path.GetFullPath(path), adjacent, Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                && TryPreservationTypeNames()?.TryGet(AppModule.AssemblyName, out _) == true)
                return adjacent;
        return null;
    }

    private void NoteEmbeddedOwnerUse(int module)
    {
        if (_dormantEmbeddedOwners.Count != 0 && _dormantEmbeddedOwners.Remove(module))
            _pendingEmbeddedOwners.Add(module);
    }

    private void NoteEmbeddedClassUse(ClassInfo cls)
    {
        if (_dormantEmbeddedOwners.Count == 0)
            return;
        NoteEmbeddedOwnerUse(cls.Module.Index);
        if (!cls.ShapeReady || !_embeddedOwnerShapes.Add(cls))
            return;
        foreach (var argument in cls.Context.TypeArgs) NoteEmbeddedTypeUse(argument);
        if (cls.BaseClass is { } parent) NoteEmbeddedClassUse(parent);
        foreach (var itf in cls.Interfaces) NoteEmbeddedClassUse(itf);
    }

    private void NoteEmbeddedTypeUse(TypeDesc type)
    {
        if (_dormantEmbeddedOwners.Count == 0)
            return;
        if (type.Class is { } cls) NoteEmbeddedClassUse(cls);
        if (type.TemplateModule is { } module) NoteEmbeddedOwnerUse(module.Index);
        if (type.Element is { } element) NoteEmbeddedTypeUse(element);
        if (type.GenericArgs is { } arguments)
            foreach (var argument in arguments) NoteEmbeddedTypeUse(argument);
        if (type.FunctionSignature is { } function)
            foreach (var part in function.Types) NoteEmbeddedTypeUse(part);
    }

    private bool ActivateEmbeddedPreservationPolicies()
    {
        if (!_preservationSeedingActive || _pendingEmbeddedOwners.Count == 0)
            return false;
        var changed = new HashSet<(int Module, TypeDefinitionHandle Type)>();
        while (_pendingEmbeddedOwners.Count != 0)
        {
            int owner = _pendingEmbeddedOwners.Min;
            _pendingEmbeddedOwners.Remove(owner);
            foreach (var (key, policy) in _preservationReader.ReadEmbeddedDescriptor(owner, out _))
            {
                if (_preservePolicies.TryGetValue(key, out var previous))
                    previous.Include(policy);
                else
                    _preservePolicies.Add(key, policy);
                if (policy.HasUnconditional) NoteEmbeddedOwnerUse(key.Module);
                if (policy.HasConditional && _conditionalPreserveDefinitions.Add(key))
                    _conditionalPreserveClassCursor = 0;
                changed.Add(key);
            }
        }
        if (changed.Count == 0)
            return false;
        foreach (var cls in Classes.ToList())
            if (cls.ShapeReady && changed.Contains((cls.Module.Index, cls.Handle)))
                ApplyPreservation(cls);
        ReachPreservedStrippedGvmCases();
        return true;
    }

    private void SeedPreservedMembers()
    {
        _preservationSeedingActive = true;
        if (_dormantEmbeddedOwners.Count != 0)
            foreach (var cls in _contractTypes.Concat(ReferencedTypes))
                NoteEmbeddedClassUse(cls);
        foreach (var cls in Classes.ToList())
        {
            if (_dormantEmbeddedOwners.Contains(cls.Module.Index) && IsReflectionRoot(cls))
                NoteEmbeddedClassUse(cls);
            if (cls.ShapeReady)
                ApplyPreservation(cls);
        }
    }

    private void ApplyPreservation(ClassInfo cls)
    {
        // Policies key on the TypeDef handle, so an open shell (an unsubstituted
        // !!n spec from an empty-context overload decode) matches its definition's
        // policy — preserving it drags an open definition into the emit set. Each
        // closed instantiation gets the policy applied as it completes.
        if (!_preservationSeedingActive || ContainsGenericVar(cls))
            return;
        if (!_preservePolicies.TryGetValue((cls.Module.Index, cls.Handle), out var policy)
            || _preserveMintedInstances.Contains(cls))
            return;
        // A signature decoded for a MethodImpl or an override can name a preserved
        // subclass. Finish shaping it now, but let its base publish the dispatch
        // tables before the policy can pull members or allocate a receiver.
        if (_memberTableDepth != 0)
        {
            var pending = _deferredPreservation ??= new();
            if (!pending.Contains(cls))
                pending.Add(cls);
            return;
        }
        if (!cls.MembersReady && NeedsPreservedMembers(cls, policy))
        {
            CompleteMembers(cls);
            return;
        }
        if (cls.Context.TypeArgs.Length == 0)
        {
            ApplyPolicy(cls, policy);
            return;
        }
        _instancePreserveDepth++;
        try
        {
            ApplyPolicy(cls, policy);
        }
        finally
        {
            _instancePreserveDepth--;
        }
    }

    private void ApplyPolicy(ClassInfo cls, PreservePolicy policy)
    {
        bool conditional = _activatedConditionalPolicies.Contains(cls);
        PreserveKind kind = policy.Kind | (conditional ? policy.ConditionalKind : PreserveKind.None);
        // Generated delegate types need their runtime invocation surface together;
        // the abstract CoreLib bases still honor member-specific preservation.
        bool delegateAll = cls.IsDelegate && !CoreIntrinsicTypeMaps.IsDelegateBaseType(cls.FullName)
            && kind != PreserveKind.None;
        if (kind != PreserveKind.None || policy.Fields.Count > 0 || policy.Methods.Count > 0
            || policy.Properties.Count > 0 || policy.Events.Count > 0
            || conditional && (policy.ConditionalFields.Count > 0 || policy.ConditionalMethods.Count > 0
                || policy.ConditionalProperties.Count > 0 || policy.ConditionalEvents.Count > 0))
        {
            NoteMediumType(TypeDesc.MakeClass(cls));
            NoteForceEmit(cls);
            _explicitReflectionKeep.Add(cls);
            TrimNoteNamedClass(cls);
            NoteReflectionBoxed(cls);
        }
        if ((kind & PreserveKind.Fields) != 0)
            foreach (var field in cls.Fields) PreserveField(field);
        else
            foreach (var field in cls.Fields)
                if (policy.Fields.Contains(field.Handle)
                    || conditional && policy.ConditionalFields.Contains(field.Handle)) PreserveField(field);
        bool ctorPreserved = false;
        bool keepMethods = delegateAll || (kind & (PreserveKind.Methods | PreserveKind.DefaultConstructor)) != 0
            || policy.Methods.Count > 0 || conditional && policy.ConditionalMethods.Count > 0;
        // By index: preserving a method can instantiate methods on cls.
        for (int i = 0; keepMethods && i < cls.Methods.Count; i++)
        {
            var method = cls.Methods[i];
            if (PolicyKeeps(policy, kind, conditional, delegateAll, method))
            {
                PreserveMethod(method);
                ctorPreserved |= method.Name == ".ctor" && !method.IsStatic && method.Rva != 0;
            }
        }
        // A preserved instance ctor declares "reflection constructs this" — the
        // instance then dispatches through vtable and interface slots, so the
        // class must cross the used-slot × allocated-type product. Reaching the
        // ctor alone leaves every slot of the minted instance a trap stub (on
        // wasm that trap is an unnamed call_indirect signature mismatch).
        // Construction is allocation only: an interface body follows a used slot.
        if (ctorPreserved && !cls.IsValueType && !cls.IsAbstract && !cls.IsInterface
            && !cls.IsDelegate)
            ReachAllocatedType(cls);
        foreach (var ph in policy.Properties)
            PreservePropertyType(cls, ph);
        foreach (var eh in policy.Events)
            PreserveEventType(cls, eh);
        if (conditional)
        {
            foreach (var ph in policy.ConditionalProperties) PreservePropertyType(cls, ph);
            foreach (var eh in policy.ConditionalEvents) PreserveEventType(cls, eh);
        }
    }

    private static bool PolicyKeeps(PreservePolicy policy, PreserveKind kind, bool conditional, bool delegateAll,
        MethodInfo method) =>
        delegateAll || (kind & PreserveKind.Methods) != 0
        || policy.Methods.Contains(method.Handle)
        || conditional && policy.ConditionalMethods.Contains(method.Handle)
        || (kind & PreserveKind.DefaultConstructor) != 0
            && method.Name == ".ctor" && method.Signature.ParameterTypes.Length == 0;

    /// <summary>Whether a descriptor or <c>PreserveAttribute</c> rule on the definition of
    /// runtime-template level <paramref name="level"/> keeps <paramref name="method"/>, which
    /// the level's clones then run (<see cref="ReachAskedTemplateMembers"/>).</summary>
    private bool PreservesTemplateMember(ClassInfo level, MethodInfo method)
    {
        if (!_preservePolicies.TryGetValue((level.Module.Index, level.Handle), out var policy)
            || _preserveMintedInstances.Contains(level))
            return false;
        bool conditional = _activatedConditionalPolicies.Contains(level);
        PreserveKind kind = policy.Kind | (conditional ? policy.ConditionalKind : PreserveKind.None);
        return PolicyKeeps(policy, kind, conditional, level.IsDelegate && kind != PreserveKind.None, method);
    }

    private void PreservePropertyType(ClassInfo cls, PropertyDefinitionHandle handle)
    {
        var sig = cls.Module.Reader.GetPropertyDefinition(handle).DecodeSignature(SigProvider, cls.Context);
        NotePreservedType(sig.ReturnType);
        foreach (var type in sig.ParameterTypes) NotePreservedType(type);
    }

    private void PreserveEventType(ClassInfo cls, EventDefinitionHandle handle)
    {
        var ed = cls.Module.Reader.GetEventDefinition(handle);
        TypeDesc type = ed.Type.Kind switch
        {
            HandleKind.TypeDefinition => GetTypeDescForDefinition(cls.Module, (TypeDefinitionHandle)ed.Type),
            HandleKind.TypeReference => ResolveTypeRef(cls.Module, (TypeReferenceHandle)ed.Type) ?? TypeDesc.MakeExternal("?"),
            HandleKind.TypeSpecification => cls.Module.Reader.GetTypeSpecification((TypeSpecificationHandle)ed.Type)
                .DecodeSignature(SigProvider, cls.Context),
            _ => TypeDesc.MakeExternal("?"),
        };
        NotePreservedType(type);
    }

    private bool NeedsPreservedMembers(ClassInfo cls, PreservePolicy policy)
    {
        bool conditional = PreservedTypeWasOtherwiseUsed(cls);
        PreserveKind kind = policy.Kind | (conditional ? policy.ConditionalKind : PreserveKind.None);
        return (kind & (PreserveKind.Methods | PreserveKind.DefaultConstructor)) != 0
            || policy.Methods.Count > 0 || conditional && policy.ConditionalMethods.Count > 0
            || cls.IsDelegate && kind != PreserveKind.None;
    }

    // A folded call uses the declaring type for link.xml without requiring a
    // native type handle or a callable body.
    private HashSet<ClassInfo>? _foldedMethodOwners;

    private void NoteFoldedMethodUse(MethodInfo method)
    {
        if ((_foldedMethodOwners ??= new()).Add(method.DeclaringClass))
            NoteConditionalPreservationUse(method.DeclaringClass);
        NoteMethodContracts(method);
    }

    private bool PreservedTypeWasOtherwiseUsed(ClassInfo cls) =>
        ReferencedTypes.Contains(cls) || ForceEmittedClasses.Contains(cls)
        || IsAllocated(cls) || _foldedMethodOwners?.Contains(cls) == true
        || Reachable.Any(m => m.DeclaringClass == cls)
        || IsReflectionRoot(cls);

    private bool ActivateConditionalPreservationPolicies()
    {
        if (!_preservationSeedingActive || _conditionalPreserveDefinitions.Count == 0)
            return false;
        _conditionalPreservePasses++;
        // Snapshot the same class boundary as a full pass. Facts for an earlier
        // class wait for the next drain; later classes still activate in this one.
        int end = Classes.Count;
        while (_conditionalPreserveClassCursor < end)
        {
            var cls = Classes[_conditionalPreserveClassCursor++];
            _conditionalPreserveVisits++;
            if (!_conditionalPreserveDefinitions.Contains((cls.Module.Index, cls.Handle))
                || _conditionalPreserveOrdinals.ContainsKey(cls))
                continue;
            int ordinal = _conditionalPreserveClasses.Count;
            _conditionalPreserveClasses.Add(cls);
            _conditionalPreserveOrdinals.Add(cls, ordinal);
            _conditionalPreservePending.Add(ordinal);
        }
        bool activated = false;
        while (_conditionalPreservePending.Count > 0)
        {
            int ordinal = _conditionalPreservePending.Min;
            _conditionalPreservePending.Remove(ordinal);
            _conditionalPreservePosition = ordinal;
            var cls = _conditionalPreserveClasses[ordinal];
            if (!_activatedConditionalPolicies.Contains(cls) && CheckConditionalPreservationUse(cls))
            {
                _activatedConditionalPolicies.Add(cls);
                _conditionalPreserveActivations++;
                if (cls.ShapeReady) ApplyPreservation(cls);
                activated = true;
            }
        }
        _conditionalPreservePosition = -1;
        foreach (int ordinal in _conditionalPreserveDeferred)
            _conditionalPreservePending.Add(ordinal);
        _conditionalPreserveDeferred.Clear();
        if (activated)
            ReachPreservedStrippedGvmCases();
        return activated;
    }

    private bool CheckConditionalPreservationUse(ClassInfo cls)
    {
        _conditionalPreserveChecks++;
        return PreservedTypeWasOtherwiseUsed(cls);
    }

    private void NoteConditionalPreservationUse(ClassInfo cls)
    {
        NoteEmbeddedClassUse(cls);
        if (_conditionalPreserveOrdinals.TryGetValue(cls, out int ordinal)
            && !_activatedConditionalPolicies.Contains(cls))
        {
            if (ordinal <= _conditionalPreservePosition)
                _conditionalPreserveDeferred.Add(ordinal);
            else
                _conditionalPreservePending.Add(ordinal);
        }
    }

    private bool AddReachable(MethodInfo method)
    {
        if (!Reachable.Add(method))
            return false;
        // Validate explicit options and register NoAlloc roots even for synthesized wrappers
        // and --measure, before a backend can skip their IL or start parallel workers.
        _ = method.IsHotPath;
        if (_mediumOwner is not null)
            _mediumMethodOwners.TryAdd(method, _mediumOwner);
        NoteConditionalPreservationUse(method.DeclaringClass);
        NoteMethodContracts(method);
        NoteSharedMethodReach(method);
        return true;
    }

    private void ApplyPreservationToInstantiatedMethod(MethodInfo method)
    {
        if (!_preservationSeedingActive || MintingFromPreserve
            || !PreservesMethod(method.DeclaringClass, method.Handle))
            return;
        _instancePreserveDepth++;
        try
        {
            PreserveMethod(method);
        }
        finally
        {
            _instancePreserveDepth--;
        }
        // Same allocation rule as ApplyPreservation: a preserved instance
        // ctor of a concrete reference instantiation is a late-bound
        // construction site.
        var cls = method.DeclaringClass;
        if (method.Name == ".ctor" && !method.IsStatic && method.Rva != 0
            && !cls.IsValueType && !cls.IsAbstract && !cls.IsInterface && !cls.IsDelegate)
            ReachAllocatedType(cls);
    }

    /// <summary>Whether a descriptor or <c>PreserveAttribute</c> rule keeps method
    /// definition <paramref name="handle"/> on <paramref name="cls"/> or on each of its
    /// instantiations.</summary>
    private bool PreservesMethod(ClassInfo cls, MethodDefinitionHandle handle)
    {
        if (!_preservePolicies.TryGetValue((cls.Module.Index, cls.Handle), out var policy)
            || _preserveMintedInstances.Contains(cls))
            return false;
        bool conditional = _activatedConditionalPolicies.Contains(cls);
        PreserveKind kind = policy.Kind | (conditional ? policy.ConditionalKind : PreserveKind.None);
        return (kind & PreserveKind.Methods) != 0 || policy.Methods.Contains(handle)
            || conditional && policy.ConditionalMethods.Contains(handle);
    }

    private void PreserveField(FieldInfo field)
    {
        NoteDynamicDependencySource(field.DeclaringClass, field.Handle);
        NoteForceEmit(field.DeclaringClass);
        NotePreservedType(field.Type);
        NoteReflectionBoxed(field.Type);
        ReachCctor(field.DeclaringClass);
    }

    private void PreserveMethod(MethodInfo method)
    {
        // A runtime-template level's bodies are its clones'; ReachAskedTemplateMembers
        // admits a preserved one only as reflection enters a clone, so one no clone can
        // run drops its row rather than failing the template.
        if (method.DeclaringClass.Context.TypeArgs.Any(ContainsCanonAny))
            return;
        NoteForceEmit(method.DeclaringClass);
        var sig = method.Signature;
        NotePreservedType(sig.ReturnType);
        foreach (var type in sig.ParameterTypes) NotePreservedType(type);
        if (PreservesDeclarationOnly(method))
        {
            // The listed row survives a library owner's unreached-row trim and selects no
            // invoker, so a reflective call throws.
            ListReflectionRow(method);
            NoteMediumMethod(method);
            return;
        }
        ReachReflectedNetworkFrameworkImport(method);
        // An explicit root binds an intrinsic-mapped owner's member as a listed row's
        // invoke does: the row runs the body its direct call lowers to.
        if (!LowersThroughIntrinsicOwner(method) || !NoteReflectedBody(method, row: true))
            Reach(method);
        // Reflection enters a reflected slot through the slot, which reaches the runtime
        // override standing for it.
        if ((CoreIntrinsics.HasReflectedSlot(method)
            || _hotUpdateBase && method.IsVirtual && !method.IsStatic && !IsGvmCall(method))
            && !IsBoundedMethod(method.DeclaringClass.FullName, method.Name))
            ReachUsedVirtual(method);
        // Reflection enters a preserved member with no IL caller to trigger its type's
        // initializer, as a run-time root does.
        ReachRootInitializer(method);
        NoteReflectionInvokeBoxes(method);
    }

    // A member-wide rule keeps a [ConstEval] method's declaration only, since its body never
    // runs. A rule naming the method asks for that body, which Reach rejects.
    private bool PreservesDeclarationOnly(MethodInfo method)
    {
        var cls = method.DeclaringClass;
        if (method.ConstantMode != ConstantMode.ConstEval
            || !_preservePolicies.TryGetValue((cls.Module.Index, cls.Handle), out var policy))
            return false;
        return policy.DeclarationOnlyMethods.Contains(method.Handle)
            || !policy.Methods.Contains(method.Handle)
                && !(_activatedConditionalPolicies.Contains(cls) && policy.ConditionalMethods.Contains(method.Handle));
    }

    private void NotePreservedType(TypeDesc type)
    {
        switch (type.Kind)
        {
            case TypeKind.Class:
                NoteForceEmit(type.Class);
                if (type.Class is not null)
                {
                    _explicitReflectionKeep.Add(type.Class);
                    TrimNoteNamedClass(type.Class);
                }
                break;
            case TypeKind.SZArray:
            case TypeKind.MDArray:
            case TypeKind.ByRef:
                if (type.Element is not null) NotePreservedType(type.Element);
                break;
            case TypeKind.ExternalGeneric:
                if (type.GenericArgs is not null)
                    foreach (var arg in type.GenericArgs) NotePreservedType(arg);
                break;
        }
        if (type.Kind == TypeKind.Class && type.Class is { } cls)
            foreach (var arg in cls.Context.TypeArgs) NotePreservedType(arg);
    }
}
