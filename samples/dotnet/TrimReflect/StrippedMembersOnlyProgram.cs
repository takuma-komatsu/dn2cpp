using System;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using TrimReflectLib;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

Console.WriteLine("== isolated stripped member metadata ==");
object widget = Factory.Make();
ILibThing thing = (ILibThing)widget;
Console.WriteLine("direct interface=" + thing.Twice(21) + "/" + thing.Tag);
Read("widget methods", () => "any=" + (widget.GetType().GetMethods().Length > 0));
Read("widget field", () => "found=" + (widget.GetType().GetField("Amount") != null));
Read("widget property", () => "found=" + (widget.GetType().GetProperty("Tag") != null));
Read("widget name bind", () => ((Func<int, int>)Delegate.CreateDelegate(typeof(Func<int, int>), widget, "Twice"))(21).ToString());
object gadget = Factory.MakeGadget();
Read("gadget methods", () => "any=" + (gadget.GetType().GetMethods().Length > 0));
Read("gadget field", () => "found=" + (gadget.GetType().GetField("Size") != null));
object box = Factory.MakeBox();
Read("box methods", () => "any=" + (box.GetType().GetMethods().Length > 0));
Read("box field", () => "found=" + (box.GetType().GetField("Value") != null));
Console.WriteLine("isolated stripped member metadata end");
// Stripped member tables do not decide whether a type has an initializer to run.
Read("gadget class constructor", () => { RuntimeHelpers.RunClassConstructor(gadget.GetType().TypeHandle); return "ran"; });
// A parameter hides the type from initializer retention, so System.Enum's handle
// refuses where the CLR runs its initializer.
Read("enum base class constructor", () => InitializerMatchesRuntime(typeof(DayOfWeek).BaseType));
// A stripped type's nested-type table can be partial, so GetMember refuses it too.
Read("gadget nested types", () => "count="
    + gadget.GetType().GetMember("*", MemberTypes.NestedType, BindingFlags.Public | BindingFlags.DeclaredOnly).Length);
// Trimming keeps a constructor table only for a rooted or recognized construction
// owner; both types here are factory results.
Read("gadget constructors", () => "any=" + (gadget.GetType().GetConstructors().Length > 0));
Read("widget constructors", () => "any=" + (widget.GetType().GetConstructors().Length > 0));
// A root on an interface that only a runtime name reaches keeps its implementers' rows.
Read("rooted interface", () => "instance="
    + (Type.GetType(RootedInterfaceName()) is { } rooted && rooted.IsInstanceOfType(new RootedKind())));
// An array of an interface only a reflected property type names still checks its
// element's base interface and covariant stores.
Read("reflected interface array", ReflectedInterfaceArray);
// A covariant store into such an array checks a class argument through its base chain.
Read("reflected interface argument", ReflectedInterfaceArgument);
// Argument binding refuses a trimmed constructor table: without its rows nothing
// shows that no constructor matches.
Read("gadget activation", () => "made=" + Activator.CreateInstance(gadget.GetType(), 3));

static void Read(string label, Func<string> read)
{
    try
    {
        Console.WriteLine(label + " -> " + read());
    }
    catch (PlatformNotSupportedException exception)
    {
        Console.WriteLine(label + " -> PNSE: " + exception.Message);
    }
}

static string InitializerMatchesRuntime(Type type)
{
    bool refused = false;
    try { RuntimeHelpers.RunClassConstructor(type.TypeHandle); }
    catch (PlatformNotSupportedException) { refused = true; }
    return "matches runtime=" + (refused != RuntimeFeature.IsDynamicCodeCompiled);
}

static string RootedInterfaceName() => "TrimReflectLib.ILibKind, TrimReflectLib";

static string ReflectedInterfaceArray()
{
    GC.KeepAlive(new LibProducerSchema());
    PropertyInfo property = typeof(LibProducerSchema).GetProperty(ProducersName());
    object[] array = (object[])Array.CreateInstanceFromArrayType(property.PropertyType, 2);
    array[0] = new LibObjectProducer();
    string store;
    try
    {
        array[1] = new LibTextProducer();
        store = "stored";
    }
    catch (ArrayTypeMismatchException)
    {
        store = "mismatch";
    }
    return "source=" + (array is ILibSource[]) + "/" + store;
}

static string ReflectedInterfaceArgument()
{
    GC.KeepAlive(new LibAnimalSchema());
    PropertyInfo property = typeof(LibAnimalSchema).GetProperty(ProducersName());
    object[] array = (object[])Array.CreateInstanceFromArrayType(property.PropertyType, 1);
    string store;
    try
    {
        array[0] = new LibCatProducer();
        store = "stored";
    }
    catch (ArrayTypeMismatchException)
    {
        store = "mismatch";
    }
    return "instance=" + property.PropertyType.GetElementType().IsInstanceOfType(new LibCatProducer()) + "/" + store;
}

static string ProducersName() => "Producers";

sealed class RootedKind : ILibKind
{
    public string Kind() => "rooted";
}
