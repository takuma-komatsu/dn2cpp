using System;
using System.Globalization;

namespace CompressionCore
{
    // Auto-merged gate driver: runs each consolidated sample's Run() in
    // order. Each section keeps its own namespace so reflected type names
    // and other namespace-sensitive output stay identical to the originals.
    internal static class Program
    {
        private static void Main(string[] args)
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            if (args.Length != 0)
            {
                if (args.Length != 2)
                    throw new ArgumentException("Expected a Zstandard fixture operation and file name.");
                ZstandardRoundTrip.Exchange(args[0], args[1]);
                return;
            }

            DeflateRoundTripSubset.Program.Run();
            GZipRoundTripSubset.Program.Run();
            CompressionLevelsSubset.Program.Run();
            CompressionLargeBufferSubset.Program.Run();
            GZipConcatenatedMembersSubset.Program.Run();
            CompressionErrorPathsSubset.Program.Run();
            CompressionAsyncRoundTripSubset.Program.Run();
            ZLibRoundTripSubset.Program.Run();
            BrotliRoundTripSubset.Program.Run();
            ZstandardRoundTrip.Run();
        }
    }
}
