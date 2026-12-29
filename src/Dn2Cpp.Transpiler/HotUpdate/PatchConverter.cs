using System.Reflection.Metadata;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

/// <summary>Both the CLI and the optional AOT converter bake concrete
/// methods with the same signature, operand and control-flow checks.
/// See docs/BPI-FORMAT.md for the conversion surface.</summary>
internal static partial class PatchConverter
{
    /// <summary>Operand-kind hint values baked into arithmetic/comparison/
    /// conversion/branch instructions (docs/BPI-FORMAT.md "Operand-kind
    /// hints"): the abstract eval-stack type decided by the converter, so the
    /// interpreter never infers operand types at run time. Signedness is not
    /// part of the hint — the opcode itself (.un forms, conv.u*) carries it.</summary>
    private enum SlotKind : uint
    {
        I32 = 0,
        I64 = 1,
        F32 = 2,
        F64 = 3,
        Ref = 4,
        I = 5, // native int: a sign-extended pointer-width integer
        Ptr = 6, // managed pointer: register form only, never a baked hint
        Struct = 7, // a value type in a private box: register form only
    }

    /// <summary>Storage kinds of arguments, locals, fields and array elements,
    /// baked into the canonical
    /// `newarr`/`ldelem`/`stelem` instructions (docs/BPI-FORMAT.md): the
    /// element's byte width, signedness for sub-int32 loads, and the array
    /// representation the interpreter accesses (i4 = the int32 array layout,
    /// ref = the reference array layout, everything else the packed
    /// element-sized layout — the same representations the AOT lane
    /// allocates, so arrays flow across the boundary without conversion).</summary>
    private enum ElemKind : uint
    {
        I1 = 0,
        U1 = 1,
        I2 = 2,
        U2 = 3,
        I4 = 4,
        I8 = 5,
        R4 = 6,
        R8 = 7,
        Ref = 8,
        I = 9,
        Ptr = 10, // an argument, local or return only, never baked
        Struct = 11, // a value type, held as a reference to a box the slot owns
    }

    /// <summary>The frame shape of one baked method: the slot types of its
    /// arguments and locals plus the LocalSigTable EntityRefs (args then
    /// locals) and the return type (null = void).</summary>
    private sealed class FrameShape
    {
        public required SlotType[] Args;
        public required SlotType[] Locals;
        public required uint[] SlotRefs;
        public required SlotType? Return;
    }

    /// <summary>A resolved external call target: its import index plus the
    /// shape the caller's stack simulation needs.</summary>
    private sealed class ImportCall
    {
        public required uint ImportIdx;
        public required bool IsInstance;
        public required bool IsConstrained;
        public required SlotType[] Args;
        public required SlotType? Return;
        public required bool ConstructsValue;
    }

    /// <summary>One exception region normalized to instruction-index ranges
    /// (half-open), kept in metadata order — ECMA-335 orders the table
    /// innermost-first, which is the order the interpreter's linear EH scan
    /// relies on. Kind values match the EHTable encoding (0=catch / 1=filter /
    /// 2=finally / 3=fault).</summary>
    private sealed class EHRegion
    {
        public required uint Kind;
        public required uint TryStart;
        public required uint TryEnd;
        public required uint HandlerStart;
        public required uint HandlerEnd;
        public required uint FilterStart;
        public required uint CatchTypeRef;
        public bool IsCatchHandler => Kind is 0u or 1u;
    }

    // EntityRef encodings (docs/BPI-FORMAT.md "Tagged reference EntityRef").
    private static uint PrimRef(PrimitiveTypeCode code) => (2u << 30) | (uint)code;
    private static uint ImportRef(uint importIdx) => (1u << 30) | importIdx;

    /// <summary>TypeRecord.flags interp-specific bit: the type has a static
    /// constructor, baked as the FIRST entry of its MethodTable run
    /// (docs/BPI-FORMAT.md "TypeTable") so the runtime's lazy-cctor guard
    /// finds it without a load-time name scan.</summary>
    private const uint TypeFlagHasCctor = 0x80000000u;

    /// <summary>One baked patch field: its FieldTable index (the PatchEntity
    /// ld/st operand), the declaring TypeTable index (the instruction's `b`
    /// operand — the runtime cctor-guard anchor for statics), its staticness,
    /// and the field's slot type for the caller's stack simulation.</summary>
    private sealed class PatchField
    {
        public required uint FieldIdx;
        public required uint TypeIdx;
        public required bool IsStatic;
        public required SlotType Type;
    }

    /// <summary>Header flag bit0 (docs/BPI-FORMAT.md "Header"): the CodeSection
    /// carries the register code format (mirrors DN2CPP_BPI_FLAG_REGCODE).</summary>
    private const uint BpiFlagRegCode = 0x1u;

    public static int Run(string patchDll, IReadOnlyList<string> references, string baseAbiPath, string outDir, uint patchVersion = 0, bool regCode = false)
    {
        if (!File.Exists(patchDll))
        {
            Console.Error.WriteLine($"error: patch assembly not found: {patchDll}");
            return 1;
        }
        if (string.IsNullOrEmpty(baseAbiPath) || !File.Exists(baseAbiPath))
        {
            Console.Error.WriteLine($"error: --emit-patch requires --base-abi <base-abi.json> (a --hotupdate-base build's sidecar): {baseAbiPath}");
            return 1;
        }

        try
        {
            string manifestJson = File.ReadAllText(baseAbiPath);
            RequireManifestVersion(manifestJson);
            ulong baseHash = ReadManifestHash(manifestJson);
            var baseVtables = ReadManifestVtables(manifestJson);
            var baseInterfaces = ReadManifestInterfaces(manifestJson);
            var baseInstantiations = ReadManifestInstantiations(manifestJson);
            var baseDefaultRefs = ReadManifestDefaultRefs(manifestJson);

            var paths = new List<string> { patchDll };
            paths.AddRange(references);
            // Before anything is loaded: a shim in the -r set that the base image
            // does not carry is refused here, naming the shim. Loading it first is
            // what makes that mistake unreadable.
            CheckDefaultRefSymmetry(paths, baseDefaultRefs);
            // A closed generic instantiation of a base-image type resolves to its
            // mangled registry name against the manifest — the converter never
            // loads the base, so a base-image generic type is bound by name like
            // any external reference type (docs/BPI-FORMAT.md "instantiations").
            // The resolver must be live before Build() decodes patch signatures.
            // ConvertingPatch: the patch model must keep every branch arm — the
            // typeof fold could otherwise prune a call the interpreted patch body
            // still takes at run time.
            // SharedGenerics off: the converter emits no C++ — its model feeds the
            // BPI writer — but sharing flips ClassInfo.ShareStructLayout, and the
            // mangled names baked into the patch image must not change.
            // DefaultRefDir unset, and that is a decision rather than an accident: the
            // patch's model must be a copy of the base build's -r set, so the load set
            // here is exactly what the caller passed. Injecting a shipped shim would let
            // a patch name resolve against a class that was never in the base image, and
            // the baked import would then bind against nothing at load time.
            //
            // The BASE build does inject, so the two load sets are asymmetric by exactly
            // the shims its trigger assemblies pulled in. That direction is inert: a patch
            // reaches the base only through name-based imports and never re-lowers a base
            // body, so an injected-but-unreached shim emits no type and moves neither the
            // ABI hash nor the BPI. The reverse direction is not, and
            // CheckDefaultRefSymmetry rejects it above against the sidecar's record.
            var compilation = Compilation.Create(paths, new TranspileOptions
            {
                ExternalGenericResolver = (openDef, args) => ResolveExternalGeneric(baseInstantiations, openDef.ExternalName!, args),
                ConvertingPatch = true,
                SharedGenerics = false,
            });

            var w = new BpiWriter();
            byte[] blob = Bake(compilation, w, baseVtables, baseInterfaces, baseHash, patchVersion, regCode, false);
            Directory.CreateDirectory(outDir);
            string fileName = Path.GetFileName(patchDll);
            int dot = fileName.LastIndexOf('.');
            string baseName = dot > 0 ? fileName.Substring(0, dot) : fileName;
            string outPath = Path.Combine(outDir, baseName + ".bpi");
            File.WriteAllBytes(outPath, blob);
            Console.WriteLine($"dn2cpp --emit-patch: {w.TypeCount} types, {w.MethodCount} methods, {w.ImportCount} imports, {blob.Length} bytes, patchVersion {patchVersion} -> {outPath}");
            return 0;
        }
        catch (NotSupportedException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 2;
        }
    }

    private static byte[] Bake(Compilation compilation, BpiWriter w,
        Dictionary<string, List<string>> baseVtables, Dictionary<string, List<string>> baseInterfaces,
        ulong baseHash, uint patchVersion, bool regCode, bool retained)
    {
        // Import dedupe: type imports by FullName; method imports by
        // declaring type + name + staticness + sigShape; field imports by
        // declaring type + name.
        var typeImports = new Dictionary<string, uint>(StringComparer.Ordinal);
        var methodImports = new Dictionary<string, uint>(StringComparer.Ordinal);
        var fieldImports = new Dictionary<string, uint>(StringComparer.Ordinal);
        uint entryMethodIdx = 0xFFFFFFFFu;
        compilation.StackPatchCode = !regCode;
        var live = w.Runtime?.Live;

        // Pass 1: fence every baked type/method and assign its
        // TypeTable/MethodTable index up front, so bodies can reference
        // forward (an intra-patch call operand is a method-table index; a
        // patch-typed slot reference is a type-table index). A `.cctor`
        // goes FIRST in its type's run (the has-cctor TypeRecord flag
        // points the runtime's lazy guard at MethodTable[methodStart]) and
        // is baked whenever it has a body — lazy initialization must run
        // even when no reachability edge reaches the initializer itself.
        var collected = new List<(ClassInfo Class, List<MethodInfo> Baked, bool HasCctor)>();
        // Per patch type: the base-image interfaces it implements, each with
        // the (slot, interpreted implementing method) pairs. Computed here so
        // FenceType can exempt interface-implementation methods from the
        // new-virtual-slot fence, and pass 2 can bake the ItfDesc run.
        var itfImplsByType = new Dictionary<ClassInfo, List<(string ItfName, List<(uint Slot, MethodInfo Impl)> Slots)>>();
        // Snapshot. Reading a specialization's .Methods decodes it, decoding instantiates
        // the generics its signatures name, and those are appended to Classes — which is
        // the list being walked. The emit-patch flow never goes through
        // CppEmitter.ComputeEmitted, so nothing has decoded the app module's
        // specializations before this point; here is where it would first happen.
        foreach (var c in compilation.Classes.ToList())
        {
            if (c.Module != compilation.AppModule)
                continue;
            // A patch may implement a base-image interface, but declaring one
            // in the patch is not supported — its slots are frozen in no base
            // ABI, so nothing anchors its dispatch. Reject here (a fields-only
            // or all-abstract interface would otherwise skip the collect
            // below and dodge FenceType).
            if (c.IsInterface)
                throw new NotSupportedException($"emit-patch: patch type {c.FullName} must be a plain class (declaring an interface in a patch is not supported — implement a base-image interface instead)");
            var baked = new List<MethodInfo>();
            MethodInfo? cctor = null;
            foreach (var m in c.Methods)
            {
                if (m.Rva == 0 && live is not null && !m.IsAbstract)
                    throw new NotSupportedException($"Emitted type {c.FullName}: method {m.Name} without an IL body is not supported yet");
                if (m.Rva == 0 && live is null)
                    continue;
                if (m.IsStatic && m.Name == ".cctor")
                    cctor = w.Runtime?.ExistingType is null ? m : null;
                // A virtual override bakes even without a patch-side call
                // edge: its callers can be AOT callvirt sites the
                // reachability walk never sees (dispatch reaches it through
                // the patched vtable slot).
                else if (compilation.Reachable.Contains(m) || m.IsVirtual)
                    baked.Add(m);
            }
            // A type is baked when anything of it is: reachable methods, a
            // static constructor (a fields-only type still initializes
            // lazily), or fields another patch type touches.
            bool hasFields = false;
            foreach (var f in c.Fields)
                if (!f.IsLiteral)
                    hasFields = true;
            if (baked.Count == 0 && cctor is null && !hasFields && live is null)
                continue;
            if (retained)
                baked = baked.OrderBy(m => m.Name == ".ctor" ? 0 : 1).ToList();
            if (cctor is not null)
                baked.Insert(0, cctor);

            // The loader of an emitted type builds its slots and maps from live metadata.
            var itfImpls = live is null ? ResolveTypeInterfaces(compilation, c, baseInterfaces) : new();
            itfImplsByType[c] = itfImpls;
            var itfImplMethods = new HashSet<MethodInfo>();
            foreach (var (_, slots) in itfImpls)
                foreach (var (_, impl) in slots)
                    itfImplMethods.Add(impl);
            FenceType(c, itfImplMethods);
            collected.Add((c, baked, cctor is not null));
        }

        // TypeTable order is base-before-derived: a patch type's patch
        // base (if any) bakes at a smaller index, so the loader constructs
        // types in one pass (each base type-info — and the instance size
        // the derived field append builds on — exists before its derived
        // types). Ordering by patch-base-chain depth is enough (a base is
        // always strictly shallower); the sort is stable, so unrelated
        // types keep their declaration order.
        var patchClasses = new List<(ClassInfo Class, List<MethodInfo> Baked, uint MethodStart, bool HasCctor)>();
        var typeIndex = new Dictionary<ClassInfo, uint>();
        var methodIndex = new Dictionary<MethodInfo, uint>();
        var fieldIndex = new Dictionary<FieldDefinitionHandle, PatchField>();
        if (live is not null)
            w.ImportedPatchTypes = typeIndex;
        uint nextMethodIdx = 0;
        foreach (var (c, baked, hasCctor) in collected.OrderBy(e => PatchBaseDepth(e.Class)))
        {
            typeIndex[c] = (uint)patchClasses.Count;
            patchClasses.Add((c, baked, nextMethodIdx, hasCctor));
            foreach (var m in baked)
            {
                FenceMethod(compilation, m);
                methodIndex[m] = nextMethodIdx;
                nextMethodIdx++;
            }
        }

        // Pass 1b: bake the FieldTable — after every patch type has its
        // index, so a patch-class-typed field can reference forward.
        // Static fields get image-consecutive staticSlot indices; instance
        // fields carry only their per-type declaration ordinal in `offset`
        // (the loader assigns real byte offsets against the live base
        // layout — the converter never computes numeric layout).
        var fieldRuns = new (uint Start, uint Count)[patchClasses.Count];
        uint nextStaticSlot = 0;
        for (int t = 0; t < patchClasses.Count; t++)
        {
            var c = patchClasses[t].Class;
            uint fieldStart = w.FieldCount;
            uint instanceOrdinal = 0;
            foreach (var f in c.Fields)
            {
                if (f.IsLiteral && live is not null)
                    throw new NotSupportedException($"Emitted type {c.FullName}: literal field {f.Name} is not supported yet");
                if (f.IsLiteral)
                    continue;
                var (typeRef, slot) = EncodeSlot(compilation, w, typeImports, typeIndex, f.Type, c.FullName,
                    $"{(f.IsStatic ? "static " : "")}field {f.Name}");
                uint fieldIdx;
                if (w.Runtime?.ExistingType is { } existing)
                {
                    // A body on a live AOT type must use that type's accessors,
                    // static storage and initializer, including through self calls.
                    uint owner = TypeImportOf(w, typeImports, existing);
                    w.Runtime.Bindings[(int)owner] = Array.Empty<string>();
                    if (f.Type.Class == c)
                        typeRef = ImportRef(owner);
                    fieldIdx = ImportRef(w.AddImport(3, w.InternName(f.Name), owner,
                        w.InternName(f.Type.ToString()), 0, typeRef));
                }
                else
                {
                    if (retained)
                    {
                        w.Runtime!.Fields.Add(SRME.GetRowNumber(f.Handle) - 1);
                        w.Runtime.Fields.Add((int)f.Attributes);
                    }
                    fieldIdx = w.AddField(w.InternName(f.Name), typeRef,
                        f.IsStatic ? 0 : instanceOrdinal++, f.IsStatic ? 1u : 0u,
                        f.IsStatic ? nextStaticSlot++ : 0xFFFFFFFFu);
                }
                fieldIndex[f.Handle] = new PatchField
                {
                    FieldIdx = fieldIdx,
                    TypeIdx = (uint)t,
                    IsStatic = f.IsStatic,
                    Type = slot,
                };
            }
            fieldRuns[t] = (fieldStart, w.FieldCount - fieldStart);
        }

        bool ImplementsInterface(MethodInfo m) =>
            itfImplsByType.Values.Any(entries => entries.Any(entry => entry.Slots.Any(slot => slot.Impl == m)));

        // Methods with a metadata row, and those an ldtoken or a delegate needs one for.
        var describedMethods = new HashSet<MethodInfo>();
        var reflectedMethods = new List<MethodInfo>();

        // Pass 2: bake bodies. Record append order matches the pass-1 index
        // assignment, so AddMethod returns the pre-assigned indices.
        for (int t = 0; t < patchClasses.Count; t++)
        {
            var (c, baked, methodStart, hasCctor) = patchClasses[t];
            // Virtual overrides: each resolves to its frozen base-image
            // vtable slot (manifest V lines) — stamped into the
            // MethodRecord and collected into the type's VtableDesc run,
            // which the loader applies to the copied base vtable.
            var overrides = new List<(uint Slot, uint MethodIdx)>();
            foreach (var m in baked)
            {
                var body = m.Rva == 0 ? null : m.DeclaringClass.Module.PE.GetMethodBody(m.Rva);
                var frame = BuildFrame(compilation, w, typeImports, typeIndex, m, body);
                uint localSigOff = w.LocalSigCount;
                foreach (var slotRef in frame.SlotRefs)
                    w.AddLocalSig(slotRef);
                uint codeOff = (uint)w.CodeByteLength;
                // An abstract method is a record without code.
                var (insnCount, maxStack, ehStart, ehCount) = body is null ? default
                    : BakeBody(compilation, w, typeImports, methodImports, fieldImports, typeIndex, methodIndex, fieldIndex, reflectedMethods, m, body, frame, regCode);
                uint vtableSlot = live?.OverriddenSlot(c, m) ?? 0xFFFFu;
                // A class-virtual override occupies a frozen base vtable slot;
                // a new virtual slot that is a base-image interface
                // implementation occupies no class vtable slot (0xFFFF) — it is
                // reached through the interface-dispatch map (the ItfDesc run
                // below), not the vtable.
                if (m.IsVirtual && !m.IsNewSlot && live is null)
                {
                    vtableSlot = ResolveOverrideSlot(baseVtables, c, m);
                    overrides.Add((vtableSlot, methodIndex[m]));
                }
                uint idx = w.AddMethod(
                    nameOff: w.InternName(m.Name),
                    declTypeIdx: (uint)t,
                    sigShapeOff: w.InternName(retained ? AbiContract.ImportShape(m.Signature, m.Context.MethodArgs)
                        : SigShape(m.Signature)),
                    maxStack: maxStack,
                    localCount: (uint)frame.Locals.Length,
                    argCount: (uint)frame.Args.Length,
                    localSigOff: localSigOff,
                    codeOff: codeOff,
                    codeInsnCount: insnCount,
                    ehStart: ehStart,
                    ehCount: ehCount,
                    vtableSlot: vtableSlot);
                if (compilation.EntryPoint == m)
                    entryMethodIdx = idx;
                // ldvirtftn finds a virtual method through its receiver, in any later image.
                if (retained || ImplementsInterface(m) || (w.Runtime is not null && m.IsVirtual))
                {
                    BakeMethodMetadata(compilation, w, typeImports, typeIndex, m, idx);
                    describedMethods.Add(m);
                }

            }

            // ItfDesc run: for each base-image interface this type
            // implements, its import + full slot count + the (slot,
            // implementing patch method) pairs. The loader builds an extended
            // interface-dispatch map from it (base entries + these overrides,
            // each overridden slot filled with an N2M interface trampoline).
            uint itfDescOff = 0xFFFFFFFFu;
            var typeItfImpls = itfImplsByType[c];
            if (typeItfImpls.Count > 0)
            {
                var itfEntries = new List<(uint ItfImport, uint FullSlotCount, List<(uint Slot, uint MethodIdx)> Impls)>();
                foreach (var (itfName, slots) in typeItfImpls)
                {
                    uint itfImport = ImportRef(TypeImportOf(w, typeImports, itfName));
                    uint fullSlotCount = (uint)baseInterfaces[itfName].Count;
                    var impls = new List<(uint Slot, uint MethodIdx)>();
                    foreach (var (slot, impl) in slots)
                        impls.Add((slot, methodIndex[impl]));
                    itfEntries.Add((itfImport, fullSlotCount, impls));
                }
                itfDescOff = w.AddItfDesc(itfEntries);
            }

            uint vtableDescOff = 0xFFFFFFFFu;
            if (overrides.Count > 0)
            {
                // The desc leads with the base vtable's total slot count —
                // the copy length the loader needs (Dn2CppTypeInfo carries
                // no vtable length; the manifest's slot list is the same V
                // lines the ABI hash freezes against the live base). The
                // AOT ancestor owns every occupiable slot, so its count is
                // the length for patch-derived types too.
                var baseSlots = baseVtables[AotAncestorName(c)!];
                vtableDescOff = w.AddVtableDesc((uint)baseSlots.Count, overrides);
            }

            w.AddType(
                nameOff: w.InternName(c.FullName),
                baseRef: BakeBaseRef(w, typeImports, typeIndex, c),
                flags: hasCctor ? TypeFlagHasCctor : 0,
                itfDescOff: itfDescOff, // repurposed instanceSize slot; loader owns layout
                fieldStart: fieldRuns[t].Start,
                fieldCount: fieldRuns[t].Count,
                methodStart: methodStart,
                methodCount: (uint)baked.Count,
                vtableDescOff: vtableDescOff);
        }

        foreach (var m in reflectedMethods)
            if (describedMethods.Add(m))
                BakeMethodMetadata(compilation, w, typeImports, typeIndex, m, methodIndex[m]);

        if (!retained && entryMethodIdx == 0xFFFFFFFFu)
            throw new NotSupportedException("emit-patch: the patch assembly has no reachable entry point (build it as an Exe with a static void Main())");

        live?.Describe(compilation, w, typeImports, methodImports, typeIndex, methodIndex, patchClasses.Select(p => p.Class));
        return w.Finish(baseHash, entryMethodIdx, patchVersion, regCode ? BpiFlagRegCode : 0u);
    }

    /// <summary>The length of a class's same-module (patch) base chain: 0 for
    /// a type rooted at System.Object or an AOT base-image class, 1 for a type
    /// deriving from such a type, and so on. The TypeTable bakes in ascending
    /// depth order, so a patch base always precedes its derived types.</summary>
    private static int PatchBaseDepth(ClassInfo c)
    {
        int depth = 0;
        for (var b = c.BaseClass; b is not null && b.Module == c.Module; b = b.BaseClass)
            depth++;
        return depth;
    }

    /// <summary>Type fence: a patch type is a plain class deriving from
    /// System.Object, from an AOT base-image class, or from another patch
    /// class of the same image, with no interface implementations. Virtual
    /// methods are allowed only as overrides of existing base-image vtable
    /// slots (resolved against the manifest where they bake — a patch-derived
    /// type re-overriding its patch base's override lands on the same frozen
    /// slot): a new virtual slot declaration (newslot) is rejected — the
    /// patched vtable keeps the frozen base slot layout — and so are the
    /// object overrides (ToString/GetHashCode/Equals/Finalize), which the
    /// runtime dispatches through dedicated type-info entries rather than
    /// vtable slots. Static and instance fields are allowed (their types are
    /// fenced where they bake); [ThreadStatic] is not.</summary>
    private static void FenceType(ClassInfo c, HashSet<MethodInfo> itfImplMethods)
    {
        if (c.GenericArity > 0)
            throw new NotSupportedException($"emit-patch: generic patch type {c.FullName} is not supported yet");
        if (c.IsValueType || c.IsEnum || c.IsInterface || c.IsDelegate)
            throw new NotSupportedException($"emit-patch: patch type {c.FullName} must be a plain class");
        bool live = c.Module.Owner.RuntimeImports?.Live is not null;
        // Modeled interfaces (a closed generic interface instantiation, or a
        // patch-declared interface) stay outside the fence — only non-generic
        // base-image interfaces (surfaced as ExternalInterfaceNames, validated in
        // ResolveTypeInterfaces against the manifest) are supported.
        if (c.Interfaces.Count > 0 && !live)
            throw new NotSupportedException($"emit-patch: patch type {c.FullName} must not implement generic or patch-declared interfaces yet");
        foreach (var m in c.Methods)
        {
            if (!m.IsVirtual || live)
                continue;
            // A new virtual slot is allowed only when it implements a base-image
            // interface method (an interface-implementation method has no class
            // vtable slot; it fills an interface-dispatch slot instead).
            if (m.IsNewSlot && !itfImplMethods.Contains(m))
                throw new NotSupportedException($"emit-patch: patch type {c.FullName} must not declare new virtual slots yet ({m.Name} — only overrides of base-image virtual methods and base-image interface implementations are supported)");
            if (m.SigKey is "ToString():String" or "GetHashCode():Int32"
                or "Equals(Object):Boolean" or "Finalize():Void")
            {
                throw new NotSupportedException($"emit-patch: patch type {c.FullName} — overriding {m.Name} is not supported yet (it dispatches through a dedicated type-info entry, not a vtable slot)");
            }
        }
        // The model lists no generic method definition, so a generic virtual one
        // would bake nothing and its receivers would run the base image's body.
        var reader = c.Module.Reader;
        foreach (var mh in reader.GetTypeDefinition(c.Handle).GetMethods())
        {
            var md = reader.GetMethodDefinition(mh);
            if (md.GetGenericParameters().Count > 0 && live)
                throw new NotSupportedException($"Emitted type {c.FullName}: generic method {reader.GetString(md.Name)} is not supported yet");
            if (md.GetGenericParameters().Count > 0
                && (md.Attributes & System.Reflection.MethodAttributes.Virtual) != 0)
                throw new NotSupportedException($"emit-patch: patch type {c.FullName} must not declare generic virtual methods yet ({reader.GetString(md.Name)} — a generic method has no patch body)");
        }
        foreach (var f in c.Fields)
        {
            if (f.IsLiteral)
                continue;
            if (f.IsThreadStatic)
                throw new NotSupportedException($"emit-patch: patch type {c.FullName} — [ThreadStatic] field {f.Name} is not supported yet");
        }
    }

    /// <summary>The CLR FullName of a patch type's cross-assembly (AOT) base
    /// class, or null for a System.Object root. Callers resolve same-module
    /// (patch) bases before asking; a generic (TypeSpecification) base is
    /// rejected here.</summary>
    private static string? BaseTypeName(ClassInfo c)
    {
        var reader = c.Module.Reader;
        var td = reader.GetTypeDefinition(c.Handle);
        if (td.BaseType.IsNil)
            return null;
        if (td.BaseType.Kind == HandleKind.TypeReference)
        {
            string full = c.Module.Owner.ExternalTypeRef(c.Module, (TypeReferenceHandle)td.BaseType).ExternalName!;
            return full == "System.Object" ? null : full;
        }
        if (td.BaseType.Kind == HandleKind.TypeSpecification && c.Module.Owner.RuntimeImports?.Live is not null)
            return reader.GetTypeSpecification((TypeSpecificationHandle)td.BaseType)
                .DecodeSignature(c.Module.Owner.SigProvider, c.Context).ExternalName;
        throw new NotSupportedException($"emit-patch: patch type {c.FullName} has an unsupported base-type shape (generic bases are not supported yet)");
    }

    /// <summary>The nearest AOT (base-image) ancestor's CLR FullName: walks
    /// past any same-module patch bases, then reads the cross-assembly base
    /// reference. Null when the whole chain roots at System.Object. Every
    /// vtable slot a patch override can occupy is frozen on this ancestor
    /// (patch types declare no new slots), so it is the manifest key.</summary>
    internal static string? AotAncestorName(ClassInfo c)
    {
        var cur = c;
        while (cur.BaseClass is { } b && b.Module == cur.Module)
            cur = b;
        return BaseTypeName(cur);
    }

    /// <summary>Resolves the base-image interfaces a patch type implements to
    /// their (slot, implementing patch method) pairs. Each interface must be a
    /// non-generic base-image interface present in the manifest (surfaced as an
    /// <see cref="ClassInfo.ExternalInterfaceNames"/> entry). For each of the
    /// interface's slots, the implementing method is an explicit implementation
    /// (a `.override` MethodImpl targeting the interface method) or an implicit
    /// one (a same-signature method on the type or its patch base chain); a slot
    /// left to an AOT-base inheritance carries no override (the loader fills it
    /// from the base's interface map). A type rooted at object that leaves a slot
    /// unimplemented is rejected (a C# compile would already have failed).</summary>
    private static List<(string ItfName, List<(uint Slot, MethodInfo Impl)> Slots)> ResolveTypeInterfaces(
        Compilation compilation, ClassInfo c, Dictionary<string, List<string>> baseInterfaces)
    {
        var result = new List<(string, List<(uint, MethodInfo)>)>();
        if (c.ExternalInterfaceNames.Count == 0)
            return result;

        var reader = c.Module.Reader;
        var td = reader.GetTypeDefinition(c.Handle);
        // Explicit interface implementations (.override rows), keyed by the
        // interface method's fully-qualified SigKey (declaring type + SigKey).
        var explicitImpls = new Dictionary<string, MethodInfo>(StringComparer.Ordinal);
        foreach (var mih in td.GetMethodImplementations())
        {
            var mi = reader.GetMethodImplementation(mih);
            if (mi.MethodDeclaration.Kind != HandleKind.MemberReference
                || mi.MethodBody.Kind != HandleKind.MethodDefinition)
                continue;
            var mr = reader.GetMemberReference((MemberReferenceHandle)mi.MethodDeclaration);
            if (mr.Parent.Kind != HandleKind.TypeReference)
                continue;
            string declType = compilation.ExternalTypeRef(c.Module, (TypeReferenceHandle)mr.Parent).ExternalName!;
            var sig = mr.DecodeMethodSignature(compilation.SigProvider, null);
            string sigKey = reader.GetString(mr.Name) + SigShape(sig);
            if (compilation.AppModule.MethodMap.TryGetValue((MethodDefinitionHandle)mi.MethodBody, out var body)
                && body.DeclaringClass.Module == c.Module)
                explicitImpls[declType + "::" + sigKey] = body;
        }

        bool rootsAtObject = AotAncestorName(c) is null;
        foreach (var itfName in c.ExternalInterfaceNames)
        {
            if (!baseInterfaces.TryGetValue(itfName, out var slots))
                throw new NotSupportedException($"emit-patch: {c.FullName} implements interface {itfName}, which is not a non-generic base-image interface in the base-image ABI manifest (preserve the declaration in link.xml)");
            var slotImpls = new List<(uint, MethodInfo)>();
            for (int k = 0; k < slots.Count; k++)
            {
                string sigKey = slots[k];
                // The manifest hands us a key, not a MethodInfo, so recover the name to guard
                // the scan with (see MethodInfo.SigKey): a key is Name + SigShape and a shape
                // always opens with '(' (AbiContract.SigShape), so the first '(' splits it.
                // A name carrying a '(' of its own would leave sigName a proper prefix of the
                // real name and the candidate would be rejected — which is the same
                // equivalent-or-stricter trade the MethodInfo-to-MethodInfo guards make.
                int lparen = sigKey.IndexOf('(');
                string sigName = lparen >= 0 ? sigKey[..lparen] : sigKey;
                MethodInfo? impl = null;
                if (explicitImpls.TryGetValue(itfName + "::" + sigKey, out var ex))
                {
                    impl = ex;
                }
                else
                {
                    for (var b = c; b is not null && b.Module == c.Module; b = b.BaseClass)
                    {
                        impl = b.Methods.FirstOrDefault(m => !m.IsStatic && m.Rva != 0
                            && m.Name == sigName && m.SigKey == sigKey);
                        if (impl is not null)
                            break;
                    }
                }
                if (impl is null)
                {
                    // No patch-side implementation: only sound when an AOT base
                    // already implements the interface (the loader inherits its
                    // slot). An object-rooted type must implement every slot.
                    if (rootsAtObject)
                        throw new NotSupportedException($"emit-patch: {c.FullName} does not implement interface method {itfName}.{sigKey}");
                    continue;
                }
                slotImpls.Add(((uint)k, impl));
            }
            result.Add((itfName, slotImpls));
        }
        return result;
    }

    /// <summary>Bakes a patch type's TypeRecord.baseRef: 0xFFFFFFFF for a
    /// System.Object root, a PatchEntity-tagged TypeTable index for a patch
    /// base (always smaller than the derived type's own index — see the
    /// depth-ordered bake), or an Import-tagged type reference to the AOT base
    /// class (resolved against the live registry at load).</summary>
    private static uint BakeBaseRef(BpiWriter w, Dictionary<string, uint> typeImports,
        Dictionary<ClassInfo, uint> typeIndex, ClassInfo c)
    {
        if (c.BaseClass is { } pb && pb.Module == c.Module)
        {
            if (!typeIndex.TryGetValue(pb, out uint baseIdx))
                throw new NotSupportedException($"emit-patch: patch type {c.FullName} derives from {pb.FullName}, which bakes nothing into the image");
            return baseIdx; // PatchEntity tag (0) + TypeTable index
        }
        string? full = BaseTypeName(c);
        if (full is null)
            return 0xFFFFFFFFu;
        return ImportRef(TypeImportOf(w, typeImports, full));
    }

    /// <summary>Resolves a virtual override to its base-image vtable slot: the
    /// index of the method's SigKey among the AOT ancestor type's slot
    /// signatures in the base-abi.json manifest (the same V lines the ABI hash
    /// freezes, so a baked slot number can never silently drift — a base
    /// rebuild that moves slots changes the hash and the loader rejects the
    /// stale BPI). A patch-derived override of a patch base's override lands
    /// on the same frozen slot by construction.</summary>
    private static uint ResolveOverrideSlot(Dictionary<string, List<string>> baseVtables,
        ClassInfo c, MethodInfo m)
    {
        string? baseName = AotAncestorName(c);
        if (baseName is null || !baseVtables.TryGetValue(baseName, out var slots))
            throw new NotSupportedException($"emit-patch: {c.FullName}.{m.Name} overrides a virtual method, but base type {baseName ?? "System.Object"} has no vtable in the base-image ABI manifest (preserve the declaration in link.xml)");
        // The most derived match, as the base image's vtable builder binds it.
        int slot = slots.LastIndexOf(m.SigKey);
        if (slot < 0)
            throw new NotSupportedException($"emit-patch: {c.FullName}.{m.Name} does not match any virtual slot of base type {baseName} ({m.SigKey})");
        if (slot >= 0xFFFF)
            throw new NotSupportedException($"emit-patch: {c.FullName}.{m.Name} — vtable slot {slot} exceeds the MethodRecord slot range");
        return (uint)slot;
    }

    /// <summary>Method fence: a static method, an instance constructor, or a
    /// plain non-virtual instance method (virtuals were fenced at the type)
    /// over scalar/String/reference-type parameters and returns (a `.cctor`
    /// is parameterless void by definition); the entry point stays static,
    /// parameterless, and void. An <c>[InlineCpp]</c> method never bakes: the
    /// interpreter would run the IL its C++ body replaces.</summary>
    private static void FenceMethod(Compilation compilation, MethodInfo m)
    {
        string full = $"{m.DeclaringClass.FullName}.{m.Name}";
        if (CoreIntrinsics.BrInlineCpp.Matches(m))
            throw new NotSupportedException($"emit-patch: {full} — [InlineCpp] methods are not supported: patch methods run in the interpreter, which cannot run a C++ body, so declare them in an assembly that is not hot-updated");
        if (m.ConstantMode == ConstantMode.ConstEval)
            throw new NotSupportedException($"emit-patch: {full} — [ConstEval] methods cannot run in the interpreter");
        if (m.IsRuntimeAsync)
            throw new NotSupportedException($"emit-patch: {full} — runtime-async methods are not supported");
        if (compilation.EntryPoint == m)
        {
            if (!m.IsStatic || m.Signature.ParameterTypes.Length != 0 || !m.Signature.ReturnType.IsVoid)
                throw new NotSupportedException($"emit-patch: {full} — the patch entry point must be static, parameterless, and void");
            return;
        }
        foreach (var p in m.Signature.ParameterTypes)
            if (PositionOf(compilation, p) is null)
                throw new NotSupportedException($"emit-patch: {full} — parameter type {p} is not supported yet (scalars, string, and reference types only)");
        ReturnTypeOf(compilation, m);
    }

    // The parameters of a method that passed the fence.
    private static SlotType[] SlotsOf(Compilation compilation, MethodInfo m)
    {
        var parameters = m.Signature.ParameterTypes;
        var slots = new SlotType[parameters.Length];
        for (int i = 0; i < slots.Length; i++)
            slots[i] = PositionOf(compilation, parameters[i])!.Value;
        return slots;
    }

    private static SlotType? ReturnTypeOf(Compilation compilation, MethodInfo m)
    {
        var type = m.Signature.ReturnType;
        if (type.IsVoid)
            return null;
        return PositionOf(compilation, type)
            ?? throw new NotSupportedException($"emit-patch: {m.DeclaringClass.FullName}.{m.Name} — return type {type} is not supported yet (scalars, string, reference types, or void only)");
    }

    private enum SlotReference { Primitive, Import, Patch }

    // Integers narrower than 32 bits occupy I32 slots but keep their packed widths.
    private readonly record struct SlotType(SlotReference Reference, ElemKind Storage,
        string? ElementName, PrimitiveTypeCode Primitive = default)
    {
        public SlotKind Kind => ElemSlotKind((uint)Storage);
    }

    private static SlotType? ClassifyPrimitive(PrimitiveTypeCode code)
    {
        ElemKind? storage = code switch
        {
            PrimitiveTypeCode.SByte => ElemKind.I1,
            PrimitiveTypeCode.Boolean or PrimitiveTypeCode.Byte => ElemKind.U1,
            PrimitiveTypeCode.Int16 => ElemKind.I2,
            PrimitiveTypeCode.Char or PrimitiveTypeCode.UInt16 => ElemKind.U2,
            PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 => ElemKind.I4,
            PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 => ElemKind.I8,
            PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr => ElemKind.I,
            PrimitiveTypeCode.Single => ElemKind.R4,
            PrimitiveTypeCode.Double => ElemKind.R8,
            PrimitiveTypeCode.String => ElemKind.Ref,
            _ => null,
        };
        return storage is { } kind ? new SlotType(SlotReference.Primitive, kind, "System." + code, code) : null;
    }

    // The stack encoding has no instructions to keep these in their normal form.
    private static bool NeedsRegCode(PrimitiveTypeCode code) => code is PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte
        or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.UInt64
        or PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr;

    // Non-array slots and array elements share this fence.
    private static SlotType? ClassifyValue(Compilation compilation, TypeDesc t) => t.Kind switch
    {
        TypeKind.Primitive when t.IsObject && compilation.RuntimeImports is not null => new(SlotReference.Import, ElemKind.Ref, "System.Object"),
        TypeKind.Primitive when compilation.StackPatchCode && NeedsRegCode(t.Primitive) => null,
        TypeKind.Primitive => ClassifyPrimitive(t.Primitive),
        TypeKind.External when t.IsString => ClassifyPrimitive(PrimitiveTypeCode.String),
        TypeKind.External when !t.IsObject && compilation.RuntimeImports is { } imports && imports.IsValueType(t)
            => imports.EnumStorage(t) is { } code ? new(SlotReference.Import, ClassifyPrimitive(code)!.Value.Storage, t.ExternalName)
                : StructSlot(compilation, imports, t),
        TypeKind.External when !t.IsObject => new(SlotReference.Import, ElemKind.Ref, t.ExternalName),
        TypeKind.ExternalGeneric when compilation.RuntimeImports is { } imports && imports.IsValueType(t)
            => StructSlot(compilation, imports, t),
        TypeKind.ExternalGeneric => new(SlotReference.Import, ElemKind.Ref, compilation.StackPatchCode ? null : t.ExternalName),
        TypeKind.Class when t.Class!.Module == compilation.AppModule && !t.Class.IsValueType
            => new(SlotReference.Patch, ElemKind.Ref, compilation.RuntimeImports?.Live is null
                ? Compilation.ReflectionTypeName(t.Class) : EmittedName(t.Class)),
        // No name binds an array of this kind, only the live type an emitted image refers to.
        TypeKind.MDArray when compilation.RuntimeImports?.Live is not null && SlotOf(compilation, t.Element!)?.ElementName is { } element
            => new(SlotReference.Import, ElemKind.Ref, $"{element}[{new string(',', t.Rank - 1)}]"),
        _ => null,
    };

    // A value slot holds a box, which a by-ref-like value cannot be.
    private static SlotType? StructSlot(Compilation compilation, RuntimeImports imports, TypeDesc t) =>
        compilation.StackPatchCode || imports.IsByRefLike(t) ? null
            : new(SlotReference.Import, ElemKind.Struct, t.ExternalName);

    // Signature checks run before all patch indices exist. Only encoding needs
    // a baked patch index or a CLR name for the synthetic array import.
    private static SlotType? SlotOf(Compilation compilation, TypeDesc t)
    {
        if (t.Kind != TypeKind.SZArray)
            return ClassifyValue(compilation, t);
        if (compilation.StackPatchCode && t.Element!.Kind == TypeKind.SZArray)
            return null;
        return SlotOf(compilation, t.Element!) is { } elem ? ArrayOf(elem) : null;
    }

    private static SlotType ArrayOf(SlotType elem) => new(SlotReference.Import, ElemKind.Ref, elem.ElementName + "[]");

    // Arguments, locals and returns may also be managed pointers. A pointer carries an
    // external referent of any kind, also a value type that no slot holds.
    private static SlotType? PositionOf(Compilation compilation, TypeDesc t)
    {
        if (t.Kind != TypeKind.ByRef)
            return SlotOf(compilation, t);
        return !compilation.StackPatchCode
            && (t.Element!.Kind is TypeKind.External or TypeKind.ExternalGeneric || SlotOf(compilation, t.Element) is not null)
            ? new(SlotReference.Import, ElemKind.Ptr, null) : null;
    }

    private static (uint EntityRef, SlotType Slot) EncodePosition(Compilation compilation, BpiWriter w,
        Dictionary<string, uint> typeImports, Dictionary<ClassInfo, uint> typeIndex,
        TypeDesc t, string site, string what)
    {
        if (t.Kind != TypeKind.ByRef || PositionOf(compilation, t) is not { } pointer)
            return EncodeSlot(compilation, w, typeImports, typeIndex, t, site, what);
        // Intern the referent first: the loader binds a by-ref after its element.
        uint referent;
        string name;
        if (t.Element!.Kind is TypeKind.External or TypeKind.ExternalGeneric)
        {
            if (t.Element.Kind == TypeKind.External)
                compilation.RuntimeImports?.Scope(t.Element);
            name = t.Element.ExternalName!;
            referent = ImportRef(TypeImportOf(w, typeImports, name));
        }
        else
        {
            (referent, var slot) = EncodeSlot(compilation, w, typeImports, typeIndex, t.Element, site, what);
            name = slot.ElementName!;
        }
        name += "&";
        if (!typeImports.TryGetValue(name, out uint import))
        {
            import = w.AddImport(1, w.InternName(name), 0xFFFFFFFFu, w.InternName(""), 2, referent);
            typeImports[name] = import;
        }
        return (ImportRef(import), pointer);
    }

    private static (uint EntityRef, SlotType Slot) EncodeSlot(Compilation compilation, BpiWriter w,
        Dictionary<string, uint> typeImports, Dictionary<ClassInfo, uint> typeIndex,
        TypeDesc t, string site, string what)
    {
        if (t.Kind == TypeKind.SZArray)
        {
            var array = EncodeArray(compilation, w, typeImports, typeIndex, t.Element!, site, what);
            return (array.EntityRef, ArrayOf(array.Element));
        }
        if (ClassifyValue(compilation, t) is { } slot)
        {
            switch (slot.Reference)
            {
                case SlotReference.Primitive:
                    return (PrimRef(slot.Primitive), slot);
                case SlotReference.Import when t.Kind == TypeKind.MDArray:
                    w.Runtime!.Types.TryAdd(slot.ElementName!, w.Runtime.Live!.Constructed(t, null));
                    return (ImportRef(TypeImportOf(w, typeImports, slot.ElementName!)), slot);
                case SlotReference.Import:
                    return (ImportRef(TypeImportOf(w, typeImports, t.IsObject ? "System.Object" : t.ExternalName!)), slot);
                case SlotReference.Patch when typeIndex.TryGetValue(t.Class!, out uint patchTypeIdx):
                    return (patchTypeIdx, slot);
            }
        }
        throw new NotSupportedException($"emit-patch: {site} — {what} type {t} is not supported yet (scalars, string, and reference types only)");
    }

    private static (uint EntityRef, SlotType Element) EncodeArray(Compilation compilation, BpiWriter w,
        Dictionary<string, uint> typeImports, Dictionary<ClassInfo, uint> typeIndex,
        TypeDesc elem, string site, string what)
    {
        if (elem.Kind == TypeKind.MDArray && compilation.RuntimeImports?.Live is null
            || elem.Kind == TypeKind.SZArray && compilation.StackPatchCode)
            throw new NotSupportedException($"emit-patch: {site} — {what}: jagged or multi-dimensional array type {elem}[] is not supported yet");
        // Intern the element first, even when the array already has an import:
        // the loader binds an array after its element.
        var (elemRef, slot) = EncodeSlot(compilation, w, typeImports, typeIndex, elem, site, what);
        if (slot.ElementName is null)
            throw new NotSupportedException($"emit-patch: {site} — {what} type {elem}[] is not supported yet");
        string name = slot.ElementName + "[]";
        if (!typeImports.TryGetValue(name, out uint arrImport))
        {
            arrImport = w.AddImport(1, w.InternName(name), 0xFFFFFFFFu, w.InternName(""), 1, elemRef);
            if (w.Runtime?.Live is { } live && elem.Kind != TypeKind.Class)
                w.Runtime.Bindings[(int)arrImport] = live.Constructed(TypeDesc.MakeSZArray(elem), null);
            typeImports[name] = arrImport;
        }
        return (ImportRef(arrImport), slot);
    }

    private static uint ElemKindOf(Compilation compilation, TypeDesc elem, string site, int offset)
    {
        if (SlotOf(compilation, elem) is { } slot)
            return (uint)slot.Storage;
        throw new NotSupportedException($"emit-patch: {site} — array element type {elem} is not supported yet at IL_{offset:X4}");
    }

    /// <summary>The storage kind a typed ldelem.*/stelem.* or ldind.*/stind.*
    /// form carries in the opcode itself (the canonical baked form erases the
    /// distinction — every form normalizes to one load or store + kind).</summary>
    private static uint TypedElemKind(ILOpCode op, string site, int offset) => op switch
    {
        ILOpCode.Ldelem_i1 or ILOpCode.Stelem_i1 or ILOpCode.Ldind_i1 or ILOpCode.Stind_i1 => (uint)ElemKind.I1,
        ILOpCode.Ldelem_u1 or ILOpCode.Ldind_u1 => (uint)ElemKind.U1,
        ILOpCode.Ldelem_i2 or ILOpCode.Stelem_i2 or ILOpCode.Ldind_i2 or ILOpCode.Stind_i2 => (uint)ElemKind.I2,
        ILOpCode.Ldelem_u2 or ILOpCode.Ldind_u2 => (uint)ElemKind.U2,
        ILOpCode.Ldelem_i4 or ILOpCode.Ldelem_u4 or ILOpCode.Stelem_i4
            or ILOpCode.Ldind_i4 or ILOpCode.Ldind_u4 or ILOpCode.Stind_i4 => (uint)ElemKind.I4,
        ILOpCode.Ldelem_i8 or ILOpCode.Stelem_i8 or ILOpCode.Ldind_i8 or ILOpCode.Stind_i8 => (uint)ElemKind.I8,
        ILOpCode.Ldelem_r4 or ILOpCode.Stelem_r4 or ILOpCode.Ldind_r4 or ILOpCode.Stind_r4 => (uint)ElemKind.R4,
        ILOpCode.Ldelem_r8 or ILOpCode.Stelem_r8 or ILOpCode.Ldind_r8 or ILOpCode.Stind_r8 => (uint)ElemKind.R8,
        ILOpCode.Ldelem_ref or ILOpCode.Stelem_ref or ILOpCode.Ldind_ref or ILOpCode.Stind_ref => (uint)ElemKind.Ref,
        ILOpCode.Ldelem_i or ILOpCode.Stelem_i or ILOpCode.Ldind_i or ILOpCode.Stind_i => (uint)ElemKind.I,
        _ => throw new NotSupportedException($"emit-patch: {site} — opcode {op} is not supported yet at IL_{offset:X4}"),
    };

    /// <summary>The eval-stack kind an element of the given storage kind loads
    /// to / stores from (sub-int32 elements ride i32 slots).</summary>
    private static SlotKind ElemSlotKind(uint kind) => (ElemKind)kind switch
    {
        ElemKind.I8 => SlotKind.I64,
        ElemKind.R4 => SlotKind.F32,
        ElemKind.R8 => SlotKind.F64,
        ElemKind.Ref => SlotKind.Ref,
        ElemKind.I => SlotKind.I,
        ElemKind.Ptr => SlotKind.Ptr,
        ElemKind.Struct => SlotKind.Struct,
        _ => SlotKind.I32,
    };

    /// <summary>Resolves a type-token instruction operand (the newarr/ldelem/
    /// stelem/isinst element and target positions) to a TypeDesc: a
    /// TypeDefinition is a patch-module type, a TypeReference decodes through
    /// the signature provider (with the primitive System.* names normalized to
    /// their primitive codes — IL tokens reference primitives by name, unlike
    /// signature blobs), and a TypeSpecification decodes the full signature
    /// shape (array types).</summary>
    private static TypeDesc DecodeTypeToken(Compilation compilation, MethodInfo m, int token, string site)
    {
        var module = m.DeclaringClass.Module;
        var handle = SRME.EntityHandle(token);
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition:
                return compilation.GetTypeDescForDefinition(module, (TypeDefinitionHandle)handle);
            case HandleKind.TypeReference:
            {
                var t = compilation.SigProvider.GetTypeFromReference(module.Reader, (TypeReferenceHandle)handle, 0);
                // Normalize only BPI primitives in token operands. Applying this
                // to signatures would turn raw external scalars into primitives.
                if (t.Kind == TypeKind.External
                    && CoreIntrinsicTypeMaps.WellKnownPrimitiveCode(t.ExternalName) is { } code
                    && (ClassifyPrimitive(code) is not null
                        || code == PrimitiveTypeCode.Object && compilation.RuntimeImports is not null))
                    return TypeDesc.MakePrimitive(code);
                return t;
            }
            case HandleKind.TypeSpecification:
                return module.Reader.GetTypeSpecification((TypeSpecificationHandle)handle)
                    .DecodeSignature(compilation.SigProvider, m.Context);
            default:
                throw new NotSupportedException($"emit-patch: {site} — unsupported type token kind {handle.Kind}");
        }
    }

    /// <summary>Interns (deduped) a Type import for an AOT type named by its
    /// CLR FullName; returns the import index.</summary>
    private static uint TypeImportOf(BpiWriter w, Dictionary<string, uint> typeImports, string typeName)
    {
        if (!typeImports.TryGetValue(typeName, out uint typeImport))
        {
            typeImport = w.AddImport(1, w.InternName(typeName), 0xFFFFFFFFu, w.InternName(""), 0, 0);
            typeImports[typeName] = typeImport;
        }
        if (w.Runtime is { } runtime && runtime.Types.TryGetValue(typeName, out var binding))
            runtime.Bindings[(int)typeImport] = binding;
        else if (w.Runtime?.Live is not null)
            w.Runtime.Bindings[(int)typeImport] = Compilation.WellKnownPrimitive(typeName) is not null ? Type.GetType(typeName)
                : throw new NotSupportedException($"Emitted image: no live type stands for {typeName}");
        return typeImport;
    }

    private static void BakeMethodMetadata(Compilation compilation, BpiWriter writer,
        Dictionary<string, uint> typeImports, Dictionary<ClassInfo, uint> typeIndex,
        MethodInfo method, uint methodIdx)
    {
        var reader = method.Module.Reader;
        var definition = reader.GetMethodDefinition(method.Handle);
        var parameters = method.Signature.ParameterTypes;
        var names = new string?[parameters.Length];
        var attrs = new uint[parameters.Length];
        foreach (var handle in definition.GetParameters())
        {
            var parameter = reader.GetParameter(handle);
            int index = parameter.SequenceNumber - 1;
            if ((uint)index < (uint)parameters.Length)
            {
                names[index] = parameter.Name.IsNil ? null : reader.GetString(parameter.Name);
                attrs[index] = (uint)parameter.Attributes;
            }
        }
        uint parameterStart = 0;
        for (int i = 0; i < parameters.Length; i++)
        {
            uint index = writer.AddParameterMetadata(
                EncodePosition(compilation, writer, typeImports, typeIndex, parameters[i], method.Name, "parameter").EntityRef,
                names[i] is { Length: > 0 } name ? writer.InternName(name) : 0xFFFFFFFFu,
                attrs[i]);
            if (i == 0)
                parameterStart = index;
        }
        uint returnRef = method.Signature.ReturnType.IsVoid ? PrimRef(PrimitiveTypeCode.Void)
            : EncodePosition(compilation, writer, typeImports, typeIndex,
                method.Signature.ReturnType, method.Name, "return").EntityRef;
        writer.AddMethodMetadata(methodIdx, (uint)SRME.GetToken(method.Handle),
            (uint)definition.Attributes, (uint)definition.ImplAttributes, returnRef,
            parameterStart, (uint)parameters.Length);
    }

    /// <summary>Fences the local signature and shapes the method frame: arg and
    /// local types, the LocalSigTable run (args then locals), the return type.
    /// An instance method's frame leads with its `this` slot (a PatchEntity
    /// reference to the declaring type), matching IL argument numbering.</summary>
    private static FrameShape BuildFrame(Compilation compilation, BpiWriter w,
        Dictionary<string, uint> typeImports, Dictionary<ClassInfo, uint> typeIndex,
        MethodInfo m, MethodBodyBlock? body)
    {
        string full = $"{m.DeclaringClass.FullName}.{m.Name}";
        TypeDesc[] locals = Array.Empty<TypeDesc>();
        if (body is not null && !body.LocalSignature.IsNil)
        {
            var localSig = m.DeclaringClass.Module.Reader.GetStandaloneSignature(body.LocalSignature);
            locals = localSig.DecodeLocalSignature(compilation.SigProvider, m.Context).ToArray();
        }

        var ps = m.Signature.ParameterTypes;
        int self = m.IsStatic ? 0 : 1;
        var argTypes = new SlotType[self + ps.Length];
        var localTypes = new SlotType[locals.Length];
        var slotRefs = new uint[self + ps.Length + locals.Length];
        if (self == 1)
        {
            argTypes[0] = new SlotType(SlotReference.Patch, ElemKind.Ref, m.DeclaringClass.FullName);
            slotRefs[0] = typeIndex[m.DeclaringClass]; // PatchEntity self reference
        }
        for (int i = 0; i < ps.Length; i++)
        {
            (slotRefs[self + i], argTypes[self + i]) =
                EncodePosition(compilation, w, typeImports, typeIndex, ps[i], full, "parameter");
        }
        for (int i = 0; i < locals.Length; i++)
        {
            (slotRefs[self + ps.Length + i], localTypes[i]) =
                EncodePosition(compilation, w, typeImports, typeIndex, locals[i], full, "local");
        }

        return new FrameShape
        {
            Args = argTypes,
            Locals = localTypes,
            SlotRefs = slotRefs,
            Return = ReturnTypeOf(compilation, m),
        };
    }

    /// <summary>One buffered register-form instruction (--patch-regcode). The
    /// arms append these instead of calling <see cref="BpiWriter.AddInsn"/>;
    /// when <see cref="TargetFixup"/> is set, <see cref="A"/> is an IL
    /// instruction index remapped to a register-stream index at flush (a
    /// branch/leave target — zero-record IL instructions map to the next
    /// emitted record, which is exactly where control lands).</summary>
    private struct RegInsn
    {
        public RegOp Op;
        public byte R0;
        public byte R1;
        public uint A;
        public uint B;
        public bool TargetFixup;
        /// <summary>A leader (branch/leave target or EH boundary) lies between
        /// the previously buffered record and this one: an incoming edge can
        /// land here, so the copy-propagation peephole must not fold this
        /// record with its predecessor.</summary>
        public bool FenceBefore;
    }

    /// <summary>Whether the record reads register <paramref name="t"/> through
    /// any of its source fields (r0/r1, or `a`'s low byte for the C3
    /// class).</summary>
    private static bool RegReadsSrc(in RegInsn rec, byte t) =>
        (RegOpFold.ReadsR0(rec.Op) && rec.R0 == t)
        || (RegOpFold.ReadsR1(rec.Op) && rec.R1 == t)
        || (RegOpFold.ReadsR2(rec.Op) && rec.A == t);

    /// <summary>Rewrites every source field of the record that reads
    /// <paramref name="from"/> to read <paramref name="to"/> instead;
    /// destination fields are never touched.</summary>
    private static void RegRewriteSrc(ref RegInsn rec, byte from, byte to)
    {
        if (RegOpFold.ReadsR0(rec.Op) && rec.R0 == from)
            rec.R0 = to;
        if (RegOpFold.ReadsR1(rec.Op) && rec.R1 == from)
            rec.R1 = to;
        if (RegOpFold.ReadsR2(rec.Op) && rec.A == from)
            rec.A = to;
    }

    /// <summary>The width-specialized register opcode of a binary arithmetic
    /// IL opcode over operands of kind <paramref name="k"/> (the same kind the
    /// stack encoding's operand-kind hint bakes). The int groups are laid out
    /// in I32/I64 pairs and the float groups in F32/F64 pairs, in the opcode
    /// table's order.</summary>
    private static RegOp RegBinOp(ILOpCode op, SlotKind k)
    {
        if (k is SlotKind.F32 or SlotKind.F64)
        {
            RegOp fbase = op switch
            {
                ILOpCode.Add => RegOp.R_ADD_F32,
                ILOpCode.Sub => RegOp.R_SUB_F32,
                ILOpCode.Mul => RegOp.R_MUL_F32,
                ILOpCode.Div => RegOp.R_DIV_F32,
                _ => RegOp.R_REM_F32, // Rem (the int-only ops are fenced off floats)
            };
            return (RegOp)((int)fbase + (k == SlotKind.F64 ? 1 : 0));
        }
        RegOp ibase = op switch
        {
            ILOpCode.Add => RegOp.R_ADD_I32,
            ILOpCode.Sub => RegOp.R_SUB_I32,
            ILOpCode.Mul => RegOp.R_MUL_I32,
            ILOpCode.Div => RegOp.R_DIV_I32,
            ILOpCode.Div_un => RegOp.R_DIV_UN_I32,
            ILOpCode.Rem => RegOp.R_REM_I32,
            ILOpCode.Rem_un => RegOp.R_REM_UN_I32,
            ILOpCode.And => RegOp.R_AND_I32,
            ILOpCode.Or => RegOp.R_OR_I32,
            _ => RegOp.R_XOR_I32,
        };
        return (RegOp)((int)ibase + (k == SlotKind.I64 ? 1 : 0));
    }

    /// <summary>The register opcode of a ceq/cgt/clt family comparison over
    /// operands of kind <paramref name="k"/>. Each group is laid out
    /// I32/I64/F32/F64 (the SlotKind order), with the two ref idioms
    /// (ceq / the cgt.un non-null test) as dedicated opcodes.</summary>
    private static RegOp RegCmpOp(ILOpCode op, SlotKind k)
    {
        if (IsPointer(k))
            return op == ILOpCode.Ceq ? RegOp.R_CEQ_REF : RegOp.R_CGT_UN_REF;
        RegOp baseOp = op switch
        {
            ILOpCode.Ceq => RegOp.R_CEQ_I32,
            ILOpCode.Cgt => RegOp.R_CGT_I32,
            ILOpCode.Cgt_un => RegOp.R_CGT_UN_I32,
            ILOpCode.Clt => RegOp.R_CLT_I32,
            _ => RegOp.R_CLT_UN_I32,
        };
        return (RegOp)((int)baseOp + (int)IntCompareKind(k));
    }

    // Native ints are sign-extended, so the 64-bit forms compare them on every target.
    private static SlotKind IntCompareKind(SlotKind k) => k == SlotKind.I ? SlotKind.I64 : k;

    /// <summary>The register opcode of a canonical compare-branch over
    /// operands of kind <paramref name="k"/>; the same I32/I64/F32/F64 layout
    /// as the comparisons, plus the two ref identity branches (the only
    /// reference comparisons the fence admits).</summary>
    private static RegOp RegBrCmpOp(ILOpCode canon, SlotKind k)
    {
        if (IsPointer(k))
            return canon == ILOpCode.Beq ? RegOp.R_BEQ_REF : RegOp.R_BNE_UN_REF;
        RegOp baseOp = canon switch
        {
            ILOpCode.Beq => RegOp.R_BEQ_I32,
            ILOpCode.Bne_un => RegOp.R_BNE_UN_I32,
            ILOpCode.Bge => RegOp.R_BGE_I32,
            ILOpCode.Bgt => RegOp.R_BGT_I32,
            ILOpCode.Ble => RegOp.R_BLE_I32,
            ILOpCode.Blt => RegOp.R_BLT_I32,
            ILOpCode.Bge_un => RegOp.R_BGE_UN_I32,
            ILOpCode.Bgt_un => RegOp.R_BGT_UN_I32,
            ILOpCode.Ble_un => RegOp.R_BLE_UN_I32,
            _ => RegOp.R_BLT_UN_I32,
        };
        return (RegOp)((int)baseOp + (int)IntCompareKind(k));
    }

    /// <summary>The register opcode of a conv.* over a source of kind
    /// <paramref name="src"/>: target-major, source order I32/I64/F — the stack
    /// encoding's source-kind hint promoted into the opcode. F covers both
    /// float widths (the slot holds a widened double either way).</summary>
    private static RegOp RegConvOp(ILOpCode op, SlotKind src)
    {
        RegOp baseOp = op switch
        {
            ILOpCode.Conv_i4 => RegOp.R_CONV_I4_FROM_I32,
            ILOpCode.Conv_u4 => RegOp.R_CONV_U4_FROM_I32,
            ILOpCode.Conv_i8 => RegOp.R_CONV_I8_FROM_I32,
            ILOpCode.Conv_u8 => RegOp.R_CONV_U8_FROM_I32,
            ILOpCode.Conv_r4 => RegOp.R_CONV_R4_FROM_I32,
            _ => RegOp.R_CONV_R8_FROM_I32,
        };
        int srcIdx = src switch
        {
            SlotKind.I32 => 0,
            SlotKind.I64 => 1,
            _ => 2, // F32/F64 both ride the widened-double slot
        };
        return (RegOp)((int)baseOp + srcIdx);
    }

    // R_LDIND/R_STIND: the address operand register is itself the storage.
    private const uint IndirectRegister = 0x100;

    // A method import's receiver is a managed pointer to a value type, and with the
    // second bit the call may run on a box of the value (docs/BPI-FORMAT.md).
    private const uint CallByAddress = 0x20000, CallConstrained = 0x40000;

    // R_CONV mode bits above the target's PrimitiveTypeCode (docs/BPI-FORMAT.md).
    private const uint ConvChecked = 0x100, ConvUnsigned = 0x200;

    /// <summary>The target and mode of a conv.*. The unsigned bit reads an integer
    /// source as unsigned: the .un forms, and the zero-extending conv.u8/conv.u.</summary>
    private static (PrimitiveTypeCode To, uint Mode)? ConvOf(ILOpCode op) => op switch
    {
        ILOpCode.Conv_i1 => (PrimitiveTypeCode.SByte, 0),
        ILOpCode.Conv_u1 => (PrimitiveTypeCode.Byte, 0),
        ILOpCode.Conv_i2 => (PrimitiveTypeCode.Int16, 0),
        ILOpCode.Conv_u2 => (PrimitiveTypeCode.UInt16, 0),
        ILOpCode.Conv_i4 => (PrimitiveTypeCode.Int32, 0),
        ILOpCode.Conv_u4 => (PrimitiveTypeCode.UInt32, 0),
        ILOpCode.Conv_i8 => (PrimitiveTypeCode.Int64, 0),
        ILOpCode.Conv_u8 => (PrimitiveTypeCode.UInt64, ConvUnsigned),
        ILOpCode.Conv_i => (PrimitiveTypeCode.IntPtr, 0),
        ILOpCode.Conv_u => (PrimitiveTypeCode.UIntPtr, ConvUnsigned),
        ILOpCode.Conv_r4 => (PrimitiveTypeCode.Single, 0),
        ILOpCode.Conv_r8 => (PrimitiveTypeCode.Double, 0),
        ILOpCode.Conv_r_un => (PrimitiveTypeCode.Double, ConvUnsigned),
        ILOpCode.Conv_ovf_i1 => (PrimitiveTypeCode.SByte, ConvChecked),
        ILOpCode.Conv_ovf_u1 => (PrimitiveTypeCode.Byte, ConvChecked),
        ILOpCode.Conv_ovf_i2 => (PrimitiveTypeCode.Int16, ConvChecked),
        ILOpCode.Conv_ovf_u2 => (PrimitiveTypeCode.UInt16, ConvChecked),
        ILOpCode.Conv_ovf_i4 => (PrimitiveTypeCode.Int32, ConvChecked),
        ILOpCode.Conv_ovf_u4 => (PrimitiveTypeCode.UInt32, ConvChecked),
        ILOpCode.Conv_ovf_i8 => (PrimitiveTypeCode.Int64, ConvChecked),
        ILOpCode.Conv_ovf_u8 => (PrimitiveTypeCode.UInt64, ConvChecked),
        ILOpCode.Conv_ovf_i => (PrimitiveTypeCode.IntPtr, ConvChecked),
        ILOpCode.Conv_ovf_u => (PrimitiveTypeCode.UIntPtr, ConvChecked),
        ILOpCode.Conv_ovf_i1_un => (PrimitiveTypeCode.SByte, ConvChecked | ConvUnsigned),
        ILOpCode.Conv_ovf_u1_un => (PrimitiveTypeCode.Byte, ConvChecked | ConvUnsigned),
        ILOpCode.Conv_ovf_i2_un => (PrimitiveTypeCode.Int16, ConvChecked | ConvUnsigned),
        ILOpCode.Conv_ovf_u2_un => (PrimitiveTypeCode.UInt16, ConvChecked | ConvUnsigned),
        ILOpCode.Conv_ovf_i4_un => (PrimitiveTypeCode.Int32, ConvChecked | ConvUnsigned),
        ILOpCode.Conv_ovf_u4_un => (PrimitiveTypeCode.UInt32, ConvChecked | ConvUnsigned),
        ILOpCode.Conv_ovf_i8_un => (PrimitiveTypeCode.Int64, ConvChecked | ConvUnsigned),
        ILOpCode.Conv_ovf_u8_un => (PrimitiveTypeCode.UInt64, ConvChecked | ConvUnsigned),
        ILOpCode.Conv_ovf_i_un => (PrimitiveTypeCode.IntPtr, ConvChecked | ConvUnsigned),
        ILOpCode.Conv_ovf_u_un => (PrimitiveTypeCode.UIntPtr, ConvChecked | ConvUnsigned),
        _ => null,
    };

    // An int32 operand widens to the native int it is combined with. IL has one floating-point
    // type; the slot of a float32 already holds it as a float64.
    private static SlotKind? CommonKind(SlotKind a, SlotKind b, bool regCode)
    {
        if (a == b)
            return a;
        return a == SlotKind.I && b == SlotKind.I32 || a == SlotKind.I32 && b == SlotKind.I ? SlotKind.I
            : regCode && IsFloat(a) && IsFloat(b) ? SlotKind.F64 : null;
    }

    private static bool IsFloat(SlotKind k) => k is SlotKind.F32 or SlotKind.F64;

    private static bool Assignable(SlotKind from, SlotKind to) => from == to || from == SlotKind.I32 && to == SlotKind.I;

    // References and managed pointers share the slot member and its tests.
    private static bool IsPointer(SlotKind k) => k is SlotKind.Ref or SlotKind.Ptr;

    private static readonly (int Min, int Max) AnyInt = (int.MinValue, int.MaxValue);

    /// <summary>The int32 values a slot of this storage holds in its normal form.</summary>
    private static (int Min, int Max) RangeOf(ElemKind storage) => storage switch
    {
        ElemKind.I1 => (sbyte.MinValue, sbyte.MaxValue),
        ElemKind.U1 => (0, byte.MaxValue),
        ElemKind.I2 => (short.MinValue, short.MaxValue),
        ElemKind.U2 => (0, ushort.MaxValue),
        _ => AnyInt,
    };

    /// <summary>Re-encodes one method body into pre-resolved BPI instructions:
    /// short forms normalize to canonical long forms, branch targets become
    /// absolute instruction indices, every token resolves at conversion time,
    /// and an abstract eval-stack simulation stamps operand-kind hints onto
    /// arithmetic/comparison/conversion/branch instructions (a control-flow
    /// merge whose stack shapes disagree, or unreachable code whose kinds are
    /// undecidable, is rejected). Exception regions bake into EHTable records
    /// (instruction-index ranges, metadata order = innermost-first); handler
    /// entries are pre-seeded with their ECMA entry stack (the exception object
    /// for catch and both filter entries, empty for finally/fault). Returns the
    /// instruction count, the body's declared max stack depth, and the method's
    /// EHTable run.
    ///
    /// Under <paramref name="regCode"/> the SAME abstract simulation drives
    /// register-form emission instead (docs/BPI-FORMAT.md "Register code
    /// format"): the eval temp at depth d is register slotCount + d — a pure
    /// function of the program point (merge points already enforce identical
    /// stack shapes, so no phis ever arise), nop/pop bake no record, and the
    /// method record's maxStack becomes the maximum temporary extent, including call bases. An
    /// adjacent-record copy-propagation peephole folds most ldarg/ldloc R_MOVs
    /// into the consuming record and most stloc/starg R_MOVs into the
    /// producing record — never across a leader or EH boundary, and never
    /// into a call window. Both modes reject exactly the same bodies; the
    /// stack-format output is byte-for-byte what it was without the
    /// flag.</summary>
    private static (uint InsnCount, uint MaxStack, uint EHStart, uint EHCount) BakeBody(Compilation compilation, BpiWriter w,
        Dictionary<string, uint> typeImports, Dictionary<string, uint> methodImports,
        Dictionary<string, uint> fieldImports, Dictionary<ClassInfo, uint> typeIndex,
        Dictionary<MethodInfo, uint> methodIndex, Dictionary<FieldDefinitionHandle, PatchField> fieldIndex,
        List<MethodInfo> reflectedMethods, MethodInfo m, MethodBodyBlock body, FrameShape frame, bool regCode)
    {
        string site = $"{m.DeclaringClass.FullName}.{m.Name}";
        var module = m.DeclaringClass.Module;
        var ilBytes = body.GetILBytes()!;
        var insns = ILDecoder.Decode(ilBytes.ToImmutableArrayCompat());

        // Byte offset -> instruction index (the decoder resolves branch operands
        // to absolute byte offsets; the BPI stores absolute instruction indices).
        var indexOf = ILDecoder.IndexByOffset(insns);

        int IndexAt(int offset, string what)
        {
            if (!indexOf.TryGetValue(offset, out int idx))
                throw new NotSupportedException($"emit-patch: {site} — {what} does not start on an instruction boundary");
            return idx;
        }
        // A region's exclusive end may coincide with the end of the body.
        int EndIndexAt(int offset, string what)
        {
            if (indexOf.TryGetValue(offset, out int idx))
                return idx;
            if (offset == ilBytes.Length)
                return insns.Count;
            throw new NotSupportedException($"emit-patch: {site} — {what} does not end on an instruction boundary");
        }

        // Exception regions, normalized to instruction indices in metadata
        // order (innermost-first, the interpreter's scan order).
        var ehRegions = new List<EHRegion>();
        foreach (var r in body.ExceptionRegions)
        {
            uint kind = r.Kind switch
            {
                ExceptionRegionKind.Catch => 0u,
                ExceptionRegionKind.Filter => 1u,
                ExceptionRegionKind.Finally => 2u,
                ExceptionRegionKind.Fault => 3u,
                _ => throw new NotSupportedException($"emit-patch: {site} — unsupported exception region kind {r.Kind}"),
            };
            uint catchTypeRef = 0xFFFFFFFFu;
            if (r.Kind == ExceptionRegionKind.Catch)
            {
                // The catch type must be an AOT base-image type, except in an image
                // built in this process.
                if (r.CatchType.Kind == HandleKind.TypeReference)
                    catchTypeRef = ImportRef(TypeImportOf(w, typeImports,
                        compilation.ExternalTypeRef(module, (TypeReferenceHandle)r.CatchType).ExternalName!));
                else if (w.Runtime?.Live is not null)
                    catchTypeRef = EncodeSlot(compilation, w, typeImports, typeIndex,
                        DecodeTypeToken(compilation, m, SRME.GetToken(r.CatchType), site), site, "catch").EntityRef;
                else
                    throw new NotSupportedException($"emit-patch: {site} — catch type must be an AOT base-image type");
            }
            ehRegions.Add(new EHRegion
            {
                Kind = kind,
                TryStart = (uint)IndexAt(r.TryOffset, "try region"),
                TryEnd = (uint)EndIndexAt(r.TryOffset + r.TryLength, "try region"),
                HandlerStart = (uint)IndexAt(r.HandlerOffset, "handler region"),
                HandlerEnd = (uint)EndIndexAt(r.HandlerOffset + r.HandlerLength, "handler region"),
                FilterStart = r.Kind == ExceptionRegionKind.Filter
                    ? (uint)IndexAt(r.FilterOffset, "filter region") : 0xFFFFFFFFu,
                CatchTypeRef = catchTypeRef,
            });
        }

        // Register-form emission state (--patch-regcode). Arms buffer RegInsn
        // records here instead of calling w.AddInsn; branch/leave targets and
        // EH boundaries stay IL instruction indices during the walk and are
        // remapped through ilToReg at flush (nop/pop emit no record, so the
        // two streams number instructions differently). RegOf gives the eval
        // temp's register at abstract depth d.
        var regBuf = new List<RegInsn>();
        var ilToReg = regCode ? new int[insns.Count + 1] : Array.Empty<int>();
        int slotCount = frame.Args.Length + frame.Locals.Length;
        uint RegOf(int depth) => (uint)(slotCount + depth);

        // An argument or local whose address is taken is kept in its storage form,
        // the one every pointer access reads and writes. These kinds have no other.
        var inStorage = new bool[slotCount];
        SlotType SlotAt(int register) => register < frame.Args.Length
            ? frame.Args[register] : frame.Locals[register - frame.Args.Length];
        void KeepInStorage(int register)
        {
            if ((uint)register < (uint)slotCount)
                inStorage[register] = SlotAt(register).Storage is not (ElemKind.Ref or ElemKind.I8 or ElemKind.R8 or ElemKind.Struct);
        }

        // Leader pre-scan: mark every branch/leave target and EH boundary. In
        // the register stream a control transfer must land on a record
        // boundary — ilToReg pins one per IL instruction, so this is a flush
        // -time consistency check and the fence the copy-propagation peephole
        // in Reg respects (no fold across a point an edge can land on).
        var isLeader = new bool[insns.Count + 1];
        bool[]? isTarget = null;
        if (regCode)
        {
            foreach (var insn in insns)
            {
                switch (insn.OpCode)
                {
                    case ILOpCode.Br: case ILOpCode.Br_s:
                    case ILOpCode.Brtrue: case ILOpCode.Brtrue_s:
                    case ILOpCode.Brfalse: case ILOpCode.Brfalse_s:
                    case ILOpCode.Beq: case ILOpCode.Beq_s:
                    case ILOpCode.Bge: case ILOpCode.Bge_s:
                    case ILOpCode.Bgt: case ILOpCode.Bgt_s:
                    case ILOpCode.Ble: case ILOpCode.Ble_s:
                    case ILOpCode.Blt: case ILOpCode.Blt_s:
                    case ILOpCode.Bne_un: case ILOpCode.Bne_un_s:
                    case ILOpCode.Bge_un: case ILOpCode.Bge_un_s:
                    case ILOpCode.Bgt_un: case ILOpCode.Bgt_un_s:
                    case ILOpCode.Ble_un: case ILOpCode.Ble_un_s:
                    case ILOpCode.Blt_un: case ILOpCode.Blt_un_s:
                    case ILOpCode.Leave: case ILOpCode.Leave_s:
                        if (indexOf.TryGetValue((int)insn.Operand, out int target))
                            isLeader[target] = true;
                        break;
                    case ILOpCode.Switch:
                        foreach (int offset in insn.SwitchTargets!)
                            if (indexOf.TryGetValue(offset, out int arm))
                                isLeader[arm] = true;
                        break;
                    case ILOpCode.Ldarga: case ILOpCode.Ldarga_s:
                        KeepInStorage((int)insn.Operand);
                        break;
                    case ILOpCode.Ldloca: case ILOpCode.Ldloca_s:
                        KeepInStorage(frame.Args.Length + (int)insn.Operand);
                        break;
                }
            }
            isTarget = (bool[])isLeader.Clone();
            foreach (var r in ehRegions)
            {
                isLeader[(int)r.TryStart] = true;
                isLeader[(int)r.TryEnd] = true;
                isLeader[(int)r.HandlerStart] = true;
                isLeader[(int)r.HandlerEnd] = true;
                if (r.Kind == 1u)
                    isLeader[(int)r.FilterStart] = true;
            }
        }

        // Abstract stack simulation state. entryState[i] is the eval-stack
        // shape on entry to instruction i — recorded when first reached in the
        // linear pass or when targeted by a branch, then verified on every
        // other edge into i.
        var entryState = new SlotKind[insns.Count][];
        var stack = new List<SlotKind>();
        // The int32 range known for each entry pushed since the last leader, and
        // for the entry popped last: a store into a narrower slot normalizes the
        // value only when it may lie outside the slot's range.
        var ranges = new List<(int Min, int Max)>();
        var popped = AnyInt;
        bool reachable = true;
        // The register temp extent includes eval depth and validated call-window
        // bases. It is returned as maxStack only under regCode.
        int simMax = 0;

        // Copy-propagation peephole state (register form). regFoldFence is
        // true while a leader lies between the last buffered record and the
        // one being emitted — an incoming edge can land in the gap, so no
        // fold may reach across it. regCurIl is the IL index driving the
        // current emission, for ilToReg repair when a fold deletes a record.
        bool regFoldFence = true;
        int regCurIl = 0;
        void RemoveLastReg()
        {
            // Deleting the last record shifts the boundary that the current
            // IL instruction — and any zero-record IL instructions since the
            // deleted record's — were pinned to; walk the (monotone) map back
            // down onto the deleted index.
            int delIdx = regBuf.Count - 1;
            regBuf.RemoveAt(delIdx);
            for (int k = regCurIl; k >= 0 && ilToReg[k] > delIdx; k--)
                ilToReg[k]--;
        }
        void Reg(RegOp op, uint r0 = 0xFF, uint r1 = 0xFF, uint a = 0, uint b = 0, bool targetFixup = false)
        {
            // A void zero-argument call still carries a validated window base.
            if (op is RegOp.R_CALL or RegOp.R_CALLVIRT)
            {
                int windowExtent = (int)r0 - slotCount + 1;
                if (windowExtent > simMax)
                    simMax = windowExtent;
            }
            var rec = new RegInsn
            {
                Op = op, R0 = (byte)r0, R1 = (byte)r1, A = a, B = b,
                TargetFixup = targetFixup, FenceBefore = regFoldFence,
            };
            regFoldFence = false;
            // Copy-propagation peephole against the last buffered record only:
            // adjacency is the safety argument (nothing can touch the copied
            // value in between — zero-record IL never pushes), and the fence
            // keeps every incoming edge out of the folded pair. The call
            // family joins neither direction: its r0 is a window base
            // (argument windows must stay contiguous temps, and the result
            // write is not a free dst field), so it exposes no source fields
            // and no plain destination.
            while (!rec.FenceBefore && regBuf.Count > 0)
            {
                var prev = regBuf[regBuf.Count - 1];
                // Load fold: prev copied an arg/local into an eval temp that
                // this record consumes and leaves dead — read the slot
                // directly and drop the copy. The temp is provably dead when
                // it sits at or above the current abstract depth (popped
                // operands live there; only dup reads below the top without
                // popping, and its source depth fails the bound) or when this
                // record's own destination overwrites it.
                bool tempDead = prev.R0 >= RegOf(stack.Count)
                    || (RegOpFold.WritesR0(rec.Op) && rec.R0 == prev.R0);
                if (prev.Op == RegOp.R_MOV && prev.R1 < slotCount && tempDead
                    && RegReadsSrc(rec, prev.R0))
                {
                    RegRewriteSrc(ref rec, prev.R0, prev.R1);
                    rec.FenceBefore = prev.FenceBefore; // now spans the deleted record's gap
                    RemoveLastReg();
                    continue; // the rewrite may expose another foldable copy
                }
                // Store fold: this record is a stloc/starg copy of the temp
                // prev just produced (the copy pops it dead) — retarget
                // prev's destination to the slot and bake no record at all.
                // The register equality is also the adjacency proof: an
                // intervening zero-record pop leaves the depths disagreeing.
                if (rec.Op == RegOp.R_MOV && rec.R0 < slotCount && rec.R1 >= slotCount
                    && RegOpFold.WritesR0(prev.Op) && prev.R0 == rec.R1)
                {
                    prev.R0 = rec.R0;
                    regBuf[regBuf.Count - 1] = prev;
                    return;
                }
                break;
            }
            regBuf.Add(rec);
        }

        // Both the search pass (filter) and the selected catch enter with the
        // original exception in slot zero. The filter has no normal CFG edges
        // into or out of its instruction range.
        EHRegion?[]? filterAt = null;
        foreach (var r in ehRegions)
        {
            entryState[r.HandlerStart] = r.IsCatchHandler
                ? new[] { SlotKind.Ref }
                : Array.Empty<SlotKind>();
            if (r.Kind != 1u)
                continue;
            if (r.FilterStart >= r.HandlerStart || insns[(int)r.HandlerStart - 1].OpCode != ILOpCode.Endfilter)
                throw new NotSupportedException($"emit-patch: {site} — filter must end with endfilter before its handler");
            entryState[r.FilterStart] = entryState[r.HandlerStart];
            filterAt ??= new EHRegion?[insns.Count];
            for (uint k = r.FilterStart; k < r.HandlerStart; k++)
            {
                if (filterAt[k] is not null)
                    throw new NotSupportedException($"emit-patch: {site} — overlapping filter bodies");
                filterAt[k] = r;
            }
        }
        if (filterAt is not null)
        {
            foreach (var r in ehRegions)
                if (filterAt[r.TryStart] is not null || filterAt[r.HandlerStart] is not null)
                    throw new NotSupportedException($"emit-patch: {site} — nested exception regions inside a filter are not supported");
        }

        SlotKind Pop(int offset)
        {
            if (stack.Count == 0)
                throw new NotSupportedException($"emit-patch: {site} — eval-stack underflow at IL_{offset:X4} (unsupported IL shape)");
            var k = stack[stack.Count - 1];
            popped = TopRange();
            stack.RemoveAt(stack.Count - 1);
            return k;
        }
        (int Min, int Max) TopRange() => stack.Count <= ranges.Count ? ranges[stack.Count - 1] : AnyInt;
        void Push(SlotKind k, (int Min, int Max)? range = null)
        {
            if (ranges.Count > stack.Count)
                ranges.RemoveRange(stack.Count, ranges.Count - stack.Count);
            while (ranges.Count < stack.Count)
                ranges.Add(AnyInt);
            ranges.Add(range ?? AnyInt);
            stack.Add(k);
            if (stack.Count > simMax)
                simMax = stack.Count;
        }
        void PushSlot(SlotType slot) => Push(slot.Kind, RangeOf(slot.Storage));
        // Register form: moves the entry popped last into dst, in the normal form of `to`.
        void Store(SlotType to, uint dst)
        {
            var range = RangeOf(to.Storage);
            if (popped.Min >= range.Min && popped.Max <= range.Max)
            {
                if (dst != RegOf(stack.Count))
                    Reg(RegOp.R_MOV, r0: dst, r1: RegOf(stack.Count));
                return;
            }
            var narrow = to.Storage switch
            {
                ElemKind.I1 => PrimitiveTypeCode.SByte,
                ElemKind.U1 => PrimitiveTypeCode.Byte,
                ElemKind.I2 => PrimitiveTypeCode.Int16,
                _ => PrimitiveTypeCode.UInt16,
            };
            Reg(RegOp.R_CONV, r0: dst, r1: RegOf(stack.Count), a: (uint)SlotKind.I32, b: (uint)narrow);
        }
        // Register form: pushes an argument or local, and moves the entry popped last into one.
        void LoadRegister(int register)
        {
            if (SlotAt(register).Storage == ElemKind.Struct)
                Reg(RegOp.R_CLONE, r0: RegOf(stack.Count), r1: (uint)register);
            else if (inStorage[register])
                Reg(RegOp.R_LDIND, r0: RegOf(stack.Count), r1: (uint)register, b: (uint)SlotAt(register).Storage | IndirectRegister);
            else
                Reg(RegOp.R_MOV, r0: RegOf(stack.Count), r1: (uint)register);
        }
        void StoreRegister(int register)
        {
            if (SlotAt(register).Storage == ElemKind.Struct)
                Reg(RegOp.R_BOXCOPY, r0: (uint)register, r1: RegOf(stack.Count));
            else if (inStorage[register])
                Reg(RegOp.R_STIND, r0: (uint)register, r1: RegOf(stack.Count), b: (uint)SlotAt(register).Storage | IndirectRegister);
            else
                Store(SlotAt(register), (uint)register);
        }
        // Pops a value into a position of the given kind, which rounds a float64 to the float32
        // it declares.
        bool PopInto(SlotKind kind, int offset)
        {
            var from = Pop(offset);
            if (!regCode || !IsFloat(from) || !IsFloat(kind))
                return Assignable(from, kind);
            if (from == SlotKind.F64 && kind == SlotKind.F32)
                Reg(RegConvOp(ILOpCode.Conv_r4, from), r0: RegOf(stack.Count), r1: RegOf(stack.Count));
            return true;
        }
        // As CoreCLR does, an unsigned branch or checked operation on a native int extends the
        // int32 it is combined with by zeros. Every other operation extends it by the sign.
        void ExtendUnsigned(SlotKind a, SlotKind b)
        {
            if (a == b || a != SlotKind.I32 && b != SlotKind.I32)
                return;
            uint operand = RegOf(stack.Count + (a == SlotKind.I32 ? 0 : 1));
            Reg(RegOp.R_CONV, r0: operand, r1: operand, a: (uint)SlotKind.I32, b: (uint)PrimitiveTypeCode.UIntPtr | ConvUnsigned);
        }
        void PopAddress(Instruction insn)
        {
            if (Pop(insn.Offset) != SlotKind.Ptr)
                throw new NotSupportedException($"emit-patch: {site} — {insn.OpCode} through an address that is no managed pointer is not supported yet at IL_{insn.Offset:X4}");
        }
        // Pops a call's arguments, last first, normalizing them inside the call window.
        void PopArgs(IReadOnlyList<SlotType> args, int offset, string what)
        {
            for (int p = args.Count - 1; p >= 0; p--)
            {
                if (!PopInto(args[p].Kind, offset))
                    throw new NotSupportedException($"emit-patch: {site} — {what} argument kind mismatch at IL_{offset:X4}");
                if (regCode && args[p].Kind == SlotKind.I32)
                    Store(args[p], RegOf(stack.Count));
            }
        }
        // A field of a value type is reached through an address: of the value on the stack,
        // of a box, or the pointer itself.
        void ValueReceiver(SlotKind kind, uint register, Instruction insn, string what)
        {
            if (kind is SlotKind.Struct or SlotKind.Ref)
                Reg(RegOp.R_BOXADDR, r0: register, r1: register);
            else if (kind != SlotKind.Ptr)
                throw new NotSupportedException($"emit-patch: {site} — {what} receiver is not a value type at IL_{insn.Offset:X4}");
        }
        uint TypeOperand(TypeDesc type, string what, int offset)
        {
            switch (type.Kind)
            {
                case TypeKind.Primitive when regCode && ClassifyPrimitive(type.Primitive) is not null:
                    return PrimRef(type.Primitive);
                case TypeKind.Primitive when type.Primitive != PrimitiveTypeCode.Void:
                    return ImportRef(TypeImportOf(w, typeImports, "System." + type.Primitive));
                case TypeKind.External:
                    compilation.RuntimeImports?.Scope(type);
                    return ImportRef(TypeImportOf(w, typeImports, type.ExternalName!));
                case TypeKind.ExternalGeneric:
                    return ImportRef(TypeImportOf(w, typeImports, type.ExternalName!));
                case TypeKind.SZArray:
                case TypeKind.MDArray:
                    return EncodeSlot(compilation, w, typeImports, typeIndex, type, site, what).EntityRef;
                case TypeKind.Class when !type.Class!.IsValueType && typeIndex.TryGetValue(type.Class, out uint patchType):
                    return patchType;
                // A class of a -r reference is in the base image, not in the patch.
                case TypeKind.Class when type.Class!.Module != module && type.Class.Context.TypeArgs.Length == 0:
                    return ImportRef(TypeImportOf(w, typeImports, Compilation.ReflectionTypeName(type.Class)));
                default:
                    throw new NotSupportedException($"emit-patch: {site} — {what} target {type} is not supported yet at IL_{offset:X4}");
            }
        }
        // Offline, nothing tells an external value type from a class.
        SlotType ValueSlot(TypeDesc type, string what, int offset) =>
            (compilation.RuntimeImports is not null || type.Kind is not (TypeKind.External or TypeKind.ExternalGeneric))
            && SlotOf(compilation, type) is { } slot ? slot
                : throw new NotSupportedException($"emit-patch: {site} — {what} type {type} is not supported yet at IL_{offset:X4}");
        void Convert(SlotKind from, PrimitiveTypeCode to, uint mode)
        {
            Reg(RegOp.R_CONV, r0: RegOf(stack.Count), r1: RegOf(stack.Count), a: (uint)from, b: (uint)to | mode);
            PushSlot(ClassifyPrimitive(to)!.Value);
        }
        // Whether a path fits the state others entered a block with. A block that is not converted
        // yet takes a float32 and a float64 as a float64, the form both slots have.
        bool Meets(SlotKind[] entry, IReadOnlyList<SlotKind> state, bool converted)
        {
            if (entry.Length != state.Count)
                return false;
            for (int i = 0; i < entry.Length; i++)
            {
                if (entry[i] == state[i])
                    continue;
                if (!regCode || !IsFloat(entry[i]) || !IsFloat(state[i]) || converted && entry[i] == SlotKind.F32)
                    return false;
                entry[i] = SlotKind.F64;
            }
            return true;
        }
        // Records/verifies the current stack shape as the entry state of a
        // branch target and returns the target's absolute instruction index.
        uint Branch(int targetOffset, int atOffset)
        {
            if (!indexOf.TryGetValue(targetOffset, out int t))
                throw new NotSupportedException($"emit-patch: {site} — branch target inside an instruction at IL_{atOffset:X4}");
            if (filterAt is not null && filterAt[indexOf[atOffset]] != filterAt[t])
                throw new NotSupportedException($"emit-patch: {site} — branch across a filter boundary at IL_{atOffset:X4}");
            var state = stack.ToArray();
            if (entryState[t] is { } existing)
            {
                if (!Meets(existing, state, converted: t <= indexOf[atOffset]))
                    throw new NotSupportedException($"emit-patch: {site} — eval-stack shapes disagree at a control-flow merge (IL_{targetOffset:X4})");
            }
            else
            {
                entryState[t] = state;
            }
            return (uint)t;
        }

        // Arguments arrive in slot form. No edge or region covers these records.
        for (int r = 0; r < frame.Args.Length; r++)
            if (inStorage[r])
                Reg(RegOp.R_STIND, r0: (uint)r, r1: (uint)r, b: (uint)frame.Args[r].Storage | IndirectRegister);
        // Every struct local owns a zeroed box for the whole method, which its address names.
        for (int r = frame.Args.Length; regCode && r < slotCount; r++)
            if (SlotAt(r).Storage == ElemKind.Struct)
                Reg(RegOp.R_NEWSTRUCT, r0: (uint)r, a: frame.SlotRefs[r]);
        regFoldFence = true;

        TypeDesc? constrained = null; // the operand of the prefix just before a callvirt
        for (int i = 0; i < insns.Count; i++)
        {
            var insn = insns[i];
            var filter = filterAt?[i];
            if (filter is not null && ((filter.FilterStart == (uint)i && reachable)
                || insn.OpCode is ILOpCode.Leave or ILOpCode.Leave_s or ILOpCode.Ret or ILOpCode.Endfinally or ILOpCode.Rethrow))
                throw new NotSupportedException($"emit-patch: {site} — invalid filter control flow at IL_{insn.Offset:X4}");
            if (regCode)
            {
                ilToReg[i] = regBuf.Count;
                regCurIl = i;
                if (isLeader[i])
                {
                    regFoldFence = true;
                    ranges.Clear();
                }
            }
            if (entryState[i] is { } snap)
            {
                if (!reachable)
                {
                    stack.Clear();
                    stack.AddRange(snap);
                    if (stack.Count > simMax)
                        simMax = stack.Count; // e.g. a catch handler's entry depth of 1
                    reachable = true;
                }
                else if (!Meets(snap, stack, converted: false))
                {
                    throw new NotSupportedException($"emit-patch: {site} — eval-stack shapes disagree at a control-flow merge (IL_{insn.Offset:X4})");
                }
                else
                {
                    stack.Clear();
                    stack.AddRange(snap);
                }
            }
            else if (!reachable && isTarget is not null && !isTarget[i])
            {
                continue; // No edge enters here, as when a generator ends every body with ret.
            }
            else if (!reachable)
            {
                // Not fall-through-reachable and not yet targeted by a forward
                // branch: the entry of a block only reached by a later backward
                // branch — e.g. a loop body the compiler laid out before its
                // condition. Compiler output enters such blocks with an empty
                // eval stack; assume that and let the branch edge verify it
                // when it arrives (a mismatch is rejected at the merge).
                stack.Clear();
                reachable = true;
                entryState[i] = Array.Empty<SlotKind>();
            }
            else
            {
                entryState[i] = stack.ToArray();
            }

            switch (insn.OpCode)
            {
                case ILOpCode.Nop:
                    if (!regCode) // no register record: nothing to do
                        w.AddInsn((uint)ILOpCode.Nop, 0, 0, 0);
                    break;

                case ILOpCode.Ldc_i4_m1:
                case ILOpCode.Ldc_i4_0:
                case ILOpCode.Ldc_i4_1:
                case ILOpCode.Ldc_i4_2:
                case ILOpCode.Ldc_i4_3:
                case ILOpCode.Ldc_i4_4:
                case ILOpCode.Ldc_i4_5:
                case ILOpCode.Ldc_i4_6:
                case ILOpCode.Ldc_i4_7:
                case ILOpCode.Ldc_i4_8:
                {
                    uint value = unchecked((uint)((int)insn.OpCode - (int)ILOpCode.Ldc_i4_0));
                    if (regCode)
                        Reg(RegOp.R_LDC_I32, r0: RegOf(stack.Count), a: value);
                    else
                        w.AddInsn((uint)ILOpCode.Ldc_i4, 0, value, 0);
                    Push(SlotKind.I32, (unchecked((int)value), unchecked((int)value)));
                    break;
                }
                case ILOpCode.Ldc_i4_s:
                case ILOpCode.Ldc_i4:
                    if (regCode)
                        Reg(RegOp.R_LDC_I32, r0: RegOf(stack.Count), a: unchecked((uint)(int)insn.Operand));
                    else
                        w.AddInsn((uint)ILOpCode.Ldc_i4, 0, unchecked((uint)(int)insn.Operand), 0);
                    Push(SlotKind.I32, ((int)insn.Operand, (int)insn.Operand));
                    break;
                case ILOpCode.Ldc_i8:
                {
                    ulong bits = unchecked((ulong)insn.Operand);
                    if (regCode)
                        Reg(RegOp.R_LDC_I64, r0: RegOf(stack.Count), a: (uint)bits, b: (uint)(bits >> 32));
                    else
                        w.AddInsn((uint)ILOpCode.Ldc_i8, 0, (uint)bits, (uint)(bits >> 32));
                    Push(SlotKind.I64);
                    break;
                }
                case ILOpCode.Ldc_r4:
                {
                    uint bits = unchecked((uint)BitConverter.SingleToInt32Bits((float)insn.FloatOperand));
                    if (regCode)
                        Reg(RegOp.R_LDC_R4, r0: RegOf(stack.Count), a: bits);
                    else
                        w.AddInsn((uint)ILOpCode.Ldc_r4, 0, bits, 0);
                    Push(SlotKind.F32);
                    break;
                }
                case ILOpCode.Ldc_r8:
                {
                    ulong bits = unchecked((ulong)BitConverter.DoubleToInt64Bits(insn.FloatOperand));
                    if (regCode)
                        Reg(RegOp.R_LDC_R8, r0: RegOf(stack.Count), a: (uint)bits, b: (uint)(bits >> 32));
                    else
                        w.AddInsn((uint)ILOpCode.Ldc_r8, 0, (uint)bits, (uint)(bits >> 32));
                    Push(SlotKind.F64);
                    break;
                }

                case ILOpCode.Ldarg_0:
                case ILOpCode.Ldarg_1:
                case ILOpCode.Ldarg_2:
                case ILOpCode.Ldarg_3:
                case ILOpCode.Ldarg_s:
                case ILOpCode.Ldarg:
                {
                    int slot = insn.OpCode >= ILOpCode.Ldarg_0 && insn.OpCode <= ILOpCode.Ldarg_3
                        ? (int)insn.OpCode - (int)ILOpCode.Ldarg_0
                        : (int)insn.Operand;
                    if (slot >= frame.Args.Length)
                        throw new NotSupportedException($"emit-patch: {site} — argument slot {slot} out of range");
                    if (regCode) // args live at regs[0..argCount)
                        LoadRegister(slot);
                    else
                        w.AddInsn((uint)ILOpCode.Ldarg, 0, (uint)slot, 0);
                    PushSlot(frame.Args[slot]);
                    break;
                }
                case ILOpCode.Starg_s:
                case ILOpCode.Starg:
                {
                    int slot = (int)insn.Operand;
                    if (slot >= frame.Args.Length)
                        throw new NotSupportedException($"emit-patch: {site} — argument slot {slot} out of range");
                    if (!PopInto(frame.Args[slot].Kind, insn.Offset))
                        throw new NotSupportedException($"emit-patch: {site} — starg operand kind mismatch at IL_{insn.Offset:X4}");
                    if (regCode)
                        StoreRegister(slot);
                    else
                        w.AddInsn((uint)ILOpCode.Starg, 0, (uint)slot, 0);
                    break;
                }
                case ILOpCode.Ldloc_0:
                case ILOpCode.Ldloc_1:
                case ILOpCode.Ldloc_2:
                case ILOpCode.Ldloc_3:
                case ILOpCode.Ldloc_s:
                case ILOpCode.Ldloc:
                {
                    int slot = insn.OpCode >= ILOpCode.Ldloc_0 && insn.OpCode <= ILOpCode.Ldloc_3
                        ? (int)insn.OpCode - (int)ILOpCode.Ldloc_0
                        : (int)insn.Operand;
                    if (slot >= frame.Locals.Length)
                        throw new NotSupportedException($"emit-patch: {site} — local slot {slot} out of range");
                    if (regCode) // locals live at regs[argCount + localIdx]
                        LoadRegister(frame.Args.Length + slot);
                    else
                        w.AddInsn((uint)ILOpCode.Ldloc, 0, (uint)slot, 0);
                    PushSlot(frame.Locals[slot]);
                    break;
                }
                case ILOpCode.Stloc_0:
                case ILOpCode.Stloc_1:
                case ILOpCode.Stloc_2:
                case ILOpCode.Stloc_3:
                case ILOpCode.Stloc_s:
                case ILOpCode.Stloc:
                {
                    int slot = insn.OpCode >= ILOpCode.Stloc_0 && insn.OpCode <= ILOpCode.Stloc_3
                        ? (int)insn.OpCode - (int)ILOpCode.Stloc_0
                        : (int)insn.Operand;
                    if (slot >= frame.Locals.Length)
                        throw new NotSupportedException($"emit-patch: {site} — local slot {slot} out of range");
                    if (!PopInto(frame.Locals[slot].Kind, insn.Offset))
                        throw new NotSupportedException($"emit-patch: {site} — stloc operand kind mismatch at IL_{insn.Offset:X4}");
                    if (regCode)
                        StoreRegister(frame.Args.Length + slot);
                    else
                        w.AddInsn((uint)ILOpCode.Stloc, 0, (uint)slot, 0);
                    break;
                }

                case ILOpCode.Dup:
                {
                    if (stack.Count == 0)
                        throw new NotSupportedException($"emit-patch: {site} — eval-stack underflow at IL_{insn.Offset:X4} (unsupported IL shape)");
                    if (regCode)
                        Reg(stack[stack.Count - 1] == SlotKind.Struct ? RegOp.R_CLONE : RegOp.R_MOV,
                            r0: RegOf(stack.Count), r1: RegOf(stack.Count - 1));
                    else
                        w.AddInsn((uint)ILOpCode.Dup, 0, 0, 0);
                    Push(stack[stack.Count - 1], TopRange());
                    break;
                }
                case ILOpCode.Pop:
                    Pop(insn.Offset);
                    if (!regCode) // no register record: the temp just goes dead
                        w.AddInsn((uint)ILOpCode.Pop, 0, 0, 0);
                    break;

                case ILOpCode.Ldstr:
                {
                    string value = module.Reader.GetUserString(SRME.UserStringHandle(insn.Token));
                    uint strOff = w.InternUserString(value);
                    if (regCode)
                        Reg(RegOp.R_LDSTR, r0: RegOf(stack.Count), a: strOff);
                    else
                        w.AddInsn((uint)ILOpCode.Ldstr, 0, strOff, 0);
                    Push(SlotKind.Ref);
                    break;
                }
                case ILOpCode.Ldnull:
                    if (regCode)
                        Reg(RegOp.R_LDNULL, r0: RegOf(stack.Count));
                    else
                        w.AddInsn((uint)ILOpCode.Ldnull, 0, 0, 0);
                    Push(SlotKind.Ref);
                    break;

                case ILOpCode.Br:
                case ILOpCode.Br_s:
                {
                    uint target = Branch((int)insn.Operand, insn.Offset);
                    if (regCode)
                        Reg(RegOp.R_BR, a: target, targetFixup: true);
                    else
                        w.AddInsn((uint)ILOpCode.Br, 0, target, 0);
                    reachable = false;
                    stack.Clear();
                    break;
                }
                case ILOpCode.Brtrue:
                case ILOpCode.Brtrue_s:
                case ILOpCode.Brfalse:
                case ILOpCode.Brfalse_s:
                {
                    var k = Pop(insn.Offset);
                    if (k is SlotKind.F32 or SlotKind.F64)
                        throw new NotSupportedException($"emit-patch: {site} — brtrue/brfalse on a float operand at IL_{insn.Offset:X4}");
                    bool isTrue = insn.OpCode is ILOpCode.Brtrue or ILOpCode.Brtrue_s;
                    uint target = Branch((int)insn.Operand, insn.Offset);
                    if (regCode)
                    {
                        var op = k switch
                        {
                            SlotKind.I64 or SlotKind.I => isTrue ? RegOp.R_BRTRUE_I64 : RegOp.R_BRFALSE_I64,
                            SlotKind.Ref or SlotKind.Ptr => isTrue ? RegOp.R_BRTRUE_REF : RegOp.R_BRFALSE_REF,
                            _ => isTrue ? RegOp.R_BRTRUE_I32 : RegOp.R_BRFALSE_I32,
                        };
                        Reg(op, r0: RegOf(stack.Count), a: target, targetFixup: true);
                    }
                    else
                    {
                        w.AddInsn(isTrue ? (uint)ILOpCode.Brtrue : (uint)ILOpCode.Brfalse, 0, target, (uint)k);
                    }
                    break;
                }
                case ILOpCode.Beq:
                case ILOpCode.Beq_s:
                case ILOpCode.Bge:
                case ILOpCode.Bge_s:
                case ILOpCode.Bgt:
                case ILOpCode.Bgt_s:
                case ILOpCode.Ble:
                case ILOpCode.Ble_s:
                case ILOpCode.Blt:
                case ILOpCode.Blt_s:
                case ILOpCode.Bne_un:
                case ILOpCode.Bne_un_s:
                case ILOpCode.Bge_un:
                case ILOpCode.Bge_un_s:
                case ILOpCode.Bgt_un:
                case ILOpCode.Bgt_un_s:
                case ILOpCode.Ble_un:
                case ILOpCode.Ble_un_s:
                case ILOpCode.Blt_un:
                case ILOpCode.Blt_un_s:
                {
                    var b = Pop(insn.Offset);
                    var a = Pop(insn.Offset);
                    if (CommonKind(a, b, regCode) is not { } kind)
                        throw new NotSupportedException($"emit-patch: {site} — comparison operand kinds disagree at IL_{insn.Offset:X4}");
                    var canon = ILDecoder.CanonicalBranch(insn.OpCode);
                    if (IsPointer(a) && canon is not (ILOpCode.Beq or ILOpCode.Bne_un))
                        throw new NotSupportedException($"emit-patch: {site} — ordered comparison on references at IL_{insn.Offset:X4}");
                    if (canon is ILOpCode.Bne_un or ILOpCode.Bge_un or ILOpCode.Bgt_un or ILOpCode.Ble_un or ILOpCode.Blt_un)
                        ExtendUnsigned(a, b);
                    uint target = Branch((int)insn.Operand, insn.Offset);
                    if (regCode) // operands at their pre-pop depths
                        Reg(RegBrCmpOp(canon, kind), r0: RegOf(stack.Count), r1: RegOf(stack.Count + 1),
                            a: target, targetFixup: true);
                    else
                        w.AddInsn((uint)canon, 0, target, (uint)a);
                    break;
                }

                case ILOpCode.Add:
                case ILOpCode.Sub:
                case ILOpCode.Mul:
                case ILOpCode.Div:
                case ILOpCode.Div_un:
                case ILOpCode.Rem:
                case ILOpCode.Rem_un:
                case ILOpCode.And:
                case ILOpCode.Or:
                case ILOpCode.Xor:
                {
                    var b = Pop(insn.Offset);
                    var a = Pop(insn.Offset);
                    if (CommonKind(a, b, regCode) is not { } kind)
                        throw new NotSupportedException($"emit-patch: {site} — arithmetic operand kinds disagree at IL_{insn.Offset:X4}");
                    if (IsPointer(a))
                        throw new NotSupportedException($"emit-patch: {site} — arithmetic on references at IL_{insn.Offset:X4}");
                    bool intOnly = insn.OpCode is ILOpCode.Div_un or ILOpCode.Rem_un
                        or ILOpCode.And or ILOpCode.Or or ILOpCode.Xor;
                    if (intOnly && IsFloat(kind))
                        throw new NotSupportedException($"emit-patch: {site} — integer-only operation on floats at IL_{insn.Offset:X4}");
                    if (kind == SlotKind.I)
                        Reg(RegOp.R_BIN, r0: RegOf(stack.Count), r1: RegOf(stack.Count),
                            a: RegOf(stack.Count + 1), b: (uint)insn.OpCode | (uint)kind << 16);
                    else if (regCode) // dst overwrites the first operand's temp
                        Reg(RegBinOp(insn.OpCode, kind), r0: RegOf(stack.Count), r1: RegOf(stack.Count),
                            a: RegOf(stack.Count + 1));
                    else
                        w.AddInsn((uint)insn.OpCode, 0, (uint)a, 0);
                    Push(kind);
                    break;
                }
                case ILOpCode.Add_ovf when regCode:
                case ILOpCode.Add_ovf_un when regCode:
                case ILOpCode.Sub_ovf when regCode:
                case ILOpCode.Sub_ovf_un when regCode:
                case ILOpCode.Mul_ovf when regCode:
                case ILOpCode.Mul_ovf_un when regCode:
                {
                    var b = Pop(insn.Offset);
                    var a = Pop(insn.Offset);
                    if (CommonKind(a, b, regCode) is not { } kind || IsFloat(kind) || IsPointer(kind))
                        throw new NotSupportedException($"emit-patch: {site} — overflow-checked arithmetic needs two integers of one kind at IL_{insn.Offset:X4}");
                    if (insn.OpCode is ILOpCode.Add_ovf_un or ILOpCode.Sub_ovf_un or ILOpCode.Mul_ovf_un)
                        ExtendUnsigned(a, b);
                    Reg(RegOp.R_BIN, r0: RegOf(stack.Count), r1: RegOf(stack.Count),
                        a: RegOf(stack.Count + 1), b: (uint)insn.OpCode | (uint)kind << 16);
                    Push(kind);
                    break;
                }
                case ILOpCode.Shl:
                case ILOpCode.Shr:
                case ILOpCode.Shr_un:
                {
                    var amount = Pop(insn.Offset);
                    var value = Pop(insn.Offset);
                    if (!Assignable(amount, SlotKind.I) || value is not (SlotKind.I32 or SlotKind.I64 or SlotKind.I))
                        throw new NotSupportedException($"emit-patch: {site} — unsupported shift operand kinds at IL_{insn.Offset:X4}");
                    if (value == SlotKind.I)
                    {
                        Reg(RegOp.R_BIN, r0: RegOf(stack.Count), r1: RegOf(stack.Count),
                            a: RegOf(stack.Count + 1), b: (uint)insn.OpCode | (uint)value << 16);
                    }
                    else if (regCode)
                    {
                        var op = insn.OpCode switch
                        {
                            ILOpCode.Shl => RegOp.R_SHL_I32,
                            ILOpCode.Shr => RegOp.R_SHR_I32,
                            _ => RegOp.R_SHR_UN_I32,
                        };
                        Reg((RegOp)((int)op + (value == SlotKind.I64 ? 1 : 0)), r0: RegOf(stack.Count),
                            r1: RegOf(stack.Count), a: RegOf(stack.Count + 1));
                    }
                    else
                    {
                        w.AddInsn((uint)insn.OpCode, 0, (uint)value, 0);
                    }
                    Push(value);
                    break;
                }
                case ILOpCode.Neg:
                {
                    var k = Pop(insn.Offset);
                    if (IsPointer(k))
                        throw new NotSupportedException($"emit-patch: {site} — neg on a reference at IL_{insn.Offset:X4}");
                    if (k == SlotKind.I)
                    {
                        // The minimum value of a 32-bit native int negates out of its normal form.
                        Reg(RegOp.R_NEG_I64, r0: RegOf(stack.Count), r1: RegOf(stack.Count));
                        Convert(SlotKind.I64, PrimitiveTypeCode.IntPtr, 0);
                        break;
                    }
                    if (regCode) // the unary block is laid out in SlotKind order
                        Reg((RegOp)((int)RegOp.R_NEG_I32 + (int)k), r0: RegOf(stack.Count), r1: RegOf(stack.Count));
                    else
                        w.AddInsn((uint)ILOpCode.Neg, 0, (uint)k, 0);
                    Push(k);
                    break;
                }
                case ILOpCode.Not:
                {
                    var k = Pop(insn.Offset);
                    if (k is not (SlotKind.I32 or SlotKind.I64 or SlotKind.I))
                        throw new NotSupportedException($"emit-patch: {site} — not on a non-integer operand at IL_{insn.Offset:X4}");
                    if (regCode)
                        Reg(k == SlotKind.I32 ? RegOp.R_NOT_I32 : RegOp.R_NOT_I64, r0: RegOf(stack.Count), r1: RegOf(stack.Count));
                    else
                        w.AddInsn((uint)ILOpCode.Not, 0, (uint)k, 0);
                    Push(k);
                    break;
                }

                case ILOpCode.Ceq:
                case ILOpCode.Cgt:
                case ILOpCode.Cgt_un:
                case ILOpCode.Clt:
                case ILOpCode.Clt_un:
                {
                    var b = Pop(insn.Offset);
                    var a = Pop(insn.Offset);
                    if (CommonKind(a, b, regCode) is not { } kind)
                        throw new NotSupportedException($"emit-patch: {site} — comparison operand kinds disagree at IL_{insn.Offset:X4}");
                    if (a == SlotKind.Ref && insn.OpCode is not (ILOpCode.Ceq or ILOpCode.Cgt_un)
                        || a == SlotKind.Ptr && insn.OpCode != ILOpCode.Ceq)
                        throw new NotSupportedException($"emit-patch: {site} — ordered comparison on references at IL_{insn.Offset:X4}");
                    if (regCode)
                        Reg(RegCmpOp(insn.OpCode, kind), r0: RegOf(stack.Count), r1: RegOf(stack.Count),
                            a: RegOf(stack.Count + 1));
                    else
                        w.AddInsn((uint)insn.OpCode, 0, (uint)a, 0);
                    Push(SlotKind.I32, (0, 1));
                    break;
                }

                case ILOpCode.Conv_i4:
                case ILOpCode.Conv_u4:
                case ILOpCode.Conv_i8:
                case ILOpCode.Conv_u8:
                case ILOpCode.Conv_r4:
                case ILOpCode.Conv_r8:
                {
                    var k = Pop(insn.Offset);
                    if (IsPointer(k))
                        throw new NotSupportedException($"emit-patch: {site} — conversion of a reference at IL_{insn.Offset:X4}");
                    if (k == SlotKind.I)
                    {
                        var (to, mode) = ConvOf(insn.OpCode)!.Value;
                        Convert(k, to, mode);
                        break;
                    }
                    if (regCode)
                        Reg(RegConvOp(insn.OpCode, k), r0: RegOf(stack.Count), r1: RegOf(stack.Count));
                    else
                        w.AddInsn((uint)insn.OpCode, 0, (uint)k, 0);
                    Push(insn.OpCode switch
                    {
                        ILOpCode.Conv_i4 or ILOpCode.Conv_u4 => SlotKind.I32,
                        ILOpCode.Conv_i8 or ILOpCode.Conv_u8 => SlotKind.I64,
                        ILOpCode.Conv_r4 => SlotKind.F32,
                        _ => SlotKind.F64,
                    });
                    break;
                }
                case var op when regCode && ConvOf(op) is { } conv:
                {
                    var k = Pop(insn.Offset);
                    if (IsPointer(k))
                        throw new NotSupportedException($"emit-patch: {site} — conversion of a reference at IL_{insn.Offset:X4}");
                    // conv.r.un; conv.r4 is one rounding to float32, not two.
                    bool toSingle = op == ILOpCode.Conv_r_un && i + 1 < insns.Count
                        && insns[i + 1].OpCode == ILOpCode.Conv_r4 && !isLeader[i + 1];
                    Convert(k, toSingle ? PrimitiveTypeCode.Single : conv.To, conv.Mode);
                    break;
                }

                case ILOpCode.Switch when regCode:
                {
                    if (Pop(insn.Offset) != SlotKind.I32)
                        throw new NotSupportedException($"emit-patch: {site} — switch on a non-int32 operand at IL_{insn.Offset:X4}");
                    // The jump table is a run of branches; an index past it falls out of the run.
                    Reg(RegOp.R_SWITCH, r0: RegOf(stack.Count), a: (uint)insn.SwitchTargets!.Length);
                    foreach (int target in insn.SwitchTargets)
                        Reg(RegOp.R_BR, a: Branch(target, insn.Offset), targetFixup: true);
                    break;
                }

                case ILOpCode.Volatile when regCode:
                case ILOpCode.Unaligned when regCode:
                case ILOpCode.Readonly when regCode:
                case ILOpCode.Tail when regCode:
                    break; // hints: a volatile access gets no fence, and every call keeps its caller's frame

                case ILOpCode.Ret:
                {
                    uint hasValue = 0;
                    if (frame.Return is { } rk)
                    {
                        if (!PopInto(rk.Kind, insn.Offset))
                            throw new NotSupportedException($"emit-patch: {site} — return operand kind mismatch at IL_{insn.Offset:X4}");
                        if (regCode && rk.Kind == SlotKind.I32)
                            Store(rk, RegOf(stack.Count));
                        hasValue = 1;
                    }
                    if (stack.Count != 0)
                        throw new NotSupportedException($"emit-patch: {site} — eval stack not empty at ret (unsupported IL shape)");
                    if (regCode)
                    {
                        if (hasValue == 1)
                            Reg(RegOp.R_RET, r0: RegOf(0)); // the popped value was the depth-0 temp
                        else
                            Reg(RegOp.R_RET_VOID);
                    }
                    else
                    {
                        w.AddInsn((uint)ILOpCode.Ret, 0, hasValue, 0);
                    }
                    reachable = false;
                    break;
                }

                case ILOpCode.Throw:
                    if (Pop(insn.Offset) != SlotKind.Ref)
                        throw new NotSupportedException($"emit-patch: {site} — throw operand is not a reference at IL_{insn.Offset:X4}");
                    if (regCode)
                        Reg(RegOp.R_THROW, r0: RegOf(stack.Count));
                    else
                        w.AddInsn((uint)ILOpCode.Throw, 0, 0, 0);
                    reachable = false;
                    stack.Clear();
                    break;

                case ILOpCode.Rethrow:
                {
                    // Rethrow re-raises the exception the innermost enclosing
                    // catch handler is holding; bake that handler's
                    // method-relative EHTable index so the interpreter never
                    // scans for it at run time.
                    int rec = -1;
                    for (int r = 0; r < ehRegions.Count; r++)
                    {
                        if (ehRegions[r].IsCatchHandler
                            && ehRegions[r].HandlerStart <= (uint)i && (uint)i < ehRegions[r].HandlerEnd)
                        {
                            rec = r;
                            break;
                        }
                    }
                    if (rec < 0)
                        throw new NotSupportedException($"emit-patch: {site} — rethrow outside a catch handler at IL_{insn.Offset:X4}");
                    if (regCode) // the method-relative EH index, not a branch target
                        Reg(RegOp.R_RETHROW, a: (uint)rec);
                    else
                        w.AddInsn((uint)ILOpCode.Rethrow, 0, (uint)rec, 0);
                    reachable = false;
                    stack.Clear();
                    break;
                }

                case ILOpCode.Leave:
                case ILOpCode.Leave_s:
                {
                    // Leave empties the eval stack before it targets (ECMA);
                    // the interpreter routes through the finally handlers of
                    // every region left between here and the target.
                    stack.Clear();
                    uint target = Branch((int)insn.Operand, insn.Offset);
                    if (regCode)
                        Reg(RegOp.R_LEAVE, a: target, targetFixup: true);
                    else
                        w.AddInsn((uint)ILOpCode.Leave, 0, target, 0);
                    reachable = false;
                    break;
                }

                case ILOpCode.Endfilter:
                    if (filter is null || stack.Count != 1 || Pop(insn.Offset) != SlotKind.I32)
                        throw new NotSupportedException($"emit-patch: {site} — endfilter requires a single int32 in a filter at IL_{insn.Offset:X4}");
                    if (regCode)
                        Reg(RegOp.R_ENDFILTER, r0: RegOf(0));
                    else
                        w.AddInsn((uint)ILOpCode.Endfilter, 0, 0, 0);
                    reachable = false;
                    break;

                case ILOpCode.Endfinally: // also endfault
                    if (regCode)
                        Reg(RegOp.R_ENDFINALLY);
                    else
                        w.AddInsn((uint)ILOpCode.Endfinally, 0, 0, 0);
                    reachable = false;
                    stack.Clear();
                    break;

                case ILOpCode.Call:
                case ILOpCode.Callvirt:
                {
                    var handle = SRME.EntityHandle(insn.Token);
                    var constraint = constrained;
                    constrained = null;
                    bool byAddress = false;
                    if (regCode)
                    {
                        int receiver = stack.Count - 1 - ParameterCount(module.Reader, handle);
                        byAddress = receiver >= 0 && stack[receiver] == SlotKind.Ptr;
                        if (constraint is not null && !byAddress)
                            throw new NotSupportedException($"emit-patch: {site} — constrained. receiver is not a managed pointer at IL_{insn.Offset:X4}");
                        if (constraint is not null && !IsValueType(compilation, constraint, site, insn.Offset))
                        {
                            // The call dispatches on the reference that the pointer names.
                            Reg(RegOp.R_LDIND, r0: RegOf(receiver), r1: RegOf(receiver), b: (uint)ElemKind.Ref);
                            stack[receiver] = SlotKind.Ref;
                            byAddress = false;
                            constraint = null;
                        }
                    }
                    if (handle.Kind == HandleKind.MethodDefinition)
                    {
                        if (constraint is not null)
                            throw new NotSupportedException($"emit-patch: {site} — a patch method on the value type {constraint} is not supported yet at IL_{insn.Offset:X4}");
                        // Intra-patch call (static, instance, a base/`this(...)`
                        // ctor chain, or a virtual dispatch): the operand is the
                        // callee's MethodTable index (PatchEntity tag = 0), with
                        // the has-result flag in `b` bit0 and the instance flag
                        // (receiver null-checked by the interpreter) in bit1. A
                        // callvirt on a NON-virtual patch method canonicalizes
                        // to call (the direct call is the exact dispatch); a
                        // callvirt on a virtual patch method — an override,
                        // reached through a patch-class-typed receiver — stays
                        // callvirt, and the interpreter re-resolves the frozen
                        // slot against the receiver's live patch type, so a
                        // patch-derived receiver lands on its own re-override.
                        // (An override reached through an AOT-base-typed
                        // receiver is a method *import* callvirt instead, which
                        // dispatches the live vtable.)
                        if (!module.MethodMap.TryGetValue((MethodDefinitionHandle)handle, out var target)
                            || !methodIndex.TryGetValue(target, out uint calleeIdx))
                            throw new NotSupportedException($"emit-patch: {site} — call target is not a baked patch method");
                        if (target.Name == ".cctor")
                            throw new NotSupportedException($"emit-patch: {site} — a static constructor cannot be called directly");
                        int d = stack.Count; // pre-pop depth: the call window's top
                        var args = SlotsOf(compilation, target);
                        PopArgs(args, insn.Offset, "call");
                        uint bBits = 0;
                        if (!target.IsStatic)
                        {
                            if (Pop(insn.Offset) != SlotKind.Ref)
                                throw new NotSupportedException($"emit-patch: {site} — instance-call receiver is not a reference at IL_{insn.Offset:X4}");
                            bBits |= 2;
                        }
                        if (ReturnTypeOf(compilation, target) is { } result)
                        {
                            PushSlot(result);
                            bBits |= 1;
                        }
                        bool virtCall = insn.OpCode == ILOpCode.Callvirt && target.IsVirtual;
                        if (regCode)
                        {
                            // Window = [receiver?, args...]: the consumed run of
                            // temps; the result (b bit0) lands back in its base.
                            int consumed = args.Length + (target.IsStatic ? 0 : 1);
                            Reg(virtCall ? RegOp.R_CALLVIRT : RegOp.R_CALL,
                                r0: RegOf(d - consumed), a: calleeIdx, b: bBits);
                        }
                        else
                        {
                            w.AddInsn(virtCall ? (uint)ILOpCode.Callvirt : (uint)ILOpCode.Call, 0, calleeIdx, bBits);
                        }
                    }
                    else
                    {
                        // A root patch ctor chains to `System.Object::.ctor()`,
                        // which is a no-op on the runtime object layout: fold
                        // the call to dropping the receiver.
                        if (IsObjectCtorCall(module.Reader, handle))
                        {
                            if (Pop(insn.Offset) != SlotKind.Ref)
                                throw new NotSupportedException($"emit-patch: {site} — instance-call receiver is not a reference at IL_{insn.Offset:X4}");
                            if (!regCode) // register form: the temp just goes dead
                                w.AddInsn((uint)ILOpCode.Pop, 0, 0, 0);
                            break;
                        }
                        // External (AOT base image) call through a method
                        // import — static or instance (including the `.ctor`
                        // an inheriting patch ctor chains into); a callvirt
                        // dispatches through the receiver's vtable at run time
                        // when the bound method is virtual. `b` bit0 = pushes
                        // a result.
                        var import = ResolveCallImport(compilation, w, typeImports, methodImports, m, insn.Token, isNewobj: false,
                            byAddress, constraint);
                        int d = stack.Count; // pre-pop depth: the call window's top
                        PopArgs(import.Args, insn.Offset, "call");
                        if (import.IsInstance && Pop(insn.Offset) != (byAddress ? SlotKind.Ptr : SlotKind.Ref))
                            throw new NotSupportedException($"emit-patch: {site} — instance-call receiver is not a reference at IL_{insn.Offset:X4}");
                        uint pushesResult = 0;
                        if (import.Return is { } result)
                        {
                            PushSlot(result);
                            pushesResult = 1;
                        }
                        if (regCode)
                        {
                            int consumed = import.Args.Length + (import.IsInstance ? 1 : 0);
                            Reg(insn.OpCode == ILOpCode.Callvirt || import.IsConstrained ? RegOp.R_CALLVIRT : RegOp.R_CALL,
                                r0: RegOf(d - consumed), a: ImportRef(import.ImportIdx), b: pushesResult);
                        }
                        else
                        {
                            w.AddInsn((uint)insn.OpCode, 0, ImportRef(import.ImportIdx), pushesResult);
                        }
                    }
                    break;
                }

                case ILOpCode.Newobj:
                {
                    var handle = SRME.EntityHandle(insn.Token);
                    if (handle.Kind == HandleKind.MethodDefinition)
                    {
                        // Patch-type construction: the operand is the baked
                        // `.ctor`'s MethodTable index (PatchEntity tag = 0);
                        // the interpreter allocates from the load-time
                        // constructed type-info and runs the ctor frame with
                        // the fresh object as its `this` slot.
                        if (!module.MethodMap.TryGetValue((MethodDefinitionHandle)handle, out var target)
                            || !methodIndex.TryGetValue(target, out uint ctorIdx))
                            throw new NotSupportedException($"emit-patch: {site} — newobj target is not a baked patch constructor");
                        if (target.Name != ".ctor" || target.IsStatic)
                            throw new NotSupportedException($"emit-patch: {site} — newobj target {target.DeclaringClass.FullName}.{target.Name} is not an instance constructor");
                        PopArgs(SlotsOf(compilation, target), insn.Offset, "ctor");
                        if (regCode)
                        {
                            // The window holds the ctor parameters only (the
                            // interpreter allocates the receiver itself); the
                            // constructed reference lands in the window base —
                            // exactly the temp the result is pushed to.
                            Reg(RegOp.R_NEWOBJ, r0: RegOf(stack.Count), a: ctorIdx, b: 1);
                        }
                        else
                        {
                            w.AddInsn((uint)ILOpCode.Newobj, 0, ctorIdx, 0);
                        }
                        Push(SlotKind.Ref);
                        break;
                    }
                    // Delegate construction: a base-image delegate's
                    // `.ctor(object, native int)` over an ldftn method
                    // reference — the delegate type itself is a base-image
                    // type not loaded here, and an ordinary ctor of that
                    // shape takes an integer. The stack holds the
                    // method reference on top of the target; bake a
                    // delegate newobj carrying the delegate type import, and the
                    // interpreter builds the real delegate over the popped
                    // closure + target. A generic delegate (Func<>/Action<>) is a
                    // closed generic instantiation resolved to its mangled
                    // registry name against the manifest (the AOT boundary rejects
                    // one the base image never emitted).
                    if (handle.Kind == HandleKind.MemberReference && stack.Count > 0 && stack[stack.Count - 1] == SlotKind.Ref)
                    {
                        var dmr = module.Reader.GetMemberReference((MemberReferenceHandle)handle);
                        var dsig = dmr.DecodeMethodSignature(compilation.SigProvider, m.Context);
                        if (IsDelegateCtorSig(module.Reader, dmr, dsig))
                        {
                            string delName;
                            if (dmr.Parent.Kind == HandleKind.TypeReference)
                            {
                                var dt = compilation.ExternalTypeRef(module, (TypeReferenceHandle)dmr.Parent);
                                compilation.RuntimeImports?.Scope(dt);
                                delName = dt.ExternalName!;
                            }
                            else if (dmr.Parent.Kind == HandleKind.TypeSpecification)
                            {
                                // A generic delegate: resolve the instantiation to
                                // its mangled registry name (or the AOT boundary).
                                var dt = module.Reader.GetTypeSpecification((TypeSpecificationHandle)dmr.Parent)
                                    .DecodeSignature(compilation.SigProvider, m.Context);
                                if (dt.Kind != TypeKind.ExternalGeneric)
                                    throw new NotSupportedException($"emit-patch: {site} — unsupported delegate type {dt}");
                                delName = dt.ExternalName!;
                            }
                            else
                            {
                                throw new NotSupportedException($"emit-patch: {site} — unsupported delegate parent {dmr.Parent.Kind}");
                            }
                            if (Pop(insn.Offset) != SlotKind.Ref)
                                throw new NotSupportedException($"emit-patch: {site} — delegate method reference is not a reference at IL_{insn.Offset:X4}");
                            if (Pop(insn.Offset) != SlotKind.Ref)
                                throw new NotSupportedException($"emit-patch: {site} — delegate target is not a reference at IL_{insn.Offset:X4}");
                            uint delImport = TypeImportOf(w, typeImports, delName);
                            if (regCode) // window = [target, ftn]; the delegate lands in its base
                                Reg(RegOp.R_NEWOBJ, r0: RegOf(stack.Count), a: ImportRef(delImport), b: 1);
                            else
                                w.AddInsn((uint)ILOpCode.Newobj, 0, ImportRef(delImport), 0);
                            Push(SlotKind.Ref);
                            break;
                        }
                    }
                    // AOT reference-type construction: a ctor import; the
                    // interpreter allocates from the bound type-info and runs
                    // the ctor through its invoker thunk.
                    var import = ResolveCallImport(compilation, w, typeImports, methodImports, m, insn.Token, isNewobj: true);
                    PopArgs(import.Args, insn.Offset, "ctor");
                    if (regCode) // window = the ctor parameters; the object lands in its base
                        Reg(RegOp.R_NEWOBJ, r0: RegOf(stack.Count), a: ImportRef(import.ImportIdx), b: 1);
                    else
                        w.AddInsn((uint)ILOpCode.Newobj, 0, ImportRef(import.ImportIdx), 0);
                    Push(import.ConstructsValue ? SlotKind.Struct : SlotKind.Ref);
                    break;
                }

                case ILOpCode.Ldfld:
                case ILOpCode.Stfld:
                case ILOpCode.Ldsfld:
                case ILOpCode.Stsfld:
                {
                    (SlotType Type, uint A, uint B) field;
                    bool ownerIsValue = false;
                    var fieldHandle = SRME.EntityHandle(insn.Token);
                    if (fieldHandle.Kind == HandleKind.FieldDefinition)
                    {
                        if (!fieldIndex.TryGetValue((FieldDefinitionHandle)fieldHandle, out var pf))
                            throw new NotSupportedException($"emit-patch: {site} — field target is not a baked patch field");
                        bool wantStatic = insn.OpCode is ILOpCode.Ldsfld or ILOpCode.Stsfld;
                        if (pf.IsStatic != wantStatic)
                            throw new NotSupportedException($"emit-patch: {site} — field-access staticness mismatch at IL_{insn.Offset:X4}");
                        // The declaring type in B anchors lazy initialization of patch statics.
                        field = (pf.Type, pf.FieldIdx, pf.TypeIdx);
                    }
                    else
                    {
                        var (importIdx, type, valueOwner) = ResolveFieldImport(compilation, w, typeImports, fieldImports, m, insn.Token);
                        field = (type, ImportRef(importIdx), 0);
                        ownerIsValue = valueOwner;
                    }

                    // Register positions use the incoming depth, but Reg folds against the updated stack.
                    int d = stack.Count;
                    switch (insn.OpCode)
                    {
                        case ILOpCode.Ldfld:
                            if (ownerIsValue)
                                ValueReceiver(Pop(insn.Offset), RegOf(d - 1), insn, "ldfld");
                            else if (Pop(insn.Offset) != SlotKind.Ref)
                                throw new NotSupportedException($"emit-patch: {site} — ldfld receiver is not a reference at IL_{insn.Offset:X4}");
                            PushSlot(field.Type);
                            if (regCode)
                                Reg(RegOp.R_LDFLD, r0: RegOf(d - 1), r1: RegOf(d - 1), a: field.A, b: field.B);
                            break;
                        case ILOpCode.Stfld:
                            if (!PopInto(field.Type.Kind, insn.Offset))
                                throw new NotSupportedException($"emit-patch: {site} — stfld operand kind mismatch at IL_{insn.Offset:X4}");
                            if (ownerIsValue)
                                ValueReceiver(Pop(insn.Offset), RegOf(d - 2), insn, "stfld");
                            else if (Pop(insn.Offset) != SlotKind.Ref)
                                throw new NotSupportedException($"emit-patch: {site} — stfld receiver is not a reference at IL_{insn.Offset:X4}");
                            if (regCode)
                                Reg(RegOp.R_STFLD, r0: RegOf(d - 2), r1: RegOf(d - 1), a: field.A, b: field.B);
                            break;
                        case ILOpCode.Ldsfld:
                            PushSlot(field.Type);
                            if (regCode)
                                Reg(RegOp.R_LDSFLD, r0: RegOf(d), a: field.A, b: field.B);
                            break;
                        default: // stsfld
                            if (!PopInto(field.Type.Kind, insn.Offset))
                                throw new NotSupportedException($"emit-patch: {site} — stsfld operand kind mismatch at IL_{insn.Offset:X4}");
                            if (regCode)
                                Reg(RegOp.R_STSFLD, r0: RegOf(d - 1), a: field.A, b: field.B);
                            break;
                    }
                    if (!regCode)
                        w.AddInsn((uint)insn.OpCode, 0, field.A, field.B);
                    break;
                }

                case ILOpCode.Isinst:
                case ILOpCode.Castclass:
                {
                    // Type tests bake a pre-resolved type EntityRef: a
                    // PatchEntity TypeTable index for a patch class, a type
                    // import for an AOT base-image type. Both feed the shared
                    // runtime base-chain walk at execution (a patch instance's
                    // header carries its loader-constructed type-info, so
                    // testing an AOT-typed value against a patch type — and
                    // the reverse — both resolve). An SZArray target's
                    // synthetic import resolves to a live array type-info at
                    // load, and the runtime's array-covariance arm decides the
                    // test by element assignability.
                    var testType = DecodeTypeToken(compilation, m, insn.Token, site);
                    if (testType.Kind == TypeKind.ExternalGeneric && !regCode)
                        throw new NotSupportedException($"emit-patch: {site} — isinst/castclass target must be a class or SZ array type at IL_{insn.Offset:X4}");
                    uint testRef = TypeOperand(testType, "isinst/castclass", insn.Offset);
                    if (Pop(insn.Offset) != SlotKind.Ref)
                        throw new NotSupportedException($"emit-patch: {site} — type-test operand is not a reference at IL_{insn.Offset:X4}");
                    if (regCode) // dst overwrites the source's temp
                        Reg(insn.OpCode == ILOpCode.Isinst ? RegOp.R_ISINST : RegOp.R_CASTCLASS,
                            r0: RegOf(stack.Count), r1: RegOf(stack.Count), a: testRef);
                    else
                        w.AddInsn((uint)insn.OpCode, 0, testRef, 0);
                    Push(SlotKind.Ref);
                    break;
                }

                case ILOpCode.Newarr:
                {
                    // A single-dimension zero-based array allocation: `a` = the
                    // synthetic SZArray type import (the loader's live array
                    // type-info — the allocation's header stamp), `b` = the
                    // element storage kind selecting the array representation.
                    var elem = DecodeTypeToken(compilation, m, insn.Token, site);
                    var (arrRef, elemSlot) = EncodeArray(compilation, w, typeImports, typeIndex,
                        elem, site, "newarr element");
                    uint elemKind = (uint)elemSlot.Storage;
                    if (!Assignable(Pop(insn.Offset), SlotKind.I))
                        throw new NotSupportedException($"emit-patch: {site} — newarr length is not an int32 or native int at IL_{insn.Offset:X4}");
                    if (regCode) // r1 = length; the array overwrites its temp
                        Reg(RegOp.R_NEWARR, r0: RegOf(stack.Count), r1: RegOf(stack.Count), a: arrRef, b: elemKind);
                    else
                        w.AddInsn((uint)ILOpCode.Newarr, 0, arrRef, elemKind);
                    Push(SlotKind.Ref);
                    break;
                }

                case ILOpCode.Ldlen:
                    // ECMA pushes a native uint; compilers immediately conv.i4
                    // it and array lengths are int32 on this runtime, so the
                    // result rides an i32 slot.
                    if (Pop(insn.Offset) != SlotKind.Ref)
                        throw new NotSupportedException($"emit-patch: {site} — ldlen operand is not an array reference at IL_{insn.Offset:X4}");
                    if (regCode)
                        Reg(RegOp.R_LDLEN, r0: RegOf(stack.Count), r1: RegOf(stack.Count));
                    else
                        w.AddInsn((uint)ILOpCode.Ldlen, 0, 0, 0);
                    Push(SlotKind.I32, (0, int.MaxValue));
                    break;

                case ILOpCode.Ldelem:
                case ILOpCode.Ldelem_i1:
                case ILOpCode.Ldelem_u1:
                case ILOpCode.Ldelem_i2:
                case ILOpCode.Ldelem_u2:
                case ILOpCode.Ldelem_i4:
                case ILOpCode.Ldelem_u4:
                case ILOpCode.Ldelem_i8:
                case ILOpCode.Ldelem_r4:
                case ILOpCode.Ldelem_r8:
                case ILOpCode.Ldelem_ref:
                case ILOpCode.Ldelem_i when regCode:
                {
                    // Every load form normalizes to the canonical ldelem with
                    // `a` = the element storage kind (the typed short forms
                    // carry it in the opcode, the generic form in its type
                    // token); the interpreter reads the element at that width
                    // and converts to the slot invariants.
                    uint kind = insn.OpCode == ILOpCode.Ldelem
                        ? ElemKindOf(compilation, DecodeTypeToken(compilation, m, insn.Token, site), site, insn.Offset)
                        : TypedElemKind(insn.OpCode, site, insn.Offset);
                    if (!Assignable(Pop(insn.Offset), SlotKind.I))
                        throw new NotSupportedException($"emit-patch: {site} — ldelem index is not an int32 or native int at IL_{insn.Offset:X4}");
                    if (Pop(insn.Offset) != SlotKind.Ref)
                        throw new NotSupportedException($"emit-patch: {site} — ldelem operand is not an array reference at IL_{insn.Offset:X4}");
                    if (regCode) // r1 = array, r2 (a's low byte) = index; dst overwrites the array's temp
                        Reg(RegOp.R_LDELEM, r0: RegOf(stack.Count), r1: RegOf(stack.Count),
                            a: RegOf(stack.Count + 1), b: kind);
                    else
                        w.AddInsn((uint)ILOpCode.Ldelem, 0, kind, 0);
                    Push(ElemSlotKind(kind), RangeOf((ElemKind)kind));
                    break;
                }

                case ILOpCode.Stelem:
                case ILOpCode.Stelem_i1:
                case ILOpCode.Stelem_i2:
                case ILOpCode.Stelem_i4:
                case ILOpCode.Stelem_i8:
                case ILOpCode.Stelem_r4:
                case ILOpCode.Stelem_r8:
                case ILOpCode.Stelem_ref:
                case ILOpCode.Stelem_i when regCode:
                {
                    // Same normalization as ldelem. A reference-element store
                    // skips the covariance check, matching the AOT lane's
                    // stelem helpers (docs/BPI-FORMAT.md carve-outs).
                    uint kind = insn.OpCode == ILOpCode.Stelem
                        ? ElemKindOf(compilation, DecodeTypeToken(compilation, m, insn.Token, site), site, insn.Offset)
                        : TypedElemKind(insn.OpCode, site, insn.Offset);
                    if (!PopInto(ElemSlotKind(kind), insn.Offset))
                        throw new NotSupportedException($"emit-patch: {site} — stelem value kind mismatch at IL_{insn.Offset:X4}");
                    if (!Assignable(Pop(insn.Offset), SlotKind.I))
                        throw new NotSupportedException($"emit-patch: {site} — stelem index is not an int32 or native int at IL_{insn.Offset:X4}");
                    if (Pop(insn.Offset) != SlotKind.Ref)
                        throw new NotSupportedException($"emit-patch: {site} — stelem operand is not an array reference at IL_{insn.Offset:X4}");
                    if (regCode) // r0 = array, r1 = index, r2 (a's low byte) = value
                        Reg(RegOp.R_STELEM, r0: RegOf(stack.Count), r1: RegOf(stack.Count + 1),
                            a: RegOf(stack.Count + 2), b: kind);
                    else
                        w.AddInsn((uint)ILOpCode.Stelem, 0, kind, 0);
                    break;
                }

                case ILOpCode.Ldftn:
                case ILOpCode.Ldvirtftn:
                {
                    // A method reference for a following delegate newobj: a patch
                    // method (MethodDefinition) bakes as a PatchEntity method index
                    // (the interpreter captures the receiver at newobj and routes
                    // Invoke through the delegate's thunk); a base-image instance
                    // method bakes as a method import (its AOT pointer becomes the
                    // delegate's f_method directly — the natural AOT delegate). An
                    // in-memory image binds the target's method row, which any
                    // method has, and also bakes ldvirtftn.
                    bool isVirtual = insn.OpCode == ILOpCode.Ldvirtftn;
                    if (isVirtual && w.Runtime is null)
                        throw new NotSupportedException($"emit-patch: {site} — ldvirtftn (a delegate over a virtual method) is not supported yet");
                    if (isVirtual && Pop(insn.Offset) != SlotKind.Ref)
                        throw new NotSupportedException($"emit-patch: {site} — ldvirtftn operand is not a reference at IL_{insn.Offset:X4}");
                    var ftnHandle = SRME.EntityHandle(insn.Token);
                    uint ftnRef;
                    if (ftnHandle.Kind == HandleKind.MethodDefinition)
                    {
                        if (!module.MethodMap.TryGetValue((MethodDefinitionHandle)ftnHandle, out var ftnTarget)
                            || !methodIndex.TryGetValue(ftnTarget, out uint ftnIdx))
                            throw new NotSupportedException($"emit-patch: {site} — ldftn target is not a baked patch method at IL_{insn.Offset:X4}");
                        if (ftnTarget.Name == ".cctor")
                            throw new NotSupportedException($"emit-patch: {site} — ldftn of a static constructor is not supported");
                        ftnRef = ftnIdx; // PatchEntity tag (0) + methodIdx
                        if (w.Runtime is not null)
                            reflectedMethods.Add(ftnTarget);
                    }
                    else
                    {
                        ftnRef = ImportRef(ResolveCallImport(compilation, w, typeImports, methodImports, m, insn.Token, isNewobj: false).ImportIdx);
                    }
                    if (isVirtual)
                        Reg(RegOp.R_LDVIRTFTN, r0: RegOf(stack.Count), r1: RegOf(stack.Count), a: ftnRef);
                    else if (regCode)
                        Reg(RegOp.R_LDFTN, r0: RegOf(stack.Count), a: ftnRef);
                    else
                        w.AddInsn((uint)ILOpCode.Ldftn, 0, ftnRef, 0);
                    Push(SlotKind.Ref);
                    break;
                }

                case ILOpCode.Box when regCode:
                {
                    var type = DecodeTypeToken(compilation, m, insn.Token, site);
                    var boxed = ValueSlot(type, "boxing", insn.Offset);
                    if (!PopInto(boxed.Kind, insn.Offset))
                        throw new NotSupportedException($"emit-patch: {site} — box operand kind mismatch at IL_{insn.Offset:X4}");
                    if (boxed.Kind != SlotKind.Ref) // a reference boxes to itself
                        Reg(RegOp.R_BOX, r0: RegOf(stack.Count), r1: RegOf(stack.Count),
                            a: TypeOperand(type, "box", insn.Offset));
                    Push(SlotKind.Ref);
                    break;
                }

                case ILOpCode.Unbox_any when regCode:
                {
                    var type = DecodeTypeToken(compilation, m, insn.Token, site);
                    var unboxed = ValueSlot(type, "boxing", insn.Offset);
                    if (Pop(insn.Offset) != SlotKind.Ref)
                        throw new NotSupportedException($"emit-patch: {site} — unbox.any operand is not a reference at IL_{insn.Offset:X4}");
                    Reg(unboxed.Kind == SlotKind.Ref ? RegOp.R_CASTCLASS : RegOp.R_UNBOX_ANY,
                        r0: RegOf(stack.Count), r1: RegOf(stack.Count), a: TypeOperand(type, "unbox.any", insn.Offset));
                    PushSlot(unboxed);
                    break;
                }

                case ILOpCode.Ldtoken when regCode:
                {
                    // A handle has no baked form, so this bakes the reflection
                    // object that the *FromHandle call after it returns.
                    var target = SRME.EntityHandle(insn.Token);
                    bool isMethod = target.Kind is HandleKind.MethodDefinition or HandleKind.MethodSpecification
                        || target.Kind == HandleKind.MemberReference
                            && module.Reader.GetMemberReference((MemberReferenceHandle)target).GetKind() == MemberReferenceKind.Method;
                    int call = i + 1;
                    if (isMethod && call < insns.Count && insns[call].OpCode == ILOpCode.Ldtoken)
                        call++; // the declaring type, which the method token names too
                    bool converts = call < insns.Count && IsFromHandleCall(module.Reader, insns[call], isMethod, call - i);
                    for (int k = i + 1; converts && k <= call; k++)
                        converts = !isLeader[k];
                    if (!converts)
                        throw new NotSupportedException($"emit-patch: {site} — ldtoken is supported only before Type.GetTypeFromHandle or MethodBase.GetMethodFromHandle at IL_{insn.Offset:X4}");
                    uint tokenRef;
                    if (!isMethod)
                    {
                        tokenRef = TypeOperand(DecodeTypeToken(compilation, m, insn.Token, site), "ldtoken", insn.Offset);
                    }
                    else if (target.Kind == HandleKind.MethodDefinition)
                    {
                        if (!module.MethodMap.TryGetValue((MethodDefinitionHandle)target, out var method)
                            || !methodIndex.TryGetValue(method, out tokenRef))
                            throw new NotSupportedException($"emit-patch: {site} — ldtoken target is not a baked patch method at IL_{insn.Offset:X4}");
                        reflectedMethods.Add(method);
                    }
                    else
                    {
                        tokenRef = ImportRef(ResolveCallImport(compilation, w, typeImports, methodImports, m, insn.Token, isNewobj: false).ImportIdx);
                    }
                    Reg(RegOp.R_LDTOKEN, r0: RegOf(stack.Count), a: tokenRef, b: isMethod ? 1u : 0u);
                    while (i < call)
                        ilToReg[++i] = regBuf.Count;
                    regCurIl = i;
                    Push(SlotKind.Ref);
                    break;
                }

                case ILOpCode.Ldarga when regCode:
                case ILOpCode.Ldarga_s when regCode:
                case ILOpCode.Ldloca when regCode:
                case ILOpCode.Ldloca_s when regCode:
                {
                    bool isArg = insn.OpCode is ILOpCode.Ldarga or ILOpCode.Ldarga_s;
                    int slot = (int)insn.Operand;
                    if (slot >= (isArg ? frame.Args : frame.Locals).Length)
                        throw new NotSupportedException($"emit-patch: {site} — {(isArg ? "argument" : "local")} slot {slot} out of range");
                    int register = isArg ? slot : frame.Args.Length + slot;
                    if (SlotAt(register).Kind == SlotKind.Ptr)
                        throw new NotSupportedException($"emit-patch: {site} — the address of a managed pointer is not supported at IL_{insn.Offset:X4}");
                    Reg(SlotAt(register).Storage == ElemKind.Struct ? RegOp.R_BOXADDR : RegOp.R_LDLOCA,
                        r0: RegOf(stack.Count), r1: (uint)register);
                    Push(SlotKind.Ptr);
                    break;
                }

                case ILOpCode.Ldflda when regCode:
                case ILOpCode.Ldsflda when regCode:
                {
                    bool wantStatic = insn.OpCode == ILOpCode.Ldsflda;
                    var field = SRME.EntityHandle(insn.Token);
                    if (field.Kind == HandleKind.MemberReference && compilation.RuntimeImports is not null)
                    {
                        // The row's address accessor answers for a compiled field.
                        var (importIdx, _, valueOwner) = ResolveFieldImport(compilation, w, typeImports, fieldImports, m, insn.Token);
                        if (wantStatic)
                            Reg(RegOp.R_LDSFLDA, r0: RegOf(stack.Count), a: ImportRef(importIdx));
                        else
                        {
                            int d = stack.Count;
                            if (valueOwner)
                                ValueReceiver(Pop(insn.Offset), RegOf(d - 1), insn, "ldflda");
                            else if (Pop(insn.Offset) != SlotKind.Ref)
                                throw new NotSupportedException($"emit-patch: {site} — ldflda receiver is not a reference at IL_{insn.Offset:X4}");
                            Reg(RegOp.R_LDFLDA, r0: RegOf(stack.Count), r1: RegOf(stack.Count), a: ImportRef(importIdx));
                        }
                        Push(SlotKind.Ptr);
                        break;
                    }
                    if (field.Kind != HandleKind.FieldDefinition || w.Runtime?.ExistingType is not null)
                        throw new NotSupportedException($"emit-patch: {site} — opcode {insn.OpCode} is not supported yet on a base-image field at IL_{insn.Offset:X4}");
                    if (!fieldIndex.TryGetValue((FieldDefinitionHandle)field, out var pf))
                        throw new NotSupportedException($"emit-patch: {site} — field target is not a baked patch field");
                    if (pf.IsStatic != wantStatic)
                        throw new NotSupportedException($"emit-patch: {site} — field-access staticness mismatch at IL_{insn.Offset:X4}");
                    if (!wantStatic && Pop(insn.Offset) != SlotKind.Ref)
                        throw new NotSupportedException($"emit-patch: {site} — ldflda receiver is not a reference at IL_{insn.Offset:X4}");
                    if (wantStatic)
                        Reg(RegOp.R_LDSFLDA, r0: RegOf(stack.Count), a: pf.FieldIdx, b: pf.TypeIdx);
                    else
                        Reg(RegOp.R_LDFLDA, r0: RegOf(stack.Count), r1: RegOf(stack.Count), a: pf.FieldIdx, b: pf.TypeIdx);
                    Push(SlotKind.Ptr);
                    break;
                }

                case ILOpCode.Ldelema when regCode:
                {
                    // Only a writable address to a reference depends on the element type
                    // the IL names; the array's own type gives the layout.
                    uint element = i > 0 && insns[i - 1].OpCode == ILOpCode.Readonly ? 0xFFFFFFFFu
                        : TypeOperand(DecodeTypeToken(compilation, m, insn.Token, site), "ldelema", insn.Offset);
                    if (!Assignable(Pop(insn.Offset), SlotKind.I))
                        throw new NotSupportedException($"emit-patch: {site} — ldelema index is not an int32 or native int at IL_{insn.Offset:X4}");
                    if (Pop(insn.Offset) != SlotKind.Ref)
                        throw new NotSupportedException($"emit-patch: {site} — ldelema operand is not an array reference at IL_{insn.Offset:X4}");
                    Reg(RegOp.R_LDELEMA, r0: RegOf(stack.Count), r1: RegOf(stack.Count),
                        a: RegOf(stack.Count + 1), b: element);
                    Push(SlotKind.Ptr);
                    break;
                }

                case ILOpCode.Unbox when regCode:
                    if (Pop(insn.Offset) != SlotKind.Ref)
                        throw new NotSupportedException($"emit-patch: {site} — unbox operand is not a reference at IL_{insn.Offset:X4}");
                    Reg(RegOp.R_UNBOX, r0: RegOf(stack.Count), r1: RegOf(stack.Count),
                        a: TypeOperand(DecodeTypeToken(compilation, m, insn.Token, site), "unbox", insn.Offset));
                    Push(SlotKind.Ptr);
                    break;

                case ILOpCode.Ldobj when regCode:
                case ILOpCode.Ldind_i1 when regCode:
                case ILOpCode.Ldind_u1 when regCode:
                case ILOpCode.Ldind_i2 when regCode:
                case ILOpCode.Ldind_u2 when regCode:
                case ILOpCode.Ldind_i4 when regCode:
                case ILOpCode.Ldind_u4 when regCode:
                case ILOpCode.Ldind_i8 when regCode:
                case ILOpCode.Ldind_i when regCode:
                case ILOpCode.Ldind_r4 when regCode:
                case ILOpCode.Ldind_r8 when regCode:
                case ILOpCode.Ldind_ref when regCode:
                {
                    TypeDesc? loaded = insn.OpCode == ILOpCode.Ldobj ? DecodeTypeToken(compilation, m, insn.Token, site) : null;
                    uint kind = loaded is not null
                        ? (uint)ValueSlot(loaded, "ldobj", insn.Offset).Storage
                        : TypedElemKind(insn.OpCode, site, insn.Offset);
                    PopAddress(insn);
                    Reg(RegOp.R_LDIND, r0: RegOf(stack.Count), r1: RegOf(stack.Count),
                        a: kind == (uint)ElemKind.Struct ? TypeOperand(loaded!, "ldobj", insn.Offset) : 0, b: kind);
                    Push(ElemSlotKind(kind), RangeOf((ElemKind)kind));
                    break;
                }

                case ILOpCode.Stobj when regCode:
                case ILOpCode.Stind_i1 when regCode:
                case ILOpCode.Stind_i2 when regCode:
                case ILOpCode.Stind_i4 when regCode:
                case ILOpCode.Stind_i8 when regCode:
                case ILOpCode.Stind_i when regCode:
                case ILOpCode.Stind_r4 when regCode:
                case ILOpCode.Stind_r8 when regCode:
                case ILOpCode.Stind_ref when regCode:
                {
                    TypeDesc? stored = insn.OpCode == ILOpCode.Stobj ? DecodeTypeToken(compilation, m, insn.Token, site) : null;
                    uint kind = stored is not null
                        ? (uint)ValueSlot(stored, "stobj", insn.Offset).Storage
                        : TypedElemKind(insn.OpCode, site, insn.Offset);
                    if (!PopInto(ElemSlotKind(kind), insn.Offset))
                        throw new NotSupportedException($"emit-patch: {site} — {insn.OpCode} value kind mismatch at IL_{insn.Offset:X4}");
                    PopAddress(insn);
                    Reg(RegOp.R_STIND, r0: RegOf(stack.Count), r1: RegOf(stack.Count + 1),
                        a: kind == (uint)ElemKind.Struct ? TypeOperand(stored!, "stobj", insn.Offset) : 0, b: kind);
                    break;
                }

                case ILOpCode.Initobj when regCode:
                case ILOpCode.Cpobj when regCode:
                {
                    bool copy = insn.OpCode == ILOpCode.Cpobj;
                    var type = DecodeTypeToken(compilation, m, insn.Token, site);
                    uint kind = (uint)ValueSlot(type, copy ? "cpobj" : "initobj", insn.Offset).Storage;
                    uint typeRef = kind == (uint)ElemKind.Struct ? TypeOperand(type, "initobj", insn.Offset) : 0;
                    if (copy)
                        PopAddress(insn);
                    PopAddress(insn);
                    if (!copy && kind == (uint)ElemKind.Struct)
                    {
                        Reg(RegOp.R_INITOBJ, r0: RegOf(stack.Count), a: typeRef);
                        break;
                    }
                    // The value passes through the temporary above the destination; a null slot is a zero of any kind.
                    uint value = RegOf(stack.Count + 1);
                    simMax = Math.Max(simMax, stack.Count + 2);
                    if (copy)
                        Reg(RegOp.R_LDIND, r0: value, r1: value, a: typeRef, b: kind);
                    else
                        Reg(RegOp.R_LDNULL, r0: value);
                    Reg(RegOp.R_STIND, r0: RegOf(stack.Count), r1: value, a: typeRef, b: kind);
                    break;
                }

                case ILOpCode.Sizeof when regCode:
                    Reg(RegOp.R_SIZEOF, r0: RegOf(stack.Count),
                        a: TypeOperand(DecodeTypeToken(compilation, m, insn.Token, site), "sizeof", insn.Offset));
                    Push(SlotKind.I32);
                    break;

                case ILOpCode.Constrained when regCode:
                    if (i + 1 >= insns.Count || insns[i + 1].OpCode != ILOpCode.Callvirt || isLeader[i + 1])
                        throw new NotSupportedException($"emit-patch: {site} — constrained. is supported only before callvirt at IL_{insn.Offset:X4}");
                    constrained = DecodeTypeToken(compilation, m, insn.Token, site);
                    break;

                case ILOpCode.Ldelema:
                    throw new NotSupportedException($"emit-patch: {site} — ldelema (taking an array element's address) is not supported yet");

                default:
                    throw new NotSupportedException(
                        $"emit-patch: {site} — opcode {insn.OpCode} is not supported yet");
            }
        }

        uint ehStart = w.EHCount;
        if (regCode)
        {
            // End sentinel: an exclusive region end at the end of the body (or
            // a target following trailing zero-record IL) maps to one past the
            // last register record.
            ilToReg[insns.Count] = regBuf.Count;
            if (frame.Args.Length > RegFormat.ArgumentLimit || slotCount + simMax > RegFormat.RegisterLimit)
                throw new NotSupportedException($"emit-patch: {site} — frame shape exceeds the register format's {RegFormat.ArgumentLimit}-argument/{RegFormat.RegisterLimit}-register limits (args {frame.Args.Length}, registers {slotCount + simMax})");
            // Flush: rewrite branch/leave targets from IL instruction indices
            // to register-stream indices, then append the records and the
            // method's EHTable run with its boundaries remapped the same way
            // (exclusive ends stay correct under the mapping).
            foreach (var ri in regBuf)
            {
                uint a = ri.A;
                if (ri.TargetFixup)
                {
                    if (!isLeader[(int)a])
                        throw new InvalidOperationException($"emit-patch: {site} — internal: branch target IL index {a} was not marked as a leader");
                    a = (uint)ilToReg[(int)a];
                }
                w.AddInsn((uint)ri.Op, (uint)(ri.R0 | (ri.R1 << 8)), a, ri.B);
            }
            foreach (var r in ehRegions)
                w.AddEH(r.Kind, (uint)ilToReg[(int)r.TryStart], (uint)ilToReg[(int)r.TryEnd],
                    (uint)ilToReg[(int)r.HandlerStart], (uint)ilToReg[(int)r.HandlerEnd],
                    r.Kind == 1u ? (uint)ilToReg[(int)r.FilterStart] : 0xFFFFFFFFu, r.CatchTypeRef);
            return ((uint)regBuf.Count, (uint)simMax, ehStart, (uint)ehRegions.Count);
        }
        foreach (var r in ehRegions)
            w.AddEH(r.Kind, r.TryStart, r.TryEnd, r.HandlerStart, r.HandlerEnd, r.FilterStart, r.CatchTypeRef);
        return ((uint)insns.Count, (uint)body.MaxStack, ehStart, (uint)ehRegions.Count);
    }

    /// <summary>The interpreter's per-call boxed-argument buffer size; the
    /// converter rejects wider external calls up front.</summary>
    private const int MaxImportArgs = 32;

    /// <summary>Reads a MemberReference's declaring-type name, the member name,
    /// and the generic context to decode the member's signature under. A plain
    /// TypeReference parent is an AOT base-image type (empty context). A
    /// TypeSpecification parent is a closed generic instantiation of a
    /// base-image type: it resolves to the instantiation's mangled registry name
    /// (or hits the missing-AOT-instantiation boundary), and its type arguments
    /// form the context so the member signature's <c>!n</c> parameters
    /// substitute to concrete types (e.g. <c>List&lt;int&gt;.Add(!0)</c> →
    /// <c>Add(Int32)</c>).</summary>
    private static (string TypeName, string MemberName, MemberReference Mr, GenericContext DeclContext) DecodeMemberRef(
        Compilation compilation, MethodInfo m, EntityHandle handle, string site, string what)
    {
        var reader = m.DeclaringClass.Module.Reader;
        // A generic-method call/ldftn carries a MethodSpecification: the closed
        // method type arguments plus the underlying member (a MemberReference into
        // a base-image type). Decode the args under the caller's context and unwrap
        // to that member; the returned GenericContext carries them so the signature
        // decode below substitutes the method's !!n parameters to concrete types
        // (Echo<int>: !!0 -> Int32), making the baked sigShape the instantiation's —
        // the loader's discriminator across a generic method's several same-named
        // instantiations. A generic method defined in the patch itself unwraps to a
        // MethodDefinition and is rejected by the token-kind check below (a later
        // slice, like generic patch types).
        TypeDesc[] methodArgs = Array.Empty<TypeDesc>();
        if (handle.Kind == HandleKind.MethodSpecification)
        {
            var spec = reader.GetMethodSpecification((MethodSpecificationHandle)handle);
            methodArgs = spec.DecodeSignature(compilation.SigProvider, m.Context).ToArray();
            handle = spec.Method;
        }
        if (handle.Kind != HandleKind.MemberReference)
            throw new NotSupportedException($"emit-patch: {site} — unsupported {what} token kind {handle.Kind}");
        var mr = reader.GetMemberReference((MemberReferenceHandle)handle);
        if (mr.Parent.Kind == HandleKind.TypeReference)
        {
            var owner = compilation.ExternalTypeRef(m.Module, (TypeReferenceHandle)mr.Parent);
            string typeName = owner.ExternalName!;
            compilation.RuntimeImports?.Reference(owner, reader.GetString(mr.Name),
                what == "field" ? "field" : "method", methodArgs.Length != 0);
            return (typeName, reader.GetString(mr.Name), mr, new GenericContext(Array.Empty<TypeDesc>(), methodArgs));
        }
        if (mr.Parent.Kind == HandleKind.TypeSpecification)
        {
            var declType = reader.GetTypeSpecification((TypeSpecificationHandle)mr.Parent)
                .DecodeSignature(compilation.SigProvider, m.Context);
            if (declType.Kind != TypeKind.ExternalGeneric)
                throw new NotSupportedException($"emit-patch: {site} — unsupported {what} declaring type {declType}");
            var ctx = new GenericContext(declType.GenericArgs!, methodArgs);
            return (declType.ExternalName!, reader.GetString(mr.Name), mr, ctx);
        }
        throw new NotSupportedException($"emit-patch: {site} — unsupported {what} parent {mr.Parent.Kind}");
    }

    /// <summary>Whether a call token is `System.Object::.ctor()` — the chain
    /// target of a patch constructor rooted directly at object. The runtime
    /// object layout has no constructor work to do, so the caller folds the
    /// call to dropping the receiver.</summary>
    private static bool IsObjectCtorCall(MetadataReader reader, EntityHandle handle)
    {
        if (handle.Kind != HandleKind.MemberReference)
            return false;
        var mr = reader.GetMemberReference((MemberReferenceHandle)handle);
        if (mr.Parent.Kind != HandleKind.TypeReference || reader.GetString(mr.Name) != ".ctor")
            return false;
        var tr = reader.GetTypeReference((TypeReferenceHandle)mr.Parent);
        return reader.GetString(tr.Namespace) == "System" && reader.GetString(tr.Name) == "Object";
    }

    /// <summary>Whether the instruction turns the runtime handles pushed just
    /// before it into a reflection object.</summary>
    private static bool IsFromHandleCall(MetadataReader reader, Instruction insn, bool isMethod, int handles)
    {
        if (insn.OpCode != ILOpCode.Call || SRME.EntityHandle(insn.Token) is not { Kind: HandleKind.MemberReference } handle)
            return false;
        var mr = reader.GetMemberReference((MemberReferenceHandle)handle);
        if (mr.Parent.Kind != HandleKind.TypeReference
            || reader.GetString(mr.Name) != (isMethod ? "GetMethodFromHandle" : "GetTypeFromHandle"))
            return false;
        var owner = reader.GetTypeReference((TypeReferenceHandle)mr.Parent);
        if (reader.GetString(owner.Name) != (isMethod ? "MethodBase" : "Type")
            || reader.GetString(owner.Namespace) != (isMethod ? "System.Reflection" : "System"))
            return false;
        var signature = reader.GetBlobReader(mr.Signature);
        signature.ReadSignatureHeader();
        return signature.ReadCompressedInteger() == handles;
    }

    /// <summary>Whether a member reference is a delegate constructor: the
    /// <c>.ctor(object, native int)</c> shape every delegate type declares. It is
    /// the reliable delegate discriminator on the patch surface — a base-image
    /// delegate type is not loaded here (no <see cref="ClassInfo.IsDelegate"/> to
    /// read), so the ctor signature stands in.</summary>
    private static bool IsDelegateCtorSig(MetadataReader reader, MemberReference mr, MethodSignature<TypeDesc> sig)
    {
        if (reader.GetString(mr.Name) != ".ctor")
            return false;
        if (sig.ParameterTypes.Length != 2 || !sig.ReturnType.IsVoid || !sig.Header.IsInstance)
            return false;
        var p1 = sig.ParameterTypes[1];
        bool secondIsIntPtr =
            (p1.Kind == TypeKind.Primitive && p1.Primitive == PrimitiveTypeCode.IntPtr)
            || (p1.Kind == TypeKind.External && p1.ExternalName == "System.IntPtr");
        return sig.ParameterTypes[0].IsObject && secondIsIntPtr;
    }

    private static int ParameterCount(MetadataReader reader, EntityHandle handle)
    {
        if (handle.Kind == HandleKind.MethodSpecification)
            handle = reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method;
        var signature = reader.GetBlobReader(handle.Kind == HandleKind.MethodDefinition
            ? reader.GetMethodDefinition((MethodDefinitionHandle)handle).Signature
            : reader.GetMemberReference((MemberReferenceHandle)handle).Signature);
        if (signature.ReadSignatureHeader().IsGeneric)
            signature.ReadCompressedInteger();
        return signature.ReadCompressedInteger();
    }

    /// <summary>Whether a constrained. type is a value type. Offline, nothing tells
    /// an external value type from a class.</summary>
    private static bool IsValueType(Compilation compilation, TypeDesc type, string site, int offset)
    {
        if (type.Kind == TypeKind.Primitive)
            return !type.IsString && !type.IsObject;
        if (type.Kind is not (TypeKind.External or TypeKind.ExternalGeneric))
            return SlotOf(compilation, type) is not null ? false
                : throw new NotSupportedException($"emit-patch: {site} — constrained. type {type} is not supported yet at IL_{offset:X4}");
        if (compilation.RuntimeImports is not { } imports)
            throw new NotSupportedException($"emit-patch: {site} — constrained. type {type} is not supported yet at IL_{offset:X4}");
        return !type.IsString && !type.IsObject && imports.IsValueType(type);
    }

    private static bool IsObjectVirtual(string name, MethodSignature<TypeDesc> sig) => name switch
    {
        "ToString" or "GetHashCode" => sig.ParameterTypes.Length == 0,
        "Equals" => sig.ParameterTypes.Length == 1 && sig.ParameterTypes[0].IsObject,
        _ => false,
    };

    /// <summary>Resolves a call/newobj token to a (deduped) method import.
    /// External call fence: a cross-assembly static or instance method (or
    /// `.ctor` for newobj) over scalar/String/AOT-reference-type arguments and
    /// returns. The import's [return, params...] EntityRef run goes into the
    /// LocalSigTable (its start index in aux1) so the runtime binder derives
    /// the box/unbox marshalling without parsing signatures. A receiver
    /// <paramref name="byAddress"/> is a managed pointer to a value type, which is
    /// <paramref name="constraint"/> for a constrained. call.</summary>
    private static ImportCall ResolveCallImport(Compilation compilation, BpiWriter w,
        Dictionary<string, uint> typeImports, Dictionary<string, uint> methodImports,
        MethodInfo m, int token, bool isNewobj, bool byAddress = false, TypeDesc? constraint = null)
    {
        string site = $"{m.DeclaringClass.FullName}.{m.Name}";
        var (typeName, methodName, mr, declCtx) = DecodeMemberRef(
            compilation, m, SRME.EntityHandle(token), site, isNewobj ? "newobj" : "call-target");

        // Decode the member signature under the declaring type's generic context
        // so a call on a closed generic instantiation substitutes the declaring
        // type's !n parameters to concrete types (List<int>.Add(!0) → Add(Int32)).
        var sig = mr.DecodeMethodSignature(compilation.SigProvider, declCtx);
        bool isInstance = sig.Header.IsInstance;
        // Multicast: `+=`/`-=` on a delegate lower to Delegate.Combine/Remove.
        // A file patch supports only single-target delegates (the combined invocation
        // list is not baked), so reject the combinators with a clear message.
        if (w.Runtime is null && typeName is "System.Delegate" or "System.MulticastDelegate"
            && methodName is "Combine" or "Remove")
            throw new NotSupportedException($"emit-patch: {site} — combining delegates (Delegate.{methodName} / multicast +=) is not supported yet (single-target delegates only)");
        // A generic-method call: DecodeMemberRef captured the closed method type
        // arguments into declCtx.MethodArgs and the signature above was decoded
        // under them, so sig.ParameterTypes/ReturnType are the instantiation's
        // concrete types and the baked sigShape (led by those type arguments) and
        // param EntityRefs are the instantiation's — the loader binds the import to
        // that one instantiation among the several the base emits under this name,
        // even when its signature never names a type argument. File patches
        // require the closed method in the base. RunIL can also close a retained
        // definition. Both require concrete method arguments.
        if (sig.GenericParameterCount != declCtx.MethodArgs.Length)
            throw new NotSupportedException($"emit-patch: {site} — generic external call {typeName}.{methodName} is not a closed instantiation");
        if (isNewobj)
        {
            if (methodName != ".ctor" || !isInstance || !sig.ReturnType.IsVoid)
                throw new NotSupportedException($"emit-patch: {site} — newobj target {typeName}.{methodName} is not a plain instance constructor");
        }
        else if (methodName == ".cctor" || (methodName == ".ctor" && !isInstance))
        {
            // A direct instance `.ctor` call is the base-ctor chain of an
            // inheriting patch constructor and binds like any instance call.
            throw new NotSupportedException($"emit-patch: {site} — direct constructor call {typeName}.{methodName} is not supported");
        }
        if (sig.ParameterTypes.Length > MaxImportArgs)
            throw new NotSupportedException($"emit-patch: {site} — external call {typeName}.{methodName} takes more than {MaxImportArgs} arguments (not supported yet)");

        var args = new SlotType[sig.ParameterTypes.Length];
        var paramRefs = new uint[sig.ParameterTypes.Length];
        for (int i = 0; i < sig.ParameterTypes.Length; i++)
        {
            (paramRefs[i], args[i]) = EncodePosition(compilation, w, typeImports, w.ImportedPatchTypes,
                sig.ParameterTypes[i], site, $"external call {typeName}.{methodName} argument");
        }
        SlotType? result = null;
        uint retRef = 0xFFFFFFFFu;
        if (!sig.ReturnType.IsVoid)
        {
            (retRef, result) = EncodePosition(compilation, w, typeImports, w.ImportedPatchTypes,
                sig.ReturnType, site, $"external call {typeName}.{methodName} return");
        }

        bool constructsValue = isNewobj && DeclaringValueType(compilation, m, token) is { } constructed
            && (compilation.RuntimeImports!.IsByRefLike(constructed)
                ? throw new NotSupportedException($"emit-patch: {site} — constructing by-ref-like type {constructed} is not supported")
                : true);
        uint typeImport = TypeImportOf(w, typeImports, typeName);
        string shape = AbiContract.ImportShape(sig, declCtx.MethodArgs);
        uint receiver = isInstance && byAddress ? CallByAddress : 0;
        string key = typeName + "::" + methodName + (receiver != 0 ? "#a" : isInstance ? "#i" : "#s") + shape;
        uint declaring = typeImport; // of the method that a box of the receiver runs
        if (constraint is not null)
        {
            string valueType = constraint.Kind == TypeKind.Primitive ? "System." + constraint.Primitive : constraint.ExternalName!;
            if (constraint.Kind == TypeKind.External)
                compilation.RuntimeImports?.Scope(constraint);
            receiver |= CallConstrained;
            key += "\0" + valueType;
            typeImport = TypeImportOf(w, typeImports, valueType);
        }
        else if (receiver != 0 && IsObjectVirtual(methodName, sig))
        {
            // The value type may keep no row of an override that its boxes still dispatch to.
            receiver |= CallConstrained;
        }
        object? binding = null;
        if (w.Runtime?.Live is { } live)
        {
            // Two live members can share every name.
            binding = live.Member(token);
            key += "\0" + token;
        }
        else if (w.Runtime is { } runtime && declCtx.MethodArgs.Length != 0)
        {
            // The wire shape names arguments without their assembly scopes.
            var arguments = runtime.Describe(null, declCtx.MethodArgs);
            binding = arguments;
            key += "\0" + string.Join("\0", arguments);
        }
        if (!methodImports.TryGetValue(key, out uint methodImport))
        {
            // The signature run: return EntityRef (0xFFFFFFFF for void), then
            // one EntityRef per parameter.
            uint sigOff = w.LocalSigCount;
            w.AddLocalSig(retRef);
            foreach (var r in paramRefs)
                w.AddLocalSig(r);
            if ((receiver & CallConstrained) != 0)
                w.AddLocalSig(ImportRef(declaring));
            uint aux0 = (uint)sig.ParameterTypes.Length | (isInstance ? 0x10000u : 0u) | receiver;
            methodImport = w.AddImport(2, w.InternName(methodName), typeImport,
                w.InternName(shape), aux0, sigOff);
            if (binding is not null)
                w.Runtime!.Bindings[(int)methodImport] = binding;
            methodImports[key] = methodImport;
        }
        return new ImportCall
        {
            ImportIdx = methodImport,
            IsInstance = isInstance,
            IsConstrained = (receiver & CallConstrained) != 0,
            Args = args,
            Return = result,
            ConstructsValue = constructsValue,
        };
    }

    /// <summary>The value type that declares the member of a token, else null. Offline,
    /// nothing tells an external value type from a class.</summary>
    private static TypeDesc? DeclaringValueType(Compilation compilation, MethodInfo m, int token)
    {
        if (compilation.RuntimeImports is not { } imports)
            return null;
        var reader = m.DeclaringClass.Module.Reader;
        var handle = SRME.EntityHandle(token);
        if (handle.Kind == HandleKind.MethodSpecification)
            handle = reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method;
        if (handle.Kind != HandleKind.MemberReference)
            return null;
        var parent = reader.GetMemberReference((MemberReferenceHandle)handle).Parent;
        TypeDesc? owner = parent.Kind switch
        {
            HandleKind.TypeReference => compilation.ExternalTypeRef(m.Module, (TypeReferenceHandle)parent),
            HandleKind.TypeSpecification => reader.GetTypeSpecification((TypeSpecificationHandle)parent)
                .DecodeSignature(compilation.SigProvider, m.Context),
            _ => null,
        };
        return owner is { Kind: TypeKind.External or TypeKind.ExternalGeneric } && !owner.IsString && !owner.IsObject
            && imports.IsValueType(owner) ? owner : null;
    }

    /// <summary>Resolves a field token to a (deduped) field import. Field
    /// fence: a cross-assembly field of scalar/String/AOT-reference type, and with
    /// live types of any struct held by value (fields are unique by name — no overload
    /// discrimination). aux1 carries the field type's EntityRef so the runtime binder
    /// derives the box/unbox marshalling; the actual storage is reached through the bound
    /// Dn2CppFieldInfo accessors. Returns the import index, the field's slot type for the
    /// caller's stack simulation, and whether a value type declares it.</summary>
    private static (uint ImportIdx, SlotType Type, bool ValueOwner) ResolveFieldImport(Compilation compilation, BpiWriter w,
        Dictionary<string, uint> typeImports, Dictionary<string, uint> fieldImports,
        MethodInfo m, int token)
    {
        string site = $"{m.DeclaringClass.FullName}.{m.Name}";
        var (typeName, fieldName, mr, declCtx) = DecodeMemberRef(
            compilation, m, SRME.EntityHandle(token), site, "field");

        var fieldType = mr.DecodeFieldSignature(compilation.SigProvider, declCtx);
        var (typeRef, slot) = EncodeSlot(compilation, w, typeImports, w.ImportedPatchTypes,
            fieldType, site, $"field {typeName}.{fieldName}");

        uint typeImport = TypeImportOf(w, typeImports, typeName);
        string key = typeName + "::" + fieldName;
        if (!fieldImports.TryGetValue(key, out uint fieldImport))
        {
            fieldImport = w.AddImport(3, w.InternName(fieldName), typeImport,
                w.InternName(fieldType.ToString()), 0, typeRef);
            if (w.Runtime?.Live is { } live)
                w.Runtime.Bindings[(int)fieldImport] = live.Member(token);
            fieldImports[key] = fieldImport;
        }
        return (fieldImport, slot, DeclaringValueType(compilation, m, token) is not null);
    }

    /// <summary>The sigShape string: SigKey without the leading name —
    /// <c>(paramTypes):retType</c> in TypeDesc rendering. Delegates to the shared
    /// <see cref="AbiContract.SigShape"/> renderer, which
    /// <see cref="AbiContract.ImportShape"/> also builds on, so a converter-baked
    /// import shape and a base-emitted method-row shape agree byte-for-byte (the
    /// loader matches them by string equality).</summary>
    private static string SigShape(MethodSignature<TypeDesc> sig) => AbiContract.SigShape(sig);

    /// <summary>Registry name → each vtable slot's SigKey in slot order.</summary>
    private static Dictionary<string, List<string>> ReadManifestVtables(string json) =>
        ReadManifestSlotMap(json, "\"vtables\"");

    /// <summary>Interface registry name → each method slot's SigKey in declaration order.</summary>
    private static Dictionary<string, List<string>> ReadManifestInterfaces(string json) =>
        ReadManifestSlotMap(json, "\"interfaces\"");

    /// <summary>Resolves a closed generic instantiation of a base-image type to
    /// its mangled registry name against the manifest's instantiations map, or
    /// null when the base image never emitted it (the missing-AOT-instantiation
    /// boundary — the SignatureProvider turns null into a clear rejection). The
    /// open-definition name arrives with its arity backtick (e.g.
    /// <c>System.Collections.Generic.List`1</c>); the lookup key strips it and
    /// appends the arguments' <see cref="TypeDesc.ToString"/> rendering, the same
    /// key the base build wrote (<see cref="AbiContract.InstantiationKey"/>).</summary>
    private static TypeDesc? ResolveExternalGeneric(Dictionary<string, string> instantiations,
        string openDefName, TypeDesc[] args, string? classSuffix = null)
    {
        // A nested definition keeps the arity of the type around it.
        int tick = openDefName.IndexOf('`', openDefName.LastIndexOfAny(['+', '/']) + 1);
        string stripped = tick >= 0 ? openDefName.Substring(0, tick) : openDefName;
        string key = AbiContract.InstantiationKey(stripped, args, classSuffix);
        return instantiations.TryGetValue(key, out string? mangled)
            ? TypeDesc.MakeExternalGeneric(mangled, args)
            : null;
    }

    private static Dictionary<string, string> ReadManifestInstantiations(string json) =>
        ReadManifestStringMap(json, "\"instantiations\"");

    /// <summary>Shim simple name → the base build's recorded default-reference verdict.</summary>
    private static Dictionary<string, string> ReadManifestDefaultRefs(string json)
    {
        var result = ReadManifestStringMap(json, "\"defaultRefs\"");
        foreach (var (shim, _) in Compilation.DefaultReferences)
            if (!result.ContainsKey(shim))
                throw new NotSupportedException($"emit-patch: base-abi.json has no default reference verdict for '{shim}'; rebuild the base image");
        return result;
    }

    private static int SkipManifestSpaces(string json, int index)
    {
        while (index < json.Length && json[index] is ' ' or '\t' or '\r' or '\n')
            index++;
        return index;
    }

    private static int ManifestValueStart(string json, string key)
    {
        // A type name inside a slot map can equal a manifest key. Match only
        // top-level properties, skipping quoted strings as well as nested maps.
        int depth = 0;
        for (int i = 0; i < json.Length; i++)
        {
            if (json[i] is '{' or '[')
                depth++;
            else if (json[i] is '}' or ']')
                depth--;
            else if (json[i] == '"')
            {
                int start = i;
                while (++i < json.Length && json[i] != '"')
                    if (json[i] == '\\')
                        i++;
                if (i >= json.Length)
                    break;
                if (depth != 1 || i - start + 1 != key.Length
                    || string.CompareOrdinal(json, start, key, 0, key.Length) != 0)
                    continue;
                int colon = SkipManifestSpaces(json, i + 1);
                if (colon < json.Length && json[colon] == ':')
                    return SkipManifestSpaces(json, colon + 1);
            }
        }
        throw new NotSupportedException($"emit-patch: base-abi.json is missing {key}; rebuild the base image");
    }

    private static int ManifestObjectStart(string json, string key)
    {
        int i = ManifestValueStart(json, key);
        if (i >= json.Length || json[i] != '{')
            throw new NotSupportedException($"emit-patch: malformed {key} object in base-abi.json");
        return i + 1;
    }

    private static void RequireManifestVersion(string json)
    {
        int start = ManifestValueStart(json, "\"contractVersion\"");
        int end = start;
        while (end < json.Length && json[end] is >= '0' and <= '9')
            end++;
        int delimiter = SkipManifestSpaces(json, end);
        if (!int.TryParse(json[start..end], out int version) || version != AbiContract.ManifestVersion
            || delimiter >= json.Length || json[delimiter] != ',')
            throw new NotSupportedException("emit-patch: unsupported base-abi.json contract version; rebuild the base image");
    }

    /// <summary>Parses a base-abi.json flat <c>"&lt;key&gt;": { "k": "v", ... }</c>
    /// object into a string map (hand-parsed — the manifest is machine-written).
    /// Shared by the instantiations map and the default-reference record.</summary>
    private static Dictionary<string, string> ReadManifestStringMap(string json, string key)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        int i = ManifestObjectStart(json, key);
        while (true)
        {
            while (i < json.Length && (json[i] is ' ' or '\t' or '\r' or '\n' or ','))
                i++;
            if (i >= json.Length)
                throw new NotSupportedException($"emit-patch: malformed {key} object in base-abi.json");
            if (json[i] == '}')
                break;
            string k = ParseJsonString(json, ref i);
            while (i < json.Length && (json[i] is ' ' or '\t' or '\r' or '\n' or ':'))
                i++;
            if (i >= json.Length || json[i] != '"')
                throw new NotSupportedException($"emit-patch: malformed {key} object in base-abi.json");
            result[k] = ParseJsonString(json, ref i);
        }
        return result;
    }

    /// <summary>Rejects a patch whose <c>-r</c> set carries a shipped shim the BASE
    /// image did not: the patch's model would resolve names against classes that
    /// exist nowhere in the base, and the baked import would bind against nothing at
    /// load time — a failure with its cause long gone. Refuse at bake instead,
    /// naming the shim, the base's own verdict, and the remedy. The opposite
    /// asymmetry is benign and deliberately allowed: a patch binds to the base by
    /// name and never re-lowers a base body, so a shim the base injected is
    /// invisible from here.
    ///
    /// <para>An outcome of <c>Injected</c> or <c>AlreadyLoaded</c> means the base
    /// image carried the shim; everything else — <c>TriggerAbsent</c>,
    /// <c>Suppressed</c>, <c>NotFound</c> — means it did not.</para>
    ///
    /// <para>Runs BEFORE <c>Compilation.Create</c> and matches on the reference FILE
    /// name, because the claim is about the <c>-r</c> set the caller passed, not
    /// about a built model. Loading the shim first produces the unreadable failure
    /// this replaces: the shim drags in generics the base never emitted, so Create
    /// dies on an AOT-instantiation boundary naming nothing about the shim.</para></summary>
    private static void CheckDefaultRefSymmetry(
        IReadOnlyList<string> paths, Dictionary<string, string> baseDefaultRefs)
    {
        foreach (string path in paths)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            string? outcome = null;
            foreach (var entry in baseDefaultRefs)
            {
                if (string.Equals(entry.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    outcome = entry.Value;
                    break;
                }
            }
            if (outcome is null
                || outcome is nameof(Compilation.DefaultRefOutcome.Injected)
                           or nameof(Compilation.DefaultRefOutcome.AlreadyLoaded))
                continue;
            throw new NotSupportedException(
                $"emit-patch: the patch load set carries the shim '{name}', which the "
                + $"base image does not (the base build recorded '{outcome}'). A patch's "
                + "model must be a copy of the base build's -r set: names resolved "
                + "against a shim the base never loaded bake into imports that bind "
                + "against nothing at load time. Drop the -r, or rebuild the base so it "
                + "carries the shim too.");
        }
    }

    /// <summary>Parses a base-abi.json <c>"&lt;key&gt;": { "name": [ "sig", ... ] }</c>
    /// object into a name → slot-SigKey-list map (hand-parsed — the manifest is
    /// machine-written). Shared by the vtable and interface slot maps.</summary>
    private static Dictionary<string, List<string>> ReadManifestSlotMap(string json, string key)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        int i = ManifestObjectStart(json, key);
        while (true)
        {
            while (i < json.Length && (json[i] is ' ' or '\t' or '\r' or '\n' or ','))
                i++;
            if (i >= json.Length)
                throw new NotSupportedException($"emit-patch: malformed {key} object in base-abi.json");
            if (json[i] == '}')
                break;
            string name = ParseJsonString(json, ref i);
            while (i < json.Length && (json[i] is ' ' or '\t' or '\r' or '\n' or ':'))
                i++;
            if (i >= json.Length || json[i] != '[')
                throw new NotSupportedException($"emit-patch: malformed {key} object in base-abi.json");
            i++;
            var slots = new List<string>();
            while (true)
            {
                while (i < json.Length && (json[i] is ' ' or '\t' or '\r' or '\n' or ','))
                    i++;
                if (i >= json.Length)
                    throw new NotSupportedException($"emit-patch: malformed {key} object in base-abi.json");
                if (json[i] == ']')
                {
                    i++;
                    break;
                }
                slots.Add(ParseJsonString(json, ref i));
            }
            result[name] = slots;
        }
        return result;
    }

    /// <summary>Parses the JSON string starting at <paramref name="i"/>
    /// (which must point at the opening quote), leaving <paramref name="i"/>
    /// just past the closing quote. Handles the two escapes the manifest
    /// writer emits (\\ and \").</summary>
    private static string ParseJsonString(string json, ref int i)
    {
        if (i >= json.Length || json[i] != '"')
            throw new NotSupportedException("emit-patch: malformed string in base-abi.json");
        i++;
        var sb = new System.Text.StringBuilder();
        while (i < json.Length && json[i] != '"')
        {
            char ch = json[i];
            if (ch == '\\')
            {
                i++;
                if (i >= json.Length)
                    break;
                ch = json[i];
            }
            sb.Append(ch);
            i++;
        }
        if (i >= json.Length)
            throw new NotSupportedException("emit-patch: malformed string in base-abi.json");
        i++; // past the closing quote
        return sb.ToString();
    }

    /// <summary>Pulls the 16-hex-digit hash out of a base-abi.json body (schema
    /// in BPI-FORMAT.md; hand-parsed — the manifest is machine-written).</summary>
    private static ulong ReadManifestHash(string json)
    {
        const string key = "\"hash\": \"0x";
        int at = json.IndexOf(key, StringComparison.Ordinal);
        if (at < 0 || at + key.Length + 16 > json.Length)
            throw new NotSupportedException("emit-patch: base-abi.json carries no \"hash\": \"0x…\" entry");
        ulong value = 0;
        for (int i = 0; i < 16; i++)
        {
            char c = json[at + key.Length + i];
            int nibble = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'f' => c - 'a' + 10,
                >= 'A' and <= 'F' => c - 'A' + 10,
                _ => throw new NotSupportedException("emit-patch: malformed hash in base-abi.json"),
            };
            value = (value << 4) | (uint)nibble;
        }
        return value;
    }
}
