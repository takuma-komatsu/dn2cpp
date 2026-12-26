using System;
using System.Globalization;

namespace ArrayCore
{
    // Auto-merged gate driver: runs each consolidated sample's Run() in
    // order. Each section keeps its own namespace so reflected type names
    // and other namespace-sensitive output stay identical to the originals.
    internal static class Program
    {
        private static void Main(string[] args)
        {
            // Pin both cultures first: gate output must not depend on the host locale (see AGENTS.md).
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

#if ARRAY_UNSUPPORTED_EQUALITY_ONLY
            DynamicArrayNullEqualitySubset.Program.RunUnsupportedEquality();
#else
            // FIRST on purpose: the only section that asserts a fact about process-wide
            // state (ArrayPool<T>.Shared's thread-local bucket), so it sees a pristine pool.
            ArrayPoolSubset.Program.Run();
            ArrayOpsSubset.Program.Run();
            ArrayContainsSubset.Program.Run();
            ArrayElementEqualitySubset.Program.Run();
            ArrayRangeSubset.Program.Run();
            ArrayResizeSubset.Program.Run();
            ArraySortSubset.Program.Run();
            ArraySortGeneralSubset.Program.Run();
            NonGenericArraySortSubset.Program.Run();
            ArrayDataRefSubset.Program.Run();
            ByteArraySubset.Program.Run();
            GetSubArraySubset.Program.Run();
            PackedArraySubset.Program.Run();
            ArrayCollectionSubset.Program.Run();
            EnumArraySubset.Program.Run();
            ArraySortGCPressureSubset.Program.Run();
            ArrayReflectionSubset.Program.Run();
            ArrayAllocThrowSubset.Program.Run();
            ArrayNullFaultSubset.Program.Run();
            ArrayIndexFaultSubset.Program.Run();
            // New sections go at the TAIL: the bucket's previous output must stay a
            // prefix of the new one, or a perturbed earlier section reads as intentional.
            ArrayInterfaceIndexFaultSubset.Program.Run();
            ArrayRangeFaultSubset.Program.Run();
            BufferBlockCopyFaultSubset.Program.Run();
            BufferExtentSubset.Program.Run();
            JaggedMdArraySubset.Program.Run();
            ArrayCopyCompatSubset.Program.Run();
            ArrayDataRefMdSubset.Program.Run();
            InterfaceElementArraySubset.Program.Run();
            NonArrayOperandSubset.Program.Run();
            ArrayPredicateSubset.Program.Run();
            ArraySurfaceSubset.Program.Run();
            ArrayResizeSubset.Program.RunSameLength();
            ArrayConstrainedCovarianceSubset.Program.Run();
            ArrayArgumentCheckSubset.Program.Run();
            ArrayArgumentCheckSubset.Program.RunSearch();
            ArrayCopyCompatSubset.Program.RunCovariant();
            ArraySurfaceSubset.Program.RunDynamicInitialize();
            if (args.Length > 0 && args[0] == "before-validation-fields")
                return;
            ArrayRangeFaultSubset.Program.RunValidationFields();
            if (args.Length > 0 && args[0] == "before-default-comparison")
                return;
            Console.WriteLine("== default comparison validation ==");
            ArrayDefaultOrderSubset.Program.Run();
            NonGenericArrayNullEqualitySubset.Program.Run();
            Console.WriteLine("default comparison validation end");
            if (args.Length != 0 && args[0] == "before-array-provenance")
                return;
            ArrayArgumentCheckSubset.Program.RunShape();
            ArraySurfaceSubset.Program.RunInitializeDiscovery();
            ArrayRuntimeBoxSubset.Program.Run();
            if (args.Length != 0 && args[0] == "before-dynamic-array-null-equality")
                return;
            DynamicArrayNullEqualitySubset.Program.Run();
            if (args.Length != 0 && args[0] == "before-array-search-provenance-additions")
                return;
            DynamicArrayNullEqualitySubset.Program.RunArraySearchAdditions();
            ArrayRuntimeBoxSubset.Program.RunReviewRegressions();
            if (args.Length != 0 && args[0] == "before-array-search-loops")
                return;
            ArraySearchLoopSubset.Program.Run();
            if (args.Length != 0 && args[0] == "before-nested-interface-variance")
                return;
            NestedInterfaceVarianceSubset.Program.Run();
            if (args.Length != 0 && args[0] == "before-covariant-stores")
                return;
            ArrayCovariantStoreSubset.Program.Run();
            if (args.Length != 0 && args[0] == "before-covariant-md-stores")
                return;
            ArrayCovariantStoreSubset.Program.RunMdStores();
            if (args.Length != 0 && args[0] == "before-runtime-box-formatting")
                return;
            ArrayRuntimeBoxSubset.Program.RunFormattingRegressions();
            if (args.Length != 0 && args[0] == "before-nullable-array-names")
                return;
            JaggedMdArraySubset.Program.RunNullableNames();
            if (args.Length != 0 && args[0] == "before-excess-array-rank")
                return;
            ArrayRuntimeBoxSubset.Program.RunExcessRankMessages();
            if (args.Length != 0 && args[0] == "before-comparer-identity")
                return;
            ArrayDefaultOrderSubset.Program.RunComparerIdentity();
            if (args.Length != 0 && args[0] == "before-nonzero-lower-bounds")
                return;
            ArrayReflectionSubset.Program.RunLowerBounds();
            ArrayCovariantStoreSubset.Program.RunLowerBoundStores();
            if (args.Length != 0 && args[0] == "before-lower-bound-search")
                return;
            ArrayReflectionSubset.Program.RunLowerBoundSearches();
            if (args.Length != 0 && args[0] == "before-wrapped-array-ranges")
                return;
            ArrayReflectionSubset.Program.RunWrappedRanges();
            if (args.Length != 0 && args[0] == "before-sort-access-faults")
                return;
            ArrayReflectionSubset.Program.RunSortAccessFaults();
            if (args.Length != 0 && args[0] == "before-headerless-md-identity")
                return;
            ArrayCovariantStoreSubset.Program.RunHeaderlessMdStores();
            if (args.Length > 0 && args[0] == "before-md-address-identity")
                return;
            ArrayCovariantStoreSubset.Program.RunMdAddresses();
            ArrayCovariantStoreSubset.Program.RunGenericMdAllocations();
            ArrayCovariantStoreSubset.Program.RunGenericMdConsumers();
            if (args.Length > 0 && args[0] == "before-sz-address-identity")
                return;
            ArrayCovariantStoreSubset.Program.RunSzAddresses();
            if (args.Length > 0 && args[0] == "before-md-readonly-aliases")
                return;
            ArrayCovariantStoreSubset.Program.RunMdReadonlyAliases();
            if (args.Length > 0 && args[0] == "before-finite-local-searches")
                return;
            ArrayFiniteSearchSubset.Program.Run();
            if (args.Length > 0 && args[0] == "before-native-length")
                return;
            ArrayNativeLengthSubset.Program.Run();
            ArrayElementEqualitySubset.Program.RunNullableInlineArraySearch();
            if (args.Length > 0 && args[0] == "before-ranked-constructors")
                return;
            ArrayReflectionSubset.Program.RunRankedConstructors();
            if (args.Length > 0 && args[0] == "before-nullable-string-sorts")
                return;
            ArraySortSubset.Program.RunNullStringSorts();
            if (args.Length > 0 && args[0] == "before-block-searches")
                return;
            ArrayElementEqualitySubset.Program.RunBlockSearches();
            ArrayArgumentCheckSubset.Program.RunCollectionCopy();
            if (args.Length > 0 && args[0] == "before-only-holders")
                return;
            ArraySortGCPressureSubset.Program.RunOnlyHolders();
            if (args.Length > 0 && args[0] == "before-lower-bound-faults")
                return;
            ArrayIndexFaultSubset.Program.RunLowerBounds();
            ArrayCovariantStoreSubset.Program.RunHeaderlessFill();
#endif
        }
    }
}
