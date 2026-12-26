using System.Reflection.Metadata;
using System.Text;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

internal sealed partial class MethodCompiler
{
    private void EmitVectorExplicit(MethodInfo callee)
    {
        // All element closures share the same sixteen-byte value representation.
        // Push spills immediately, preserving once-only evaluation and copy semantics.
        var source = Pop();
        Push(StackKind.Struct, "Dn2CppVectorT", source.Kind == StackKind.Ptr
            ? $"(*(Dn2CppVectorT*)({source.Expr}))" : Cast(source, "Dn2CppVectorT"));
        Top = Top with { StaticType = callee.Signature.ReturnType };
    }

    // ---- portable SIMD vectors ----
    //
    // The .NET portable-SIMD types (System.Runtime.Intrinsics.Vector64/128/256/512<T>
    // and System.Numerics.Vector<T>) lower to the dn2cpp_vec_* runtime, backed by
    // Highway or scalar loops (runtime/core/dn2cpp_vectors.h). The C++ vector type
    // is keyed only on byte WIDTH (Dn2CppVector128 == Dn2CppVec<16> for every element type), so two same-width
    // operands share a type regardless of element; the element only selects the template
    // T. This layer has no hardware intrinsics of its own: the portable
    // IsSupported reports element-type support independently of the backend;
    // IsHardwareAccelerated emits DN2CPP_SIMD_HW_ACCEL (1 with Highway, 0 with scalar
    // loops). The platform-ISA
    // facades (AdvSimd, Sse2, …) are a separate axis: a Lowered family's IsSupported is a
    // run-time token and its instructions call dn2cpp_isa_* helpers
    // (MethodCompiler.PlatformIsa.cs), so a BCL arm guarded by AdvSimd.IsSupported alone
    // runs, and the Dn2CppVec<N> values it hands those helpers come from this layer.

    /// <summary>The token emitted for IsHardwareAccelerated of the portable
    /// vector types. Inside the System.Linq assembly this is the separate
    /// DN2CPP_SIMD_HW_ACCEL_LINQ token, so that lane's vectorized-vs-scalar choice stays an
    /// independent lever (runtime/core/dn2cpp_vectors.h); everywhere else the gate is
    /// DN2CPP_SIMD_HW_ACCEL. Both builds emit the same text, preserving the self-host text
    /// fixpoint.</summary>
    private string SimdHwAccelToken =>
        Module.AssemblyName == "System.Linq" ? "DN2CPP_SIMD_HW_ACCEL_LINQ" : "DN2CPP_SIMD_HW_ACCEL";

    /// <summary>The byte width of a software-vector C++ type.</summary>
    internal static int VecWidthBytes(string vecCpp) => vecCpp switch
    {
        "Dn2CppVector64" => 8,
        "Dn2CppVector128" or "Dn2CppVectorT" => 16,
        "Dn2CppVector256" => 32,
        "Dn2CppVector512" => 64,
        _ => throw new NotSupportedException($"'{vecCpp}' is not a software-vector C++ type"),
    };

    /// <summary>The vector C++ type name of a closed Vector64/128/256/512&lt;T&gt; /
    /// Vector&lt;T&gt; TypeDesc, or null when it is not a software-vector type.</summary>
    private static string? VecCppName(TypeDesc t) =>
        t is { Kind: TypeKind.Class, Class.IntrinsicCppName: { } icn }
        && icn.StartsWith("Dn2CppVector", StringComparison.Ordinal) ? icn : null;

    /// <summary>The element type of a closed software-vector TypeDesc, or null.</summary>
    private static TypeDesc? VecElem(TypeDesc t) =>
        VecCppName(t) is not null && t.Class!.Context.TypeArgs.Length == 1 ? t.Class.Context.TypeArgs[0] : null;

    // Native integer storage is signed even for UIntPtr. Lane operations
    // need the managed signedness for comparisons and magnitude selection.
    internal static string VecLaneCpp(TypeDesc elem) =>
        elem.Primitive == PrimitiveTypeCode.UIntPtr ? "uintptr_t" : CppTypes.StorageOf(elem);

    /// <summary>Whether <c>Vector*&lt;T&gt;.IsSupported</c> is true in real .NET — the
    /// public supported-element set (byte/sbyte/short/ushort/int/uint/long/ulong/
    /// nint/nuint/float/double). Everything else (decimal, char, bool, Int128,
    /// user structs) reports false, keeping the BCL's vectorized fast paths
    /// (e.g. Enumerable.Sum&lt;T&gt;) on their scalar arms — an unsupported closed
    /// instantiation's other members are real throwing stubs, so its gate must
    /// never fold to the backend token.</summary>
    private static bool VectorElemIsSupported(TypeDesc elem) => elem is
    {
        Kind: TypeKind.Primitive,
        Primitive: PrimitiveTypeCode.Byte or PrimitiveTypeCode.SByte
            or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16
            or PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32
            or PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64
            or PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr
            or PrimitiveTypeCode.Single or PrimitiveTypeCode.Double,
    };

    internal static string VecBoxToStringFn(string vecCpp, TypeDesc elem) =>
        VectorElemIsSupported(elem)
            ? $"&dn2cpp_vec_box_tostring<{VecLaneCpp(elem)}, {VecWidthBytes(vecCpp)}, {(vecCpp == "Dn2CppVectorT" ? 1 : 0)}>"
            : "&dn2cpp_vec_tostring_unsupported";

    /// <summary>The target-independent byte size used to match element-list Create
    /// overloads. Native-sized elements have no fixed size or element-list overload.</summary>
    private int? VecFixedElemBytes(TypeDesc elem) => elem.Kind == TypeKind.Primitive
        ? elem.Primitive switch
        {
            PrimitiveTypeCode.Byte or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Boolean => 1,
            PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.Char => 2,
            PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.Single => 4,
            PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 or PrimitiveTypeCode.Double => 8,
            PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr => null,
            _ => throw new NotSupportedException(
                $"{Method.DeclaringClass.FullName}.{Method.Name}: vector element {elem.Primitive} is not supported"),
        }
        : throw new NotSupportedException(
            $"{Method.DeclaringClass.FullName}.{Method.Name}: vector element {elem} must be a primitive");

    /// <summary>The half-width vector C++ type of a software-vector C++ type
    /// (Vector256 -&gt; Vector128, etc.), or null for the indivisible Vector64.</summary>
    private static string? VecHalfCppName(string vecCpp) => vecCpp switch
    {
        "Dn2CppVector512" => "Dn2CppVector256",
        "Dn2CppVector256" => "Dn2CppVector128",
        "Dn2CppVector128" => "Dn2CppVector64",
        _ => null,
    };

    /// <summary>Vector256/512&lt;T&gt; store their two halves as private <c>_lower</c> /
    /// <c>_upper</c> fields that the BCL's SIMD search paths read directly (e.g.
    /// IndexOfAnyAsciiSearcher). The intrinsic-mapped vector types model no member fields,
    /// so a field read would fault token resolution — route it to the get_lower/get_upper
    /// vector op (same emission as the GetLower()/GetUpper() methods). Returns false for any
    /// non-vector / non-half field, leaving the normal ldfld path. The result half is pushed
    /// by value (its element type rides the consuming op's signature, as GetLower does).</summary>
    private bool TryEmitVectorHalfField(int token, bool wantAddress)
    {
        var (parent, fname) = PeekFieldRef(token);
        if (parent is null || fname is not ("_lower" or "_upper")) return false;
        if (VecCppName(parent) is not { } vecCpp) return false;
        if (VecElem(parent) is not { } elem) return false;
        if (VecHalfCppName(vecCpp) is not { } half)
            throw new NotSupportedException(
                $"{Method.DeclaringClass.FullName}.{Method.Name}: {vecCpp}.{fname} has no half-width vector");
        string et = CppTypes.StorageOf(elem);
        int n = VecWidthBytes(vecCpp);
        string fn = fname == "_lower" ? "get_lower" : "get_upper";
        var v = Pop();
        string val = v.Kind == StackKind.Ptr ? $"(*({vecCpp}*)({v.Expr}))" : Cast(v, vecCpp);
        string expr = $"dn2cpp_vec_{fn}<{et}, {n}>({val})";
        if (wantAddress)
        {
            // ldflda: materialize the half into an addressable temp and push its address.
            string tmp = NewTemp(half);
            Emit($"{tmp} = {expr};");
            Push(StackKind.Ptr, half + "*", $"&{tmp}");
            return true;
        }
        Push(StackKind.Struct, half, expr);
        return true;
    }

    /// <summary>Finds the primary vector of a helper signature (return type first, then
    /// parameters) and recovers its C++ type / byte width / element. Drives the
    /// static-helper dispatch where the element is not otherwise known.</summary>
    private bool TryVectorPrimary(MethodSignature<TypeDesc> sig, out string vecCpp, out int width, out TypeDesc elem)
    {
        if (!sig.ReturnType.IsVoid && VecCppName(sig.ReturnType) is { } rc)
        {
            vecCpp = rc;
            width = VecWidthBytes(rc);
            elem = sig.ReturnType.Class!.Context.TypeArgs[0];
            return true;
        }
        foreach (var p in sig.ParameterTypes)
            if (VecCppName(p) is { } pc)
            {
                vecCpp = pc;
                width = VecWidthBytes(pc);
                elem = p.Class!.Context.TypeArgs[0];
                return true;
            }
        vecCpp = "";
        width = 0;
        elem = sig.ReturnType;
        return false;
    }

    /// <summary>Whether a closed helper signature names, by value or behind a reference,
    /// a Vector64/128/256/512&lt;T&gt; or Vector&lt;T&gt; that has no software-vector
    /// representation. A canonical element is undecided and never counts.</summary>
    private bool NamesUnsupportedVector(MethodSignature<TypeDesc> sig)
    {
        if (IsUnsupportedVector(sig.ReturnType)) return true;
        foreach (var p in sig.ParameterTypes)
            if (IsUnsupportedVector(p)) return true;
        return false;
    }

    // Count throws for unsupported elements. Array overloads validate the
    // index and null receiver first, with different ordering for reads and writes.
    private void EmitUnsupportedVectorOp(string name, MethodSignature<TypeDesc> sig)
    {
        var ps = sig.ParameterTypes;
        bool copy = name == "CopyTo";
        int arrayArg = copy && !sig.Header.IsInstance ? 1 : 0;
        // Create<T>(T) can itself receive an array when T is an array type.
        bool broadcast = name == "Create" && ps is [{ Kind: TypeKind.SZArray } source]
            && sig.ReturnType.Class?.Context.TypeArgs is [var lane] && Compilation.SameTypeArg(source, lane);
        if ((copy || name is "Create" or ".ctor") && ps.Length - arrayArg is 1 or 2
            && ps[arrayArg].Kind == TypeKind.SZArray && !broadcast)
        {
            bool indexed = ps.Length == arrayArg + 2;
            string index = indexed ? Cast(Pop(), "int32_t") : "0";
            var array = Pop();
            if (copy)
                Emit($"dn2cpp_vec_copy_array_check((Dn2CppArray*)({array.Expr}), {index}, 0, {(indexed ? 1 : 0)});");
            else
                Emit($"dn2cpp_vec_create_array_check((Dn2CppArray*)({array.Expr}), {index}, 0);");
            if (arrayArg == 1) Pop();
        }
        else
            foreach (var _ in ps) Pop();
        if (sig.Header.IsInstance && name != "Create") Pop();
        Emit("dn2cpp_throw_sr0(&dn2cpp_not_supported_exception_type, DN2CPP_SR_TYPE_NOT_SUPPORTED);");
        _unreachable = true;
    }

    private bool IsUnsupportedVector(TypeDesc t)
    {
        while (t is { Kind: TypeKind.ByRef or TypeKind.Pointer, Element: { } target }) t = target;
        return t is { Kind: TypeKind.Class, IsCanonPlaceholder: false, Class: { IntrinsicCppName: null } vector }
            && vector.Context.TypeArgs is [{ IsCanonPlaceholder: false }] && !vector.Handle.IsNil
            && vector.Module is { AssemblyName: "System.Private.CoreLib" }
            && Comp.GenericDefFullName(vector) is "System.Runtime.Intrinsics.Vector64"
                or "System.Runtime.Intrinsics.Vector128" or "System.Runtime.Intrinsics.Vector256"
                or "System.Runtime.Intrinsics.Vector512" or "System.Numerics.Vector";
    }

    /// <summary>A conversion operand of the System.Numerics reinterpret family: a concrete
    /// Vector2/3/4/Quaternion/Plane struct (8/12/16 bytes, <paramref name="concrete"/> true)
    /// or Vector128&lt;float&gt; (16 bytes, false — the software-vector pivot). Returns false
    /// for anything else. The byte width fixes the reinterpret copy size.</summary>
    private static bool VecConvOperand(TypeDesc t, out int bytes, out bool concrete)
    {
        concrete = true;
        bytes = t is { Kind: TypeKind.Class, Class: { } c }
            ? c.FullName switch
            {
                "System.Numerics.Vector2" => 8,
                "System.Numerics.Vector3" => 12,
                "System.Numerics.Vector4" or "System.Numerics.Quaternion"
                    or "System.Numerics.Plane" => 16,
                _ => 0,
            }
            : 0;
        if (bytes != 0) return true;
        concrete = false;
        if (VecCppName(t) == "Dn2CppVector128") { bytes = 16; return true; }
        bytes = 0;
        return false;
    }

    /// <summary>Lowers the System.Numerics reinterpret family: the
    /// AsVector2/3/4(+Unsafe), AsQuaternion/AsPlane and AsVector128(+Unsafe) conversions
    /// whose operand or result is a concrete Vector2/3/4/Quaternion/Plane struct. In real .NET each pivots through
    /// Vector128&lt;float&gt; and is a pure byte reinterpret: copy the low min(src,dst) bytes
    /// into a zero-initialized destination. Vector2/3/4 stay real transpiled structs, and
    /// their packed <c>{float X,Y,Z,W}</c> layout is byte-identical to the software-vector
    /// POD (<c>Dn2CppVec&lt;16&gt;</c> is <c>{unsigned char b[16]}</c>). The safe variants
    /// zero-extend the unused lanes as .NET does; the *Unsafe variants leave them undefined
    /// in .NET and are zeroed here for determinism — nothing may observe those lanes.
    /// Returns false (operand stack untouched) for a name/shape it does not own, so the
    /// caller falls through to the software-vector As* path.</summary>
    private bool TryEmitVector234Conversion(string name, MethodSignature<TypeDesc> sig)
    {
        if (name is not ("AsVector2" or "AsVector3" or "AsVector4" or "AsVector3Unsafe"
            or "AsVector4Unsafe" or "AsVector128" or "AsVector128Unsafe"
            or "AsQuaternion" or "AsPlane"))
            return false;
        // The extension receiver is the single parameter; the return is the destination.
        if (sig.ParameterTypes is not [{ } srcType]) return false;
        if (!VecConvOperand(srcType, out int srcBytes, out bool srcConcrete)) return false;
        if (!VecConvOperand(sig.ReturnType, out int dstBytes, out bool dstConcrete)) return false;
        // At least one side must be a concrete Vector2/3/4: a Vector128<->Vector128 (or any
        // software-vector-only) reinterpret belongs to the As* / ToVector* arms, not here.
        if (!srcConcrete && !dstConcrete) return false;

        var src = Pop();
        string srcCpp = CppTypes.StorageOf(srcType);
        string dstCpp = CppTypes.StorageOf(sig.ReturnType);
        // Force-emit the destination struct layout (a no-op for the intrinsic Vector128).
        NoteBuiltStructLayout(sig.ReturnType);
        // Read the source bytes from an address operand directly, else spill the value.
        string srcAddr;
        if (src.Kind == StackKind.Ptr)
            srcAddr = $"(const void*)({src.Expr})";
        else
        {
            string s = NewTemp(srcCpp);
            Emit($"{s} = {Cast(src, srcCpp)};");
            srcAddr = $"&{s}";
        }
        string d = NewTemp(dstCpp);
        Emit($"{d} = {dstCpp}{{}};");
        Emit($"std::memcpy(&{d}, {srcAddr}, {Math.Min(srcBytes, dstBytes)});");
        Push(StackKind.Struct, dstCpp, d);
        return true;
    }

    /// <summary>Lowers a portable-SIMD vector call (a Vector64/128/256/512&lt;T&gt; or
    /// System.Numerics.Vector&lt;T&gt; member / static helper) to the software-vector
    /// runtime. Returns false for an unrecognized name so the caller falls through; a
    /// recognized name with an unsupported shape/element throws (so the gap surfaces in
    /// the reality-check rather than silently miscompiling). <paramref name="vecCpp"/> /
    /// <paramref name="widthBytes"/> / <paramref name="elem"/> describe the primary
    /// vector; same-width operands of any element share that C++ type.</summary>
    private bool TryEmitVectorOp(string vecCpp, int widthBytes, TypeDesc elem, string name,
        MethodSignature<TypeDesc> sig, TypeDesc[]? methodArgs, MethodSpecificationHandle specification = default)
    {
        // Instance value methods require original metadata authority; no name-only
        // vector route may silently substitute numeric equality or object identity.
        if (name is "Equals" or "GetHashCode"
            && (sig.Header.IsInstance || VecCppName(sig.ReturnType) is null))
            throw new NotSupportedException("Vector<T> value methods require an exact supported reference");
        // The floating-point Numerics overloads return integer masks. Ordering
        // and equality still use the operands' lanes, including NaN and ±0.
        if (name is "Equals" or "GreaterThan" or "GreaterThanOrEqual" or "LessThan" or "LessThanOrEqual"
            && sig.ParameterTypes is [var left, var right] && left.Class == right.Class
            && VecCppName(left) == vecCpp && VecElem(left) is { } comparisonElement)
            elem = comparisonElement;
        string et = VecLaneCpp(elem);
        int n = widthBytes;
        int? fixedElemBytes = VecFixedElemBytes(elem);
        // Resolve native-integer width in the target C++ compiler, not the transpiler host.
        string lanes = $"({n} / (int32_t)sizeof({et}))";
        var ps = sig.ParameterTypes;

        // dn2cpp_vec_<fn><T, N>(...) and the width-only dn2cpp_vec_<fn><N>(...) prefixes.
        string Vec(string fn) => $"dn2cpp_vec_{fn}<{et}, {n}>";
        string VecW(string fn) => $"dn2cpp_vec_{fn}<{n}>";
        // A popped vector operand as an rvalue of the given C++ vector type: an
        // address (instance receiver / `in` param) is dereferenced, a value cast through.
        string Val(StackEntry e, string ct) => e.Kind == StackKind.Ptr ? $"(*({ct}*)({e.Expr}))" : Cast(e, ct);
        void PushVec(string expr) => Push(StackKind.Struct, vecCpp, expr);
        void PushScalar(string expr) => Push(CppTypes.KindOf(sig.ReturnType), CppTypes.Of(sig.ReturnType), expr);
        void PushBool(string boolExpr) => Push(StackKind.I4, "int32_t", $"({boolExpr} ? 1 : 0)");
        bool IsVec(TypeDesc t) => VecCppName(t) is not null;
        bool SameNumericVector(TypeDesc t) => t is { Kind: TypeKind.Class, IsCanonPlaceholder: false }
            && VecCppName(t) == vecCpp && VecElem(t) is
                { Kind: TypeKind.Primitive, IsCanonPlaceholder: false } lane && lane.Primitive == elem.Primitive;
        // The data pointer of the element 0/index of a packed array, for load/store.
        string ArrayBase(StackEntry arr, string idx) => RepOf(elem) switch
        {
            ArrRep.I4 => $"(void*)&(({Cast(arr, "Dn2CppArrayI4*")})->data[{idx}])",
            ArrRep.N => $"(void*)dn2cpp_elem_addr<sizeof({et})>({Cast(arr, "Dn2CppArrayN*")}, {idx})",
            _ => throw new NotSupportedException(
                $"{Method.DeclaringClass.FullName}.{Method.Name}: a vector over a reference-typed array element is not supported"),
        };
        string? SpanCpp(TypeDesc t) => t is { Kind: TypeKind.Class, Class: { } sc }
            && Comp.GenericDefFullName(sc) is "System.Span" or "System.ReadOnlySpan" ? CppTypes.Of(t) : null;
        // Unsupported primitive closures have storage but no numeric lanes.
        if (name != "get_IsSupported" && (!VectorElemIsSupported(elem)
            || ps is [var from] && VecElem(from) is { } inputElement && !VectorElemIsSupported(inputElement)))
        {
            EmitUnsupportedVectorOp(name, sig);
            return true;
        }
        // Binary (2 vectors -> vector / mask), unary, and bool-reduction helpers.
        bool Bin(string fn) { var b = Pop(); var a = Pop(); PushVec($"{Vec(fn)}({Val(a, vecCpp)}, {Val(b, vecCpp)})"); return true; }
        bool Un(string fn) { var a = Pop(); PushVec($"{Vec(fn)}({Val(a, vecCpp)})"); return true; }
        bool Red(string fn) { var b = Pop(); var a = Pop(); PushBool($"{Vec(fn)}({Val(a, vecCpp)}, {Val(b, vecCpp)})"); return true; }
        bool RedNeg(string fn) { var b = Pop(); var a = Pop(); PushBool($"!{Vec(fn)}({Val(a, vecCpp)}, {Val(b, vecCpp)})"); return true; }
        // Build the vector from the construction args (the Create static-helper shapes,
        // shared by the `new Vector<T>(...)` ctor), pushing the value. The ctor forms
        // (broadcast / array / span) are a subset of these.
        bool EmitCreate()
        {
            // Fixed-width Create(smallerVector) repeats the complete source block.
            // It is not scalar broadcast, zero-extension, or a Vector<T> constructor.
            if (ps.Length == 1 && VecCppName(ps[0]) is { } sourceCpp)
            {
                bool pair = (sourceCpp, vecCpp) is ("Dn2CppVector64", "Dn2CppVector128" or "Dn2CppVector256" or "Dn2CppVector512")
                    or ("Dn2CppVector128", "Dn2CppVector256" or "Dn2CppVector512")
                    or ("Dn2CppVector256", "Dn2CppVector512");
                if (!pair || sig.Header.RawValue != 0x10 || sig.GenericParameterCount != 1
                    || methodArgs is not [var argument] || !CoreIntrinsics.IsVectorNumericElement(argument)
                    || !CoreIntrinsics.IsVectorNumericElement(elem) || argument.Primitive != elem.Primitive
                    || VecElem(ps[0]) is not { } sourceElement || !CoreIntrinsics.IsVectorNumericElement(sourceElement)
                    || sourceElement.Primitive != elem.Primitive
                    || ps[0].Class!.Module != sig.ReturnType.Class!.Module
                    || ps[0].Class!.Module.AssemblyName != "System.Private.CoreLib")
                    throw new NotSupportedException("Vector Create repetition requires a supported same-element fixed-width generic overload");
                var source = Pop();
                string value = NewTemp(sourceCpp);
                Emit($"{value} = {Val(source, sourceCpp)};");
                for (int width = VecWidthBytes(sourceCpp) * 2; width <= n; width *= 2)
                {
                    string next = NewTemp(width == 16 ? "Dn2CppVector128" : width == 32 ? "Dn2CppVector256" : "Dn2CppVector512");
                    Emit($"{next} = dn2cpp_vec_with_upper<{et}, {width}>(dn2cpp_vec_with_lower<{et}, {width}>(dn2cpp_vec_zero<{et}, {width}>(), {value}), {value});");
                    value = next;
                }
                PushVec(value);
                return true;
            }
            // Hierarchical Create(lower, upper) of two half-width vectors.
            if (ps.Length == 2 && IsVec(ps[0]) && IsVec(ps[1]))
            {
                string half = VecCppName(ps[0])!;
                var upper = Pop();
                var lower = Pop();
                PushVec($"{Vec("with_upper")}({Vec("with_lower")}({Vec("zero")}(), {Val(lower, half)}), {Val(upper, half)})");
                return true;
            }
            // Create(T[] values [, int startIndex]) -> load from the array data.
            if (ps.Length >= 1 && ps[0].Kind == TypeKind.SZArray)
            {
                string idx = ps.Length == 2 ? Cast(Pop(), "int32_t") : "0";
                var arr = Pop();
                Emit($"dn2cpp_vec_create_array_check((Dn2CppArray*)({arr.Expr}), {idx}, {lanes});");
                PushVec($"{VecW("load")}({ArrayBase(arr, idx)})");
                return true;
            }
            // Create(ReadOnlySpan<T> / Span<T> values) -> load from the span data.
            if (ps.Length == 1 && SpanCpp(ps[0]) is { } spanCt)
            {
                var span = Pop();
                string sv = SpanValue(span, spanCt);
                // ReadOnlySpan<byte> counts bytes even for wider Vector<T> lanes.
                string sourceElementCpp = CppTypes.StorageOf(ps[0].Class!.Context.TypeArgs[0]);
                Emit($"if ({sv}.f__length < {n} / (int32_t)sizeof({sourceElementCpp})) dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_ARGUMENT_OUT_OF_RANGE, \"values\");");
                PushVec($"{VecW("load")}((const void*)({sv}.f__reference))");
                return true;
            }
            // Create(T value) -> broadcast scalar to every lane.
            if (ps.Length == 1)
            {
                var s = Pop();
                PushVec($"{Vec("create_broadcast")}({Cast(s, et)})");
                return true;
            }
            // Element-list overloads use fixed-size lanes and a target-independent arity.
            if (fixedElemBytes is { } size && ps.Length == n / size)
            {
                string arr = NewLocalArray(et, ps.Length);
                var vals = new StackEntry[ps.Length];
                for (int i = ps.Length - 1; i >= 0; i--)
                    vals[i] = Pop();
                for (int i = 0; i < ps.Length; i++)
                    Emit($"{arr}[{i}] = {Cast(vals[i], et)};");
                PushVec($"{Vec("create_elems")}({arr})");
                return true;
            }
            throw new NotSupportedException(
                $"{Method.DeclaringClass.FullName}.{Method.Name}: Vector Create/ctor with {ps.Length} arg(s) is not supported");
        }

        if (TryEmitVectorSequences(vecCpp, widthBytes, elem, name, sig, methodArgs, specification))
            return true;

        switch (name)
        {
            // Fixed-width intrinsic vectors use invariant lane formatting. The
            // System.Numerics.Vector<T> family additionally exposes the format/provider
            // overloads and uses the selected NumberGroupSeparator between lanes.
            case "ToString":
            {
                string nfi = "nullptr";
                string format = "nullptr";
                for (int i = ps.Length - 1; i >= 0; i--)
                {
                    var arg = Pop();
                    if (ps[i].IsString)
                        format = Cast(arg, "Dn2CppString*");
                    else
                        nfi = CastNumberFormatProvider(arg);
                }
                var v = Pop();
                bool numericsVector = vecCpp == "Dn2CppVectorT";
                if (!numericsVector && ps.Length != 0)
                    throw new NotSupportedException(
                        $"{Method.DeclaringClass.FullName}.{Method.Name}: fixed-width vector ToString overload with arguments is not supported");
                Push(StackKind.Ref, "Dn2CppString*",
                    $"dn2cpp_vec_tostring<{et}, {n}>({Val(v, vecCpp)}, {format}, {nfi}, {(numericsVector ? 1 : 0)})");
                return true;
            }
            // --- constants / nullary constructors ---
            case "get_Zero": PushVec($"{Vec("zero")}()"); return true;
            case "get_AllBitsSet": PushVec($"{Vec("all_bits_set")}()"); return true;
            case "get_One": PushVec($"{Vec("create_broadcast")}(({et})1)"); return true;
            case "get_Indices": PushVec($"{Vec("create_indices")}()"); return true;
            // get_Count is Vector*<T>.Count; get_ElementCount is the same value as the
            // ISimdVector<TSelf,T> static-abstract member (the lane count).
            case "get_Count" or "get_ElementCount": Push(StackKind.I4, "int32_t", lanes); return true;
            // IsSupported is per-element (real .NET: false for char/bool even
            // though the software-vector runtime can carry them — see
            // VectorElemIsSupported); IsHardwareAccelerated is element-blind.
            case "get_IsSupported":
                Push(StackKind.I4, "int32_t", VectorElemIsSupported(elem) ? "1" : "0");
                return true;
            case "get_IsHardwareAccelerated":
                Push(StackKind.I4, "int32_t", SimdHwAccelToken);
                return true;

            // --- construction ---
            case "Create": return EmitCreate();
            case ".ctor":
            {
                // The address-init ctor form (`ldloca dst; <args>; call .ctor`): build the
                // value from the args (above `this` on the stack), then store it into the
                // receiver address that sits below them. The newobj-expression form routes
                // through TranslateNewobj -> "Create".
                if (!EmitCreate())
                    return false;
                var val = Pop();
                var addr = Pop();
                Emit($"*({vecCpp}*)({addr.Expr}) = {Cast(val, vecCpp)};");
                return true;
            }
            case "CreateScalar":
            { var s = Pop(); PushVec($"{Vec("create_scalar")}({Cast(s, et)})"); return true; }
            case "CreateScalarUnsafe":
            { var s = Pop(); PushVec($"{Vec("create_scalar_unsafe")}({Cast(s, et)})"); return true; }

            // --- element / lane access ---
            // A lane index outside the vector throws once every operand is evaluated.
            case "GetElement" or "get_Item" or "WithElement":
            {
                bool with = name == "WithElement";
                var val = with ? Pop() : default;
                var idx = Pop();
                var v = Pop();
                string source = NewTemp(vecCpp);
                Emit($"{source} = {Val(v, vecCpp)};");
                string lane = NewTemp("int32_t");
                Emit($"{lane} = {Cast(idx, "int32_t")};");
                string scalar = with ? NewTemp(et) : "";
                if (with) Emit($"{scalar} = {Cast(val!, et)};");
                Emit($"if ((uint32_t){lane} >= (uint32_t){lanes}) dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_ARGUMENT_OUT_OF_RANGE, \"index\");");
                if (with) PushVec($"{Vec("with_element")}({source}, {lane}, {scalar})");
                else PushScalar($"{Vec("get_element")}({source}, {lane})");
                return true;
            }
            case "ToScalar":
            { var v = Pop(); PushScalar($"{Vec("to_scalar")}({Val(v, vecCpp)})"); return true; }
            case "GetLower" or "GetUpper":
            {
                // The static Vector128.GetUpper<T>(Vector128<T>) names the half as its
                // return type, which is the primary vector here; the operand's width is
                // the parameter's.
                var v = Pop();
                string srcCpp = ps.Length >= 1 && VecCppName(ps[0]) is { } pc0 ? pc0 : vecCpp;
                int srcW = VecWidthBytes(srcCpp);
                string half = VecCppName(sig.ReturnType)!;
                string fn = name == "GetLower" ? "get_lower" : "get_upper";
                Push(StackKind.Struct, half, $"dn2cpp_vec_{fn}<{et}, {srcW}>({Val(v, srcCpp)})");
                return true;
            }
            case "WithLower":
            { var lo = Pop(); var v = Pop(); string half = VecCppName(ps[^1])!; PushVec($"{Vec("with_lower")}({Val(v, vecCpp)}, {Val(lo, half)})"); return true; }
            case "WithUpper":
            { var hi = Pop(); var v = Pop(); string half = VecCppName(ps[^1])!; PushVec($"{Vec("with_upper")}({Val(v, vecCpp)}, {Val(hi, half)})"); return true; }

            // --- arithmetic ---
            case "Add" or "op_Addition": return Bin("add");
            case "Subtract" or "op_Subtraction": return Bin("subtract");
            case "Divide" or "op_Division":
            {
                if (sig.Header.IsInstance || sig.RequiredParameterCount != 2 || ps.Length != 2
                    || !SameNumericVector(sig.ReturnType) || !SameNumericVector(ps[0])
                    || !(SameNumericVector(ps[1]) || ps[1] is { Kind: TypeKind.Primitive, IsCanonPlaceholder: false }
                        && ps[1].Primitive == elem.Primitive))
                    throw new NotSupportedException("Vector division requires a matching vector or scalar divisor");
                if (IsVec(ps[1])) return Bin("divide");
                var divisor = Pop();
                var dividend = Pop();
                PushVec($"{Vec("divide")}({Val(dividend, vecCpp)}, {Vec("create_broadcast")}({Cast(divisor, et)}))");
                return true;
            }
            case "Min": return Bin("min");
            case "Max": return Bin("max");
            case "MinNative": return Bin("min_native");
            case "MaxNative": return Bin("max_native");
            case "AddSaturate": return Bin("add_saturate");
            case "SubtractSaturate": return Bin("subtract_saturate");
            case "CopySign": return Bin("copysign");
            case "Ceiling": return Un("ceiling");
            case "Floor": return Un("floor");
            case "Round":
            {
                if (sig.Header.IsInstance || sig.RequiredParameterCount != ps.Length || ps.Length is not (1 or 2)
                    || elem.Primitive is not (PrimitiveTypeCode.Single or PrimitiveTypeCode.Double)
                    || !SameNumericVector(ps[0]) || !SameNumericVector(sig.ReturnType)
                    || ps.Length == 2 && (sig.Header.RawValue != 0 || !IsMidpointRounding(ps[1])))
                    throw new NotSupportedException("Vector Round requires a floating-point vector and optional MidpointRounding");
                if (ps.Length == 1) return Un("round");
                var mode = Pop();
                var vector = Pop();
                PushVec($"{Vec("round")}({Val(vector, vecCpp)}, {Cast(mode, "int32_t")})");
                return true;
            }
            case "Truncate": return Un("truncate");
            case "Negate" or "op_UnaryNegation": return Un("negate");
            case "Abs": return Un("abs");
            case "Sqrt": return Un("sqrt");
            case "op_UnaryPlus":
                if (sig.Header.IsInstance || ps is not [var operand] || !SameNumericVector(operand) || !SameNumericVector(sig.ReturnType))
                    throw new NotSupportedException("Vector unary plus requires one matching vector");
                PushVec(Val(Pop(), vecCpp));
                return true;
            // Float-only transcendentals / unit conversion (scalar libm per lane).
            case "Asin": return Un("asin");
            case "Cos": return Un("cos");
            case "Sin" or "SinCos":
            {
                bool SameVector(TypeDesc type) => VecCppName(type) == vecCpp
                    && VecElem(type) is { Kind: TypeKind.Primitive, IsCanonPlaceholder: false } scalar
                    && scalar.Primitive == elem.Primitive;
                if (elem is not { Kind: TypeKind.Primitive, IsCanonPlaceholder: false,
                        Primitive: PrimitiveTypeCode.Single or PrimitiveTypeCode.Double }
                    || sig.Header.IsInstance || ps is not [var sourceType] || !SameVector(sourceType))
                    throw new NotSupportedException("Vector trigonometry requires one float or double vector");
                if (name == "Sin")
                {
                    if (!SameVector(sig.ReturnType))
                        throw new NotSupportedException("Vector Sin requires the same result vector type");
                    return Un("sin");
                }
                if (sig.ReturnType is not { Kind: TypeKind.Class, Class: { IsValueType: true } tupleCls }
                    || Comp.GenericDefFullName(tupleCls) != "System.ValueTuple"
                    || tupleCls.Context.TypeArgs is not [var sinType, var cosType]
                    || !SameVector(sinType) || !SameVector(cosType))
                    throw new NotSupportedException("Vector SinCos requires a pair of the input vector type");
                Comp.EnsureCompleted(tupleCls);
                var item1 = tupleCls.Fields.FirstOrDefault(f => f.Name == "Item1" && !f.IsStatic);
                var item2 = tupleCls.Fields.FirstOrDefault(f => f.Name == "Item2" && !f.IsStatic);
                if (item1 is null || item2 is null || !SameVector(item1.Type) || !SameVector(item2.Type))
                    throw new NotSupportedException("Vector SinCos requires its two vector result fields");
                // Both results consume the same staged operand; the managed tuple keeps
                // its ordinary layout and field order rather than a new runtime ABI.
                var input = Pop();
                string value = NewTemp(vecCpp);
                Emit($"{value} = {Val(input, vecCpp)};");
                string tupleCpp = CppTypes.Of(sig.ReturnType);
                string result = NewTemp(tupleCpp);
                Emit($"{result} = {tupleCpp}{{}};");
                Emit($"{result}.{item1.CppName} = {Vec("sin")}({value});");
                Emit($"{result}.{item2.CppName} = {Vec("cos")}({value});");
                Push(StackKind.Struct, tupleCpp, result);
                return true;
            }
            case "Exp": return Un("exp");
            case "Hypot": return Bin("hypot");
            case "DegreesToRadians" or "RadiansToDegrees":
                if (elem is not { Kind: TypeKind.Primitive,
                    Primitive: PrimitiveTypeCode.Single or PrimitiveTypeCode.Double })
                    throw new NotSupportedException("Vector angle conversion requires float or double lanes");
                return Un(name == "DegreesToRadians" ? "degrees_to_radians" : "radians_to_degrees");
            case "Sum": { var v = Pop(); PushScalar($"{Vec("sum")}({Val(v, vecCpp)})"); return true; }
            case "Dot": { var b = Pop(); var a = Pop(); PushScalar($"{Vec("dot")}({Val(a, vecCpp)}, {Val(b, vecCpp)})"); return true; }
            case "Clamp" or "ClampNative":
            { var hi = Pop(); var lo = Pop(); var v = Pop(); PushVec($"{Vec(name == "ClampNative" ? "clamp_native" : "clamp")}({Val(v, vecCpp)}, {Val(lo, vecCpp)}, {Val(hi, vecCpp)})"); return true; }
            case "FusedMultiplyAdd":
            { var c = Pop(); var b = Pop(); var a = Pop(); PushVec($"{Vec("fma")}({Val(a, vecCpp)}, {Val(b, vecCpp)}, {Val(c, vecCpp)})"); return true; }
            case "Multiply" or "op_Multiply":
            {
                // vector*vector, vector*scalar, or scalar*vector (broadcast the scalar).
                var b = Pop();
                var a = Pop();
                string av = IsVec(ps[0]) ? Val(a, vecCpp) : $"{Vec("create_broadcast")}({Cast(a, et)})";
                string bv = IsVec(ps[1]) ? Val(b, vecCpp) : $"{Vec("create_broadcast")}({Cast(b, et)})";
                PushVec($"{Vec("multiply")}({av}, {bv})");
                return true;
            }

            // --- bitwise / shift ---
            case "And" or "BitwiseAnd" or "op_BitwiseAnd": return Bin("and");
            case "Or" or "BitwiseOr" or "op_BitwiseOr": return Bin("or");
            case "Xor" or "op_ExclusiveOr": return Bin("xor");
            case "AndNot": return Bin("andnot");
            case "OnesComplement" or "op_OnesComplement": return Un("ones_complement");
            // CoreLib's internal per-lane ShiftLeft(vector, vector) overloads decline.
            case "ShiftLeft" or "op_LeftShift" or "ShiftRightArithmetic" or "op_RightShift"
                or "ShiftRightLogical" or "op_UnsignedRightShift"
                when ps is [_, { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 }]:
            {
                // Floating shifts operate on the signed IEEE bit pattern.
                string bits = elem.Primitive switch
                {
                    PrimitiveTypeCode.Single => "int32_t",
                    PrimitiveTypeCode.Double => "int64_t",
                    _ => et,
                };
                string op = name switch
                {
                    "ShiftLeft" or "op_LeftShift" => "shift_left",
                    "ShiftRightArithmetic" or "op_RightShift" => "shift_right_arithmetic",
                    _ => "shift_right_logical",
                };
                var shift = Pop();
                var value = Pop();
                PushVec($"dn2cpp_vec_{op}<{bits}, {n}>({Val(value, vecCpp)}, {Cast(shift, "int32_t")})");
                return true;
            }

            // --- comparison masks (2 vectors -> mask vector) ---
            case "GreaterThan": return Bin("greater_than");
            case "LessThan": return Bin("less_than");
            case "GreaterThanOrEqual": return Bin("greater_than_or_equal");
            case "LessThanOrEqual": return Bin("less_than_or_equal");
            case "Equals":
            {
                if (VecCppName(sig.ReturnType) is not null)
                    return Bin("equals");                                    // static Equals -> mask
                if (ps.Length >= 1 && IsVec(ps[0]))
                    return Red("value_equals");                             // instance Equals(Vector) -> bool
                throw new NotSupportedException(
                    $"{Method.DeclaringClass.FullName}.{Method.Name}: Vector Equals(object)/GetHashCode is not supported");
            }

            // --- comparison reductions (2 vectors -> bool) ---
            case "EqualsAll" or "op_Equality": return Red("equals_all");
            case "op_Inequality": return RedNeg("equals_all");
            case "EqualsAny": return Red("equals_any");
            case "GreaterThanAll": return Red("gt_all");
            case "GreaterThanAny": return Red("gt_any");
            case "LessThanAll": return Red("lt_all");
            case "LessThanAny": return Red("lt_any");
            case "GreaterThanOrEqualAll": return Red("ge_all");
            case "GreaterThanOrEqualAny": return Red("ge_any");
            case "LessThanOrEqualAll": return Red("le_all");
            case "LessThanOrEqualAny": return Red("le_any");
            case "ConditionalSelect":
            { var b = Pop(); var a = Pop(); var m = Pop(); PushVec($"{Vec("conditional_select")}({Val(m, vecCpp)}, {Val(a, vecCpp)}, {Val(b, vecCpp)})"); return true; }
            case "ExtractMostSignificantBits":
            { var v = Pop(); PushScalar($"{Vec("extract_msb")}({Val(v, vecCpp)})"); return true; }

            // --- numeric-category predicates (1 vector -> mask vector) ---
            case "IsNaN": return Un("is_nan");
            case "IsFinite": return Un("is_finite");
            case "IsInfinity": return Un("is_infinity");
            case "IsPositiveInfinity": return Un("is_positive_infinity");
            case "IsNegativeInfinity": return Un("is_negative_infinity");
            case "IsNegative": return Un("is_negative");
            case "IsPositive": return Un("is_positive");
            case "IsZero": return Un("is_zero");
            case "IsNormal": return Un("is_normal");
            case "IsSubnormal": return Un("is_subnormal");
            case "IsInteger": return Un("is_integer");
            case "IsEvenInteger": return Un("is_even_integer");
            case "IsOddInteger": return Un("is_odd_integer");

            // --- element search / mask population (vector -> int / bool scalar) ---
            case "Count":
            { var val = Pop(); var v = Pop(); PushScalar($"{Vec("count")}({Val(v, vecCpp)}, {Cast(val, et)})"); return true; }
            case "IndexOf":
            { var val = Pop(); var v = Pop(); PushScalar($"{Vec("index_of")}({Val(v, vecCpp)}, {Cast(val, et)})"); return true; }
            case "LastIndexOf":
            { var val = Pop(); var v = Pop(); PushScalar($"{Vec("last_index_of")}({Val(v, vecCpp)}, {Cast(val, et)})"); return true; }
            case "CountWhereAllBitsSet":
            { var v = Pop(); PushScalar($"{Vec("count_all_bits")}({Val(v, vecCpp)})"); return true; }
            case "IndexOfWhereAllBitsSet":
            { var v = Pop(); PushScalar($"{Vec("index_of_all_bits")}({Val(v, vecCpp)})"); return true; }
            case "LastIndexOfWhereAllBitsSet":
            { var v = Pop(); PushScalar($"{Vec("last_index_of_all_bits")}({Val(v, vecCpp)})"); return true; }
            // CoreLib's own reductions of a comparison mask, behind Count/IndexOf/LastIndexOf.
            case "CountMatches":
            { var v = Pop(); PushScalar($"{Vec("count_matches")}({Val(v, vecCpp)})"); return true; }
            case "IndexOfFirstMatch":
            { var v = Pop(); PushScalar($"{Vec("index_of_first_match")}({Val(v, vecCpp)})"); return true; }
            case "IndexOfLastMatch":
            { var v = Pop(); PushScalar($"{Vec("index_of_last_match")}({Val(v, vecCpp)})"); return true; }
            case "AllWhereAllBitsSet":
            { var v = Pop(); PushBool($"{Vec("all_all_bits")}({Val(v, vecCpp)})"); return true; }
            case "AnyWhereAllBitsSet":
            { var v = Pop(); PushBool($"{Vec("any_all_bits")}({Val(v, vecCpp)})"); return true; }
            case "All":
            { var val = Pop(); var v = Pop(); PushBool($"{Vec("all")}({Val(v, vecCpp)}, {Cast(val, et)})"); return true; }
            case "Any":
            { var val = Pop(); var v = Pop(); PushBool($"{Vec("any")}({Val(v, vecCpp)}, {Cast(val, et)})"); return true; }
            case "None" or "NoneWhereAllBitsSet":
            {
                bool bits = name == "NoneWhereAllBitsSet";
                int count = bits ? 1 : 2;
                if (!VectorElemIsSupported(elem) || elem.IsCanonPlaceholder || sig.Header.IsInstance
                    || sig.RequiredParameterCount != count || ps.Length != count || !SameNumericVector(ps[0])
                    || sig.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean, IsCanonPlaceholder: false }
                    || !bits && (ps[1] is not { Kind: TypeKind.Primitive, IsCanonPlaceholder: false }
                        || ps[1].Primitive != elem.Primitive))
                    throw new NotSupportedException("Vector None requires a supported numeric vector and matching predicate signature");
                // Numeric NaNs never match; all-bits-set instead examines the raw lane bytes.
                var value = bits ? null : Pop();
                var vector = Pop();
                PushBool(bits ? $"!{Vec("any_all_bits")}({Val(vector, vecCpp)})"
                    : $"!{Vec("any")}({Val(vector, vecCpp)}, {Cast(value!, et)})");
                return true;
            }

            // --- reinterpret (As*) : byte-identical when widths match ---
            // The AsVector<elem> dozen is System.Numerics.Vector's own spelling of the
            // same reinterpret the Vector64/128/256/512 classes spell As<elem>: every
            // one is Vector<T> -> Vector<U>, and Vector<T> is one fixed-width register
            // whatever its element, so they always take the outW == srcW arm below.
            // The AsVector2/AsVector3/AsVector4 conversions are NOT here: those name a
            // concrete System.Numerics.Vector2/3/4 struct on one side (never a fixed-width
            // software-vector register), so they route through TryEmitVector234Conversion.
            case "As" or "AsByte" or "AsSByte" or "AsInt16" or "AsUInt16" or "AsInt32"
                or "AsUInt32" or "AsInt64" or "AsUInt64" or "AsSingle" or "AsDouble"
                or "AsNInt" or "AsNUInt" or "AsVector" or "AsVector64" or "AsVector128"
                or "AsVector128Unsafe" or "AsVector256" or "AsVector256Unsafe"
                or "AsVector512" or "AsVector512Unsafe"
                or "AsVectorByte" or "AsVectorSByte" or "AsVectorInt16" or "AsVectorUInt16"
                or "AsVectorInt32" or "AsVectorUInt32" or "AsVectorInt64" or "AsVectorUInt64"
                or "AsVectorNInt" or "AsVectorNUInt" or "AsVectorSingle" or "AsVectorDouble":
            {
                var src = Pop();
                string srcCpp = ps.Length >= 1 && VecCppName(ps[0]) is { } pc0 ? pc0 : vecCpp;
                int srcW = VecWidthBytes(srcCpp);
                string outCpp = VecCppName(sig.ReturnType)
                    ?? throw new NotSupportedException(
                        $"{Method.DeclaringClass.FullName}.{Method.Name}: vector {name} result {sig.ReturnType} is not a vector");
                int outW = VecWidthBytes(outCpp);
                if (outW == srcW)
                {
                    Push(StackKind.Struct, outCpp, Val(src, srcCpp));
                    return true;
                }
                if (outW > srcW)
                {
                    string expr = Val(src, srcCpp);
                    for (int w = srcW; w < outW; w *= 2)
                        expr = $"dn2cpp_vec_widen_bytes<{w}>({expr})";
                    Push(StackKind.Struct, outCpp, expr);
                    return true;
                }
                string narrowed = Val(src, srcCpp);
                for (int width = srcW; width > outW; width /= 2)
                    narrowed = $"dn2cpp_vec_get_lower<{et}, {width}>({narrowed})";
                Push(StackKind.Struct, outCpp, narrowed);
                return true;
            }

            // --- widen storage to a bigger fixed width (zero-extend) ---
            case "ToVector128" or "ToVector128Unsafe" or "ToVector256" or "ToVector256Unsafe"
                or "ToVector512" or "ToVector512Unsafe":
            {
                var src = Pop();
                string srcCpp = ps.Length >= 1 && VecCppName(ps[0]) is { } pc0 ? pc0 : vecCpp;
                int srcW = VecWidthBytes(srcCpp);
                string outCpp = VecCppName(sig.ReturnType)!;
                int outW = VecWidthBytes(outCpp);
                string expr = Val(src, srcCpp);
                for (int w = srcW; w < outW; w *= 2)
                    expr = $"dn2cpp_vec_widen_bytes<{w}>({expr})";
                Push(StackKind.Struct, outCpp, expr);
                return true;
            }

            // --- element-type conversions ---
            case "ConvertToInt32" or "ConvertToUInt32" or "ConvertToInt64" or "ConvertToUInt64"
                or "ConvertToInt32Native" or "ConvertToUInt32Native" or "ConvertToInt64Native" or "ConvertToUInt64Native"
                or "ConvertToSingle" or "ConvertToDouble":
            {
                if (sig.Header.RawValue != 0 || ps.Length != 1 || !SameNumericVector(sig.ReturnType)
                    || VecCppName(ps[0]) != vecCpp || VecElem(ps[0]) is not { IsCanonPlaceholder: false } src
                    || (name, src.Primitive, elem.Primitive) is not (
                        ("ConvertToInt32" or "ConvertToInt32Native", PrimitiveTypeCode.Single, PrimitiveTypeCode.Int32)
                        or ("ConvertToUInt32" or "ConvertToUInt32Native", PrimitiveTypeCode.Single, PrimitiveTypeCode.UInt32)
                        or ("ConvertToInt64" or "ConvertToInt64Native", PrimitiveTypeCode.Double, PrimitiveTypeCode.Int64)
                        or ("ConvertToUInt64" or "ConvertToUInt64Native", PrimitiveTypeCode.Double, PrimitiveTypeCode.UInt64)
                        or ("ConvertToSingle", PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32, PrimitiveTypeCode.Single)
                        or ("ConvertToDouble", PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64, PrimitiveTypeCode.Double)))
                    throw new NotSupportedException($"Vector {name} requires matching floating-point and integer lanes");
                string native = name.EndsWith("Native", StringComparison.Ordinal) ? ", true" : "";
                PushVec($"dn2cpp_vec_convert<{CppTypes.StorageOf(src)}, {et}, {n}{native}>({Val(Pop(), vecCpp)})");
                return true;
            }
            case "Narrow" or "NarrowWithSaturation":
            {
                if (sig.Header.IsInstance || sig.RequiredParameterCount != 2 || ps.Length != 2
                    || !SameNumericVector(sig.ReturnType) || VecCppName(ps[0]) != vecCpp || ps[0].Class != ps[1].Class
                    || VecElem(ps[0]) is not { IsCanonPlaceholder: false } src
                    || (src.Primitive, elem.Primitive) is not (
                        (PrimitiveTypeCode.Int16, PrimitiveTypeCode.SByte) or (PrimitiveTypeCode.UInt16, PrimitiveTypeCode.Byte)
                        or (PrimitiveTypeCode.Int32, PrimitiveTypeCode.Int16) or (PrimitiveTypeCode.UInt32, PrimitiveTypeCode.UInt16)
                        or (PrimitiveTypeCode.Int64, PrimitiveTypeCode.Int32) or (PrimitiveTypeCode.UInt64, PrimitiveTypeCode.UInt32)
                        or (PrimitiveTypeCode.Double, PrimitiveTypeCode.Single)))
                    throw new NotSupportedException($"Vector {name} requires two matching vectors of double-width lanes");
                var upper = Pop();
                var lower = Pop();
                string saturate = name == "NarrowWithSaturation" ? ", true" : "";
                PushVec($"dn2cpp_vec_narrow<{CppTypes.StorageOf(src)}, {et}, {n}{saturate}>"
                    + $"({Val(lower, vecCpp)}, {Val(upper, vecCpp)})");
                return true;
            }
            case "WidenLower" or "WidenUpper":
            {
                var v = Pop();
                string srcCpp = ps.Length >= 1 && VecCppName(ps[0]) is { } pc0 ? pc0 : vecCpp;
                TypeDesc srcElem = (ps.Length >= 1 ? VecElem(ps[0]) : null) ?? elem;
                string fn = name == "WidenLower" ? "widen_lower" : "widen_upper";
                Push(StackKind.Struct, VecCppName(sig.ReturnType)!,
                    $"dn2cpp_vec_{fn}<{CppTypes.StorageOf(srcElem)}, {CppTypes.StorageOf(VecElem(sig.ReturnType)!)}, {n}>({Val(v, srcCpp)})");
                return true;
            }
            case "Widen":
            {
                // void Widen(Vector<TSrc> source, out Vector<TDst> low, out Vector<TDst>
                // high) — the two-out form (System.Numerics.Vector). Each out is a ByRef
                // to a same-width widened vector; emit the lower/upper halves into them.
                if (ps.Length == 3 && ps[1].Kind == TypeKind.ByRef && VecCppName(ps[1].Element!) is { } outCpp)
                {
                    var highRef = Pop();
                    var lowRef = Pop();
                    var src = Pop();
                    string srcCpp = VecCppName(ps[0])!;
                    string srcSt = CppTypes.StorageOf(VecElem(ps[0])!);
                    string dstSt = CppTypes.StorageOf(VecElem(ps[1].Element!)!);
                    string sv = NewTemp(srcCpp);
                    Emit($"{sv} = {Val(src, srcCpp)};");
                    Emit($"*({outCpp}*)({lowRef.Expr}) = dn2cpp_vec_widen_lower<{srcSt}, {dstSt}, {n}>({sv});");
                    Emit($"*({outCpp}*)({highRef.Expr}) = dn2cpp_vec_widen_upper<{srcSt}, {dstSt}, {n}>({sv});");
                    return true;
                }
                // (Vector<TDst> Lower, Vector<TDst> Upper) Widen(Vector<TSrc>) — the
                // tuple-returning form (Vector64/128/256/512; Guid.TryFormatCore's hex
                // path). The return is a plain transpiled ValueTuple`2 struct whose
                // fields are the widened vectors: fill Item1/Item2 from the halves.
                if (ps.Length == 1
                    && sig.ReturnType is { Kind: TypeKind.Class, Class: { IsValueType: true } tupleCls }
                    && tupleCls.Context.TypeArgs is [{ } dstVec, _]
                    && VecCppName(dstVec) is not null)
                {
                    var src = Pop();
                    string srcCpp = VecCppName(ps[0])!;
                    string srcSt = CppTypes.StorageOf(VecElem(ps[0])!);
                    string dstSt = CppTypes.StorageOf(VecElem(dstVec)!);
                    Comp.EnsureCompleted(tupleCls);
                    var item1 = tupleCls.Fields.First(f => f.Name == "Item1").CppName;
                    var item2 = tupleCls.Fields.First(f => f.Name == "Item2").CppName;
                    string tupleCpp = CppTypes.Of(sig.ReturnType);
                    string sv = NewTemp(srcCpp);
                    Emit($"{sv} = {Val(src, srcCpp)};");
                    string tv = NewTemp(tupleCpp);
                    Emit($"{tv} = {tupleCpp}{{}};");
                    Emit($"{tv}.{item1} = dn2cpp_vec_widen_lower<{srcSt}, {dstSt}, {n}>({sv});");
                    Emit($"{tv}.{item2} = dn2cpp_vec_widen_upper<{srcSt}, {dstSt}, {n}>({sv});");
                    Push(StackKind.Struct, tupleCpp, tv);
                    return true;
                }
                throw new NotSupportedException(
                    $"{Method.DeclaringClass.FullName}.{Method.Name}: Vector Widen shape is not supported (expected the two-out or tuple-return form)");
            }

            // --- shuffle / interleave ---
            // The internal Vector128.UnpackLow/UnpackHigh (UNPCKL/UNPCKH, ZIP1/ZIP2) the
            // BCL's hex and ASCII arms reach once an ISA guard answers true.
            case "UnpackLow": return Bin("unpack_low");
            case "UnpackHigh": return Bin("unpack_high");
            case "Shuffle" or "ShuffleNative":
            {
                var idx = Pop();
                var v = Pop();
                string idxCpp = ps.Length >= 2 && VecCppName(ps[1]) is { } pc1 ? pc1 : vecCpp;
                PushVec($"{Vec("shuffle")}({Val(v, vecCpp)}, {Val(idx, idxCpp)})");
                return true;
            }

            // --- load / store / copy ---
            case "Load" or "LoadAligned" or "LoadAlignedNonTemporal" or "LoadUnsafe":
            {
                if (name == "LoadUnsafe" && ps.Length == 2)
                {
                    var off = Pop();
                    var src = Pop();
                    PushVec($"{VecW("load_off")}((const void*)({src.Expr}), (intptr_t)({off.Expr}) * (intptr_t)sizeof({et}))");
                    return true;
                }
                var p = Pop();
                PushVec($"{VecW("load")}((const void*)({p.Expr}))");
                return true;
            }
            case "Store" or "StoreAligned" or "StoreAlignedNonTemporal" or "StoreUnsafe":
            {
                if (name == "StoreUnsafe" && ps.Length == 3)
                {
                    var off = Pop();
                    var dest = Pop();
                    var v = Pop();
                    Emit($"{VecW("store")}({Val(v, vecCpp)}, (void*)((unsigned char*)({dest.Expr}) + (intptr_t)({off.Expr}) * (intptr_t)sizeof({et})));");
                    return true;
                }
                var d = Pop();
                var vv = Pop();
                Emit($"{VecW("store")}({Val(vv, vecCpp)}, (void*)({d.Expr}));");
                return true;
            }
            case "StoreLowerUnsafe":
            {
                // Store the lower half (a Vector128's lower Vector64, etc.) to
                // `ref T destination` at an optional element offset. The lower N/2 bytes
                // are the lower-half vector (get_lower), stored with the half-width store.
                var off = ps.Length == 3 ? Pop() : null;
                var dest = Pop();
                var v = Pop();
                string ptr = off is { } o
                    ? $"(void*)((unsigned char*)({dest.Expr}) + (intptr_t)({o.Expr}) * (intptr_t)sizeof({et}))"
                    : $"(void*)({dest.Expr})";
                Emit($"dn2cpp_vec_store<{n / 2}>(dn2cpp_vec_get_lower<{et}, {n}>({Val(v, vecCpp)}), {ptr});");
                return true;
            }
            case "CopyTo":
            {
                // Vector<T> exposes instance CopyTo(destination[, index]); the fixed-width
                // Vector64/128/256/512 facades expose extension helpers whose first explicit
                // parameter is the vector. Normalize both signatures to the target position.
                int targetArg = sig.Header.IsInstance ? 0 : 1;
                bool hasVectorOperand = sig.Header.IsInstance
                    || (ps.Length > 0 && IsVec(ps[0]));
                if (hasVectorOperand && ps.Length >= targetArg + 1 && ps.Length <= targetArg + 2
                    && ps[targetArg].Kind == TypeKind.SZArray)
                {
                    bool hasIndex = ps.Length == targetArg + 2;
                    string idx = hasIndex ? Cast(Pop(), "int32_t") : "0";
                    var arr = Pop();
                    var v = Pop();
                    Emit($"dn2cpp_vec_copy_array_check((Dn2CppArray*)({arr.Expr}), {idx}, {lanes}, {(hasIndex ? 1 : 0)});");
                    Emit($"{VecW("store")}({Val(v, vecCpp)}, {ArrayBase(arr, idx)});");
                    return true;
                }
                if (hasVectorOperand && ps.Length == targetArg + 1
                    && SpanCpp(ps[targetArg]) is { } spanCt)
                {
                    var span = Pop();
                    var v = Pop();
                    string sv = SpanValue(span, spanCt);
                    // The byte-span overload needs N bytes, not the source's lane count.
                    string destinationElement = CppTypes.StorageOf(ps[targetArg].Class!.Context.TypeArgs[0]);
                    string count = $"({n} / (int32_t)sizeof({destinationElement}))";
                    Emit($"dn2cpp_vec_copy_span_check({sv}.f__length, {count});");
                    Emit($"{VecW("store")}({Val(v, vecCpp)}, (void*)({sv}.f__reference));");
                    return true;
                }
                throw new NotSupportedException(
                    $"{Method.DeclaringClass.FullName}.{Method.Name}: Vector CopyTo target shape is not supported");
            }
            case "TryCopyTo":
            {
                int targetArg = sig.Header.IsInstance ? 0 : 1;
                if (!VectorElemIsSupported(elem) || elem.IsCanonPlaceholder
                    || ps.Length != targetArg + 1 || sig.RequiredParameterCount != ps.Length
                    || (sig.Header.IsInstance ? vecCpp != "Dn2CppVectorT" : !SameNumericVector(ps[0]))
                    || sig.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean, IsCanonPlaceholder: false }
                    || ps[targetArg] is not { Kind: TypeKind.Class, IsCanonPlaceholder: false, Class: { } spanClass }
                    || Comp.GenericDefFullName(spanClass) != "System.Span"
                    || spanClass.Context.TypeArgs is not [{ Kind: TypeKind.Primitive, IsCanonPlaceholder: false } destinationElement]
                    || (destinationElement.Primitive != elem.Primitive
                        && !(sig.Header.IsInstance && destinationElement.Primitive == PrimitiveTypeCode.Byte)))
                    throw new NotSupportedException("Vector TryCopyTo requires a supported numeric vector and writable matching span");
                string count = $"({n} / (int32_t)sizeof({CppTypes.StorageOf(destinationElement)}))";
                var destination = Pop();
                var vector = Pop();
                string span = SpanValue(destination, CppTypes.Of(ps[targetArg]));
                string copied = NewTemp("int32_t");
                Emit($"{copied} = ({span}.f__length >= {count}) ? 1 : 0;");
                Emit($"if ({copied}) {{");
                // Snapshot an instance receiver before the store, including an aliasing destination.
                string value = NewTemp(vecCpp);
                Emit($"    {value} = {Val(vector, vecCpp)};");
                Emit($"    {VecW("store")}({value}, (void*)({span}.f__reference));");
                Emit("}");
                Push(StackKind.I4, "int32_t", copied);
                return true;
            }

            default:
                return false;
        }
    }
}
