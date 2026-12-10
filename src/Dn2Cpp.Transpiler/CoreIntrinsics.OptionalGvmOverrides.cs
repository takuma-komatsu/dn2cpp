namespace Dn2Cpp;

internal static partial class CoreIntrinsics
{
    /// <summary>Generic virtual methods with optional overrides: an override only
    /// specializes the declaration's own body for its receiver. While a row's
    /// const-folded getter (<see cref="ConstFoldedGetter"/>) folds to true, a
    /// dispatcher of the method runs that body in place of an override, which it then
    /// does not reach (Compilation.ReachGvmImpl): for every receiver at value-type
    /// method arguments, else for a receiver whose override a listed type declares. A
    /// row names definitions of one assembly by metadata name, nested levels joined by
    /// '+'.
    ///
    /// Enumerable+Iterator`1.Select: each override instantiates a fused iterator per
    /// receiver and result type whether or not that receiver runs. While
    /// Enumerable.IsSizeOptimized holds, the one virtual caller, Enumerable.Select,
    /// wraps a value-type result itself, so a dispatcher at one never runs; the
    /// transpiler still reaches it because typeof(TResult).IsValueType does not fold in
    /// shared code.
    ///
    /// A listed override fuses Select over an iterator whose own enumeration runs no
    /// selector, a Where or OfType iterator: in TryGetNonEnumeratedCount, Count, First,
    /// Last, ElementAt and Skip, Select's own iterator over that receiver answers as
    /// the fused iterator does and runs each predicate and selector as often. The Array
    /// and List Where iterators, whose fused iterators search Last from the end, run
    /// only in the speed-optimized variant, which keeps every override. Every other
    /// override stays a case: the Range and Skip/Take iterators answer counts, element
    /// access and Skip from their source, and the Select and Where-then-Select
    /// iterators compose selectors, so the fused iterator's Last and ElementAt run the
    /// inner selector once.</summary>
    private static readonly (string Assembly, string Type, string Method, int Arity, string GetterType, string Getter, string[] Overrides)[] s_optionalGvmOverrides =
    {
        ("System.Linq", "System.Linq.Enumerable+Iterator`1", "Select", 1, "System.Linq.Enumerable", "get_IsSizeOptimized", new[]
        {
            "System.Linq.Enumerable+IEnumerableWhereIterator`1",
            "System.Linq.Enumerable+ArrayWhereIterator`1",
            "System.Linq.Enumerable+ListWhereIterator`1",
            "System.Linq.Enumerable+OfTypeIterator`1",
        }),
    };

    /// <summary>The <see cref="s_optionalGvmOverrides"/> row naming generic virtual
    /// method <paramref name="gvm"/>'s definition, with its index, or null. Reads
    /// metadata only, so every compilation gives the same answer.</summary>
    internal static (int Row, string GetterType, string Getter, string[] Overrides)? OptionalGvmOverrides(MethodInfo gvm)
    {
        for (int i = 0; i < s_optionalGvmOverrides.Length; i++)
        {
            var row = s_optionalGvmOverrides[i];
            if (gvm.Name != row.Method || gvm.Handle.IsNil || gvm.Module.AssemblyName != row.Assembly)
                continue;
            var reader = gvm.Module.Reader;
            var definition = reader.GetMethodDefinition(gvm.Handle);
            if (definition.GetGenericParameters().Count == row.Arity
                && RawSignatureProvider.TypeDefinitionName(reader, definition.GetDeclaringType()) == row.Type)
                return (i, row.GetterType, row.Getter, row.Overrides);
        }
        return null;
    }
}
