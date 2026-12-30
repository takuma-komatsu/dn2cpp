using System;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Dn2Cpp.Runtime;

[assembly: InternalsVisibleTo("GvmCallPatch")]
[assembly: InternalsVisibleTo("GvmCallReferencePatch")]

namespace HotUpdateBase;

// A non-generic base-image interface a hot-update patch type can implement: its
// method slots are frozen into the base ABI manifest, so the loader can wire an
// N2M interface trampoline into a patch type's interface-dispatch map.
public interface IDescribable
{
    string Describe();
    int Weight();
}

// Base-image delegate types a hot-update patch can bind its own methods to.
// Their Invoke signatures are frozen into the base ABI (D lines) and a
// --hotupdate-base build pre-emits an interpreter thunk + invoke bridge per
// type, so a patch method bound into one dispatches through the interpreter
// while an AOT method bound into one keeps the natural AOT path.
public delegate int IntTransform(int x);
public delegate void IntSink(int x);
public delegate string Describer();
public delegate bool ObjectComparer(object? value);
public delegate int ObjectHasher();
public delegate string? ObjectDescriber();
// The patch binds Object.GetType (an instance INTRINSIC import) into this via
// ldftn, driving the delegate route: it reaches the wrapper without crossing a
// dispatch loop's call arm, so the delegate capture is the only point at which
// the interpreter ever sees the receiver.
public delegate Type TypeGetter();
// Fixture surface for the negative sections of build-and-run-hotupdate-subset.sh
// and for nothing else. Annotator is Describer's TWIN: both type names are 23
// bytes, so relabelling one to the other is an in-place pooled overwrite with no
// length prefix to move — while their Invoke ARITIES differ, which is the whole
// point. The relabel installs a one-argument thunk on a closure captured against
// a no-argument delegate, so the extra argument the thunk packs is whatever the
// AOT caller's ABI left in the register.
public delegate string Annotator(int n);
// Tuner's Invoke takes a float, so a bound method taking a STRING is called with
// the pointer register never set. QuotaEx.Rate/Warn are its pair (see there).
public delegate string Tuner(float f);
// The shape of Shelf.Label<int>, which Main binds over a patch receiver.
public delegate string Labeler(int item);

// An AOT type implementing the interface, so an interface-typed call from patch
// code onto a base-image instance dispatches through the ordinary AOT interface
// map (no interpreter involved) — and so RenderVia's callvirt sites and the
// interface's method-slot trampolines are emitted into the base image.
public sealed class Badge : IDescribable
{
    private readonly string _name;
    private readonly int _weight;

    public Badge(string name, int weight)
    {
        _name = name;
        _weight = weight;
    }

    public string Describe()
    {
        return "badge:" + _name;
    }

    public int Weight()
    {
        return _weight;
    }
}

// Only patch types derive from these, and they override what implements the
// interface. Nothing derived from the abstract class is compiled.
public class Stand : IDescribable
{
    public virtual string Describe() => "stand";
    public virtual int Weight() => 1;
}

public abstract class Rack : IDescribable
{
    public virtual string Describe() => "rack";
    public abstract int Weight();
}

// Shares a member with IDescribable, so one method can implement both.
public interface ILabeled
{
    string Describe();
}

// Only patch types derive from it. A base call binds the compiled body.
public class LabeledStand : Stand, ILabeled
{
    public Describer BindBase() => base.Describe;
}

// A stateful AOT class the hot-update interpreter touches from patch code:
// instance + static fields, a constructor, an instance method, a virtual
// method (overridden below), and a static helper. The patch import roots
// keep the member tables independently of the calls in Main.
public class Counter
{
    public static int TotalCounters;

    // Reference-typed static slots deployment patches install their probe
    // instances into (stsfld through a field import). The directory-load mode
    // below reads them back to observe which registration each instance
    // carries: the newest same-name registration wins name lookups while
    // older instances keep their original type-info.
    public static Counter FirstProbe;
    public static Counter LastProbe;

    // Invoked after the main transcript to compare patch Concat with a managed oracle.
    public static Describer? ConcatProbe;
    public static Describer? GenericIntImportProbe;
    public static Describer? GenericStringImportProbe;
    public static Describer? GenericVirtualProbe;
    public static Describer? GenericVirtualRowProbe;
    public static Describer? AggregateProbe;
    public static Describer? InitializerProbe;
    public static Describer? TypeGetterSignatureProbe;
    public static Describer? BindingIdentityProbe;
    public static Describer? FilterProbe;
    public static Describer? InterfaceProbe;
    public static Describer? InterfaceBindingProbe;
    // A patch-constructed receiver below GlassShelf, which Main reflects over.
    public static Shelf? PatchShelf;
    // A patch-constructed receiver below Plaque, which Main reflects over.
    public static Plaque? PatchPlaque;
    public static Slate? PatchSlate;

    // Hands a QuotaEx to the HotUpdateInvokerPatch / HotUpdateFtnPatch fixtures
    // through a well-known static on a DIFFERENT type: those patches must leave
    // "HotUpdateBase.QuotaEx" with exactly ONE user in their baked image (a
    // `new` bakes a ctor import, a catch clause bakes an EH type, and either
    // would follow that string when the gate rewrites it). QuotaEx is the type
    // on offer because its name is 21 bytes like "HotUpdateBase.Counter", so the
    // rewrite is an in-place overwrite with no length prefix to move.
    public static QuotaEx SeedQuota;

    // The --shadow-trace mode below sets this before loading the patch, and the
    // patch entry answers by parking a ShadowProbe instance in LastProbe and
    // returning WITHOUT printing — so every other mode (the flag defaults to 0)
    // runs the classic transcript unchanged. An int rather than a bool keeps the
    // patch on the proven int static-field import surface.
    public static int ShadowProbeRequest;

    public int Step = 1;
    public string Label;
    private int _count;

    public Counter(int start)
    {
        Label = "counter";
        _count = start;
        TotalCounters++;
    }

    public int Add(int amount)
    {
        _count += amount * Step;
        return _count;
    }

    public int Deduct(int amount)
    {
        if (amount > _count)
            throw new InvalidOperationException("counter underflow");
        _count -= amount;
        return _count;
    }

    public static string SameAddBinding(Counter c, IntTransform bound)
    {
        IntTransform compiled = c.Add;
        return bound.Equals(compiled) + "/" + (bound.GetHashCode() == compiled.GetHashCode());
    }

    public virtual string Describe()
    {
        return Label + ":" + _count;
    }

    public static int Squared(int v)
    {
        return v * v;
    }

    // A base-typed parameter surface: patch code passes its own derived
    // instances through here, and the virtual dispatch inside runs on the
    // receiver's (possibly patch-constructed) type-info.
    public static string Render(Counter c)
    {
        return "render " + c.Describe();
    }

    // An array-typed parameter surface: patch code passes an int[] — its own
    // interpreter-allocated arrays included — through the import boundary.
    public static int SumArray(int[] values)
    {
        int total = 0;
        for (int i = 0; i < values.Length; i++)
            total += values[i];
        return total;
    }

    // An array-typed return surface: patch code receives an AOT-allocated
    // array (carrying its precise per-element type-info) and indexes it.
    public static int[] Series(int count)
    {
        int[] values = new int[count];
        for (int i = 0; i < count; i++)
            values[i] = i + 1;
        return values;
    }

    // An interface-typed parameter surface: patch code passes its own
    // interface-implementing types (and AOT ones) through here, and the
    // interface dispatch inside lands on the receiver's implementation — an
    // interpreted patch body through an N2M interface trampoline, or an AOT
    // body directly.
    public static string RenderVia(IDescribable d)
    {
        return "via " + d.Describe() + "#" + d.Weight();
    }

    // Compiled bindings over a patch receiver, one through each slot that enters its method.
    public static string CompareInterfaceBindings(IDescribable d)
    {
        return CompareBindings(d.Describe, ((ILabeled)d).Describe);
    }

    public static string CompareClassBindings(LabeledStand s)
    {
        return CompareBindings(((ILabeled)s).Describe, s.Describe) + " base " + CompareBindings(s.BindBase(), s.Describe);
    }

    // Reflection binds through the abstract declaration and through the interface it implements.
    public static string CompareReflectedBindings(Rack rack) =>
        Delegate.CreateDelegate(typeof(ObjectHasher), rack, typeof(Rack).GetMethod("Weight")!)
            .Equals(Delegate.CreateDelegate(typeof(ObjectHasher), rack, typeof(IDescribable).GetMethod("Weight")!)).ToString();

    public static string BindsTarget(Describer d, IDescribable target) => ReferenceEquals(d.Target, target).ToString();

    public static string CompareBindings(Describer a, Describer b)
    {
        bool same = a.Equals(b);
        return same + "/" + (!same || a.GetHashCode() == b.GetHashCode()) + "/" + (Delegate.Remove(a, b) is null);
    }

    // Delegate-typed parameter surfaces: patch code hands its own delegates
    // (wrapping interpreted patch methods) through here, so the Invoke inside
    // dispatches back into the interpreter through the delegate's thunk. Also
    // exercised by the base itself (below) so the delegate types, their invokers
    // and the helpers are emitted into the base image.
    public static int ApplyTwice(IntTransform f, int x)
    {
        return f(f(x));
    }

    public static void Each(int[] xs, IntSink sink)
    {
        for (int i = 0; i < xs.Length; i++)
            sink(xs[i]);
    }

    // Static methods the base binds into the delegates (also usable by the patch
    // as AOT delegate targets, though the patch prefers its own methods).
    public static int Increment(int x)
    {
        return x + 1;
    }

    public static void Print(int v)
    {
        Console.WriteLine("base-each:" + v);
    }

    public static string Greeting()
    {
        return "base-greeting";
    }

    // A Describer-typed parameter surface: the patch hands its own delegate over
    // a PATCH instance method here and the Invoke inside dispatches back through
    // the delegate's thunk. It has to be an AOT-side Invoke — an interpreted one
    // would import the Invoke through the SAME pooled declaring-type string as
    // the `newobj` type import, so the fixtures' relabel would move both and the
    // mismatch under test could never arise. Replaces the base's own
    // `Console.WriteLine(greet())` below, so the transcript is unchanged.
    public static void Announce(Describer d)
    {
        Console.WriteLine(d());
    }

    // The Annotator target the base binds so the type, its interpreter thunk and
    // its invoke bridge are emitted into the base image. Prints nothing.
    public static string Tag(int n)
    {
        return "tag" + n;
    }

    // Emits the delegate fixtures' surface — Annotator and Tuner with their
    // interpreter thunk/bridge, QuotaEx.Rate/Warn with bodies and invokers —
    // without adding a transcript line. The concatenation is non-empty for every
    // input, so the branch never runs; nothing here may construct a Counter (the
    // transcript prints TotalCounters).
    public static void EmitDelegateFixtureSurface()
    {
        Annotator ann = Tag;
        Tuner tune = SeedQuota.Rate;
        string s = ann(2) + tune(2f) + SeedQuota.Warn("w");
        if (s.Length == 0)
            Console.WriteLine("unreachable");
    }

    // An AOT target for TypeGetter, so the base exercise below emits the
    // delegate type with its invoke bridge into the base image (the patch's
    // delegate-over-null-this probes bind against them).
    public static Type CounterType()
    {
        return typeof(Counter);
    }

    // A generic method the base program never calls: its closed instantiations
    // come in only through the hotupdate-refs.txt method roots
    // (Counter::Echo[System.Int32] / [System.String]). Both are emitted under the
    // one reflected name "Echo" with the method type parameter fully erased, so
    // the hot-update loader tells the two instantiations a patch binds apart by
    // their sigShape (<Int32>(Int32):Int32 vs <String>(String):String) — the
    // generic-method-on-the-patch-surface path.
    public static T Echo<T>(T value)
    {
        return value;
    }

    // A generic method whose signature never names its type parameter, so its
    // instantiations (Counter::TypeName[System.Int32] / [System.String]) differ
    // in their type arguments alone.
    public static string TypeName<T>()
    {
        return typeof(T).FullName;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool MethodValueType<T>()
    {
        Console.WriteLine("method predicate body entered");
        return typeof(T).IsValueType;
    }
}

public class DoubleCounter : Counter
{
    public DoubleCounter(int start)
        : base(start)
    {
    }

    public override string Describe()
    {
        return "double " + base.Describe();
    }
}

// A user-defined generic reference type the base image monomorphizes. A
// hot-update patch binds closed instantiations of it by their mangled registry
// name (Holder`1<int> -> HotUpdateBase.Holder_Int32) against the base ABI
// manifest's instantiations map. Holder<int> is reachable from the base program
// below, so its members are emitted; Holder<string> is emitted only through the
// hotupdate-refs.txt roots (the base program never uses it), exercising the
// AOTGenericReferences-style pre-reference path.
public sealed class Holder<T>
{
    private T _value;

    public Holder()
    {
        _value = default!;
    }

    public Holder(T value)
    {
        _value = value;
    }

    public T Value()
    {
        return _value;
    }

    public void Replace(T value)
    {
        _value = value;
    }

    public string Shape()
    {
        return "holder";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public string TypeIdentity()
    {
        return typeof(T).FullName!;
    }

    public string ForwardTypeIdentity()
    {
        Console.WriteLine("generic forward body entered");
        return TypeIdentity();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public string EnteredTypeIdentity()
    {
        Console.WriteLine("generic lookup body entered");
        return typeof(T).FullName!;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public int ArrayLength()
    {
        Console.WriteLine("generic array body entered");
        return new T[1].Length;
    }

    public int ArrayLengthTwice()
    {
        return ArrayLength() + ArrayLength();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int StaticArrayLength()
    {
        Console.WriteLine("static generic array body entered");
        return new T[1].Length;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public int ForwardStaticArrayLength()
    {
        Console.WriteLine("generic static forward body entered");
        return StaticArrayLength();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool IsValueType()
    {
        Console.WriteLine("value predicate body entered");
        return typeof(T).IsValueType;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool IsPrimitive()
    {
        Console.WriteLine("primitive predicate body entered");
        return typeof(T).IsPrimitive;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool IsEnum()
    {
        Console.WriteLine("enum predicate body entered");
        return typeof(T).IsEnum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool IsByRefLike()
    {
        Console.WriteLine("byref-like predicate body entered");
        return typeof(T).IsByRefLike;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool IsClass()
    {
        Console.WriteLine("class predicate body entered");
        return typeof(T).IsClass;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool IsByRef()
    {
        Console.WriteLine("byref predicate body entered");
        return typeof(T).IsByRef;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool IsPointer()
    {
        Console.WriteLine("pointer predicate body entered");
        return typeof(T).IsPointer;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool TryValueType(bool branch)
    {
        Console.WriteLine("try predicate body entered");
        try
        {
            if (branch)
                Console.WriteLine("try predicate branch entered");
            return typeof(T).IsValueType;
        }
        finally
        {
            Console.WriteLine("try predicate finally entered");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public string TypePredicates()
    {
        return IsValueType() + "/" + IsPrimitive() + "/" + IsEnum() + "/" + IsByRefLike();
    }

    public static string NullBoundPredicates()
    {
        var type = typeof(Holder<T>);
        var value = (TypePredicate)Delegate.CreateDelegate(typeof(TypePredicate), null, type.GetMethod(nameof(IsValueType))!);
        var primitive = (TypePredicate)Delegate.CreateDelegate(typeof(TypePredicate), null, type.GetMethod(nameof(IsPrimitive))!);
        var enumeration = (TypePredicate)Delegate.CreateDelegate(typeof(TypePredicate), null, type.GetMethod(nameof(IsEnum))!);
        var byRefLike = (TypePredicate)Delegate.CreateDelegate(typeof(TypePredicate), null, type.GetMethod(nameof(IsByRefLike))!);
        return value() + "/" + primitive() + "/" + enumeration() + "/" + byRefLike();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool OwnerIsValueType()
    {
        Console.WriteLine("owner value body entered");
        return typeof(Holder<T>).IsValueType;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool OwnerIsPrimitive()
    {
        Console.WriteLine("owner primitive body entered");
        return typeof(Holder<T>).IsPrimitive;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool OwnerIsEnum()
    {
        Console.WriteLine("owner enum body entered");
        return typeof(Holder<T>).IsEnum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool OwnerIsByRefLike()
    {
        Console.WriteLine("owner byref-like body entered");
        return typeof(Holder<T>).IsByRefLike;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public string OwnerPredicates()
    {
        return OwnerIsValueType() + "/" + OwnerIsPrimitive() + "/" + OwnerIsEnum() + "/" + OwnerIsByRefLike();
    }

    public static string NullBoundOwnerPredicates()
    {
        var type = typeof(Holder<T>);
        var value = (TypePredicate)Delegate.CreateDelegate(typeof(TypePredicate), null, type.GetMethod(nameof(OwnerIsValueType))!);
        var primitive = (TypePredicate)Delegate.CreateDelegate(typeof(TypePredicate), null, type.GetMethod(nameof(OwnerIsPrimitive))!);
        var enumeration = (TypePredicate)Delegate.CreateDelegate(typeof(TypePredicate), null, type.GetMethod(nameof(OwnerIsEnum))!);
        var byRefLike = (TypePredicate)Delegate.CreateDelegate(typeof(TypePredicate), null, type.GetMethod(nameof(OwnerIsByRefLike))!);
        return value() + "/" + primitive() + "/" + enumeration() + "/" + byRefLike();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool OwnerIsClass()
    {
        Console.WriteLine("owner class body entered");
        return typeof(Holder<T>).IsClass;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool ArrayPredicate(int kind)
    {
        Console.WriteLine("array predicate body entered");
        switch (kind)
        {
            case 0: return typeof(T[]).IsValueType;
            case 1: return typeof(T[]).IsPrimitive;
            case 2: return typeof(T[]).IsEnum;
            default: return typeof(T[]).IsByRefLike;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool CellPredicate(int kind)
    {
        Console.WriteLine("constructed cell body entered");
        switch (kind)
        {
            case 0: return typeof(PredicateCell<T>).IsValueType;
            case 1: return typeof(PredicateCell<T>).IsPrimitive;
            case 2: return typeof(PredicateCell<T>).IsEnum;
            default: return typeof(PredicateCell<T>).IsByRefLike;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool NopBeforeValue()
    {
        Console.WriteLine("nop value body entered");
        return typeof(T).IsValueType;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool NopAfterPrimitive()
    {
        Console.WriteLine("nop primitive body entered");
        return typeof(T).IsPrimitive;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool NopBeforeEnum()
    {
        Console.WriteLine("nop enum body entered");
        return typeof(T).IsEnum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool NopAfterByRefLike()
    {
        Console.WriteLine("nop byref-like body entered");
        return typeof(T).IsByRefLike;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool NopBeforeClass()
    {
        Console.WriteLine("nop class body entered");
        return typeof(T).IsClass;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public string NopPredicates()
    {
        return NopBeforeValue() + "/" + NopAfterPrimitive() + "/" + NopBeforeEnum() + "/" + NopAfterByRefLike();
    }

    public static bool NullBoundNopValue()
    {
        var method = typeof(Holder<T>).GetMethod(nameof(NopBeforeValue))!;
        return ((TypePredicate)Delegate.CreateDelegate(typeof(TypePredicate), null, method))();
    }
}

public delegate bool TypePredicate();

public struct PredicateCell<T>
{
    public T Item;
}

public enum PredicateTone { Low, High }

public static class PredicateBindings
{
    public static void PinInvariantCulture()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
    }

    public static string CellPredicates()
    {
        return Holder<PredicateCell<string>>.NullBoundPredicates();
    }
}

public sealed class PairHolder<TValue, TReference>
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int ArrayLengths()
    {
        Console.WriteLine("mixed value array body entered");
        int first = new TValue[1].Length;
        Console.WriteLine("mixed reference array body entered");
        return first + new TReference[1].Length;
    }
}

// A user-defined generic delegate. Its closed instantiation Mapper<int> is an
// ordinary base-image delegate type; a --hotupdate-base build pre-emits its
// interpreter thunk + invoke bridge, so a patch method bound into it dispatches
// through the interpreter.
public delegate T Mapper<T>(T x);

// The primary image leaves this BCL parent unloaded even with CoreLib. Both
// ctor shapes and Describe have AOT bodies a patch can import; the unresolved
// BCL parent only supplies the exception prefix and constructor seeding.
public class QuotaEx : InvalidEnumArgumentException
{
    public int Quota;

    public QuotaEx(string message, int quota)
        : base(message)
    {
        Quota = quota;
    }

    public QuotaEx(string message, Exception inner)
        : base(message, inner)
    {
        Quota = -8;
    }

    // A non-virtual AOT reader over the exception prefix + the derived field,
    // callable from patch code through an ordinary method import: formats the
    // Message, the inner Message and Quota.
    public string Describe()
    {
        string inner = InnerException != null ? InnerException.Message : "none";
        return Message + "/" + inner + "#" + Quota;
    }

    // The pair HotUpdateDgSigPatch's corruption swaps: same arity, same NAME
    // length (4 bytes) and same sigShape length ("(Single):String" and
    // "(String):String" are both 15), so relabelling that patch's one method
    // import onto the other is two in-place pooled writes. What it buys is a
    // bound method whose parameter is a REFERENCE where the delegate's Invoke
    // declares a float: the Invoke ABI puts the argument in the floating-point
    // register and leaves the pointer one untouched, so Warn dereferences
    // whatever was live in it.
    public string Rate(float f)
    {
        return "rate#" + (int)f;
    }

    public string Warn(string s)
    {
        return "warn:" + s;
    }
}

// StackTrace is an AOT surface. Compare the two snapshots here because
// the plain build can omit interpreted frames and platform-dependent PCs.
public sealed class FilterObservation
{
    private Exception? _seen;
    private string? _trace;

    public bool Record(Exception error)
    {
        _seen = error;
        _trace = error.StackTrace;
        return true;
    }

    public bool LoadMissingPatch()
    {
        HotUpdate.Load("");
        return true;
    }

    public string Describe(Exception first, Exception caught) =>
        caught.GetType().Name + "/" + caught.Message
        + " same=" + (first == caught && _seen == caught)
        + " trace=" + (_trace == caught.StackTrace);
}

// AOT raisers for four runtime-raised exception types: ArithmeticException,
// MissingMethodException, ObjectDisposedException and
// PlatformNotSupportedException. None of them is a class the transpiler ever
// emits — they answer with the runtime's own shared Dn2CppTypeInfo
// (CoreIntrinsics.RuntimeExceptionTypeInfo) — so raising one here does NOT put a
// row in the type name registry the way reaching an ordinary base-image class
// would. That is what makes the probes in HotUpdatePatch.FourFaults a test of
// the registry seed rather than of this file: the exception object they catch
// carries exactly the handle the dn2cpp_throw_* helpers raise, and the
// interpreted catch clause has to find that same handle by NAME.
public static class Faults
{
    // The one of the four the runtime raises with no managed `throw` in sight:
    // Math.Sign(double) lowers to an isnan test plus dn2cpp_throw_arithmetic()
    // at the call site (real .NET throws ArithmeticException here too).
    public static int SignOf(double v)
    {
        return Math.Sign(v);
    }

    // The other three have no runtime-raised route into an intrinsic-BCL base
    // image (their runtime raisers sit behind the real CoreLib's ThrowHelper,
    // behind Activator's ctor resolution, and behind the reflection-metadata
    // and dynamic-codegen traps), so they are raised from managed `throw`s —
    // which the transpiler lowers to dn2cpp_exception_new against the same
    // shared runtime handle, so the identity under test is unchanged.
    public static void Disposed()
    {
        throw new ObjectDisposedException("faults");
    }

    public static void MissingMethod()
    {
        throw new MissingMethodException("faults");
    }

    public static void Unsupported()
    {
        throw new PlatformNotSupportedException("faults");
    }
}

// The hot-update base program: an ordinary AOT-transpiled binary (built with
// --hotupdate-base) that loads a BPI given on the command line and runs its
// entry method in the runtime interpreter. The typed try/catch around the
// interpreter run receives a patch exception no patch handler consumed — the
// exception unwinds interpreted frames and this AOT frame on one machine —
// while anything else (e.g. the loader's stale-BPI NotSupportedException)
// still escapes and aborts.
public class Shelf
{
    public virtual string Label<T>(T item)
    {
        return "shelf:" + item;
    }

    public virtual string Kind<T>()
    {
        return "shelf kind";
    }
}

public class GlassShelf : Shelf
{
    public override string Label<T>(T item)
    {
        return "glass:" + item;
    }

    public override string Kind<T>()
    {
        return "glass " + typeof(T).Name;
    }
}

// The ToString override a patch receiver below it inherits.
public class Plaque
{
    public override string ToString()
    {
        return "plaque";
    }

    public override bool Equals(object? other)
    {
        return other is Plaque;
    }

    public override int GetHashCode()
    {
        return 73;
    }
}

public class Slate
{
    public string CheckBaseText(ObjectDescriber bound)
    {
        ObjectDescriber compiled = base.ToString;
        MethodInfo? method = bound.Method;
        return "base.ToString=" + bound.Equals(compiled) + "/" + (bound.GetHashCode() == compiled.GetHashCode())
            + "/" + method?.DeclaringType?.FullName + "." + method?.Name + "/" + (bound() == GetType().FullName);
    }
}

public sealed class ExternalObjectAttribute : Attribute
{
}

internal sealed class UnloadedComponentProbe : Component
{
    // Keep the external base constructor out of the hot-update export roots.
    private UnloadedComponentProbe() { }
}

public sealed class ObjectBodyProbe
{
    public override string ToString() => "override";
    public override bool Equals(object? other) => other is ObjectBodyProbe;
    public override int GetHashCode() => 91;
    public ObjectDescriber BaseText() => base.ToString;
    public ObjectComparer BaseEquals() => base.Equals;
    public ObjectHasher BaseHash() => base.GetHashCode;
}

public sealed class ObjectGroupOnlyProbe
{
    public override string ToString() => "group-only";
    public override bool Equals(object? other) => other is ObjectGroupOnlyProbe;
    public override int GetHashCode() => 101;
}

public static class ObjectVirtualProbe
{
    private static string Named(MethodInfo? method)
    {
        return method is null ? "null" : method.DeclaringType + "." + method.Name;
    }

    public static void Inherited(object receiver)
    {
        Console.WriteLine("== inherited Object virtuals ==");
        Type type = receiver.GetType();
        Console.WriteLine("lookup=" + Named(type.GetMethod("ToString")) + "/"
            + Named(type.GetMethod("Equals", new[] { typeof(object) })) + "/" + Named(type.GetMethod("GetHashCode")));
        var text = (Describer)Delegate.CreateDelegate(typeof(Describer), receiver, typeof(object).GetMethod("ToString")!);
        var equals = (ObjectComparer)Delegate.CreateDelegate(typeof(ObjectComparer), receiver,
            typeof(object).GetMethod("Equals", new[] { typeof(object) })!);
        var hash = (ObjectHasher)Delegate.CreateDelegate(typeof(ObjectHasher), receiver, typeof(object).GetMethod("GetHashCode")!);
        Console.WriteLine("methods=" + Named(text.Method) + "/" + Named(equals.Method) + "/" + Named(hash.Method));
        Console.WriteLine("targets=" + ReferenceEquals(text.Target, receiver) + "/"
            + ReferenceEquals(equals.Target, receiver) + "/" + ReferenceEquals(hash.Target, receiver));
        Console.WriteLine("calls=" + (text() == type.FullName) + "/" + equals(receiver) + "/"
            + equals(new Slate()) + "/" + (hash() == receiver.GetHashCode()));
        Console.WriteLine("== inherited Object virtuals end ==");
    }

    private static void Normal(object receiver)
    {
        ObjectDescriber text = receiver.ToString;
        ObjectComparer equals = receiver.Equals;
        ObjectHasher hash = receiver.GetHashCode;
        var textRow = (ObjectDescriber)Delegate.CreateDelegate(typeof(ObjectDescriber), receiver, typeof(object).GetMethod("ToString")!);
        var equalsRow = (ObjectComparer)Delegate.CreateDelegate(typeof(ObjectComparer), receiver,
            typeof(object).GetMethod("Equals", new[] { typeof(object) })!);
        var hashRow = (ObjectHasher)Delegate.CreateDelegate(typeof(ObjectHasher), receiver, typeof(object).GetMethod("GetHashCode")!);
        Console.WriteLine("group-methods=" + Named(text.Method) + "/" + Named(equals.Method) + "/" + Named(hash.Method));
        Console.WriteLine("group-rows=" + text.Method.Equals(textRow.Method) + "/"
            + equals.Method.Equals(equalsRow.Method) + "/" + hash.Method.Equals(hashRow.Method));
        Console.WriteLine("group-targets=" + ReferenceEquals(text.Target, receiver) + "/"
            + ReferenceEquals(equals.Target, receiver) + "/" + ReferenceEquals(hash.Target, receiver));
        Console.WriteLine("group-calls=" + (text() == receiver.ToString()) + "/" + equals(new Plaque()) + "/"
            + equals(null) + "/" + (hash() == receiver.GetHashCode()));
    }

    public static void Groups(object belowOverride, object belowObject)
    {
        Console.WriteLine("== Object virtual method groups ==");
        Normal(belowOverride);
        Normal(belowObject);
        var receiver = new ObjectBodyProbe();
        ObjectDescriber text = receiver.BaseText();
        ObjectComparer equals = receiver.BaseEquals();
        ObjectHasher hash = receiver.BaseHash();
        Console.WriteLine("base-methods=" + Named(text.Method) + "/" + Named(equals.Method) + "/" + Named(hash.Method));
        Console.WriteLine("base-targets=" + ReferenceEquals(text.Target, receiver) + "/"
            + ReferenceEquals(equals.Target, receiver) + "/" + ReferenceEquals(hash.Target, receiver));
        Console.WriteLine("base-calls=" + (text() == receiver.GetType().FullName) + "/" + equals(receiver) + "/"
            + equals(new ObjectBodyProbe()) + "/" + equals(null) + "/" + (hash() == RuntimeHelpers.GetHashCode(receiver)));
        object virtualReceiver = receiver;
        Console.WriteLine("override-calls=" + virtualReceiver.ToString() + "/"
            + virtualReceiver.Equals(new ObjectBodyProbe()) + "/" + virtualReceiver.GetHashCode());
        object only = new ObjectGroupOnlyProbe();
        ObjectDescriber onlyText = only.ToString;
        ObjectComparer onlyEquals = only.Equals;
        ObjectHasher onlyHash = only.GetHashCode;
        Console.WriteLine("only-methods=" + Named(onlyText.Method) + "/" + Named(onlyEquals.Method) + "/" + Named(onlyHash.Method));
        Console.WriteLine("only-calls=" + onlyText() + "/" + onlyEquals(new ObjectGroupOnlyProbe()) + "/" + onlyHash());
        object? missing = null;
        try
        {
            ObjectDescriber bind = missing!.ToString;
            Console.WriteLine("null text bound=" + (bind is not null));
        }
        catch (NullReferenceException)
        {
            Console.WriteLine("null text=NullReferenceException");
        }
        try
        {
            ObjectComparer bind = missing!.Equals;
            Console.WriteLine("null equals bound=" + (bind is not null));
        }
        catch (NullReferenceException)
        {
            Console.WriteLine("null equals=NullReferenceException");
        }
        try
        {
            ObjectHasher bind = missing!.GetHashCode;
            Console.WriteLine("null hash bound=" + (bind is not null));
        }
        catch (NullReferenceException)
        {
            Console.WriteLine("null hash=NullReferenceException");
        }
        Console.WriteLine("== Object virtual method groups end ==");
    }
}

public interface ISorter
{
    string Sort<T>(T item);
}

public sealed class Sorter : ISorter
{
    public string Sort<T>(T item)
    {
        return "sorted:" + item;
    }
}

public interface ITagger
{
    string Tag<T>(T item);
}

// The base calls Tag only through ITagger, so no AOT class callvirt names
// Crate.Tag<int>.
public class Crate : ITagger
{
    public virtual string Tag<T>(T item)
    {
        return "crate:" + item;
    }
}

public class SteelCrate : Crate
{
    public override string Tag<T>(T item)
    {
        return "steel:" + item;
    }
}

public interface IMarker
{
    string Mark<T>(T item);
}

// The base calls Mark only through IMarker, so no AOT class callvirt names
// the abstract Stamp.Mark<int>.
public abstract class Stamp : IMarker
{
    public abstract string Mark<T>(T item);
}

public class InkStamp : Stamp
{
    public override string Mark<T>(T item)
    {
        return "ink:" + item;
    }
}

public abstract class AbstractRecord
{
    private int _field = 23;

    public abstract long Count(int value, long offset);
    public abstract string Text(string value);
    public abstract AbstractRecord Identity(AbstractRecord value);
    public virtual int Body(int value) => value + 10;

    public int ReadField()
    {
        Console.WriteLine("field read body entered");
        return _field;
    }

    public static string FaultIdentity(Exception fault) => fault.GetType().FullName
        + "/" + fault.HResult.ToString("X8");
}

public class AotRecord : AbstractRecord
{
    public override long Count(int value, long offset) => value + offset + 100;
    public override string Text(string value) => "aot:" + value;
    public override AbstractRecord Identity(AbstractRecord value) => value;
    public override int Body(int value) => value + 40;
}

// Default interface bodies, generic virtual and plain: Bin keeps both and
// GlassBin replaces both. The base calls them only through IBin.
public interface IBin
{
    string Hold<T>(T item)
    {
        return "bin:" + item;
    }

    string Name()
    {
        return "bin";
    }
}

public class Bin : IBin
{
}

// Every implementer replaces these bodies; a patch can still name them by call.
internal interface IOverriddenBin
{
    string Cold() => "cold default";
    string ColdHold<T>(T item) => "cold default:" + item;
}

public class GlassBin : IBin, IOverriddenBin
{
    public string Hold<T>(T item)
    {
        return "glass bin:" + item;
    }

    public string Name()
    {
        return "glass bin";
    }

    public string Cold() => "cold override";
    public string ColdHold<T>(T item) => "cold override:" + item;

    internal static string DefaultCallSurface(IOverriddenBin bin)
    {
        return bin.ColdHold<int>(9);
    }
}

internal static class Program
{
    private static void Main(string[] args)
    {
        // Pin both cultures first: gate output must not depend on the host locale (see AGENTS.md).
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

        if (args.Length == 1 && args[0] == "--renamed-object-oracle")
        {
            RenamedSlotProbe.RunCopiedObject();
            return;
        }
        if (args.Length == 1 && args[0] == "--renamed-finalize-oracle")
        {
            RenamedSlotProbe.RunCopiedFinalizer();
            return;
        }

        if (args.Length == 1 && args[0] == "--delegate-route-oracle")
        {
            RenamedSlotProbe.RunCrossRouteEquality();
            return;
        }

        if (args.Length == 1 && args[0] == "--patch-interface-surface")
        {
            RenamedSlotProbe.RunPatchIdentity("aot", new RenamedMeasure());
            RenamedSlotProbe.RunVirtualPatchIdentity("aot", new RenamedMeasure());
            RenamedSlotProbe.RunVirtualPatchOverride(new RenamedMeasure(), new RenamedMeasure());
            RenamedSlotProbe.RunVirtualSplitIdentity(new RenamedMeasure(), new RenamedMeasure());
            return;
        }

        if (args.Length == 1 && args[0] == "--renamed-slot-prefix")
        {
            RenamedSlotProbe.Run("aot", new RenamedMeasure(), true);
            return;
        }

        if (args.Length == 1 && args[0] == "--object-inheritance-oracle")
        {
            ObjectVirtualProbe.Inherited(new Slate());
            if (new ExternalObjectAttribute() is null)
                Console.WriteLine("unreachable");
            Console.WriteLine("external parent child=" + typeof(UnloadedComponentProbe).FullName);
            return;
        }
        // Native-only partial image: the CLR oracle loads Component normally.
        if (args.Length == 1 && args[0] == "--unavailable-external-parent")
        {
            var child = typeof(UnloadedComponentProbe);
            int refused = 0;
            try { _ = child.BaseType; }
            catch (PlatformNotSupportedException) { refused |= 1; }
            try { _ = child.IsSubclassOf(typeof(ArgumentException)); }
            catch (PlatformNotSupportedException) { refused |= 2; }
            try { _ = typeof(ArgumentException).IsAssignableFrom(child); }
            catch (PlatformNotSupportedException) { refused |= 4; }
            Console.WriteLine("unavailable external parent=" + refused + "/"
                + child.IsSubclassOf(typeof(object)) + "/" + typeof(object).IsAssignableFrom(child)
                + "/" + child.IsSubclassOf(typeof(string)) + "/" + typeof(string).IsAssignableFrom(child));
            return;
        }
        if (args.Length == 1 && args[0] == "--object-groups-oracle")
        {
            ObjectVirtualProbe.Groups(new Plaque(), new Slate());
            return;
        }

        // Deployment-driver modes, dispatched before any output so the classic
        // single-BPI transcript below stays byte-identical. --load-dir applies
        // a directory of *.bpi files in (patchVersion, filename) order and
        // reports how many loaded, then probes newest-wins registration: the
        // last-installed probe's type-info matches the current registration of
        // its FullName (True) while the first probe — an instance of the older
        // same-name type — keeps its original type-info (False). --load loads
        // a single BPI whose entry method is optional and probes that its
        // types registered anyway.
        if (args.Length == 2 && args[0] == "--load-dir")
        {
            int n = HotUpdate.LoadDirectory(args[1]);
            Console.WriteLine("loaded:" + n);
            Console.WriteLine(Counter.LastProbe.Describe());
            Type probe = Type.GetType("HotDirPatch.Probe");
            Console.WriteLine(probe == Counter.LastProbe.GetType());
            Console.WriteLine(probe == Counter.FirstProbe.GetType());
            return;
        }
        if (args.Length == 2 && args[0] == "--load")
        {
            HotUpdate.Load(args[1]);
            Console.WriteLine(Type.GetType("HotDirPatch.Probe") != null ? "registered" : "missing");
            return;
        }
        // A refused load publishes none of the image's types.
        if (args.Length == 2 && args[0] == "--load-refused")
        {
            try
            {
                HotUpdate.Load(args[1]);
                Console.WriteLine("loaded");
            }
            catch (NotSupportedException e)
            {
                Console.WriteLine("refused:" + e.Message);
            }
            Console.WriteLine(Type.GetType("HotGvmRow.RowProbe") is not null ? "published" : "published nothing");
            return;
        }
        // A patch whose entry prints its whole transcript.
        if (args.Length >= 2 && args[0] == "--run")
        {
            if (args.Length == 3 && args[2] == "before-renamed-slots")
                RenamedSlotProbe.BeforeBlock = 1;
            if (args.Length == 3 && args[2] == "patch-metadata-refusals")
                RenamedSlotProbe.MetadataRefusals = 1;
            HotUpdate.Run(args[1]);
            return;
        }
        // Interpreted frames join the shadow stack: set the probe request, load
        // the patch (whose entry parks a ShadowProbe in Counter.LastProbe and
        // returns silently), then drive an AOT → interp → AOT → interp call
        // chain whose deepest patch method throws; the catch back in AOT code
        // prints the trace. Under --shadow-stack the trace is EXACT and frozen
        // by gates/build-and-run-shadow-stack.sh; on a plain base the same chain
        // runs and the kind-0 PC trace must DROP the interpreter frames, never
        // misattribute them — gates/build-and-run-hotupdate-subset.sh greps that
        // no "at HotUpdatePatch." line appears while the verdict line does.
        if (args.Length == 2 && args[0] == "--shadow-trace")
        {
            Counter.ShadowProbeRequest = 1;
            HotUpdate.Load(args[1]);
            ShadowTraceScenario();
            return;
        }

        Console.WriteLine("base: start");
        Counter plain = new Counter(3);
        plain.Step = 2;
        plain.Label = "warm";
        plain.Add(2);
        Counter twice = new DoubleCounter(1);
        twice.Add(1);
        Console.WriteLine(plain.Describe());
        Console.WriteLine(twice.Describe());
        Console.WriteLine(Counter.Render(twice));
        Console.WriteLine(Counter.Squared(4));
        Console.WriteLine(Counter.TotalCounters);
        Console.WriteLine(plain.Deduct(3));
        // Exercise the array surfaces (and emit the int[] type-info the patch
        // binds by name): 1+2+3.
        Console.WriteLine(Counter.SumArray(Counter.Series(3)));
        // Emit the interface surface (RenderVia's dispatch sites + IDescribable's
        // method-slot trampolines) and exercise an AOT implementer.
        Console.WriteLine(Counter.RenderVia(new Badge("base", 9)));
        // Emit the delegate surface (IntTransform/IntSink/Describer, their
        // invokers, and the ApplyTwice/Each helpers) and exercise AOT-side
        // delegate creation + invocation so the patch binds against them.
        Console.WriteLine(Counter.ApplyTwice(Counter.Increment, 10));
        Counter.Each(Counter.Series(3), Counter.Print);
        Describer greet = Counter.Greeting;
        // Through Announce rather than inline, so the Describer-typed parameter
        // surface HotUpdateDgRecvPatch binds against is emitted. Same line printed.
        Counter.Announce(greet);
        // Emit the TypeGetter surface (creation + invocation) for the patch's
        // delegate-over-null-this probes.
        TypeGetter kind = Counter.CounterType;
        Console.WriteLine(kind().FullName);
        // Emit the closed generic surface (Holder<int>'s Value/Replace/Shape +
        // ctor, Mapper<int>'s interpreter thunk/bridge) so the patch binds
        // against them; Holder<string> comes in only via hotupdate-refs.txt.
        Holder<int> hi = new Holder<int>(4);
        hi.Replace(hi.Value() + 3);
        Console.WriteLine(hi.Value());
        Console.WriteLine(hi.Shape());
        Mapper<int> dbl = Counter.Increment;
        Console.WriteLine(dbl(20));
        // The External-BCL-exception-based QuotaEx works AOT-side: both ctor
        // shapes (the real ctor chain writes Message/inner through the
        // System.Exception intrinsic and the derived field lands), throw/catch
        // on the derived type, and an object-typed isinst whose True proves the
        // emitted type-info chains to the shared runtime Exception handle even
        // when the InvalidEnumArgumentException parent is unloaded.
        // This also emits both ctors + Describe with invokers into the base
        // image, the surface the patch's external-base section binds against.
        try
        {
            throw new QuotaEx("base quota", 7);
        }
        catch (QuotaEx e)
        {
            Console.WriteLine(e.Describe());
            object probe = e;
            Console.WriteLine(probe is InvalidEnumArgumentException && probe is ArgumentException
                && probe.GetType().BaseType == typeof(InvalidEnumArgumentException));
        }
        try
        {
            throw new QuotaEx("outer", new QuotaEx("inner cause", 5));
        }
        catch (QuotaEx e)
        {
            Console.WriteLine(e.Describe());
        }
        // The seed (see Counter.SeedQuota): park a QuotaEx where a patch can
        // pick it up through a field import alone. Prints nothing, so the
        // transcript above is unchanged.
        Counter.SeedQuota = new QuotaEx("seed", 1);
        // The delegate fixtures' surface, emitted after the seed it reads. Silent.
        Counter.EmitDelegateFixtureSurface();
        // The generic virtual receivers the patch constructs, allocated here so
        // each override is a case of its instantiation's dispatcher. Silent.
        Shelf plainShelf = new Shelf();
        Shelf glassShelf = new GlassShelf();
        ISorter sorter = new Sorter();
        if (plainShelf == glassShelf || sorter is null)
            Console.WriteLine("unreachable");
        // The base of a patch receiver, its ctor and override emitted. Silent.
        object plaque = new Plaque();
        if (plaque.ToString() != "plaque")
            Console.WriteLine("unreachable");
        _ = new Slate();
        // Receivers the base dispatches only through interfaces. Silent.
        ITagger crate = new Crate();
        ITagger steel = new SteelCrate();
        IMarker stamp = new InkStamp();
        if (crate.Tag<int>(0) == steel.Tag<int>(0) || stamp.Mark<int>(0) is null)
            Console.WriteLine("unreachable");
        IBin bin = new Bin();
        IBin glassBin = new GlassBin();
        if (bin.Hold<int>(0) == glassBin.Hold<int>(0) || bin.Name() == glassBin.Name())
            Console.WriteLine("unreachable");

        try
        {
            HotUpdate.Run(args[0]);
        }
        catch (InvalidOperationException e)
        {
            Console.WriteLine("base caught: " + e.Message);
        }
        // The loader registered the patch's types in the type-name registry,
        // so plain AOT reflection resolves them by name after the run.
        Type patched = Type.GetType("HotUpdatePatch.TaggedCounter");
        Console.WriteLine(patched != null ? patched.FullName : "patch type not registered");
        Console.WriteLine("base: done");
        if (Counter.ConcatProbe is not null)
            Console.WriteLine(Counter.ConcatProbe());
        if (Counter.GenericIntImportProbe is not null && Counter.GenericStringImportProbe is not null)
        {
            Console.WriteLine("== ordinary generic import identity ==");
            Console.WriteLine(Counter.GenericIntImportProbe());
            Console.WriteLine(Counter.GenericStringImportProbe());
            Console.WriteLine("== ordinary generic import identity end ==");
        }
        if (Counter.GenericVirtualProbe is not null)
        {
            Console.WriteLine("== generic virtual import dispatch ==");
            Console.WriteLine(Counter.GenericVirtualProbe());
            Console.WriteLine("== generic virtual import dispatch end ==");
        }
        if (Counter.GenericVirtualRowProbe is not null)
        {
            Console.WriteLine("== generic virtual import rows ==");
            Console.WriteLine(Counter.GenericVirtualRowProbe());
            Console.WriteLine("== generic virtual import rows end ==");
        }
        if (Counter.PatchShelf is not null)
            PatchReceiverReflection(Counter.PatchShelf);
        if (Counter.PatchPlaque is not null)
            PatchReceiverObjectVirtuals(Counter.PatchPlaque);
        if (Counter.PatchSlate is not null)
            ObjectVirtualProbe.Inherited(Counter.PatchSlate);
        if (Counter.PatchPlaque is not null && Counter.PatchSlate is not null)
            ObjectVirtualProbe.Groups(Counter.PatchPlaque, Counter.PatchSlate);
        if (args.Length > 1 && args[1] == "before-derived-aggregate")
            return;
        if (Counter.AggregateProbe is not null)
        {
            DerivedAggregateSubset.Run();
            Console.WriteLine(Counter.AggregateProbe());
        }
        if (Counter.InitializerProbe is not null)
            Console.WriteLine(Counter.InitializerProbe());
        if (args.Length > 1 && args[1] == "before-type-getter-signature")
            return;
        if (Counter.TypeGetterSignatureProbe is not null)
            Console.WriteLine(Counter.TypeGetterSignatureProbe());
        if (Counter.BindingIdentityProbe is not null)
            Console.WriteLine(Counter.BindingIdentityProbe());
        if (Counter.FilterProbe is not null)
            Console.WriteLine(Counter.FilterProbe());
        if (Counter.InterfaceProbe is not null)
            Console.WriteLine(Counter.InterfaceProbe());
        if (Counter.InterfaceBindingProbe is not null)
            Console.WriteLine(Counter.InterfaceBindingProbe());
    }

    private static string Describe(MethodInfo method)
    {
        return method.DeclaringType!.Name + "." + method.Name + "[" + method.GetGenericArguments()[0].Name + "]";
    }

    // A patch receiver runs its nearest AOT ancestor's generic virtual override.
    // A method group over it reports that override; a reflection binding reports
    // the row it was given and equals a binding of the override.
    private static void PatchReceiverReflection(Shelf frost)
    {
        Console.WriteLine("== generic virtual reflection over a patch receiver ==");
        MethodInfo row = typeof(Shelf).GetMethod("Label")!.MakeGenericMethod(typeof(int));
        MethodInfo over = typeof(GlassShelf).GetMethod("Label")!.MakeGenericMethod(typeof(int));
        var viaRow = (Labeler)Delegate.CreateDelegate(typeof(Labeler), frost, row);
        var viaOverride = (Labeler)Delegate.CreateDelegate(typeof(Labeler), frost, over);
        Console.WriteLine(Describe(viaRow.Method) + " " + viaRow(7));
        Console.WriteLine(Describe(viaOverride.Method) + " " + viaOverride(8));
        Console.WriteLine(viaRow.Equals(viaOverride) + " " + viaOverride.Equals(viaRow)
            + " " + (viaRow.GetHashCode() == viaOverride.GetHashCode()));
        Labeler bound = frost.Label<int>;
        Console.WriteLine(Describe(bound.Method) + " " + bound(9));
        Console.WriteLine("== generic virtual reflection over a patch receiver end ==");
    }

    private static string Named(MethodInfo? method)
    {
        return method is null ? "null" : method.DeclaringType + "." + method.Name;
    }

    // A patch type runs its nearest AOT ancestor's Object virtuals. A delegate
    // over a patch receiver bound to one by reflection reports the Object row it
    // was given; a by-name lookup on the patch type finds the ancestor's override.
    private static void PatchReceiverObjectVirtuals(object plaque)
    {
        Console.WriteLine("== object virtuals over a patch receiver ==");
        MethodInfo toString = typeof(object).GetMethod("ToString")!;
        var viaRow = (Describer)Delegate.CreateDelegate(typeof(Describer), plaque, toString);
        Console.WriteLine(Named(viaRow.Method) + " " + viaRow());
        Console.WriteLine(Named(plaque.GetType().GetMethod("ToString")));
        Console.WriteLine("== object virtuals over a patch receiver end ==");
    }

    // The AOT half of the interleave chain, kept out of Main so the trace
    // carries a non-Main AOT frame between Main and the patch frames.
    // Counter.Render dispatches Describe on the patch-constructed probe; the
    // interpreted override re-enters AOT through Counter.RenderVia, which
    // dispatches onto a second patch type whose Describe throws — and the catch
    // lands here, in AOT code. The verdict line prints in BOTH flag states (the
    // plain-base negative arm greps for it); e.StackTrace is the exact kind-1
    // text under --shadow-stack and whatever kind-0 captured (possibly null — an
    // empty line) on a plain base.
    private static void ShadowTraceScenario()
    {
        try
        {
            Console.WriteLine(Counter.Render(Counter.LastProbe));
        }
        catch (InvalidOperationException e)
        {
            Console.WriteLine("caught: " + e.Message);
            Console.WriteLine("interleaved trace:");
            Console.WriteLine(e.StackTrace);
            Console.WriteLine("shadow-trace: caught in AOT base");
        }
    }
}
