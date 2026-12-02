using System.Buffers.Binary;
using MessagePack;

namespace FlowDesk.Core.Protocol;

[MessagePackObject]
public sealed class NetworkMessage
{
    public const int ProtocolVersion = 1;
    public const int MaxFrameBytes = 16 * 1024 * 1024; // 16 MB hard frame cap

    [Key(0)]
    public int Version { get; set; } = ProtocolVersion;

    [Key(1)]
    public MessageType Type { get; set; }

    [Key(2)]
    public long Sequence { get; set; }

    [Key(3)]
    public long Epoch { get; set; }

    [Key(4)]
    public byte[] Payload { get; set; } = [];

    public static NetworkMessage Create<T>(MessageType type, T payload, long sequence = 0, long epoch = 0)
    {
        return new NetworkMessage
        {
            Version = ProtocolVersion,
            Type = type,
            Sequence = sequence,
            Epoch = epoch,
            Payload = MessagePackSerializer.Serialize(payload)
        };
    }

    public static NetworkMessage CreateEmpty(MessageType type, long sequence = 0, long epoch = 0)
    {
        return new NetworkMessage
        {
            Version = ProtocolVersion,
            Type = type,
            Sequence = sequence,
            Epoch = epoch,
            Payload = []
        };
    }

    public T DeserializePayload<T>() => MessagePackSerializer.Deserialize<T>(Payload);

    public static async Task WriteFrameAsync(Stream stream, NetworkMessage message, CancellationToken ct)
    {
        var body = MessagePackSerializer.Serialize(message);
        if (body.Length > MaxFrameBytes)
        {
            throw new InvalidOperationException($"Frame size {body.Length} exceeds limit {MaxFrameBytes}.");
        }

        byte[] framed = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(framed.AsSpan(0, 4), body.Length);
        Buffer.BlockCopy(body, 0, framed, 4, body.Length);

        await stream.WriteAsync(framed, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<NetworkMessage?> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[4];
        int read = await ReadExactAsync(stream, header, ct).ConfigureAwait(false);
        if (read == 0)
        {
            return null; // Graceful EOF
        }

        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length <= 0 || length > MaxFrameBytes)
        {
            throw new InvalidDataException($"Invalid frame length: {length}");
        }

        byte[] body = new byte[length];
        int bodyRead = await ReadExactAsync(stream, body, ct).ConfigureAwait(false);
        if (bodyRead < length)
        {
            return null;
        }

        return MessagePackSerializer.Deserialize<NetworkMessage>(body);
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct)
                .ConfigureAwait(false);
            if (n == 0)
            {
                return totalRead;
            }
            totalRead += n;
        }
        return totalRead;
    }
}
