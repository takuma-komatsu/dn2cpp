using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
namespace OrdinaryReflectionTypeLeaves;
static class Program
{
    private sealed class AnnotatedFields<T, U> where T : class where U : class?
    {
        public string? Optional = null;
        [AllowNull] public T Required = default!;
        public U Loose = default!;
    }

    private static void Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        Console.WriteLine("== ordinary reflection type leaves ==");
        AttributeTypePropertySubset.Program.Run();
        ReflectAttrBoxedSubset.Program.Run();
        ReflectRuntimeTypeParitySubset.Program.Run();
        ReflectAssemblyErrorSubset.Program.Run();
        Console.WriteLine("ordinary reflection type leaves end");
        if (args.Length > 0 && args[0] == "before-attribute-chain")
            return;
        AttributeTypePropertySubset.ChainedTypes.Run();
        if (args.Length > 0 && args[0] == "before-nested-generic-names")
            return;
        NestedGenericTypeNameSubset.Program.Run();
        if (args.Length > 0 && args[0] == "before-property-accessors")
            return;
        PropertyAccessorRowsSubset.Run();
        if (args.Length > 0 && args[0] == "before-attribute-display-code-units")
            return;
        ReflectAttrBoxedSubset.Program.RunSurrogateDisplays();
        if (args.Length > 0 && args[0] == "before-exception-object-members")
            return;
        ReflectRuntimeTypeParitySubset.Program.RunExceptionMembers();
        if (args.Length > 0 && args[0] == "before-assembly-name-validation")
            return;
        ReflectAssemblyErrorSubset.Program.RunAssemblyNameValidation();
        if (args.Length > 0 && args[0] == "before-attribute-construction-order")
            return;
        AttributeConstructionOrderSubset.Program.Run();
        if (args.Length > 0 && args[0] == "before-array-object-types")
            return;
        ReflectRuntimeTypeParitySubset.Program.RunArrayObjectTypes();
        if (args.Length > 0 && args[0] == "before-method-attribute-inheritance")
            return;
        MethodAttributeInheritanceSubset.Program.Run();
        if (args.Length > 0 && args[0] == "before-metadata-definition-identity")
            return;
        MetadataDefinitionSubset.Program.Run();
        if (args.Length > 0 && args[0] == "before-collectibility")
            return;
        CollectibilitySubset.Program.Run();
        ReflectRuntimeTypeParitySubset.Program.RunAssemblyReferences();
        ReflectAttrBoxedSubset.Program.RunConstructorArguments();
        var context = new NullabilityInfoContext();
        var fields = typeof(AnnotatedFields<string, string>);
        var optional = context.Create(fields.GetField(nameof(AnnotatedFields<string, string>.Optional))!);
        var required = context.Create(fields.GetField(nameof(AnnotatedFields<string, string>.Required))!);
        var loose = context.Create(fields.GetField(nameof(AnnotatedFields<string, string>.Loose))!);
        Console.WriteLine("field nullability=" + optional.WriteState + "/" + required.ReadState + "/" + required.WriteState + "/" + loose.WriteState);
        CollectibilitySubset.Program.RunAssembly();
        if (args.Length > 0 && args[0] == "before-type-layout")
            return;
        TypeLayoutSubset.Program.Run();
        UnicodeTypeNames();

        var local = new Outer.Box<int>();
        var other = new NestedGenericTypeNameSubset.Outer.Box<int>();
        Console.WriteLine("nested generic namespaces distinct=" + (local.GetType() != other.GetType()));
    }

    private static void UnicodeTypeNames()
    {
        Console.WriteLine("== Unicode type names ==");
        CheckName("latin", typeof(Caf\u00e9));
        CheckName("cjk", typeof(\u6771\u4eac));
        CheckName("nested array", typeof(Caf\u00e9.\u6771\u4eac[]));

        Type latin = typeof(Caf\u00e9);
        Console.WriteLine("qualified: " + (Type.GetType(latin.AssemblyQualifiedName!) == latin));
        const string folded = "ordinaryreflectiontypeleaves.CAF\u00e9";
        Console.WriteLine("ASCII fold: " + (Type.GetType(folded, false, true) == latin)
            + "/" + (latin.Assembly.GetType(folded, false, true) == latin));

        // Its byte length exceeds the inline buffer even though its UTF-16 length does not.
        string missing = new string('\u6771', 100);
        Console.WriteLine("long miss: " + (Type.GetType(missing) is null)
            + "/" + (latin.Assembly.GetType(missing) is null));
        Console.WriteLine("Unicode type names end");
    }

    private static void CheckName(string label, Type expected)
    {
        string name = expected.FullName!;
        Console.WriteLine(label + ": " + (Type.GetType(name) == expected)
            + "/" + (expected.Assembly.GetType(name) == expected));
    }
}

static class Outer
{
    internal sealed class Box<T> { }
}

sealed class Caf\u00e9
{
    public sealed class \u6771\u4eac { }
}

sealed class \u6771\u4eac { }
