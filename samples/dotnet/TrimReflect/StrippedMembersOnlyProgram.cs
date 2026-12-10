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
