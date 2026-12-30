namespace Dn2Cpp;

internal sealed partial class MethodCompiler
{
    /// <summary>Calls an instance member of a reflection class whose receiver may be a managed
    /// subclass (<see cref="Compilation.ManagedReflection"/>): a native handle, which has no
    /// vtable, keeps the runtime's answer, and any other receiver dispatches as ordinary IL.
    /// <paramref name="nativeLowering"/> replaces the member's name-keyed lowering where the
    /// token needs its own.</summary>
    private bool TryEmitManagedReflectionCall(MethodInfo callee, bool isCallvirt, Action? nativeLowering = null)
    {
        if (!_c.ManagedReflection)
            return false;
        if (Compilation.IsManagedTypeQuery(callee))
            return TryEmitManagedTypeQuery(callee);
        if (callee.IsStatic && _c.IsManagedReflectionBody(callee))
        {
            EmitManagedCall(callee, isCallvirt);
            return true;
        }
        if (callee.IsStatic || callee.Name == ".ctor" || !CoreIntrinsics.IsReflectionClass(callee.DeclaringClass.FullName))
            return false;
        callee.EnsureSignature();
        // These rows dispatch a managed receiver themselves.
        if (CoreIntrinsics.CompilesOwnIl(callee) || CoreIntrinsics.MdMemberInfoProperty.Matches(callee)
            || CoreIntrinsics.MdTypeAttributeFlags.Matches(callee))
            return false;
        bool slot = callee.IsVirtual && isCallvirt;
        var ps = callee.Signature.ParameterTypes;
        // A typeof receiver is a native handle, and its lowering can fold the token.
        if (Peek(ps.Length + 1).TypeToken is not null
            && (!TakesManagedTypeArgument(callee) || Peek(ps.Length).TypeToken is not null)
            && CoreIntrinsics.NativeReflectionAnswerOf(callee.DeclaringClass.FullName, callee.Name, out _)
                is NativeReflectionAnswer.Unsupported or NativeReflectionAnswer.ObjectMember)
            return false;

        foreach (var arg in callee.Context.MethodArgs)
            TaintIfCanonical(arg, "real-body");

        var entries = new StackEntry[ps.Length + 1];
        for (int i = ps.Length; i >= 0; i--)
            entries[i] = Pop();
        TaintPoisonedTypeEscape(entries[0]);
        var returnType = callee.Signature.ReturnType;
        string resultType = returnType.IsVoid ? "void" : CppTypes.Of(returnType);
        string? result = returnType.IsVoid ? null : NewTemp(resultType);
        string receiver = NewTemp("Dn2CppObject*");
        Emit($"{receiver} = dn2cpp_null_check<Dn2CppObject>({Cast(entries[0], "Dn2CppObject*")});");
        string ownerType = ReceiverCppType(callee.DeclaringClass);

        void Store(string value) => Emit(result is null ? $"    {value};" : $"    {result} = ({resultType}){value};");

        List<string> Args()
        {
            var args = new List<string> { $"({ownerType}){receiver}" };
            for (int i = 0; i < ps.Length; i++)
                args.Add(CoerceTo(entries[i + 1], ps[i], CppTypes.Of(ps[i])));
            return args;
        }

        void StoreManagedBody() => Store(DirectCall(callee, Args(), ReceiverFact.NonNull));

        // `base.X` in a managed subclass runs the member's own body.
        if (callee.IsVirtual && !isCallvirt)
        {
            StoreManagedBody();
            PushReflectionResult(returnType, resultType, result);
            return true;
        }
        if (TakesManagedTypeArgument(callee))
        {
            EmitManagedTypeArgument(callee, receiver, entries[1], Store);
            Emit("else");
        }
        Emit($"if ({receiver}->type->vtable == nullptr)");
        Emit("{");
        entries[0] = entries[0] with { Expr = receiver, CppType = "Dn2CppObject*" };
        if (!TryEmitNativeReflectionAnswer(callee, entries, nativeLowering, Store))
            StoreManagedBody();
        Emit("}");
        Emit("else");
        Emit("{");
        if (slot)
            Store(ReflectionSlotCall(callee, receiver, Args()));
        else
            StoreManagedBody();
        Emit("}");
        PushReflectionResult(returnType, resultType, result);
        return true;
    }

    /// <summary>The entry of a reflection member's own IL for a native handle, which a bound
    /// address or a reflected invocation can pass: it leaves with the answer a call gets.</summary>
    private void EmitNativeReflectionEntry()
    {
        var entries = new StackEntry[_args.Count];
        for (int i = 0; i < entries.Length; i++)
            entries[i] = new StackEntry(_args[i].Name, _args[i].Kind, _args[i].CppType, StaticType: _args[i].Type);
        var returnType = _method.Signature.ReturnType;
        string receiver = $"((Dn2CppObject*){entries[0].Expr})";

        void Return(string value) =>
            Emit(returnType.IsVoid ? $"    {value};" : $"    return ({CppTypes.Of(returnType)}){value};");

        int start = _body.Length;
        Emit($"if ({receiver} != nullptr && {receiver}->type->vtable == nullptr)");
        Emit("{");
        if (TakesManagedTypeArgument(_method))
            EmitManagedTypeArgument(_method, receiver, entries[1], Return);
        bool answered;
        int depth = _stack.Count;
        int answer = _body.Length;
        try
        {
            answered = TryEmitNativeReflectionAnswer(_method, entries, null, Return);
        }
        catch (NotSupportedException ex) when (!Compilation.IsMustEscape(ex))
        {
            // The lowering needs a fact only a call site has.
            PopEntries(depth);
            _body.Length = answer;
            EmitUnsupportedReflection(_method);
            answered = true;
        }
        if (returnType.IsVoid)
            Emit("    return;");
        Emit("}");
        if (!answered)
            _body.Length = start;
    }

    /// <summary>Emits what a native handle answers for <paramref name="callee"/>: its lowering,
    /// else the reviewed row (<see cref="CoreIntrinsics.NativeReflectionAnswerOf"/>). False when
    /// that is the member's own IL.</summary>
    private bool TryEmitNativeReflectionAnswer(MethodInfo callee, StackEntry[] entries, Action? lowering,
        Action<string> store)
    {
        string owner = callee.DeclaringClass.FullName;
        var returnType = callee.Signature.ReturnType;
        int depth = _stack.Count;
        foreach (var entry in entries)
            PushEntry(entry);
        if (lowering is not null)
            lowering();
        // A generic member shares its name with overloads of another shape.
        else if (callee.Context.MethodArgs.Length > 0 || !TryEmitIntrinsic(owner, callee.Name, callee.Signature))
            switch (CoreIntrinsics.NativeReflectionAnswerOf(owner, callee.Name, out var forward))
            {
                case NativeReflectionAnswer.Forward:
                    if (!TryEmitIntrinsic(forward.Owner, forward.Name, callee.Signature))
                        throw new InvalidOperationException($"{forward.Owner}.{forward.Name} has no lowering");
                    break;
                case NativeReflectionAnswer.ObjectMember:
                    PopEntries(depth);
                    string self = Cast(entries[0], "Dn2CppObject*");
                    store(callee.Name switch
                    {
                        "Equals" => $"dn2cpp_object_equals({self}, {Cast(entries[1], "Dn2CppObject*")})",
                        "GetHashCode" => $"dn2cpp_object_gethashcode({self})",
                        _ => $"dn2cpp_object_tostring_virtual({self})",
                    });
                    return true;
                case NativeReflectionAnswer.EmptyArray when returnType is { Kind: TypeKind.SZArray, Element: { } element }:
                    Pop();
                    EmitEmptyArray(element);
                    break;
                case NativeReflectionAnswer.OwnIl when callee.Rva != 0:
                    PopEntries(depth);
                    return false;
                default:
                    PopEntries(depth);
                    EmitUnsupportedReflection(callee);
                    return true;
            }
        if (!returnType.IsVoid)
            store(Cast(Pop(), CppTypes.Of(returnType)));
        if (_stack.Count != depth)
            throw new InvalidOperationException($"{owner}.{callee.Name}: unbalanced reflection lowering");
        return true;
    }

    private void PopEntries(int depth)
    {
        while (_stack.Count > depth)
            Pop();
    }

    private void EmitUnsupportedReflection(MethodInfo callee) =>
        Emit($"    dn2cpp_throw_platform_not_supported(\"{callee.DeclaringClass.FullName}.{callee.Name}{SigArgs(callee.Signature)} is not available on a runtime reflection object.\");");

    /// <summary>Dispatches a managed receiver, held in <paramref name="receiver"/>, on the slot
    /// of a reflection virtual.</summary>
    private string ReflectionSlotCall(MethodInfo method, string receiver, List<string> args)
    {
        NoteDispatchSignatureTypes(method);
        return $"(({FnPtrType(method, ReceiverCppType(method.DeclaringClass))}){receiver}->type->vtable[{ClassSlotOperand(method)}])"
            + $"({string.Join(", ", args)})";
    }

    /// <summary>The address <c>ldvirtftn</c> loads for a reflection virtual: a native handle
    /// binds <paramref name="nativeAddress"/>, any other receiver its slot.</summary>
    private string ReflectionSlotAddress(MethodInfo method, StackEntry receiver, string nativeAddress)
    {
        string obj = NewTemp("Dn2CppObject*");
        Emit($"{obj} = dn2cpp_null_check<Dn2CppObject>({Cast(receiver, "Dn2CppObject*")});");
        string slot = SlotAdapterAddress(method) ?? $"(void*){obj}->type->vtable[{ClassSlotOperand(method)}]";
        return $"({obj}->type->vtable == nullptr ? (void*)&{nativeAddress} : {slot})";
    }

    /// <summary>The members whose Type argument RuntimeType and RuntimeMethodInfo answer for a
    /// type the program implements. Any other lowering refuses one.</summary>
    private static bool TakesManagedTypeArgument(MethodInfo callee) =>
        (callee.DeclaringClass.FullName, callee.Name) switch
        {
            ("System.Type", "Equals") => IsSystemTypeParam(callee.Signature.ParameterTypes[0]),
            ("System.Type", "IsAssignableTo" or "IsAssignableFrom" or "IsSubclassOf" or "IsEquivalentTo"
                or "MakeGenericType") => true,
            ("System.Reflection.MethodInfo", "MakeGenericMethod") => true,
            _ => false,
        };

    /// <summary>Answers a native receiver whose Type argument is the program's own, as CoreCLR's
    /// runtime class does, ahead of a lowering that would read the argument as a handle.</summary>
    private void EmitManagedTypeArgument(MethodInfo callee, string receiver, StackEntry entry, Action<string> store)
    {
        string argument = NewTemp("Dn2CppObject*");
        Emit($"{argument} = {Cast(entry, "Dn2CppObject*")};");
        Emit($"if ({receiver}->type->vtable == nullptr && "
            + (callee.Signature.ParameterTypes[0].Kind == TypeKind.SZArray
                ? $"dn2cpp_any_managed_type((Dn2CppArrayRef*){argument}))"
                : $"{argument} != nullptr && {argument}->type->vtable != nullptr)"));
        Emit("{");
        var helpers = _c.ManagedTypeArgumentHelpers(callee);
        string type = ReceiverCppType(callee.DeclaringClass);
        List<string> Self() => new() { $"({type}){argument}" };
        List<string> SelfAndReceiver() => new() { $"({type}){argument}", $"({type}){receiver}" };
        switch (callee.Name)
        {
            case "Equals":
                store($"((Dn2CppObject*){ReflectionSlotCall(helpers[0], argument, Self())} == {receiver})");
                break;
            case "IsAssignableTo":
                store(ReflectionSlotCall(helpers[0], argument, SelfAndReceiver()));
                break;
            case "IsSubclassOf" or "IsEquivalentTo":
                store("0");
                break;
            case "IsAssignableFrom":
                string underlying = NewTemp("Dn2CppObject*");
                Emit($"    {underlying} = (Dn2CppObject*){ReflectionSlotCall(helpers[0], argument, Self())};");
                Emit($"    if ({underlying} != nullptr && {underlying}->type->vtable == nullptr)");
                store($"dn2cpp_type_is_assignable_from((Dn2CppType*){receiver}, (Dn2CppType*){underlying})");
                Emit("    else");
                store($"({ReflectionSlotCall(helpers[1], argument, SelfAndReceiver())}"
                    + $" || (dn2cpp_type_require((Dn2CppType*){receiver})->flags & DN2CPP_TF_INTERFACE) != 0"
                    + $" && {DirectCall(helpers[2], SelfAndReceiver(), ReceiverFact.NonNull)})");
                break;
            default:
                var ps = helpers[0].Signature.ParameterTypes;
                store(DirectCall(helpers[0], new List<string>
                {
                    $"({CppTypes.Of(ps[0])}){receiver}",
                    $"({CppTypes.Of(ps[1])})dn2cpp_array_clone_ref((Dn2CppArrayRef*){argument})",
                }));
                break;
        }
        Emit("}");
    }

    private bool TryEmitManagedTypeQuery(MethodInfo callee)
    {
        if (Peek(1).TypeToken is not null)
            return false;
        callee.EnsureSignature();
        var entry = Pop();
        string resultType = CppTypes.Of(callee.Signature.ReturnType);
        string result = NewTemp(resultType);
        string argument = NewTemp("Dn2CppObject*");
        Emit($"{argument} = {Cast(entry, "Dn2CppObject*")};");
        Emit($"if ({argument} != nullptr && {argument}->type->vtable != nullptr)");
        Emit("{");
        var query = _c.ManagedTypeArgumentHelpers(callee)[0];
        Emit($"    {result} = ({resultType}){ReflectionSlotCall(query, argument, new List<string> { $"({ReceiverCppType(query.DeclaringClass)}){argument}" })};");
        Emit("}");
        Emit("else");
        Emit("{");
        PushEntry(entry);
        if (!TryEmitIntrinsic(callee.DeclaringClass.FullName, callee.Name, callee.Signature))
            throw new InvalidOperationException($"{callee.DeclaringClass.FullName}.{callee.Name} has no lowering");
        Emit($"    {result} = {Cast(Pop(), resultType)};");
        Emit("}");
        PushReflectionResult(callee.Signature.ReturnType, resultType, result);
        return true;
    }

    private void PushReflectionResult(TypeDesc returnType, string cpp, string? result)
    {
        if (result is null)
            return;
        Push(CppTypes.KindOf(returnType), cpp, result);
        if (returnType.Kind is TypeKind.SZArray or TypeKind.MDArray)
            _c.AddConservativeArraySearchType(returnType);
        if (returnType.Kind is TypeKind.Class or TypeKind.SZArray)
            Top = Top with { StaticType = returnType };
    }
}
