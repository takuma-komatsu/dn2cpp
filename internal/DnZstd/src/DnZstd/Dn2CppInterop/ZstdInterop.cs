using Dn2Cpp.Runtime;
using DnZstd.Engine;

namespace DnZstd.Dn2CppInterop;

internal static unsafe class ZstdInterop
{
    private const string Module = "libSystem.IO.Compression.Native";

    [NativeImplementation(Module)]
    internal static ZSTD_CCtx_s* ZSTD_createCCtx() =>
        Methods.ZSTD_createCCtx();

    [NativeImplementation(Module)]
    internal static nuint ZSTD_freeCCtx(ZSTD_CCtx_s* cctx) =>
        Methods.ZSTD_freeCCtx(cctx);

    [NativeImplementation(Module)]
    internal static ZSTD_DCtx_s* ZSTD_createDCtx() =>
        Methods.ZSTD_createDCtx();

    [NativeImplementation(Module)]
    internal static nuint ZSTD_freeDCtx(ZSTD_DCtx_s* dctx) =>
        Methods.ZSTD_freeDCtx(dctx);

    [NativeImplementation(Module)]
    internal static ZSTD_CDict_s* ZSTD_createCDict_byReference(void* dict, nuint dictSize, int compressionLevel) =>
        Methods.ZSTD_createCDict_byReference(dict, dictSize, compressionLevel);

    [NativeImplementation(Module)]
    internal static nuint ZSTD_freeCDict(ZSTD_CDict_s* cdict) =>
        Methods.ZSTD_freeCDict(cdict);

    [NativeImplementation(Module)]
    internal static ZSTD_DDict_s* ZSTD_createDDict_byReference(void* dictBuffer, nuint dictSize) =>
        Methods.ZSTD_createDDict_byReference(dictBuffer, dictSize);

    [NativeImplementation(Module)]
    internal static nuint ZSTD_freeDDict(ZSTD_DDict_s* ddict) =>
        Methods.ZSTD_freeDDict(ddict);

    [NativeImplementation(Module)]
    internal static nuint ZDICT_trainFromBuffer(void* dictBuffer, nuint dictBufferCapacity, void* samplesBuffer, nuint* samplesSizes, uint nbSamples) =>
        Methods.ZDICT_trainFromBuffer(dictBuffer, dictBufferCapacity, samplesBuffer, samplesSizes, nbSamples);

    [NativeImplementation(Module)]
    internal static nuint ZSTD_compressBound(nuint srcSize) =>
        Methods.ZSTD_compressBound(srcSize);

    [NativeImplementation(Module)]
    internal static nuint ZSTD_compress2(ZSTD_CCtx_s* cctx, void* dst, nuint dstCapacity, void* src, nuint srcSize) =>
        Methods.ZSTD_compress2(cctx, dst, dstCapacity, src, srcSize);

    [NativeImplementation(Module)]
    internal static nuint ZSTD_compress_usingCDict(ZSTD_CCtx_s* cctx, void* dst, nuint dstCapacity, void* src, nuint srcSize, ZSTD_CDict_s* cdict) =>
        Methods.ZSTD_compress_usingCDict(cctx, dst, dstCapacity, src, srcSize, cdict);

    [NativeImplementation(Module)]
    internal static nuint ZSTD_decompress(void* dst, nuint dstCapacity, void* src, nuint srcSize) =>
        Methods.ZSTD_decompress(dst, dstCapacity, src, srcSize);

    [NativeImplementation(Module)]
    internal static nuint ZSTD_decompressDCtx(ZSTD_DCtx_s* dctx, void* dst, nuint dstCapacity, void* src, nuint srcSize) =>
        Methods.ZSTD_decompressDCtx(dctx, dst, dstCapacity, src, srcSize);

    [NativeImplementation(Module)]
    internal static nuint ZSTD_decompress_usingDDict(ZSTD_DCtx_s* dctx, void* dst, nuint dstCapacity, void* src, nuint srcSize, ZSTD_DDict_s* ddict) =>
        Methods.ZSTD_decompress_usingDDict(dctx, dst, dstCapacity, src, srcSize, ddict);

    [NativeImplementation(Module)]
    internal static ulong ZSTD_decompressBound(void* src, nuint srcSize) =>
        Methods.ZSTD_decompressBound(src, srcSize);

    [NativeImplementation(Module)]
    internal static nuint ZSTD_compressStream2(ZSTD_CCtx_s* cctx, ZSTD_outBuffer_s* output, ZSTD_inBuffer_s* input, ZSTD_EndDirective endOp) =>
        Methods.ZSTD_compressStream2(cctx, output, input, endOp);

    [NativeImplementation(Module)]
    internal static nuint ZSTD_CCtx_setParameter(ZSTD_CCtx_s* cctx, ZSTD_cParameter param, int value) =>
        Methods.ZSTD_CCtx_setParameter(cctx, param, value);

    [NativeImplementation(Module)]
    internal static nuint ZSTD_CCtx_setPledgedSrcSize(ZSTD_CCtx_s* cctx, ulong pledgedSrcSize) =>
        Methods.ZSTD_CCtx_setPledgedSrcSize(cctx, pledgedSrcSize);

    [NativeImplementation(Module)]
    internal static nuint ZSTD_CCtx_refCDict(ZSTD_CCtx_s* cctx, ZSTD_CDict_s* cdict) =>
        Methods.ZSTD_CCtx_refCDict(cctx, cdict);

    [NativeImplementation(Module)]
    internal static nuint ZSTD_CCtx_refPrefix(ZSTD_CCtx_s* cctx, void* prefix, nuint prefixSize) =>
        Methods.ZSTD_CCtx_refPrefix(cctx, prefix, prefixSize);

    [NativeImplementation(Module)]
    internal static nuint ZSTD_CCtx_reset(ZSTD_CCtx_s* cctx, ZSTD_ResetDirective reset) =>
        Methods.ZSTD_CCtx_reset(cctx, reset);

    [NativeImplementation(Module)]
    internal static nuint ZSTD_decompressStream(ZSTD_DCtx_s* zds, ZSTD_outBuffer_s* output, ZSTD_inBuffer_s* input) =>
        Methods.ZSTD_decompressStream(zds, output, input);

    [NativeImplementation(Module)]
    internal static nuint ZSTD_DCtx_setParameter(ZSTD_DCtx_s* dctx, ZSTD_dParameter dParam, int value) =>
        Methods.ZSTD_DCtx_setParameter(dctx, dParam, value);

    [NativeImplementation(Module)]
    internal static nuint ZSTD_DCtx_refDDict(ZSTD_DCtx_s* dctx, ZSTD_DDict_s* ddict) =>
        Methods.ZSTD_DCtx_refDDict(dctx, ddict);

    [NativeImplementation(Module)]
    internal static nuint ZSTD_DCtx_refPrefix(ZSTD_DCtx_s* dctx, void* prefix, nuint prefixSize) =>
        Methods.ZSTD_DCtx_refPrefix(dctx, prefix, prefixSize);

    [NativeImplementation(Module)]
    internal static nuint ZSTD_DCtx_reset(ZSTD_DCtx_s* dctx, ZSTD_ResetDirective reset) =>
        Methods.ZSTD_DCtx_reset(dctx, reset);

    [NativeImplementation(Module)]
    internal static int ZSTD_minCLevel() =>
        Methods.ZSTD_minCLevel();

    [NativeImplementation(Module)]
    internal static int ZSTD_maxCLevel() =>
        Methods.ZSTD_maxCLevel();

    [NativeImplementation(Module)]
    internal static int ZSTD_defaultCLevel() =>
        Methods.ZSTD_defaultCLevel();

    [NativeImplementation(Module)]
    internal static uint ZSTD_isError(nuint result) => Methods.ZSTD_isError(result) ? 1u : 0u;

    [NativeImplementation(Module)]
    internal static byte* ZSTD_getErrorName(nuint result)
    {
        // Each UTF-8 literal lives in the assembly's static data with a trailing zero.
        fixed (byte* message = Methods.ErrorNameUtf8(Methods.ZSTD_getErrorCode(result)))
            return message;
    }
}
