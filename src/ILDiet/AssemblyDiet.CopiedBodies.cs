using Mono.Cecil;

namespace Dn2Cpp;

internal sealed partial class AssemblyDiet
{
    private readonly Dictionary<TypeDefinition, bool> _copiedIntrinsicTypes = new();
    private readonly Dictionary<MethodDefinition, bool> _copiedBodyTraversal = new();

    private bool UsesReachedCopyTraversal(TypeDefinition type) => _byModule.TryGetValue(type.Module, out var assembly)
        && assembly.Copy && !_traversedCopies.Contains(type.Module);

    private bool TracksMethodBody(MethodDefinition method) => IsStripped(method.DeclaringType)
        || _traversedCopies.Contains(method.Module) || Node(method) is { State: var state } && (state & MethodState.Body) != 0;

    private bool CopiedIntrinsicType(TypeDefinition type)
    {
        if (_copiedIntrinsicTypes.TryGetValue(type, out bool known)) return known;
        Spend();
        string simple = type.Name;
        int tick = simple.IndexOf('`');
        if (tick >= 0) simple = simple[..tick];
        string bare = type.Namespace.Length == 0 ? simple : type.Namespace + "." + simple;
        // A generic vector's non-primitive element keeps real IL. Original-definition
        // analysis must allow that body without splitting closed argument contexts.
        bool intrinsic = CoreIntrinsicTypeMaps.IsIntrinsicType(Name(type))
            || type.DeclaringType is null && type.Module.Assembly.Name.Name is "System.Private.CoreLib" or "mscorlib"
                && CoreIntrinsicTypeMaps.RuntimeImplementationCppType(Name(type)) is not null
            || CoreIntrinsicTypeMaps.IntrinsicGenericCppType(bare, primitiveElement: !type.HasGenericParameters) is not null
            || type.DeclaringType is { } parent && CoreIntrinsicTypeMaps.IsIntrinsicNested(Name(parent), type.Name);
        _copiedIntrinsicTypes.Add(type, intrinsic);
        return intrinsic;
    }

    private bool CopiedRuntimeOwnedType(TypeDefinition type) => CopiedIntrinsicType(type)
        || CoreIntrinsicTypeMaps.RuntimeInterfaceDispatch(type.Module.Assembly.Name.Name, Name(type)) is not null
        || CoreIntrinsicTypeMaps.IsDelegateBaseType(Name(type));

    private static bool IsCopiedPrimitiveBigMul(MethodDefinition method, string owner)
    {
        if (method.Name != "BigMul" || !CoreIntrinsicTypeMaps.IsPrimitiveBigMulOwner(owner)
            || method.Module.Assembly?.Name.Name != "System.Private.CoreLib"
            || method.DeclaringType.DeclaringType is not null || !method.DeclaringType.IsValueType
            || method.DeclaringType.IsEnum || method.DeclaringType.HasGenericParameters
            || method.Attributes != (MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig)
            || method.ImplAttributes != MethodImplAttributes.IL || !method.HasBody
            || method.HasThis || method.ExplicitThis || method.CallingConvention != MethodCallingConvention.Default
            || method.HasGenericParameters || method.HasPInvokeInfo) return false;
        var code = owner switch {
            "System.Int32" => MetadataType.Int32, "System.UInt32" => MetadataType.UInt32,
            "System.Int64" => MetadataType.Int64, "System.UInt64" => MetadataType.UInt64,
            "System.IntPtr" => MetadataType.IntPtr, _ => MetadataType.UIntPtr };
        bool native = owner is "System.IntPtr" or "System.UIntPtr";
        if (method.Parameters.Count != (native ? 3 : 2)
            || method.Parameters[0].ParameterType is TypeSpecification
            || method.Parameters[1].ParameterType is TypeSpecification
            || method.Parameters[0].ParameterType.MetadataType != code
            || method.Parameters[1].ParameterType.MetadataType != code
            || method.Parameters[0].ParameterType.FullName != owner
            || method.Parameters[1].ParameterType.FullName != owner) return false;
        if (native) return method.ReturnType.MetadataType == code && method.ReturnType.FullName == owner
            && method.Parameters[2].Attributes == ParameterAttributes.Out
            && method.Parameters[2].ParameterType is ByReferenceType byref
            && byref.ElementType.MetadataType == code && byref.ElementType.FullName == owner;
        string result = owner switch {
            "System.Int32" => "System.Int64", "System.UInt32" => "System.UInt64",
            "System.Int64" => "System.Int128", _ => "System.UInt128" };
        if (method.ReturnType is TypeSpecification || method.ReturnType.FullName != result) return false;
        if (owner is "System.Int32" or "System.UInt32") return method.ReturnType.MetadataType ==
            (owner == "System.Int32" ? MetadataType.Int64 : MetadataType.UInt64);
        if (method.ReturnType.MetadataType != MetadataType.ValueType) return false;
        var definition = method.ReturnType.Resolve();
        if (definition is null || definition.Module != method.Module || !definition.IsValueType
            || definition.IsInterface || definition.IsEnum || definition.BaseType is not TypeDefinition baseType
            || baseType.Module != method.Module || baseType.FullName != "System.ValueType"
            || !definition.IsSequentialLayout || definition.DeclaringType is not null || definition.HasGenericParameters) return false;
        int lower = 0, upper = 0;
        foreach (var field in definition.Fields)
        {
            if (field.IsStatic) continue;
            if (field.Attributes != (FieldAttributes.Private | FieldAttributes.InitOnly)
                || field.FieldType.MetadataType != MetadataType.UInt64) return false;
            if (field.Name == "_lower") lower++;
            else if (field.Name == "_upper") upper++;
            else return false;
        }
        return lower == 1 && upper == 1;
    }

    private static bool IsCopiedResourceManagerDefaultType(MethodDefinition method, string owner) =>
        owner == "System.Resources.ResourceManager" && method.Name == "IsDefaultType"
        && method.Module.Assembly?.Name.Name == "System.Private.CoreLib"
        && method.DeclaringType.FullName == owner && method.DeclaringType.DeclaringType is null
        && !method.DeclaringType.IsValueType && !method.DeclaringType.IsEnum && !method.DeclaringType.IsInterface
        && !method.DeclaringType.HasGenericParameters
        && method.Attributes == (MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig)
        && method.ImplAttributes == MethodImplAttributes.IL
        && method.HasBody && method.Body.Instructions.Count != 0 && method.RVA != 0
        && !method.HasThis && !method.ExplicitThis && method.CallingConvention == MethodCallingConvention.Default
        && !method.HasGenericParameters && !method.IsPInvokeImpl && !method.HasPInvokeInfo
        && method.ReturnType is not TypeSpecification && method.ReturnType.MetadataType == MetadataType.Boolean
        && method.Parameters.Count == 2
        && method.Parameters.All(p => p.ParameterType is not TypeSpecification && p.ParameterType.MetadataType == MetadataType.String);

    private static bool IsCopiedInterpolationStaticHelper(MethodDefinition method, string owner)
    {
        if (owner != "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler"
            || method.Module.Assembly?.Name.Name != "System.Private.CoreLib"
            || method.DeclaringType.DeclaringType is not null || !method.DeclaringType.IsValueType
            || method.DeclaringType.IsEnum || method.DeclaringType.IsInterface || method.DeclaringType.HasGenericParameters
            || method.Attributes != (MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig)
            || method.ImplAttributes != MethodImplAttributes.AggressiveInlining
            || !method.HasBody || method.Body.Instructions.Count == 0 || method.RVA == 0
            || method.HasThis || method.ExplicitThis || method.CallingConvention != MethodCallingConvention.Default
            || method.HasGenericParameters || method.IsPInvokeImpl || method.HasPInvokeInfo) return false;
        if (method.Name == "GetDefaultLength")
            return method.ReturnType is not TypeSpecification && method.ReturnType.MetadataType == MetadataType.Int32
                && method.Parameters.Count == 2
                && method.Parameters.All(p => p.ParameterType is not TypeSpecification && p.ParameterType.MetadataType == MetadataType.Int32);
        if (method.Name != "HasCustomFormatter" || method.ReturnType is TypeSpecification
            || method.ReturnType.MetadataType != MetadataType.Boolean || method.Parameters.Count != 1
            || method.Parameters[0].ParameterType is TypeSpecification
            || method.Parameters[0].ParameterType.MetadataType != MetadataType.Class) return false;
        var provider = method.Parameters[0].ParameterType.Resolve();
        return provider is not null && provider.Module == method.Module && provider.FullName == "System.IFormatProvider"
            && provider.IsInterface && !provider.IsValueType && provider.DeclaringType is null && !provider.HasGenericParameters;
    }

    private static bool IsCopiedNullableReboxing(MethodDefinition method, string owner)
    {
        if (owner != "System.RuntimeMethodHandle"
            || method.Name is not ("ReboxFromNullable" or "ReboxToNullable"))
            return false;
        bool runtimeType = false;
        if (method.Parameters.Count > 1)
        {
            var type = method.Parameters[1].ParameterType;
            bool core = type.Scope is AssemblyNameReference reference
                ? reference.Name == "System.Private.CoreLib"
                : type.Scope is ModuleDefinition module && module.Assembly?.Name.Name == "System.Private.CoreLib";
            runtimeType = core && type.FullName == "System.RuntimeType";
        }
        return CoreIntrinsicTypeMaps.IsNullableReboxingMethod(
            method.Module.Assembly?.Name.Name, owner, method.Name, method.IsAssembly,
            method.IsStatic && !method.HasThis && !method.ExplicitThis
                && method.CallingConvention == MethodCallingConvention.Default, method.GenericParameters.Count,
            method.HasBody && method.IsIL && method.IsManaged && !method.IsInternalCall,
            method.IsPInvokeImpl, method.Parameters.Count, method.ReturnType.MetadataType == MetadataType.Object,
            method.Parameters.Count > 0 && method.Parameters[0].ParameterType.MetadataType == MetadataType.Object,
            runtimeType);
    }

    private static bool IsCopiedCoreClrTypeMaterialization(MethodDefinition method, string owner)
    {
        if (method.Module.Assembly?.Name.Name != "System.Private.CoreLib"
            || owner != "System.RuntimeTypeHandle"
            || method.Name is not ("GetRuntimeType" or "GetRuntimeTypeFromHandle"
                or "GetRuntimeTypeFromHandleMaybeNull" or "GetRuntimeTypeFromHandleSlow")
            || !method.IsStatic || method.HasThis || method.HasGenericParameters
            || !method.IsIL || !method.IsManaged || method.IsInternalCall)
            return false;
        static string? CoreType(TypeReference type)
        {
            if (type.MetadataType == MetadataType.Void) return "System.Void";
            if (type.MetadataType == MetadataType.IntPtr) return "System.IntPtr";
            var element = type is PointerType pointer ? pointer.ElementType : type;
            bool core = element.Scope is AssemblyNameReference reference
                ? reference.Name == "System.Private.CoreLib"
                : element.Scope is ModuleDefinition module && module.Assembly?.Name.Name == "System.Private.CoreLib";
            return core ? type.FullName : null;
        }
        if (method.IsPInvokeImpl && method.PInvokeInfo is not { Module.Name: "QCall",
            EntryPoint: "RuntimeTypeHandle_GetRuntimeTypeFromHandleSlow" })
            return false;
        return CoreIntrinsicTypeMaps.IsCoreClrTypeMaterializationMethod(
            method.Module.Assembly?.Name.Name, owner, method.Name, method.IsAssembly, method.IsPrivate,
            method.IsStatic && !method.HasThis, method.GenericParameters.Count,
            method.HasBody && !method.IsInternalCall, method.IsPInvokeImpl, method.Parameters.Count,
            CoreType(method.ReturnType), method.Parameters.Count > 0 ? CoreType(method.Parameters[0].ParameterType) : null,
            method.Parameters.Count > 1 ? CoreType(method.Parameters[1].ParameterType) : null);
    }

    private static bool IsCopiedNullableTypeQuery(MethodDefinition method, string owner)
    {
        if (owner is not ("System.Type" or "System.RuntimeType")
            || method.Name is not ("GetNullableUnderlyingType" or "get_IsGenericTypeDefinition")
            || method.Module.Assembly?.Name.Name != "System.Private.CoreLib" || !method.HasBody
            || !method.IsIL || !method.IsManaged || method.IsInternalCall || method.IsPInvokeImpl
            || !method.HasThis || method.ExplicitThis || method.HasGenericParameters || method.HasParameters
            || method.CallingConvention != MethodCallingConvention.Default)
            return false;
        var attributes = MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig;
        if (owner == "System.Type") attributes |= MethodAttributes.NewSlot;
        if (method.Name == "get_IsGenericTypeDefinition") attributes |= MethodAttributes.SpecialName;
        return method.Attributes == attributes && (method.Name == "get_IsGenericTypeDefinition"
            ? method.ReturnType.MetadataType == MetadataType.Boolean
            : method.ReturnType is TypeDefinition { FullName: "System.Type" } type && type.Module == method.Module);
    }

    private static bool IsCopiedMemberMetadataDefinition(MethodDefinition method, string owner)
    {
        if (!CoreIntrinsicTypeMaps.IsMemberMetadataDefinitionOwner(owner)
            || method.Name != "HasSameMetadataDefinitionAs")
            return false;
        bool memberParameter = method.Parameters.Count == 1
            && method.Parameters[0].ParameterType is { FullName: "System.Reflection.MemberInfo" } parameter
            && parameter is not TypeSpecification
            && (parameter.Scope is AssemblyNameReference reference ? reference.Name == "System.Private.CoreLib"
                : parameter.Scope is ModuleDefinition module && module.Assembly?.Name.Name == "System.Private.CoreLib");
        return CoreIntrinsicTypeMaps.IsMemberMetadataDefinitionMethod(method.Module.Assembly?.Name.Name,
            owner, method.Name, method.IsPublic && method.IsVirtual && !method.IsAbstract, method.IsFinal,
            !method.IsStatic && method.HasThis && !method.ExplicitThis && method.CallingConvention == MethodCallingConvention.Default,
            method.GenericParameters.Count, method.HasBody && method.IsIL && method.IsManaged && !method.IsInternalCall
                && method.Body.Instructions.Count != 0, method.IsPInvokeImpl || method.HasPInvokeInfo,
            method.Parameters.Count, method.ReturnType.MetadataType == MetadataType.Boolean,
            memberParameter ? "System.Reflection.MemberInfo" : null);
    }

    private static bool IsCopiedMemberNotFoundExceptionFactory(MethodDefinition method, string owner)
    {
        if (method.Module.Assembly?.Name.Name != "System.Private.CoreLib"
            || owner != "System.Type" || method.Name != "CreateGetMemberWithSameMetadataDefinitionAsNotFoundException")
            return false;
        static string? Shape(TypeReference type)
        {
            bool core = type.Scope is AssemblyNameReference reference
                ? reference.Name == "System.Private.CoreLib"
                : type.Scope is ModuleDefinition module && module.Assembly?.Name.Name == "System.Private.CoreLib";
            return core && type is not TypeSpecification ? type.FullName : null;
        }
        return CoreIntrinsicTypeMaps.IsMemberNotFoundExceptionFactoryMethod(
            method.Module.Assembly?.Name.Name, owner, method.Name, method.IsFamilyAndAssembly,
            method.IsStatic && !method.IsVirtual && !method.IsAbstract && !method.HasThis && !method.ExplicitThis
                && method.CallingConvention == MethodCallingConvention.Default,
            method.GenericParameters.Count, method.HasBody && method.IsIL && method.IsManaged && !method.IsInternalCall
                && method.Body.Instructions.Count != 0,
            method.IsPInvokeImpl || method.HasPInvokeInfo, method.Parameters.Count, Shape(method.ReturnType),
            method.Parameters.Count == 1 ? Shape(method.Parameters[0].ParameterType) : null);
    }

    private static bool IsCopiedSearchValuesShuffle(MethodDefinition method, string owner) =>
        CoreIntrinsicTypeMaps.IsSearchValuesShuffleMethod(method.Module.Assembly?.Name.Name, owner, method.Name,
            method.DeclaringType.FullName == owner && method.DeclaringType.DeclaringType is null
                && !method.DeclaringType.IsValueType && !method.DeclaringType.IsInterface
                && method.DeclaringType.IsAbstract && method.DeclaringType.IsSealed && !method.DeclaringType.HasGenericParameters
                && method.Attributes == (MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig)
                && method.ImplAttributes == MethodImplAttributes.AggressiveInlining && method.HasBody && method.RVA != 0
                && method.Body.Instructions.Count != 0 && !method.HasPInvokeInfo && !method.IsPInvokeImpl && !method.HasGenericParameters,
            !method.HasThis && !method.ExplicitThis && method.CallingConvention == MethodCallingConvention.Default
                && method.Parameters.Count == 2 && IsCopiedSearchValuesShuffleVector(method.ReturnType, method.Module)
                && method.Parameters.All(p => IsCopiedSearchValuesShuffleVector(p.ParameterType, method.Module)));

    private static bool IsCopiedSearchValuesShuffleVector(TypeReference type, ModuleDefinition module)
    {
        if (type is not GenericInstanceType { GenericArguments.Count: 1 } vector || !vector.IsValueType
            || vector.ElementType is not TypeDefinition definition || definition.Module != module
            || definition.DeclaringType is not null || definition.Namespace != "System.Runtime.Intrinsics" || definition.Name != "Vector128`1"
            || !definition.IsValueType || definition.IsEnum || definition.IsInterface || definition.GenericParameters.Count != 1
            || definition.GenericParameters[0].Attributes != GenericParameterAttributes.NonVariant
            || definition.GenericParameters[0].Constraints.Count != 0)
            return false;
        return vector.GenericArguments[0] is not TypeSpecification && vector.GenericArguments[0].MetadataType == MetadataType.Byte;
    }

    private static bool IsCopiedVectorManagedThrowHelper(MethodDefinition method, string owner)
    {
        if (owner != "System.ThrowHelper" || method.Name != "ThrowForUnsupportedNumericsVectorBaseType"
            || method.Module.Assembly?.Name.Name != "System.Private.CoreLib"
            || method.DeclaringType.DeclaringType is not null || method.DeclaringType.HasGenericParameters
            || method.Attributes != (MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig)
            || method.ImplAttributes != MethodImplAttributes.AggressiveInlining || !method.HasBody
            || method.Body.Instructions.Count == 0 || method.RVA == 0 || method.HasThis || method.ExplicitThis
            || method.CallingConvention != MethodCallingConvention.Generic || method.IsPInvokeImpl || method.HasPInvokeInfo
            || method.GenericParameters.Count != 1 || method.Parameters.Count != 0
            || method.ReturnType is TypeSpecification || method.ReturnType.MetadataType != MetadataType.Void)
            return false;
        var parameter = method.GenericParameters[0];
        return parameter.Position == 0 && parameter.Owner == method
            && parameter.Attributes == GenericParameterAttributes.NonVariant && parameter.Constraints.Count == 0;
    }

    private static bool IsCopiedStringPrivateEntryPoint(MethodDefinition method, string owner)
    {
        bool length = method.Name == "wcslen";
        var type = method.DeclaringType;
        bool signature = length
            ? !method.HasThis && method.Parameters.Count == 1
                && method.ReturnType is not TypeSpecification && method.ReturnType.MetadataType == MetadataType.Int32
                && method.Parameters[0].ParameterType is PointerType { ElementType: var character }
                && character is not TypeSpecification && character.MetadataType == MetadataType.Char
            : method.HasThis && method.Parameters.Count == 0
                && method.ReturnType is ByReferenceType { ElementType: var element }
                && element is not TypeSpecification && element.MetadataType == MetadataType.Byte;
        return CoreIntrinsicTypeMaps.IsStringPrivateEntryPointMethod(method.Module.Assembly?.Name.Name, owner, method.Name,
            type.Module == method.Module && type.FullName == owner && type.DeclaringType is null
                && type.IsPublic && type.IsSealed && !type.IsAbstract && !type.IsValueType && !type.IsInterface
                && !type.IsEnum && !type.HasGenericParameters
                && method.Attributes == (MethodAttributes.Assembly | MethodAttributes.HideBySig
                    | (length ? MethodAttributes.Static : 0))
                && method.ImplAttributes == MethodImplAttributes.IL && method.HasBody && method.RVA != 0
                && method.Body.Instructions.Count != 0 && !method.HasPInvokeInfo && !method.IsPInvokeImpl
                && !method.HasGenericParameters && !method.ExplicitThis && method.CallingConvention == MethodCallingConvention.Default,
            signature);
    }

    private static bool IsCopiedWaitHandleRawWaitWrapper(MethodDefinition method, string owner)
    {
        int count = method.Parameters.Count;
        bool core = method.Name == "WaitMultipleIgnoringSyncContextCore";
        bool privateMethod = core || count == 4;
        // Core is copied only while it forwards to the import, as the transpiler cuts it otherwise.
        bool forwards = !core;
        if (core)
            foreach (var sibling in method.DeclaringType.Methods)
                if (sibling.Name == "<WaitMultipleIgnoringSyncContext>g____PInvoke|2_0")
                    forwards = true;
        return CoreIntrinsicTypeMaps.IsWaitHandleRawWaitWrapperMethod(method.Module.Assembly?.Name.Name, owner, method.Name,
            forwards && method.DeclaringType.FullName == owner && method.DeclaringType.DeclaringType is null
                && method.DeclaringType.IsAbstract && !method.DeclaringType.IsSealed
                && !method.DeclaringType.IsValueType && !method.DeclaringType.IsInterface && !method.DeclaringType.HasGenericParameters
                && method.Attributes == ((privateMethod ? MethodAttributes.Private : MethodAttributes.Assembly)
                    | MethodAttributes.Static | MethodAttributes.HideBySig)
                && method.ImplAttributes == MethodImplAttributes.IL && method.HasBody && method.RVA != 0
                && method.Body.Instructions.Count != 0 && !method.HasPInvokeInfo && !method.IsPInvokeImpl && !method.HasGenericParameters,
            count, !method.HasThis && !method.ExplicitThis && method.CallingConvention == MethodCallingConvention.Default
                && method.ReturnType is not TypeSpecification && method.ReturnType.MetadataType == MetadataType.Int32
                && count is 3 or 4 && IsCopiedRawWaitSpan(method.Parameters[0].ParameterType, method.Module)
                && (count == 3 || IsCopiedRawWaitPrimitive(method.Parameters[1].ParameterType, MetadataType.Int32))
                && IsCopiedRawWaitPrimitive(method.Parameters[count - 2].ParameterType, MetadataType.Boolean)
                && IsCopiedRawWaitPrimitive(method.Parameters[count - 1].ParameterType, MetadataType.Int32));
    }

    private static bool IsCopiedRawWaitSpan(TypeReference type, ModuleDefinition module) =>
        type is GenericInstanceType { GenericArguments.Count: 1, IsValueType: true, ElementType: TypeDefinition definition } span
        && definition.Module == module && definition.DeclaringType is null
        && definition.Namespace == "System" && definition.Name == "ReadOnlySpan`1"
        && definition.IsValueType && !definition.IsEnum && !definition.IsInterface && definition.GenericParameters.Count == 1
        && IsCopiedRawWaitPrimitive(span.GenericArguments[0], MetadataType.IntPtr);

    private static bool IsCopiedRawWaitPrimitive(TypeReference type, MetadataType kind) =>
        type is not TypeSpecification && type.MetadataType == kind;

    private static bool IsCopiedCancellationInvoke(MethodDefinition method, string owner) =>
        CoreIntrinsicTypeMaps.IsCancellationInvokeMethod(method.Module.Assembly?.Name.Name, owner, method.Name,
            method.DeclaringType.FullName == owner && method.DeclaringType.DeclaringType is null
                && !method.DeclaringType.IsValueType && !method.DeclaringType.IsInterface && !method.DeclaringType.HasGenericParameters
                && method.Attributes == (MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig)
                && method.ImplAttributes == MethodImplAttributes.IL && method.HasBody && method.RVA != 0
                && method.Body.Instructions.Count != 0 && !method.HasPInvokeInfo && !method.IsPInvokeImpl && !method.HasGenericParameters,
            !method.HasThis && !method.ExplicitThis && method.CallingConvention == MethodCallingConvention.Default
                && method.ReturnType is not TypeSpecification && method.ReturnType.MetadataType == MetadataType.Void
                && method.Parameters.Count == 3
                && IsCopiedCancellationClass(method.Parameters[0].ParameterType, method.Module, "System", "Delegate")
                && method.Parameters[1].ParameterType is not TypeSpecification && method.Parameters[1].ParameterType.MetadataType == MetadataType.Object
                && IsCopiedCancellationClass(method.Parameters[2].ParameterType, method.Module, "System.Threading", "CancellationTokenSource"));

    private static bool IsCopiedCancellationClass(TypeReference type, ModuleDefinition module, string space, string name) =>
        type is TypeDefinition definition && definition.Module == module && !definition.IsValueType && !definition.IsEnum
        && !definition.IsInterface && definition.DeclaringType is null && !definition.HasGenericParameters
        && definition.Namespace == space && definition.Name == name;

    private static bool IsCopiedKnownConstant(MethodDefinition method, string owner)
    {
        if (method.Name != "IsKnownConstant" || owner != "System.Runtime.CompilerServices.RuntimeHelpers"
            || method.Module.Assembly?.Name.Name != "System.Private.CoreLib") return false;
        bool generic = method.GenericParameters.Count == 1;
        bool signature = !method.HasThis && !method.ExplicitThis
            && method.CallingConvention == (generic ? MethodCallingConvention.Generic : MethodCallingConvention.Default)
            && method.ReturnType is not TypeSpecification && method.ReturnType.MetadataType == MetadataType.Boolean
            && method.Parameters.Count == 1;
        if (signature)
        {
            var parameter = method.Parameters[0].ParameterType;
            signature = generic ? parameter == method.GenericParameters[0]
                : parameter is not TypeSpecification && (parameter.MetadataType is MetadataType.Char or MetadataType.String
                    || parameter is TypeDefinition { FullName: "System.Type" } type && type.Module == method.Module);
        }
        bool constraints = method.GenericParameters.Count == 0;
        if (generic)
        {
            var parameter = method.GenericParameters[0];
            constraints = parameter.Position == 0
                && parameter.Attributes == (GenericParameterAttributes.NotNullableValueTypeConstraint
                    | GenericParameterAttributes.DefaultConstructorConstraint)
                && parameter.Constraints.Count == 1
                && parameter.Constraints[0].ConstraintType is TypeDefinition { FullName: "System.ValueType" } type
                && type.Module == method.Module;
        }
        return CoreIntrinsicTypeMaps.IsKnownConstantMethod(method.Module.Assembly?.Name.Name,
            owner, method.Name,
            method.Attributes == (MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig),
            method.HasBody && method.ImplAttributes == MethodImplAttributes.IL && !method.HasPInvokeInfo,
            signature, constraints);
    }

    private static bool IsCopiedCultureInfoNameValidator(MethodDefinition method, string owner) =>
        CoreIntrinsicTypeMaps.IsCultureInfoNameValidatorMethod(method.Module.Assembly?.Name.Name, owner, method.Name,
            method.DeclaringType.DeclaringType is null && !method.DeclaringType.HasGenericParameters
                && !method.DeclaringType.IsValueType && !method.DeclaringType.IsInterface
                && method.Attributes == (MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig)
                && method.ImplAttributes == MethodImplAttributes.IL && method.HasBody && method.RVA != 0
                && method.Body.Instructions.Count != 0 && !method.HasPInvokeInfo && !method.IsPInvokeImpl
                && !method.HasGenericParameters,
            !method.HasThis && !method.ExplicitThis && method.CallingConvention == MethodCallingConvention.Default
                && method.ReturnType is not TypeSpecification && method.ReturnType.MetadataType == MetadataType.Boolean
                && method.Parameters.Count == 2
                && method.Parameters[0].ParameterType is not TypeSpecification
                && method.Parameters[0].ParameterType.MetadataType == MetadataType.String
                && method.Parameters[1].ParameterType is not TypeSpecification
                && method.Parameters[1].ParameterType.MetadataType == MetadataType.Boolean);

    private static bool IsCopiedPrimitiveElementHelper(MethodDefinition method, string owner)
    {
        if (method.Module.Assembly?.Name.Name != "System.Private.CoreLib"
            || owner != "System.Runtime.CompilerServices.RuntimeHelpers"
            || method.Name is not ("IsPrimitiveType" or "CanPrimitiveWiden"))
            return false;
        int arity = method.Name == "IsPrimitiveType" ? 1 : 2;
        bool elementType = method.Parameters.Count == arity;
        TypeDefinition? element = null;
        foreach (var parameter in method.Parameters)
        {
            elementType &= parameter.ParameterType is TypeDefinition { FullName: "System.Reflection.CorElementType", IsEnum: true } type
                && type.Module == method.Module
                && type.Fields.Any(field => field.Name == "value__" && !field.IsStatic
                    && field.FieldType.MetadataType == MetadataType.Byte)
                && (element is null || element == type);
            element = parameter.ParameterType as TypeDefinition;
        }
        return CoreIntrinsicTypeMaps.IsPrimitiveElementHelperMethod(method.Module.Assembly?.Name.Name,
            owner, method.Name, method.IsAssembly,
            method.IsStatic && !method.IsVirtual && !method.IsAbstract && !method.HasThis && !method.ExplicitThis
                && method.CallingConvention == MethodCallingConvention.Default,
            method.GenericParameters.Count, method.HasBody && method.IsIL && method.IsManaged && !method.IsInternalCall
                && method.Body.Instructions.Count != 0,
            method.IsPInvokeImpl || method.HasPInvokeInfo, method.Parameters.Count,
            method.ReturnType.MetadataType == MetadataType.Boolean, elementType);
    }

    private static bool IsCopiedAmbiguousMatchExceptionFactory(MethodDefinition method, string owner)
    {
        if (method.Module.Assembly?.Name.Name != "System.Private.CoreLib"
            || owner != "System.ThrowHelper" || method.Name != "GetAmbiguousMatchException")
            return false;
        static string? Shape(TypeReference type)
        {
            bool core = type.Scope is AssemblyNameReference reference
                ? reference.Name == "System.Private.CoreLib"
                : type.Scope is ModuleDefinition module && module.Assembly?.Name.Name == "System.Private.CoreLib";
            return core && type is not TypeSpecification ? type.FullName : null;
        }
        return CoreIntrinsicTypeMaps.IsAmbiguousMatchExceptionFactoryMethod(
            method.Module.Assembly?.Name.Name, owner, method.Name, method.IsAssembly,
            method.IsStatic && !method.IsVirtual && !method.IsAbstract && !method.HasThis && !method.ExplicitThis
                && method.CallingConvention == MethodCallingConvention.Default,
            method.GenericParameters.Count, method.HasBody && method.IsIL && method.IsManaged && !method.IsInternalCall
                && method.Body.Instructions.Count != 0,
            method.IsPInvokeImpl || method.HasPInvokeInfo, method.Parameters.Count, Shape(method.ReturnType),
            method.Parameters.Count == 1 ? Shape(method.Parameters[0].ParameterType) : null);
    }

    private static bool IsCopiedRuntimeTypeIntroducedMethodsFactory(MethodDefinition method, string owner)
    {
        if (method.Module.Assembly?.Name.Name != "System.Private.CoreLib"
            || owner != "System.RuntimeTypeHandle" || method.Name != "GetIntroducedMethods")
            return false;
        static bool Core(TypeReference type) => type.Scope is AssemblyNameReference reference
            ? reference.Name == "System.Private.CoreLib"
            : type.Scope is ModuleDefinition module && module.Assembly?.Name.Name == "System.Private.CoreLib";
        var result = method.ReturnType;
        bool nested = result is not TypeSpecification && result.IsValueType && !result.HasGenericParameters
            && result.Name == "IntroducedMethodEnumerator" && result.Namespace.Length == 0
            && result.DeclaringType is { FullName: "System.RuntimeTypeHandle" } parent && Core(parent) && Core(result);
        bool input = method.Parameters.Count == 1 && method.Parameters[0].ParameterType is var parameter
            && parameter is not TypeSpecification && !parameter.IsValueType
            && parameter.FullName == "System.RuntimeType" && Core(parameter);
        return CoreIntrinsicTypeMaps.IsRuntimeTypeIntroducedMethodsFactoryMethod(
            method.Module.Assembly?.Name.Name, owner, method.Name,
            method.Attributes == (MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig),
            !method.HasThis && !method.ExplicitThis && method.CallingConvention == MethodCallingConvention.Default,
            method.GenericParameters.Count, method.HasBody && method.ImplAttributes == MethodImplAttributes.IL
                && method.Body.Instructions.Count != 0,
            method.IsPInvokeImpl || method.HasPInvokeInfo, method.Parameters.Count, nested, input);
    }

    private static bool IsCopiedRuntimeTypeHandleCopy(MethodDefinition method, string owner)
    {
        if (method.Module.Assembly?.Name.Name != "System.Private.CoreLib"
            || owner != "System.RuntimeTypeHandle" || method.Name != "CopyRuntimeTypeHandles")
            return false;
        static bool Core(TypeReference type) => type.Scope is AssemblyNameReference reference
            ? reference.Name == "System.Private.CoreLib"
            : type.Scope is ModuleDefinition module && module.Assembly?.Name.Name == "System.Private.CoreLib";
        static string? Shape(TypeReference type)
        {
            if (type is ByReferenceType { ElementType.MetadataType: MetadataType.Int32 }) return "System.Int32&";
            if (type is ArrayType { IsVector: true } array)
            {
                if (array.ElementType.MetadataType == MetadataType.IntPtr) return "System.IntPtr[]";
                if (Core(array.ElementType))
                {
                    if (array.ElementType.FullName == "System.Type") return "System.Type[]";
                    if (array.ElementType.FullName == "System.RuntimeTypeHandle") return "System.RuntimeTypeHandle[]";
                }
            }
            if (type is GenericInstanceType span && Core(span.ElementType) && span.GenericArguments.Count == 1
                && span.GenericArguments[0].MetadataType == MetadataType.IntPtr)
            {
                if (span.ElementType.FullName == "System.Span`1") return "System.Span<System.IntPtr>";
                if (span.ElementType.FullName == "System.ReadOnlySpan`1") return "System.ReadOnlySpan<System.IntPtr>";
            }
            return null;
        }
        return CoreIntrinsicTypeMaps.IsRuntimeTypeHandleCopyMethod(
            method.Module.Assembly?.Name.Name, owner, method.Name, method.IsAssembly,
            method.IsStatic && !method.HasThis && !method.ExplicitThis && method.CallingConvention == MethodCallingConvention.Default,
            method.GenericParameters.Count, method.HasBody && method.IsIL && method.IsManaged && !method.IsInternalCall,
            method.IsPInvokeImpl || method.HasPInvokeInfo, method.Parameters.Count, Shape(method.ReturnType),
            method.Parameters.Count > 0 ? Shape(method.Parameters[0].ParameterType) : null,
            method.Parameters.Count > 1 ? Shape(method.Parameters[1].ParameterType) : null);
    }

    private bool TraverseCopiedBody(MethodDefinition method)
    {
        if (_copiedBodyTraversal.TryGetValue(method, out bool known)) return known;
        Spend();
        string owner = Name(method.DeclaringType);
        bool traverse;
        if (IsCopiedCoreClrTypeMaterialization(method, owner) || IsCopiedNullableReboxing(method, owner)
            || ReflectionManagedBodyContract.IsRuntimeDataReaderName(owner, method.Name) && IsCopiedReflectionManagedBody(method, owner))
            traverse = false;
        else if (IsCopiedDelegateCallableBody(method, owner)
            || DelegateCallableBodyContract.IsInvocationStorage(owner)
            || IsCopiedPrimitiveBigMul(method, owner)
            || IsCopiedDecimal128Significand(method, owner)
            || IsCopiedNativeIntegerParse(method, owner)
            || BinaryIntegerEndianContract.IsNativeOwner(owner) && IsCopiedBinaryIntegerEndianBody(method, owner))
            traverse = false;
        else if (IsCopiedStringPrivateEntryPoint(method, owner))
            traverse = method.Name == "wcslen";
        else if (IsCopiedNullableTypeQuery(method, owner))
            traverse = owner == "System.Type";
        else if (IsCopiedMemberMetadataDefinition(method, owner))
            traverse = owner == "System.Reflection.MemberInfo";
        else if (IsCopiedCultureInfoNameValidator(method, owner)
            || IsCopiedDateTimeManagedBody(method, owner)
            || IsCopiedDateTimeFormatInfoManagedBody(method, owner)
            || IsCopiedReflectionManagedBody(method, owner)
            || IsCopiedRangeThrowManagedBody(method, owner)
            || IsCopiedScalarNumericLeaf(method, owner)
            || IsCopiedBinaryIntegerEndianBody(method, owner)
            || IsCopiedPrimitiveParseBody(method, owner)
            || IsCopiedDecimalBinaryBody(method, owner)
            || IsCopiedPrimitiveWideConversionBody(method, owner)
            || IsCopiedResourceManagerDefaultType(method, owner)
            || IsCopiedInterpolationStaticHelper(method, owner)
            || IsCopiedRuntimeTypeIntroducedMethodsFactory(method, owner)
            || IsCopiedRuntimeTypeHandleCopy(method, owner) || IsCopiedAmbiguousMatchExceptionFactory(method, owner)
            || IsCopiedMemberNotFoundExceptionFactory(method, owner) || IsCopiedPrimitiveElementHelper(method, owner)
            || IsCopiedSearchValuesShuffle(method, owner)
            || IsCopiedWaitHandleRawWaitWrapper(method, owner)
            || IsCopiedCancellationInvoke(method, owner)
            || IsCopiedKnownConstant(method, owner) || IsCopiedVectorManagedThrowHelper(method, owner))
            traverse = true;
        else if (owner == "System.Text.StringBuilder" && method.Module.Assembly?.Name.Name == "System.Private.CoreLib"
            && method.HasThis && method.HasBody && CoreIntrinsicTypeMaps.IsStringBuilderManagedName(method.Name)
            && CoreIntrinsicTypeMaps.IsStringBuilderManagedDefinition(method.Name, method.GenericParameters.Count,
                method.Parameters.Select(p => RawTypeName(p.ParameterType)).ToArray()))
            traverse = true;
        else if (owner is ("System.Threading.Tasks.TaskFactory" or "System.Threading.Tasks.TaskFactory`1")
            && method.Module.Assembly?.Name.Name == "System.Private.CoreLib"
            && CoreIntrinsicTypeMaps.IsTaskFactoryApmName(method.Name)
            && CoreIntrinsicTypeMaps.IsTaskFactoryApmBody(method.Name, method.Parameters.Count,
                method.Parameters.Count == 0 ? null : method.Parameters[0].ParameterType.FullName))
            traverse = true;
        else if (CoreIntrinsicTypeMaps.IsStringSequenceJoin(owner, method.Name) && method.GenericParameters.Count == 1)
            traverse = true;
        else if (owner is "System.Array" or "System.Delegate")
            traverse = CoreIntrinsicTypeMaps.IsRealBodyGeneric(owner, method.Name) || CopiedArrayRealBodyMember(method);
        else
            traverse = !CoreIntrinsicTypeMaps.IsInlineLoweredPrimitiveMember(owner, method.Name)
                && !IsCopiedEnumInstanceFormat(method, owner)
                && !IsCopiedEnumRuntimeLeaf(method, owner)
                && !CoreIntrinsicTypeMaps.IsEnumTryFormatMethod(owner, method.Name)
                && (!CopiedIntrinsicType(method.DeclaringType)
                    || CoreIntrinsicTypeMaps.IntrinsicManagedBodyFamily(owner)
                    || ClassifyReflectionTarget(method) is null && CopiedInterfaceImplementation(method));
        _copiedBodyTraversal.Add(method, traverse);
        return traverse;
    }

    private static bool IsCopiedEnumRuntimeLeaf(MethodDefinition method, string owner)
    {
        var type = method.DeclaringType;
        if (!CoreIntrinsicTypeMaps.IsEnumRuntimeLeafDeclaration(method.Module.Assembly?.Name.Name, owner, method.Name,
                method.IsStatic, method.GenericParameters.Count, (int)method.Attributes, (int)method.ImplAttributes)
            || type.Module != method.Module || type.FullName != owner || type.DeclaringType is not null || type.HasGenericParameters
            || !type.IsAbstract || type.IsSealed || type.IsInterface || type.IsEnum || type.IsValueType
            || method.HasThis == method.IsStatic || method.ExplicitThis || method.CallingConvention != MethodCallingConvention.Default
            || !method.HasBody || method.RVA == 0 || method.Body.Instructions.Count == 0 || method.HasPInvokeInfo || method.IsPInvokeImpl)
            return false;
        int count = method.IsStatic ? method.Name == "GetName" ? 2 : 1 : 0;
        if (method.Parameters.Count != count) return false;
        bool scalar = method.Name == "GetName";
        return (scalar ? method.ReturnType is not TypeSpecification && method.ReturnType.MetadataType == MetadataType.String
                : CopiedEnumRuntimeLeafType(method.ReturnType, method.Module, method.Name == "InternalGetCorElementType"))
            && (count == 0 || CopiedEnumRuntimeLeafType(method.Parameters[0].ParameterType, method.Module, element: false))
            && (!scalar || method.Parameters[1].ParameterType is not TypeSpecification
                && method.Parameters[1].ParameterType.MetadataType == MetadataType.UInt64);
    }

    private static bool CopiedEnumRuntimeLeafType(TypeReference type, ModuleDefinition module, bool element)
    {
        if (type is not TypeDefinition definition || definition.Module != module
            || definition.DeclaringType is not null || definition.HasGenericParameters
            || definition.IsInterface || definition.IsAbstract || !definition.IsSealed)
            return false;
        if (!element) return definition.FullName == "System.RuntimeType" && !definition.IsValueType && !definition.IsEnum;
        if (definition.FullName != "System.Reflection.CorElementType" || !definition.IsEnum || !definition.IsValueType
            || definition.BaseType is not TypeDefinition parent || parent.Module != module || parent.FullName != "System.Enum")
            return false;
        bool found = false;
        foreach (var field in definition.Fields)
        {
            if (field.IsStatic) continue;
            if (found || field.Name != "value__" || field.FieldType is TypeSpecification || field.FieldType.MetadataType != MetadataType.Byte)
                return false;
            found = true;
        }
        return found;
    }

    private static bool IsCopiedEnumInstanceFormat(MethodDefinition method, string owner)
    {
        var type = method.DeclaringType;
        if (!CoreIntrinsicTypeMaps.IsEnumInstanceFormatMember(owner, method.Name)
            || method.Module.Assembly?.Name.Name != "System.Private.CoreLib" || type.Module != method.Module
            || type.FullName != owner || type.DeclaringType is not null || type.HasGenericParameters
            || !type.IsAbstract || type.IsSealed || type.IsInterface || type.IsEnum
            || method.IsStatic || !method.HasThis || method.ExplicitThis
            || method.CallingConvention != MethodCallingConvention.Default || method.HasGenericParameters
            || !method.HasBody || method.RVA == 0 || method.Body.Instructions.Count == 0
            || method.HasPInvokeInfo || method.IsPInvokeImpl || method.Parameters.Count > 2)
            return false;
        string? result = CopiedEnumInstanceFormatType(method.ReturnType, method.Module);
        string? first = method.Parameters.Count > 0 ? CopiedEnumInstanceFormatType(method.Parameters[0].ParameterType, method.Module) : null;
        string? second = method.Parameters.Count > 1 ? CopiedEnumInstanceFormatType(method.Parameters[1].ParameterType, method.Module) : null;
        return result is not null && (method.Parameters.Count == 0 || first is not null) && (method.Parameters.Count < 2 || second is not null)
            && CoreIntrinsicTypeMaps.IsEnumInstanceFormatMethod(method.Module.Assembly.Name.Name, owner, method.Name,
                method.IsStatic, method.GenericParameters.Count, (int)method.Attributes, (int)method.ImplAttributes,
                method.Parameters.Count, result, first, second);
    }

    private static string? CopiedEnumInstanceFormatType(TypeReference type, ModuleDefinition module)
    {
        if (type is TypeSpecification) return null;
        switch (type.MetadataType)
        {
            case MetadataType.Boolean: return "System.Boolean";
            case MetadataType.Int32: return "System.Int32";
            case MetadataType.String: return "System.String";
            case MetadataType.Object: return "System.Object";
        }
        if (type is not TypeDefinition definition || definition.Module != module
            || definition.DeclaringType is not null || definition.HasGenericParameters)
            return null;
        if (definition.FullName == "System.IFormatProvider" && definition.IsInterface
            && definition.IsAbstract && !definition.IsSealed && !definition.IsValueType)
            return "System.IFormatProvider";
        if (definition.FullName != "System.TypeCode" || !definition.IsEnum || !definition.IsValueType
            || definition.IsInterface || definition.IsAbstract || !definition.IsSealed
            || definition.BaseType is not TypeDefinition parent || parent.Module != module || parent.FullName != "System.Enum")
            return null;
        bool found = false;
        foreach (var field in definition.Fields)
        {
            if (field.IsStatic) continue;
            if (found || field.Name != "value__" || field.FieldType is TypeSpecification || field.FieldType.MetadataType != MetadataType.Int32)
                return null;
            found = true;
        }
        return found ? "System.TypeCode" : null;
    }

    private static bool CopiedArrayRealBodyMember(MethodDefinition method)
    {
        string owner = Name(method.DeclaringType);
        if (CoreIntrinsicTypeMaps.IsArrayRealBodyMember(owner, method.Name, hasInt64Parameter: false)) return true;
        if (!CoreIntrinsicTypeMaps.IsArrayRealBodyMember(owner, method.Name, hasInt64Parameter: true)) return false;
        foreach (var parameter in method.Parameters)
        {
            var type = parameter.ParameterType;
            while (type is OptionalModifierType or RequiredModifierType or PinnedType)
                type = ((TypeSpecification)type).ElementType;
            if (type.MetadataType == MetadataType.Int64
                || type is ArrayType { IsVector: true } array && RawTypeName(array.ElementType) == "System.Int64")
                return true;
        }
        return false;
    }

    private bool CopiedInterfaceImplementation(MethodDefinition method)
    {
        if (method.IsStatic || IsRuntimeCtor(method)) return false;
        foreach (var declaration in method.Overrides)
            if (Resolve(declaration.DeclaringType) is { IsInterface: true }) return true;
        if (!method.IsPublic) return false;
        // Matching an actual declared interface slot admits a conservative managed
        // fallback. An unrelated virtual slot (notably ValueType.Equals) does not.
        var pending = new Stack<TypeDefinition>();
        var seen = new HashSet<TypeDefinition>();
        pending.Push(method.DeclaringType);
        while (pending.Count != 0)
        {
            var type = pending.Pop();
            if (!seen.Add(type)) continue;
            Spend();
            if (type.IsInterface)
                foreach (var declaration in type.Methods)
                {
                    Spend();
                    if (declaration.Name == method.Name && declaration.IsStatic == method.IsStatic
                        && declaration.GenericParameters.Count == method.GenericParameters.Count
                        && CopiedInterfaceSignature(declaration, method)) return true;
                }
            if (type.BaseType is { } baseType && Resolve(baseType) is { } parent) pending.Push(parent);
            foreach (var implementation in type.Interfaces)
                if (Resolve(implementation.InterfaceType) is { } contract) pending.Push(contract);
        }
        return false;
    }

    private bool CopiedInterfaceSignature(MethodDefinition declaration, MethodDefinition method)
    {
        if (declaration.Parameters.Count != method.Parameters.Count
            || !CopiedInterfaceSlotType(declaration.ReturnType, method.ReturnType)) return false;
        for (int i = 0; i < declaration.Parameters.Count; i++)
            if (!CopiedInterfaceSlotType(declaration.Parameters[i].ParameterType, method.Parameters[i].ParameterType))
                return false;
        return true;
    }

    private bool CopiedInterfaceSlotType(TypeReference declaration, TypeReference implementation)
    {
        Spend();
        if (declaration is GenericParameter || implementation is GenericParameter) return true;
        if (declaration is GenericInstanceType || implementation is GenericInstanceType)
        {
            if (declaration is not GenericInstanceType a || implementation is not GenericInstanceType b
                || a.GenericArguments.Count != b.GenericArguments.Count
                || !CopiedInterfaceSlotType(a.ElementType, b.ElementType)) return false;
            for (int i = 0; i < a.GenericArguments.Count; i++)
                if (!CopiedInterfaceSlotType(a.GenericArguments[i], b.GenericArguments[i])) return false;
            return true;
        }
        if (declaration is FunctionPointerType || implementation is FunctionPointerType)
        {
            if (declaration is not FunctionPointerType a || implementation is not FunctionPointerType b
                || a.CallingConvention != b.CallingConvention || a.HasThis != b.HasThis
                || a.ExplicitThis != b.ExplicitThis || a.Parameters.Count != b.Parameters.Count
                || !CopiedInterfaceSlotType(a.ReturnType, b.ReturnType)) return false;
            for (int i = 0; i < a.Parameters.Count; i++)
                if (!CopiedInterfaceSlotType(a.Parameters[i].ParameterType, b.Parameters[i].ParameterType)) return false;
            return true;
        }
        if (declaration is ArrayType || implementation is ArrayType)
        {
            return declaration is ArrayType a && implementation is ArrayType b
                && a.IsVector == b.IsVector && a.Rank == b.Rank
                && CopiedInterfaceSlotType(a.ElementType, b.ElementType);
        }
        if (declaration is IModifierType || implementation is IModifierType)
        {
            if (declaration is not IModifierType a || implementation is not IModifierType b
                || !CopiedInterfaceSlotType(a.ModifierType, b.ModifierType)) return false;
        }
        if (declaration is TypeSpecification || implementation is TypeSpecification)
        {
            return declaration is TypeSpecification a && implementation is TypeSpecification b
                && a.MetadataType == b.MetadataType && CopiedInterfaceSlotType(a.ElementType, b.ElementType);
        }
        return RawTypeName(declaration) == RawTypeName(implementation)
            && _metadataResolver.SameSignatureIdentity(declaration, implementation);
    }

    private void ApplyCopiedRuntimeType(TypeDefinition type)
    {
        // Copied metadata already survives byte-for-byte. Only executable owner
        // edges matter here; runtime-owned layouts do not run their BCL initializers.
        if (CopiedRuntimeOwnedType(type)) return;
        if (_initializesArrays) KeepArrayInitializer(type);
        MarkType(type.BaseType);
        foreach (var implementation in type.Interfaces) MarkType(implementation.InterfaceType);
        if (type.IsValueType)
            foreach (var field in type.Fields)
                if (!field.IsStatic) QueueDemand(field.FieldType, Demand.Boxed);
        if (IsDelegate(type))
        {
            _runtimeDelegates.Add(type);
            if (_delegateInvokeBoxesUsed) NoteDelegateInvokeBoxes(type);
        }
        // The CLI TypedReference primitive has no boxed object dispatch.
        bool implicitVirtuals = type.FullName != "System.TypedReference"
            || Resolve(type.Module.TypeSystem.TypedReference) != type;
        foreach (var method in type.Methods)
            if (IsRuntimeStaticCtor(method)
                || implicitVirtuals && (method.IsVirtual || method.HasOverrides
                    || type.IsInterface || IsDelegate(type))) MarkMethod(method);
    }
}
