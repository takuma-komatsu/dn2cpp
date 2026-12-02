using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

internal sealed partial class Compilation
{
    private readonly StrippingLevel _strippingLevel;
    private readonly HashSet<ClassInfo> _mediumTypes = new();
    private readonly HashSet<(int Module, TypeDefinitionHandle Handle)> _mediumDefinitions = new();
    private readonly HashSet<(int Module, TypeDefinitionHandle Handle)> _mediumAttributeDefinitions = new();
    private readonly HashSet<MethodInfo> _mediumMethods = new();
    private readonly Queue<TypeDesc> _mediumPending = new();
    private readonly Dictionary<ClassInfo, ClassInfo?> _mediumPredecessors = new();
    private readonly Dictionary<ClassInfo, MethodInfo?> _mediumSources = new();
    private readonly Dictionary<MethodInfo, ClassInfo> _mediumMethodOwners = new();
    private ClassInfo? _mediumOwner;

    internal bool KeepsTypeAttributeMetadata(ClassInfo cls) => KeepsTypeAttributeMetadata(cls.Module, cls.Handle);

    internal bool KeepsTypeAttributeMetadata(Module module, TypeDefinitionHandle handle) => IsUserModule(module)
        || _mediumAttributeDefinitions.Contains((module.Index, handle));

    // Attribute blobs may serialize a scalar under a loaded forwarding facade.
    // Reuse the TypeRef resolver so retention and attribute emission share its identity.
    internal TypeDesc ResolveAttributeTypeName(string name)
    {
        var type = ResolveSerializedTypeName(name);
        if (!_strippingLevel.UsesTypeWideRetention() || type.Kind != TypeKind.External)
            return type;
        string chain = SerializedTypeNamePrefix(name);
        int comma = name.IndexOf(',');
        if (comma < 0 || chain.IndexOfAny(new[] { '[', ']', '\\', '*', '&' }) >= 0)
            return type;
        string assembly = name[(comma + 1)..].Split(',')[0].Trim();
        var facade = Modules.FirstOrDefault(m => m.AssemblyName.Equals(assembly, StringComparison.OrdinalIgnoreCase));
        if (facade is not null)
        {
            int plus = chain.IndexOf('+');
            string head = plus < 0 ? chain : chain[..plus];
            int dot = head.LastIndexOf('.');
            string ns = dot < 0 ? "" : head[..dot], simple = dot < 0 ? head : head[(dot + 1)..];
            if (TypeIndex().TryGetValue((ns, simple), out var candidates))
            {
                var resolved = ResolveAssemblyType(assembly, ns, simple, candidates, facade, default);
                for (int link = plus; link >= 0 && resolved is not null;)
                {
                    var (module, declaring) = TemplateOrClassDef(resolved);
                    if (module is null)
                    {
                        resolved = null;
                        break;
                    }
                    int next = chain.IndexOf('+', link + 1);
                    string nestedName = next < 0 ? chain[(link + 1)..] : chain[(link + 1)..next];
                    resolved = null;
                    foreach (var nested in module.Reader.GetTypeDefinition(declaring).GetNestedTypes())
                        if (module.Reader.StringComparer.Equals(module.Reader.GetTypeDefinition(nested).Name, nestedName))
                        {
                            resolved = MakeTypeDescFor(module, nested);
                            break;
                        }
                    link = next;
                }
                if (resolved is not null)
                    return resolved;
            }
        }
        return TypeDesc.MakeExternal(type.ExternalName!, assembly: assembly);
    }

    internal PrimitiveTypeCode AttributeEnumUnderlying(TypeDesc type)
    {
        if (_strippingLevel.UsesTypeWideRetention()
            && (type.Class is not { } cls || !EnsureShape(cls).IsEnum))
            throw new NotSupportedException("Custom attribute enum " + type
                + (type.ExternalAssembly is { } assembly ? ", " + assembly : "")
                + " has no resolved enum definition; its encoded width is unknown");
        return SerializedEnumUnderlying(type);
    }

    // Only executable edges and retained structure feed this queue. A model shell,
    // signature probe or overload candidate is not evidence of static use.
    private void NoteMediumType(TypeDesc? type)
    {
        if (!_strippingLevel.UsesTypeWideRetention() || type is null || type.IsCanonPlaceholder)
            return;
        if (type.FunctionSignature is { } function)
            foreach (var part in function.Types)
                NoteMediumType(part);
        if (type.Element is { } element)
            NoteMediumType(element);
        if (type.GenericArgs is { } arguments)
            foreach (var argument in arguments)
                NoteMediumType(argument);
        if (type.Kind == TypeKind.Primitive)
        {
            if (FindClassByFullName("System." + type.Primitive) is { } primitive)
                NoteMediumType(TypeDesc.MakeClass(primitive));
            return;
        }
        if (type.Kind is TypeKind.External or TypeKind.ExternalGeneric)
        {
            if (type.ExternalName is { } name)
            {
                if (FindClassByFullName(name) is { } external)
                    NoteMediumType(TypeDesc.MakeClass(external));
                else if (OpenGenericDefHandleByName(name) is { } definition)
                    NoteMediumType(TypeDesc.MakeTemplate(definition.Module, definition.Handle));
            }
            return;
        }
        if (type.Kind == TypeKind.Template)
        {
            if (type.TemplateModule!.ExcludesTypeWideRetention) return;
            _mediumAttributeDefinitions.Add((type.TemplateModule!.Index, type.TemplateHandle));
            if (_mediumDefinitions.Add((type.TemplateModule!.Index, type.TemplateHandle)))
                _mediumPending.Enqueue(type);
            return;
        }
        if (type.Kind != TypeKind.Class || type.Class is not { } cls)
            return;
        foreach (var argument in cls.Context.TypeArgs)
            NoteMediumType(argument);
        // Only the owning definition is excluded from the synthetic sweep. Its
        // real calls and any non-framework structural arguments still carry use.
        if (cls.Module.ExcludesTypeWideRetention) return;
        if (ContainsCanonPlaceholder(cls))
            return;
        if (ContainsGenericVar(cls))
        {
            NoteMediumType(TypeDesc.MakeTemplate(cls.Module, cls.Handle));
            return;
        }
        if (!_mediumTypes.Add(cls))
            return;
        _mediumAttributeDefinitions.Add((cls.Module.Index, cls.Handle));
        _mediumPredecessors.Add(cls, _mediumOwner);
        _mediumSources.Add(cls, _scanningBody ? _currentScan : null);
        _mediumPending.Enqueue(type);
    }

    private bool MediumNativeSignatureOwner(TypeDesc? owner)
    {
        if (owner?.Class is { } cls)
        {
            if (cls.Module.AssemblyName != "System.Private.CoreLib"
                && !cls.Module.AssemblyName.StartsWith("System.", StringComparison.Ordinal))
                return false;
            return cls.Module.AssemblyName == "System.Private.CoreLib" && cls.FullName == "System.Threading.ThreadPool"
                || IsFrameworkEventSourceProvider(EnsureShape(cls));
        }
        if (owner is not { Kind: TypeKind.Template, TemplateModule: { } module })
            return false;
        if (module.AssemblyName != "System.Private.CoreLib"
            && !module.AssemblyName.StartsWith("System.", StringComparison.Ordinal))
            return false;
        // An open provider has no ClassInfo of its own. Follow raw definitions,
        // including open generic bases, with the same ancestry test as the closed helper.
        var handle = owner.TemplateHandle;
        var context = GenericContext.Empty;
        var seen = new HashSet<(int, TypeDefinitionHandle)>();
        while (seen.Add((module.Index, handle)))
        {
            var definition = module.Reader.GetTypeDefinition(handle);
            if (definition.BaseType.IsNil)
                break;
            var parent = ResolveTypeTokenForScan(module, definition.BaseType, context);
            if (parent?.Class?.FullName == "System.Diagnostics.Tracing.EventSource"
                || parent?.ExternalName == "System.Diagnostics.Tracing.EventSource")
                return true;
            var (parentModule, parentHandle) = TemplateOrClassDef(parent);
            if (parentModule is null)
                break;
            module = parentModule;
            handle = parentHandle;
            context = parent?.Class?.Context ?? GenericContext.Empty;
        }
        return false;
    }

    private void NoteMediumSignatureIdentity(TypeDesc type)
    {
        if (type.Kind is TypeKind.ByRef or TypeKind.Pointer && type.Element is { } element)
            NoteMediumSignatureIdentity(element);
        else if (type.FunctionSignature is { } function)
            foreach (var part in function.Types) NoteMediumSignatureIdentity(part);
        else
            NoteTypeIdentityClosure(type, keepSeed: false);
    }

    private void NoteMediumSignature(MethodSignature<TypeDesc> signature, bool metadataOnly = false)
    {
        if (metadataOnly)
        {
            NoteMediumSignatureIdentity(signature.ReturnType);
            foreach (var parameter in signature.ParameterTypes)
                NoteMediumSignatureIdentity(parameter);
            return;
        }
        NoteMediumType(signature.ReturnType);
        foreach (var parameter in signature.ParameterTypes)
            NoteMediumType(parameter);
    }

    private void NoteMediumMethod(MethodInfo method)
    {
        if (!_strippingLevel.UsesTypeWideRetention() || !_mediumMethods.Add(method))
            return;
        NoteMediumType(TypeDesc.MakeClass(method.DeclaringClass));
        NoteMediumSignature(method.Signature, MediumNativeSignatureOwner(TypeDesc.MakeClass(method.DeclaringClass)));
        foreach (var argument in method.Context.MethodArgs)
            NoteMediumType(argument);
    }

    private void NoteMediumBodyTypes(MethodInfo method, MethodBodyBlock body)
    {
        if (!_strippingLevel.UsesTypeWideRetention())
            return;
        NoteMediumBodyTypes(method.Module, body, method.Context);
    }

    private void NoteMediumBodyTypes(Module module, MethodBodyBlock body, GenericContext context)
    {
        if (!body.LocalSignature.IsNil)
            foreach (var type in module.Reader.GetStandaloneSignature(body.LocalSignature)
                         .DecodeLocalSignature(SigProvider, context))
                NoteMediumType(type);
        foreach (var region in body.ExceptionRegions)
            if (region.Kind == ExceptionRegionKind.Catch)
                NoteMediumType(ResolveTypeTokenForScan(module, region.CatchType, context));
    }

    private void NoteMediumOperand(Module module, EntityHandle handle, GenericContext context,
        TypeDesc[]? methodArguments = null)
    {
        if (!_strippingLevel.UsesTypeWideRetention())
            return;
        var reader = module.Reader;
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition:
            case HandleKind.TypeReference:
            case HandleKind.TypeSpecification:
                NoteMediumType(ResolveTypeTokenForScan(module, handle, context));
                break;
            case HandleKind.FieldDefinition:
            {
                var field = reader.GetFieldDefinition((FieldDefinitionHandle)handle);
                NoteMediumType(GetTypeDescForDefinition(module, field.GetDeclaringType()));
                NoteMediumType(field.DecodeSignature(SigProvider, context));
                break;
            }
            case HandleKind.MethodDefinition:
            {
                var method = reader.GetMethodDefinition((MethodDefinitionHandle)handle);
                var owner = GetTypeDescForDefinition(module, method.GetDeclaringType());
                NoteMediumType(owner);
                NoteMediumSignature(method.DecodeSignature(SigProvider,
                    new GenericContext(context.TypeArgs, methodArguments ?? Array.Empty<TypeDesc>())),
                    MediumNativeSignatureOwner(owner));
                break;
            }
            case HandleKind.MemberReference:
            {
                var member = reader.GetMemberReference((MemberReferenceHandle)handle);
                var owner = ResolveTypeTokenForScan(module, member.Parent, context);
                NoteMediumType(owner);
                var memberContext = new GenericContext(
                    owner?.Class?.Context.TypeArgs ?? owner?.GenericArgs ?? Array.Empty<TypeDesc>(),
                    methodArguments ?? Array.Empty<TypeDesc>());
                if (member.GetKind() == MemberReferenceKind.Field)
                    NoteMediumType(member.DecodeFieldSignature(SigProvider, memberContext));
                else
                    NoteMediumSignature(member.DecodeMethodSignature(SigProvider, memberContext), MediumNativeSignatureOwner(owner));
                break;
            }
            case HandleKind.MethodSpecification:
            {
                var method = reader.GetMethodSpecification((MethodSpecificationHandle)handle);
                var arguments = method.DecodeSignature(SigProvider, context).ToArray();
                foreach (var argument in arguments)
                    NoteMediumType(argument);
                NoteMediumOperand(module, method.Method, context, arguments);
                break;
            }
            case HandleKind.StandaloneSignature:
                NoteMediumSignature(reader.GetStandaloneSignature((StandaloneSignatureHandle)handle)
                    .DecodeMethodSignature(SigProvider, context));
                break;
        }
    }

    private void RetainFrameworkTokenConstructor(Module source, TypeDesc? type)
    {
        // A Type passed through opaque library storage can later construct the
        // concrete class named here. A rewritten framework image cannot supply
        // bodies from this late demand unless ILDiet independently retained them.
        if (!_strippingLevel.UsesTypeWideRetention() || source.IsTargetFramework
            || type is not { Kind: TypeKind.Class, Class: { } owner }
            || !owner.Module.IsTargetFramework || owner.Module.IsILDietRewritten
            || ContainsGenericVar(owner) || ContainsCanonPlaceholder(owner)
            || EnsureShape(owner) is not { IsAbstract: false, IsInterface: false,
                IsValueType: false, IsDelegate: false, IntrinsicCppName: null })
            return;
        ReachAccessedMembers(owner, System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicParameterlessConstructor);
    }

    private void SeedLowInputTypes()
    {
        if (_strippingLevel != StrippingLevel.Low || AppModule.IsTargetFramework)
            return;
        // Root definitions, not whichever closed instances happened to be
        // decoded while building the model. Open definitions need identities,
        // but only real references can supply arguments for executable bodies.
        foreach (var handle in AppModule.Reader.TypeDefinitions)
        {
            if (AppModule.ClassMap.TryGetValue(handle, out var cls) && cls.Name != "<Module>")
                NoteMediumType(TypeDesc.MakeClass(cls));
            else if (AppModule.GenericTemplates.Contains(handle))
            {
                NoteMediumType(TypeDesc.MakeTemplate(AppModule, handle));
                NoteTypeofOpenGenericDef(GenericDefinitionKey(AppModule, handle),
                    ResolveOpenGenericDefKind(AppModule, handle), GenericParamNames(AppModule, handle));
            }
        }
    }

    private bool RetainPendingMediumTypes()
    {
        if (_mediumPending.Count == 0)
            return false;
        // Snapshot the queue: newly named structure is shaped by the next drain
        // before its members are read under strict completion.
        int count = _mediumPending.Count;
        while (count-- > 0)
        {
            var type = _mediumPending.Dequeue();
            var previousOwner = _mediumOwner;
            var previousScan = _currentScan;
            _mediumOwner = type.Class;
            _currentScan = null;
            try
            {
                if (type.Class is { } cls)
                    RetainMediumClass(cls);
                else
                    RetainMediumDefinition(type.TemplateModule!, type.TemplateHandle, GenericContext.Empty);
            }
            catch (NotSupportedException exception) when (!IsMustEscape(exception))
            {
                throw new NotSupportedException(_strippingLevel + " stripping while retaining "
                    + (type.Class is { } owner ? MediumRetentionChain(owner)
                        : MethodCompiler.OpenDefBacktickName(type.TemplateModule!, type.TemplateHandle))
                    + ": " + exception.Message, exception);
            }
            finally
            {
                _mediumOwner = previousOwner;
                _currentScan = previousScan;
            }
        }
        return true;
    }

    private string MediumRetentionChain(ClassInfo cls)
    {
        var chain = new List<string>();
        var seen = new HashSet<ClassInfo>();
        for (ClassInfo? current = cls; current is not null && seen.Add(current);)
        {
            chain.Add(current.FullName);
            if (_mediumSources.TryGetValue(current, out var source) && source is not null)
            {
                chain.Add(source.DeclaringClass.FullName + "." + source.Name);
                break;
            }
            _mediumPredecessors.TryGetValue(current, out current);
        }
        return string.Join(" <- ", chain);
    }

    private void RetainMediumClass(ClassInfo cls)
    {
        EnsureCompleted(cls);
        NoteForceEmit(cls);
        _explicitReflectionKeep.Add(cls);
        TrimNoteNamedClass(cls);
        RetainMediumDefinition(cls.Module, cls.Handle, cls.Context);
        bool constructs = false;
        foreach (var method in cls.Methods.ToList())
        {
            NoteMediumMethod(method);
            if (CoreIntrinsics.IsRuneNonInvariantCasingBody(method)
                || IsUnsupportedEncodingRangeGetString(method)
                || IsUnsupportedFixedCStrConversion(method)
                || IsLegacyAsAnyMarshalAccessor(method)
                || IsCoreLibMarshalIsPinnable(method)
                || IsCoreLibMarshalHResultQCall(method)
                || IsUnsupportedMarshalTypeIdentifier(method)
                || CoreLibBinderTrace.IsTelemetryWrapper(method))
                continue;
            // Retention needs a callable symbol, but cannot revive IL replaced by a cut:
            // it binds the body an address-taken call gets. An intrinsic-mapped type keeps
            // its surface inline, bounded and imported members keep their own bodies.
            bool bindsBody = cls.IntrinsicCppName is null && !CoreIntrinsics.IsIntrinsicType(cls.FullName)
                && cls.PlatformIsa is null && !IsBoundedMethod(cls.FullName, method.Name)
                && !LowersToPInvoke(method)
                && (method.PInvoke is not { } import || NativeImplFor(import) is null);
            // A sweep is not a call to an internal diagnostic or an unsupported provider member.
            if (bindsBody && CoreIntrinsics.TryFindCutRow(method, out var row)
                && row.EmitArm == InterceptEmitArm.EventSourceNoOp
                && (IsInternalCoreLibEventSourceProvider(cls)
                    || !CoreIntrinsics.CanReplayFrameworkEventSourceNoOp(method)))
                continue;
            if (!bindsBody || !NoteCallableBody(method, address: false))
                Reach(method);
            ReachRootInitializer(method);
            NoteReflectionInvokeBoxes(method);
            constructs |= method.Name == ".ctor" && method.Rva != 0;
        }
        foreach (var field in cls.Fields)
            NoteReflectionBoxed(field.Type);
        if (constructs && !cls.IsValueType && !cls.IsAbstract && !cls.IsInterface && !cls.IsDelegate)
            ReachAllocatedType(cls);
    }

    private bool IsInternalCoreLibEventSourceProvider(ClassInfo cls)
    {
        var module = cls.Module;
        if (module.Index == 0 || module.AssemblyName != "System.Private.CoreLib" || cls.Handle.IsNil
            || cls.BaseClass is not { FullName: "System.Diagnostics.Tracing.EventSource", Handle.IsNil: false } baseType
            || baseType.Module != module
            || FindClassByFullName("System.Object") is not { Handle.IsNil: false } objectType || objectType.Module != module)
            return false;
        var type = module.Reader.GetTypeDefinition(cls.Handle);
        const TypeAttributes shape = TypeAttributes.VisibilityMask | TypeAttributes.Sealed;
        if ((type.Attributes & shape) != (TypeAttributes.NotPublic | TypeAttributes.Sealed)
            || !type.GetDeclaringType().IsNil || type.BaseType != (EntityHandle)baseType.Handle)
            return false;
        var eventSource = module.Reader.GetTypeDefinition(baseType.Handle);
        var root = module.Reader.GetTypeDefinition(objectType.Handle);
        return eventSource.GetDeclaringType().IsNil && eventSource.GetGenericParameters().Count == 0
            && eventSource.BaseType == (EntityHandle)objectType.Handle
            && root.GetDeclaringType().IsNil && root.BaseType.IsNil;
    }

    // The concrete UTF-7 and UTF-32 range overrides have no lowering for their
    // receiver state. A type sweep keeps their signatures, not executable bodies.
    private static bool IsUnsupportedEncodingRangeGetString(MethodInfo method)
    {
        const MethodAttributes expected = MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig;
        var owner = method.DeclaringClass;
        if (method.Name != "GetString"
            || owner.FullName is not ("System.Text.UTF7Encoding" or "System.Text.UTF32Encoding")
            || method.Module != owner.Module || method.Module.AssemblyName != "System.Private.CoreLib"
            || owner.Handle.IsNil || owner.IsValueType || owner.IsInterface || owner.GenericArity != 0
            || owner.BaseClass is not { FullName: "System.Text.Encoding" } encoding || encoding.Module != owner.Module
            || method.Handle.IsNil || method.IsSynthetic || method.Rva == 0
            || method.Attributes != expected || method.ImplAttributes != MethodImplAttributes.IL || method.PInvoke is not null)
            return false;

        var reader = method.Module.Reader;
        var type = reader.GetTypeDefinition(owner.Handle);
        var definition = reader.GetMethodDefinition(method.Handle);
        if (!type.GetDeclaringType().IsNil || type.GetGenericParameters().Count != 0
            || !reader.StringComparer.Equals(type.Namespace, "System.Text")
            || !reader.StringComparer.Equals(type.Name,
                owner.FullName == "System.Text.UTF7Encoding" ? "UTF7Encoding" : "UTF32Encoding")
            || definition.GetDeclaringType() != owner.Handle || !reader.StringComparer.Equals(definition.Name, "GetString")
            || definition.Attributes != expected || definition.ImplAttributes != MethodImplAttributes.IL
            || definition.RelativeVirtualAddress != method.Rva || definition.GetGenericParameters().Count != 0)
            return false;

        var raw = reader.GetBlobReader(definition.Signature);
        if (raw.RemainingBytes != 7 || raw.ReadByte() != 0x20 || raw.ReadByte() != 3
            || raw.ReadByte() != (byte)SignatureTypeCode.String || raw.ReadByte() != (byte)SignatureTypeCode.SZArray
            || raw.ReadByte() != (byte)SignatureTypeCode.Byte || raw.ReadByte() != (byte)SignatureTypeCode.Int32
            || raw.ReadByte() != (byte)SignatureTypeCode.Int32)
            return false;

        var signature = method.Signature;
        return signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
            && signature.RequiredParameterCount == 3 && signature.ReturnType.IsString
            && signature.ParameterTypes is
                [{ Kind: TypeKind.SZArray, Element: { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Byte } },
                 { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 },
                 { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 }];
    }

    // The CoreCLR stub is not needed by dn2cpp's layout-only ByValTStr model.
    // A type sweep keeps its signature without demanding the conversion body.
    private static bool IsUnsupportedFixedCStrConversion(MethodInfo method)
    {
        const MethodAttributes expected = MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig;
        const TypeAttributes staticClass = TypeAttributes.Abstract | TypeAttributes.Sealed;
        var owner = method.DeclaringClass;
        if (method.Name != "ConvertFixedToManaged" || owner.FullName != "System.StubHelpers.CSTRMarshaler"
            || method.Module != owner.Module || method.Module.AssemblyName != "System.Private.CoreLib"
            || owner.Handle.IsNil || owner.IsValueType || owner.IsInterface || owner.GenericArity != 0
            || method.Handle.IsNil || method.IsSynthetic || method.Rva == 0
            || method.Attributes != expected || method.ImplAttributes != MethodImplAttributes.IL || method.PInvoke is not null)
            return false;

        var reader = method.Module.Reader;
        var type = reader.GetTypeDefinition(owner.Handle);
        var definition = reader.GetMethodDefinition(method.Handle);
        if (!type.GetDeclaringType().IsNil || type.GetGenericParameters().Count != 0
            || (type.Attributes & (TypeAttributes.VisibilityMask | staticClass)) != (TypeAttributes.NotPublic | staticClass)
            || !reader.StringComparer.Equals(type.Namespace, "System.StubHelpers")
            || !reader.StringComparer.Equals(type.Name, "CSTRMarshaler")
            || definition.GetDeclaringType() != owner.Handle
            || !reader.StringComparer.Equals(definition.Name, "ConvertFixedToManaged")
            || definition.Attributes != expected || definition.ImplAttributes != MethodImplAttributes.IL
            || definition.RelativeVirtualAddress != method.Rva || definition.GetGenericParameters().Count != 0)
            return false;

        var raw = reader.GetBlobReader(definition.Signature);
        if (raw.RemainingBytes != 5 || raw.ReadByte() != 0 || raw.ReadByte() != 2
            || raw.ReadByte() != (byte)SignatureTypeCode.String || raw.ReadByte() != (byte)SignatureTypeCode.IntPtr
            || raw.ReadByte() != (byte)SignatureTypeCode.Int32)
            return false;

        var signature = method.Signature;
        return signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
            && signature.RequiredParameterCount == 2 && signature.ReturnType.IsString
            && signature.ParameterTypes is
                [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.IntPtr },
                 { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 }];
    }

    private static bool IsCoreLibMarshalDefinition(Module module, TypeDefinitionHandle handle)
    {
        if (module.AssemblyName != "System.Private.CoreLib" || handle.IsNil)
            return false;
        const TypeAttributes staticClass = TypeAttributes.Abstract | TypeAttributes.Sealed;
        var reader = module.Reader;
        var owner = reader.GetTypeDefinition(handle);
        return owner.GetDeclaringType().IsNil && owner.GetGenericParameters().Count == 0
            && (owner.Attributes & (TypeAttributes.VisibilityMask | TypeAttributes.Interface | staticClass))
                == (TypeAttributes.Public | staticClass)
            && reader.StringComparer.Equals(owner.Namespace, "System.Runtime.InteropServices")
            && reader.StringComparer.Equals(owner.Name, "Marshal");
    }

    // These methods need Type.GUID and Type.IsImport respectively. Keeping their
    // declarations during the sweep does not make those bodies callable.
    private static bool IsUnsupportedMarshalTypeIdentifier(MethodInfo method)
    {
        const MethodAttributes expected = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig;
        bool guid = method.Name == "GenerateGuidForType";
        if (!guid && method.Name != "GenerateProgIdForType")
            return false;
        var owner = method.DeclaringClass;
        if (owner.FullName != "System.Runtime.InteropServices.Marshal" || method.Module != owner.Module
            || method.Handle.IsNil || method.IsSynthetic || method.Attributes != expected
            || method.ImplAttributes != MethodImplAttributes.IL || method.Rva == 0 || method.PInvoke is not null
            || method.Context.TypeArgs.Length != 0 || method.Context.MethodArgs.Length != 0
            || !IsCoreLibMarshalDefinition(method.Module, owner.Handle))
            return false;

        var reader = method.Module.Reader;
        var definition = reader.GetMethodDefinition(method.Handle);
        if (definition.GetDeclaringType() != owner.Handle || definition.GetGenericParameters().Count != 0
            || !reader.StringComparer.Equals(definition.Name, method.Name) || definition.Attributes != expected
            || definition.ImplAttributes != MethodImplAttributes.IL || definition.RelativeVirtualAddress != method.Rva)
            return false;

        var raw = reader.GetBlobReader(definition.Signature);
        return raw.RemainingBytes >= 5 && raw.ReadByte() == 0 && raw.ReadByte() == 1
            && (guid ? TakeSystemDefinition(ref raw, reader, 0x11, "Guid")
                     : raw.ReadByte() == (byte)SignatureTypeCode.String)
            && TakeSystemDefinition(ref raw, reader, 0x12, "Type") && raw.RemainingBytes == 0;

        static bool TakeSystemDefinition(ref BlobReader raw, MetadataReader reader, byte kind, string name)
        {
            if (raw.RemainingBytes < 2 || raw.ReadByte() != kind || !raw.TryReadCompressedInteger(out int token)
                || (token & 3) != 0 || (token >> 2) == 0 || (token >> 2) > reader.TypeDefinitions.Count)
                return false;
            var type = reader.GetTypeDefinition(SRME.TypeDefinitionHandle(token >> 2));
            return type.GetDeclaringType().IsNil && type.GetGenericParameters().Count == 0
                && reader.StringComparer.Equals(type.Namespace, "System")
                && reader.StringComparer.Equals(type.Name, name);
        }
    }

    // Only the managed two-argument HRESULT worker has a numeric lowering. Its
    // CoreCLR out-handle import needs no callable body from the Medium sweep.
    private static bool IsCoreLibMarshalHResultQCall(MethodInfo method)
    {
        const MethodAttributes expected = MethodAttributes.Private | MethodAttributes.Static
            | MethodAttributes.HideBySig | MethodAttributes.PinvokeImpl;
        const MethodImportAttributes binding = MethodImportAttributes.ExactSpelling
            | MethodImportAttributes.CallingConventionWinApi;
        var owner = method.DeclaringClass;
        if (method.Name != "GetExceptionForHRInternal" || owner.FullName != "System.Runtime.InteropServices.Marshal"
            || method.Module != owner.Module || method.Handle.IsNil || method.IsSynthetic
            || method.Attributes != expected || method.ImplAttributes != MethodImplAttributes.PreserveSig
            || method.Rva != 0 || method.Context.TypeArgs.Length != 0 || method.Context.MethodArgs.Length != 0
            || method.PInvoke is not { ModuleName: "QCall", RawEntryPoint: "MarshalNative_GetExceptionForHR",
                ImportAttributes: binding }
            || !IsCoreLibMarshalDefinition(method.Module, owner.Handle))
            return false;

        var reader = method.Module.Reader;
        var definition = reader.GetMethodDefinition(method.Handle);
        var import = definition.GetImport();
        if (definition.GetDeclaringType() != owner.Handle || definition.GetGenericParameters().Count != 0
            || !reader.StringComparer.Equals(definition.Name, "GetExceptionForHRInternal")
            || definition.Attributes != expected || definition.ImplAttributes != MethodImplAttributes.PreserveSig
            || definition.RelativeVirtualAddress != 0 || import.Attributes != binding || import.Module.IsNil
            || !reader.StringComparer.Equals(reader.GetModuleReference(import.Module).Name, "QCall")
            || !reader.StringComparer.Equals(import.Name, "MarshalNative_GetExceptionForHR"))
            return false;

        var raw = reader.GetBlobReader(definition.Signature);
        if (raw.RemainingBytes < 7 || raw.ReadByte() != 0 || raw.ReadByte() != 3
            || raw.ReadByte() != (byte)SignatureTypeCode.Void || raw.ReadByte() != (byte)SignatureTypeCode.Int32
            || raw.ReadByte() != (byte)SignatureTypeCode.IntPtr || raw.ReadByte() != 0x11
            || !raw.TryReadCompressedInteger(out int token) || raw.RemainingBytes != 0
            || (token & 3) != 0 || (token >> 2) == 0 || (token >> 2) > reader.TypeDefinitions.Count)
            return false;

        var handleType = reader.GetTypeDefinition(SRME.TypeDefinitionHandle(token >> 2));
        return handleType.GetDeclaringType().IsNil && handleType.GetGenericParameters().Count == 0
            && reader.StringComparer.Equals(handleType.Namespace, "System.Runtime.CompilerServices")
            && reader.StringComparer.Equals(handleType.Name, "ObjectHandleOnStack")
            && IsByRefLikeType(reader, handleType);
    }

    // GCHandle's native pinning does not call the CoreCLR object-layout predicate.
    // Only the Medium sweep keeps it as metadata; real execution edges are unchanged.
    private static bool IsCoreLibMarshalIsPinnable(MethodInfo method)
    {
        const MethodAttributes expected = MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig;
        var owner = method.DeclaringClass;
        if (method.Name != "IsPinnable" || owner.FullName != "System.Runtime.InteropServices.Marshal"
            || method.Module != owner.Module || method.Handle.IsNil || method.IsSynthetic
            || method.Attributes != expected || method.ImplAttributes != MethodImplAttributes.IL
            || method.Rva == 0 || method.PInvoke is not null
            || method.Context.TypeArgs.Length != 0 || method.Context.MethodArgs.Length != 0
            || !IsCoreLibMarshalDefinition(method.Module, owner.Handle))
            return false;

        var reader = method.Module.Reader;
        var definition = reader.GetMethodDefinition(method.Handle);
        if (definition.GetDeclaringType() != owner.Handle || definition.GetGenericParameters().Count != 0
            || !reader.StringComparer.Equals(definition.Name, "IsPinnable") || definition.Attributes != expected
            || definition.ImplAttributes != MethodImplAttributes.IL || definition.RelativeVirtualAddress != method.Rva)
            return false;
        var raw = reader.GetBlobReader(definition.Signature);
        return raw.RemainingBytes == 4 && raw.ReadByte() == 0 && raw.ReadByte() == 1
            && raw.ReadByte() == (byte)SignatureTypeCode.Boolean && raw.ReadByte() == (byte)SignatureTypeCode.Object;
    }

    // The obsolete object overloads use CoreCLR's AsAny marshaller. Retaining Marshal
    // does not make that boundary executable, and must not affect its IntPtr overloads.
    internal static bool IsLegacyAsAnyMarshalAccessor(MethodInfo method)
    {
        var owner = method.DeclaringClass;
        const MethodAttributes accessor = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig;
        if (owner.FullName != "System.Runtime.InteropServices.Marshal" || method.Module != owner.Module
            || method.IsSynthetic || method.Handle.IsNil || method.Attributes != accessor
            || method.ImplAttributes != MethodImplAttributes.IL || method.Rva == 0 || method.PInvoke is not null
            || !IsCoreLibMarshalDefinition(method.Module, owner.Handle))
            return false;
        var (value, write) = method.Name switch
        {
            "ReadByte" => (SignatureTypeCode.Byte, false),
            "ReadInt16" => (SignatureTypeCode.Int16, false),
            "ReadInt32" => (SignatureTypeCode.Int32, false),
            "ReadInt64" => (SignatureTypeCode.Int64, false),
            "ReadIntPtr" => (SignatureTypeCode.IntPtr, false),
            "WriteByte" => (SignatureTypeCode.Byte, true),
            "WriteInt16" => (SignatureTypeCode.Int16, true),
            "WriteInt32" => (SignatureTypeCode.Int32, true),
            "WriteInt64" => (SignatureTypeCode.Int64, true),
            "WriteIntPtr" => (SignatureTypeCode.IntPtr, true),
            _ => (SignatureTypeCode.Invalid, false),
        };
        if (value == SignatureTypeCode.Invalid)
            return false;
        var reader = method.Module.Reader;
        var definition = reader.GetMethodDefinition(method.Handle);
        if (definition.GetDeclaringType() != owner.Handle || definition.GetGenericParameters().Count != 0)
            return false;
        var raw = reader.GetBlobReader(definition.Signature);
        if (raw.RemainingBytes != (write ? 6 : 5) || raw.ReadByte() != 0 || raw.ReadByte() != (write ? 3 : 2)
            || raw.ReadByte() != (byte)(write ? SignatureTypeCode.Void : value)
            || raw.ReadByte() != (byte)SignatureTypeCode.Object || raw.ReadByte() != (byte)SignatureTypeCode.Int32)
            return false;
        if (!write)
            return true;
        var parameter = (SignatureTypeCode)raw.ReadByte();
        return parameter == value || value == SignatureTypeCode.Int16 && parameter == SignatureTypeCode.Char;
    }

    // Even without an instantiated accessor, an open helper's locals and operands
    // would independently give AsAny type-wide authority through the Marshal sweep.
    private static bool IsLegacyAsAnyMarshalOpenHelper(MetadataReader reader, MethodDefinition method)
    {
        const MethodAttributes helper = MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig;
        if (method.Attributes != helper || method.ImplAttributes != MethodImplAttributes.IL
            || method.RelativeVirtualAddress == 0 || method.GetGenericParameters().Count != 1)
            return false;
        bool write = reader.StringComparer.Equals(method.Name, "WriteValueSlow");
        if (!write && !reader.StringComparer.Equals(method.Name, "ReadValueSlow"))
            return false;
        var raw = reader.GetBlobReader(method.Signature);
        if (!Take(ref raw, 0x10) || !Take(ref raw, 1) || !Take(ref raw, write ? 4 : 3)
            || !(write ? Take(ref raw, (byte)SignatureTypeCode.Void) : MethodParameter(ref raw))
            || !Take(ref raw, (byte)SignatureTypeCode.Object) || !Take(ref raw, (byte)SignatureTypeCode.Int32)
            || write && !MethodParameter(ref raw)
            || !Take(ref raw, (byte)SignatureTypeCode.GenericTypeInstance) || !Take(ref raw, 0x12)
            || !raw.TryReadCompressedInteger(out int token) || (token & 3) != 0
            || (token >> 2) == 0 || (token >> 2) > reader.TypeDefinitions.Count
            || !Take(ref raw, 3) || !Take(ref raw, (byte)SignatureTypeCode.IntPtr)
            || !Take(ref raw, (byte)SignatureTypeCode.Int32) || !MethodParameter(ref raw) || raw.RemainingBytes != 0)
            return false;
        var callback = reader.GetTypeDefinition(SRME.TypeDefinitionHandle(token >> 2));
        return callback.GetDeclaringType().IsNil && callback.GetGenericParameters().Count == 3
            && reader.StringComparer.Equals(callback.Namespace, "System")
            && reader.StringComparer.Equals(callback.Name, write ? "Action`3" : "Func`3");

        static bool Take(ref BlobReader raw, int value) => raw.RemainingBytes > 0 && raw.ReadByte() == value;
        static bool MethodParameter(ref BlobReader raw) =>
            Take(ref raw, (byte)SignatureTypeCode.GenericMethodParameter) && Take(ref raw, 0);
    }

    private void RetainMediumDefinition(Module module, TypeDefinitionHandle handle, GenericContext context)
    {
        if (handle.IsNil)
            return;
        var reader = module.Reader;
        var definition = reader.GetTypeDefinition(handle);
        if (!definition.BaseType.IsNil)
            NoteMediumType(ResolveTypeTokenForScan(module, definition.BaseType, context));
        foreach (var implemented in definition.GetInterfaceImplementations())
        {
            var implementation = reader.GetInterfaceImplementation(implemented);
            NoteMediumType(ResolveTypeTokenForScan(module, implementation.Interface, context));
            NoteMediumAttributes(module, implementation.GetCustomAttributes());
        }
        NoteMediumConstraints(module, definition.GetGenericParameters(), context);
        NoteMediumAttributes(module, definition.GetCustomAttributes());
        string storageOwner = RawSignatureProvider.TypeDefinitionName(reader, handle);
        bool nativeThreadPool = module.AssemblyName == "System.Private.CoreLib"
            && definition.GetDeclaringType().IsNil
            && reader.StringComparer.Equals(definition.Namespace, "System.Threading")
            && reader.StringComparer.Equals(definition.Name, "ThreadPool");
        foreach (var fieldHandle in definition.GetFields())
        {
            var field = reader.GetFieldDefinition(fieldHandle);
            if (!CoreIntrinsicTypeMaps.ReplacesManagedStorage(module.AssemblyName, storageOwner,
                (field.Attributes & System.Reflection.FieldAttributes.Static) != 0))
            {
                var fieldType = field.DecodeSignature(SigProvider, context);
                // Native enqueue owns both the work queue and worker wakeup. This
                // replaced singleton is metadata, not a managed scheduling edge.
                bool nativeWorkQueue = nativeThreadPool
                    && (field.Attributes & (System.Reflection.FieldAttributes.Static | System.Reflection.FieldAttributes.InitOnly))
                        == (System.Reflection.FieldAttributes.Static | System.Reflection.FieldAttributes.InitOnly)
                    && reader.StringComparer.Equals(field.Name, "s_workQueue")
                    && fieldType is { Kind: TypeKind.Class, Class: { FullName: "System.Threading.ThreadPoolWorkQueue" } queue }
                    && queue.Module == module;
                if (!nativeWorkQueue)
                    NoteMediumType(fieldType);
            }
            NoteMediumAttributes(module, field.GetCustomAttributes());
        }
        // Replaced calls do not consume their signature types as managed runtime
        // state. Keep metadata without promoting discarded payloads or return types.
        bool nativeSignatures = MediumNativeSignatureOwner(GetTypeDescForDefinition(module, handle));
        bool marshal = storageOwner == "System.Runtime.InteropServices.Marshal" && IsCoreLibMarshalDefinition(module, handle);
        foreach (var methodHandle in definition.GetMethods())
        {
            var method = reader.GetMethodDefinition(methodHandle);
            NoteMediumSignature(method.DecodeSignature(SigProvider, context), nativeSignatures);
            NoteMediumConstraints(module, method.GetGenericParameters(), context);
            NoteMediumAttributes(module, method.GetCustomAttributes(), signatureOnly: nativeThreadPool);
            foreach (var parameter in method.GetParameters())
                NoteMediumAttributes(module, reader.GetParameter(parameter).GetCustomAttributes());
            if ((context.TypeArgs.Length == 0 && definition.GetGenericParameters().Count > 0
                    || method.GetGenericParameters().Count > 0)
                && !(marshal && IsLegacyAsAnyMarshalOpenHelper(reader, method))
                && MediumTraversesOpenBody(module, handle, method))
            {
                var body = module.PE.GetMethodBody(method.RelativeVirtualAddress);
                NoteMediumBodyTypes(module, body, context);
                foreach (var instruction in ILDecoder.Decode(body.GetILBytes()!.ToImmutableArrayCompat()))
                    if (instruction.Token != 0 && (uint)instruction.Token >> 24 != 0x70)
                        NoteMediumOperand(module, SRME.EntityHandle(instruction.Token), context);
            }
        }
        foreach (var propertyHandle in definition.GetProperties())
        {
            var property = reader.GetPropertyDefinition(propertyHandle);
            NoteMediumSignature(property.DecodeSignature(SigProvider, context));
            NoteMediumAttributes(module, property.GetCustomAttributes());
        }
        foreach (var eventHandle in definition.GetEvents())
        {
            var @event = reader.GetEventDefinition(eventHandle);
            NoteMediumType(ResolveTypeTokenForScan(module, @event.Type, context));
            NoteMediumAttributes(module, @event.GetCustomAttributes());
        }
    }

    // An open body contributes concrete references without becoming an executable
    // instantiation. Runtime replacements keep the same managed-body boundary.
    private bool MediumTraversesOpenBody(Module module, TypeDefinitionHandle owner, MethodDefinition method)
    {
        if (method.RelativeVirtualAddress == 0
            || MediumNativeSignatureOwner(GetTypeDescForDefinition(module, owner)))
            return false;
        var reader = module.Reader;
        string name = reader.GetString(method.Name);
        var definition = reader.GetTypeDefinition(owner);
        string fullName = string.Join("+", RawSignatureProvider.TypeDefinitionName(reader, owner)
            .Split('+').Select(StripArity));
        if (IsBoundedMethod(fullName, name)
            || AdoptedAsyncCpp(module, owner) is not null
            || definition.GetDeclaringType() is { IsNil: false } parent
                && CoreIntrinsicTypeMaps.IsIntrinsicNested(RawSignatureProvider.TypeDefinitionName(reader, parent),
                    reader.GetString(definition.Name))
            || PlatformIsaQualifiedName(reader, definition) is { } isa
                && CoreIntrinsics.PlatformIsaFamily(isa) is not null)
            return false;
        foreach (var intercept in CoreIntrinsics.BoundedIntercepts)
            if (intercept.Matches(fullName, name))
                return false;
        if (fullName == "System.Text.StringBuilder")
            return module.AssemblyName == "System.Private.CoreLib" && (method.Attributes & MethodAttributes.Static) == 0
                && CoreIntrinsicTypeMaps.IsStringBuilderManagedName(name)
                && CoreIntrinsicTypeMaps.IsStringBuilderManagedDefinition(name, method.GetGenericParameters().Count,
                    method.DecodeSignature(RawSignatureProvider.Instance, null).ParameterTypes.ToArray());
        if (CoreIntrinsics.IsIntrinsicType(fullName)
            || CoreIntrinsicTypeMaps.IntrinsicGenericCppType(fullName, primitiveElement: false) is not null)
            return CoreIntrinsicTypeMaps.IsRealBodyGeneric(fullName, name)
                || CoreIntrinsicTypeMaps.IsStringSequenceJoin(fullName, name) && method.GetGenericParameters().Count == 1;
        return true;
    }

    private void NoteMediumConstraints(Module module, GenericParameterHandleCollection parameters,
        GenericContext context)
    {
        foreach (var handle in parameters)
        {
            var parameter = module.Reader.GetGenericParameter(handle);
            NoteMediumAttributes(module, parameter.GetCustomAttributes());
            foreach (var constraintHandle in parameter.GetConstraints())
            {
                var constraint = module.Reader.GetGenericParameterConstraint(constraintHandle);
                NoteMediumType(ResolveTypeTokenForScan(module, constraint.Type, context));
                NoteMediumAttributes(module, constraint.GetCustomAttributes());
            }
        }
    }

    internal bool IsMediumProxyConstructor(MethodInfo? ctor) => _strippingLevel.UsesTypeWideRetention()
        && ctor is { Name: ".ctor", IsStatic: false }
        && ctor.DeclaringClass.FullName == DebuggerProxyRetention.AttributeName
        && ctor.Signature.ParameterTypes.Length == 1
        && DebuggerProxyRetention.IsProxyTypeConstructor(ctor.DeclaringClass.FullName,
            ctor.DeclaringClass.Module.AssemblyName == "System.Private.CoreLib",
            MetadataTypeName(ctor.Signature.ParameterTypes[0]));

    private void NoteDebuggerProxyIdentity(TypeDesc view)
    {
        // An unresolved assembly-qualified name must not claim a loaded homonym.
        if (TemplateOrClassDef(view) is ({ } module, var handle) && OpenGenericDefinitionKey(view) is { } key)
            NoteTypeofOpenGenericDef(key, ResolveOpenGenericDefKind(module, handle), GenericParamNames(module, handle));
        NoteTypeIdentityClosure(view, keepSeed: false);
    }

    private void NoteMediumAttributes(Module module, CustomAttributeHandleCollection handles, bool signatureOnly = false)
    {
        foreach (var handle in handles)
        {
            var attribute = module.Reader.GetCustomAttribute(handle);
            string? name = AttributeTypeName(module.Reader, attribute);
            if (name is not null)
                NoteUserTypeofFrameworkType(name);
            // A native ThreadPool method has no managed body to supply this
            // state machine. Keep its attribute value as an identity, not code.
            bool stateMachine = signatureOnly && name is
                "System.Runtime.CompilerServices.AsyncStateMachineAttribute"
                or "System.Runtime.CompilerServices.IteratorStateMachineAttribute"
                or "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute";
            NoteMediumOperand(module, attribute.Constructor, GenericContext.Empty);
            CustomAttributeValue<TypeDesc> value;
            try { value = attribute.DecodeValue(AttrProvider); }
            catch (Exception exception) when (exception is BadImageFormatException
                || exception is NotSupportedException && !IsMustEscape(exception))
            {
                throw new NotSupportedException("Cannot decode custom attribute "
                    + AttributeTypeName(module.Reader, attribute) + " in " + module.AssemblyName
                    + " on " + MediumAttributeTarget(module, attribute.Parent)
                    + " (attribute 0x" + SRME.GetToken(handle).ToString("X8")
                    + ", target 0x" + SRME.GetToken(attribute.Parent).ToString("X8") + "): "
                    + exception.Message, exception);
            }
            bool proxy = name == DebuggerProxyRetention.AttributeName
                && IsMediumProxyConstructor(ResolveAttributeConstructor(module, attribute.Constructor));
            foreach (var argument in value.FixedArguments)
                if (proxy && argument.Value is TypeDesc view)
                {
                    NoteMediumType(argument.Type);
                    NoteDebuggerProxyIdentity(view);
                }
                else if (stateMachine && argument.Value is TypeDesc machine)
                {
                    NoteMediumType(argument.Type);
                    NoteTypeIdentityClosure(machine, keepSeed: false);
                }
                else
                    NoteMediumAttributeArgument(argument.Type, argument.Value);
            foreach (var argument in value.NamedArguments)
                NoteMediumAttributeArgument(argument.Type, argument.Value);
        }
        ReachAttributesOf(module, handles, reach: true, identityOnlyStateMachines: signatureOnly);
    }

    private string MediumAttributeTarget(Module module, EntityHandle parent)
    {
        var reader = module.Reader;
        if (parent.Kind == HandleKind.TypeDefinition)
            return RawSignatureProvider.TypeDefinitionName(reader, (TypeDefinitionHandle)parent);
        if (parent.Kind == HandleKind.MethodDefinition)
        {
            var method = reader.GetMethodDefinition((MethodDefinitionHandle)parent);
            return RawSignatureProvider.TypeDefinitionName(reader, method.GetDeclaringType())
                + "." + reader.GetString(method.Name);
        }
        if (parent.Kind == HandleKind.FieldDefinition)
        {
            var field = reader.GetFieldDefinition((FieldDefinitionHandle)parent);
            return RawSignatureProvider.TypeDefinitionName(reader, field.GetDeclaringType())
                + "." + reader.GetString(field.Name);
        }
        return (_mediumOwner?.FullName ?? module.AssemblyName) + "/" + parent.Kind;
    }

    private void NoteMediumAttributeArgument(TypeDesc type, object? value)
    {
        NoteMediumType(type);
        if (value is TypeDesc named)
            NoteMediumType(named);
        if (value is ImmutableArray<CustomAttributeTypedArgument<TypeDesc>> items)
            foreach (var item in items)
                NoteMediumAttributeArgument(item.Type, item.Value);
    }
}
