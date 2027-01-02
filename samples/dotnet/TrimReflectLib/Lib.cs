using System;

namespace TrimReflectLib
{
    // The library half of the reflection trimming bucket. Every type here stands in for a
    // FRAMEWORK type as the trim sees one: outside the app module, reached only through the
    // `object`-returning factories below. That the app never NAMES them is what makes them
    // strippable — the app module is kept whole, and a typeof / `is` / cast would keep a
    // library type too (which is what LibKept pins from the other side) — so this bucket
    // needs two assemblies and the app must meet these as `object`.

    // The app DOES name this one, which keeps it: an interface's members live nowhere but
    // its own table, so a stripped interface breaks a GetInterfaces()-then-GetMethods()
    // walk. It carries both a method and a property so the app can reach LibWidget's Twice
    // and Tag through the interface slot WITHOUT naming the concrete type — which is how a
    // member lands in the reflection table of a type that still strips.
    public interface ILibThing
    {
        int Twice(int x);
        string Tag { get; }
    }

    // Stripped: met only as `object`, so its field/method/property tables go and every
    // read of them throws.
    public class LibWidget : ILibThing
    {
        public int Amount;
        private string _tag = "lib";
        public string Tag => _tag;
        public int Twice(int x) => x * 2;
        public LibWidget() { }
        public LibWidget(int a) { Amount = a; }
        public override string ToString() => "LibWidget(" + Amount + "," + _tag + ")";
    }

    // Stripped, and NOT covered by the --reflection-root that names LibWidget: a root keeps
    // exactly the type it names, and this is what proves it keeps no more. The app must
    // reflect over it through enumerations and fields only — reaching a member by name
    // would keep the type and defeat the strip.
    public class LibGadget
    {
        public int Size;
        public int Half() => Size / 2;
        public LibGadget() { }
        public LibGadget(int s) { Size = s; }
        public override string ToString() => "LibGadget(" + Size + ")";
    }

    // Stripped, and rootable only by its ARITY-STRIPPED definition name
    // ("TrimReflectLib.LibBox"): a closed instantiation's full name has its type arguments
    // mangled into it, which is not a name anyone can be expected to guess.
    public class LibBox<T>
    {
        public enum Kind { Value }

        public T Value;
        public T Get() => Value;
        public LibBox() { }
        public LibBox(T v) { Value = v; }
        public override string ToString() => "LibBox(" + Value + ")";
    }

    // A stripped ENUM: enum members live in their own table, not in member metadata, so
    // ToString()/GetNames keep answering while the field/method/property surface goes.
    public enum LibColor
    {
        Red = 1,
        Green = 2,
    }

    // Named by no type token: a kept app type's reflected field names it first, after
    // the keep set is final.
    public enum LibShade
    {
        Dark = 1,
        Light = 2,
    }

    // The base of an APP class (TrimReflect.DerivedWidget), kept by the keep-set's
    // base-chain closure rather than by anything naming it: the runtime collectors walk
    // `for (ti = type; ti; ti = ti->base)` and test the stripped bit at every level.
    // Reflecting over the inherited Ping() from the app asserts the closure is still there.
    public class LibBase
    {
        public int Inherited;
        public int Ping() => 1;
    }

    // The positive control: a library type the app names with a typeof. A token keeps a
    // library type's metadata exactly as being in the app module does.
    public class LibKept
    {
        public int Keeper;
        public int Echo(int x) => x;
    }

    // These library members are found only by runtime strings, never by allocation.
    public sealed class LibRuntimeNameFeedHolder
    {
        public ILibProducer<Attribute>[] Feeds { get; set; }
    }

    public static class LibLookupOperations
    {
        public static int Value => 17;
        public static int Number = 19;
        public static int Read(string value) => 23;
        private static int Hidden() => 31;
    }

    // Delegate.Method keeps selected declarations on library receivers met only
    // through their bases. Inheriting a declaration does not keep a receiver.
    public class LibShape
    {
        public virtual string Kind() => "shape";
    }

    public class LibSquare : LibShape { }

    public class LibCircle : LibShape
    {
        public override string Kind() => "circle";
    }

    public class LibDisc : LibCircle { }

    public class LibGvmShape
    {
        public virtual string Kind<T>() => "gvm-base";
    }

    public class LibGvmLeaf : LibGvmShape
    {
        public override string Kind<T>() => "gvm-leaf";
    }

    public interface IDefaultKind
    {
        string Kind() => "base";
    }

    public interface IUnusedDefaultKind : IDefaultKind { }

    public interface IChosenDefaultKind : IDefaultKind
    {
        string IDefaultKind.Kind() => "chosen";
    }

    public class LibUnusedDefault : IUnusedDefaultKind { }

    public class LibChosenDefault : IChosenDefaultKind { }

    // Object bindings keep LibLabel's overrides; inheriting them does not keep
    // LibPlainLabel, and inheriting Object's body does not keep LibBare.
    public class LibLabel
    {
        public override string ToString() => "label";
        public override int GetHashCode() => 7;
    }

    public class LibPlainLabel : LibLabel { }

    public class LibBare { }

    // Receivers without a recorded Delegate.Method case: a MakeGenericType
    // instantiation of LibGenericKind<T>, and LibGvmPlain, which inherits the generic
    // virtual body its base declares. Both can strip.
    public interface ILibKind
    {
        string Kind();
    }

    public class LibGenericKind<T> : ILibKind
    {
        public string Kind() => "generic-kind";
    }

    public class LibProfileBase
    {
        public string FixedName() => "fixed";
    }

    public class LibProfileGenericBase<T> : LibProfileBase
    {
        public T Echo(T value) => value;
    }

    public sealed class LibProfileDerived<T> : LibProfileGenericBase<T> { }

    public class LibGvmPlain : LibGvmShape { }

    public interface ILibTemplateGvm
    {
        string GenericKind<U>();
    }

    public class LibTemplateRead<T> : ILibKind, ILibTemplateGvm
    {
        public string Kind() => "library:" + typeof(T).Name;
        public virtual string GenericKind<U>() => typeof(T).Name + "/" + typeof(U).Name;
    }

    public sealed class LibEventOwner
    {
        public event System.Action Tick;
    }

    // Only the schemas' property types name ILibProducer<T>.
    public interface ILibSource { }

    public interface ILibProducer<out T> : ILibSource { }

    public sealed class LibObjectProducer : ILibProducer<object> { }

    public sealed class LibTextProducer : ILibProducer<string> { }

    public sealed class LibProducerSchema
    {
        public ILibProducer<object>[] Producers => null;
    }

    public class LibAnimal { }

    // Only LibCatProducer's interface names LibCat.
    public sealed class LibCat : LibAnimal { }

    public sealed class LibCatProducer : ILibProducer<LibCat> { }

    public sealed class LibAnimalSchema
    {
        public ILibProducer<LibAnimal>[] Producers => null;
    }

    public interface ILibFeed<out T> : ILibSource
    {
        T Get();
    }

    public sealed class LibIntFeed : ILibFeed<int> { public int Get() => 1; }
    public sealed class LibTextFeed : ILibFeed<string> { public string Get() => "text"; }

    public sealed class LibFeedSchema
    {
        public ILibFeed<object>[] Values => null;
    }

    public sealed class LibFeedHolder
    {
        public ILibFeed<System.Delegate> Single { get; set; }
        public LibSignaturePayload<string> Payload;
        public LibSignaturePayload<string>[] Payloads;
    }

    public sealed class LibPartSource { public LibPart<int> Part() => null; }
    public sealed class LibPart<T> { }

    public class LibSignatureBase { public virtual string Describe() => "base"; }
    public sealed class LibSignaturePayload<T> : LibSignatureBase
    {
        public override string Describe() => typeof(T).Name;
    }

    public static class Factory
    {
        // Each returns `object`, never the concrete type: the app's IL must not name what
        // the strip probes are about to reflect over.
        public static object Make() => new LibWidget(7);

        // Reaches the parameterless ctor so Activator.CreateInstance(Type) has one to find:
        // an unreached ctor is tree-shaken, which is independent of trimming.
        public static object MakeDefault() => new LibWidget();

        public static object MakeGadget() => new LibGadget(9);
        public static object MakeGadgetDefault() => new LibGadget();

        public static object MakeBox() => new LibBox<int>(5);
        public static object MakeBoxDefault() => new LibBox<int>();

        public static object MakeColor() => LibColor.Green;

        public static LibShape MakeSquare() => new LibSquare();
        public static LibShape MakeCircle() => new LibCircle();
        public static LibShape MakeDisc() => new LibDisc();
        public static LibGvmShape MakeGenericShape() => new LibGvmLeaf();
        public static IDefaultKind MakeUnusedDefault() => new LibUnusedDefault();
        public static IDefaultKind MakeChosenDefault() => new LibChosenDefault();
        public static object MakeLabel() => new LibLabel();
        public static object MakePlainLabel() => new LibPlainLabel();
        public static object MakeBare() => new LibBare();
        public static object MakeEvent()
        {
            var owner = new LibEventOwner();
            owner.Tick += null;
            owner.Tick -= null;
            return owner;
        }
        public static LibGvmShape MakePlainGenericShape() => new LibGvmPlain();
    }
}
