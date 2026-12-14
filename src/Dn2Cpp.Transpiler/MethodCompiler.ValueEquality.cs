namespace Dn2Cpp;

/// <summary>
/// Implements the inherited ValueType bodies over the translated instance fields,
/// independently of reflection retention. All entries share the typed walk;
/// the Object entries check the type before unboxing. Aliases participate as
/// separately declared fields, not as a memory range.
/// </summary>
internal sealed partial class MethodCompiler
{
    /// <summary>Roslyn's record-hash multiplier — the fold the C# compiler already emits,
    /// which satisfies the only contract a hash owes ("equal values hash equal").
    /// Spelled UNSIGNED (−1521134295 reinterpreted) and folded in <c>uint32_t</c>: the
    /// multiply overflows by design and signed overflow is UB in C++. <c>System.HashCode</c>
    /// is not used: the fold needs no seed, and its <c>s_seed</c> is a per-process .cctor
    /// fill.</summary>
    private const string HashMultiplier = "2773833001u";

    /// <summary>The struct whose own method holds a non-virtual <c>ValueType</c> call —
    /// the only place C# emits one, as a base call on the box it makes of <c>this</c>.
    /// Taints a shared trial for the reason <see cref="SynthesizedValueHash"/> does.
    /// </summary>
    private ClassInfo BaseValueCallOwner(string name)
    {
        var sc = _method.DeclaringClass;
        if (sc is not { IsValueType: true, IsEnum: false })
            throw new NotSupportedException(
                $"{sc.FullName}.{_method.Name}: a non-virtual call to System.ValueType::{name} "
                + "outside a value type's own method");
        TaintIfCanonical(sc, "valuetype-equality");
        return sc;
    }

    /// <summary>The field walk a base <c>Equals</c>/<c>GetHashCode</c> of
    /// <paramref name="sc"/> runs (Compilation.BaseValueBody), which the scan reached at
    /// the same call.</summary>
    private MethodInfo BaseValueWalk(ClassInfo sc, bool hash) =>
        _c.ReachedBaseValueBody(sc, hash) ?? throw new NotSupportedException(
            $"{sc.FullName}.{_method.Name}: base.{(hash ? "GetHashCode" : "Equals")} compares "
            + $"field by field, and a field of {sc.FullName} has no structural "
            + (hash ? "hash" : "comparison"));

    /// <summary>Compiles the minted body — the field walk for the equality or the hash,
    /// told apart by the name the mint gave it (Compilation.MintValueBody).</summary>
    internal string CompileSynthesizedValueBody() =>
        Method.Name == "GetHashCode" ? SynthesizedValueHashBody() : SynthesizedValueEqualsBody();

    private string InlineArrayValueBody()
    {
        Emit("dn2cpp_throw_not_supported_msg(\"Calling built-in Equals() or GetHashCode() on type marked as InlineArray is invalid.\");");
        return RenderWrapperBody("built-in inline array value operation");
    }

    private string SynthesizedValueEqualsBody()
    {
        var cls = Method.DeclaringClass;
        if (cls.InlineArrayLength > 0)
            return InlineArrayValueBody();

        string ct = cls.CppStructName;
        var recv = new StackEntry("a0", StackKind.Ptr, ct + "*");
        var other = new StackEntry("a1", StackKind.Ptr, ct + "*");
        foreach (var f in Compilation.StructuralFields(cls))
            Emit($"if (!({StructuralFieldEqualsExpr(cls, f, recv, other)})) return 0;");
        Emit("return 1;");
        return RenderWrapperBody("synthesized ValueType field-by-field equality");
    }

    private string SynthesizedValueHashBody()
    {
        var cls = Method.DeclaringClass;
        if (cls.InlineArrayLength > 0)
            return InlineArrayValueBody();

        var recv = new StackEntry("a0", StackKind.Ptr, cls.CppStructName + "*");
        bool fold = Compilation.FoldAllStructuralHashes(cls);
        string h = fold ? NewTemp("uint32_t") : "";
        if (fold)
            Emit($"{h} = 0;");
        foreach (var f in Comp.StructuralHashFields(cls))
        {
            var field = StructuralFieldValue(cls, f, recv);
            string hash = StructuralFieldHashExpr(f, field);
            if (fold)
                Emit($"{h} = {h} * {HashMultiplier} + (uint32_t)({hash});");
            else if (Compilation.CanSkipStructuralHashField(f.Type))
                Emit($"if ({field.Expr} != nullptr) return {hash};");
            else
                Emit($"return {hash};");
        }
        Emit(fold ? $"return (int32_t){h};" : "return 0;");
        return RenderWrapperBody("synthesized ValueType field hash");
    }

    /// <summary>One field's contribution to the equality: the two lvalues that read it out
    /// of the receiver and the operand, handed to <see cref="StructuralEqualsExpr"/>. The
    /// loud failure belongs here — this is the frame that knows which field it was.</summary>
    private string StructuralFieldEqualsExpr(ClassInfo cls, FieldInfo f, StackEntry recv, StackEntry other)
    {
        var t = f.Type;
        var x = StructuralFieldValue(cls, f, recv);
        var y = StructuralFieldValue(cls, f, other);
        return StructuralEqualsExpr(t, x, y)
            ?? throw new NotSupportedException(
                $"{cls.FullName}.{Method.Name}: field {f.Name} of type {t} has no structural equality");
    }

    private StackEntry StructuralFieldValue(ClassInfo cls, FieldInfo field, StackEntry owner)
    {
        // CLR reads value fields as copies before dispatching their Object methods.
        // An override must not mutate the original field through its receiver.
        string storage = LayoutFieldType(cls, field);
        string value = NewTemp(storage);
        if (cls.IsExplicitLayout)
        {
            // Offsets are validated by the layout emitter. Read the declared
            // value without an inactive union-member access or an unaligned load.
            string address = owner.Kind == StackKind.Struct ? $"&({owner.Expr})" : owner.Expr;
            Emit($"std::memcpy(&{value}, (const uint8_t*)({address}) + {field.ExplicitOffset}, sizeof({storage}));");
        }
        else
        {
            string read = VectorStorageFieldRead(cls, field, owner)
                ?? FieldAccess(cls, field, owner) + (cls.InlineArrayLength > 0 ? "[0]" : "");
            Emit($"{value} = {read};");
        }
        return new StackEntry(value, CppTypes.KindOf(field.Type), storage);
    }

    private string? StructuralEqualsExpr(TypeDesc t, StackEntry x, StackEntry y, string? rightPresent = null)
    {
        if (Comp.NullableUnderlying(t) is { } u)
        {
            var (_, hvF, valF) = NullableLayout(t)!.Value;
            string uct = CppTypes.Of(u);
            var ux = new StackEntry($"({x.Expr}).{valF}", CppTypes.KindOf(u), uct);
            var uy = new StackEntry($"({y.Expr}).{valF}", CppTypes.KindOf(u), uct);
            if (StructuralEqualsExpr(u, ux, uy, $"({y.Expr}).{hvF}") is not { } inner)
                return null;
            return $"(({x.Expr}).{hvF} ? ({inner}) : !({y.Expr}).{hvF})";
        }

        // A real field override takes an object. When a Nullable<U> field on
        // the right has no value, the value on the left receives exactly null.
        if (t is { Kind: TypeKind.Class, Class: { IsValueType: true, IsEnum: false } c }
            && !Compilation.UsesStructuralValueIntrinsic(t)
            && Compilation.EffectiveEquals(c) is { } eq)
        {
            TaintIfCanonical(c, "typeinfo");
            string box = $"dn2cpp_box(&{c.CppTypeInfoName}, &{y.Expr}, sizeof({CppTypes.Of(t)}))";
            string other = rightPresent is null ? box : $"({rightPresent} ? {box} : nullptr)";
            string call = $"{DirectCallSym(eq)}({ArgsWithRgctx($"&{x.Expr}, {other}", eq)})";
            return $"({GuardEnteredCall(eq, call)} ? 1 : 0)";
        }

        // No override can observe a null operand on the remaining value paths.
        if (rightPresent is not null)
            return StructuralEqualsExpr(t, x, y) is { } eqIfPresent
                ? $"({rightPresent} && ({eqIfPresent}))"
                : null;

        if (t.Kind == TypeKind.Pointer)
            return $"((uintptr_t)({x.Expr}) == (uintptr_t)({y.Expr}))";
        if (Compilation.UsesStructuralValueIntrinsic(t))
            return TryEqualityEqualsLValue(t, x, y);
        // A reference field runs its Object override even for itself or a null argument.
        if (IsReferenceKeyType(t))
        {
            string xo = Cast(x, "Dn2CppObject*"), yo = Cast(y, "Dn2CppObject*");
            return $"(({xo}) == nullptr ? (({yo}) == nullptr ? 1 : 0) : dn2cpp_object_equals_virtual({xo}, {yo}))";
        }
        if (t is { Kind: TypeKind.Class, Class: { IsValueType: true, IsEnum: false } fc })
            return SynthesizedValueEquals(fc) is { } fsyn
                ? $"({DirectCallSym(fsyn)}({ArgsWithRgctx($"&({x.Expr}), &({y.Expr})", fsyn)}) ? 1 : 0)"
                : null;
        return TryEqualityEqualsLValue(t, x, y);
    }

    private string StructuralFieldHashExpr(FieldInfo f, StackEntry value) =>
        StructuralHashExpr(f.Type, value) ?? throw new NotSupportedException(
            $"{Method.DeclaringClass.FullName}.{Method.Name}: field {f.Name} of type {f.Type} has no structural hash");

    /// <summary>The hash of one addressable lvalue, under <c>ValueType.GetHashCode</c>'s
    /// rule — the same arms, and the same preference for the Object-virtual override over a
    /// typed one, as the equality: a hash that disagreed with the equality about which
    /// function answers for a field could put two equal values in different buckets.</summary>
    private string? StructuralHashExpr(TypeDesc t, StackEntry x)
    {
        // A Nullable<U> boxes to null-or-a-box-of-U, and Object.GetHashCode of a null
        // reference is 0 — which is also what Nullable<U>.GetHashCode() returns for an empty
        // one. Shaped to match the equality arm, so two Nullables it calls equal hash alike.
        if (Comp.NullableUnderlying(t) is { } u)
        {
            var (_, hvF, valF) = NullableLayout(t)!.Value;
            var ux = new StackEntry($"({x.Expr}).{valF}", CppTypes.KindOf(u), CppTypes.Of(u));
            return StructuralHashExpr(u, ux) is { } inner
                ? $"((({x.Expr}).{hvF}) ? ({inner}) : 0)"
                : null;
        }
        if (t.Kind == TypeKind.Pointer)
        {
            // Widen before folding: uintptr_t can be 32 bits on Wasm.
            string address = $"(uint64_t)(uintptr_t)({x.Expr})";
            return $"(int32_t)(({address}) ^ (({address}) >> 32))";
        }
        if (Compilation.UsesStructuralValueIntrinsic(t))
            return EqualityHashExpr(t, x);
        if (t is { Kind: TypeKind.Class, Class: { IsValueType: true, IsEnum: false } fc })
        {
            if (Compilation.EffectiveGetHashCode(fc) is { } fgh)
                return GuardEnteredCall(fgh, $"{DirectCallSym(fgh)}({ArgsWithRgctx($"&{x.Expr}", fgh)})");
            // The enclosing hash recurses into an inline array's declared field.
            // Only a call to the array's own default GetHashCode is forbidden.
            if (fc.InlineArrayLength > 0)
            {
                var first = Compilation.StructuralFields(fc).Single();
                return StructuralHashExpr(first.Type, StructuralFieldValue(fc, first, x));
            }
            return SynthesizedValueHash(fc) is { } fsyn
                ? $"{DirectCallSym(fsyn)}({ArgsWithRgctx($"&{x.Expr}", fsyn)})"
                : null;
        }
        // Floats hash their BITS through the runtime helper here too (PrimitiveHashExpr) —
        // the same helper the boxed path calls, which is what makes a struct hashed as a key
        // and the same struct hashed through a box land in one bucket.
        return EqualityHashExpr(t, x);
    }
}
