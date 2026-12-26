using System;
using System.Globalization;

namespace ConvertParse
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
            if (args.Length > 0 && args[0] == "currency-symbol-only")
            {
                NumberStylesSubset.Program.RunCurrencySymbol();
                return;
            }
            if (args.Length > 0 && args[0] == "digit-cultures-only")
            {
                NumberStylesSubset.Program.RunDigitCultures();
                return;
            }

            ConvertSubset.Program.__GateEntry();
            ConvertBaseSubset.Program.__GateEntry();
            ConvertFromBaseMoreSubset.Program.__GateEntry();
            ConvertBase64Subset.Program.__GateEntry();
            ConvertHexSubset.Program.__GateEntry();
            ConvertObjectSubset.Program.__GateEntry();
            ConvertChangeTypeSubset.Program.__GateEntry();
            ConvertChangeTypeExtSubset.Program.__GateEntry();
            ConvertChangeTypeUInt64Subset.Program.__GateEntry();
            ParseSubset.Program.__GateEntry();
            NumberStylesSubset.Program.__GateEntry();
            SubWordOverloadSubset.Program.__GateEntry();
            ConvertNarrowSubset.Program.__GateEntry();
            ConvertDecimalDateTimeSubset.Program.__GateEntry();
            BitConverterSubset.Program.__GateEntry();
            BinaryPrimitivesSubset.Program.__GateEntry();
            UriBasicSubset.Program.__GateEntry();
            TypeConverterSrSubset.Program.__GateEntry();
            FloatParseSubset.Program.__GateEntry();
            FloatRoundtripSubset.Program.__GateEntry();
            RoundTripFormatSubset.Program.__GateEntry();
            ParseThrowSubset.Program.__GateEntry();
            ConvertT2Subset.Program.__GateEntry();
            // Integer-primitive TryFormat (+ the "B"/"b" binary specifier, the UTF-8
            // IUtf8SpanFormattable twin and the float overload), driven from its own
            // tail. It pins CurrentCulture for its own duration.
            TryFormatSubset.Program.__GateEntry();
            // Appended so the consolidated gate's prior output remains a prefix.
            FloatParseFormatInfoSubset.Program.__GateEntry();
            if (args.Length > 0 && args[0] == "before-char-faults")
                return;
            ConvertSubset.Program.RunCharFaults();
            if (args.Length > 0 && args[0] == "before-conversion-fields")
                return;
            ConvertValidationSubset.Program.Run();
            if (args.Length > 0 && args[0] == "before-span-conversions")
                return;
            ConvertValidationSubset.Program.RunSpanConversions();
            if (args.Length > 0 && args[0] == "before-hex-decoding")
                return;
            ConvertValidationSubset.Program.RunHexDecoding();
            if (args.Length > 0 && args[0] == "before-primitive-parses")
                return;
            Dn2Cpp.PrimitiveParseSubset.Run();
            if (args.Length > 0 && args[0] == "before-change-type-providers")
                return;
            ConvertChangeTypeSubset.Program.RunProviders();
            if (args.Length > 0 && args[0] == "before-change-type-faults")
                return;
            ConvertChangeTypeSubset.Program.RunFaults();
            if (args.Length > 0 && args[0] == "before-invalid-integer-utf8")
                return;
            IntegerUtf8ValidationSubset.Run();
            if (args.Length > 0 && args[0] == "before-int128-checked")
                return;
            Int128CheckedSubset.Program.__GateEntry();
            UInt128CheckedSubset.Program.__GateEntry();
            ConvertChangeTypeSubset.Program.RunFloatingStringConversions();
            if (args.Length > 0 && args[0] == "before-currency-symbol")
                return;
            NumberStylesSubset.Program.RunCurrencySymbol();
            NumberStylesSubset.Program.RunHexFloat();
            if (args.Length > 0 && args[0] == "before-default-type-converter")
                return;
            TypeConverterSrSubset.Program.RunDefaultConverter();
            if (args.Length > 0 && args[0] == "before-annotated-attributes")
                return;
            TypeConverterSrSubset.Program.RunAnnotatedAttributes();
            if (args.Length > 0 && args[0] == "before-generic-type-converter")
                return;
            TypeConverterSrSubset.Program.RunGenericConverter();
            if (args.Length > 0 && args[0] == "before-value-type-converter")
                return;
            TypeConverterSrSubset.Program.RunValueTypeConverter();
            if (args.Length > 0 && args[0] == "before-powers-of-two")
                return;
            FloatRoundtripSubset.Program.RunPowersOfTwo();
            ConvertValidationSubset.Program.RunIntegerStrings();
            ConvertObjectSubset.Program.RunStringProviders();
            ConvertValidationSubset.Program.RunFromDecimal();
        }
    }
}
