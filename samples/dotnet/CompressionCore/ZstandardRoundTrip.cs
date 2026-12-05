using System;
using System.IO;
using System.IO.Compression;

namespace CompressionCore;

internal static class ZstandardRoundTrip
{
    private static byte[] CreateSamples(out int[] sampleLengths)
    {
        sampleLengths = new int[128];
        byte[] samples = new byte[sampleLengths.Length * 128];
        for (int i = 0; i < sampleLengths.Length; i++)
        {
            sampleLengths[i] = 128;
            for (int j = 0; j < 128; j++)
                samples[i * 128 + j] = (byte)(i + (j % 16));
        }
        return samples;
    }

    internal static void Run()
    {
        byte[] samples = CreateSamples(out int[] sampleLengths);
        using MemoryStream compressed = new MemoryStream();
        using (ZstandardStream writer = new ZstandardStream(compressed, CompressionMode.Compress, leaveOpen: true))
            writer.Write(samples);
        compressed.Position = 0;
        using ZstandardStream reader = new ZstandardStream(compressed, CompressionMode.Decompress);
        using MemoryStream restored = new MemoryStream();
        reader.CopyTo(restored);
        Console.WriteLine("Zstandard stream roundtrip: " + samples.AsSpan().SequenceEqual(restored.ToArray()));

        byte[] trained = ZstandardDictionary.Train(samples, sampleLengths, maxDictionarySize: 1024);
        using ZstandardDictionary dictionary = ZstandardDictionary.Create(trained);
        ReadOnlySpan<byte> payload = samples.AsSpan(0, 128);
        byte[] frame = new byte[ZstandardEncoder.GetMaxCompressedLength(payload.Length)];
        bool encoded = ZstandardEncoder.TryCompress(payload, frame, out int size, dictionary, windowLog2: 0);
        byte[] output = new byte[payload.Length];
        bool requiresDictionary = !ZstandardDecoder.TryDecompress(frame.AsSpan(0, size), output, out _);
        bool decoded = ZstandardDecoder.TryDecompress(frame.AsSpan(0, size), output, out int written, dictionary);
        Console.WriteLine("Zstandard dictionary roundtrip: " + (encoded && decoded && requiresDictionary
            && payload.SequenceEqual(output.AsSpan(0, written))));
    }

    internal static void Exchange(string operation, string path)
    {
        byte[] samples = CreateSamples(out int[] sampleLengths);
        if (operation == "zstd-write")
        {
            byte[] trained = ZstandardDictionary.Train(samples, sampleLengths, maxDictionarySize: 1024);
            File.WriteAllBytes(path + ".dict", trained);
            using ZstandardDictionary dictionary = ZstandardDictionary.Create(trained);
            using FileStream file = File.Create(path);
            using ZstandardStream writer = new ZstandardStream(file, new ZstandardCompressionOptions
            {
                Dictionary = dictionary,
                AppendChecksum = true
            });
            writer.SetSourceLength(samples.Length);
            int split = samples.Length / 2;
            writer.Write(samples.AsSpan(0, split));
            writer.Flush();
            writer.Write(samples.AsSpan(split));
            return;
        }
        if (operation != "zstd-read")
            throw new ArgumentException("Unknown Zstandard fixture operation.", nameof(operation));

        byte[] frame = File.ReadAllBytes(path);
        using ZstandardDictionary trainedDictionary = ZstandardDictionary.Create(File.ReadAllBytes(path + ".dict"));
        if (frame.Length >= samples.Length || !ZstandardDecoder.TryGetMaxDecompressedLength(frame, out long length)
            || length != samples.Length)
            throw new InvalidDataException("Expected a compressed frame with the pledged content size.");

        byte[] output = new byte[samples.Length];
        if (ZstandardDecoder.TryDecompress(frame, output, out _)
            || !ZstandardDecoder.TryDecompress(frame, output, out int written, trainedDictionary)
            || !samples.AsSpan().SequenceEqual(output.AsSpan(0, written)))
            throw new InvalidDataException("Dictionary frame did not decode to the original payload.");

        // The content checksum flag is bit 2 of the frame header descriptor.
        if ((frame[4] & 4) == 0)
            throw new InvalidDataException("Missing Zstandard frame checksum.");
        frame[frame.Length - 1] ^= 1;
        if (ZstandardDecoder.TryDecompress(frame, output, out _, trainedDictionary))
            throw new InvalidDataException("Accepted a damaged Zstandard frame checksum.");
        Console.WriteLine("Zstandard external dictionary frame verified");
    }
}
