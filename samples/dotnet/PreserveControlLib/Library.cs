using System;
using Dn2Cpp.Scripting;

namespace PreserveControlLib;

public static class DependencyOnly
{
    public static int DependencyOnlyMethod() => 41;
}

public static class Live
{
    public static string Value() => "preserve control";
    public static void UnusedPublic() => Console.WriteLine("unused-public");
}

public class PreserveAttribute : Attribute
{
}

public sealed class DerivedPreserveAttribute : PreserveAttribute
{
}

public sealed class AttributeMembers
{
    [Dn2Cpp.Scripting.Preserve]
    private AttributeMembers(int ignored) => Console.WriteLine("attribute-constructor");

    [Dn2Cpp.Scripting.Preserve]
    private static void BuiltInMethod() => Console.WriteLine("built-in");

    [PreserveControlLib.Preserve]
    private static void SameNameMethod() => Console.WriteLine("same-name");

    [DerivedPreserve]
    private static void DerivedMethod() => Console.WriteLine("derived");

    [PreserveCollision.Duplicate]
    private static void AssemblyAwareDerivedMethod() => Console.WriteLine("assembly-aware-derived");

    [Preserve]
    private static int PreservedField;

    [Preserve]
    private static int PreservedProperty
    {
        get { Console.WriteLine("property-get"); return PreservedField; }
        set { Console.WriteLine("property-set"); PreservedField = value; }
    }

    [Preserve]
    private static event Action PreservedEvent
    {
        add { Console.WriteLine("event-add"); }
        remove { Console.WriteLine("event-remove"); }
    }

    private static void DroppedMethod() => Console.WriteLine("drop");
}

[Dn2Cpp.Scripting.Preserve]
public sealed class TypeTarget
{
    public TypeTarget()
    {
        Console.WriteLine("type-ctor");
    }

    private void NotKeptByTypeAttribute() => Console.WriteLine("type-method-drop");
}

[Dn2Cpp.Scripting.Preserve]
public delegate void PreservedDelegate(int value);

public sealed class XmlMembers
{
    private static void XmlMethod() => Console.WriteLine("xml-method");

    private static void XmlOverload() => SignatureNoArgMarker();
    private static void XmlOverload(int value) => SignatureIntMarker();
    private static void SignatureNoArgMarker() => Console.WriteLine("signature-no-arg");
    private static void SignatureIntMarker() => Console.WriteLine("signature-int");

    private int XmlProperty
    {
        get { Console.WriteLine("xml-property-get"); return 0; }
        set { Console.WriteLine("xml-property-set"); }
    }

    private event Action XmlEvent
    {
        add { Console.WriteLine("xml-event-add"); }
        remove { Console.WriteLine("xml-event-remove"); }
    }
}

public sealed class ConditionalUsed
{
    private static void ConditionalUsedMarker() => ConditionalChainLeaf();
    private static void ConditionalChainLeaf() => Console.WriteLine("conditional-used-chain");
}

public sealed class ConditionalUnused
{
    private static void ConditionalUnusedMarker() => ConditionalUnusedChainLeaf();
    private static void ConditionalUnusedChainLeaf() => Console.WriteLine("conditional-unused-chain");
}

public sealed class ConditionalEarlier
{
    private static void ConditionalEarlierMarker() => Console.WriteLine("conditional-earlier");
}

public sealed class ConditionalFieldRoot
{
    private ConditionalEarlier earlier;
    private ConditionalLater later;
    private ConditionalGeneric<int> generic;
}

public sealed class ConditionalLater
{
    private static void ConditionalLaterMarker() => Console.WriteLine("conditional-later");
}

public sealed class ConditionalGeneric<T>
{
    private static void ConditionalGenericMarker() => Console.WriteLine(typeof(T).Name);
}

public sealed class WildcardMembers
{
    private static void WildcardMethod() => SelectedChainLeaf();
    private static void SelectedChainLeaf() => Console.WriteLine("wildcard-chain");
    private static void NotSelected() => Console.WriteLine("wildcard-drop");
}

public sealed class FieldsModePayload
{
}

public sealed class FieldsMode
{
    private FieldsModePayload Payload;
    private static void FieldsModeMethodDrop() => Console.WriteLine("fields-mode-drop");
}

public sealed class FieldSignatureType
{
}

public sealed class SignatureMembers
{
    private FieldSignatureType SignatureField;

    private int SignatureProperty
    {
        get { SignaturePropertyGetMarker(); return 0; }
        set { SignaturePropertySetMarker(); }
    }

    private event Action SignatureEvent
    {
        add { SignatureEventAddMarker(); }
        remove { SignatureEventRemoveMarker(); }
    }

    private static void SignaturePropertyGetMarker() => Console.WriteLine("signature-property-get");
    private static void SignaturePropertySetMarker() => Console.WriteLine("signature-property-set");
    private static void SignatureEventAddMarker() => Console.WriteLine("signature-event-add");
    private static void SignatureEventRemoveMarker() => Console.WriteLine("signature-event-remove");
}

public sealed class FeatureMembers
{
    private static void ComMethod() => Console.WriteLine("feature-com");
    private static void SreMethod() => Console.WriteLine("feature-sre");
}

public static class Outer
{
    public sealed class Nested<T>
    {
        private static void GenericMethod() => Console.WriteLine("generic-method");
    }
}

public interface ILateInit
{
    string InitializeAll();
}

// The DI-container shape: the concrete service below exists only through
// late-bound construction, and its interface implementation is an explicit one
// on an abstract base with a virtual hook.
public abstract class LateInitBase : ILateInit
{
    string ILateInit.InitializeAll() => "base:" + OnInit();
    protected virtual string OnInit() => "default";
}

[Dn2Cpp.Scripting.Preserve]
public sealed class LateInitService : LateInitBase
{
    protected override string OnInit() => "service";
}

public interface IPreservedShow
{
    string Show();
}

// Structs only reflection boxes: nothing boxes them statically, so each box comes
// from a preserved member's return or field value, or from Activator.
public struct PreservedPoint : IPreservedShow
{
    public int V;

    public string Show() => "point:" + V;
}

[Dn2Cpp.Scripting.Preserve]
public struct PreservedMade : IPreservedShow
{
    public int V;

    public string Show() => "made:" + V;
}

public sealed class PreservedBoxes
{
    [Dn2Cpp.Scripting.Preserve]
    private static PreservedPoint Field = new PreservedPoint { V = 5 };

    [Dn2Cpp.Scripting.Preserve]
    private static PreservedPoint Point => new PreservedPoint { V = 6 };

    [Dn2Cpp.Scripting.Preserve]
    private static PreservedPoint Make() => new PreservedPoint { V = 7 };
}

// Structs a preserved method writes back through an out argument or returns by
// reference: nothing boxes these statically either.
public struct PreservedFilled : IPreservedShow
{
    public int V;

    public string Show() => "filled:" + V;
}

public struct PreservedLent : IPreservedShow
{
    public int V;

    public string Show() => "lent:" + V;
}

public sealed class PreservedWrites
{
    private static readonly PreservedLent[] Lent = { new PreservedLent { V = 9 } };

    [Dn2Cpp.Scripting.Preserve]
    private static void Fill(out PreservedFilled filled) => filled = new PreservedFilled { V = 8 };

    [Dn2Cpp.Scripting.Preserve]
    private static ref PreservedLent Lend() => ref Lent[0];
}

public static class UnusedType
{
    public static void UnusedMethod() => Console.WriteLine("unused-type");
}

public sealed class BodilessExternCtor
{
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)]
    public extern BodilessExternCtor();
}

public sealed class BodilessExternStrippedCtor
{
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)]
    public extern BodilessExternStrippedCtor();
}

public sealed class StaticLookupTarget
{
    public readonly int Value;
    static StaticLookupTarget() { }
    public StaticLookupTarget() => Value = 31;
}

public sealed class NamedParamsCtor
{
    public readonly int[] Values;
    public NamedParamsCtor(params int[] values) => Values = values;
}
