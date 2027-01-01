using Mono.Cecil;
using System.Reflection.Metadata.Ecma335;

namespace Dn2Cpp;

internal sealed partial class AssemblyDiet
{
    private ParamNode Parameter(GenericParameter parameter)
    {
        EnsureOriginalModels();
        if (!_parameters.TryGetValue(parameter, out var node))
            _parameters.Add(parameter, node = new ParamNode { Parameter = parameter });
        return node;
    }

    private void BindParameters(Mono.Collections.Generic.Collection<GenericParameter> parameters,
        Mono.Collections.Generic.Collection<TypeReference> arguments)
    {
        for (int i = 0; i < parameters.Count && i < arguments.Count; i++) Bind(parameters[i], arguments[i]);
    }

    private bool RecordBinding(ParamNode node, TypeReference argument, string key, bool ordinary)
    {
        if (node.FormationBoundKeys.Add(key))
        {
            Spend();
            node.FormationBound.Add(argument);
            ModelBindingChanged(node.Parameter, argument);
            AttributeModelBindingChanged(node.Parameter);
            if (_promotedModelReferences.Contains(node.Parameter))
            {
                QueueOrdinaryBinding(node.Parameter, argument);
                QueueModelPromotion(argument);
            }
        }
        if (!ordinary || !node.BoundKeys.Add(key)) return false;
        Spend();
        node.Bound.Add(argument);
        // Ordinary authority can arrive after the same formation pair. Replay
        // installed consumers even when the complete formation union is unchanged.
        int modelDepth = _observingOriginalModel, passiveDepth = _passiveAttributeMetadataDepth;
        _observingOriginalModel = 0;
        _passiveAttributeMetadataDepth = 0;
        try
        {
            if (_attributeAllocationParameters.Contains(node.Parameter)) NoteAttributeAllocation(argument);
            ObserveArrayInitializerReference(argument);
            CopiedLayoutBindingChanged(node.Parameter);
            ReplayAttributeIdentityBinding(node.Parameter, argument);
            AttributeBindingsChanged();
            QueueDemand(argument, node.Demands | GenericAccessedMemberDemand(node.Parameter));
            foreach (var projection in node.Projections.ToArray()) QueueProjectionSource(projection, argument);
            foreach (var alias in node.Aliases.ToArray()) QueueOrdinaryBinding(alias, argument);
        }
        finally
        {
            _observingOriginalModel = modelDepth;
            _passiveAttributeMetadataDepth = passiveDepth;
        }
        return true;
    }

    private void Bind(GenericParameter parameter, TypeReference argument)
    {
        bool ordinary = _observingOriginalModel == 0 && _passiveAttributeMetadataDepth == 0;
        if (!ordinary && _observingOriginalModel == 0) NotePassiveBinding(parameter, argument);
        Bind(parameter, argument, ordinary);
        DrainModelAuthority();
    }

    private void Bind(GenericParameter parameter, TypeReference argument, bool ordinary)
    {
        CheckMutable();
        var node = Parameter(parameter);
        string key = ArgumentKey(argument);
        if (!RecordBinding(node, argument, key, ordinary)) return;
        if (node.Parameter.Owner is MethodDefinition method)
            foreach (var candidate in SlotFamily(method))
                RecordBinding(Parameter(candidate.GenericParameters[parameter.Position]), argument, key, ordinary: true);
    }

    private readonly Dictionary<TypeReference, string> _argumentKeys = new();
    private readonly Dictionary<object, int> _argumentOwners = new();

    private static string KeyPart(string value) => value.Length + ":" + value;

    private string ArgumentModuleIdentity(ModuleDefinition? module)
    {
        if (module is null || !_byModule.TryGetValue(module, out var assembly))
            throw new InvalidOperationException("ILDiet argument scope is outside the original load set");
        return assembly.Index.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private string ArgumentScopeKey(TypeReference reference) => reference.Scope switch
    {
        ModuleDefinition module => "m" + ArgumentModuleIdentity(module),
        AssemblyNameReference assembly => "a" + KeyPart(assembly.FullName),
        ModuleReference module => "r" + KeyPart(ArgumentModuleIdentity(reference.Module)) + KeyPart(module.Name),
        null => "z" + ArgumentModuleIdentity(reference.Module),
        _ => throw new InvalidOperationException("unsupported ILDiet argument scope: " + reference.Scope.MetadataScopeType),
    };

    private string ArgumentKey(TypeReference reference)
    {
        if (_argumentKeys.TryGetValue(reference, out var known)) return known;
        CheckMutable();
        Spend();
        string key;
        if (reference is GenericParameter parameter)
        {
            object owner = (object?)parameter.Owner ?? parameter;
            if (!_argumentOwners.TryGetValue(owner, out int identity))
            {
                Spend();
                _argumentOwners.Add(owner, identity = _argumentOwners.Count);
            }
            // Original owner identity survives inside every reference shape. Names
            // alone merge distinct method formals such as A<T> and B<T>.
            key = "p" + identity + ":" + parameter.Type + ":" + parameter.Position;
        }
        else if (reference is ProjectedTypeReference)
            key = "projection" + KeyPart(reference.Name);
        else if (reference is GenericInstanceType generic)
        {
            key = "g" + KeyPart(ArgumentKey(generic.ElementType));
            foreach (var argument in generic.GenericArguments)
            {
                Spend();
                key += KeyPart(ArgumentKey(argument));
            }
        }
        else if (reference is ArrayType array)
        {
            key = "a" + array.IsVector + ":" + array.Rank + ":" + KeyPart(ArgumentKey(array.ElementType));
            foreach (var dimension in array.Dimensions)
            {
                Spend();
                key += KeyPart(dimension.LowerBound?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "")
                    + KeyPart(dimension.UpperBound?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "");
            }
        }
        else if (reference is FunctionPointerType pointer)
        {
            key = "f" + pointer.CallingConvention + ":" + pointer.HasThis + ":" + pointer.ExplicitThis
                + KeyPart(ArgumentKey(pointer.ReturnType));
            foreach (var parameterType in pointer.Parameters)
            {
                Spend();
                key += KeyPart(ArgumentKey(parameterType.ParameterType));
            }
        }
        else if (reference is TypeSpecification specification)
        {
            key = "s" + (int)specification.MetadataType + ":" + KeyPart(ArgumentKey(specification.ElementType));
            if (reference is IModifierType modifier) key += KeyPart(ArgumentKey(modifier.ModifierType));
        }
        else
            key = "n" + KeyPart(ArgumentScopeKey(reference)) + KeyPart(reference.Namespace) + KeyPart(reference.Name)
                + (reference.DeclaringType is null ? "" : KeyPart(ArgumentKey(reference.DeclaringType)));
        _argumentKeys.Add(reference, key);
        return key;
    }

    private void AddDemand(GenericParameter parameter, Demand demands)
    {
        if (demands == Demand.None) return;
        CheckMutable();
        var node = Parameter(parameter);
        if ((node.Demands & demands) == demands) return;
        node.Demands |= demands;
        _work.Enqueue(new Work(node));
    }

    private void QueueDemand(TypeReference argument, Demand demands)
    {
        if (demands == Demand.None) return;
        if (argument is GenericParameter parameter) AddDemand(parameter, demands);
        else if (argument is ProjectedTypeReference projected) RequireProjection(projected.Node, demands);
        else _work.Enqueue(new Work(argument, demands));
    }

    private void ApplyParameter(ParamNode node)
    {
        RequireCompletedModelActivation("ApplyParameter");
        var delta = UnappliedDemands(node.Demands, node.Applied);
        if (delta == Demand.None) return;
        Spend();
        _demandRules++;
        node.Applied |= delta;
        foreach (var argument in node.Bound) QueueDemand(argument, delta);
        // Bindings and demands meet across a cached slot family, including inherited
        // non-virtual implementations. Opaque copied signatures add no body demand.
        if (node.Parameter.Owner is MethodDefinition method
            && TracksMethodBody(method))
            foreach (var candidate in SlotFamily(method))
            {
                var target = candidate.GenericParameters[node.Parameter.Position];
                AddDemand(target, delta);
                foreach (var argument in node.Bound.ToArray()) Bind(target, argument);
            }
    }

    private readonly Dictionary<string, List<MethodDefinition>> _genericSlots = new(StringComparer.Ordinal);
    private readonly Dictionary<MethodDefinition, MethodDefinition[]> _slotFamilies = new();
    private readonly Dictionary<MethodDefinition, List<MethodDefinition>> _explicitSlotEdges = new();
    private readonly Dictionary<TypeDefinition, HashSet<TypeDefinition>> _typeRelations = new();
    private sealed class TypeDescendants
    {
        internal readonly List<TypeDefinition> Ordered = new();
        internal readonly HashSet<TypeDefinition> Members = new();
    }
    private readonly Dictionary<TypeDefinition, TypeDescendants> _typeDescendants = new();
    private TypeDefinition[]? _orderedTypes;
    private bool _slotIndexBuilt, _typeDescendantsBuilt;

    private static string SlotKey(MethodDefinition method)
    {
        string name = method.Name;
        int dot = name.LastIndexOf('.');
        if (dot >= 0) name = name[(dot + 1)..];
        return name + "`" + method.GenericParameters.Count + "/" + method.Parameters.Count;
    }

    private static bool IsSlot(MethodDefinition method) => method.IsVirtual || method.HasOverrides || method.DeclaringType.IsInterface;

    private MethodDefinition[] SlotFamily(MethodDefinition method)
    {
        if (!method.HasGenericParameters || !IsStripped(method.DeclaringType) && !IsSlot(method))
            return Array.Empty<MethodDefinition>();
        if (_slotFamilies.TryGetValue(method, out var known)) return known;
        if (!_slotIndexBuilt)
        {
            _orderedTypes = _assemblies.SelectMany(a => AllTypes(a.Assembly.MainModule.Types)
                .OrderBy(t => t.MetadataToken.ToInt32())).ToArray();
            foreach (var type in _orderedTypes)
                foreach (var candidate in type.Methods)
                    if (candidate.HasGenericParameters)
                    {
                        Spend();
                        string key = SlotKey(candidate);
                        if (!_genericSlots.TryGetValue(key, out var list)) _genericSlots.Add(key, list = new());
                        list.Add(candidate);
                        foreach (var overridden in candidate.Overrides)
                            if (ResolveMember(overridden) is MethodDefinition declaration
                                && declaration.GenericParameters.Count == candidate.GenericParameters.Count)
                            {
                                AddExplicitSlotEdge(candidate, declaration);
                                AddExplicitSlotEdge(declaration, candidate);
                            }
                    }
            _slotIndexBuilt = true;
        }
        var result = new List<MethodDefinition>();
        var seeds = new List<MethodDefinition> { method };
        var seen = new HashSet<MethodDefinition> { method };
        for (int i = 0; i < seeds.Count; i++)
            if (_explicitSlotEdges.TryGetValue(seeds[i], out var declarations))
                foreach (var declaration in declarations)
                {
                    Spend();
                    if (seen.Add(declaration)) { seeds.Add(declaration); result.Add(declaration); }
                }
        foreach (var seed in seeds)
        if (_genericSlots.TryGetValue(SlotKey(seed), out var candidates) && candidates.Any(IsSlot))
            foreach (var candidate in candidates)
            {
                Spend();
                if (candidate == method || !IsSlot(seed) && !IsSlot(candidate)) continue;
                if (RelatedTypes(candidate.DeclaringType, seed.DeclaringType)
                    || RelatedTypes(seed.DeclaringType, candidate.DeclaringType))
                {
                    if (seen.Add(candidate)) result.Add(candidate);
                    continue;
                }
                if (!(seed.IsPublic || seed.HasOverrides || seed.DeclaringType.IsInterface)
                    || !(candidate.IsPublic || candidate.HasOverrides || candidate.DeclaringType.IsInterface)) continue;
                if (ShareDescendant(seed.DeclaringType, candidate.DeclaringType)
                    && seen.Add(candidate)) result.Add(candidate);
            }
        var family = result.ToArray();
        _slotFamilies.Add(method, family);
        return family;
    }

    private void AddExplicitSlotEdge(MethodDefinition body, MethodDefinition declaration)
    {
        if (!_explicitSlotEdges.TryGetValue(body, out var edges)) _explicitSlotEdges.Add(body, edges = new());
        if (!edges.Contains(declaration)) { Spend(); edges.Add(declaration); }
    }

    private bool RelatedTypes(TypeDefinition type, TypeDefinition target) => TypeRelations(type).Contains(target);

    private HashSet<TypeDefinition> TypeRelations(TypeDefinition type)
    {
        if (!_typeRelations.TryGetValue(type, out var related))
        {
            related = new HashSet<TypeDefinition>();
            var pending = new Queue<TypeDefinition>();
            pending.Enqueue(type);
            while (pending.Count != 0)
            {
                var current = pending.Dequeue();
                if (!related.Add(current)) continue;
                Spend();
                if (current.BaseType is not null && Resolve(current.BaseType) is { } parent) pending.Enqueue(parent);
                foreach (var implementation in current.Interfaces)
                    if (Resolve(implementation.InterfaceType) is { } contract) pending.Enqueue(contract);
            }
            _typeRelations.Add(type, related);
        }
        return related;
    }

    private bool ShareDescendant(TypeDefinition first, TypeDefinition second)
    {
        if (!_typeDescendantsBuilt)
        {
            // Inverse lists follow original metadata order. Resolving ancestor
            // edges does not instantiate types or add graph demands.
            foreach (var type in _orderedTypes!)
                foreach (var ancestor in TypeRelations(type))
                {
                    Spend();
                    if (!_typeDescendants.TryGetValue(ancestor, out var descendants))
                        _typeDescendants.Add(ancestor, descendants = new TypeDescendants());
                    descendants.Ordered.Add(type);
                    descendants.Members.Add(type);
                }
            _typeDescendantsBuilt = true;
        }
        if (!_typeDescendants.TryGetValue(first, out var a)
            || !_typeDescendants.TryGetValue(second, out var b)) return false;
        var probes = a.Ordered.Count <= b.Ordered.Count ? a : b;
        var targets = probes == a ? b : a;
        foreach (var type in probes.Ordered)
        {
            Spend();
            if (targets.Members.Contains(type)) return true;
        }
        return false;
    }

    private readonly HashSet<(TypeReference Argument, Demand Demands)> _appliedDemands = new();

    private void ApplyDemand(TypeReference reference, Demand demands)
    {
        if (reference is GenericParameter parameter) { AddDemand(parameter, demands); return; }
        if (!_appliedDemands.Add((reference, demands))) return;
        Spend();
        if ((demands & Demand.TypeWide) != 0)
        {
            NoteMediumType(reference);
            demands &= ~Demand.TypeWide;
            if (demands == Demand.None) return;
        }
        if ((demands & (Demand.InitializerRow | Demand.InitializerBody)) != 0)
        {
            if (reference is not TypeSpecification or GenericInstanceType && Resolve(reference) is { } owner)
                foreach (var method in owner.Methods)
                    if (IsRuntimeStaticCtor(method))
                    {
                        NoteCopiedListedOwner(owner);
                        if ((demands & Demand.InitializerBody) != 0) MarkMethod(method);
                        else KeepMethodSignature(method, keepInitializerRow: true);
                    }
            // The initializer belongs only to the projected type, never its type arguments.
            demands &= ~(Demand.InitializerRow | Demand.InitializerBody);
            if (demands == Demand.None) return;
        }
        if ((demands & Demand.TypeContract) != 0)
        {
            NoteTypeContractUse(reference);
            demands &= ~Demand.TypeContract;
            if (demands == Demand.None) return;
        }
        if ((demands & Demand.NamedTypeContract) != 0)
        {
            NoteNamedTypeContracts(reference);
            demands &= ~Demand.NamedTypeContract;
            if (demands == Demand.None) return;
        }
        if ((demands & Demand.PassiveMetadata) != 0)
        {
            _passiveAttributeMetadataDepth++;
            try { MarkSignatureType(reference); }
            finally { _passiveAttributeMetadataDepth--; }
            demands &= ~Demand.PassiveMetadata;
            if (demands == Demand.None) return;
        }
        if ((demands & Demand.PreservedUse) != 0)
        {
            NotePreservedReference(reference);
            demands &= ~Demand.PreservedUse;
            if (demands == Demand.None) return;
        }
        if ((demands & Demand.ArrayLayout) != 0)
        {
            if (Resolve(reference) is { } layout) ObserveArrayInitializerLayout(layout);
            demands &= ~Demand.ArrayLayout;
            if (demands == Demand.None) return;
        }
        if ((demands & Demand.FrameworkAttributeNamed) != 0)
        {
            NameFrameworkAttribute(reference);
            demands &= ~Demand.FrameworkAttributeNamed;
            if (demands == Demand.None) return;
        }
        if ((demands & Demand.Boxed) != 0)
        {
            KeepReflectionBox(reference);
            demands &= ~Demand.Boxed;
            if (demands == Demand.None) return;
        }
        if ((demands & Demand.AccessedMembers) != 0)
        {
            MarkDynamicallyAccessedMembers(reference, demands);
            // The contract is for the type itself, not its generic or element types.
            demands &= ~Demand.AccessedMembers;
            if (demands == Demand.None) return;
        }
        if ((demands & Demand.Metadata) != 0) MarkSignatureType(reference);
        if ((demands & Demand.Runtime) != 0) MarkType(reference);
        if (reference is GenericInstanceType generic)
            foreach (var argument in generic.GenericArguments) QueueDemand(argument, demands);
        if (reference is TypeSpecification specification && reference is not GenericInstanceType)
        {
            QueueDemand(specification.ElementType, demands);
            // The methods of an array type are those of System.Array.
            if (reference is ArrayType && (demands & Demand.MethodBodies) != 0
                && _resolver.FindDefinition("System.Array") is { } array)
                QueueDemand(array, Demand.MethodBodies);
            MarkSignatureType(reference);
            return;
        }
        if (Resolve(reference) is not { } type) return;
        if ((demands & Demand.Members) != 0 && UsesReachedCopyTraversal(type))
            foreach (var owner in Ancestors(type))
                if (owner.HasMethods || owner.HasFields || owner.HasProperties || owner.HasEvents)
                    NoteCopiedListedOwner(owner);
        // Copied metadata stays opaque; executable demands still enter the same
        // body and runtime policy as a directly selected original member.
        if (IsStripped(type) || _traversedCopies.Contains(type.Module))
        {
            if ((demands & Demand.OpaqueData) != 0) KeepReflectionData(type);
            if ((demands & Demand.Members) != 0) KeepMemberAncestors(type);
        }
        if ((demands & (Demand.DefaultCtor | Demand.DefaultCtorAnyVisibility | Demand.Ctors)) != 0)
        {
            MarkType(type);
            foreach (var constructor in type.Methods)
                if (IsRuntimeInstanceCtor(constructor))
                {
                    // In-place value initialization must distinguish a private default
                    // constructor from an implicit no-op, without retaining its body.
                    if (type.IsValueType && constructor.Parameters.Count == 0 && (demands & Demand.DefaultCtor) != 0)
                        KeepMethodSignature(constructor);
                    if ((demands & Demand.Ctors) != 0 || constructor.Parameters.Count == 0
                        && (constructor.IsPublic || (demands & Demand.DefaultCtorAnyVisibility) != 0))
                        MarkReflectionCandidate(constructor);
                }
        }
        if ((demands & Demand.FieldRead) != 0)
            foreach (var owner in Ancestors(type))
                foreach (var field in owner.Fields)
                {
                    MarkField(field);
                    QueueDemand(field.FieldType, Demand.Boxed);
                }
        if ((demands & Demand.MethodBodies) != 0)
        {
            MarkType(type);
            foreach (var owner in Ancestors(type))
                foreach (var method in owner.Methods)
                    if (!IsRuntimeCtor(method))
                    {
                        MarkMethod(method);
                        NoteReflectionInvokeBoxes(method);
                    }
        }
        if ((demands & Demand.AccessorBodies) != 0)
            foreach (var owner in Ancestors(type))
            {
                foreach (var property in owner.Properties) MarkProperty(property, true, true);
                foreach (var item in owner.Events) MarkEvent(item);
            }
    }

    private void KeepReflectionData(TypeDefinition type)
    {
        if (!IsStripped(type) || !_reflectionDataTypes.Add(type)) return;
        Spend();
        _opaqueRules++;
        MarkType(type);
        if (type.BaseType is not null) QueueDemand(type.BaseType, Demand.OpaqueData);
        foreach (var method in type.Methods)
            if (IsRuntimeInstanceCtor(method))
            {
                MarkMethod(method);
                foreach (var parameter in method.Parameters) QueueDemand(parameter.ParameterType, Demand.OpaqueData);
            }
        foreach (var field in type.Fields)
            if (!field.IsStatic) QueueDemand(field.FieldType, Demand.OpaqueData);
        foreach (var property in type.Properties)
            if (property.GetMethod is { IsStatic: false } || property.SetMethod is { IsStatic: false })
            {
                MarkProperty(property, true, true);
                QueueDemand(property.PropertyType, Demand.OpaqueData);
            }
    }

    private void ArmArrayInitialize()
    {
        if (_initializesArrays) return;
        EnsureOriginalModels();
        _initializesArrays = true;
        foreach (var assembly in _assemblies)
            foreach (var type in AllTypes(assembly.Assembly.MainModule.Types))
            {
                Spend();
                if (!type.HasGenericParameters || _runtimeTypes.Contains(type) || _arrayInitializerLayouts.Contains(type))
                    KeepArrayInitializer(type);
            }
    }

    // Array.Initialize runs the constructor of an element type whatever its assembly is named.
    private bool ArrayInitializerEligible(TypeDefinition type) => type.IsValueType && !type.IsEnum
        && !CopiedIntrinsicType(type);

    private void KeepArrayInitializer(TypeDefinition type)
    {
        if (!ArrayInitializerEligible(type)) return;
        foreach (var method in type.Methods)
            if (IsRuntimeInstanceCtor(method) && method.Parameters.Count == 0
                && method.CallingConvention != MethodCallingConvention.VarArg)
            {
                KeepOriginalModelSources(type);
                RequestModelOwnerPromotion(type);
                MarkMethod(method);
            }
    }

    private IEnumerable<TypeDefinition> Ancestors(TypeDefinition type)
    {
        var seen = new HashSet<TypeDefinition>();
        for (var current = type; current is not null && seen.Add(current);
            current = current.BaseType is null ? null : Resolve(current.BaseType)) yield return current;
    }

    private void KeepMemberAncestors(TypeDefinition type)
    {
        foreach (var owner in Ancestors(type)) Require(owner, TypeState.Members);
    }

    private void UnknownMembers()
    {
        if (_unknownMembers) return;
        _unknownMembers = true;
        foreach (var assembly in _assemblies)
            foreach (var type in AllTypes(assembly.Assembly.MainModule.Types))
                if (Node(type) is { State: not TypeState.None } node)
                {
                    Spend();
                    if (!node.UnknownMembersApplied)
                    {
                        node.UnknownMembersApplied = true;
                        _unknownMemberTypes++;
                        Require(type, TypeState.Members);
                    }
                }
    }

    private void UnknownTypes()
    {
        if (_unknownTypes) return;
        _unknownTypes = true;
        foreach (var assembly in _assemblies)
            if (!assembly.Copy)
                foreach (var type in AllTypes(assembly.Assembly.MainModule.Types).OrderBy(t => t.MetadataToken.ToInt32()))
                {
                    Spend();
                    _unknownSelectionTypes++;
                    Require(type, TypeState.Members);
                }
    }
}

internal sealed partial class AssemblyDiet
{
    private readonly Dictionary<int, SummaryValue> _summaryValues = new();

    private sealed class WrittenSymbolicLayer
    {
        internal readonly Dictionary<long, (bool Definite, TypeReference[] Types)> Slots;
        internal readonly TypeReference[] Wildcard;

        internal WrittenSymbolicLayer(Dictionary<long, (bool Definite, TypeReference[] Types)> slots,
            TypeReference[] wildcard)
        {
            Slots = slots;
            Wildcard = wildcard;
        }
    }

    private sealed class WrittenSymbolicGenericArray
    {
        internal readonly TypeReference Source;
        internal readonly WrittenSymbolicLayer[] Layers;

        internal WrittenSymbolicGenericArray(TypeReference source, WrittenSymbolicLayer[] layers)
        {
            Source = source;
            Layers = layers;
        }
    }

    private sealed class SummaryValue
    {
        internal readonly List<TypeReference> Types = new();
        internal readonly List<TypeReference> UnstructuredTypes = new();
        internal readonly List<TypeReference[][]> TypeArrays = new();
        internal readonly List<TypeReference> SymbolicGenericArrays = new();
        internal readonly List<WrittenSymbolicGenericArray> WrittenSymbolicGenericArrays = new();
        internal readonly List<IMemberDefinition> Members = new();
        internal readonly List<TypeReference> AttributeTypes = new();
        internal readonly List<ParameterDefinition> AttributeParameters = new();
        internal readonly List<MethodReturnType> AttributeReturns = new();
        internal readonly List<ModuleDefinition> Assemblies = new();
        internal readonly List<TypeReference> SymbolicAssemblyOwners = new();
        internal bool ParameterTypesResolved;
        internal readonly List<string> Strings = new();
        internal readonly List<long> Integers = new();
        // A definition can stand for a formed generic type when its argument positions
        // have several alternatives. Its initializer is invocable only in a constructed view.
        internal HashSet<TypeDefinition>? ConstructedOwners;
        internal void NoteConstructedOwner(TypeDefinition owner) =>
            (ConstructedOwners ??= new()).Add(owner);
        internal void AddConstructedOwners(SummaryValue other)
        {
            if (other.ConstructedOwners is { } owners) (ConstructedOwners ??= new()).UnionWith(owners);
        }
        internal bool Unknown, HasObjectOwners, HasOpenTypeSignatures, HasOpenMethodSignatures;
        internal bool HasNullValues;
        internal bool HasUnknownOwner => Unknown || HasObjectOwners;
        internal void Add(SummaryValue other)
        {
            Types.AddRange(other.Types); TypeArrays.AddRange(other.TypeArrays);
            UnstructuredTypes.AddRange(other.UnstructuredTypes);
            SymbolicGenericArrays.AddRange(other.SymbolicGenericArrays);
            WrittenSymbolicGenericArrays.AddRange(other.WrittenSymbolicGenericArrays);
            Members.AddRange(other.Members);
            AddConstructedOwners(other);
            AttributeTypes.AddRange(other.AttributeTypes);
            AttributeParameters.AddRange(other.AttributeParameters);
            AttributeReturns.AddRange(other.AttributeReturns);
            Assemblies.AddRange(other.Assemblies); SymbolicAssemblyOwners.AddRange(other.SymbolicAssemblyOwners);
            ParameterTypesResolved |= other.ParameterTypesResolved; Strings.AddRange(other.Strings); Integers.AddRange(other.Integers);
            Unknown |= other.Unknown;
            HasObjectOwners |= other.HasObjectOwners;
            HasOpenTypeSignatures |= other.HasOpenTypeSignatures;
            HasOpenMethodSignatures |= other.HasOpenMethodSignatures;
            HasNullValues |= other.HasNullValues;
        }
    }

    private static void CopyWrittenNonTypeState(SummaryValue target, SummaryValue source)
    {
        target.Members.AddRange(source.Members);
        target.AddConstructedOwners(source);
        target.AttributeParameters.AddRange(source.AttributeParameters);
        target.AttributeReturns.AddRange(source.AttributeReturns);
        target.Assemblies.AddRange(source.Assemblies);
        target.SymbolicAssemblyOwners.AddRange(source.SymbolicAssemblyOwners);
        target.ParameterTypesResolved |= source.ParameterTypesResolved;
        target.Strings.AddRange(source.Strings);
        target.Integers.AddRange(source.Integers);
        target.HasObjectOwners |= source.HasObjectOwners;
        target.HasOpenTypeSignatures |= source.HasOpenTypeSignatures;
        target.HasOpenMethodSignatures |= source.HasOpenMethodSignatures;
    }

    private static RValue SiteOperand(RSite site, sbyte slot) => slot switch
    {
        ReflectionApi.Receiver => site.Receiver,
        ReflectionApi.MethodTypeArgument => site.TypeArgument,
        >= 0 when slot < site.Operands.Length => site.Operands[slot],
        _ => RValue.None,
    };

    private IMetadataTokenProvider? SummaryToken(MethodDefinition caller, int token)
    {
        // TypeSpec tokens containing !n/!!n need the body's declaring context.
        // Cecil's module-level lookup has no owner for those parameter symbols.
        if (Node(caller)?.Body is { } body && body.Tokens.TryGetValue(token, out var contextual)) return contextual;
        switch (caller.Module.LookupToken(token))
        {
            case TypeReference type: return InClassContext(type, caller.DeclaringType);
            case GenericInstanceMethod method:
                for (int i = 0; i < method.GenericArguments.Count; i++)
                    method.GenericArguments[i] = InClassContext(method.GenericArguments[i], caller.DeclaringType);
                return method;
            case var other: return other;
        }
    }

    // A value read from a compiler class's field keeps the tokens of the body that stored it.
    // Their !n is the type parameter at the same position of the reader's class.
    private TypeReference InClassContext(TypeReference reference, TypeDefinition type)
    {
        if (!type.HasGenericParameters || reference is not (TypeSpecification or GenericParameter)) return reference;
        var context = new GenericInstanceType(type);
        foreach (var parameter in type.GenericParameters) context.GenericArguments.Add(parameter);
        return CloseAttributeArgument(reference, context) ?? reference;
    }

    private SummaryValue SummaryValueOf(MethodDefinition caller, ReflectionSummary summary, RValue value)
    {
        var result = new SummaryValue { Unknown = value.Unknown >= 0 };
        var seen = new HashSet<int>();
        foreach (int id in value.Alternatives ?? Array.Empty<int>()) result.Add(SummaryTerm(caller, summary, id, seen));
        return result;
    }

    private SummaryValue SummaryTerm(MethodDefinition caller, ReflectionSummary summary, int id, HashSet<int> seen)
    {
        var result = new SummaryValue();
        if (id < 0 || id >= summary.Terms.Length || !seen.Add(id)) return result;
        if (_summaryValues.TryGetValue(id, out var cached)) return cached;
        Spend();
        var term = summary.Terms[id];
        SummaryValue Child(int slot) => slot < term.Children.Length
            ? SummaryValueOf(caller, summary, summary.ValueOf(term.Children[slot])) : new SummaryValue();
        switch (term.Kind)
        {
            case TermKind.Set:
                foreach (int child in term.Children) result.Add(SummaryTerm(caller, summary, child, seen));
                result.Unknown |= term.Number >= 0;
                break;
            case TermKind.ObjectOfType:
                result.Add(Child(0));
                result.HasObjectOwners = true;
                break;
            case TermKind.TypeToken when term.Number == ReflectionSummary.StaticReceiver:
            {
                if (SummaryToken(caller, term.Token) is TypeReference declared && ExactSummaryRuntimeType(declared))
                    result.Types.Add(declared);
                else
                    result.Add(Child(0));
                break;
            }
            case TermKind.TypeToken:
            case TermKind.ExactObject:
            case TermKind.Closure:
            {
                if (SummaryToken(caller, term.Token) is TypeReference reference)
                {
                    var type = term.Number == ReflectionSummary.InexactBox ? BoxedRuntimeType(reference) : reference;
                    result.Types.Add(type);
                    result.HasObjectOwners = term.Kind is TermKind.ExactObject or TermKind.Closure;
                    if (term.Number == ReflectionSummary.InexactBox && !ExactSummaryRuntimeType(type)) result.Unknown = true;
                }
                else result.Unknown = true;
                break;
            }
            case TermKind.MethodSpecArg:
            {
                if (SummaryToken(caller, term.Token) is GenericInstanceMethod generic
                    && term.Number >= 0 && term.Number < generic.GenericArguments.Count)
                {
                    var argument = generic.GenericArguments[(int)term.Number];
                    result.Types.Add(argument);
                }
                else result.Unknown = true;
                break;
            }
            case TermKind.MemberToken:
            {
                if (SummaryToken(caller, term.Token) is Mono.Cecil.MemberReference member && ResolveMember(member) is { } definition)
                {
                    result.Members.Add(definition);
                    if (definition is MethodDefinition initializer && IsRuntimeStaticCtor(initializer)
                        && member.DeclaringType is GenericInstanceType)
                        result.NoteConstructedOwner(initializer.DeclaringType);
                    result.HasOpenMethodSignatures = member is not GenericInstanceMethod
                        && definition is MethodDefinition { HasGenericParameters: true };
                }
                else result.Unknown = true;
                break;
            }
            case TermKind.Str: if (term.Text is not null) result.Strings.Add(term.Text); break;
            case TermKind.Int: result.Integers.Add(term.Number); break;
            case TermKind.TypeName:
            {
                if (term.Text is { } text)
                {
                    if (ReflectionTypeName.Parse(text) is { } parsed)
                    {
                        var assemblies = Child(0);
                        ResolveTypeName(parsed, result, assemblies);
                        result.Unknown |= TypeNameIsUncertain(parsed, assemblies, caller.Module,
                            term.Children.Length > 0 && term.Children[0] >= 0, (term.Number & 1) != 0);
                    }
                }
                else result.Unknown = true;
                break;
            }
            case TermKind.Assembly:
                if (term.Text is { } assemblyName)
                {
                    string simple = assemblyName.Split(',')[0].Trim();
                    foreach (var assembly in _assemblies)
                        if (string.Equals(assembly.Assembly.Name.Name, simple, StringComparison.OrdinalIgnoreCase))
                            result.Assemblies.Add(assembly.Assembly.MainModule);
                }
                else if (term.Children.Length > 0)
                {
                    var owner = SelectedAttributeOwners(Child(0));
                    foreach (var type in owner.Types)
                        if (IsSymbolic(type)) result.SymbolicAssemblyOwners.Add(type);
                        else if (Resolve(type) is { } definition) result.Assemblies.Add(definition.Module);
                    result.Unknown = owner.Unknown || owner.Types.Count == 0;
                }
                else result.Assemblies.Add(term.Number == 2 ? _assemblies[0].Assembly.MainModule : caller.Module);
                break;
            case TermKind.Lookup:
            {
                var owners = Child(ReflectionSummary.LookupOwner);
                var names = Child(ReflectionSummary.LookupName);
                var flags = Child(ReflectionSummary.LookupFlags);
                var types = ParameterTypesOf(caller, summary, term.Children.Length > ReflectionSummary.LookupTypes
                    ? summary.ValueOf(term.Children[ReflectionSummary.LookupTypes]) : RValue.None);
                var arity = Child(ReflectionSummary.LookupArity);
                SelectMembers(result, owners, names, (ReflectionOp)term.Number, flags, types, arity,
                    term.Children.Length > ReflectionSummary.LookupName && term.Children[ReflectionSummary.LookupName] >= 0);
                break;
            }
            case TermKind.Enumeration:
            {
                var owners = Child(0);
                var op = (ReflectionOp)term.Number;
                if (op is ReflectionOp.GetCustomAttributes or ReflectionOp.GetCustomAttributesData)
                    result.Unknown = owners.HasUnknownOwner;
                else if (op == ReflectionOp.AssemblyGetTypes)
                {
                    foreach (var module in owners.Assemblies)
                        foreach (var type in AllTypes(module.Types)) result.Types.Add(type);
                    foreach (var owner in owners.SymbolicAssemblyOwners)
                        result.Types.Add(Project(owner, ProjectionKind.AssemblyTypes));
                    result.Unknown = owners.HasUnknownOwner || owners.Assemblies.Count == 0 && owners.SymbolicAssemblyOwners.Count == 0;
                }
                else if (op == ReflectionOp.GetGenericArguments)
                {
                    foreach (var reference in owners.Types)
                        if (reference is ProjectedTypeReference { Node.Kind: ProjectionKind.GenericMethodClosure } closure)
                        {
                            foreach (var vector in closure.Node.GenericVectors)
                            {
                                result.TypeArrays.Add(vector);
                                foreach (var position in vector) result.Types.AddRange(position);
                            }
                        }
                        else if (IsSymbolic(reference))
                        {
                            result.SymbolicGenericArrays.Add(reference);
                            result.Types.Add(Project(reference, DetermineGenericArgProjection(reference)));
                        }
                        else
                        {
                            var arguments = GenericArguments(reference);
                            result.Types.AddRange(arguments);
                            result.TypeArrays.Add(arguments.Select(a => new[] { a }).ToArray());
                        }
                    foreach (var member in owners.Members)
                        if (member is MethodDefinition method)
                        {
                            result.Types.AddRange(method.GenericParameters);
                            result.TypeArrays.Add(method.GenericParameters.Select(p => new TypeReference[] { p }).ToArray());
                        }
                    result.Unknown = owners.HasUnknownOwner;
                }
                else if (op == ReflectionOp.GetInterfaces)
                {
                    foreach (var reference in owners.Types)
                        if (IsSymbolic(reference))
                            result.Types.Add(Project(reference, ProjectionKind.Interfaces));
                        else if (Resolve(reference) is { } type)
                        {
                            foreach (var contract in InterfaceClosure(type))
                            {
                                Spend();
                                result.Types.Add(contract);
                            }
                        }
                    result.Unknown = owners.HasUnknownOwner;
                }
                else if (op == ReflectionOp.GetNestedTypes)
                {
                    foreach (var reference in owners.Types)
                        if (IsSymbolic(reference)) result.Types.Add(Project(reference, ProjectionKind.NestedTypes));
                        else if (Resolve(reference) is { } type) result.Types.AddRange(type.NestedTypes);
                    result.Unknown = owners.HasUnknownOwner;
                }
                else if (op == ReflectionOp.GetParameters)
                {
                    result.ParameterTypesResolved = true;
                    result.HasOpenTypeSignatures = owners.HasOpenTypeSignatures;
                    result.HasOpenMethodSignatures = owners.HasOpenMethodSignatures;
                    foreach (var reference in owners.Types)
                        if (!_selectingAttributeOwners && IsSymbolic(reference)) result.Types.Add(Project(reference, ProjectionKind.ParameterTypes));
                    foreach (var member in owners.Members)
                        if (member is MethodDefinition method)
                            foreach (var parameter in method.Parameters)
                                if (_selectingAttributeOwners) result.AttributeParameters.Add(parameter);
                                else result.Types.Add(parameter.ParameterType);
                    result.Unknown = owners.HasUnknownOwner;
                }
                else SelectMembers(result, owners, Child(2), op, Child(1), new SummaryValue(), new SummaryValue(),
                    term.Children.Length > 2 && term.Children[2] >= 0, flagsAffectUncertainty: false);
                break;
            }
            case TermKind.TypeOfMember:
            case TermKind.Parameter:
            {
                var owners = Child(0);
                bool parameterType = term.Kind == TermKind.TypeOfMember && (ReflectionOp)term.Number == ReflectionOp.ParameterType;
                result.ParameterTypesResolved = term.Kind == TermKind.Parameter || parameterType;
                if (_selectingAttributeOwners && term.Kind == TermKind.Parameter)
                {
                    foreach (var member in owners.Members)
                        if (member is MethodDefinition method)
                        {
                            if (term.Number == -1) result.AttributeReturns.Add(method.MethodReturnType);
                            else if (term.Number >= 0 && term.Number < method.Parameters.Count)
                                result.AttributeParameters.Add(method.Parameters[(int)term.Number]);
                        }
                    result.Unknown = owners.Unknown;
                    break;
                }
                if (_selectingAttributeOwners && parameterType)
                {
                    foreach (var parameter in owners.AttributeParameters)
                        AddSummaryType(result, parameter.ParameterType, owners);
                    foreach (var parameter in owners.AttributeReturns)
                        AddSummaryType(result, parameter.ReturnType, owners);
                }
                foreach (var member in owners.Members)
                    switch (member)
                    {
                        case FieldDefinition field: AddSummaryType(result, field.FieldType, owners); break;
                        case PropertyDefinition property: AddSummaryType(result, property.PropertyType, owners); break;
                        case MethodDefinition method:
                            if (term.Kind == TermKind.Parameter)
                            {
                                if (term.Number == -1)
                                    AddSummaryType(result, method.ReturnType, owners);
                                else if (term.Number >= 0 && term.Number < method.Parameters.Count)
                                    AddSummaryType(result, method.Parameters[(int)term.Number].ParameterType, owners);
                            }
                            else AddSummaryType(result, method.ReturnType, owners);
                            break;
                    }
                foreach (var owner in owners.Types)
                    if (parameterType && owners.ParameterTypesResolved) AddSummaryType(result, owner, owners);
                    else if (IsSymbolic(owner))
                    {
                        var projection = term.Kind == TermKind.Parameter
                            ? term.Number == -1 ? ProjectionKind.ReturnTypes : ProjectionKind.ParameterTypes
                            : (ReflectionOp)term.Number switch
                            {
                                ReflectionOp.FieldType => ProjectionKind.FieldTypes,
                                ReflectionOp.PropertyType => ProjectionKind.PropertyTypes,
                                ReflectionOp.ParameterType => ProjectionKind.ParameterTypes,
                                _ => ProjectionKind.ReturnTypes,
                            };
                        AddSummaryType(result, Project(owner, projection, term.Kind == TermKind.Parameter ? (int)term.Number : -1), owners);
                    }
                    else AddSummaryType(result, owner, owners);
                result.Unknown |= owners.Unknown;
                break;
            }
            case TermKind.BaseOf:
            {
                var owners = Child(0);
                result.Unknown = owners.Unknown;
                foreach (var reference in owners.Types)
                {
                    var parent = IsSymbolic(reference) ? Project(reference, ProjectionKind.Base) : BaseReference(reference);
                    if (parent is null) continue;
                    result.Types.Add(parent);
                }
                break;
            }
            case TermKind.GenericArgOf:
            {
                var owners = Child(0);
                foreach (var reference in owners.Types)
                    if (reference is ProjectedTypeReference { Node.Kind: ProjectionKind.GenericMethodClosure } closure)
                    {
                        foreach (var vector in closure.Node.GenericVectors)
                            if (term.Number >= 0 && term.Number < vector.Length) result.Types.AddRange(vector[(int)term.Number]);
                            else if (term.Number < 0)
                                foreach (var position in vector) result.Types.AddRange(position);
                    }
                    else if (IsSymbolic(reference)) result.Types.Add(Project(reference, DetermineGenericArgProjection(reference), (int)term.Number));
                    else
                    {
                        var arguments = GenericArguments(reference);
                        if (term.Number >= 0 && term.Number < arguments.Length) result.Types.Add(arguments[(int)term.Number]);
                        else if (term.Number < 0) result.Types.AddRange(arguments);
                    }
                foreach (var member in owners.Members)
                    if (member is MethodDefinition method)
                    {
                        if (term.Number >= 0 && term.Number < method.GenericParameters.Count)
                            result.Types.Add(method.GenericParameters[(int)term.Number]);
                        else if (term.Number < 0) result.Types.AddRange(method.GenericParameters);
                    }
                result.Unknown = owners.Unknown;
                break;
            }
            case TermKind.GenericDefOf:
            {
                var owners = Child(0);
                result.Unknown = owners.Unknown;
                foreach (var reference in owners.Types)
                    result.Types.Add(IsSymbolic(reference) ? Project(reference, ProjectionKind.GenericDefinition)
                        : reference is GenericInstanceType instance ? instance.ElementType : reference);
                break;
            }
            case TermKind.ArrayOf:
            {
                var owners = Child(0);
                result.Unknown = owners.Unknown || term.Number == 0 && owners.Types.Count != 0;
                foreach (var reference in owners.Types)
                    result.Types.Add(term.Number == ReflectionTypeName.SZArray ? new ArrayType(reference)
                        : new ArrayType(reference, Math.Max(1, (int)term.Number)));
                break;
            }
            case TermKind.ElementOf:
            {
                var owners = Child(0);
                result.Unknown = owners.Unknown;
                foreach (var reference in owners.Types)
                    if (IsSymbolic(reference)) result.Types.Add(Project(reference, ProjectionKind.Element));
                    else if (reference is ArrayType or ByReferenceType or PointerType)
                        result.Types.Add(((TypeSpecification)reference).ElementType);
                break;
            }
            case TermKind.MadeGeneric:
            {
                var definitions = Child(0);
                var arguments = Child(1);
                foreach (var reference in definitions.Types)
                {
                    if (IsSymbolic(reference))
                    {
                        if (HasSummaryArguments(arguments))
                            result.Types.Add(CloseProjectedGeneric(reference, arguments, caller, id));
                        continue;
                    }
                    if (Resolve(reference) is not { HasGenericParameters: true } definition) continue;
                    BindSummaryArguments(definition.GenericParameters, arguments);
                    bool constructed = false;
                    foreach (var alternative in arguments.TypeArrays)
                    {
                        if (alternative.Length != definition.GenericParameters.Count
                            || alternative.Any(position => position.Length == 0)) continue;
                        // Keep exact tuples when every position is a singleton. Other
                        // finite unions flow through the definition's parameter demands.
                        if (alternative.All(position => position.Length == 1))
                        {
                            var instance = new GenericInstanceType(reference);
                            foreach (var position in alternative) instance.GenericArguments.Add(position[0]);
                            result.Types.Add(instance);
                        }
                        else
                        {
                            result.Types.Add(reference);
                            result.NoteConstructedOwner(definition);
                        }
                        constructed = true;
                    }
                    if (!constructed && (arguments.SymbolicGenericArrays.Count != 0
                        || arguments.WrittenSymbolicGenericArrays.Count != 0))
                    {
                        result.Types.Add(reference);
                        result.NoteConstructedOwner(definition);
                    }
                }
                result.Unknown = definitions.HasUnknownOwner || arguments.HasUnknownOwner;
                break;
            }
            case TermKind.MadeGenericMethod:
            {
                var methods = Child(0);
                result.HasOpenTypeSignatures = methods.HasOpenTypeSignatures;
                var arguments = Child(1);
                foreach (var owner in methods.Types)
                    if (IsSymbolic(owner) && HasSummaryArguments(arguments))
                        result.Types.Add(CloseProjectedGeneric(owner, arguments, caller, id, true));
                foreach (var member in methods.Members)
                    // Attribute reads can retain the original provider without binding unknown arguments.
                    if (member is MethodDefinition { HasGenericParameters: true } method
                        && (BindSummaryArguments(method.GenericParameters, arguments)
                            || _selectingAttributeOwners && methods.HasOpenTypeSignatures))
                        result.Members.Add(method);
                result.Unknown = methods.HasUnknownOwner || arguments.HasUnknownOwner;
                break;
            }
            case TermKind.Accessor:
            {
                var owners = Child(0);
                result.HasOpenTypeSignatures = owners.HasOpenTypeSignatures;
                result.HasOpenMethodSignatures = owners.HasOpenMethodSignatures;
                result.Unknown = owners.Unknown;
                foreach (var owner in owners.Types)
                    if (IsSymbolic(owner)) result.Types.Add(Project(owner, ProjectionKind.Methods));
                foreach (var member in owners.Members)
                    switch (member)
                    {
                        case PropertyDefinition property:
                            if (term.Number is (long)ReflectionAccessor.Getter or (long)ReflectionAccessor.All && property.GetMethod is not null)
                                result.Members.Add(property.GetMethod);
                            if (term.Number is (long)ReflectionAccessor.Setter or (long)ReflectionAccessor.All && property.SetMethod is not null)
                                result.Members.Add(property.SetMethod);
                            break;
                        case EventDefinition item:
                            if (term.Number is (long)ReflectionAccessor.Adder or (long)ReflectionAccessor.All && item.AddMethod is not null)
                                result.Members.Add(item.AddMethod);
                            if (term.Number is (long)ReflectionAccessor.Remover or (long)ReflectionAccessor.All && item.RemoveMethod is not null)
                                result.Members.Add(item.RemoveMethod);
                            if (term.Number is (long)ReflectionAccessor.Raiser or (long)ReflectionAccessor.All && item.InvokeMethod is not null)
                                result.Members.Add(item.InvokeMethod);
                            break;
                    }
                break;
            }
            case TermKind.Element:
            {
                var source = Child(0);
                if (term.Children.Length > 0 && term.Children[0] >= 0 && term.Number >= 0)
                {
                    var array = summary.Terms[term.Children[0]];
                    if (array.Kind == TermKind.TypeArray)
                    {
                        if (term.Number < array.Children.Length)
                            result.Add(SummaryValueOf(caller, summary, summary.ValueOf(array.Children[(int)term.Number])));
                        break;
                    }
                    if (array.Kind == TermKind.WrittenArray)
                    {
                        bool found = ReflectionSummary.TryGetWrittenArraySlot(array, term.Number, out int slotChild, out bool definite);
                        if (!definite && array.Children.Length > 0 && array.Children[0] >= 0)
                        {
                            var baseArray = summary.Terms[array.Children[0]];
                            if (baseArray.Kind == TermKind.TypeArray)
                            {
                                if (term.Number < baseArray.Children.Length)
                                    result.Add(SummaryValueOf(caller, summary, summary.ValueOf(baseArray.Children[(int)term.Number])));
                            }
                            else
                                result.Add(SummaryValueOf(caller, summary, summary.ValueOf(array.Children[0])));
                        }
                        if (found)
                            result.Add(SummaryValueOf(caller, summary, summary.ValueOf(slotChild)));
                        if (array.Children.Length > 1 && array.Children[1] >= 0)
                            result.Add(SummaryValueOf(caller, summary, summary.ValueOf(array.Children[1])));
                        break;
                    }
                }
                result.Add(source);
                break;
            }
            case TermKind.TypeArray:
            {
                var positions = new TypeReference[term.Children.Length][];
                for (int i = 0; i < term.Children.Length; i++)
                {
                    var position = SummaryValueOf(caller, summary, summary.ValueOf(term.Children[i]));
                    positions[i] = position.Types.ToArray();
                    result.Types.AddRange(position.Types);
                    result.Unknown |= position.Unknown || position.Types.Count == 0;
                }
                if (term.Number == term.Children.Length) result.TypeArrays.Add(positions);
                else result.Unknown = true;
                break;
            }
            case TermKind.WrittenArray:
            {
                var slots = ReflectionSummary.ParseWrittenArraySlots(term);
                var baseValue = Child(0);
                var anyValue = Child(1);
                var slotValues = new SummaryValue[slots.Length];
                var slotByIndex = new Dictionary<long, int>(slots.Length);
                var symbolicSlots = new Dictionary<long, (bool Definite, TypeReference[] Types)>(slots.Length);
                long maxDefiniteIndex = -1;
                for (int i = 0; i < slots.Length; i++)
                {
                    slotValues[i] = SummaryValueOf(caller, summary, summary.ValueOf(slots[i].ChildId));
                    slotByIndex[slots[i].Index] = i;
                    symbolicSlots[slots[i].Index] = (slots[i].Definite, slotValues[i].Types.ToArray());
                    if (slots[i].Definite && slots[i].Index > maxDefiniteIndex)
                        maxDefiniteIndex = slots[i].Index;
                }
                CopyWrittenNonTypeState(result, baseValue);
                CopyWrittenNonTypeState(result, anyValue);
                foreach (var slotValue in slotValues)
                    CopyWrittenNonTypeState(result, slotValue);
                result.Unknown |= baseValue.Unknown || anyValue.Unknown;

                foreach (var vector in baseValue.TypeArrays)
                {
                    if (vector.Length <= maxDefiniteIndex)
                        continue;
                    var updated = new TypeReference[vector.Length][];
                    for (int pos = 0; pos < vector.Length; pos++)
                    {
                        var cell = new List<TypeReference>();
                        bool hasSlot = slotByIndex.TryGetValue(pos, out int slotIdx);
                        bool definite = hasSlot && slots[slotIdx].Definite;
                        if (!definite)
                            cell.AddRange(vector[pos]);
                        if (hasSlot)
                            cell.AddRange(slotValues[slotIdx].Types);
                        cell.AddRange(anyValue.Types);
                        updated[pos] = cell.ToArray();
                        result.Types.AddRange(updated[pos]);
                        if (updated[pos].Length == 0 || hasSlot && slotValues[slotIdx].Unknown)
                            result.Unknown = true;
                    }
                    result.TypeArrays.Add(updated);
                }

                bool addedSlotSummary = baseValue.SymbolicGenericArrays.Count != 0
                    || baseValue.WrittenSymbolicGenericArrays.Count != 0;
                if (addedSlotSummary)
                {
                    var layer = new WrittenSymbolicLayer(symbolicSlots, anyValue.Types.ToArray());
                    foreach (var source in baseValue.SymbolicGenericArrays)
                    {
                        result.WrittenSymbolicGenericArrays.Add(new WrittenSymbolicGenericArray(source, new[] { layer }));
                        result.Types.Add(Project(source, DetermineGenericArgProjection(source)));
                    }
                    foreach (var previous in baseValue.WrittenSymbolicGenericArrays)
                    {
                        var layers = new WrittenSymbolicLayer[previous.Layers.Length + 1];
                        Array.Copy(previous.Layers, layers, previous.Layers.Length);
                        layers[previous.Layers.Length] = layer;
                        result.WrittenSymbolicGenericArrays.Add(new WrittenSymbolicGenericArray(previous.Source, layers));
                        result.Types.Add(Project(previous.Source, DetermineGenericArgProjection(previous.Source)));
                    }
                    result.Types.AddRange(anyValue.Types);
                    foreach (var slotValue in slotValues)
                    {
                        result.Types.AddRange(slotValue.Types);
                        result.Unknown |= slotValue.Unknown;
                    }
                }

                if (baseValue.UnstructuredTypes.Count != 0
                    || baseValue.Unknown
                    || baseValue.TypeArrays.Count == 0 && !addedSlotSummary)
                {
                    // Structured vectors that were filtered by a higher definite write index do
                    // not cover unstructured sources (e.g. GetInterfaces) or unknown bases in a union.
                    result.Types.AddRange(baseValue.UnstructuredTypes);
                    result.UnstructuredTypes.AddRange(baseValue.UnstructuredTypes);
                    result.UnstructuredTypes.AddRange(anyValue.Types);
                    if (!addedSlotSummary)
                        result.Types.AddRange(anyValue.Types);
                    foreach (var slotValue in slotValues)
                    {
                        result.UnstructuredTypes.AddRange(slotValue.Types);
                        if (!addedSlotSummary)
                        {
                            result.Types.AddRange(slotValue.Types);
                            result.Unknown |= slotValue.Unknown;
                        }
                    }
                }
                break;
            }
            case TermKind.Delegate: result.Add(Child(0)); break;
            case TermKind.Null:
                result.HasNullValues = true;
                break;
            default: result.Unknown = true; break;
        }
        if (term.Kind is not (TermKind.Set or TermKind.WrittenArray or TermKind.Delegate or TermKind.Element)
            && result.TypeArrays.Count == 0
            && result.SymbolicGenericArrays.Count == 0
            && result.WrittenSymbolicGenericArrays.Count == 0
            && result.Types.Count != 0)
            result.UnstructuredTypes.AddRange(result.Types);
        CarrySelectedAttributeTypeOwners(term, result);
        _summaryValues[id] = result;
        return result;
    }

    private void ResolveTypeName(string text, SummaryValue result, SummaryValue assemblies)
    {
        var parsed = ReflectionTypeName.Parse(text);
        if (parsed is null) return;
        ResolveTypeName(parsed, result, assemblies);
    }

    private void ResolveTypeName(ReflectionTypeName parsed, SummaryValue result, SummaryValue assemblies)
    {
        // Resolve each original argument position once. Ambiguous names bind their
        // finite alternatives without constructing a Cartesian family of contexts.
        var arguments = new TypeReference[parsed.GenericArguments.Length][];
        for (int i = 0; i < arguments.Length; i++)
        {
            Spend();
            var candidates = new SummaryValue();
            ResolveTypeName(parsed.GenericArguments[i], candidates, new SummaryValue());
            arguments[i] = candidates.Types.ToArray();
            result.Unknown |= candidates.Unknown || arguments[i].Length == 0;
        }
        foreach (var module in TypeNameScope(parsed, assemblies))
            foreach (var type in AllTypes(module.Types))
            {
                Spend();
                if (!string.Equals(Name(type), parsed.DefinitionName, StringComparison.OrdinalIgnoreCase)) continue;
                TypeReference reference = type;
                if (arguments.Length != 0 && arguments.Length == type.GenericParameters.Count)
                {
                    BindTypeArray(type.GenericParameters, arguments);
                    if (arguments.All(position => position.Length == 1))
                    {
                        var instance = new GenericInstanceType(type);
                        foreach (var position in arguments) instance.GenericArguments.Add(position[0]);
                        reference = instance;
                    }
                    else result.NoteConstructedOwner(type);
                }
                foreach (int modifier in parsed.Modifiers)
                {
                    Spend();
                    reference = modifier switch
                    {
                        ReflectionTypeName.SZArray => new ArrayType(reference),
                        ReflectionTypeName.ByRef => new ByReferenceType(reference),
                        ReflectionTypeName.Pointer => new PointerType(reference),
                        _ => new ArrayType(reference, modifier),
                    };
                }
                result.Types.Add(reference);
            }
        result.Unknown |= assemblies.Unknown;
    }

    private ModuleDefinition[] TypeNameScope(ReflectionTypeName parsed, SummaryValue assemblies)
    {
        var scope = new List<ModuleDefinition>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>();
        if (assemblies.Assemblies.Count != 0)
            foreach (var module in assemblies.Assemblies) pending.Enqueue(module.Assembly.Name.Name);
        else if (parsed.AssemblySimpleName is { } simple) pending.Enqueue(simple);
        else foreach (var assembly in _assemblies) pending.Enqueue(assembly.Assembly.Name.Name);
        while (pending.Count != 0)
        {
            string name = pending.Dequeue();
            if (!seen.Add(name)) continue;
            Spend();
            bool loaded = false;
            foreach (var assembly in _assemblies)
            {
                Spend();
                if (!string.Equals(name, assembly.Assembly.Name.Name, StringComparison.OrdinalIgnoreCase)) continue;
                loaded = true;
                var module = assembly.Assembly.MainModule;
                scope.Add(module);
                foreach (var exported in module.ExportedTypes)
                {
                    Spend();
                    if (exported.DeclaringType is not null) continue;
                    string top = exported.Namespace.Length == 0 ? exported.Name : exported.Namespace + "." + exported.Name;
                    if (string.Equals(top, parsed.TopLevelName, StringComparison.OrdinalIgnoreCase)
                        && exported.Scope is AssemblyNameReference destination) pending.Enqueue(destination.Name);
                }
            }
            // Match the admission resolver's omitted framework facade convention.
            if (!loaded && name is "mscorlib" or "netstandard" or "System.Runtime") pending.Enqueue("System.Private.CoreLib");
        }
        return scope.ToArray();
    }

    private static bool OnlyScalarValues(SummaryValue value) => !value.Unknown
        && value.Types.Count == 0 && value.Members.Count == 0 && value.Assemblies.Count == 0
        && value.TypeArrays.Count == 0 && value.SymbolicGenericArrays.Count == 0
        && value.WrittenSymbolicGenericArrays.Count == 0 && value.SymbolicAssemblyOwners.Count == 0;

    private static bool CompleteNames(SummaryValue value) => OnlyScalarValues(value)
        && value.Strings.Count != 0 && value.Integers.Count == 0;

    private static bool OnlyIntegerValues(SummaryValue value) => OnlyScalarValues(value)
        && value.Strings.Count == 0 && !value.HasNullValues;

    private static bool MayHaveBooleanValue(SummaryValue value, bool expected) => !OnlyIntegerValues(value)
        || value.Integers.Count == 0 || value.Integers.Any(number => (number != 0) == expected);

    // ILDiet keeps all possible GetMember rows before the compiler applies MemberTypes.
    // InvokeMember can search every ordinary member kind except nested types.
    private static bool MaySelectMember(ReflectionOp op, LookupMemberKind kind) =>
        op == ReflectionOp.GetDefaultMembers
        || op == ReflectionOp.InvokeMember && kind != LookupMemberKind.NestedType
        || ReflectionApis.TryGetMemberKind(op, out var selected) && (selected is null || selected == kind);

    private void SelectMembers(SummaryValue result, SummaryValue owners, SummaryValue names, ReflectionOp op,
        SummaryValue flags, SummaryValue parameterTypes, SummaryValue arity, bool hasName, bool flagsAffectUncertainty = true)
    {
        owners = SelectedAttributeOwners(owners);
        // A boxed flags value supplies its type but no known integer bits.
        flags.Unknown = !OnlyIntegerValues(flags);
        result.HasOpenTypeSignatures = owners.HasOpenTypeSignatures;
        result.HasOpenMethodSignatures = owners.HasOpenMethodSignatures;
        result.Unknown = owners.HasUnknownOwner || hasName && !CompleteNames(names) || flagsAffectUncertainty && flags.Unknown;
        if (op == ReflectionOp.InvokeMember) flags = InvokeMemberFlags(flags);
        else if (op is ReflectionOp.RuntimeTypeDefaultStructCtor or ReflectionOp.RuntimeTypeCreateInstanceOfT or ReflectionOp.RuntimeTypeDefaultCtor or ReflectionOp.ActivatorCreate or ReflectionOp.ActivatorCreateGeneric
            or ReflectionOp.ActivatorCreateNamed or ReflectionOp.AssemblyCreateInstance) flags = ConstructionFlags(flags);
        bool constructByFlags = op == ReflectionOp.InvokeMember && MayCreateInstance(flags);
        bool memberQuery = ReflectionApis.TryGetMemberKind(op, out var kind);
        bool methods = MaySelectMember(op, LookupMemberKind.Method);
        bool staticConstructors = MaySelectMember(op, LookupMemberKind.Constructor);
        bool constructors = staticConstructors || IsActivationOperation(op);
        foreach (var reference in owners.Types)
        {
            if (IsSymbolic(reference))
            {
                int initializerVisibility = staticConstructors ? InitializerVisibility(op, flags, names) : 0;
                if (initializerVisibility != 0)
                    result.Types.Add(Project(reference, ProjectionKind.TypeInitializer, initializerVisibility));
                if (op == ReflectionOp.TypeInitializer) continue;
                if (kind == LookupMemberKind.Constructor)
                {
                    if (flags.Unknown || flags.Integers.Count == 0 || flags.Integers.Any(f => (f & ReflectionApis.Instance) != 0))
                        result.Types.Add(Project(reference, ProjectionKind.Constructors));
                    continue;
                }
                if ((memberQuery && kind is null) || op == ReflectionOp.GetDefaultMembers)
                {
                    result.Types.Add(Project(reference, ProjectionKind.NestedTypes));
                    if (MaySelectConstructor(names)) result.Types.Add(Project(reference, ProjectionKind.Constructors));
                }
                result.Types.Add(op is ReflectionOp.GetInterface or ReflectionOp.GetInterfaces
                    ? Project(reference, ProjectionKind.Interfaces)
                    : kind == LookupMemberKind.NestedType
                        ? Project(reference, ProjectionKind.NestedTypes)
                        : kind == LookupMemberKind.Method || op == ReflectionOp.CreateDelegateNamed
                            ? Project(reference, ProjectionKind.Methods) : reference);
                continue;
            }
            if (Resolve(reference) is not { } type) continue;
            bool constructedOwner = reference is GenericInstanceType || owners.ConstructedOwners?.Contains(type) == true;
            if (!constructedOwner && type.HasGenericParameters)
                result.HasOpenTypeSignatures = true;
            var selectedNames = names;
            if (op == ReflectionOp.GetDefaultMembers)
            {
                string? defaultName = DefaultMemberName(type);
                if (defaultName is null) continue;
                selectedNames = new SummaryValue();
                selectedNames.Strings.Add(defaultName);
            }
            // InvokeMember reads "" and "[DISPID=0]" as the default member, else ToString.
            if (op == ReflectionOp.InvokeMember && names.Strings.Any(name => name is "" or "[DISPID=0]"))
            {
                string defaultName = DefaultMemberName(type) ?? "ToString";
                selectedNames = new SummaryValue { Unknown = names.Unknown };
                foreach (string name in names.Strings)
                    selectedNames.Strings.Add(name is "" or "[DISPID=0]" ? defaultName : name);
            }
            if (op == ReflectionOp.CreateDelegateNamed)
            {
                // Named binding searches methods of every visibility across the
                // base chain, including constructors that ordinary lookup excludes.
                foreach (var owner in Ancestors(type))
                    foreach (var method in owner.Methods)
                    {
                        Spend();
                        if ((selectedNames.Unknown || selectedNames.Strings.Count == 0
                            || selectedNames.Strings.Any(name => string.Equals(name, method.Name, StringComparison.OrdinalIgnoreCase)))
                            && MatchesNamedBindingStorage(method.IsStatic, flags)) AddSelectedSummaryMethod(result, method);
                    }
                continue;
            }
            if (op == ReflectionOp.TypeInitializer)
            {
                if (reference is TypeSpecification and not GenericInstanceType) continue;
                foreach (var initializer in type.Methods)
                {
                    Spend();
                    if (IsRuntimeStaticCtor(initializer))
                    {
                        result.Members.Add(initializer);
                        if (constructedOwner) result.NoteConstructedOwner(type);
                    }
                }
                continue;
            }
            foreach (var owner in Ancestors(type))
            {
                if (owner != type && !flags.Unknown && flags.Integers.Count == 1
                    && (flags.Integers[0] & ReflectionApis.DeclaredOnly) != 0) break;
                bool NameMatches(string name) => selectedNames.Strings.Count == 0 || selectedNames.Unknown
                    || selectedNames.Strings.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)
                        || n.EndsWith('*') && name.StartsWith(n[..^1], StringComparison.OrdinalIgnoreCase));
                foreach (var method in owner.Methods)
                {
                    if (!(IsRuntimeCtor(method) ? constructors && owner == type
                        && (!method.IsStatic || reference is not (TypeSpecification and not GenericInstanceType)
                            && staticConstructors) : methods)) continue;
                    if (!(IsRuntimeInstanceCtor(method) && constructByFlags) && !NameMatches(method.Name)) continue;
                    if (op == ReflectionOp.ActivatorCreateGeneric && (!method.IsPublic || method.Parameters.Count != 0)) continue;
                    if (op is ReflectionOp.RuntimeTypeDefaultStructCtor or ReflectionOp.RuntimeTypeDefaultCtor or ReflectionOp.RuntimeTypeCreateInstanceOfT
                        && method.Parameters.Count != 0) continue;
                    if (OnlyIntegerValues(arity) && arity.Integers.Count == 1 && method.GenericParameters.Count != arity.Integers[0]) continue;
                    if (parameterTypes.TypeArrays.Count > 0 && !parameterTypes.Unknown
                        && !(parameterTypes.HasNullValues && method.Parameters.Count == 0)
                        && !parameterTypes.TypeArrays.Any(a => a.Length == method.Parameters.Count)) continue;
                    if (!MatchesFlags(method.IsPublic, method.IsStatic, flags)) continue;
                    AddSelectedSummaryMethod(result, method);
                    if (IsRuntimeStaticCtor(method) && constructedOwner) result.NoteConstructedOwner(type);
                }
                if (MaySelectMember(op, LookupMemberKind.Property))
                    foreach (var property in owner.Properties)
                        if (NameMatches(property.Name)) result.Members.Add(property);
                if (MaySelectMember(op, LookupMemberKind.Field))
                    foreach (var field in owner.Fields)
                        if (NameMatches(field.Name) && MatchesFlags(field.IsPublic, field.IsStatic, flags)) result.Members.Add(field);
                if (MaySelectMember(op, LookupMemberKind.Event))
                    foreach (var item in owner.Events)
                        if (NameMatches(item.Name)) result.Members.Add(item);
                if (owner == type && MaySelectMember(op, LookupMemberKind.NestedType))
                    foreach (var nested in owner.NestedTypes)
                    {
                        Spend();
                        if ((NameMatches(nested.Name) || selectedNames.Strings.Any(n => n == Name(nested)))
                            && MatchesNestedFlags(nested.IsNestedPublic, flags)) result.Types.Add(nested);
                    }
                if (op == ReflectionOp.GetInterface && owner == type)
                    foreach (var contract in InterfaceClosure(type))
                    {
                        Spend();
                        result.Unknown |= InterfaceNameIsUncertain(contract, selectedNames, flags);
                        if (NameMatches(contract.Name) || NameMatches(contract.FullName)
                            || NameMatches(Name(contract.GetElementType()))) result.Types.Add(contract);
                    }
            }
        }
    }

    private void BindTypeArray(Mono.Collections.Generic.Collection<GenericParameter> parameters,
        TypeReference[][] positions)
    {
        for (int i = 0; i < parameters.Count && i < positions.Length; i++)
            foreach (var argument in positions[i]) Bind(parameters[i], argument);
    }

    private static bool MatchesFlags(bool isPublic, bool isStatic, SummaryValue flags)
    {
        if (flags.Unknown || flags.Integers.Count != 1) return true;
        long value = flags.Integers[0];
        return (value & (isPublic ? ReflectionApis.Public : ReflectionApis.NonPublic)) != 0
            && (value & (isStatic ? ReflectionApis.Static : ReflectionApis.Instance)) != 0;
    }

    private static bool HasSummaryArguments(SummaryValue arguments) =>
        arguments.SymbolicGenericArrays.Count != 0
        || arguments.WrittenSymbolicGenericArrays.Count != 0
        || arguments.TypeArrays.Any(vector => vector.All(position => position.Length != 0));

    private bool BindSummaryArguments(Mono.Collections.Generic.Collection<GenericParameter> parameters, SummaryValue arguments)
    {
        bool bound = false;
        foreach (var alternative in arguments.TypeArrays)
            if (alternative.Length == parameters.Count && alternative.All(position => position.Length != 0))
            {
                BindTypeArray(parameters, alternative);
                bound = true;
            }
        foreach (var source in arguments.SymbolicGenericArrays)
        {
            BindGenericVector(parameters, source);
            bound = true;
        }
        foreach (var entry in arguments.WrittenSymbolicGenericArrays)
        {
            var vector = WrittenSymbolicVector(entry, parameters.Count);
            if (vector.Length == parameters.Count && vector.All(position => position.Length != 0))
            {
                BindTypeArray(parameters, vector);
                bound = true;
            }
        }
        return bound;
    }

    private TypeReference[][] WrittenSymbolicVector(WrittenSymbolicGenericArray entry, int arity)
    {
        if (arity <= 0)
            return Array.Empty<TypeReference[]>();
        foreach (var layer in entry.Layers)
            foreach (var slot in layer.Slots)
                if (slot.Value.Definite && slot.Key >= arity)
                    return Array.Empty<TypeReference[]>();
        var vector = new TypeReference[arity][];
        for (int i = 0; i < arity; i++)
        {
            int lastDefinite = -1;
            for (int m = 0; m < entry.Layers.Length; m++)
                if (entry.Layers[m].Slots.TryGetValue(i, out var slot) && slot.Definite)
                    lastDefinite = m;
            var cell = new List<TypeReference>();
            if (lastDefinite < 0)
                cell.Add(Project(entry.Source, DetermineGenericArgProjection(entry.Source), i, arity));
            for (int m = Math.Max(0, lastDefinite); m < entry.Layers.Length; m++)
            {
                if (entry.Layers[m].Slots.TryGetValue(i, out var slot))
                    foreach (var type in slot.Types)
                        if (!cell.Contains(type))
                            cell.Add(type);
                foreach (var type in entry.Layers[m].Wildcard)
                    if (!cell.Contains(type))
                        cell.Add(type);
            }
            vector[i] = cell.ToArray();
        }
        return vector;
    }

    private void ApplyInstantiation(MethodDefinition caller, RSite site, int index, SummaryValue target, SummaryValue arguments)
    {
        // Site identities are negative; summary term identities are nonnegative.
        bool isMethod = site.Api.Op == ReflectionOp.MakeGenericMethod;
        foreach (var reference in target.Types)
            if (IsSymbolic(reference))
            {
                if (HasSummaryArguments(arguments))
                    QueueDemand(CloseProjectedGeneric(reference, arguments, caller, ~index, isMethod),
                        isMethod ? Demand.Metadata : Demand.Metadata | Demand.ArrayLayout | Demand.PreservedUse);
            }
            else if (!isMethod && Resolve(reference) is { } definition)
            {
                BindSummaryArguments(definition.GenericParameters, arguments);
                ObserveArrayInitializerLayout(definition);
                NotePreservedReference(definition);
            }
        if (isMethod)
            foreach (var member in target.Members)
                if (member is MethodDefinition method) BindSummaryArguments(method.GenericParameters, arguments);
    }

    private void ApplySummary(MethodDefinition caller, ReflectionSummary summary)
    {
        // Register provider metadata before lookup work can visit its attributes.
        // Instance factories still wait for the settled binding pass in Drain.
        for (int i = 0; i < summary.Sites.Length; i++)
            if (summary.Sites[i].Api is { Recognized: true } read && ReflectionRoutes.ReadsReflectedAttributes(read.Kind))
                RegisterSelectedAttributeSite(caller, summary, i);
        ApplySelectedAttributeSites(metadataOnly: true);
        _summaryValues.Clear();
        foreach (var site in summary.TypeWrites)
        {
            Spend();
            var demand = site.FieldToken == 0 ? ReturnMemberDemand(caller)
                : SummaryToken(caller, site.FieldToken) is FieldReference field ? FieldMemberDemand(field) : Demand.None;
            if (demand == Demand.None) continue;
            foreach (var type in SummaryValueOf(caller, summary, site.Value).Types)
                QueueDemand(type, demand);
        }
        foreach (var site in summary.TypeArgumentSites)
        {
            Spend();
            if (SummaryToken(caller, site.Token) is not MethodReference target) continue;
            var demand = AccessedMemberDemand(target, site.Parameter);
            if (demand == Demand.None) continue;
            foreach (var type in SummaryValueOf(caller, summary, site.Argument).Types)
                QueueDemand(type, demand);
        }
        for (int i = 0; i < summary.Sites.Length; i++)
        {
            Spend();
            var site = summary.Sites[i];
            var api = site.Api;
            if (!api.Recognized) { _summaryUnknown++; continue; }
            _reflectionRules++;
            // Generated code calls what an IL-generating module looks up, and whoever reads
            // an expression tree calls what a member handle names.
            if (!site.Result.IsEmpty)
            {
                var callees = SummaryValueOf(caller, summary, site.Result);
                foreach (var member in callees.Members)
                {
                    ApplyReflectedMember(member, executes: true, api);
                    // An expression tree looks for the property that owns the accessor it names.
                    if (api.Op == ReflectionOp.MemberFromHandle && member is MethodDefinition { IsSpecialName: true } accessor)
                        foreach (var property in accessor.DeclaringType.Properties)
                            if (property.GetMethod == accessor || property.SetMethod == accessor) KeepPropertySignature(property);
                }
                if (ReflectionApis.TryGetMemberKind(api.Op, out var kind) || api.Op == ReflectionOp.GetDefaultMembers)
                    foreach (var owner in callees.Types)
                        if (IsSymbolic(owner)) QueueDemand(owner, CalleeDemand(kind));
            }
            var target = SummaryValueOf(caller, summary, SiteOperand(site, api.Target));
            // Formation contributes bindings even when its metadata result is discarded.
            if (api.Kind == ReflectionOpKind.Instantiate)
                ApplyInstantiation(caller, site, i, target, SummaryValueOf(caller, summary, SiteOperand(site, api.Types)));
            bool executes = api.Kind is ReflectionOpKind.Execute or ReflectionOpKind.Bind or ReflectionOpKind.Construct;
            if (executes && api.Op == ReflectionOp.GetUninitializedObject)
                foreach (var allocated in target.Types) NoteAttributeAllocation(allocated);
            if (api.Kind == ReflectionOpKind.Bind)
            {
                var delegates = SummaryValueOf(caller, summary, SiteOperand(site, api.DelegateType));
                foreach (var delegateType in delegates.Types)
                    if (IsSymbolic(delegateType) || Resolve(delegateType) is { IsAbstract: false } definition && IsDelegate(definition))
                        QueueDemand(delegateType, Demand.Runtime);
            }
            if (api.Op is ReflectionOp.TypeGetType or ReflectionOp.AssemblyGetType
                or ReflectionOp.ActivatorCreateNamed or ReflectionOp.AssemblyCreateInstance)
            {
                var names = SummaryValueOf(caller, summary, SiteOperand(site, api.Name));
                var named = new SummaryValue { Unknown = names.Unknown };
                foreach (string name in names.Strings) ResolveTypeName(name, named, target);
                target = named;
                foreach (var reference in named.Types)
                {
                    NotePreservedReference(reference);
                    NoteNamedTypeContracts(reference);
                }
                if (names.Unknown || names.Strings.Count == 0) UnknownTypes();
            }
            if (api.Op == ReflectionOp.AssemblyGetTypes)
            {
                foreach (var module in target.Assemblies)
                    foreach (var type in AllTypes(module.Types)) Require(type, TypeState.Metadata);
                foreach (var owner in target.SymbolicAssemblyOwners)
                    QueueDemand(Project(owner, ProjectionKind.AssemblyTypes), Demand.Metadata);
                if (target.Unknown || target.Assemblies.Count == 0 && target.SymbolicAssemblyOwners.Count == 0) UnknownTypes();
                continue;
            }
            if (api.Kind is ReflectionOpKind.Lookup or ReflectionOpKind.Enumerate
                || api.Op is ReflectionOp.CreateDelegateNamed or ReflectionOp.InvokeMember
                || api.Kind == ReflectionOpKind.Construct || api.Op == ReflectionOp.RuntimeTypeDefaultStructCtor)
            {
                var names = api.Kind == ReflectionOpKind.Construct ? new SummaryValue()
                    : SummaryValueOf(caller, summary, SiteOperand(site, api.Name));
                var selected = new SummaryValue();
                var flags = SummaryValueOf(caller, summary, SiteOperand(site, api.Flags));
                if (api.Flags == ReflectionApi.Absent)
                {
                    flags.Integers.Add(api.DefaultFlags);
                    if (api.Op == ReflectionOp.RuntimeTypeDefaultCtor)
                    {
                        var publicOnly = SummaryValueOf(caller, summary, SiteOperand(site, 0));
                        if (MayHaveBooleanValue(publicOnly, false))
                            flags.Integers.Add(api.DefaultFlags | ReflectionApis.NonPublic);
                    }
                    if (api.NonPublic >= 0)
                    {
                        var nonPublic = SummaryValueOf(caller, summary, SiteOperand(site, api.NonPublic));
                        if (MayHaveBooleanValue(nonPublic, true))
                            flags.Integers.Add(api.DefaultFlags | ReflectionApis.NonPublic);
                    }
                }
                if (IsActivationOperation(api.Op))
                {
                    int arguments = api.Args < 0 ? 0 : ActivationArgumentCount(summary, SiteOperand(site, api.Args));
                    bool directDefault = api.Op is not (ReflectionOp.AssemblyCreateInstance or ReflectionOp.ActivatorCreateNamed)
                        && api.Flags == ReflectionApi.Absent && api.Args == ReflectionApi.Absent;
                    if (ApplyActivationSite(api.Op, target, flags, arguments, directDefault, out var remainingFlags)) continue;
                    flags = remainingFlags;
                }
                var types = ParameterTypesOf(caller, summary, SiteOperand(site, api.Types));
                var arity = SummaryValueOf(caller, summary, SiteOperand(site, api.Arity));
                bool hasName = api.Kind != ReflectionOpKind.Construct && api.Name != ReflectionApi.Absent;
                SelectMembers(selected, target, names, api.Op, flags, types, arity, hasName);
                // The compiler also runs this lookup on System.Array: for an array type, and by a known name in
                // each instantiation whose receiver it does not know. A typeof without type arguments is known.
                if ((names.Strings.Count != 0 && !IsPlainTypeof(summary, SiteOperand(site, api.Target), target)
                        || target.Types.Exists(type => type is ArrayType))
                    && _resolver.FindDefinition("System.Array") is { } array)
                {
                    var arrayOwner = new SummaryValue();
                    arrayOwner.Types.Add(array);
                    var implied = new SummaryValue();
                    SelectMembers(implied, arrayOwner, names, api.Op, flags, types, arity, hasName);
                    foreach (var member in implied.Members)
                        if (member is MethodDefinition method) NoteImplicitDispatchOperation(method);
                }
                foreach (var reference in target.Types)
                {
                    if (IsSymbolic(reference) || api.Op == ReflectionOp.RuntimeTypeDefaultStructCtor)
                    {
                        var owner = api.Op == ReflectionOp.CreateDelegateNamed && MayNameConstructor(names)
                            ? Project(reference, ProjectionKind.Ancestors) : reference;
                        QueueDemand(owner, executes ? DemandFor(api, flags, names)
                            : api.Op == ReflectionOp.TypeInitializer ? Demand.Metadata : Demand.Members);
                    }
                    else if (Resolve(reference) is { } type)
                    {
                        Require(type, executes && api.Kind == ReflectionOpKind.Construct ? TypeState.Runtime : TypeState.Metadata);
                        if (!executes && api.Op != ReflectionOp.TypeInitializer
                            && (names.Unknown || names.Strings.Count == 0)) KeepMemberAncestors(type);
                    }
                }
                foreach (var member in selected.Members) ApplyReflectedMember(member, executes, api);
                if (api.Op == ReflectionOp.CtorInvoke)
                    foreach (var member in target.Members)
                        if (member is MethodDefinition ctor && IsRuntimeInstanceCtor(ctor)) ApplyReflectedMember(member, true, api);
                foreach (var type in selected.Types)
                {
                    if (type is ProjectedTypeReference { Node.Kind: ProjectionKind.TypeInitializer })
                    {
                        if (!executes) QueueDemand(type, Demand.InitializerRow);
                        else if (api.Op == ReflectionOp.InvokeMember) QueueDemand(type, Demand.InitializerBody);
                        continue;
                    }
                    MarkSignatureType(type);
                    if (MaySelectMember(api.Op, LookupMemberKind.NestedType)
                        && (api.Name < 0 || names.Strings.Count != 0)
                        && type is (TypeDefinition { IsNested: true } or ProjectedTypeReference { Node.Kind: ProjectionKind.NestedTypes }))
                        NoteNamedTypeContracts(type);
                }
                if (target.Unknown || target.Types.Count == 0 && target.Members.Count == 0)
                {
                    _summaryUnknown++;
                    if (!executes && api.Kind is ReflectionOpKind.Lookup or ReflectionOpKind.Enumerate) UnknownMembers();
                }
                continue;
            }
            foreach (var reference in target.Types)
            {
                if (IsSymbolic(reference)) QueueDemand(reference, executes ? DemandFor(api) : Demand.Metadata);
                else if (executes && api.Op is ReflectionOp.GetUninitializedObject or ReflectionOp.RunClassConstructor) MarkType(reference);
                else MarkSignatureType(reference);
            }
            foreach (var member in target.Members)
            {
                if (api.Op == ReflectionOp.MethodInvoke && member is MethodDefinition initializer && IsRuntimeStaticCtor(initializer)
                    && initializer.DeclaringType.HasGenericParameters && target.ConstructedOwners?.Contains(initializer.DeclaringType) != true)
                    continue;
                ApplyReflectedMember(member, executes, api);
            }
            if (target.Unknown)
            {
                _summaryUnknown++;
                if (!executes && api.Kind is ReflectionOpKind.Lookup or ReflectionOpKind.Enumerate) UnknownMembers();
            }
        }
    }

    private bool IsPlainTypeof(ReflectionSummary summary, RValue value, SummaryValue types) => value.IsKnown
        && Array.TrueForAll(value.Alternatives!, id => summary.Terms[id] is { Kind: TermKind.TypeToken, Number: 0 })
        && types.Types.TrueForAll(type => type is not TypeSpecification && Resolve(type) is { HasGenericParameters: false });

    // The types that a typeof or a type argument names, or null when the value may be anything else or mentions a
    // type parameter. Only these may narrow a selection. The converter can know less of any other value: the
    // body that instantiations share knows nothing that comes out of a type with a type parameter.
    private List<TypeReference>? TokenTypes(MethodDefinition caller, ReflectionSummary summary, RValue value)
    {
        if (!value.IsKnown) return null;
        var types = new List<TypeReference>();
        foreach (int id in value.Alternatives!)
        {
            if (summary.Terms[id].Kind == TermKind.Null) continue;
            if (summary.Terms[id] is not ({ Kind: TermKind.TypeToken, Number: 0 } or { Kind: TermKind.MethodSpecArg }))
                return null;
            var named = SummaryTerm(caller, summary, id, new HashSet<int>());
            if (named.Unknown || named.Types.Exists(HasSymbolicSummaryType)) return null;
            types.AddRange(named.Types);
        }
        return types;
    }

    private bool IsClosedClass(TypeReference reference) => reference is GenericInstanceType
        || reference is not TypeSpecification && Resolve(reference) is { HasGenericParameters: false };

    // The parameter types of a lookup, unknown unless the converter knows the length of each list as well.
    private SummaryValue ParameterTypesOf(MethodDefinition caller, ReflectionSummary summary, RValue value)
    {
        var types = SummaryValueOf(caller, summary, value);
        types.Unknown |= !HasKnownLength(caller, summary, value);
        return types;
    }

    private bool HasKnownLength(MethodDefinition caller, ReflectionSummary summary, RValue value) => value.IsKnown
        && Array.TrueForAll(value.Alternatives!, id => summary.Terms[id] switch
        {
            { Kind: TermKind.Null } => true,
            { Kind: TermKind.TypeArray } list => list.Number == list.Children.Length,
            // A store at an unknown index of a value that the converter does not know hides the length too.
            { Kind: TermKind.WrittenArray } list => list.Children[1] < 0
                && HasKnownLength(caller, summary, summary.ValueOf(list.Children[0])),
            { Kind: TermKind.Enumeration, Number: (long)ReflectionOp.GetGenericArguments } list =>
                TokenTypes(caller, summary, summary.ValueOf(list.Children[0]))?.TrueForAll(IsClosedClass) == true,
            _ => false,
        });

    private static bool IsActivationOperation(ReflectionOp op) => op is ReflectionOp.ActivatorCreate
        or ReflectionOp.ActivatorCreateGeneric or ReflectionOp.ActivatorCreateNamed or ReflectionOp.AssemblyCreateInstance
        or ReflectionOp.RuntimeTypeDefaultCtor or ReflectionOp.RuntimeTypeDefaultStructCtor
        or ReflectionOp.RuntimeTypeCreateInstanceOfT or ReflectionOp.InvokeMember;

    private static int ActivationArgumentCount(ReflectionSummary summary, RValue value)
    {
        if (value.Unknown >= 0 || value.Alternatives is not { Length: > 0 } alternatives) return -1;
        int length = -1;
        foreach (int id in alternatives)
        {
            var term = summary.Terms[id];
            int current = term.Kind == TermKind.Null ? 0 : term.Kind == TermKind.TypeArray ? (int)term.Number : -1;
            if (current < 0 || length >= 0 && current != length) return -1;
            length = current;
        }
        return length;
    }

    private bool ApplyActivationSite(ReflectionOp op, SummaryValue target, SummaryValue flags, int arguments,
        bool directDefault, out SummaryValue remainingFlags)
    {
        bool unknown = !OnlyIntegerValues(flags) || flags.Integers.Count == 0;
        remainingFlags = new SummaryValue { Unknown = unknown };
        var choices = new List<long>(flags.Integers);
        if (unknown) choices.Add(ReflectionApis.Everything | ReflectionApis.CreateInstance | ReflectionApis.OptionalParamBinding);
        foreach (long original in choices)
        {
            int choice = (int)original;
            if (op == ReflectionOp.InvokeMember)
            {
                if ((choice & ReflectionApis.CreateInstance) == 0)
                {
                    remainingFlags.Integers.Add(choice);
                    continue;
                }
                if ((choice & (ReflectionApis.Public | ReflectionApis.NonPublic)) == 0) choice |= ReflectionApis.Public;
                if ((choice & (ReflectionApis.Instance | ReflectionApis.Static)) == 0) choice |= ReflectionApis.Instance | ReflectionApis.Static;
            }
            else if ((choice & 0xff) == 0) choice |= ReflectionApis.DefaultCreateInstance;
            foreach (var reference in target.Types)
                if (IsSymbolic(reference))
                    Project(reference, directDefault ? ProjectionKind.DefaultActivationConstructor : ProjectionKind.ActivationConstructors,
                        choice, arguments);
                else ApplyActivationOwner(reference, choice, arguments, directDefault,
                    target.ConstructedOwners?.Contains(Resolve(reference)!) == true);
        }
        if (target.HasUnknownOwner) _summaryUnknown++;
        return op != ReflectionOp.InvokeMember || !unknown && remainingFlags.Integers.Count == 0;
    }

    private void ApplyActivationOwner(TypeReference reference, int flags, int arguments, bool directDefault, bool constructed)
    {
        if (reference is TypeSpecification and not GenericInstanceType || Resolve(reference) is not { } type) return;
        MarkSignatureType(reference);
        if (type.HasGenericParameters && reference is not GenericInstanceType && !constructed) return;
        if (type.IsValueType) MarkType(reference);
        bool publicValueDefault = type.IsValueType && (flags & ReflectionApis.PublicInstance) == ReflectionApis.PublicInstance;
        bool Visible(MethodDefinition method) =>
            (flags & (method.IsPublic ? ReflectionApis.Public : ReflectionApis.NonPublic)) != 0;
        var reader = GetReflectionSummarizer(type.Module).Reader;
        MethodDefinition? bare = null;
        if (arguments <= 0)
        {
            var handle = RawConstructor.LastBareDefault(reader,
                MetadataTokens.TypeDefinitionHandle((int)type.MetadataToken.RID)).Handle;
            if (!handle.IsNil) bare = (MethodDefinition)type.Module.LookupToken(MetadataTokens.GetToken(handle));
        }
        if (directDefault || arguments == 0 && publicValueDefault)
        {
            if (bare is not null)
            {
                if (Visible(bare)) MarkReflectionCandidate(bare);
                else if (type.IsValueType) KeepMethodSignature(bare);
            }
            return;
        }
        int zeroMatches = 0;
        foreach (var method in type.Methods)
        {
            if (!IsRuntimeCtor(method) || method.HasGenericParameters) continue;
            if (method.IsStatic)
            {
                if ((flags & ReflectionApis.Static) != 0 && Visible(method))
                {
                    KeepMethodSignature(method, keepInitializerRow: true);
                    if (!method.HasParameters) zeroMatches++;
                }
                continue;
            }
            if ((flags & ReflectionApis.Instance) == 0) continue;
            Spend();
            int count = method.Parameters.Count;
            if (!Visible(method)) continue;
            if (count == 0) zeroMatches++;
            var tail = count == 0 ? null : method.Parameters[count - 1].ParameterType as ArrayType;
            var match = ReflectionContracts.MatchActivationArguments(reader,
                MetadataTokens.MethodDefinitionHandle((int)method.MetadataToken.RID),
                count, tail?.IsVector == true, arguments, flags, out bool paramArray, out bool needsMissing);
            if (match == ActivationMatch.None) continue;
            if (match == ActivationMatch.Declaration)
            {
                KeepMethodSignature(method);
                continue;
            }
            MarkReflectionCandidate(method);
            if (paramArray)
            {
                NoteArrayElement(tail!.ElementType);
                QueueDemand(tail.ElementType, Demand.Boxed);
            }
            if (needsMissing && _resolver.FindDefinition("System.Reflection.Missing") is { } missing) MarkType(missing);
        }
        // A single zero-formal match, including a .cctor, can invoke the bare instance
        // constructor even when its visibility differs from the lookup.
        if (zeroMatches == 1 && bare is not null)
            MarkReflectionCandidate(bare);
    }

    private void MarkReflectionCandidate(MethodDefinition method)
    {
        if (IsRuntimeCtor(method) && method.CallingConvention == MethodCallingConvention.VarArg)
            KeepMethodSignature(method);
        else
        {
            MarkMethod(method);
            NoteReflectionInvokeBoxes(method);
        }
    }

    private string? DefaultMemberName(TypeDefinition type)
    {
        foreach (var owner in Ancestors(type))
            foreach (var attribute in owner.CustomAttributes)
            {
                Spend();
                if (attribute.AttributeType.FullName != "System.Reflection.DefaultMemberAttribute") continue;
                try
                {
                    if (attribute.ConstructorArguments.Count > 0 && attribute.ConstructorArguments[0].Value is string name)
                        return name;
                }
                catch (AssemblyResolutionException)
                {
                    // An unreadable name admits every kind conservatively.
                    return "*";
                }
            }
        return null;
    }

    private static bool MatchesNestedFlags(bool isPublic, SummaryValue flags) => flags.Unknown || flags.Integers.Count != 1
        || (flags.Integers[0] & (isPublic ? ReflectionApis.Public : ReflectionApis.NonPublic)) != 0;

    private static SummaryValue ConstructionFlags(SummaryValue flags)
    {
        var normalized = new SummaryValue { Unknown = flags.Unknown };
        foreach (long original in flags.Integers)
            normalized.Integers.Add((original & 0xFF) == 0 ? original | ReflectionApis.DefaultCreateInstance : original);
        return normalized;
    }

    private static int InitializerVisibility(ReflectionOp op, SummaryValue flags, SummaryValue names)
    {
        const int visibility = ReflectionApis.Public | ReflectionApis.NonPublic;
        if (op == ReflectionOp.TypeInitializer) return visibility;
        if (op is ReflectionOp.GetMember or ReflectionOp.InvokeMember && !names.Unknown
            && names.Strings.Count != 0 && !names.Strings.Any(name =>
            string.Equals(name, ".cctor", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith('*') && ".cctor".StartsWith(name[..^1], StringComparison.OrdinalIgnoreCase))) return 0;
        if (flags.Unknown || flags.Integers.Count == 0) return visibility;
        int result = 0;
        foreach (long flag in flags.Integers)
            if ((flag & ReflectionApis.Static) != 0) result |= (int)flag & visibility;
        return result;
    }

    private static bool MatchesNamedBindingStorage(bool isStatic, SummaryValue flags) => flags.Unknown
        || flags.Integers.Count == 0 || flags.Integers.Any(value => ((value & ReflectionApis.Static) != 0) == isStatic);

    private static bool MayNameConstructor(SummaryValue names) => names.Unknown || names.Strings.Count == 0
        || names.Strings.Any(name => string.Equals(name, ".ctor", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, ".cctor", StringComparison.OrdinalIgnoreCase));

    private static bool MaySelectConstructor(SummaryValue names) => MayNameConstructor(names)
        || names.Strings.Any(name => name.EndsWith('*') && (".ctor".StartsWith(name[..^1], StringComparison.OrdinalIgnoreCase)
            || ".cctor".StartsWith(name[..^1], StringComparison.OrdinalIgnoreCase)));

    private static bool MayNameInstanceConstructor(SummaryValue? names) => names is null || names.Unknown
        || names.Strings.Count == 0 || names.Strings.Any(name => string.Equals(name, ".ctor", StringComparison.OrdinalIgnoreCase));

    private static SummaryValue InvokeMemberFlags(SummaryValue flags)
    {
        var normalized = new SummaryValue { Unknown = flags.Unknown };
        foreach (long original in flags.Integers)
        {
            long value = original;
            if ((value & (ReflectionApis.Public | ReflectionApis.NonPublic)) == 0) value |= ReflectionApis.Public;
            if ((value & (ReflectionApis.Instance | ReflectionApis.Static)) == 0) value |= ReflectionApis.Instance | ReflectionApis.Static;
            normalized.Integers.Add(value);
        }
        return normalized;
    }

    private static bool MayCreateInstance(SummaryValue flags) => flags.Unknown || flags.Integers.Count == 0
        || flags.Integers.Any(value => (value & 0x200) != 0);

    /// <summary>The bodies generated code may call among the members a lookup selects on a type
    /// that only the caller's instantiation names.</summary>
    private static Demand CalleeDemand(LookupMemberKind? kind) => kind switch
    {
        LookupMemberKind.Method => Demand.MethodBodies,
        LookupMemberKind.Constructor => Demand.Ctors,
        LookupMemberKind.Property or LookupMemberKind.Event => Demand.AccessorBodies,
        LookupMemberKind.Field => Demand.FieldRead,
        LookupMemberKind.NestedType => Demand.Metadata,
        _ => Demand.MethodBodies | Demand.Ctors | Demand.AccessorBodies | Demand.FieldRead,
    };

    private static Demand DemandFor(ReflectionApi api, SummaryValue? flags = null, SummaryValue? names = null)
    {
        if (api.Op == ReflectionOp.CreateDelegateNamed)
            return Demand.MethodBodies | (MayNameInstanceConstructor(names) ? Demand.Ctors : Demand.None);
        if (api.Op == ReflectionOp.InvokeMember)
        {
            // Admission's named selection includes every member kind; construction
            // additionally ignores the name when CreateInstance can be present.
            var result = Demand.MethodBodies | Demand.AccessorBodies | Demand.FieldRead;
            if (flags is null || MayCreateInstance(flags) || names is null || names.Unknown || names.Strings.Count == 0
                || names.Strings.Any(name => string.Equals(name, ".ctor", StringComparison.OrdinalIgnoreCase) || name.EndsWith('*')
                    && ".ctor".StartsWith(name[..^1], StringComparison.OrdinalIgnoreCase))) result |= Demand.Ctors;
            return result;
        }
        if (api.Op == ReflectionOp.RuntimeTypeDefaultCtor)
            return flags is null || flags.Unknown || flags.Integers.Count == 0
                || flags.Integers.Any(value => (value & ReflectionApis.NonPublic) != 0)
                ? Demand.DefaultCtorAnyVisibility : Demand.DefaultCtor;
        return api.Op is ReflectionOp.ActivatorCreateGeneric or ReflectionOp.RuntimeTypeCreateInstanceOfT
            or ReflectionOp.RuntimeTypeDefaultStructCtor ? Demand.DefaultCtor
            : api.Op == ReflectionOp.FieldGet ? Demand.FieldRead
            : api.Op == ReflectionOp.FieldSet ? Demand.Runtime
            : api.Kind == ReflectionOpKind.Construct || api.Op == ReflectionOp.CtorInvoke ? Demand.Ctors
            : api.Op is ReflectionOp.PropertyGet or ReflectionOp.PropertySet or ReflectionOp.EventAdd or ReflectionOp.EventRemove
                ? Demand.AccessorBodies : Demand.MethodBodies;
    }

    private void ApplyReflectedMember(IMemberDefinition member, bool executes, ReflectionApi api)
    {
        if (api.Kind is ReflectionOpKind.Lookup or ReflectionOpKind.Enumerate
            && member is not TypeDefinition && member.DeclaringType is { } owner)
            NoteCopiedListedOwner(owner);
        switch (member)
        {
            case MethodDefinition method:
                if (executes)
                {
                    MarkMethod(method);
                    NoteReflectionInvokeBoxes(method);
                }
                else KeepMethodSignature(method, keepInitializerRow: true);
                break;
            case FieldDefinition field:
                if (executes)
                {
                    MarkField(field);
                    if (api.Op != ReflectionOp.FieldSet) QueueDemand(field.FieldType, Demand.Boxed);
                }
                else { Require(field.DeclaringType, TypeState.Metadata); _fields.Add(field); MarkSignatureType(field.FieldType); }
                break;
            case PropertyDefinition property:
                if (executes) MarkProperty(property, true, true);
                else KeepPropertySignature(property);
                break;
            case EventDefinition item:
                if (executes) MarkEvent(item); else KeepEventSignature(item);
                break;
            case TypeDefinition type: Require(type, TypeState.Metadata); break;
        }
    }
}

internal sealed partial class AssemblyDiet
{
    private void KeepReflectionBox(TypeReference reference)
    {
        if (reference is GenericParameter parameter) { AddDemand(parameter, Demand.Boxed); return; }
        if (reference is ByReferenceType byReference) { QueueDemand(byReference.ElementType, Demand.Boxed); return; }
        if (reference is GenericInstanceType nullable && nullable.ElementType.FullName == "System.Nullable`1"
            && nullable.GenericArguments.Count == 1)
        {
            QueueDemand(nullable.GenericArguments[0], Demand.Boxed);
            return;
        }
        if (reference is PointerType)
        {
            foreach (var assembly in _assemblies)
                if (assembly.Assembly.MainModule.GetType("System.Reflection.Pointer") is { } pointer) MarkType(pointer);
            return;
        }
        if (Resolve(reference) is { IsValueType: true } type
            && !HasAttribute(type, "System.Runtime.CompilerServices.IsByRefLikeAttribute"))
        {
            NoteAttributeAllocation(reference);
            MarkType(reference);
        }
    }

    private void NoteReflectionInvokeBoxes(MethodDefinition method)
    {
        if (!method.IsConstructor) NoteGenericLevels(method.DeclaringType, _reflectedGenerics, _genericArrayOwners);
        // A call that reflection makes boxes the same values as a call in IL.
        NoteImplicitDispatchOperation(method);
        QueueDemand(method.ReturnType, Demand.Boxed);
        foreach (var parameter in method.Parameters)
            if (parameter.ParameterType is ByReferenceType) QueueDemand(parameter.ParameterType, Demand.Boxed);
    }

    private bool _delegateInvokeBoxesUsed;
    private readonly List<TypeDefinition> _runtimeDelegates = new();
    private readonly HashSet<TypeDefinition> _delegateInvokeBoxes = new();

    private void NoteDelegateInvokeCapability(MethodReference target)
    {
        if (_delegateInvokeBoxesUsed || ClassifyReflectionTarget(target) is not { } api) return;
        if (api.Op != ReflectionOp.DynamicInvoke && !ReflectionRoutes.RunsReflectedMethod(api.Op)
            && !ReflectionRoutes.BindsReflectedMethod(api.Op)) return;
        CheckMutable();
        Spend();
        _delegateInvokeBoxesUsed = true;
        // Invocation capabilities consume every allocated delegate's Invoke signature,
        // including when the reflected receiver is unknown.
        foreach (var type in _runtimeDelegates) NoteDelegateInvokeBoxes(type);
    }

    private void NoteDelegateInvokeBoxes(TypeDefinition type)
    {
        CheckMutable();
        if (!_delegateInvokeBoxes.Add(type)) return;
        Spend();
        foreach (var method in type.Methods)
        {
            Spend();
            if (method.Name == "Invoke") NoteReflectionInvokeBoxes(method);
        }
    }

    private readonly List<TypeReference> _arrayElements = new();
    private readonly HashSet<string> _arrayElementKeys = new(StringComparer.Ordinal);
    private bool _boxesArrayElements, _boxesMetadataValues;
    private readonly HashSet<TypeDefinition> _reflectedGenerics = new(), _genericArrayOwners = new();

    // Reflection can run a method of a generic type for an argument known only at run time.
    // Then new T[n] in that type, a base or an override is a runtime array factory.
    private void NoteGenericLevels(TypeDefinition type, HashSet<TypeDefinition> levels, HashSet<TypeDefinition> others)
    {
        foreach (var level in Ancestors(type))
            if (level.HasGenericParameters && levels.Add(level) && others.Contains(level)) NoteMetadataValueBoxes();
    }

    private void NoteMetadataValueBoxes()
    {
        if (_boxesMetadataValues) return;
        _boxesMetadataValues = true;
        foreach (var type in _observedCopiedLayouts) ApplyConservativeValueDispatch(type);
        foreach (var assembly in _assemblies)
            foreach (var type in AllTypes(assembly.Assembly.MainModule.Types))
            {
                Spend();
                if (Node(type) is { State: not TypeState.None }) ApplyConservativeValueDispatch(type);
            }
    }

    private void NoteArrayElement(TypeReference element)
    {
        if (!_arrayElementKeys.Add(ArgumentKey(element))) return;
        _arrayElements.Add(element);
        if (_boxesArrayElements) QueueDemand(element, Demand.Boxed);
    }

    private void ApplyConservativeValueDispatch(TypeDefinition type)
    {
        if (UsesReachedCopyTraversal(type) && CopiedRuntimeOwnedType(type)) return;
        // Runtime array factories and handle boxes can select emitted layouts that
        // have no executable type token. Only boxable value payloads participate.
        if (_boxesMetadataValues && type.IsValueType
            && !HasAttribute(type, "System.Runtime.CompilerServices.IsByRefLikeAttribute"))
            QueueDemand(type, Demand.Boxed);
    }

    private void NoteImplicitDispatchOperation(MethodReference target)
    {
        bool boxedBefore = _boxesArrayElements;
        if (target.DeclaringType.FullName == "System.Array")
        {
            if (target is not GenericInstanceMethod && target.Name is "IndexOf" or "LastIndexOf")
                _boxesArrayElements = true;
            // The runtime's shared collection wrapper boxes the elements of a factory's array.
            if (target.Name is "CreateInstance" or "CreateInstanceFromArrayType") NoteMetadataValueBoxes();
        }
        else if (target.DeclaringType.FullName is "System.Collections.IStructuralComparable"
            or "System.Collections.IStructuralEquatable")
            _boxesArrayElements = true;
        if (target.DeclaringType.FullName == "System.Runtime.CompilerServices.RuntimeHelpers"
            && target.Name == "Box" && target.Parameters.Count == 2) NoteMetadataValueBoxes();
        if (!boxedBefore && _boxesArrayElements)
            foreach (var element in _arrayElements) QueueDemand(element, Demand.Boxed);
    }
}
