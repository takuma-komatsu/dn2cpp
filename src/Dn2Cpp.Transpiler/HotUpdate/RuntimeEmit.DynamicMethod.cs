using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using ReflectedField = System.Reflection.FieldInfo;
using ReflectedMethod = System.Reflection.MethodInfo;

namespace Dn2Cpp;

/// <summary>The static method that carries a DynamicMethod's IL. It has an image of its own,
/// so it is baked when it first runs, whatever refers to it.</summary>
internal sealed class EmitMethod
{
    internal const string AssemblyName = "Anonymously Hosted DynamicMethods Assembly";

    private readonly DynamicMethod _owner;
    private readonly Type[] _types;
    private EmitUnit? _unit;
    private MethodBuilder? _body;
    private EmitILGenerator? _generator;
    private ReflectedMethod? _live;

    internal readonly ParameterInfo[] Parameters;

    [DynamicDependency("_parameterTypes", typeof(DynamicMethod))]
    internal EmitMethod(DynamicMethod owner)
    {
        _owner = owner;
        _types = (Type[])typeof(DynamicMethod).GetField("_parameterTypes", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(owner)!;
        Parameters = new ParameterInfo[_types.Length];
        for (int i = 0; i < _types.Length; i++)
            Parameters[i] = new EmitParameter(owner, _types[i], i);
    }

    internal MethodBuilder Body
    {
        get
        {
            if (_body is null)
            {
                _unit = new EmitUnit(new AssemblyName(AssemblyName), EmitModule.ManifestName, this);
                // Any name is valid on a DynamicMethod; these would not name an ordinary method.
                string name = _owner.Name is "" or ".ctor" or ".cctor" ? "DynamicMethod" : _owner.Name;
                _body = _unit.Module.DefineType("DynamicClass", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed)
                    .DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static, _owner.ReturnType, _types);
            }
            return _body;
        }
    }

    internal ILGenerator GetILGenerator(int streamSize) =>
        _generator ??= new EmitILGenerator(Body.GetILGenerator(streamSize));

    internal ReflectedMethod Bake()
    {
        if (_live is not null)
            return _live;
        if (_generator is null || _generator.ILOffset == 0)
            throw new InvalidOperationException($"Method '{_owner.Name}' does not have a method body.");
        _unit!.Bake();
        var live = _unit.MethodOf(Body)!;
        EmitRuntime.SetIdentity(live, _owner);
        return _live = live;
    }
}

internal sealed class EmitParameter : ParameterInfo
{
    internal EmitParameter(MemberInfo member, Type type, int position)
    {
        MemberImpl = member;
        ClassImpl = type;
        PositionImpl = position;
    }

    internal void Define(ParameterAttributes attributes, string? name)
    {
        AttrsImpl = attributes;
        NameImpl = name;
    }
}

/// <summary>A DynamicMethod's generator: the engine's own, with every DynamicMethod operand
/// replaced by the builder that carries its IL.</summary>
internal sealed class EmitILGenerator : ILGenerator
{
    private readonly ILGenerator _il;

    internal EmitILGenerator(ILGenerator il) => _il = il;

    private static ReflectedMethod Operand(OpCode opcode, ReflectedMethod method)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (method is MethodBuilder)
            throw new ArgumentException("MethodInfo must be a runtime MethodInfo object.", "meth");
        if (method is not DynamicMethod dynamic)
            return method;
        if (opcode == OpCodes.Ldtoken || opcode == OpCodes.Ldftn || opcode == OpCodes.Ldvirtftn)
            throw new ArgumentException("Ldtoken, Ldftn and Ldvirtftn OpCodes cannot target DynamicMethods.");
        return RuntimeEmit.BodyOf(dynamic);
    }

    public override int ILOffset => _il.ILOffset;

    public override void Emit(OpCode opcode) => _il.Emit(opcode);
    public override void Emit(OpCode opcode, byte arg) => _il.Emit(opcode, arg);
    public override void Emit(OpCode opcode, short arg) => _il.Emit(opcode, arg);
    public override void Emit(OpCode opcode, int arg) => _il.Emit(opcode, arg);
    public override void Emit(OpCode opcode, long arg) => _il.Emit(opcode, arg);
    public override void Emit(OpCode opcode, float arg) => _il.Emit(opcode, arg);
    public override void Emit(OpCode opcode, double arg) => _il.Emit(opcode, arg);
    public override void Emit(OpCode opcode, string str) => _il.Emit(opcode, str);
    public override void Emit(OpCode opcode, Label label) => _il.Emit(opcode, label);
    public override void Emit(OpCode opcode, Label[] labels) => _il.Emit(opcode, labels);
    public override void Emit(OpCode opcode, LocalBuilder local) => _il.Emit(opcode, local);
    public override void Emit(OpCode opcode, SignatureHelper signature) => _il.Emit(opcode, signature);
    public override void Emit(OpCode opcode, ConstructorInfo con) => _il.Emit(opcode, con);
    public override void Emit(OpCode opcode, ReflectedField field) => _il.Emit(opcode, field);
    public override void Emit(OpCode opcode, Type cls) => _il.Emit(opcode, cls);
    public override void Emit(OpCode opcode, ReflectedMethod meth) => _il.Emit(opcode, Operand(opcode, meth));
    public override void EmitCall(OpCode opcode, ReflectedMethod methodInfo, Type[]? optionalParameterTypes) =>
        _il.EmitCall(opcode, Operand(opcode, methodInfo), optionalParameterTypes);
    public override void EmitCalli(OpCode opcode, CallingConventions callingConvention, Type? returnType,
        Type[]? parameterTypes, Type[]? optionalParameterTypes) =>
        _il.EmitCalli(opcode, callingConvention, returnType, parameterTypes, optionalParameterTypes);
    public override void EmitCalli(OpCode opcode, CallingConvention unmanagedCallConv, Type? returnType,
        Type[]? parameterTypes) => _il.EmitCalli(opcode, unmanagedCallConv, returnType, parameterTypes);
    public override void EmitCalli(Type functionPointerType) => _il.EmitCalli(functionPointerType);

    public override LocalBuilder DeclareLocal(Type localType, bool pinned) => _il.DeclareLocal(localType, pinned);
    public override Label DefineLabel() => _il.DefineLabel();
    public override void MarkLabel(Label loc) => _il.MarkLabel(loc);

    public override Label BeginExceptionBlock() => _il.BeginExceptionBlock();
    public override void BeginExceptFilterBlock() => _il.BeginExceptFilterBlock();
    public override void BeginCatchBlock(Type? exceptionType) => _il.BeginCatchBlock(exceptionType);
    public override void BeginFaultBlock() => _il.BeginFaultBlock();
    public override void BeginFinallyBlock() => _il.BeginFinallyBlock();
    public override void EndExceptionBlock() => _il.EndExceptionBlock();

    // A DynamicMethod has no symbol scopes.
    public override void BeginScope() => throw new NotSupportedException();
    public override void EndScope() => throw new NotSupportedException();
    public override void UsingNamespace(string usingNamespace) => throw new NotSupportedException();
}
