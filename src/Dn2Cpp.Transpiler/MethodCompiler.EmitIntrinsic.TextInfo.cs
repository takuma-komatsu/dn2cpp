using System.Reflection.Metadata;

namespace Dn2Cpp;

internal sealed partial class MethodCompiler
{
    private const string TextInfoPointer = "Dn2CppTextInfo*";

    private string TextInfoReceiver() => $"dn2cpp_null_check({Cast(Pop(), TextInfoPointer)})";

    private string? CompileTextInfoCasing() =>
        SynthesizeWrapperBody(TextInfoPointer, () =>
        {
            var target = Comp.ResolveTextInfoInvariantCasing(_method);
            var input = target.Signature.ParameterTypes[0];
            string arg = Cast(Pop(), CppTypes.Of(input));
            string receiver = Cast(Pop(), TextInfoPointer);
            Emit($"dn2cpp_null_check({receiver});");
            if (input.IsString)
                Emit($"if ({arg} == nullptr) dn2cpp_throw_argument_null_param(\"str\");");
            Emit($"dn2cpp_textinfo_require_invariant({receiver});");
            EmitCallResult(target, DirectCall(target, [arg]));
            return true;
        }, "TextInfo invariant casing");

    private bool TryEmitTextInfoIntrinsic(string name, MethodSignature<TypeDesc> sig)
    {
        if (!sig.Header.IsInstance)
        {
            if (name == "ReadOnly" && sig.ParameterTypes is [{ Class.FullName: TextInfoCasingContract.Owner }])
            {
                string arg = Cast(Pop(), TextInfoPointer);
                Push(StackKind.Ref, TextInfoPointer, $"dn2cpp_textinfo_read_only({arg})");
                Top = Top with { StaticType = sig.ReturnType };
                return true;
            }
            // Internal invariant helpers do not require a TextInfo instance.
            bool upper = name is "ToUpperInvariant" or "ToUpperAsciiInvariant";
            if (!upper && name is not ("ToLowerInvariant" or "ToLowerAsciiInvariant"))
                return false;
            if (sig.ParameterTypes is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Char }])
            {
                EmitTextInfoCharCasing(Pop(), upper);
                return true;
            }
            if (sig.ParameterTypes is [{ IsString: true }])
            {
                string arg = Cast(Pop(), "Dn2CppString*");
                Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_str_to_case({arg}, {(upper ? 1 : 0)})");
                return true;
            }
            return false;
        }

        if (sig.ParameterTypes.Length == 0)
        {
            switch (name)
            {
                case "Clone":
                    Push(StackKind.Ref, "Dn2CppObject*", $"dn2cpp_textinfo_clone({TextInfoReceiver()})");
                    return true;
                case "ToString":
                    Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_object_tostring({TextInfoReceiver()})");
                    return true;
                case "GetHashCode":
                    Push(StackKind.I4, "int32_t", $"dn2cpp_object_gethashcode({TextInfoReceiver()})");
                    return true;
                case "get_CultureName":
                    Push(StackKind.Ref, "Dn2CppString*", $"{TextInfoReceiver()}->name");
                    return true;
                case "get_ListSeparator":
                    Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_textinfo_list_separator({TextInfoReceiver()})");
                    return true;
                case "get_IsReadOnly":
                    Push(StackKind.I4, "int32_t", $"{TextInfoReceiver()}->isReadOnly ? 1 : 0");
                    return true;
                case "get_LCID":
                    Push(StackKind.I4, "int32_t", $"{TextInfoReceiver()}->lcid");
                    return true;
            }
            int constant = name switch
            {
                "get_ANSICodePage" => 1252,
                "get_OEMCodePage" => 437,
                "get_MacCodePage" => 10000,
                "get_EBCDICCodePage" => 37,
                "get_IsRightToLeft" => 0,
                _ => -1,
            };
            if (constant < 0)
                return false;
            Emit($"dn2cpp_textinfo_require_invariant({Cast(Pop(), TextInfoPointer)});");
            Push(StackKind.I4, "int32_t", constant.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return true;
        }

        switch (name)
        {
            case "ToUpper" or "ToLower"
                when sig.ParameterTypes is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Char }]:
            {
                var value = Pop();
                Emit($"dn2cpp_textinfo_require_invariant({Cast(Pop(), TextInfoPointer)});");
                EmitTextInfoCharCasing(value, name == "ToUpper");
                return true;
            }
            case "set_ListSeparator" when sig.ParameterTypes is [{ IsString: true }]:
            {
                string value = Cast(Pop(), "Dn2CppString*");
                Emit($"dn2cpp_textinfo_set_list_separator({TextInfoReceiver()}, {value});");
                return true;
            }
            case "Equals" when sig.ParameterTypes is [{ IsObject: true }]:
            {
                string arg = Cast(Pop(), "Dn2CppObject*");
                Push(StackKind.I4, "int32_t", $"dn2cpp_object_equals({TextInfoReceiver()}, {arg})");
                return true;
            }
            case "OnDeserialization" or "System.Runtime.Serialization.IDeserializationCallback.OnDeserialization"
                when sig.ParameterTypes is [{ IsObject: true }]:
                Pop();
                Emit($"(void){TextInfoReceiver()};");
                Emit("dn2cpp_throw_platform_not_supported(\"TextInfo deserialization is not supported\");");
                return true;
        }
        return false;
    }

    private void EmitTextInfoCharCasing(StackEntry value, bool upper)
    {
        string helper = upper ? "dn2cpp_char_upper_invariant" : "dn2cpp_char_lower_invariant";
        Push(StackKind.I4, "int32_t", $"(int32_t){helper}((char16_t)({value.Expr}))");
    }
}
