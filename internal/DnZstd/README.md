# DnZstd

DnZstd implements Zstandard in C#. dn2cpp uses it behind the .NET
`System.IO.Compression` Zstandard APIs, including streaming, checksums,
prefixes, prepared dictionaries and dictionary training. The BCL owns the
stream and handle lifetimes. The codec borrows its input, output and
dictionary buffers under the same contract as libzstd.

For one-shot use on the CLR, reference
[`DnZstd.csproj`](src/DnZstd/DnZstd.csproj) and supply the destination
buffer. Each call reports the number of bytes written.

```csharp
byte[] source = "sample payload"u8.ToArray();
byte[] frame = new byte[DnZstd.Zstd.GetMaxCompressedLength(source.Length)];
byte[] restored = new byte[source.Length];
if (!DnZstd.Zstd.TryCompress(source, frame, out int size) ||
    !DnZstd.Zstd.TryDecompress(frame.AsSpan(0, size), restored, out int written))
    throw new InvalidOperationException();
```

## Source

The engine comes from the C# port of Zstandard in
[ZstdSharp 0.8.8](https://github.com/oleg-st/ZstdSharp/tree/2cd0c019693bc786a5fe5c3be94e107b24e7267e/src/ZstdSharp).
The codec version matches the [vendored native backend](../../third_party/zstd/DN2CPP-VENDORED.md).
Files under `src/DnZstd/Engine` correspond to upstream `Unsafe/*.cs` and
`UnsafeHelper.cs`. They use a private namespace so an application can bring
its own copy of ZstdSharp.

The port selects scalar code, static span tables and inline-array layouts
for the target framework. Its single-threaded compressor and trainer match
the .NET native build. Dictionary candidates run on the calling thread.
The engine exposes UTF-8 error literals with assembly lifetime for the
BCL's native error-name ABI. The adapters are in `Dn2CppInterop`.

Distribute [the component notices](THIRD-PARTY-NOTICES.txt) with the library.
