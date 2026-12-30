using System;
using System.Globalization;

namespace BoxingPrimitives
{
    // Consolidated gate driver: boxing a PRIMITIVE value type — what `box` /
    // `unbox.any` do to a type the runtime models as an intrinsic rather than as an
    // emitted class, and what the Object virtuals recover from the resulting handle.
    // Each section keeps its own namespace so any name-sensitive output stays
    // identical to the standalone gate it came from; each is run in order below.
    //
    // Sections that assert something other than "boxing works":
    //   * BoxedComparableSubset's tail is a DEVIRTUALIZATION test (the unconstrained
    //     `(IComparable<T>)box.CompareTo` form, and the Comparer<T>.Default ordering
    //     real .NET routes through ObjectComparer<T>), ending in the one case that
    //     must throw on both sides — Vector128<T>, which is not orderable.
    //   * PrimitiveCompareHashSubset is an EMIT-ONLY intercept test (Int32/UInt32 are
    //     already intrinsic types, so reachability was already cutting the BCL
    //     bodies): int/uint CompareTo returning the SIGN rather than the difference,
    //     and the int/long/ulong/IntPtr GetHashCode folds. It is exercised through
    //     comparer lambdas as well as direct calls, because that is the shape
    //     dn2cpp's own catch-clause and flag-enum sorts reach it in.
    //   * BoxedBuiltinItfDispatchSubset is a RUNTIME ITABLE test: the
    //     boxed-built-in slot tables dn2cpp_resolve_interface_walk's last arm hands
    //     back, asserted against the type TEST that admits the same pairs. It also
    //     pins dn2cpp_object_compare's Decimal / date-time ordering arms, which
    //     nothing else in the suite reaches.
    //   * BoxedNegativeItfSubset is the NEGATIVE half of that itable test: an
    //     interface a boxed primitive does not implement must answer False. The
    //     positive matrix cannot see a test that over-admits, and the arm such a
    //     test lets run reads the box payload as a type pointer.
    //   * ConstrainedObjectEqualsSubset is the RECEIVER side of the same hazard:
    //     `constrained. !T; callvirt object::Equals(object)` hands the helper a
    //     managed pointer to the raw value, so a receiver left unboxed there is its
    //     own bits read as a type-info. Every T kind that reaches the prefix.
    //   * PrimitiveObjectCompareSubset covers both primitive CompareTo siblings:
    //     typed order and the object overload's null/type checks.
    //   * PrimitiveEqualsObjectSubset covers exact-type boxed payload equality for
    //     every non-floating primitive value type; typed Equals(T) stays separate.
    //   * MouthAgreementSubset is a MOUTH-AGREEMENT test over three surfaces
    //     that are not boxing at heart: a boxed enum's cut ISpanFormattable.TryFormat
    //     against its IFormattable text, the self-instantiated IComparable<T>/
    //     IEquatable<T> type test against the dispatch it must admit, and the date
    //     family's format specifier through all four of its mouths (interpolation
    //     hole, string.Format hole, IFormattable, ISpanFormattable). It is also the
    //     only coverage of the runtime's 64-bit enum member table.
    //   * BoxedClrRelationSubset asks the CLR interfaces a boxed built-in implements
    //     beyond its dispatch arm — generic math, parsing, UTF-8 formatting and
    //     serialization — through the type test and IsAssignableFrom, String's through
    //     reflection alone, and calls IUtf8SpanFormattable.TryFormat through the
    //     interface.
    //   * UnboxPointerStoreSubset writes a narrow value into its box through
    //     Unsafe.Unbox and asks every reader of the payload for it.
    internal static class Program
    {
        private static void Main(string[] args)
        {
            // Pin both cultures first: gate output must not depend on the host locale (see AGENTS.md).
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            if (args.Length > 0 && args[0] == "nonescaping-box-allocations")
            {
                NonescapingBoxSubset.Program.ReportNativeAllocations();
                return;
            }

            // Order is load-bearing: it is the order the sections' output blocks are
            // asserted to appear in.
            BoxPrimitiveSubset.Program.Run();
            IntPtrBox.Program.Run();
            BoxedComparableSubset.Program.Run();
            PrimitiveCompareHashSubset.Program.Run();
            BoxedBuiltinItfDispatchSubset.Program.Run();
            MouthAgreementSubset.Program.Run();
            BoxedNegativeItfSubset.Program.Run();
            ConstrainedObjectEqualsSubset.Program.Run();
            PrimitiveObjectCompareSubset.Program.Run();
            PrimitiveEqualsObjectSubset.Program.Run();
            if (Environment.GetEnvironmentVariable("DN2CPP_BEFORE_BOXED_CLR_RELATIONS") == "1")
                return;
            BoxedClrRelationSubset.Program.Run();
            if (args.Length > 0 && args[0] == "before-default-comparison")
                return;
            Console.WriteLine("== default comparison validation ==");
            ConstrainedObjectCompareSubset.Program.Run();
            Console.WriteLine("default comparison validation end");
            if (args.Length > 0 && args[0] == "before-ordinary-object-leaves")
                return;
            Console.WriteLine("== ordinary Object and value-type dispatch ==");
            ObjectVirtualDispatchSubset.Program.Run();
            ConstrainedClassContextSubset.Program.Run();
            NullReceiverVirtualSubset.Program.Run();
            NullableBoxDispatchSubset.Program.Run();
            NullReceiverVirtualSubset.Program.RunGetType();
            ObjectVirtualDispatchSubset.Program.RunEqualsOverrideArguments();
            ConstrainedClassContextSubset.Program.RunTypedSlots();
            ObjectVirtualDispatchSubset.Program.RunFrameworkBoxEquality();
            ConstrainedClassContextSubset.Program.RunInterfaceShapes();
            OrdinaryTypeCastSubset.Program.Run();
            Console.WriteLine("ordinary Object and value-type dispatch end");
            if (args.Length > 0 && args[0] == "before-string-interface-dispatch")
                return;
            StringTypedComparisonSubset.Program.Run();
            if (args.Length > 0 && args[0] == "before-string-constrained-text")
                return;
            NullReceiverVirtualSubset.Program.RunStringText();
            NonescapingBoxSubset.Program.Run();
            NullableBoxDispatchSubset.Program.RunConstrainedNullable();
            if (args.Length > 0 && args[0] == "before-unbox-pointer-stores")
                return;
            UnboxPointerStoreSubset.Program.Run();
        }
    }
}
