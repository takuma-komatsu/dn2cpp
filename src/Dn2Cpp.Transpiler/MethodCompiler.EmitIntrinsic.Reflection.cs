using System.Reflection.Metadata;
using System.Text;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

internal sealed partial class MethodCompiler
{
    // A runtime Type can need these bases even if the caller never names them.
    private string ReflectionBaseTypeInfo(string name)
    {
        if (Comp.CoreLibSystemType(name) is not { } cls)
            return "nullptr";
        var type = TypeDesc.MakeClass(cls);
        Comp.NoteTypeIdentityClosure(type, keepSeed: false);
        return TypeInfoExpr(type) ?? throw UnresolvedRuntimeType("reflection base type", type);
    }

    private static string AssemblyNameOf(StackEntry value) =>
        $"dn2cpp_asm_name({Cast(value, "Dn2CppObject*")})";

    private string EmitAssemblyName(MethodInfo ctor, string displayName)
    {
        var cls = ctor.DeclaringClass;
        string name = NewTemp(cls.CppStructName + "*");
        Emit($"{name} = ({cls.CppStructName}*)dn2cpp_alloc(sizeof({cls.CppStructName}));");
        Emit($"((Dn2CppObject*){name})->type = &{cls.CppTypeInfoName};");
        Emit($"{DirectCall(ctor, new List<string> { name, displayName })};");
        return name;
    }

    private bool EmitReferencedAssemblies()
    {
        var element = _method.Signature.ReturnType.Element!;
        var ctor = Comp.ReachManagedMethod(element.Class!, ".ctor", static ps => ps is [{ IsString: true }], allocates: true)
            ?? throw new NotSupportedException("Assembly.GetReferencedAssemblies requires AssemblyName(string).");
        Comp.NeedsAssemblyReferences = true;
        Comp.NoteArrayEnumerableElement(element);
        Emit($"const int32_t index = dn2cpp_assembly_registry_index({Cast(Pop(), "Dn2CppObject*")});");
        Emit("const int32_t start = dn2cpp_assembly_ref_offsets[index];");
        EmitNewarr(element, "dn2cpp_assembly_ref_offsets[index + 1] - start");
        Emit($"for (int32_t i = 0; i < {Top.Expr}->length; ++i)");
        Emit("{");
        string name = EmitAssemblyName(ctor, $"{LiteralPool.StringTableSymbol}[dn2cpp_assembly_ref_names[start + i]]");
        Emit($"dn2cpp_gc_store_ref(&{Top.Expr}->data[i], (Dn2CppObject*){name});");
        Emit("}");
        return true;
    }

    private void PushAssemblyReference(TypeDesc result, string name)
    {
        string kind = result is { Kind: TypeKind.Class, Class.FullName: "System.Reflection.Module" or "System.Reflection.RuntimeModule" }
            or { Kind: TypeKind.External, ExternalName: "System.Reflection.Module" or "System.Reflection.RuntimeModule" }
            ? "DN2CPP_ASM_KIND_MODULE" : "DN2CPP_ASM_KIND_ASSEMBLY";
        string cpp = CppTypes.Of(result);
        Push(StackKind.Ref, cpp, $"({cpp})dn2cpp_asm_wrap({name}, {kind})");
        Top = Top with { StaticType = result };
    }

    /// <summary>Pushes a runtime-allocated reflection member-enumeration array
    /// (GetConstructors/GetMethods/GetProperties/GetFields/GetParameters), retagged
    /// with the precise per-element <c>ti_arr_</c> handle and with the element's
    /// SZArray collection-interface map wired. The runtime helpers allocate under
    /// the shared ref-array handle, which carries no element identity and no
    /// interface map — but the BCL routinely runs LINQ over these results
    /// (`source is T[]`, IEnumerable&lt;T&gt;.GetEnumerator dispatch), so the array
    /// must look exactly like a compile-time <c>newarr</c> allocation.</summary>
    /// <summary>The Type members whose static-token fold yields the same answer
    /// for every real instantiation a placeholder stands for, plus the
    /// token-preserving pass-throughs — the members a shared body may run on a
    /// poisoned (placeholder-token) typeof without observing the instantiation.
    /// The agreement set depends on the placeholder kind:
    /// <list type="bullet">
    /// <item>an enum-width placeholder agrees with its enums on IsValueType,
    /// IsClass, sealedness, TypeCode-of-underlying, …; get_IsPrimitive and
    /// get_IsNested are deliberately absent (an enum is not primitive and can
    /// be nested — its placeholder is the opposite), so those folds taint;</item>
    /// <item>the reference placeholder stands for string/object/user classes/
    /// interfaces/delegates/arrays alike, so only the folds invariant over ALL
    /// reference types survive: IsValueType, IsByRefLike, IsPointer/IsByRef (all
    /// false). IsClass (false for an interface argument), IsSealed (string yes,
    /// object no), IsSZArray (an array argument collapses to the same placeholder)
    /// and GetTypeCode (String vs Object) disagree across members and must
    /// taint.</item>
    /// </list></summary>
    private static bool IsPlaceholderAgnosticFold(string name, bool refPlaceholder) => name is
        "GetTypeFromHandle" or "get_TypeHandle"
        or "get_IsValueType" or "get_IsByRefLike" or "get_IsPointer" or "get_IsByRef"
        || (!refPlaceholder
            && name is "get_IsClass" or "get_IsSealed" or "get_IsSZArray" or "GetTypeCode");

    private void PushReflectionMemberArray(string expr, TypeDesc arrayType)
    {
        if (arrayType is { Kind: TypeKind.SZArray,
                Element: { Kind: TypeKind.Primitive or TypeKind.Class or TypeKind.External } elem })
        {
            Comp.NoteArrayEnumerableElement(elem);
            string arrTmp = NewTemp("Dn2CppArrayRef*");
            Emit($"{arrTmp} = {expr};");
            Emit($"if ({arrTmp} != nullptr) ((Dn2CppObject*){arrTmp})->type = {PreciseArrayTypeInfoExpr(elem)};");
            Push(StackKind.Ref, "Dn2CppArrayRef*", arrTmp);
            return;
        }
        Push(StackKind.Ref, "Dn2CppArrayRef*", expr);
    }

    /// <summary>Notes System.ValueType's type-info, through which the runtime's method
    /// lookup, CreateDelegate and Delegate.Method reach a value type's ValueType and
    /// Object rows, and struct-constrained formal parameters name their base. The runtime
    /// finds it by name; only the handle is needed, so it seeds no reflection keep.</summary>
    private void NoteValueTypeRows()
    {
        if (Comp.FindClassByFullName("System.ValueType") is { } valueType)
            Comp.NoteTypeIdentityClosure(TypeDesc.MakeClass(valueType), keepSeed: false);
    }

    /// <summary>.NET's MethodBase or FieldInfo predicate getter <paramref name="name"/>
    /// over the member's raw attributes word <paramref name="word"/>, the value
    /// Attributes answers. An access predicate compares the access field, the low three
    /// bits, which MethodAttributes and FieldAttributes code alike (ECMA-335 II.23.1.5,
    /// II.23.1.10); a flag predicate tests its bit.</summary>
    private static string AttributesTest(string word, string name)
    {
        var (mask, value) = name switch
        {
            "get_IsPrivate" => (0x7, 0x1),
            "get_IsFamilyAndAssembly" => (0x7, 0x2),
            "get_IsAssembly" => (0x7, 0x3),
            "get_IsFamily" => (0x7, 0x4),
            "get_IsFamilyOrAssembly" => (0x7, 0x5),
            "get_IsHideBySig" or "get_IsNotSerialized" => (0x80, 0x80),
            "get_IsPinvokeImpl" => (0x2000, 0x2000),
            _ => throw new InvalidOperationException($"{name} is not an attributes-word predicate"),
        };
        return $"(int32_t)(({word} & 0x{mask:X}) == 0x{value:X})";
    }

    private string ReflectionManagedVirtualCall(MethodInfo method, IReadOnlyList<string> args)
    {
        string receiver = args[0];
        string pointer = FnPtrType(method, ReceiverCppType(method.DeclaringClass));
        var fallback = Comp.ReflectionManagedVirtualFallback(method);
        var nativeArgs = args.ToList();
        nativeArgs[0] = $"({ReceiverCppType(fallback.DeclaringClass)}){receiver}";
        string direct = DirectCall(fallback, nativeArgs);
        return $"(((Dn2CppObject*){receiver})->type->vtable == nullptr ? {direct} : "
            + $"(({pointer})((Dn2CppObject*){receiver})->type->vtable[{ClassSlotOperand(method)}])({string.Join(", ", args)}))";
    }

    private void EmitTypeAttributeFlags(MethodInfo method)
    {
        Comp.EnsureCompleted(method.DeclaringClass);
        if (method.VtableSlot < 0)
            throw new InvalidOperationException("System.Type.GetAttributeFlagsImpl has no vtable slot");
        var receiverEntry = Pop();
        TaintPoisonedTypeEscape(receiverEntry);
        string receiver = NewTemp("Dn2CppObject*");
        Emit($"{receiver} = dn2cpp_null_check<Dn2CppObject>({Cast(receiverEntry, "Dn2CppObject*")});");
        string result = CppTypes.Of(method.Signature.ReturnType);
        Push(CppTypes.KindOf(method.Signature.ReturnType), result,
            $"({receiver}->type->vtable == nullptr ? ({result})dn2cpp_type_il_attrs(dn2cpp_type_require((Dn2CppType*){receiver})) : "
            + $"(({result} (*)(Dn2CppObject*)){receiver}->type->vtable[{ClassSlotOperand(method)}])({receiver}))");
    }

    /// <summary>Reads the row of the member the <c>ldtoken</c> before the call names, the one a
    /// lookup by name returns. The declaring type handle must name the member's own type, as
    /// .NET requires one for a member of a generic type. Any other handle refuses at run time:
    /// the image has no form of it to read a member from.</summary>
    private void EmitMemberFromHandle(string api, bool typed)
    {
        var declaringToken = typed ? Pop().TypeToken : null;
        var handle = Pop();
        var (method, field) = handle.MemberToken != 0 ? Comp.TokenMember(_method, handle.MemberToken) : default;
        if ((method?.DeclaringClass ?? field?.DeclaringClass) is not { } owner || Compilation.ContainsGenericVar(owner)
            || method is not null && method.Context.MethodArgs.Any(Compilation.ContainsGenericVar)
            || (typed ? declaringToken?.Class != owner : owner.Context.TypeArgs.Length != 0))
        {
            Emit($"dn2cpp_throw_platform_not_supported(\"{api} needs the handle of a closed member loaded directly before the call\");");
            Push(StackKind.Ref, "Dn2CppObject*", "nullptr"); // unreachable; stack typing only
            return;
        }
        // A shared body has no one member to name, so each instantiation gets its own.
        TaintIfCanonical(owner, "member-token");
        string ownerInfo = TypeInfoExpr(TypeDesc.MakeClass(owner)) ?? "nullptr";
        string name = CppEmitter.CppUtf8Literal(method?.Name ?? field!.Name);
        if (field is not null)
        {
            Push(StackKind.Ref, "Dn2CppObject*",
                $"dn2cpp_field_from_token({ownerInfo}, {SRME.GetToken(field.Handle)}, {name})");
            return;
        }
        foreach (var arg in method!.Context.MethodArgs)
        {
            TaintIfCanonical(arg, "member-token");
            _c.NoteTypeIdentityClosure(arg, keepSeed: false);
        }
        Push(StackKind.Ref, "Dn2CppObject*", $"dn2cpp_method_from_token(&{_c.NoteDelegateIdentity(method, false)}, "
            + $"{name}, {method.Signature.ParameterTypes.Length})");
    }

    private bool TryEmitReflectionIntrinsic(string declType, string name, MethodSignature<TypeDesc> sig)
    {
        // Shared-body candidate: a typeof over a placeholder-bearing type rides the
        // stack as a poisoned (null) handle with its static token attached (see the
        // Ldtoken case). The folds that read only the token stay shareable; every other
        // reflection member would consume the poisoned runtime value, so it taints the
        // trial compile. The scan covers the args plus one deeper slot (a potential
        // receiver) — over-approximate, since a false hit only falls back to a
        // per-instantiation body.
        if (SharedTrial)
        {
            int probe = System.Math.Min(sig.ParameterTypes.Length + 1, StackDepth);
            for (int i = 1; i <= probe; i++)
            {
                if (Peek(i).TypeToken is not { } tk || !Compilation.ContainsCanonPlaceholder(tk))
                    continue;
                // A $CnAny token folds NOTHING (it stands for value and reference
                // arguments alike, so no static answer agrees across the group) and
                // taints nothing either: the Ldtoken case materialized a real
                // runtime-filled handle for it, so stripping the token routes every
                // member below to its runtime-read arm. A member with no runtime arm
                // falls through to the ordinary call path like any non-typeof Type
                // value would.
                if (Compilation.ContainsCanonAny(tk))
                {
                    // The shapes whose Ldtoken arm kept the poisoned null (no
                    // resolvable rgctx entry) must still taint — running a runtime
                    // arm on them would deref the null.
                    if (tk.Kind is TypeKind.MDArray or TypeKind.ByRef or TypeKind.Pointer)
                        ThrowSharedTaint("type-identity", $"{declType}.{name} on {tk}");
                    _stack[^i] = _stack[^i] with { TypeToken = null };
                    continue;
                }
                if (!IsPlaceholderAgnosticFold(name, Compilation.ContainsRefPlaceholder(tk)))
                    ThrowSharedTaint("type-identity", $"{declType}.{name} on {tk}");
            }
        }
        if (CoreIntrinsics.IsMemberInfoPropertyName(declType, name)
            && Comp.FindClassByFullName(declType) is { } memberInfo)
        {
            Comp.EnsureCompleted(memberInfo);
            foreach (var method in memberInfo.Methods)
            {
                if (method.Name != name || !CoreIntrinsics.MdMemberInfoProperty.Matches(method)) continue;
                string receiver = NewTemp("Dn2CppObject*");
                Emit($"{receiver} = dn2cpp_null_check<Dn2CppObject>({Cast(Pop(), "Dn2CppObject*")});");
                string native = name switch
                {
                    "get_Name" => "dn2cpp_memberinfo_name",
                    "get_DeclaringType" => "dn2cpp_memberinfo_declaring_type",
                    "get_ReflectedType" => "dn2cpp_memberinfo_reflected_type",
                    _ => "dn2cpp_memberinfo_member_type",
                };
                // These handles can be returned even when no managed System.Type layout is emitted.
                bool readsDeclaringType = name is "get_DeclaringType" or "get_ReflectedType";
                if (readsDeclaringType)
                    Comp.NoteDeclaringTypeRead();
                string result = readsDeclaringType ? "Dn2CppType*" : CppTypes.Of(sig.ReturnType);
                Push(CppTypes.KindOf(sig.ReturnType), result,
                    $"({receiver}->type->vtable == nullptr ? ({result}){native}({receiver}) : "
                    + $"(({result} (*)(Dn2CppObject*)){receiver}->type->vtable[{ClassSlotOperand(method)}])({receiver}))");
                return true;
            }
        }
        switch (declType, name)
        {
            case ("System.Reflection.MemberInfo" or "System.Reflection.MethodBase"
                    or "System.Reflection.MethodInfo" or "System.Reflection.ConstructorInfo"
                    or "System.Reflection.FieldInfo" or "System.Reflection.PropertyInfo" or "System.Reflection.EventInfo"
                    or "System.Reflection.ParameterInfo" or "System.Reflection.CustomAttributeData",
                "ToString") when sig.ParameterTypes.Length == 0:
            {
                var member = Pop();
                Push(StackKind.Ref, "Dn2CppString*",
                    $"dn2cpp_reflection_handle_tostring({Cast(member, "Dn2CppObject*")})");
                return true;
            }
            case ("System.Reflection.MethodBase", "GetMethodFromHandle"):
                EmitMemberFromHandle("MethodBase.GetMethodFromHandle", sig.ParameterTypes.Length > 1);
                return true;
            case ("System.Reflection.FieldInfo", "GetFieldFromHandle"):
                EmitMemberFromHandle("FieldInfo.GetFieldFromHandle", sig.ParameterTypes.Length > 1);
                return true;
            // The protected Type constructor only chains through MemberInfo to Object.
            // Managed Type subclasses own their fields and never allocate a native Type payload.
            case ("System.Type", ".ctor") when sig.Header.RawValue == 0x20 && sig.GenericParameterCount == 0
                && sig.ReturnType.IsVoid && sig.ParameterTypes.Length == 0:
                Pop();
                return true;
            // So do the constructors of the other reflection classes.
            case (_, ".ctor") when _c.RuntimeIL && CoreIntrinsics.IsReflectionClass(declType)
                && sig.ParameterTypes.Length == 0:
                Pop();
                return true;
            case ("System.Type", "GetTypeFromHandle") when sig.ParameterTypes.Length == 1:
            {
                var arg = Pop();
                string type = EmbeddedTypeObjectExpr(arg) ?? $"dn2cpp_get_type_from_handle({arg.Expr})";
                Push(StackKind.Ref, "Dn2CppType*", type, arg.TypeToken);
                _c.AddConservativeArraySearchType(arg.TypeToken);
                return true;
            }
            // Type.TypeHandle: the inverse of GetTypeFromHandle — a RuntimeTypeHandle
            // is modeled as the type-info pointer, which the runtime Type wraps
            // directly. The static type token rides along (like GetTypeFromHandle) so
            // a typeof(T).TypeHandle chain keeps the compile-time fold alive for
            // consumers like RuntimeHelpers.RunClassConstructor.
            case ("System.Type", "get_TypeHandle"):
            {
                var a = Pop();
                Push(StackKind.Ptr, "const Dn2CppTypeInfo*",
                    $"dn2cpp_type_require({Cast(a, "Dn2CppType*")})", a.TypeToken);
                return true;
            }
            // RuntimeTypeHandle is the type-info pointer itself; its CoreLib struct
            // fields are an implementation detail of CoreCLR, not emitted storage.
            case ("System.RuntimeTypeHandle", "get_Value") when sig.ParameterTypes.Length == 0:
            {
                string a = DerefReceiver("const Dn2CppTypeInfo*");
                Push(StackKind.I8, "intptr_t", $"(intptr_t)({a})");
                return true;
            }
            case ("System.RuntimeTypeHandle", "GetHashCode") when sig.ParameterTypes.Length == 0:
            {
                string a = DerefReceiver("const Dn2CppTypeInfo*");
                Push(StackKind.I4, "int32_t",
                    $"(int32_t)((uint64_t)({a}) ^ ((uint64_t)({a}) >> 32))");
                return true;
            }
            case ("System.RuntimeTypeHandle", "Equals") when sig.ParameterTypes is [{ } p]
                && p is { Kind: TypeKind.Class, Class.FullName: "System.RuntimeTypeHandle" }:
            {
                var b = Pop();
                string a = DerefReceiver("const Dn2CppTypeInfo*");
                Push(StackKind.I4, "int32_t",
                    $"(({a}) == ({Cast(b, "const Dn2CppTypeInfo*")}) ? 1 : 0)");
                return true;
            }
            case ("System.RuntimeTypeHandle", "Equals") when sig.ParameterTypes is [{ IsObject: true }]:
            {
                var b = Pop();
                string a = DerefReceiver("const Dn2CppTypeInfo*");
                string o = Cast(b, "Dn2CppObject*");
                Push(StackKind.I4, "int32_t", $"(({o}) != nullptr"
                    + $" && ({o})->type == &ti_System_RuntimeTypeHandle"
                    + $" && ({a}) == *((const Dn2CppTypeInfo**)dn2cpp_unbox({o}, &ti_System_RuntimeTypeHandle)) ? 1 : 0)");
                return true;
            }
            // Without COM, only an explicit true throwOnError turns a miss into an exception.
            case ("System.Type", "GetTypeFromCLSID") when sig.Header.RawValue == 0 && sig.GenericParameterCount == 0
                && sig.ReturnType.Class is { FullName: "System.Type", Module.AssemblyName: "System.Private.CoreLib" }
                && sig.ParameterTypes is [{ Class: { FullName: "System.Guid", Module.AssemblyName: "System.Private.CoreLib" } }, ..]
                && sig.ParameterTypes is [_] or [_, { IsString: true }]
                    or [_, { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }]
                    or [_, { IsString: true }, { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }]:
                if (sig.ParameterTypes[^1].Primitive == PrimitiveTypeCode.Boolean)
                    Emit($"if ({Top.Expr}) dn2cpp_throw_sr0(&dn2cpp_platform_not_supported_exception_type, DN2CPP_SR_COM_INTEROP);");
                for (int i = 0; i < sig.ParameterTypes.Length; i++)
                    Pop();
                Push(StackKind.Ref, "Dn2CppType*", "nullptr");
                return true;
            // Type.GetType(string): resolve a CLR FullName against the embedded type
            // name registry. The 1-arg form returns null when missing; the
            // (string, bool throwOnError) form raises TypeLoadException instead.
            // Every overload preserves the CLR's caller-before-CoreLib lookup order.
            case ("System.Type", "GetType") when sig.ParameterTypes is [{ } p0] && p0.IsString:
            {
                var n = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_type_get_by_name({Cast(n, "Dn2CppString*")}, 0, 0, \"{CppString(Module.AssemblyName)}\")");
                return true;
            }
            case ("System.Type", "GetType") when sig.ParameterTypes is [{ IsString: true },
                { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }]:
            {
                var throwOnError = Pop();
                var n = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_type_get_by_name({Cast(n, "Dn2CppString*")}, {Cast(throwOnError, "int32_t")}, 0, \"{CppString(Module.AssemblyName)}\")");
                return true;
            }
            case ("System.Type", "GetType") when sig.ParameterTypes is [{ IsString: true },
                { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean },
                { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }]:
            {
                var ignoreCase = Pop();
                var throwOnError = Pop();
                var n = Pop();
                Push(StackKind.Ref, "Dn2CppType*",
                    $"dn2cpp_type_get_by_name({Cast(n, "Dn2CppString*")}, {Cast(throwOnError, "int32_t")}, "
                    + $"{Cast(ignoreCase, "int32_t")}, \"{CppString(Module.AssemblyName)}\")");
                return true;
            }
            // obj.GetType: the runtime Type from the object header. A boxed value
            // carries its primitive type in the same header. The header read faults on
            // a null receiver whether the call is virtual or not: `call` reaches here
            // with the box of an empty Nullable<T>.
            case ("System.Object" or "System.Type", "GetType") when sig.ParameterTypes.Length == 0:
            {
                var o = Pop();
                // Through Cast, not a C cast: a headerless intrinsic receiver
                // (CultureInfo/NumberFormatInfo — the
                // const Dn2CppNumberFormatInfo* lowering) has no type header at
                // all, so reading ->type off the raw pointer is the misread the
                // wrap boundary exists to prevent. This IS the object boundary —
                // GetType is declared on System.Object — so the receiver takes
                // the same interned wrapper every other escape does, and the
                // handle it carries is the one typeof(CultureInfo) names.
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_get_type_from_handle({ReceiverHeader(o)}->type)");
                return true;
            }
            // typeof(T).IsValueType: when T is statically known (the type token
            // rides the stack from ldtoken) fold it to a compile-time constant —
            // the BCL leans on this to dead-eliminate whole branches (e.g.
            // Dictionary's reference-type comparer path for value-type keys). For a
            // runtime GetType value, read the VALUETYPE flag.
            case ("System.Type", "get_IsValueType"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", a.TypeToken is { } tk && Compilation.OpenGenericDefBacktickNameOf(tk) is null
                    ? (IsValueTypeStatic(tk) ? "1" : "0")
                    : $"dn2cpp_type_is_value_type(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            // IsClass = reference type (not a value type and not an interface).
            case ("System.Type", "get_IsClass"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", a.TypeToken is { } tk && Compilation.OpenGenericDefBacktickNameOf(tk) is null
                    ? ((!IsValueTypeStatic(tk) && !IsInterfaceStatic(tk)) ? "1" : "0")
                    : $"dn2cpp_type_is_class(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            // IsPrimitive = one of the 14 CLR primitives (not decimal/enum/struct,
            // and not void or TypedReference — see IsPrimitiveStatic for why the
            // exclusion list is four long and not two).
            case ("System.Type", "get_IsPrimitive"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", a.TypeToken is { } tk
                    ? (IsPrimitiveStatic(tk) ? "1" : "0")
                    : $"dn2cpp_type_is_primitive(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            // IsSealed = cannot be derived from: value types/enums/delegates/arrays/
            // sealed+static classes are sealed; object/interfaces/open/abstract
            // classes are not.
            case ("System.Type", "get_IsSealed"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", a.TypeToken is { } tk && Compilation.OpenGenericDefBacktickNameOf(tk) is null
                    ? (IsSealedStatic(tk) ? "1" : "0")
                    : $"dn2cpp_type_is_sealed(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            // Static tokens and reflected signature companions answer the same shape.
            case ("System.Type", "get_IsByRefLike"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", a.TypeToken is { } tk && Compilation.OpenGenericDefBacktickNameOf(tk) is null
                    ? (IsByRefLikeStatic(tk) ? "1" : "0")
                    : $"dn2cpp_type_is_by_ref_like(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "get_IsPointer"):
            {
                var a = Pop();
                // A placeholder-bearing token folds to 0 (no placeholder ever
                // stands for a pointer type) instead of consuming the poisoned
                // runtime handle a shared body carries for it.
                Push(StackKind.I4, "int32_t", a.TypeToken is { Kind: TypeKind.Pointer, IsFunctionPointer: false }
                    ? "1"
                    : a.TypeToken is { } pk && Compilation.ContainsCanonPlaceholder(pk)
                        ? "0"
                        : $"dn2cpp_type_is_pointer(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "get_IsByRef"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", a.TypeToken is { Kind: TypeKind.ByRef }
                    ? "1"
                    : a.TypeToken is { } bk && Compilation.ContainsCanonPlaceholder(bk)
                        ? "0"
                        : $"dn2cpp_type_is_by_ref(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            // Type.GetTypeCode(Type): the TypeCode of a type — its primitive code,
            // String/Decimal/DateTime/DBNull, an enum's UNDERLYING integer code, or
            // Object for anything else (IntPtr/UIntPtr, arrays, nullables, reference
            // and other struct types). The compile-time fold serves a static typeof;
            // the runtime helper covers a non-static Type value.
            case ("System.Type", "GetTypeCode"):
            {
                var a = Pop();
                string ct = CppTypes.Of(sig.ReturnType);
                // The one STATIC member in this family, so its null is an ARGUMENT and
                // not a receiver: real .NET answers TypeCode.Empty rather than throwing,
                // which is why this arm alone keeps the raw ->typeInfo read out of
                // dn2cpp_type_require. dn2cpp_type_get_type_code null-checks for it.
                Push(CppTypes.KindOf(sig.ReturnType), ct, a.TypeToken is { } tk
                    ? $"({ct}){TypeCodeStatic(tk)}"
                    : $"({ct})dn2cpp_type_get_type_code(dn2cpp_type_info_or_null({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "get_Assembly"):
            {
                var a = Pop();
                PushAssemblyReference(sig.ReturnType, $"dn2cpp_type_assembly_name({Cast(a, "Dn2CppType*")})");
                return true;
            }
            // Type.AssemblyQualifiedName: "FullName, <assembly display name>" —
            // round-trips through Type.GetType(string) (which strips the
            // assembly-qualified suffix against the embedded registry).
            case ("System.Type", "get_AssemblyQualifiedName"):
            {
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppString*",
                    $"dn2cpp_type_assembly_qualified_name({Cast(a, "Dn2CppType*")})");
                return true;
            }
            // MemberInfo-family equality: two reflected handles are equal when they
            // wrap the same metadata entry. The runtime interns handles per row
            // (matching real .NET's RuntimeType member cache, so reference identity
            // holds too); this helper's row comparison stays the semantic definition,
            // dispatching on the object header for MethodInfo/ConstructorInfo/
            // FieldInfo/PropertyInfo/Type alike.
            case ("System.Reflection.MemberInfo" or "System.Reflection.MethodBase"
                    or "System.Reflection.MethodInfo" or "System.Reflection.ConstructorInfo"
                    or "System.Reflection.FieldInfo" or "System.Reflection.PropertyInfo" or "System.Reflection.EventInfo",
                "op_Equality") when sig.ParameterTypes.Length == 2:
            {
                var b = Pop();
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_memberinfo_equals({Cast(a, "Dn2CppObject*")}, {Cast(b, "Dn2CppObject*")})");
                return true;
            }
            case ("System.Reflection.MemberInfo" or "System.Reflection.MethodBase"
                    or "System.Reflection.MethodInfo" or "System.Reflection.ConstructorInfo"
                    or "System.Reflection.FieldInfo" or "System.Reflection.PropertyInfo" or "System.Reflection.EventInfo",
                "op_Inequality") when sig.ParameterTypes.Length == 2:
            {
                var b = Pop();
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"(!dn2cpp_memberinfo_equals({Cast(a, "Dn2CppObject*")}, {Cast(b, "Dn2CppObject*")}))");
                return true;
            }
            // MemberInfo.IsCollectible: true only for members of a collectible
            // AssemblyLoadContext, which an AOT image never has.
            case ("System.Reflection.MemberInfo", "get_IsCollectible"):
                Pop();
                Push(StackKind.I4, "int32_t", "0");
                return true;
            // RuntimeHelpers.Box(ref byte, RuntimeTypeHandle): the handle
            // value is the type-info pointer (see the RuntimeTypeHandle mapping in
            // CppTypes) and it is a RUN-TIME value, so the payload width must be read
            // off it in the runtime — a fixed sizeof(int32_t) here would truncate a
            // long/ulong enum. The internal Box(MethodTable*, ref byte) declines.
            case ("System.Runtime.CompilerServices.RuntimeHelpers", "Box")
                when sig.ParameterTypes is [{ Kind: TypeKind.ByRef }, { Class.FullName: "System.RuntimeTypeHandle" }]:
            {
                var h = Pop();
                var r = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"dn2cpp_box_by_handle({h.Expr}, (const void*)({r.Expr}))");
                _c.NoteRuntimeHandleBox();
                return true;
            }
            // RuntimeHelpers.GetUninitializedObject(Type): allocate without running
            // a constructor (deserializer-style callers construct the object this
            // way and invoke the constructor separately).
            case ("System.Runtime.CompilerServices.RuntimeHelpers", "GetUninitializedObject")
                when sig.ParameterTypes.Length == 1:
            {
                var t = Pop();
                // The mapped-file wrapper supports zero-initialized allocation even
                // when no factory call exists to register its interface dispatch.
                _c.NoteIntrinsicInterfaces("System.IO.MemoryMappedFiles.MemoryMappedFile");
                _c.NoteIntrinsicInterfaces("System.IO.MemoryMappedFiles.MemoryMappedViewAccessor");
                if (_resultCast == 0 || !_c.CastRefusesLists(ResolveCastTarget(_resultCast)))
                    _c.NoteUninitializedList();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"dn2cpp_get_uninitialized_object({Cast(t, "Dn2CppType*")})");
                return true;
            }
            // Assembly.GetTypes(): the type-registry entries the assembly defines
            // (the AOT-preserved subset). Retagged to the declared Type[] identity —
            // reflection scans routinely LINQ over it.
            case ("System.Reflection.Assembly", "GetTypes") when sig.ParameterTypes.Length == 0:
            {
                var a = Pop();
                PushReflectionMemberArray(
                    $"dn2cpp_assembly_get_types({AssemblyNameOf(a)})", sig.ReturnType);
                return true;
            }
            case ("System.Reflection.Assembly", "GetEntryAssembly")
                when sig.ParameterTypes.Length == 0:
                PushAssemblyReference(sig.ReturnType,
                    $"\"{Comp.Reader.GetString(Comp.Reader.GetAssemblyDefinition().Name)}\"");
                return true;
            // Assembly.GetExecutingAssembly(): folded at transpile time to the
            // CALLING method's defining assembly — exactly the real semantics (the
            // executing method's module is known statically; no stack walk needed).
            // GetCallingAssembly() folds the same way (DECLARED DIVERGENCE: real .NET
            // walks one frame further to the caller's caller, which no static fold can
            // see; the reachable callers use it for "which app assembly am I in"
            // identity, where every candidate caller lives in the same assembly).
            case ("System.Reflection.Assembly", "GetExecutingAssembly" or "GetCallingAssembly")
                when sig.ParameterTypes.Length == 0:
                PushAssemblyReference(sig.ReturnType, $"\"{Module.AssemblyName}\"");
                return true;
            // Assembly.get_Location -> null. A native binary has no assembly file on
            // disk (DECLARED DIVERGENCE; real NativeAOT returns "" here).
            // AppContext.BaseDirectory does NOT come through this — it is intrinsified
            // onto the process image — so nothing turns this null into a directory to
            // probe.
            case ("System.Reflection.Assembly", "get_Location"):
                Pop(); // assembly
                Push(StackKind.Ref, "Dn2CppString*", "nullptr");
                return true;
            case ("System.Reflection.Assembly", "get_ImageRuntimeVersion") when sig.ParameterTypes.Length == 0:
            {
                // Cecil uses the metadata version when creating a module. Only
                // fold it when every possible receiver has the same value.
                string version = Comp.Reader.MetadataVersion;
                if (Comp.Modules.Any(m => m.Reader.MetadataVersion != version))
                    throw new NotSupportedException("Assembly.ImageRuntimeVersion requires a single metadata version across the image.");
                Emit($"if (!{AssemblyNameOf(Pop())}) dn2cpp_throw_null_reference();");
                Push(StackKind.Ref, "Dn2CppString*", _literals.GetOrAdd(version));
                return true;
            }
            // Assembly.GetCustomAttributes([attrType,] inherit) / IsDefined(attrType,
            // inherit): the assembly-registry attribute table of the receiver handle.
            // inherit is popped and ignored like the member forms (assemblies have no
            // attribute inheritance anyway).
            case ("System.Reflection.Assembly", "GetCustomAttributes")
                when sig.ParameterTypes.Length == 1:
            {
                Pop(); // inherit
                var asm = Pop();
                PushAttributeArray(
                    $"dn2cpp_assembly_get_custom_attributes({AssemblyNameOf(asm)}, nullptr)",
                    sig.ReturnType);
                return true;
            }
            case ("System.Reflection.Assembly", "GetCustomAttributes")
                when sig.ParameterTypes.Length == 2:
            {
                Pop(); // inherit
                var filter = Pop();
                var asm = Pop();
                PushAttributeArray(
                    $"dn2cpp_assembly_get_custom_attributes_typed({AssemblyNameOf(asm)}, {Cast(filter, "Dn2CppType*")})",
                    sig.ReturnType);
                return true;
            }
            case ("System.Reflection.Assembly", "IsDefined") when sig.ParameterTypes.Length == 2:
            {
                Pop(); // inherit
                var filter = Pop();
                var asm = Pop();
                Push(StackKind.I4, "int32_t",
                    $"dn2cpp_assembly_is_defined({AssemblyNameOf(asm)}, {Cast(filter, "Dn2CppType*")})");
                return true;
            }
            // Assembly.GetName([copiedName]) -> a real managed AssemblyName carrying
            // the registry identity: the display name is composed at runtime
            // ("Name, Version=…, Culture=…, PublicKeyToken=…") and parsed back
            // through the transpiled BCL AssemblyName(string) ctor — AssemblyName is
            // NOT intrinsic-mapped, so Name/Version/FullName/ToString all run the
            // real BCL IL. copiedName is popped and ignored (it only governs
            // shadow-copy paths that do not exist here).
            case ("System.Reflection.Assembly", "GetName") when sig.ParameterTypes.Length <= 1:
            {
                if (Comp.ReachManagedMethod("System.Reflection.AssemblyName", ".ctor",
                        ps => ps is [{ IsString: true }], allocates: true) is not { } anCtor)
                    return false;
                if (sig.ParameterTypes.Length == 1)
                    Pop(); // copiedName
                var asm = Pop();
                var anCls = anCtor.DeclaringClass;
                string dn = NewTemp("Dn2CppString*");
                Emit($"{dn} = dn2cpp_assembly_full_name({AssemblyNameOf(asm)});");
                string an = EmitAssemblyName(anCtor, dn);
                PushEntry(new StackEntry(an, StackKind.Ref, anCls.CppStructName + "*",
                    StaticType: TypeDesc.MakeClass(anCls)));
                return true;
            }
            // Assembly.FullName: the .NET display name composed from the assembly
            // registry's identity columns (version/culture/public-key token read
            // from the module metadata at emit time).
            case ("System.Reflection.Assembly", "get_FullName"):
            {
                var asm = Pop();
                Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_assembly_full_name({AssemblyNameOf(asm)})");
                return true;
            }
            // Assembly.GetType starts at the receiver's definitions and forwarders.
            case ("System.Reflection.Assembly", "GetType")
                when sig.ParameterTypes.Length is >= 1 and <= 3 && sig.ParameterTypes[0].IsString:
            {
                string ignoreCase = "0", throwOnError = "0";
                if (sig.ParameterTypes.Length == 3)
                    ignoreCase = Cast(Pop(), "int32_t");
                if (sig.ParameterTypes.Length >= 2)
                    throwOnError = Cast(Pop(), "int32_t");
                var n = Pop();
                var asm = Pop();
                Push(StackKind.Ref, "Dn2CppType*",
                    $"dn2cpp_assembly_get_type({AssemblyNameOf(asm)}, {Cast(n, "Dn2CppString*")}, {throwOnError}, {ignoreCase})");
                return true;
            }
            // Assembly.CreateInstance(name[, ignoreCase[, flags, binder, args, culture,
            // activationAttributes]]): the short forms bind Public | Instance (20) with no
            // arguments; culture is ignored as for Activator.CreateInstance.
            case ("System.Reflection.Assembly", "CreateInstance")
                when sig.ParameterTypes.Length is 1 or 2 or 7 && sig.ParameterTypes[0].IsString:
            {
                string flags = "20", binder = "nullptr", args = "nullptr", attrs = "nullptr", ignoreCase = "0";
                if (sig.ParameterTypes.Length == 7)
                {
                    attrs = Cast(Pop(), "Dn2CppArrayRef*");
                    Pop();
                    args = Cast(Pop(), "Dn2CppArrayRef*");
                    binder = Cast(Pop(), "Dn2CppObject*");
                    flags = Cast(Pop(), "int32_t");
                }
                if (sig.ParameterTypes.Length >= 2)
                    ignoreCase = Cast(Pop(), "int32_t");
                var n = Pop();
                var asm = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"dn2cpp_assembly_create_instance({AssemblyNameOf(asm)}, {Cast(n, "Dn2CppString*")}, {ignoreCase}, {flags}, {binder}, {args}, {attrs})");
                return true;
            }
            // Assembly.IsDynamic: true only for Reflection.Emit-built assemblies,
            // which exist only in an image with the runtime converter.
            case ("System.Reflection.Assembly", "get_IsDynamic"):
            {
                var asm = Pop();
                Push(StackKind.I4, "int32_t", Comp.RuntimeIL ? $"dn2cpp_assembly_is_dynamic({AssemblyNameOf(asm)})" : "0");
                return true;
            }
            // Each linked assembly has one manifest module.
            case ("System.Reflection.Assembly", "GetModules") when sig.ParameterTypes.Length <= 1:
            {
                if (sig.ParameterTypes.Length == 1)
                    Pop(); // getResourceModules — no resource modules exist
                var asm = Pop();
                // The signature is Module[], but the allocation is RuntimeModule[].
                const string runtimeModuleName = "System.Reflection.RuntimeModule";
                var runtimeModule = Comp.FindClassByFullName(runtimeModuleName) is { } cls
                    ? TypeDesc.MakeClass(cls)
                    : TypeDesc.MakeExternal(runtimeModuleName);
                PushReflectionMemberArray(
                    $"dn2cpp_assembly_get_modules({AssemblyNameOf(asm)})", TypeDesc.MakeSZArray(runtimeModule));
                Top = Top with { StaticType = sig.ReturnType };
                return true;
            }
            case ("System.Reflection.Assembly", "get_ManifestModule"):
            {
                var asm = Pop();
                PushAssemblyReference(sig.ReturnType, AssemblyNameOf(asm));
                return true;
            }
            // Assembly.Load(String) / LoadWithPartialName(String): NAME-based
            // resolution is a lookup over the linked-assembly registry, not a load —
            // every assembly the program can ever name is already statically linked
            // (the same registry Type.Assembly / GetEntryAssembly handles come from,
            // so the returned handle satisfies op_Equality and Assembly.GetType).
            // Misses match real .NET: Load throws FileNotFoundException, the obsolete
            // LoadWithPartialName returns null. Matching/divergence details at
            // dn2cpp_assembly_lookup_by_name.
            case ("System.Reflection.Assembly", "Load" or "LoadWithPartialName")
                when sig.ParameterTypes is [{ IsString: true }]:
            {
                var n = Pop();
                string call = name == "Load"
                    ? $"dn2cpp_assembly_load({Cast(n, "Dn2CppString*")}, \"assemblyName\")"
                    : $"dn2cpp_assembly_load_partial({Cast(n, "Dn2CppString*")})";
                PushAssemblyReference(sig.ReturnType, call);
                return true;
            }
            // The object, its missing simple name and its empty/blank simple
            // name have distinct faults. Other names use the linked registry.
            case ("System.Reflection.Assembly", "Load")
                when sig.ParameterTypes is [{ Kind: TypeKind.Class, Class.FullName: "System.Reflection.AssemblyName" }]:
            {
                if (Comp.ReachManagedMethod("System.Reflection.AssemblyName", "get_Name",
                        static ps => ps.Length == 0) is not { } getName
                    || Comp.ReachManagedMethod("System.Reflection.AssemblyName", "get_FullName",
                        static ps => ps.Length == 0) is not { } getFullName
                    || Comp.ReachManagedMethod("System.Reflection.AssemblyName", "Clone",
                        static ps => ps.Length == 0) is not { } cloneName
                    || Comp.ReachManagedMethod("System.Reflection.AssemblyName", "get_CultureName",
                        static ps => ps.Length == 0) is not { } getCultureName
                    || Comp.ReachManagedMethod("System.Reflection.AssemblyName", "set_CultureName",
                        static ps => ps is [{ IsString: true }]) is not { } setCultureName
                    || Comp.ReachManagedMethod("System.Reflection.AssemblyName", "GetPublicKeyToken",
                        static ps => ps.Length == 0) is not { } getToken
                    || Comp.ReachManagedMethod("System.Reflection.AssemblyName", "SetPublicKeyToken",
                        static ps => ps is [{ Kind: TypeKind.SZArray }]) is not { } setToken
                    || Comp.ReachManagedMethod("System.IO.FileNotFoundException", ".ctor",
                        static ps => ps is [{ IsString: true }, { IsString: true }], allocates: true) is not { } fileCtor)
                    return false;
                var an = Pop();
                var anCls = getName.DeclaringClass;
                string recv = NewTemp(anCls.CppStructName + "*");
                Emit($"{recv} = {Cast(an, anCls.CppStructName + "*")};");
                Emit($"if ({recv} == nullptr) dn2cpp_throw_argument_null_param(\"assemblyRef\");");
                string nm = NewTemp("Dn2CppString*");
                Emit($"{nm} = {DirectCall(getName, new List<string> { recv })};");
                Emit($"if ({nm} == nullptr) dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_STRING_ZERO_LENGTH);");
                Emit($"if (dn2cpp_str_is_null_or_whitespace({nm})) {{");
                string file = NewTemp("Dn2CppString*");
                Emit($"{file} = dn2cpp_string_literal(u\"<Unknown>\", 9);");
                Emit($"if ({nm}->length != 0) {{");
                // Binding diagnostics fill absent culture/token components without
                // mutating the caller's AssemblyName. Its formatter preserves order.
                string copy = NewTemp(anCls.CppStructName + "*");
                Emit($"{copy} = ({anCls.CppStructName}*){DirectCall(cloneName, new List<string> { recv })};");
                Emit($"if ({DirectCall(getCultureName, new List<string> { copy })} == nullptr) {{");
                Emit($"{DirectCall(setCultureName, new List<string> { copy, "dn2cpp_string_literal(u\"\", 0)" })};");
                Emit("}");
                Emit($"if ({DirectCall(getToken, new List<string> { copy })} == nullptr) {{");
                EmitNewarr(TypeDesc.MakePrimitive(PrimitiveTypeCode.Byte), "0");
                var token = Pop();
                Emit($"{DirectCall(setToken, new List<string> { copy, Cast(token, CppTypes.Of(setToken.Signature.ParameterTypes[0])) })};");
                Emit("}");
                Emit($"{file} = {DirectCall(getFullName, new List<string> { copy })};");
                Emit("}");
                var exCls = fileCtor.DeclaringClass;
                string ex = NewTemp(exCls.CppStructName + "*");
                Emit($"{ex} = ({exCls.CppStructName}*)dn2cpp_exception_new(&{exCls.CppTypeInfoName}, nullptr, nullptr);");
                Emit($"{DirectCall(fileCtor, new List<string> { ex, "dn2cpp_assembly_name_missing_message(" + file + ")", file })};");
                Emit($"dn2cpp_throw((Dn2CppObject*){ex});");
                Emit("}");
                PushAssemblyReference(sig.ReturnType, $"dn2cpp_assembly_load({nm}, \"assemblyRef\")");
                return true;
            }
            // Assembly loading from a file path or a raw IL image is the definitional
            // AOT cut: there is no loader and no file image (name-based Load /
            // LoadWithPartialName resolve against the linked registry above).
            // Catchable runtime PlatformNotSupportedException — loud, never wrong data.
            case ("System.Reflection.Assembly",
                "Load" or "LoadFile" or "LoadFrom" or "LoadWithPartialName"
                or "UnsafeLoadFrom" or "LoadModule" or "ReflectionOnlyLoad"
                or "ReflectionOnlyLoadFrom"):
            {
                for (int i = 0; i < sig.ParameterTypes.Length; i++)
                    Pop();
                if (name == "LoadModule")
                    Pop(); // instance receiver
                Emit($"dn2cpp_throw_platform_not_supported(\"Assembly.{name} is not available in AOT-compiled code (no assembly loading)\");");
                Push(StackKind.Ref, "Dn2CppObject*", "nullptr"); // unreachable; stack typing only
                return true;
            }
            // Assembly.GetManifestResourceNames(): the embedded resources' names in
            // metadata order, out of the assembly registry's resource table. Noting the
            // use is what makes the emitter carry the blobs at all (see
            // Compilation.ManifestResourcesUsed).
            case ("System.Reflection.Assembly", "GetManifestResourceNames")
                when sig.ParameterTypes.Length == 0:
            {
                Comp.NoteManifestResourceUse();
                var asm = Pop();
                PushReflectionMemberArray(
                    $"dn2cpp_assembly_get_manifest_resource_names({AssemblyNameOf(asm)})",
                    sig.ReturnType);
                return true;
            }
            // Assembly.GetManifestResourceStream(string) / (Type, string): the
            // resource's bytes wrapped in a READ-ONLY MemoryStream — real .NET hands
            // back an UnmanagedMemoryStream over the mapped image, whose body is
            // untranspilable (the SafeBuffer/Volatile subtree), and MemoryStream over a
            // copy is the same observable Stream: readable, seekable, not writable,
            // Length = the resource size. A missing resource is null, exactly as .NET.
            // The (Type, string) overload's namespace scoping happens in the runtime
            // helper, which is where the Type's namespace is available.
            case ("System.Reflection.Assembly", "GetManifestResourceStream")
                when sig.ParameterTypes.Length is 1 or 2 && sig.ParameterTypes[^1].IsString:
            {
                if (Comp.ReachManagedMethod("System.IO.MemoryStream", ".ctor",
                        static ps => ps is
                            [{ Kind: TypeKind.SZArray, Element.Primitive: PrimitiveTypeCode.Byte },
                             { Primitive: PrimitiveTypeCode.Boolean }],
                        allocates: true) is not { } msCtor)
                    return false;
                Comp.NoteManifestResourceUse();
                var resName = Pop();
                bool scoped = sig.ParameterTypes.Length == 2;
                string scope = scoped ? Cast(Pop(), "Dn2CppType*") : "nullptr";
                var asm = Pop();
                var byteElem = TypeDesc.MakePrimitive(PrimitiveTypeCode.Byte);
                Comp.NoteArrayElementType(byteElem); // emit ti_arr_Byte — GetType() is Byte[]
                string bytes = NewTemp("Dn2CppArrayN*");
                Emit($"{bytes} = dn2cpp_assembly_get_manifest_resource_bytes("
                    + $"{AssemblyNameOf(asm)}, {scope}, {(scoped ? "true" : "false")}, "
                    + $"{Cast(resName, "Dn2CppString*")}, "
                    + $"{PreciseArrayTypeInfoExpr(byteElem)});");
                var msCls = msCtor.DeclaringClass;
                string ms = NewTemp(msCls.CppStructName + "*");
                Emit($"{ms} = ({bytes} == nullptr) ? nullptr "
                    + $": ({msCls.CppStructName}*)dn2cpp_alloc(sizeof({msCls.CppStructName}));");
                Emit($"if ({ms} != nullptr) ((Dn2CppObject*){ms})->type = &{msCls.CppTypeInfoName};");
                Emit($"if ({ms} != nullptr) {DirectCall(msCtor, new List<string> { ms, bytes, "0" })};");
                PushEntry(new StackEntry(ms, StackKind.Ref, msCls.CppStructName + "*",
                    StaticType: TypeDesc.MakeClass(msCls)));
                return true;
            }
            // Assembly.GetManifestResourceInfo(string): a real managed
            // ManifestResourceInfo for an embedded resource — ReferencedAssembly and
            // FileName null, ResourceLocation Embedded|ContainedInManifestFile (5) — or
            // null when the resource is absent, matching real .NET. Assemblies here are
            // single-module and carry no linked resources, so the other two
            // ResourceLocation shapes cannot arise.
            case ("System.Reflection.Assembly", "GetManifestResourceInfo")
                when sig.ParameterTypes is [{ IsString: true }]:
            {
                if (Comp.ReachManagedMethod("System.Reflection.ManifestResourceInfo", ".ctor",
                        static ps => ps.Length == 3, allocates: true) is not { } infoCtor)
                    return false;
                Comp.NoteManifestResourceUse();
                var resName = Pop();
                var asm = Pop();
                string has = NewTemp("int32_t");
                Emit($"{has} = dn2cpp_assembly_has_manifest_resource("
                    + $"{AssemblyNameOf(asm)}, {Cast(resName, "Dn2CppString*")});");
                var infoCls = infoCtor.DeclaringClass;
                string info = NewTemp(infoCls.CppStructName + "*");
                Emit($"{info} = ({has} == 0) ? nullptr "
                    + $": ({infoCls.CppStructName}*)dn2cpp_alloc(sizeof({infoCls.CppStructName}));");
                Emit($"if ({info} != nullptr) ((Dn2CppObject*){info})->type = &{infoCls.CppTypeInfoName};");
                Emit($"if ({info} != nullptr) "
                    + $"{DirectCall(infoCtor, new List<string> { info, "nullptr", "nullptr", "5" })};");
                PushEntry(new StackEntry(info, StackKind.Ref, infoCls.CppStructName + "*",
                    StaticType: TypeDesc.MakeClass(infoCls)));
                return true;
            }
            // Every other manifest-resource shape has no model: the resource table is
            // keyed by assembly and carries embedded resources only. Loud and catchable
            // rather than a null, which in real .NET means "no such resource" and would
            // be a wrong answer. The three arms above are the whole surface —
            // `Assembly` declares exactly GetManifestResourceInfo(string),
            // GetManifestResourceNames(), GetManifestResourceStream(string) and
            // (Type, string), and `System.Reflection.Module` declares no resource API at
            // all on .NET Core — so this default guards a FUTURE overload, not a known
            // gap.
            case ("System.Reflection.Assembly",
                "GetManifestResourceStream" or "GetManifestResourceNames" or "GetManifestResourceInfo"):
            {
                for (int i = 0; i <= sig.ParameterTypes.Length; i++)
                    Pop(); // args + instance receiver
                Emit($"dn2cpp_throw_platform_not_supported(\"Assembly.{name}{SigArgs(sig)} is not modeled in AOT-compiled code (only an assembly's own embedded manifest resources are carried)\");");
                // Unreachable; stack typing only. The base object pointer avoids
                // naming the return type's opaque shell (t_System_IO_Stream),
                // which is never emitted for a body that only trips this cut.
                Push(StackKind.Ref, "Dn2CppObject*", "nullptr");
                return true;
            }
            case ("System.Type", "op_Equality") when sig.ParameterTypes.Length == 2:
            {
                var b = Pop();
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_type_equals({Cast(a, "Dn2CppType*")}, {Cast(b, "Dn2CppType*")})");
                return true;
            }
            case ("System.Type", "op_Inequality") when sig.ParameterTypes.Length == 2:
            {
                var b = Pop();
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"!dn2cpp_type_equals({Cast(a, "Dn2CppType*")}, {Cast(b, "Dn2CppType*")})");
                return true;
            }
            // MemberInfo.Name: shared by Type and FieldInfo, so the runtime helper
            // dispatches on the managed object header. Type.Name (if dispatched
            // directly on Type) is the simple name (after the last '.'), unlike
            // ToString/FullName.
            case ("System.Reflection.MemberInfo", "get_Name"):
            {
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_memberinfo_name({Cast(a, "Dn2CppObject*")})");
                return true;
            }
            case ("System.Type", "get_Name"):
            {
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_type_name(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            // MemberInfo.DeclaringType: the retained declaration owner.
            case ("System.Reflection.MemberInfo", "get_DeclaringType"):
            {
                Comp.NoteDeclaringTypeRead();
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_memberinfo_declaring_type({Cast(a, "Dn2CppObject*")})");
                return true;
            }
            // MemberInfo.ReflectedType: the type the member was obtained through,
            // stamped on the handle at mint time. One case serves every member kind
            // because the property is declared on MemberInfo alone (no MethodBase/
            // MethodInfo/FieldInfo/PropertyInfo redeclaration in the public surface),
            // so every call token names MemberInfo.
            case ("System.Reflection.MemberInfo", "get_ReflectedType"):
            {
                Comp.NoteDeclaringTypeRead();
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_memberinfo_reflected_type({Cast(a, "Dn2CppObject*")})");
                return true;
            }
            // Reflection field enumeration. Type.GetFields([flags]) -> FieldInfo[],
            // Type.GetField(name[, flags]) -> FieldInfo or null. The no-flags overloads use
            // the.NET default BindingFlags.Public | Instance | Static (= 28).
            case ("System.Type", "GetFields") when sig.ParameterTypes.Length == 0:
            {
                var t = Pop();
                PushReflectionMemberArray($"dn2cpp_type_get_fields({Cast(t, "Dn2CppType*")}, 28)", sig.ReturnType);
                return true;
            }
            case ("System.Type", "GetFields") when sig.ParameterTypes.Length == 1:
            {
                var flags = Pop();
                var t = Pop();
                PushReflectionMemberArray($"dn2cpp_type_get_fields({Cast(t, "Dn2CppType*")}, {Cast(flags, "int32_t")})", sig.ReturnType);
                return true;
            }
            // TypeInfo.DeclaredFields: this type's own field rows, every visibility,
            // instance and static (BindingFlags DeclaredOnly|Instance|Static|Public|
            // NonPublic = 62), surfaced as an IEnumerable<FieldInfo>-typed FieldInfo[]
            // (real .NET's RuntimeType answers an array too). Without this arm the
            // callvirt dispatches through dn2cpp_type_type's null vtable.
            case ("System.Reflection.TypeInfo", "get_DeclaredFields"):
            {
                var t = Pop();
                PushAttributeArray($"dn2cpp_type_get_fields({Cast(t, "Dn2CppType*")}, 62)", sig.ReturnType);
                return true;
            }
            case ("System.Reflection.TypeInfo", "get_DeclaredConstructors"):
            {
                var t = Pop();
                PushAttributeArray($"dn2cpp_type_get_constructors({Cast(t, "Dn2CppType*")}, 62)", sig.ReturnType);
                return true;
            }
            case ("System.Type", "GetField") when sig.ParameterTypes.Length == 1:
            {
                var n = Pop();
                var t = Pop();
                Push(StackKind.Ref, "Dn2CppObject*", $"((Dn2CppObject*)dn2cpp_type_get_field({Cast(t, "Dn2CppType*")}, {Cast(n, "Dn2CppString*")}, 28))");
                return true;
            }
            case ("System.Type", "GetField") when sig.ParameterTypes.Length == 2:
            {
                var flags = Pop();
                var n = Pop();
                var t = Pop();
                Push(StackKind.Ref, "Dn2CppObject*", $"((Dn2CppObject*)dn2cpp_type_get_field({Cast(t, "Dn2CppType*")}, {Cast(n, "Dn2CppString*")}, {Cast(flags, "int32_t")}))");
                return true;
            }
            case ("System.Reflection.FieldInfo", "get_FieldType"):
            {
                var f = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_fieldref_field_type((Dn2CppFieldRef*)({f.Expr}))");
                return true;
            }
            case ("System.Reflection.FieldInfo", "get_IsStatic"):
            {
                var f = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_fieldref_is_static((Dn2CppFieldRef*)({f.Expr}))");
                return true;
            }
            case ("System.Reflection.FieldInfo", "get_IsInitOnly"):
            {
                var f = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_fieldref_is_initonly((Dn2CppFieldRef*)({f.Expr}))");
                return true;
            }
            case ("System.Reflection.FieldInfo", "get_IsLiteral"):
            {
                var f = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_fieldref_is_literal((Dn2CppFieldRef*)({f.Expr}))");
                return true;
            }
            case ("System.Reflection.FieldInfo", "GetRawConstantValue") when sig.ParameterTypes.Length == 0:
            {
                var f = Pop();
                Push(StackKind.Ref, "Dn2CppObject*", $"dn2cpp_fieldref_get_raw_constant_value((Dn2CppFieldRef*)({f.Expr}))");
                return true;
            }
            case ("System.Reflection.FieldInfo", "get_IsPublic"):
            {
                var f = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_fieldref_is_public((Dn2CppFieldRef*)({f.Expr}))");
                return true;
            }
            case ("System.Reflection.FieldInfo", "GetValueDirect") when sig.Header.IsInstance
                && sig.ParameterTypes is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.TypedReference }]
                && sig.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object }:
            {
                Comp.NeedsDirectFieldAccess = true;
                var target = Pop();
                var f = Pop();
                Push(StackKind.Ref, "Dn2CppObject*", $"dn2cpp_fieldref_get_value_direct({Cast(f, "Dn2CppObject*")}, {target.Expr})");
                return true;
            }
            case ("System.Reflection.FieldInfo", "SetValueDirect") when sig.Header.IsInstance && sig.ReturnType.IsVoid
                && sig.ParameterTypes is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.TypedReference },
                    { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object }]:
            {
                Comp.NeedsDirectFieldAccess = true;
                var value = Pop();
                var target = Pop();
                var f = Pop();
                Emit($"dn2cpp_fieldref_set_value_direct({Cast(f, "Dn2CppObject*")}, {target.Expr}, {Cast(value, "Dn2CppObject*")});");
                return true;
            }
            // FieldInfo.GetValue(obj) / SetValue(obj, value): obj is the
            // instance (null for a static field); value types box on get / unbox on set.
            case ("System.Reflection.FieldInfo", "GetValue") when sig.ParameterTypes.Length == 1:
            {
                var obj = Pop();
                var f = Pop();
                Push(StackKind.Ref, "Dn2CppObject*", $"dn2cpp_fieldref_get_value((Dn2CppFieldRef*)({f.Expr}), {Cast(obj, "Dn2CppObject*")})");
                return true;
            }
            case ("System.Reflection.FieldInfo", "SetValue") when sig.ParameterTypes.Length == 2:
            {
                var value = Pop();
                var obj = Pop();
                var f = Pop();
                Emit($"dn2cpp_fieldref_set_value((Dn2CppFieldRef*)({f.Expr}), {Cast(obj, "Dn2CppObject*")}, {Cast(value, "Dn2CppObject*")});");
                return true;
            }
            // The abstract 5-arg SetValue(obj, value, BindingFlags, Binder,
            // CultureInfo): the extra arguments select invocation binding, which
            // dn2cpp does not model beyond the default — drop them and store like
            // the 2-arg form.
            case ("System.Reflection.FieldInfo", "SetValue") when sig.ParameterTypes.Length == 5:
            {
                Pop(); // culture
                Pop(); // binder (null in every supported caller)
                Pop(); // invokeAttr
                var value = Pop();
                var obj = Pop();
                var f = Pop();
                Emit($"dn2cpp_fieldref_set_value((Dn2CppFieldRef*)({f.Expr}), {Cast(obj, "Dn2CppObject*")}, {Cast(value, "Dn2CppObject*")});");
                return true;
            }
            // Reflection method enumeration. Type.GetMethods([flags]) ->
            // MethodInfo[], Type.GetMethod(name[, flags]) -> MethodInfo or null. The
            // no-flags overloads use the default BindingFlags.Public|Instance|Static (28).
            case ("System.Type", "GetMethods") when sig.ParameterTypes.Length == 0:
            {
                NoteValueTypeRows();
                var t = Pop();
                PushReflectionMemberArray($"dn2cpp_type_get_methods({Cast(t, "Dn2CppType*")}, 28)", sig.ReturnType);
                return true;
            }
            case ("System.Type", "GetMethods") when sig.ParameterTypes.Length == 1:
            {
                NoteValueTypeRows();
                var flags = Pop();
                var t = Pop();
                PushReflectionMemberArray($"dn2cpp_type_get_methods({Cast(t, "Dn2CppType*")}, {Cast(flags, "int32_t")})", sig.ReturnType);
                return true;
            }
            case ("System.Reflection.TypeInfo", "GetDeclaredMethods")
                when sig.ParameterTypes.Length == 1 && sig.ParameterTypes[0].IsString:
            {
                NoteValueTypeRows();
                var methodName = Pop();
                var t = Pop();
                TypeDesc methodInfo = sig.ReturnType is
                    { Kind: TypeKind.Class, Class.Context.TypeArgs: [{ } element] }
                    ? element : TypeDesc.MakeExternal("System.Reflection.MethodInfo");
                PushReflectionMemberArray(
                    $"dn2cpp_type_get_declared_methods({Cast(t, "Dn2CppType*")}, {Cast(methodName, "Dn2CppString*")})",
                    TypeDesc.MakeSZArray(methodInfo));
                return true;
            }
            // Type.GetMethod — the ENTIRE public overload surface. Every overload
            // is "name plus a subset of {int genericParameterCount, BindingFlags,
            // Binder, CallingConventions, Type[] types, ParameterModifier[]}", so
            // the arguments are classified by parameter type instead of
            // enumerating arities (see PopLookupArgs) and every overload over that
            // vocabulary maps onto the unified runtime lookup. Semantics cuts:
            // a non-null Binder throws a catchable PlatformNotSupportedException
            // at run time (Type.DefaultBinder is modeled as null, so the BCL's
            // null/DefaultBinder calls stay supported); ParameterModifier[] is
            // ignored (CoreCLR ignores it outside COM interop);
            // CallingConventions excludes methods only when it demands VarArgs,
            // which no transpiled method is (null result, matching real .NET).
            // Defaults mirror .NET: BindingFlags Public|Instance|Static (28).
            case ("System.Type", "GetMethod"):
            {
                if (PopLookupArgs(sig, "GetMethod") is not { } ma)
                    return false;
                NoteValueTypeRows();
                var t = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"((Dn2CppObject*)dn2cpp_type_get_method_full({Cast(t, "Dn2CppType*")}, {ma.Name}, {ma.GenericCount ?? "-1"}, {ma.Types ?? "nullptr"}, {ma.Flags ?? "28"}, {ma.CallConv ?? "0"}, {ma.Binder ?? "nullptr"}, {ma.Declared}))");
                return true;
            }
            case ("System.Reflection.MethodInfo", "get_ReturnType"):
            {
                var m = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_methodref_return_type((Dn2CppMethodRef*)({m.Expr}))");
                return true;
            }
            case ("System.Reflection.MethodBase", "get_ContainsGenericParameters"):
            {
                var m = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_methodref_contains_generic_parameters((Dn2CppMethodRef*)({m.Expr}))");
                return true;
            }
            // Lookup, enumeration and GetGenericMethodDefinition share the definition view.
            case ("System.Reflection.MethodBase" or "System.Reflection.MethodInfo",
                "get_IsGenericMethodDefinition"):
            {
                var m = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_methodref_is_generic_def((Dn2CppMethodRef*)({m.Expr}))");
                return true;
            }
            // MethodInfo.MakeGenericMethod(Type[]): in-image resolution against
            // the declaring type's compiled instantiation rows; a never-reached
            // instantiation throws the catchable PlatformNotSupportedException
            // (the AOT boundary, like MakeGenericType).
            case ("System.Reflection.MethodInfo", "MakeGenericMethod") when sig.ParameterTypes.Length == 1:
            {
                Comp.MakesGenericMethods = true;
                var types = Pop();
                var m = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"((Dn2CppObject*)dn2cpp_methodref_make_generic((Dn2CppMethodRef*)({m.Expr}), {Cast(types, "Dn2CppArrayRef*")}))");
                return true;
            }
            // MethodInfo.GetGenericMethodDefinition: the definition view over the
            // receiver's row (equality = definition token identity; MakeGenericMethod
            // on it re-resolves in-image).
            case ("System.Reflection.MethodInfo", "GetGenericMethodDefinition") when sig.ParameterTypes.Length == 0:
            {
                var m = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"((Dn2CppObject*)dn2cpp_methodref_get_generic_definition((Dn2CppMethodRef*)({m.Expr})))");
                return true;
            }
            // MethodBase.GetGenericArguments returns formal parameters for a definition
            // view and closed arguments for an instantiated method.
            case ("System.Reflection.MethodBase" or "System.Reflection.MethodInfo",
                "GetGenericArguments") when sig.ParameterTypes.Length == 0:
            {
                NoteValueTypeRows();
                var m = Pop();
                PushReflectionMemberArray(
                    $"dn2cpp_methodref_get_generic_arguments((Dn2CppMethodRef*)({m.Expr}))", sig.ReturnType);
                return true;
            }
            // MethodInfo.GetBaseDefinition: the shallowest base-chain ancestor
            // declaring the receiver's vtable slot; a non-virtual method is its
            // own base definition.
            case ("System.Reflection.MethodInfo", "GetBaseDefinition") when sig.ParameterTypes.Length == 0:
            {
                var m = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"((Dn2CppObject*)dn2cpp_methodref_get_base_definition((Dn2CppMethodRef*)({m.Expr})))");
                return true;
            }
            // MethodBase.CallingConvention: no transpiled method is ever VarArgs,
            // so Standard (| HasThis for instance methods) is exact.
            case ("System.Reflection.MethodBase", "get_CallingConvention"):
            {
                var m = Pop();
                Push(StackKind.I4, "int32_t",
                    $"(dn2cpp_methodref_is_static((Dn2CppMethodRef*)({m.Expr})) != 0 ? 0x1 : 0x21)");
                return true;
            }
            case ("System.Reflection.MethodBase" or "System.Reflection.MethodInfo"
                    or "System.Reflection.ConstructorInfo", "get_IsStatic"):
            {
                var m = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_methodref_is_static((Dn2CppMethodRef*)({m.Expr}))");
                return true;
            }
            case ("System.Reflection.MethodBase" or "System.Reflection.MethodInfo"
                    or "System.Reflection.ConstructorInfo", "get_IsSpecialName"):
            {
                var m = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_methodref_is_specialname((Dn2CppMethodRef*)({m.Expr}))");
                return true;
            }
            case ("System.Reflection.MethodBase" or "System.Reflection.MethodInfo"
                    or "System.Reflection.ConstructorInfo", "get_IsPublic"):
            {
                var m = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_methodref_is_public((Dn2CppMethodRef*)({m.Expr}))");
                return true;
            }
            case ("System.Reflection.MethodBase", "GetParameters"):
            {
                var m = Pop();
                PushReflectionMemberArray($"dn2cpp_methodref_get_parameters((Dn2CppMethodRef*)({m.Expr}))", sig.ReturnType);
                return true;
            }
            // MethodInfo.Invoke(object obj, object[] args): dispatch through the
            // method's invoker thunk. args is the boxed-argument object[] (null/empty for
            // a no-arg method); obj is the instance (null for static). Returns the boxed
            // result (null for void). The 5-arg binder overload is out of scope.
            case ("System.Reflection.MethodBase", "Invoke") when sig.ParameterTypes.Length == 2
                && sig.ParameterTypes[1].Kind == TypeKind.SZArray:
            {
                var args = Pop();
                var obj = Pop();
                var m = Pop();
                Push(StackKind.Ref, "Dn2CppObject*", $"dn2cpp_methodref_invoke((Dn2CppMethodRef*)({m.Expr}), {Cast(obj, "Dn2CppObject*")}, {Cast(args, "Dn2CppArrayRef*")})");
                return true;
            }
            case ("System.Reflection.MethodBase", "Invoke") when sig.ParameterTypes.Length == 5
                && sig.ParameterTypes[3].Kind == TypeKind.SZArray:
            {
                Pop(); // CultureInfo
                var args = Pop(); // object[]
                Pop(); // Binder
                var flags = Pop(); // BindingFlags
                var obj = Pop();
                var m = Pop();
                Push(StackKind.Ref, "Dn2CppObject*", $"dn2cpp_methodref_invoke((Dn2CppMethodRef*)({m.Expr}), {Cast(obj, "Dn2CppObject*")}, {Cast(args, "Dn2CppArrayRef*")}, {WrapsInvokeExceptions(flags)})");
                return true;
            }
            // MethodInfo.CreateDelegate(Type[, object target]): bind the methtab row
            // into a fresh delegate of the requested type via the emitted
            // reflection-bind registry (boxed-invoker dispatch; see
            // CppEmitter.EmitDelegateReflBinds). The 2-arg form is an explicit-target
            // overload, so it admits the null-bound closed-instance shape like real
            // .NET. The generic CreateDelegate<T> forms route through
            // TranslateGenericIntrinsic to the same binder.
            case ("System.Reflection.MethodInfo", "CreateDelegate") when sig.ParameterTypes.Length is 1 or 2:
            {
                Comp.NeedsReflectionDelegateBind = true;
                NoteValueTypeRows();
                string target = "nullptr";
                int closedForm = 0;
                if (sig.ParameterTypes.Length == 2)
                {
                    var t = Pop();
                    target = Cast(t, "Dn2CppObject*");
                    closedForm = 1;
                }
                var ty = Pop();
                var m = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"dn2cpp_delegate_create({Cast(ty, "Dn2CppType*")}, {target}, (Dn2CppMethodRef*)({m.Expr}), {closedForm}, 1)");
                return true;
            }
            // Reflection constructor enumeration + invocation. GetConstructors
            // ([flags]) -> ConstructorInfo[], GetConstructor(Type[][, flags]) -> the
            // matching ctor or null. The no-flags overloads use BindingFlags.Public |
            // Instance (= 20).
            case ("System.Type", "get_TypeInitializer") when sig.ParameterTypes.Length == 0:
            {
                var t = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"((Dn2CppObject*)dn2cpp_type_get_type_initializer({Cast(t, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "GetConstructors") when sig.ParameterTypes.Length == 0:
            {
                var t = Pop();
                PushReflectionMemberArray($"dn2cpp_type_get_constructors({Cast(t, "Dn2CppType*")}, 20)", sig.ReturnType);
                return true;
            }
            case ("System.Type", "GetConstructors") when sig.ParameterTypes.Length == 1:
            {
                var flags = Pop();
                var t = Pop();
                PushReflectionMemberArray($"dn2cpp_type_get_constructors({Cast(t, "Dn2CppType*")}, {Cast(flags, "int32_t")})", sig.ReturnType);
                return true;
            }
            // Type.GetConstructor — the ENTIRE public overload surface ("Type[]
            // types plus a subset of {BindingFlags, Binder, CallingConventions,
            // ParameterModifier[]}"), classified like GetMethod above with the
            // same Binder/modifiers/CallingConventions semantics cuts. Defaults
            // mirror .NET: BindingFlags Public|Instance (20).
            case ("System.Type", "GetConstructor"):
            {
                if (PopLookupArgs(sig, "GetConstructor") is not { } ca)
                    return false;
                var t = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"((Dn2CppObject*)dn2cpp_type_get_constructor_full({Cast(t, "Dn2CppType*")}, {ca.Types}, {ca.Flags ?? "20"}, {ca.CallConv ?? "0"}, {ca.Binder ?? "nullptr"}))");
                return true;
            }
            case ("System.Reflection.ConstructorInfo", "Invoke") when sig.ParameterTypes.Length == 1
                && sig.ParameterTypes[0].Kind == TypeKind.SZArray:
            {
                var args = Pop();
                var c = Pop();
                Push(StackKind.Ref, "Dn2CppObject*", $"dn2cpp_ctorref_invoke((Dn2CppMethodRef*)({c.Expr}), {Cast(args, "Dn2CppArrayRef*")})");
                return true;
            }
            case ("System.Reflection.ConstructorInfo", "Invoke") when sig.ParameterTypes.Length == 4
                && sig.ParameterTypes[2].Kind == TypeKind.SZArray:
            {
                Pop(); // CultureInfo
                var args = Pop(); // object[]
                Pop(); // Binder
                var flags = Pop(); // BindingFlags
                var c = Pop();
                Push(StackKind.Ref, "Dn2CppObject*", $"dn2cpp_ctorref_invoke((Dn2CppMethodRef*)({c.Expr}), {Cast(args, "Dn2CppArrayRef*")}, {WrapsInvokeExceptions(flags)})");
                return true;
            }
            // Non-generic Activator.CreateInstance(Type): invoke the type's
            // parameterless ctor (or zero-init a value type that has none). The generic
            // CreateInstance<T> is lowered in TranslateGenericIntrinsic.
            case ("System.Activator", "CreateInstance") when sig.ParameterTypes.Length == 1
                && sig.ParameterTypes[0].Kind != TypeKind.SZArray:
            {
                var t = Pop();
                Push(StackKind.Ref, "Dn2CppObject*", $"dn2cpp_activator_create_instance({Cast(t, "Dn2CppType*")})");
                return true;
            }
            // Activator.CreateInstance(Type, bool nonPublic): the parameterless
            // form with the visibility switch.
            case ("System.Activator", "CreateInstance") when sig.ParameterTypes.Length == 2
                && !sig.ParameterTypes[0].IsString
                && sig.ParameterTypes[1] is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }:
            {
                var np = Pop();
                var t = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"dn2cpp_activator_create_instance_nonpublic({Cast(t, "Dn2CppType*")}, {Cast(np, "int32_t")})");
                return true;
            }
            // Activator.CreateInstance(Type, params object[] args) — DefaultBinder
            // ctor resolution in the runtime (arity + boxed-arg admissibility +
            // most-specific disambiguation; MissingMethodException on no match).
            // The CreateInstance operation bit permits a parameter-count mismatch.
            case ("System.Activator", "CreateInstance") when sig.ParameterTypes.Length == 2
                && !sig.ParameterTypes[0].IsString
                && sig.ParameterTypes[1].Kind == TypeKind.SZArray:
            {
                var args = Pop();
                var t = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"dn2cpp_activator_create_instance_args({Cast(t, "Dn2CppType*")}, {Cast(args, "Dn2CppArrayRef*")}, 0x214, nullptr, nullptr)");
                return true;
            }
            // Activator.CreateInstance(Type, object[] args, object[]
            // activationAttributes): non-empty attributes throw the
            // PlatformNotSupportedException real .NET raises.
            case ("System.Activator", "CreateInstance") when sig.ParameterTypes.Length == 3
                && !sig.ParameterTypes[0].IsString
                && sig.ParameterTypes[1].Kind == TypeKind.SZArray
                && sig.ParameterTypes[2].Kind == TypeKind.SZArray:
            {
                var attrs = Pop();
                var args = Pop();
                var t = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"dn2cpp_activator_create_instance_args({Cast(t, "Dn2CppType*")}, {Cast(args, "Dn2CppArrayRef*")}, 0x214, nullptr, {Cast(attrs, "Dn2CppArrayRef*")})");
                return true;
            }
            // Activator.CreateInstance(Type, BindingFlags, Binder, object[],
            // CultureInfo[, object[] activationAttributes]): flags respected, a
            // non-null Binder is the AOT PNSE (the member-lookup posture), culture ignored
            // (the DefaultBinder's non-parse path never reads it).
            case ("System.Activator", "CreateInstance") when sig.ParameterTypes.Length is 5 or 6
                && !sig.ParameterTypes[0].IsString
                && sig.ParameterTypes[3].Kind == TypeKind.SZArray:
            {
                string actAttrs = sig.ParameterTypes.Length == 6 ? Cast(Pop(), "Dn2CppArrayRef*") : "nullptr";
                Pop(); // CultureInfo — ignored
                var args = Pop();
                var binder = Pop();
                var flags = Pop();
                var t = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"dn2cpp_activator_create_instance_args({Cast(t, "Dn2CppType*")}, {Cast(args, "Dn2CppArrayRef*")}, {Cast(flags, "int32_t")}, {Cast(binder, "Dn2CppObject*")}, {actAttrs})");
                return true;
            }
            case ("System.Type", "GetEvents") when sig.ParameterTypes.Length is 0 or 1:
            {
                string flags = sig.ParameterTypes.Length == 1 ? Cast(Pop(), "int32_t") : "28";
                var type = Pop();
                PushReflectionMemberArray($"dn2cpp_type_get_events({Cast(type, "Dn2CppType*")}, {flags})", sig.ReturnType);
                return true;
            }
            case ("System.Type", "GetEvent") when sig.ParameterTypes.Length is 1 or 2 && sig.ParameterTypes[0].IsString:
            {
                string flags = sig.ParameterTypes.Length == 2 ? Cast(Pop(), "int32_t") : "28";
                var eventName = Pop();
                var type = Pop();
                Push(StackKind.Ref, "Dn2CppObject*", $"((Dn2CppObject*)dn2cpp_type_get_event({Cast(type, "Dn2CppType*")}, {Cast(eventName, "Dn2CppString*")}, {flags}))");
                return true;
            }
            case ("System.Reflection.EventInfo", "GetAddMethod" or "GetRemoveMethod" or "GetRaiseMethod")
                when sig.ParameterTypes.Length is 0 or 1:
            case ("System.Reflection.EventInfo", "get_AddMethod" or "get_RemoveMethod" or "get_RaiseMethod"):
            {
                string nonPublic = name.StartsWith("get_", StringComparison.Ordinal) ? "1"
                    : sig.ParameterTypes.Length == 1 ? Cast(Pop(), "int32_t") : "0";
                var item = Pop();
                int accessor = name is "GetAddMethod" or "get_AddMethod" ? 0 : name is "GetRemoveMethod" or "get_RemoveMethod" ? 1 : 2;
                Push(StackKind.Ref, "Dn2CppObject*", $"((Dn2CppObject*)dn2cpp_eventref_accessor((Dn2CppEventRef*)({item.Expr}), {accessor}, {nonPublic}))");
                return true;
            }
            case ("System.Reflection.EventInfo", "GetOtherMethods") when sig.ParameterTypes.Length is 0 or 1:
            {
                string nonPublic = sig.ParameterTypes.Length == 1 ? Cast(Pop(), "int32_t") : "0";
                var item = Pop();
                PushReflectionMemberArray($"dn2cpp_eventref_other_methods((Dn2CppEventRef*)({item.Expr}), {nonPublic})", sig.ReturnType);
                return true;
            }
            case ("System.Reflection.EventInfo", "get_EventHandlerType"):
            {
                var item = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_eventref_handler_type((Dn2CppEventRef*)({item.Expr}))");
                return true;
            }
            case ("System.Reflection.EventInfo", "get_Attributes" or "get_IsSpecialName"):
            {
                var item = Pop();
                string attrs = $"dn2cpp_eventref_attributes((Dn2CppEventRef*)({item.Expr}))";
                string type = CppTypes.Of(sig.ReturnType);
                Push(CppTypes.KindOf(sig.ReturnType), type, name == "get_IsSpecialName" ? $"(int32_t)(({attrs} & 0x200) != 0)" : $"({type}){attrs}");
                return true;
            }
            case ("System.Reflection.EventInfo", "get_IsMulticast"):
            {
                var item = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_eventref_is_multicast((Dn2CppEventRef*)({item.Expr}))");
                return true;
            }
            case ("System.Reflection.EventInfo", "AddEventHandler" or "RemoveEventHandler") when sig.ParameterTypes.Length == 2:
            {
                var handler = Pop();
                var target = Pop();
                var item = Pop();
                Emit($"dn2cpp_eventref_handler((Dn2CppEventRef*)({item.Expr}), {Cast(target, "Dn2CppObject*")}, {Cast(handler, "Dn2CppObject*")}, {(name == "RemoveEventHandler" ? 1 : 0)});");
                return true;
            }
            // Reflection property enumeration + access. GetProperties([flags]) ->
            // PropertyInfo[], GetProperty(name[, flags]) -> the match or null. The no-flags
            // overloads use the default BindingFlags.Public|Instance|Static (= 28).
            case ("System.Type", "GetProperties") when sig.ParameterTypes.Length == 0:
            {
                var t = Pop();
                PushReflectionMemberArray($"dn2cpp_type_get_properties({Cast(t, "Dn2CppType*")}, 28)", sig.ReturnType);
                return true;
            }
            case ("System.Type", "GetProperties") when sig.ParameterTypes.Length == 1:
            {
                var flags = Pop();
                var t = Pop();
                PushReflectionMemberArray($"dn2cpp_type_get_properties({Cast(t, "Dn2CppType*")}, {Cast(flags, "int32_t")})", sig.ReturnType);
                return true;
            }
            // Type.GetProperty — the ENTIRE public overload surface ("name plus a
            // subset of {BindingFlags, Binder, Type returnType, Type[] types,
            // ParameterModifier[]}"), classified like GetMethod above with the
            // same Binder/modifiers semantics cuts. returnType filters on the
            // property type and types on the indexer parameter list (read off
            // the accessor rows), so overloaded indexers resolve exactly.
            // Defaults mirror .NET: BindingFlags Public|Instance|Static (28).
            case ("System.Type", "GetProperty"):
            {
                if (PopLookupArgs(sig, "GetProperty") is not { } pa)
                    return false;
                var t = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"((Dn2CppObject*)dn2cpp_type_get_property_full({Cast(t, "Dn2CppType*")}, {pa.Name}, {pa.Flags ?? "28"}, {pa.ReturnType ?? "nullptr"}, {pa.Types ?? "nullptr"}, {pa.Binder ?? "nullptr"}, {pa.Declared}))");
                return true;
            }
            // Type.GetMember(name[, MemberTypes][, BindingFlags]) — MemberInfo[]
            // of every matching method/ctor/property/field/nested type; `name`
            // supports the documented trailing-'*' prefix wildcard. GetMembers
            // ([flags]) is the match-everything form; GetDefaultMembers() the
            // [DefaultMember]-driven one (the name is stamped on the type-info
            // at emit time — the attribute itself is a framework attribute,
            // outside the reflected attribute tables). MemberTypes.All == 191.
            case ("System.Type", "GetMember") when sig.ParameterTypes.Length is 1 or 2 or 3
                && sig.ParameterTypes[0].IsString:
            {
                NoteValueTypeRows();
                string mflags = "28", memberTypes = "191";
                if (sig.ParameterTypes.Length == 3)
                {
                    mflags = Cast(Pop(), "int32_t");
                    memberTypes = Cast(Pop(), "int32_t");
                }
                else if (sig.ParameterTypes.Length == 2)
                {
                    mflags = Cast(Pop(), "int32_t");
                }
                var n = Pop();
                var t = Pop();
                PushReflectionMemberArray(
                    $"dn2cpp_type_get_member({Cast(t, "Dn2CppType*")}, {Cast(n, "Dn2CppString*")}, {memberTypes}, {mflags})",
                    sig.ReturnType);
                return true;
            }
            // Type.InvokeMember(name, flags, binder, target, args[, culture]) and the
            // (..., modifiers, culture, namedParameters) form share one runtime
            // binder. Culture and modifiers are evaluated and ignored, as the
            // DefaultBinder ignores them outside COM.
            case ("System.Type", "InvokeMember") when sig.ParameterTypes.Length is 5 or 6 or 8
                && sig.ParameterTypes[0].IsString:
            {
                NoteValueTypeRows();
                string named = "nullptr";
                if (sig.ParameterTypes.Length == 8)
                {
                    named = Cast(Pop(), "Dn2CppArrayRef*");
                    Pop(); // CultureInfo
                    Pop(); // ParameterModifier[]
                }
                else if (sig.ParameterTypes.Length == 6)
                {
                    Pop(); // CultureInfo
                }
                var args = Pop();
                var target = Pop();
                var binder = Pop();
                var flags = Pop();
                var n = Pop();
                var t = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"dn2cpp_type_invoke_member({Cast(t, "Dn2CppType*")}, {Cast(n, "Dn2CppString*")}, {Cast(flags, "int32_t")}, {Cast(binder, "Dn2CppObject*")}, {Cast(target, "Dn2CppObject*")}, {Cast(args, "Dn2CppArrayRef*")}, {named})");
                return true;
            }
            case ("System.Type", "GetMembers") when sig.ParameterTypes.Length is 0 or 1:
            {
                NoteValueTypeRows();
                string mflags = sig.ParameterTypes.Length == 1 ? Cast(Pop(), "int32_t") : "28";
                var t = Pop();
                PushReflectionMemberArray(
                    $"dn2cpp_type_get_members({Cast(t, "Dn2CppType*")}, {mflags})", sig.ReturnType);
                return true;
            }
            case ("System.Type", "GetDefaultMembers") when sig.ParameterTypes.Length == 0:
            {
                NoteValueTypeRows();
                var t = Pop();
                PushReflectionMemberArray(
                    $"dn2cpp_type_get_default_members({Cast(t, "Dn2CppType*")})", sig.ReturnType);
                return true;
            }
            // Type.GetMemberWithSameMetadataDefinitionAs(MemberInfo): matched by
            // (metadata token, defining assembly), so it crosses generic
            // instantiations; ArgumentException when this type has no match.
            case ("System.Type", "GetMemberWithSameMetadataDefinitionAs")
                when sig.ParameterTypes.Length == 1:
            {
                var mem = Pop();
                var t = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"dn2cpp_type_get_member_same_metadata({Cast(t, "Dn2CppType*")}, {Cast(mem, "Dn2CppObject*")})");
                return true;
            }
            case ("System.Reflection.PropertyInfo", "get_PropertyType"):
            {
                var p = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_propref_property_type((Dn2CppPropRef*)({p.Expr}))");
                return true;
            }
            case ("System.Reflection.PropertyInfo", "get_Attributes" or "get_IsSpecialName"):
            {
                var item = Pop();
                string attrs = $"dn2cpp_propref_attributes((Dn2CppPropRef*)({item.Expr}))";
                string type = CppTypes.Of(sig.ReturnType);
                Push(CppTypes.KindOf(sig.ReturnType), type, name == "get_IsSpecialName" ? $"(int32_t)(({attrs} & 0x200) != 0)" : $"({type}){attrs}");
                return true;
            }
            case ("System.Reflection.PropertyInfo", "get_CanRead"):
            {
                var p = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_propref_can_read((Dn2CppPropRef*)({p.Expr}))");
                return true;
            }
            case ("System.Reflection.PropertyInfo", "get_CanWrite"):
            {
                var p = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_propref_can_write((Dn2CppPropRef*)({p.Expr}))");
                return true;
            }
            // PropertyInfo.GetValue(obj) / SetValue(obj, value) — the non-indexed forms
            // (indexed properties are out of scope). GetValue boxes; SetValue unboxes via
            // the accessor invoker thunks.
            // GetGetMethod/GetSetMethod (+ the GetMethod/SetMethod properties,
            // which include non-public accessors): the accessor's reflected
            // MethodInfo, or null. The no-arg overloads pass nonPublic: false.
            case ("System.Reflection.PropertyInfo", "GetAccessors")
                when sig.ParameterTypes.Length is 0 or 1:
            {
                string nonPublic = sig.ParameterTypes.Length == 1 ? Cast(Pop(), "int32_t") : "0";
                var p = Pop();
                PushReflectionMemberArray($"dn2cpp_propref_get_accessors((Dn2CppPropRef*)({p.Expr}), {nonPublic})", sig.ReturnType);
                return true;
            }
            case ("System.Reflection.PropertyInfo", "GetGetMethod" or "GetSetMethod")
                when sig.ParameterTypes.Length is 0 or 1:
            {
                string nonPublic = sig.ParameterTypes.Length == 1 ? Cast(Pop(), "int32_t") : "0";
                var p = Pop();
                string setter = name == "GetSetMethod" ? "1" : "0";
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"((Dn2CppObject*)dn2cpp_propref_accessor((Dn2CppPropRef*)({p.Expr}), {setter}, {nonPublic}))");
                return true;
            }
            case ("System.Reflection.PropertyInfo", "get_GetMethod" or "get_SetMethod"):
            {
                var p = Pop();
                string setter = name == "get_SetMethod" ? "1" : "0";
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"((Dn2CppObject*)dn2cpp_propref_accessor((Dn2CppPropRef*)({p.Expr}), {setter}, 1))");
                return true;
            }
            case ("System.Reflection.PropertyInfo", "GetValue") when sig.ParameterTypes.Length == 1:
            {
                var obj = Pop();
                var p = Pop();
                Push(StackKind.Ref, "Dn2CppObject*", $"dn2cpp_propref_get_value((Dn2CppPropRef*)({p.Expr}), {Cast(obj, "Dn2CppObject*")})");
                return true;
            }
            case ("System.Reflection.PropertyInfo", "SetValue") when sig.ParameterTypes.Length == 2:
            {
                var value = Pop();
                var obj = Pop();
                var p = Pop();
                Emit($"dn2cpp_propref_set_value((Dn2CppPropRef*)({p.Expr}), {Cast(obj, "Dn2CppObject*")}, {Cast(value, "Dn2CppObject*")});");
                return true;
            }
            // Indexed properties. GetIndexParameters() reads the indexer
            // parameters off the accessor rows; the GetValue(obj, object[]
            // index) / SetValue(obj, value, object[] index) forms route the
            // indices (+ trailing value) through the accessor invoker. The
            // BindingFlags/Binder/CultureInfo forms fold onto the same helpers
            // (non-null Binder -> AOT PNSE at runtime; flags/culture are no-ops
            // on an already-resolved PropertyInfo, like real .NET).
            case ("System.Reflection.PropertyInfo", "GetIndexParameters") when sig.ParameterTypes.Length == 0:
            {
                var p = Pop();
                PushReflectionMemberArray($"dn2cpp_propref_get_index_parameters((Dn2CppPropRef*)({p.Expr}))", sig.ReturnType);
                return true;
            }
            case ("System.Reflection.PropertyInfo", "GetValue") when sig.ParameterTypes.Length == 2
                && sig.ParameterTypes[1].Kind == TypeKind.SZArray:
            {
                var index = Pop();
                var obj = Pop();
                var p = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"dn2cpp_propref_get_value_indexed((Dn2CppPropRef*)({p.Expr}), {Cast(obj, "Dn2CppObject*")}, {Cast(index, "Dn2CppArrayRef*")}, nullptr)");
                return true;
            }
            case ("System.Reflection.PropertyInfo", "SetValue") when sig.ParameterTypes.Length == 3
                && sig.ParameterTypes[2].Kind == TypeKind.SZArray:
            {
                var index = Pop();
                var value = Pop();
                var obj = Pop();
                var p = Pop();
                Emit($"dn2cpp_propref_set_value_indexed((Dn2CppPropRef*)({p.Expr}), {Cast(obj, "Dn2CppObject*")}, {Cast(value, "Dn2CppObject*")}, {Cast(index, "Dn2CppArrayRef*")}, nullptr);");
                return true;
            }
            // GetValue(obj, BindingFlags, Binder, object[] index, CultureInfo).
            case ("System.Reflection.PropertyInfo", "GetValue") when sig.ParameterTypes.Length == 5
                && sig.ParameterTypes[3].Kind == TypeKind.SZArray:
            {
                Pop(); // CultureInfo — ignored
                var index = Pop();
                var binder = Pop();
                // A resolved PropertyInfo no longer filters; only DoNotWrapExceptions is read.
                var flags = Pop();
                var obj = Pop();
                var p = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"dn2cpp_propref_get_value_indexed((Dn2CppPropRef*)({p.Expr}), {Cast(obj, "Dn2CppObject*")}, {Cast(index, "Dn2CppArrayRef*")}, {Cast(binder, "Dn2CppObject*")}, {WrapsInvokeExceptions(flags)})");
                return true;
            }
            // SetValue(obj, value, BindingFlags, Binder, object[] index, CultureInfo).
            case ("System.Reflection.PropertyInfo", "SetValue") when sig.ParameterTypes.Length == 6
                && sig.ParameterTypes[4].Kind == TypeKind.SZArray:
            {
                Pop(); // CultureInfo — ignored
                var index = Pop();
                var binder = Pop();
                var flags = Pop();
                var value = Pop();
                var obj = Pop();
                var p = Pop();
                Emit($"dn2cpp_propref_set_value_indexed((Dn2CppPropRef*)({p.Expr}), {Cast(obj, "Dn2CppObject*")}, {Cast(value, "Dn2CppObject*")}, {Cast(index, "Dn2CppArrayRef*")}, {Cast(binder, "Dn2CppObject*")}, {WrapsInvokeExceptions(flags)});");
                return true;
            }
            // ParameterInfo members: ParameterType / Position / Name.
            case ("System.Reflection.ParameterInfo", "get_ParameterType"):
            {
                var p = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_paramref_parameter_type((Dn2CppParamRef*)({p.Expr}))");
                return true;
            }
            case ("System.Reflection.ParameterInfo", "get_Position"):
            {
                var p = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_paramref_position((Dn2CppParamRef*)({p.Expr}))");
                return true;
            }
            case ("System.Reflection.ParameterInfo", "get_Name"):
            {
                var p = Pop();
                Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_paramref_name((Dn2CppParamRef*)({p.Expr}))");
                return true;
            }
            // IntrospectionExtensions.GetTypeInfo(Type): the identity — a
            // runtime Type handle IS the TypeInfo (real .NET's RuntimeType :
            // TypeInfo returns itself; the TypeDelegator wrap only applies to
            // custom IReflectableType implementations, which don't exist here).
            case ("System.Reflection.IntrospectionExtensions", "GetTypeInfo")
                when sig.ParameterTypes.Length == 1:
            {
                var t = Pop();
                Push(StackKind.Ref, "Dn2CppType*", Cast(t, "Dn2CppType*"));
                return true;
            }
            case ("System.Type", "GetTypeInfo" or "Clone") when sig.ParameterTypes.Length == 0:
            {
                var value = Pop();
                Push(StackKind.Ref, "Dn2CppType*", Cast(value, "Dn2CppType*"));
                return true;
            }
            // MethodInfo.ReturnParameter: a synthesized ParameterInfo over the
            // return type (Position -1, Name null), matching real .NET.
            case ("System.Reflection.MethodInfo", "get_ReturnParameter"):
            {
                var m = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"dn2cpp_methodref_return_parameter((Dn2CppMethodRef*)({m.Expr}))");
                return true;
            }
            case ("System.Type", "ToString"):
            {
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_type_tostring(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            // Reflection-lite scalar Type properties: runtime helpers reading
            // Dn2CppTypeInfo, so they answer via a runtime GetType too — not only the
            // static-fold path of typeof(T). get_IsValueType stays the static fold.
            case ("System.Type", "get_FullName"):
            {
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_type_fullname(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "get_Namespace"):
            {
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_type_namespace(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "get_IsEnum"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_type_is_enum(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            // Type.IsSZArray (single-rank array) and Type.IsNested — flag reads with
            // the same static-token fold the other Type properties use.
            case ("System.Type", "get_IsSZArray"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", a.TypeToken is { } sk
                    ? (sk.Kind == TypeKind.SZArray ? "1" : "0")
                    : $"dn2cpp_type_is_szarray(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "get_IsNested"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", a.TypeToken is { } nk && Compilation.OpenGenericDefBacktickNameOf(nk) is null
                    ? (IsNestedStatic(nk) ? "1" : "0")
                    : $"dn2cpp_type_is_nested(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "get_IsArray"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_type_is_array(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "get_IsInterface"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_type_is_interface(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "get_IsAbstract"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_type_is_abstract(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "get_BaseType"):
            {
                string arrayBase = ReflectionBaseTypeInfo("Array");
                string valueBase = ReflectionBaseTypeInfo("ValueType");
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_type_base_type({Cast(a, "Dn2CppType*")}, {arrayBase}, {valueBase})");
                return true;
            }
            // Type.GetElementType/GetArrayRank: read the per-element array
            // type-info's elementType/arrayRank, so a Type obtained via GetType("T[]")
            // reports its element type and rank.
            case ("System.Type", "GetElementType") when sig.ParameterTypes.Length == 0:
            {
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_type_get_element_type({Cast(a, "Dn2CppType*")})",
                    a.TypeToken is { Kind: TypeKind.SZArray or TypeKind.MDArray } arrayType
                        ? arrayType.Element : null);
                return true;
            }
            case ("System.Type", "GetArrayRank") when sig.ParameterTypes.Length == 0:
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_type_get_array_rank({Cast(a, "Dn2CppType*")})");
                return true;
            }
            case ("System.Type", "IsAssignableFrom") when sig.ParameterTypes.Length == 1:
            {
                var b = Pop();
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_type_is_assignable_from({Cast(a, "Dn2CppType*")}, {Cast(b, "Dn2CppType*")})");
                return true;
            }
            // Type.IsAssignableTo(other): the argument-swapped IsAssignableFrom, but it
            // gets its OWN helper rather than the swapped call — the swap exchanges the
            // receiver's null with the argument's, and those mean opposite things (NRE
            // vs. a plain false), so a shared helper's receiver guard would turn
            // `t.IsAssignableTo(null)` into a throw.
            case ("System.Type", "IsAssignableTo") when sig.ParameterTypes.Length == 1:
            {
                var b = Pop();
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_type_is_assignable_to({Cast(a, "Dn2CppType*")}, {Cast(b, "Dn2CppType*")})");
                return true;
            }
            case ("System.Type", "IsSubclassOf") when sig.ParameterTypes.Length == 1:
            {
                var c = Pop();
                var a = Pop();
                string valueBase = ReflectionBaseTypeInfo("ValueType");
                Push(StackKind.I4, "int32_t", $"dn2cpp_type_is_subclass_of({Cast(a, "Dn2CppType*")}, {Cast(c, "Dn2CppType*")}, {valueBase})");
                return true;
            }
            case ("System.Type", "IsInstanceOfType") when sig.ParameterTypes.Length == 1:
            {
                var obj = Pop();
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_type_is_instance_of_type({Cast(a, "Dn2CppType*")}, {Cast(obj, "Dn2CppObject*")})");
                return true;
            }
            // Generic reflection: flag/metadata reads on the type-info, so they work
            // through a runtime GetType too. IsConstructedGenericType is the
            // closed-instantiation predicate (genericArgCount > 0). Open definitions
            // and formal parameters have distinct flags and never represent instances.
            case ("System.Type", "get_IsGenericType"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_type_is_generic_type(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "get_IsConstructedGenericType"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_type_is_constructed_generic(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "get_IsGenericTypeDefinition"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_type_is_generic_type_definition(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "get_ContainsGenericParameters"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_type_contains_generic_parameters(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "GetGenericTypeDefinition") when sig.ParameterTypes.Length == 0:
            {
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_type_get_generic_type_definition({Cast(a, "Dn2CppType*")})");
                return true;
            }
            // GenericTypeArguments is GetGenericArguments restricted to closed
            // instantiations; open definitions are not modeled with type
            // parameters, so both read the same closed-argument table.
            case ("System.Type", "GetGenericArguments") when sig.ParameterTypes.Length == 0:
            case ("System.Type", "get_GenericTypeArguments"):
            {
                var a = Pop();
                // Through the member-array wrapper so the result carries the
                // precise Type[] type-info — BCL callers foreach it as
                // IEnumerable<Type>.
                PushReflectionMemberArray($"dn2cpp_type_get_generic_arguments({Cast(a, "Dn2CppType*")})", sig.ReturnType);
                _stack[^1] = _stack[^1] with { StaticType = sig.ReturnType };
                return true;
            }
            case ("System.Type", "MakeGenericType") when sig.ParameterTypes.Length == 1:
            {
                var args = Pop();
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_type_make_generic({Cast(a, "Dn2CppType*")}, {Cast(args, "Dn2CppArrayRef*")})");
                return true;
            }
            // Type.IsEquivalentTo: COM type equivalence never applies here, so it
            // reduces to type identity — and reflected Type objects are interned
            // per handle, so pointer equality is exact (null other compares false).
            case ("System.Type", "IsEquivalentTo") when sig.ParameterTypes.Length == 1:
            {
                var other = Pop();
                var self = Pop();
                Push(StackKind.I4, "int32_t",
                    $"(({Cast(self, "Dn2CppType*")}) == ({Cast(other, "Dn2CppType*")}) ? 1 : 0)");
                return true;
            }
            case ("System.Type", "get_DeclaringMethod"):
            {
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppMethodRef*", $"dn2cpp_type_generic_parameter_declaring_method(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "get_GenericParameterPosition"):
            {
                string handle = NewTemp("const Dn2CppTypeInfo*");
                Emit($"{handle} = dn2cpp_type_require({Cast(Pop(), "Dn2CppType*")});");
                EmitGenericParameterPosition(handle);
                return true;
            }
            case ("System.Type", "get_GenericParameterAttributes"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_type_generic_parameter_attributes(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "MakeByRefType" or "MakePointerType") when sig.ParameterTypes.Length == 0:
            {
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppType*",
                    $"dn2cpp_type_make_compound({Cast(a, "Dn2CppType*")}, {(name == "MakePointerType" ? 1 : 2)})");
                return true;
            }
            // Type/Enum reflection completion.
            case ("System.Type", "GetInterfaces") when sig.ParameterTypes.Length == 0:
            {
                var a = Pop();
                // Precise Type[] type-info, as for GetGenericArguments above.
                PushReflectionMemberArray($"dn2cpp_type_get_interfaces({Cast(a, "Dn2CppType*")})", sig.ReturnType);
                return true;
            }
            // Type.GetInterface(name[, ignoreCase]): single-interface lookup over the
            // same table GetInterfaces reads. ignoreCase is passed through, not
            // dropped — it is observable (it folds the simple-name part only, as .NET).
            case ("System.Type", "GetInterface") when sig.ParameterTypes.Length is 1 or 2:
            {
                string ignoreCase = "0";
                if (sig.ParameterTypes.Length == 2)
                    ignoreCase = Cast(Pop(), "int32_t");
                var n = Pop();
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppType*",
                    $"dn2cpp_type_get_interface({Cast(a, "Dn2CppType*")}, {Cast(n, "Dn2CppString*")}, {ignoreCase})");
                return true;
            }
            case ("System.Type", "GetEnumUnderlyingType") when sig.ParameterTypes.Length == 0:
            {
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_type_get_enum_underlying({Cast(a, "Dn2CppType*")})");
                return true;
            }
            case ("System.Type", "IsEnumDefined") when sig.Header.IsInstance
                && sig.ParameterTypes is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object }]:
            {
                var value = Pop();
                var type = Pop();
                Push(StackKind.I4, "int32_t",
                    $"dn2cpp_type_is_enum_defined({Cast(type, "Dn2CppType*")}, {Cast(value, "Dn2CppObject*")})");
                return true;
            }
            case ("System.Type", "GetEnumName") when sig.Header.IsInstance
                && sig.ParameterTypes is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object }]:
            {
                var value = Pop();
                var type = Pop();
                Push(StackKind.Ref, "Dn2CppString*",
                    $"dn2cpp_type_get_enum_name({Cast(type, "Dn2CppType*")}, {Cast(value, "Dn2CppObject*")})");
                return true;
            }
            case ("System.Type", "GetEnumNames") when sig.ParameterTypes.Length == 0:
            {
                var a = Pop();
                PushReflectionMemberArray(
                    $"dn2cpp_type_get_enum_names({Cast(a, "Dn2CppType*")})", sig.ReturnType);
                return true;
            }
            // Nested types use visibility and name flags, not instance/static filtering.
            case ("System.Type", "GetNestedTypes"):
            {
                var flags = sig.ParameterTypes.Length == 1 ? Pop().Expr : "16";
                var a = Pop();
                PushReflectionMemberArray(
                    $"dn2cpp_type_get_nested_types({Cast(a, "Dn2CppType*")}, {flags})", sig.ReturnType);
                return true;
            }
            case ("System.Type", "GetNestedType"):
            {
                var flags = sig.ParameterTypes.Length == 2 ? Pop().Expr : "16";
                var n = Pop();
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_type_get_nested_type({Cast(a, "Dn2CppType*")}, {Cast(n, "Dn2CppString*")}, {flags})");
                return true;
            }
            // Equals(Type) can consult the argument's UnderlyingSystemType.
            // Equals(object) on RuntimeType compares object identity.
            case ("System.Type", "Equals") when sig.ParameterTypes.Length == 1:
            {
                var other = Pop();
                var self = Pop();
                Emit($"dn2cpp_type_require({Cast(self, "Dn2CppType*")});");
                if (IsSystemTypeParam(sig.ParameterTypes[0]))
                    Emit($"dn2cpp_type_info_or_null({Cast(other, "Dn2CppType*")});");
                Push(StackKind.I4, "int32_t",
                    $"({Cast(self, "Dn2CppObject*")} == {Cast(other, "Dn2CppObject*")})");
                return true;
            }
            // Type.UnderlyingSystemType: identity — every runtime Type here IS the
            // runtime type (no reflection-only Type objects exist).
            case ("System.Type", "get_UnderlyingSystemType"):
            {
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppType*", Cast(a, "Dn2CppType*"), a.TypeToken);
                return true;
            }
            // Function pointers expose their return/parameters, not an element type.
            case ("System.Type", "get_HasElementType"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", a.TypeToken is { } hk
                    ? (!hk.IsFunctionPointer && hk.Kind is TypeKind.SZArray or TypeKind.MDArray or TypeKind.Pointer or TypeKind.ByRef ? "1" : "0")
                    : $"dn2cpp_type_has_element_type(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "GetRootElementType") when sig.ParameterTypes.Length == 0:
            {
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_type_get_root_element_type({Cast(a, "Dn2CppType*")})");
                return true;
            }
            // Type.FormatTypeName (internal; MethodBase.ToString's type rendering).
            case ("System.Type", "FormatTypeName") when sig.ParameterTypes.Length == 0:
            {
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_type_format_type_name({Cast(a, "Dn2CppType*")})");
                return true;
            }
            case ("System.Type", "get_IsFunctionPointer" or "get_IsUnmanagedFunctionPointer"):
            {
                var a = Pop();
                string helper = name == "get_IsFunctionPointer" ? "dn2cpp_type_is_function_pointer" : "dn2cpp_type_is_unmanaged_function_pointer";
                Push(StackKind.I4, "int32_t", $"{helper}(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "GetFunctionPointerReturnType") when sig.ParameterTypes.Length == 0:
            {
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_type_function_pointer_return({Cast(a, "Dn2CppType*")})");
                return true;
            }
            case ("System.Type", "GetFunctionPointerParameterTypes" or "GetFunctionPointerCallingConventions") when sig.ParameterTypes.Length == 0:
            {
                var a = Pop();
                string helper = name == "GetFunctionPointerParameterTypes" ? "dn2cpp_type_function_pointer_parameters" : "dn2cpp_type_function_pointer_conventions";
                PushReflectionMemberArray($"{helper}({Cast(a, "Dn2CppType*")})", sig.ReturnType);
                return true;
            }
            case ("System.Type", "get_IsCOMObject"):
            {
                Pop();
                Push(StackKind.I4, "int32_t", "0");
                return true;
            }
            // Type.MakeArrayType(): resolve the SZ-array Type against the AOT image;
            // an array type never statically instantiated throws NotSupportedException
            // (the same AOT boundary as MakeGenericType). The rank overload checks
            // invalid ranks and ByRef-like elements before the AOT boundary; even
            // rank 1 denotes T[*], not T[], and MD arrays have no reflected identity.
            case ("System.Type", "MakeArrayType") when sig.ParameterTypes.Length == 0:
            {
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_type_make_array_type({Cast(a, "Dn2CppType*")})");
                return true;
            }
            case ("System.Type", "MakeArrayType") when sig.ParameterTypes.Length == 1:
            {
                var rank = Pop();
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppType*",
                    $"dn2cpp_type_make_array_type_rank({Cast(a, "Dn2CppType*")}, {Cast(rank, "int32_t")})");
                return true;
            }
            case ("System.Type", "GetEnumValues") when sig.Header.IsInstance && sig.ParameterTypes.Length == 0:
            {
                Comp.NoteMdArrayUse(); // the image may have no type-info for the array
                var type = Pop();
                Push(StackKind.Ref, "Dn2CppObject*", $"dn2cpp_type_get_enum_values({Cast(type, "Dn2CppType*")})");
                return true;
            }
            case ("System.Type", "GetEnumValuesAsUnderlyingType") when sig.ParameterTypes.Length == 0:
            {
                Comp.NoteMdArrayUse();
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppObject*", $"dn2cpp_type_get_enum_values_as_underlying({Cast(a, "Dn2CppType*")})");
                return true;
            }
            // Type.FindInterfaces(TypeFilter, object): GetInterfaces() filtered
            // through the managed predicate delegate (invoked by the runtime helper).
            case ("System.Type", "FindInterfaces") when sig.ParameterTypes.Length == 2:
            {
                var criteria = Pop();
                var filter = Pop();
                var a = Pop();
                PushReflectionMemberArray(
                    $"dn2cpp_type_find_interfaces({Cast(a, "Dn2CppType*")}, {Cast(filter, "Dn2CppObject*")}, {Cast(criteria, "Dn2CppObject*")})",
                    sig.ReturnType);
                return true;
            }
            // Type.ImplementInterface (internal BCL helper behind TypeInfo.
            // IsAssignableFrom): interface-set membership over the dispatch tables.
            case ("System.Type", "ImplementInterface") when sig.ParameterTypes.Length == 1:
            {
                var itf = Pop();
                var a = Pop();
                Push(StackKind.I4, "int32_t",
                    $"dn2cpp_type_implement_interface({Cast(a, "Dn2CppType*")}, {Cast(itf, "Dn2CppType*")})");
                return true;
            }
            // Type.DefaultBinder: null. BCL callers on the reachable paths only
            // compare a caller-supplied binder against it (binder != Type.DefaultBinder
            // with a null binder), so a null singleton answers those exactly; no
            // binder-driven overload resolution is modeled.
            case ("System.Type", "get_DefaultBinder"):
                Push(StackKind.Ref, "Dn2CppObject*", "nullptr");
                return true;
            // Type.Attributes + the visibility family: the raw ECMA TypeAttributes
            // word stamped by the emitter (synthesized from flags for hand-written
            // runtime handles).
            case ("System.Type", "get_Attributes"):
            {
                var a = Pop();
                string ct = CppTypes.Of(sig.ReturnType);
                Push(CppTypes.KindOf(sig.ReturnType), ct,
                    $"({ct})dn2cpp_type_il_attrs(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "get_IsAutoLayout"):
            case ("System.Type", "get_IsLayoutSequential"):
            case ("System.Type", "get_IsExplicitLayout"):
            {
                var a = Pop();
                int layout = name switch
                {
                    "get_IsAutoLayout" => 0x00,
                    "get_IsLayoutSequential" => 0x08,
                    _ => 0x10,
                };
                Push(StackKind.I4, "int32_t",
                    $"((dn2cpp_type_il_attrs(dn2cpp_type_require({Cast(a, "Dn2CppType*")})) & 0x18) == 0x{layout:X2} ? 1 : 0)");
                return true;
            }
            case ("System.Type", "get_IsPublic"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_type_is_public(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "get_IsNotPublic"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_type_is_not_public(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "get_IsVisible"):
            case ("System.RuntimeTypeHandle", "IsVisible"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_type_is_visible(dn2cpp_type_require({Cast(a, "Dn2CppType*")}))");
                return true;
            }
            // Nested visibility predicates compare the ECMA visibility nibble.
            case ("System.Type", "get_IsNestedPublic"):
            case ("System.Type", "get_IsNestedPrivate"):
            case ("System.Type", "get_IsNestedFamily"):
            case ("System.Type", "get_IsNestedAssembly"):
            case ("System.Type", "get_IsNestedFamANDAssem"):
            case ("System.Type", "get_IsNestedFamORAssem"):
            {
                var a = Pop();
                int visibility = name switch
                {
                    "get_IsNestedPublic" => 2,
                    "get_IsNestedPrivate" => 3,
                    "get_IsNestedFamily" => 4,
                    "get_IsNestedAssembly" => 5,
                    "get_IsNestedFamANDAssem" => 6,
                    _ => 7,
                };
                Push(StackKind.I4, "int32_t", $"(int32_t)((dn2cpp_type_il_attrs(dn2cpp_type_require({Cast(a, "Dn2CppType*")})) & 7) == {visibility})");
                return true;
            }
            case ("System.Type", "get_IsTypeDefinition"):
            {
                var type = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_type_is_type_definition(dn2cpp_type_require({Cast(type, "Dn2CppType*")}))");
                return true;
            }
            case ("System.Type", "get_IsGenericParameter"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"((dn2cpp_type_require({Cast(a, "Dn2CppType*")})->flags & DN2CPP_TF_GENERICPARAM) != 0 ? 1 : 0)");
                return true;
            }
            case ("System.Type", "get_Module"):
            {
                var a = Pop();
                PushAssemblyReference(sig.ReturnType, $"dn2cpp_type_assembly_name({Cast(a, "Dn2CppType*")})");
                return true;
            }
            case ("System.Reflection.MemberInfo", "get_Module"):
            {
                var a = Pop();
                PushAssemblyReference(sig.ReturnType, $"dn2cpp_memberinfo_module({Cast(a, "Dn2CppObject*")})");
                return true;
            }
            case ("System.Reflection.Module", "get_Assembly"):
            {
                var m = Pop();
                PushAssemblyReference(sig.ReturnType, AssemblyNameOf(m));
                return true;
            }
            // Module.Name / ScopeName / ToString: the manifest module's file name
            // "<AssemblyName>.dll" (matching real .NET). FullyQualifiedName maps to
            // the same (DECLARED DIVERGENCE: real .NET reports the full on-disk path,
            // which a native binary does not have).
            case ("System.Reflection.Module",
                "get_Name" or "get_ScopeName" or "get_FullyQualifiedName" or "ToString"):
            {
                var m = Pop();
                Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_module_name({AssemblyNameOf(m)})");
                return true;
            }
            // Module.ModuleHandle / ResolveType(int, …): raw metadata-token
            // machinery (RuntimeTypeCache-shaped callers) an AOT image cannot
            // serve — the tokens stamped on our rows identify members, but there is
            // no token->row index. Catchable PlatformNotSupportedException, like
            // MethodBase.MethodHandle.
            case ("System.Reflection.Module", "get_ModuleHandle"):
            {
                Pop();
                Emit("dn2cpp_throw_platform_not_supported(\"Module.ModuleHandle is not available in AOT-compiled code\");");
                // Unreachable; stack typing only — but the value-struct dummy names
                // the ModuleHandle layout, so force its (fieldful) emission.
                if (sig.ReturnType is { Kind: TypeKind.Class, Class: { } mhCls })
                    Comp.NoteForceEmit(mhCls);
                string hct = CppTypes.Of(sig.ReturnType);
                Push(CppTypes.KindOf(sig.ReturnType), hct, $"{hct}{{}}");
                return true;
            }
            case ("System.Reflection.Module", "ResolveType" or "ResolveMethod" or "ResolveField"
                or "ResolveMember" or "ResolveString" or "ResolveSignature"):
            {
                for (int i = 0; i <= sig.ParameterTypes.Length; i++)
                    Pop(); // args + instance receiver
                Emit($"dn2cpp_throw_platform_not_supported(\"Module.{name} is not available in AOT-compiled code (no metadata-token index)\");");
                Push(StackKind.Ref, "Dn2CppObject*", "nullptr"); // unreachable; stack typing only
                return true;
            }
            // Module.ModuleVersionId: the on-disk metadata MVID is not recorded in
            // the AOT image, and its consumers are dynamic-codegen machinery anyway.
            case ("System.Reflection.Module", "get_ModuleVersionId"):
            {
                Pop();
                Emit("dn2cpp_throw_platform_not_supported(\"Module.ModuleVersionId is not available in AOT-compiled code (the metadata MVID is not recorded)\");");
                // Unreachable; stack typing only — the value-struct dummy names the
                // Guid layout, so force its (fieldful) emission.
                if (sig.ReturnType is { Kind: TypeKind.Class, Class: { } gCls })
                    Comp.NoteForceEmit(gCls);
                string gct = CppTypes.Of(sig.ReturnType);
                Push(CppTypes.KindOf(sig.ReturnType), gct, $"{gct}{{}}");
                return true;
            }
            // MemberInfo.CacheEquals (internal; behind MemberInfo.Equals): the same
            // wraps-the-same-metadata-entry equality as op_Equality.
            case ("System.Reflection.MemberInfo", "CacheEquals") when sig.ParameterTypes.Length == 1:
            {
                var b = Pop();
                var a = Pop();
                Push(StackKind.I4, "int32_t",
                    $"dn2cpp_memberinfo_equals({Cast(a, "Dn2CppObject*")}, {Cast(b, "Dn2CppObject*")})");
                return true;
            }
            // MemberInfo.MemberType/MetadataToken: header-dispatched (the receiver may
            // be any reflected handle). Constructors share the MethodRef representation,
            // discriminated by name in the runtime.
            case ("System.Reflection.MemberInfo" or "System.Type" or "System.Reflection.MethodBase"
                    or "System.Reflection.MethodInfo" or "System.Reflection.ConstructorInfo"
                    or "System.Reflection.FieldInfo" or "System.Reflection.PropertyInfo" or "System.Reflection.EventInfo",
                "get_MemberType"):
            {
                var a = Pop();
                string ct = CppTypes.Of(sig.ReturnType);
                Push(CppTypes.KindOf(sig.ReturnType), ct,
                    $"({ct})dn2cpp_memberinfo_member_type({Cast(a, "Dn2CppObject*")})");
                return true;
            }
            case ("System.Reflection.MemberInfo" or "System.Type" or "System.Reflection.MethodBase"
                    or "System.Reflection.MethodInfo" or "System.Reflection.ConstructorInfo"
                    or "System.Reflection.FieldInfo" or "System.Reflection.PropertyInfo" or "System.Reflection.EventInfo",
                "get_MetadataToken"):
            {
                var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_memberinfo_metadata_token({Cast(a, "Dn2CppObject*")})");
                return true;
            }
            // MethodBase attribute flags and misc, read from the raw ECMA words the
            // emitter stamps on every method/ctor row.
            case ("System.Reflection.MethodBase" or "System.Reflection.MethodInfo"
                    or "System.Reflection.ConstructorInfo", "get_Attributes"):
            {
                var m = Pop();
                string ct = CppTypes.Of(sig.ReturnType);
                Push(CppTypes.KindOf(sig.ReturnType), ct,
                    $"({ct})dn2cpp_methodref_attributes((Dn2CppMethodRef*)({m.Expr}))");
                return true;
            }
            case ("System.Reflection.MethodBase" or "System.Reflection.MethodInfo"
                    or "System.Reflection.ConstructorInfo",
                "get_MethodImplementationFlags" or "GetMethodImplementationFlags"):
            {
                var m = Pop();
                string ct = CppTypes.Of(sig.ReturnType);
                Push(CppTypes.KindOf(sig.ReturnType), ct,
                    $"({ct})dn2cpp_methodref_impl_flags((Dn2CppMethodRef*)({m.Expr}))");
                return true;
            }
            case ("System.Reflection.MethodBase" or "System.Reflection.MethodInfo"
                    or "System.Reflection.ConstructorInfo", "get_IsVirtual"):
            {
                var m = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_methodref_is_virtual((Dn2CppMethodRef*)({m.Expr}))");
                return true;
            }
            case ("System.Reflection.MethodBase" or "System.Reflection.MethodInfo"
                    or "System.Reflection.ConstructorInfo", "get_IsAbstract"):
            {
                var m = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_methodref_is_abstract((Dn2CppMethodRef*)({m.Expr}))");
                return true;
            }
            case ("System.Reflection.MethodBase" or "System.Reflection.MethodInfo"
                    or "System.Reflection.ConstructorInfo", "get_IsFinal"):
            {
                var m = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_methodref_is_final((Dn2CppMethodRef*)({m.Expr}))");
                return true;
            }
            case ("System.Reflection.MethodBase" or "System.Reflection.MethodInfo"
                    or "System.Reflection.ConstructorInfo",
                "get_IsPrivate" or "get_IsFamily" or "get_IsAssembly" or "get_IsFamilyOrAssembly"
                    or "get_IsFamilyAndAssembly" or "get_IsHideBySig"):
            {
                var m = Pop();
                Push(StackKind.I4, "int32_t",
                    AttributesTest($"dn2cpp_methodref_attributes((Dn2CppMethodRef*)({m.Expr}))", name));
                return true;
            }
            case ("System.Reflection.MethodBase" or "System.Reflection.MethodInfo"
                    or "System.Reflection.ConstructorInfo", "get_IsConstructor"):
            {
                var m = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_methodref_is_constructor((Dn2CppMethodRef*)({m.Expr}))");
                return true;
            }
            case ("System.Reflection.MethodBase" or "System.Reflection.MethodInfo"
                    or "System.Reflection.ConstructorInfo", "get_IsGenericMethod"):
            {
                var m = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_methodref_is_generic((Dn2CppMethodRef*)({m.Expr}))");
                return true;
            }
            // MethodBase.GetParameterTypes (internal): the parameter types as Type[].
            case ("System.Reflection.MethodBase" or "System.Reflection.MethodInfo"
                    or "System.Reflection.ConstructorInfo", "GetParameterTypes")
                when sig.ParameterTypes.Length == 0:
            {
                var m = Pop();
                PushReflectionMemberArray(
                    $"dn2cpp_methodref_get_parameter_types((Dn2CppMethodRef*)({m.Expr}))", sig.ReturnType);
                return true;
            }
            // MethodBase.GetParametersAsSpan (internal; the BCL invoker paths): a
            // ReadOnlySpan<ParameterInfo> over a freshly built handle array — the
            // {reference, length} span pair points at the array's element storage.
            case ("System.Reflection.MethodBase" or "System.Reflection.MethodInfo"
                    or "System.Reflection.ConstructorInfo", "GetParametersAsSpan")
                when sig.ParameterTypes.Length == 0:
            {
                var m = Pop();
                string arrT = NewTemp("Dn2CppArrayRef*");
                Emit($"{arrT} = dn2cpp_methodref_get_parameters((Dn2CppMethodRef*)({m.Expr}));");
                string ct = CppTypes.Of(sig.ReturnType);
                string est = sig.ReturnType is { Kind: TypeKind.Class, Class.Context.TypeArgs: [{ } pel] }
                    ? CppTypes.StorageOf(pel)
                    : "Dn2CppObject*";
                Push(StackKind.Struct, ct, $"{ct}{{ ({est}*)(void*)({arrT}->data), {arrT}->length }}");
                return true;
            }
            // MethodBase.MethodHandle: a RuntimeMethodHandle is CoreCLR's raw
            // function-description handle; the reachable BCL callers (CustomAttribute
            // filtering, RuntimeTypeCache) consume it through metadata machinery that
            // does not exist in an AOT image — a catchable runtime
            // PlatformNotSupportedException (loud, never wrong data).
            case ("System.Reflection.MethodBase" or "System.Reflection.MethodInfo"
                    or "System.Reflection.ConstructorInfo", "get_MethodHandle"):
            {
                Pop();
                Emit("dn2cpp_throw_platform_not_supported(\"MethodBase.MethodHandle is not available in AOT-compiled code\");");
                // Unreachable; stack typing only — the value-struct dummy names the
                // RuntimeMethodHandle layout, so force its (fieldful) emission.
                if (sig.ReturnType is { Kind: TypeKind.Class, Class: { } handleCls })
                    Comp.NoteForceEmit(handleCls);
                string ct = CppTypes.Of(sig.ReturnType);
                Push(CppTypes.KindOf(sig.ReturnType), ct, $"{ct}{{}}");
                return true;
            }
            // FieldInfo raw-word long-tail.
            case ("System.Reflection.FieldInfo", "get_Attributes"):
            {
                var f = Pop();
                string ct = CppTypes.Of(sig.ReturnType);
                Push(CppTypes.KindOf(sig.ReturnType), ct,
                    $"({ct})dn2cpp_fieldref_attributes((Dn2CppFieldRef*)({f.Expr}))");
                return true;
            }
            case ("System.Reflection.FieldInfo", "get_IsPrivate"):
            {
                var f = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_fieldref_is_private((Dn2CppFieldRef*)({f.Expr}))");
                return true;
            }
            case ("System.Reflection.FieldInfo", "get_IsFamily" or "get_IsAssembly" or "get_IsFamilyOrAssembly"
                or "get_IsFamilyAndAssembly" or "get_IsNotSerialized" or "get_IsPinvokeImpl"):
            {
                var f = Pop();
                Push(StackKind.I4, "int32_t",
                    AttributesTest($"dn2cpp_fieldref_attributes((Dn2CppFieldRef*)({f.Expr}))", name));
                return true;
            }
            case ("System.Reflection.FieldInfo", "get_IsSpecialName"):
            {
                var f = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_fieldref_is_specialname((Dn2CppFieldRef*)({f.Expr}))");
                return true;
            }
            case ("System.Type", "GetGenericParameterConstraints") when sig.ParameterTypes.Length == 0:
            {
                var type = Pop();
                Push(StackKind.Ref, "Dn2CppArrayRef*", $"dn2cpp_type_get_generic_parameter_constraints((Dn2CppType*)({type.Expr}))");
                return true;
            }
            // ParameterInfo long-tail: Member (the declaring MethodBase handle),
            // Attributes (raw ECMA word), IsOptional.
            case ("System.Reflection.ParameterInfo", "get_Member"):
            {
                var p = Pop();
                Push(StackKind.Ref, "Dn2CppObject*", $"dn2cpp_paramref_member((Dn2CppParamRef*)({p.Expr}))");
                return true;
            }
            case ("System.Reflection.ParameterInfo", "get_Attributes"):
            {
                var p = Pop();
                string ct = CppTypes.Of(sig.ReturnType);
                Push(CppTypes.KindOf(sig.ReturnType), ct,
                    $"({ct})dn2cpp_paramref_attributes((Dn2CppParamRef*)({p.Expr}))");
                return true;
            }
            case ("System.Reflection.ParameterInfo", "get_IsOptional"):
            {
                var p = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_paramref_is_optional((Dn2CppParamRef*)({p.Expr}))");
                return true;
            }
            case ("System.Reflection.ParameterInfo", "GetRequiredCustomModifiers" or "GetOptionalCustomModifiers")
                when sig.ParameterTypes.Length == 0:
            {
                var p = Pop();
                int required = name == "GetRequiredCustomModifiers" ? 1 : 0;
                PushReflectionMemberArray(
                    $"dn2cpp_paramref_custom_modifiers((Dn2CppParamRef*)({p.Expr}), {required})", sig.ReturnType);
                return true;
            }
            // ParameterInfo.IsOut / HasDefaultValue: the raw ECMA
            // ParameterAttributes word is on the row (Out = 0x2, HasDefault =
            // 0x1000), so both answer exactly.
            case ("System.Reflection.ParameterInfo", "get_IsOut"):
            {
                var p = Pop();
                Push(StackKind.I4, "int32_t",
                    $"((dn2cpp_paramref_attributes((Dn2CppParamRef*)({p.Expr})) & 0x2) != 0 ? 1 : 0)");
                return true;
            }
            case ("System.Reflection.ParameterInfo", "get_HasDefaultValue"):
            {
                var p = Pop();
                Push(StackKind.I4, "int32_t",
                    $"dn2cpp_paramref_has_default_value((Dn2CppParamRef*)({p.Expr}))");
                return true;
            }
            // Default factories serve Invoke; the raw and boxed getter APIs remain refused.
            case ("System.Reflection.ParameterInfo", "get_DefaultValue" or "get_RawDefaultValue"):
            {
                Pop();
                Emit("dn2cpp_throw_platform_not_supported(\"ParameterInfo.DefaultValue: the default-value constant is not recorded in the AOT image\");");
                Push(StackKind.Ref, "Dn2CppObject*", "((Dn2CppObject*)nullptr)"); // unreachable; stack typing only
                return true;
            }
            // MemberInfo.CustomAttributes / GetCustomAttributesData(): the element's
            // attribute rows as CustomAttributeData handles. One header-dispatched mechanism for
            // Type/field/method/ctor/property/parameter; Assembly has its own form.
            case ("System.Reflection.MemberInfo" or "System.Type" or "System.Reflection.MethodBase"
                    or "System.Reflection.MethodInfo" or "System.Reflection.ConstructorInfo"
                    or "System.Reflection.FieldInfo" or "System.Reflection.PropertyInfo" or "System.Reflection.EventInfo"
                    or "System.Reflection.ParameterInfo",
                "get_CustomAttributes" or "GetCustomAttributesData")
                when sig.ParameterTypes.Length == 0:
            {
                var mem = Pop();
                PushReflectionMemberArray(
                    $"dn2cpp_member_custom_attributes_data({Cast(mem, "Dn2CppObject*")})",
                    TypeDesc.MakeSZArray(CustomAttributeDataElem(sig.ReturnType)));
                return true;
            }
            case ("System.Reflection.Assembly", "get_CustomAttributes" or "GetCustomAttributesData")
                when sig.ParameterTypes.Length == 0:
            {
                var asm = Pop();
                PushReflectionMemberArray(
                    $"dn2cpp_assembly_custom_attributes_data({AssemblyNameOf(asm)})",
                    TypeDesc.MakeSZArray(CustomAttributeDataElem(sig.ReturnType)));
                return true;
            }
            case ("System.Reflection.CustomAttributeData", "get_AttributeType"):
            {
                var d = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_attrdata_attribute_type((Dn2CppAttrDataRef*)({d.Expr}))");
                return true;
            }
            case ("System.Reflection.CustomAttributeData", "get_ConstructorArguments" or "get_NamedArguments"):
            {
                Pop();
                string reason = name == "get_NamedArguments" ? "NamedArguments: named arguments are not recorded"
                    : "ConstructorArguments: the CoreLib typed-argument layout is unavailable";
                Emit($"dn2cpp_throw_platform_not_supported(\"CustomAttributeData.{reason}\");");
                Push(StackKind.Ref, "Dn2CppObject*", "nullptr"); // unreachable; stack typing only
                return true;
            }
            // RuntimeHelpers.GetRawData(object): ref byte to the object's payload
            // (the first byte past the header) — the boxed value's storage, matching
            // the CLR's RawData layout for the modeled representations.
            case ("System.Runtime.CompilerServices.RuntimeHelpers", "GetRawData")
                when sig.ParameterTypes.Length == 1:
            {
                var o = Pop();
                Push(StackKind.Ptr, "uint8_t*", $"(uint8_t*)((Dn2CppObject*)({o.Expr}) + 1)");
                return true;
            }
            // RuntimeHelpers.GetElementSize(Array): the element width in bytes. The real
            // body is an InternalCall into MethodTable::GetComponentSize; the helper reads
            // it off the array's own LAYOUT, so it answers for an MD array and for an
            // imprecise runtime handle alike. Reached from
            // Marshal.UnsafeAddrOfPinnedArrayElement.
            case ("System.Runtime.CompilerServices.RuntimeHelpers", "GetElementSize")
                when sig.ParameterTypes.Length == 1:
            {
                var arr = Pop();
                string es = CppTypes.Of(sig.ReturnType);
                Push(CppTypes.KindOf(sig.ReturnType), es,
                    $"({es})dn2cpp_array_element_size({Cast(arr, "Dn2CppObject*")})");
                return true;
            }
            // RuntimeHelpers.AllocateTypeAssociatedMemory(Type, int): zeroed,
            // GC-scanned, never-collected memory (type lifetime == process in AOT).
            case ("System.Runtime.CompilerServices.RuntimeHelpers", "AllocateTypeAssociatedMemory")
                when sig.ParameterTypes.Length == 2:
            {
                var size = Pop();
                var t = Pop();
                Push(StackKind.Ptr, "intptr_t",
                    $"(intptr_t)dn2cpp_alloc_type_associated({Cast(t, "Dn2CppType*")}, {Cast(size, "int32_t")})");
                return true;
            }
            default:
                return false;
        }
    }

    /// <summary>The CustomAttributeData element TypeDesc for a
    /// <c>get_CustomAttributes</c>/<c>GetCustomAttributesData</c> return type
    /// (IEnumerable&lt;CustomAttributeData&gt; / IList&lt;CustomAttributeData&gt;):
    /// the resolved generic argument when available, else the external name.</summary>
    private static TypeDesc CustomAttributeDataElem(TypeDesc ret) =>
        ret is { Kind: TypeKind.Class, Class.Context.TypeArgs: [{ } cad] }
            ? cad
            : TypeDesc.MakeExternal("System.Reflection.CustomAttributeData");

    /// <summary>The wrapExceptions argument for a BindingFlags invoke overload. The operand
    /// is parenthesized because a stack expression may be an unparenthesized <c>a | b</c>,
    /// which <c>&amp;</c> would otherwise bind first.</summary>
    private static string WrapsInvokeExceptions(StackEntry flags) =>
        $"((({flags.Expr}) & 0x02000000) == 0)";

    /// <summary>The classified+popped arguments of one Type.GetMethod /
    /// GetConstructor / GetProperty overload: each is a C++ expression, or null
    /// when the overload doesn't carry the argument (the emission substitutes the
    /// family default). ParameterModifier[] arguments are popped and dropped.</summary>
    private sealed class LookupArgs
    {
        public string Name = "nullptr";
        public string? GenericCount;
        public string? Flags;
        public string? Binder;
        public string? CallConv;
        public string? ReturnType;
        public string? Types;

        /// <summary>The DN2CPP_LOOKUP_* mask of the optional parameters the overload
        /// has, which the runtime validates before the lookup.</summary>
        public string Declared => (GenericCount, Types) switch
        {
            (null, null) => "0",
            (not null, null) => "DN2CPP_LOOKUP_ARITY",
            (null, not null) => "DN2CPP_LOOKUP_TYPES",
            _ => "DN2CPP_LOOKUP_ARITY | DN2CPP_LOOKUP_TYPES",
        };
    }

    private static string? LookupParamFullName(TypeDesc t) => t.Kind switch
    {
        TypeKind.Class => t.Class!.FullName,
        TypeKind.External => t.ExternalName,
        _ => null,
    };

    /// <summary>The <see cref="ReflectionApis.SlotOf"/> name of one lookup parameter, or ""
    /// outside the vocabulary. String and Int32 count only in their signature encodings,
    /// a vector only over a class or external element.</summary>
    private static string LookupParamTypeName(TypeDesc p)
    {
        if (p.IsString)
            return "System.String";
        if (p is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 })
            return "System.Int32";
        if (p is { Kind: TypeKind.SZArray, Element: { } el })
            return LookupParamFullName(el) is { } element ? element + "[]" : "";
        return LookupParamFullName(p) is { } name and not ("System.String" or "System.Int32") ? name : "";
    }

    /// <summary>Classifies a Type.Get{Method,Constructor,Property} overload through
    /// <see cref="ReflectionApis.Classify"/> — the case label already fixes it as a
    /// non-generic instance member of System.Type — and, when the whole signature fits
    /// the family's lookup vocabulary, pops the arguments into a <see cref="LookupArgs"/>
    /// (receiver left on the stack). Returns null — with the STACK UNTOUCHED — for an
    /// unrecognized overload, so the call site reports a normal gap instead of silently
    /// mis-binding.</summary>
    private LookupArgs? PopLookupArgs(MethodSignature<TypeDesc> sig, string member)
    {
        var ps = sig.ParameterTypes;
        var names = new string[ps.Length];
        for (int i = 0; i < ps.Length; i++)
            names[i] = LookupParamTypeName(ps[i]);
        if (ReflectionApis.Classify("System.Type", member, names, hasThis: true, methodArity: 0)
            is not { Recognized: true } api)
            return null;
        var a = new LookupArgs();
        for (int i = ps.Length - 1; i >= 0; i--)
        {
            var e = Pop();
            if (i == api.Name)
                a.Name = Cast(e, "Dn2CppString*");
            else if (i == api.Arity)
                a.GenericCount = Cast(e, "int32_t");
            else if (i == api.Flags)
                a.Flags = Cast(e, "int32_t");
            else if (i == api.Binder)
                a.Binder = Cast(e, "Dn2CppObject*");
            else if (i == api.CallConv)
                a.CallConv = Cast(e, "int32_t");
            else if (i == api.ReturnType)
                a.ReturnType = Cast(e, "Dn2CppType*");
            else if (i == api.Types)
                a.Types = Cast(e, "Dn2CppArrayRef*");
            // ParameterModifier[] is dropped: CoreCLR ignores it outside COM.
        }
        return a;
    }

    /// <summary>System.Diagnostics.StackTrace / StackFrame — the stack-trace model.
    /// Both are intrinsic types, so EVERY member reached lands here and an
    /// unmapped one throws loudly (no silent carve-out); the ctors are in
    /// <see cref="EmitStackDiagnosticNewobj"/>.
    ///
    /// The current-stack ctors materialize the live shadow stack's frame names under
    /// <c>--shadow-stack</c> (zero frames flag-off — there is no CLR stack walker in a
    /// native binary), and StackTrace(Exception) reuses the trace stamped at throw in
    /// every build. The degradation doctrine — a zero-frame trace names itself rather
    /// than answering "", the frame format is declared-divergent — is stated in
    /// docs/ARCHITECTURE.md §4-B; this table implements it.
    ///
    /// Not covered here, deliberately: Exception.StackTrace renders the trace stamped at
    /// throw and stays null for an UNTHROWN exception — EXACT. Environment.StackTrace
    /// needs no intrinsic either: its real getter is
    /// `new StackTrace(true).ToString(TraceFormat.Normal)`, which transpiles straight
    /// through this table.</summary>
    private bool TryEmitStackDiagnosticsIntrinsic(string declType, string name, MethodSignature<TypeDesc> sig)
    {
        var ps = sig.ParameterTypes;
        switch (declType, name)
        {
            // ---- System.Diagnostics.StackTrace ----
            case ("System.Diagnostics.StackTrace", "get_IsSupported") when ps.Length == 0:
            {
                Push(StackKind.I4, "int32_t", "1");
                return true;
            }
            case ("System.Diagnostics.StackTrace", "get_FrameCount") when ps.Length == 0:
            {
                string st = Cast(Pop(), "Dn2CppStackTrace*");
                Push(StackKind.I4, "int32_t", $"dn2cpp_stacktrace_frame_count({st})");
                return true;
            }
            case ("System.Diagnostics.StackTrace", "GetFrames") when ps.Length == 0:
            {
                string st = Cast(Pop(), "Dn2CppStackTrace*");
                // The array is already stamped with the precise StackFrame[] handle at
                // construction, so it flows into an IEnumerable<StackFrame> position (a
                // foreach over GetFrames()) with its element identity intact.
                var elemCls = Comp.FindClassByFullName("System.Diagnostics.StackFrame");
                var frames = new StackEntry($"dn2cpp_stacktrace_get_frames({st})",
                    StackKind.Ref, "Dn2CppArrayRef*",
                    StaticType: elemCls is null ? null : TypeDesc.MakeSZArray(TypeDesc.MakeClass(elemCls)));
                if (elemCls is not null)
                    Comp.NoteArrayEnumerableElement(TypeDesc.MakeClass(elemCls));
                PushEntry(frames);
                return true;
            }
            case ("System.Diagnostics.StackTrace", "GetFrame") when ps.Length == 1:
            {
                string idx = Cast(Pop(), "int32_t");
                string st = Cast(Pop(), "Dn2CppStackTrace*");
                // Null when out of range — real .NET's contract, and therefore the answer
                // GetFrame(0) gives on every zero-frame (degraded) trace here.
                Push(StackKind.Ref, "Dn2CppStackFrame*",
                    $"(Dn2CppStackFrame*)dn2cpp_stacktrace_get_frame({st}, {idx})");
                return true;
            }
            // ToString() and the internal ToString(TraceFormat) — the latter is what
            // Environment.StackTrace's getter calls. The format is dropped: the rendered
            // text is dn2cpp's declared-divergent frame format either way (every line
            // '\n'-terminated), so Normal / TrailingNewLine / NoResourceLookup coincide.
            case ("System.Diagnostics.StackTrace", "ToString") when ps.Length <= 1:
            {
                for (int i = 0; i < ps.Length; i++)
                    Pop();
                string st = Cast(Pop(), "Dn2CppObject*");
                Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_stacktrace_tostring({st})");
                return true;
            }
            // The internal void ToString(TraceFormat, StringBuilder): appends the same text.
            case ("System.Diagnostics.StackTrace", "ToString") when ps.Length == 2:
            {
                string sb = Cast(Pop(), "Dn2CppStringBuilder*");
                Pop(); // TraceFormat
                string st = Cast(Pop(), "Dn2CppObject*");
                Emit($"dn2cpp_sb_append_str({sb}, dn2cpp_stacktrace_tostring({st}));");
                return true;
            }

            // ---- System.Diagnostics.StackFrame ----
            // Every accessor is null-tolerant on the receiver: GetFrame(i) hands out null
            // on every degraded trace, so a null frame reports exactly what a degraded
            // frame would. See runtime/core/dn2cpp.h.
            //
            // GetMethod() stays null even for a frame materialized from a shadow-stack /
            // exception capture: a captured frame is a baked RENDERED STRING, and minting
            // a MethodBase from it would need a name→method-row lookup that lies three
            // ways:
            //   1. a canonical shared body's frame names its REPRESENTATIVE instantiation
            //      — the minted MethodBase could describe a method that never executed;
            //   2. the string carries no signature — overloads are ambiguous, and any
            //      pick is a plausible wrong answer;
            //   3. under reflection trimming the method tables are stripped, and the
            //      honesty rule there (a stripped type must throw, not answer empty)
            //      would turn every trace-formatting logger into a thrower.
            // On the CLR this never returns null, so callers do not check — which is why
            // the null must behave like the degraded frame's answer rather than trap; the
            // name itself stays reachable through ToString().
            case ("System.Diagnostics.StackFrame", "GetMethod") when ps.Length == 0:
            {
                Pop(); // receiver: deliberately unread — see above
                Push(StackKind.Ref, "Dn2CppObject*", "nullptr");
                return true;
            }
            case ("System.Diagnostics.StackFrame", "GetFileName") when ps.Length == 0:
            {
                string f = Cast(Pop(), "Dn2CppStackFrame*");
                Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_stackframe_file_name({f})");
                return true;
            }
            case ("System.Diagnostics.StackFrame", "GetFileLineNumber") when ps.Length == 0:
            {
                string f = Cast(Pop(), "Dn2CppStackFrame*");
                Push(StackKind.I4, "int32_t", $"dn2cpp_stackframe_line_number({f})");
                return true;
            }
            case ("System.Diagnostics.StackFrame", "GetFileColumnNumber") when ps.Length == 0:
            {
                string f = Cast(Pop(), "Dn2CppStackFrame*");
                Push(StackKind.I4, "int32_t", $"dn2cpp_stackframe_column_number({f})");
                return true;
            }
            // OFFSET_UNKNOWN (-1): what real .NET reports for a frame it has no IL/native
            // offset for, which is every frame here.
            case ("System.Diagnostics.StackFrame", "GetILOffset") when ps.Length == 0:
            case ("System.Diagnostics.StackFrame", "GetNativeOffset") when ps.Length == 0:
            {
                Pop();
                Push(StackKind.I4, "int32_t", "((int32_t)-1)");
                return true;
            }
            case ("System.Diagnostics.StackFrame", "ToString") when ps.Length == 0:
            {
                string f = Cast(Pop(), "Dn2CppObject*");
                Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_stackframe_tostring({f})");
                return true;
            }
        }
        return false;
    }

    /// <summary>Pushes an attribute-array expression (the array a
    /// <c>dn2cpp_*get_custom_attributes*</c> helper builds) retagged with the precise
    /// per-element type-info of the intercepted method's STATIC return — object[] for
    /// the MemberInfo forms, Attribute[] for the <c>System.Attribute</c> statics, the T
    /// of an <c>IEnumerable&lt;T&gt;</c>-returning extension — and that element's SZArray
    /// interface map wired, because callers funnel the result into non-generic LINQ
    /// (<c>.OfType&lt;T&gt;()</c>) or enumerate it at the static element typing
    /// (<c>Attribute[]</c> as <c>IEnumerable&lt;Attribute&gt;</c>) while the runtime
    /// helper allocates with the shared ref-array handle. The retag is CONDITIONAL on
    /// that shared handle: the typed-filter helpers stamp the filter's own attrType[]
    /// identity when the image carries it (matching .NET's runtime array type), and the
    /// static element must not overwrite the more precise one.</summary>
    private void PushAttributeArray(string expr, TypeDesc returnType)
    {
        TypeDesc elem = returnType switch
        {
            { Kind: TypeKind.SZArray, Element: { } e } => e,
            { Kind: TypeKind.Class, Class: { IsInterface: true } ic }
                when ic.Context.TypeArgs is [{ } arg] => arg,
            _ => TypeDesc.MakePrimitive(PrimitiveTypeCode.Object),
        };
        Comp.NoteArrayEnumerableElement(elem);
        string arrTmp = NewTemp("Dn2CppArrayRef*");
        Emit($"{arrTmp} = {expr};");
        Emit($"if (((Dn2CppObject*){arrTmp})->type == &dn2cpp_array_ref_type) ((Dn2CppObject*){arrTmp})->type = {PreciseArrayTypeInfoExpr(elem)};");
        Push(StackKind.Ref, "Dn2CppArrayRef*", arrTmp);
    }

    /// <summary>Shared-body candidate guard for the attribute funnels below: a typeof
    /// over a placeholder-bearing type rides the stack as a poisoned (null) handle with
    /// its static token attached (see the Ldtoken case), and every attribute member
    /// consumes the runtime VALUE — a canonical body baking the null filter would answer
    /// "no attributes" for every group member, since the typed helper reads a null Type
    /// as an absent type. The probe is the same over-approximate scan as
    /// <see cref="TryEmitReflectionIntrinsic"/>'s head — args plus one deeper slot — and
    /// is needed HERE because these funnels are keyed-chain arms: the fallback-probe head
    /// never runs for a call the keyed chain answers. No
    /// <see cref="IsPlaceholderAgnosticFold"/> exemption applies — none of these members
    /// fold to a token-only read.</summary>
    private void TaintPlaceholderAttrFilter(string declType, string name, MethodSignature<TypeDesc> sig)
    {
        if (!SharedTrial)
            return;
        int probe = System.Math.Min(sig.ParameterTypes.Length + 1, StackDepth);
        for (int i = 1; i <= probe; i++)
            if (Peek(i).TypeToken is { } tk && Compilation.ContainsCanonPlaceholder(tk))
                ThrowSharedTaint("type-identity", $"{declType}.{name} on {tk}");
    }

    /// <summary>Emits GetCustomAttributes / IsDefined. GetCustomAttributes(bool)
    /// returns all attributes; GetCustomAttributes(Type, bool) and IsDefined(Type, bool)
    /// filter to the given attribute type and honor method/type inheritance.</summary>
    private bool TryEmitCustomAttributeIntrinsic(string declType, string name, MethodSignature<TypeDesc> sig)
    {
        TaintPlaceholderAttrFilter(declType, name, sig);
        bool hasType = sig.ParameterTypes.Length == 2; // (Type, bool) vs (bool)
        if (name == "GetCustomAttributes")
        {
            string inherit = Pop().Expr;
            string filter = hasType ? Cast(Pop(), "Dn2CppType*") : "nullptr";
            var member = Pop();
            // A typed filter that folded to a null token means an absent (unreachable)
            // type -> no match; the no-type form keeps "all" semantics.
            string fn = hasType ? "dn2cpp_get_custom_attributes_typed" : "dn2cpp_get_custom_attributes";
            PushAttributeArray($"{fn}({Cast(member, "Dn2CppObject*")}, {filter}, {inherit})", sig.ReturnType);
            return true;
        }
        if (name == "IsDefined" && hasType)
        {
            string inherit = Pop().Expr;
            string filter = Cast(Pop(), "Dn2CppType*");
            var member = Pop();
            Push(StackKind.I4, "int32_t",
                $"dn2cpp_is_defined({Cast(member, "Dn2CppObject*")}, {filter}, {inherit})");
            return true;
        }
        return false;
    }

    /// <summary>The inherit value of a static reader, which also inherits through properties,
    /// events and parameters; an omitted flag is true.</summary>
    private string PopStaticAttributeInherit(bool hasFlag) =>
        hasFlag ? $"(({Pop().Expr}) != 0 ? DN2CPP_INHERIT_MEMBERS : 0)" : "DN2CPP_INHERIT_MEMBERS";

    /// <summary>Emits the <c>static</c> attribute getters where the reflected element is an
    /// explicit first parameter rather than the receiver: <c>System.Attribute</c>'s and
    /// <c>CustomAttributeExtensions</c>' <c>GetCustomAttribute</c>/<c>GetCustomAttributes</c>/
    /// <c>IsDefined</c> — the BCL targets the generic <c>GetCustomAttribute&lt;T&gt;</c> /
    /// <c>GetCustomAttributes&lt;T&gt;</c> extension methods lower to. Args are pushed
    /// element, [Type], [bool inherit]; omitted inheritance defaults to true.</summary>
    private bool TryEmitStaticAttributeIntrinsic(string declType, string name, MethodSignature<TypeDesc> sig)
    {
        TaintPlaceholderAttrFilter(declType, name, sig);
        var ps = sig.ParameterTypes;
        string inherit = PopStaticAttributeInherit(
            ps.Length > 0 && ps[^1] is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean });
        bool hasType = false;
        foreach (var p in ps)
            if (p.ToString() == "System.Type") { hasType = true; break; }
        string filter = hasType ? Cast(Pop(), "Dn2CppType*") : "nullptr";
        // Assembly attributes live in the registry under the defining assembly name.
        if (ps.Length > 0 && ps[0].ToString() == "System.Reflection.Assembly")
        {
            string asm = AssemblyNameOf(Pop());
            switch (name)
            {
                case "GetCustomAttribute":
                    Push(StackKind.Ref, "Dn2CppObject*", $"dn2cpp_assembly_get_custom_attribute({asm}, {filter})");
                    return true;
                case "GetCustomAttributes":
                    PushAttributeArray(hasType
                        ? $"dn2cpp_assembly_get_custom_attributes_typed({asm}, {filter})"
                        : $"dn2cpp_assembly_get_custom_attributes({asm}, nullptr)", sig.ReturnType);
                    return true;
                case "IsDefined":
                    Push(StackKind.I4, "int32_t", $"dn2cpp_assembly_is_defined({asm}, {filter})");
                    return true;
            }
            return false;
        }
        var elem = Cast(Pop(), "Dn2CppObject*");
        switch (name)
        {
            case "GetCustomAttribute":
                Push(StackKind.Ref, "Dn2CppObject*", $"dn2cpp_get_custom_attribute({elem}, {filter}, {inherit})");
                return true;
            case "GetCustomAttributes":
                PushAttributeArray(hasType
                    ? $"dn2cpp_get_custom_attributes_typed({elem}, {filter}, {inherit})"
                    : $"dn2cpp_get_custom_attributes({elem}, {filter}, {inherit})", sig.ReturnType);
                return true;
            case "IsDefined":
                Push(StackKind.I4, "int32_t", $"dn2cpp_is_defined({elem}, {filter}, {inherit})");
                return true;
        }
        return false;
    }
}
