using System;
using DnZstd.Engine;

namespace DnZstd;

/// <summary>Single-frame Zstandard compression and whole-buffer decompression.</summary>
public static unsafe class Zstd
{
    /// <summary>The largest buffer a compression of the given length can require.</summary>
    public static int GetMaxCompressedLength(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        nuint bound = Methods.ZSTD_compressBound((nuint)length);
        if (bound > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(length));
        return (int)bound;
    }

    /// <summary>Compresses into a non-overlapping destination. A short destination returns false.</summary>
    public static bool TryCompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten, int quality = 3)
    {
        if (quality < Methods.ZSTD_minCLevel() || quality > Methods.ZSTD_maxCLevel())
            throw new ArgumentOutOfRangeException(nameof(quality));
        if (source.Overlaps(destination))
            throw new ArgumentException("Source and destination overlap.", nameof(destination));
        fixed (byte* src = source, dst = destination)
        {
            nuint result = Methods.ZSTD_compress(dst, (nuint)destination.Length, src, (nuint)source.Length, quality);
            return TryGetLength(result, out bytesWritten);
        }
    }

    /// <summary>Decodes complete frames into a non-overlapping destination. Invalid input or a short destination returns false.</summary>
    public static bool TryDecompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
    {
        if (source.Overlaps(destination))
            throw new ArgumentException("Source and destination overlap.", nameof(destination));
        fixed (byte* src = source, dst = destination)
        {
            nuint result = Methods.ZSTD_decompress(dst, (nuint)destination.Length, src, (nuint)source.Length);
            return TryGetLength(result, out bytesWritten);
        }
    }

    private static bool TryGetLength(nuint result, out int bytesWritten)
    {
        if (Methods.ZSTD_isError(result))
        {
            bytesWritten = 0;
            return false;
        }
        bytesWritten = (int)result;
        return true;
    }
}
