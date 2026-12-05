using System;
using System.Buffers;
using MessagePack;

namespace MessagePackResolverSubset;

public readonly struct WrappedInt
{
    public int Value { get; }

    public WrappedInt(int value)
    {
        Value = value;
    }
}

public sealed partial class WrappedIntFormatterFactory : MessagePackFormatterFactory
{
    public override object CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
    {
        return type == typeof(WrappedInt) ? new WrappedIntFormatter<TWriteBuffer, TReadBuffer>() : null;
    }
}

public sealed partial class WrappedIntFormatter<TWriteBuffer, TReadBuffer>
    : IMessagePackFormatter<TWriteBuffer, TReadBuffer, WrappedInt>
{
    public void Initialize(MessagePackFormatterResolver resolver) { }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, WrappedInt value)
    {
        buffer.WriteInt32(value.Value + 1000);
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref WrappedInt value)
    {
        value = new WrappedInt(buffer.ReadInt32() - 1000);
    }
}

internal static class Program
{
    internal static void __GateEntry(MessagePackSerializerOptions options)
    {
        byte[] custom = MessagePackSerializer.Serialize(new WrappedInt(-17), options);
        WrappedInt customBack = MessagePackSerializer.Deserialize<WrappedInt>(custom, options);
        Console.WriteLine("[resolver] hex=" + Convert.ToHexString(custom)
            + " back=" + customBack.Value);

        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new MessagePackWriter();
        writer.WriteArrayHeader(3);
        writer.WriteInt32(17);
        writer.WriteString("direct");
        writer.WriteBoolean(true);
        writer.WriteTo(buffer);
        byte[] direct = buffer.WrittenSpan.ToArray();
        using var reader = new MessagePackReader(direct);
        int count = reader.ReadArrayHeader();
        Console.WriteLine("[writer-reader] hex=" + Convert.ToHexString(direct)
            + " back=" + count + ":" + reader.ReadInt32() + ":" + reader.ReadString()
            + ":" + reader.ReadBoolean());

        byte[] objectBytes = MessagePackSerializer.Serialize(
            new MessagePackObjectSubset.Person { Id = 4, Name = "sequence", Score = 8 }, options);
        var sequence = new ReadOnlySequence<byte>(objectBytes);
        MessagePackObjectSubset.Person sequenceBack =
            MessagePackSerializer.Deserialize<MessagePackObjectSubset.Person>(sequence, options);
        Console.WriteLine("[sequence] hex=" + Convert.ToHexString(objectBytes)
            + " back=" + sequenceBack.Id + ":" + sequenceBack.Name + ":" + sequenceBack.Score);

        var repeated = new int[64];
        for (int i = 0; i < repeated.Length; i++)
        {
            repeated[i] = i % 4;
        }
        MessagePackSerializerOptions compressedOptions = options.WithLz4BlockArray();
        byte[] compressed = MessagePackSerializer.Serialize(repeated, compressedOptions);
        int[] compressedBack = MessagePackSerializer.Deserialize<int[]>(compressed, compressedOptions);
        Console.WriteLine("[lz4-block-array] bytes=" + compressed.Length
            + " first=" + compressedBack[0] + ":" + compressedBack[1]
            + " last=" + compressedBack[62] + ":" + compressedBack[63]);
    }
}
