using System.Reflection.Metadata;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

internal sealed partial class Compilation
{
    private readonly HashSet<TypeDesc> _arraySearchSeenTypes = new();
    private readonly HashSet<ClassInfo> _arraySearchCandidateClasses = new();
    private IReadOnlyList<TypeDesc> _arraySearchSelectedTypes = Array.Empty<TypeDesc>();
    private int _arraySearchCandidateVersion;
    private int _arraySearchSelectedVersion = -1;
    private int _arraySearchArrayTypesScanned;
    private int _arraySearchMdTypesScanned;
    private int _arraySearchAllocatedTypesScanned;
    private readonly HashSet<ClassInfo> _arraySearchWalkedClasses = new();
    private readonly Dictionary<ClassInfo, int> _arraySearchSignatureClasses = new();
    private bool _arraySearchRuntimeFactoryUsed;
    private bool _unknownArrayFactoryElement;
    private readonly HashSet<ClassInfo> _arrayFactoryElements = new();
    private bool _runtimeHandleBoxUsed;
    private bool _structuralArrayDispatchUsed;
    private bool _arrayGetValueUsed;
    private bool _unknownArraySearchReceiver;
    private bool _sharedArraySearchUsed;
    private readonly HashSet<TypeDesc> _finiteArraySearchElements = new();
    // GetValue on an array of an element type unknown here can box any emitted layout.
    private bool BoxesUnknownElements =>
        (_arrayGetValueUsed || _structuralArrayDispatchUsed) && _unknownArrayFactoryElement;
    private bool BoxesRuntimeLayouts => _runtimeHandleBoxUsed || BoxesUnknownElements
        || _structuralArrayDispatchUsed && _arraySearchRuntimeFactoryUsed;
    private bool SearchesUnknownElements =>
        _unknownArraySearchReceiver || _sharedArraySearchUsed && _unknownArrayFactoryElement;
    internal bool NeedsRuntimeArrayLayoutClosure =>
        SearchesUnknownElements || BoxesRuntimeLayouts || (_runtimeArrayInitialize && _arraySearchRuntimeFactoryUsed);

    // A search without a call site (a replayed body) has no receiver to constrain.
    private void NoteNonGenericArraySearch(MethodInfo? method, int offset)
    {
        _nonGenericArrayEqualityDispatched = true;
        // The shared array wrapper compares GetValue boxes, whose types the program
        // names unless a factory over an unknown type made the array.
        if (method is not null && method.DeclaringClass == MdArrayInterfaces?.Wrapper)
        {
            _sharedArraySearchUsed = _arrayGetValueUsed = true;
            NoteObjectEqualityDispatch();
            return;
        }
        if (_unknownArraySearchReceiver)
            return;
        if (method is not null && method.Module.ReflectionSummaries.TryGetValue(method.Handle, out var summary))
            foreach (var site in summary.ArraySearchSites)
                if (site.Offset == offset && site.Types.IsKnown)
                {
                    var elements = new List<TypeDesc>();
                    foreach (int id in site.Types.Alternatives!)
                    {
                        var term = summary.Terms[id];
                        if (term.Kind != TermKind.ArrayOf || term.Children.Length != 1)
                            break;
                        var child = summary.ValueOf(term.Children[0]);
                        if (!child.IsKnown || child.Count != 1)
                            break;
                        var elementTerm = summary.Terms[child.Alternatives![0]];
                        if (elementTerm.Kind != TermKind.TypeToken)
                            break;
                        var element = ResolveTypeTokenForScan(method.Module,
                            SRME.EntityHandle(elementTerm.Token), method.Context);
                        if (element is null || ContainsGenericVar(element) || ContainsCanonAny(element)
                            || ContainsCanonPlaceholder(element))
                            break;
                        // Reference arrays may contain boxes whose runtime types the
                        // local array identity does not constrain.
                        bool value = element.Kind == TypeKind.Primitive
                            ? element.Primitive is not (PrimitiveTypeCode.Object or PrimitiveTypeCode.String
                                or PrimitiveTypeCode.Void)
                            : element.Kind == TypeKind.Class && EnsureShape(element.Class!).IsValueType;
                        if (!value)
                            break;
                        elements.Add(element);
                    }
                    if (elements.Count == site.Types.Count)
                    {
                        foreach (var element in elements)
                            if (element.Kind == TypeKind.Class)
                                _finiteArraySearchElements.Add(element);
                        return;
                    }
                    break;
                }
        _unknownArraySearchReceiver = true;
    }

    private IReadOnlyList<TypeDesc> ArraySearchEqualityElements()
    {
        if (SearchesUnknownElements)
            return SelectedArraySearchElements();
        var elements = _finiteArraySearchElements.ToList();
        elements.Sort((left, right) => ClassInfo.CompareByOrder(left.Class!, right.Class!));
        return elements;
    }

    internal void AddConservativeArraySearchType(TypeDesc? type)
    {
        if (type is null || !_arraySearchSeenTypes.Add(type)
            || ContainsCanonPlaceholder(type) || ContainsGenericVar(type) || ContainsCanonAny(type))
            return;
        if (type.Kind == TypeKind.Class && type.Class is { } cls)
        {
            // A program cannot name the types of the compiler's static data.
            if (cls.Context.TypeArgs.Length != cls.GenericArity
                || cls.Name.StartsWith("__StaticArrayInitTypeSize=", StringComparison.Ordinal))
                return;
            if (_arraySearchCandidateClasses.Add(cls))
                _arraySearchCandidateVersion++;
            foreach (var argument in cls.Context.TypeArgs)
                AddConservativeArraySearchType(argument);
        }
        else if (type.Element is { } element)
            AddConservativeArraySearchType(element);
    }

    internal void AddConservativeArraySearchLayouts(IEnumerable<ClassInfo> emitted)
    {
        if (!NeedsRuntimeArrayLayoutClosure
            || (!_arraySearchRuntimeFactoryUsed && !_runtimeHandleBoxUsed))
            return;
        // Runtime factories can select emitted metadata, not every held definition. The
        // emitter also emits the types that a base, a type argument or the signature of a
        // delegate names.
        var walk = new Queue<TypeDesc>(emitted.Select(TypeDesc.MakeClass));
        while (walk.TryDequeue(out var type))
        {
            while (type.Element is { } element)
                type = element;
            if (type is not { Kind: TypeKind.Class, Class: { } cls } || !_arraySearchWalkedClasses.Add(cls))
                continue;
            AddConservativeArraySearchType(type);
            foreach (var argument in cls.Context.TypeArgs)
                walk.Enqueue(argument);
            if (EnsureShape(cls).BaseClass is { } ancestor)
                walk.Enqueue(TypeDesc.MakeClass(ancestor));
            // Each signature of a delegate that nests itself names a new one, without end.
            // Stop after two in a row, as many as the emitter follows from a type.
            int signatures = _arraySearchSignatureClasses.GetValueOrDefault(cls);
            if (!cls.IsDelegate || signatures == 2)
                continue;
            int known = Classes.Count;
            if (cls.EnsureMembers().Methods.FirstOrDefault(m => m.Name == "Invoke") is { } invoke)
                foreach (var named in invoke.Signature.ParameterTypes.Append(invoke.Signature.ReturnType))
                    walk.Enqueue(named);
            for (; known < Classes.Count; known++)
                _arraySearchSignatureClasses[Classes[known]] = signatures + 1;
        }
    }

    private void CollectConservativeArraySearchTypes()
    {
        if (_arraySearchArrayTypesScanned != ArrayElementTypes.Count)
        {
            _arraySearchArrayTypesScanned = ArrayElementTypes.Count;
            foreach (var element in ArrayElementTypes.Values.ToList())
                AddConservativeArraySearchType(element);
        }
        if (_arraySearchMdTypesScanned != MdArrayTypes.Count)
        {
            _arraySearchMdTypesScanned = MdArrayTypes.Count;
            foreach (var type in MdArrayTypes.Values.ToList())
                AddConservativeArraySearchType(type.Element);
        }
        if (_arraySearchAllocatedTypesScanned != _allocatedRefTypes.Count)
        {
            _arraySearchAllocatedTypesScanned = _allocatedRefTypes.Count;
            foreach (var cls in _allocatedRefTypes.ToList())
                AddConservativeArraySearchType(TypeDesc.MakeClass(cls));
        }
    }

    private bool IsBoxableArrayElement(ClassInfo cls) =>
        EnsureShape(cls) is { IsValueType: true, IsByRefLike: false }
        && cls.Context.TypeArgs.Length == cls.GenericArity
        && !ContainsCanonPlaceholder(cls) && !ContainsGenericVar(cls)
        && !cls.Context.TypeArgs.Any(ContainsCanonAny);

    internal IReadOnlyList<TypeDesc> SelectedArraySearchElements()
    {
        CollectConservativeArraySearchTypes();
        if (_arraySearchSelectedVersion == _arraySearchCandidateVersion)
            return _arraySearchSelectedTypes;
        var selected = new List<TypeDesc>();
        foreach (var cls in _arraySearchCandidateClasses.ToList())
            if (IsBoxableArrayElement(cls))
                selected.Add(TypeDesc.MakeClass(cls));
        selected.Sort((left, right) => ClassInfo.CompareByOrder(left.Class!, right.Class!));
        _arraySearchSelectedTypes = selected;
        _arraySearchSelectedVersion = _arraySearchCandidateVersion;
        return _arraySearchSelectedTypes;
    }

    private IReadOnlyList<TypeDesc> SelectedRuntimeLayoutBoxes() =>
        BoxesRuntimeLayouts ? SelectedArraySearchElements() : Array.Empty<TypeDesc>();

    internal void NoteArraySearchRuntimeFactory(TypeDesc? element)
    {
        _arraySearchRuntimeFactoryUsed = true;
        AddConservativeArraySearchType(element);
        // A factory with an exact typeof operand cannot box unrelated layouts
        // through GetValue. A dynamic Type can still select any emitted layout.
        if (element is null || ContainsGenericVar(element) || ContainsCanonPlaceholder(element)
            || ContainsCanonAny(element))
            _unknownArrayFactoryElement = true;
        else if ((NullableUnderlying(element) ?? element) is { Kind: TypeKind.Class, Class: { } cls })
            _arrayFactoryElements.Add(cls);
    }

    internal void NoteRuntimeHandleBox() => _runtimeHandleBoxUsed = true;
}
