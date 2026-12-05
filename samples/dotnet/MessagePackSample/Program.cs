using System.Globalization;
using MessagePack;
using MessagePackResolverSubset;

namespace MessagePackSample;

internal static class Program
{
    private static void Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

        var factory = MessagePackFormatterFactory.Combine(
            new WrappedIntFormatterFactory(), MessagePackFormatterFactory.DefaultAot);
        var options = new MessagePackSerializerOptions(factory);

        MessagePackObjectSubset.Program.__GateEntry(options);
        MessagePackCollectionsSubset.Program.__GateEntry(options);
        MessagePackUnionSubset.Program.__GateEntry(options);
        MessagePackResolverSubset.Program.__GateEntry(options);
    }
}
