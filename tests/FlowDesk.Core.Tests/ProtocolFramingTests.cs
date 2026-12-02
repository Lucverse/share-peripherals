using FlowDesk.Core.Protocol;
using Xunit;

namespace FlowDesk.Core.Tests;

public sealed class ProtocolFramingTests
{
    [Fact]
    public async Task RoundTripMessagePackFramePreservesEnvelopeAndPayload()
    {
        using var ms = new MemoryStream();
        var original = NetworkMessage.Create(
            MessageType.KeyboardInput,
            new KeyboardInputPayload
            {
                VirtualKey = 0x41,
                ScanCode = 0x1E,
                IsKeyDown = true,
                IsExtended = false
            },
            sequence: 42,
            epoch: 7);

        await NetworkMessage.WriteFrameAsync(ms, original, CancellationToken.None);
        ms.Position = 0;

        var decoded = await NetworkMessage.ReadFrameAsync(ms, CancellationToken.None);
        Assert.NotNull(decoded);
        Assert.Equal(MessageType.KeyboardInput, decoded.Type);
        Assert.Equal(42, decoded.Sequence);
        Assert.Equal(7, decoded.Epoch);

        var payload = decoded.DeserializePayload<KeyboardInputPayload>();
        Assert.Equal((ushort)0x41, payload.VirtualKey);
        Assert.Equal((ushort)0x1E, payload.ScanCode);
        Assert.True(payload.IsKeyDown);
    }

    [Fact]
    public async Task OversizedFrameLengthThrowsInvalidDataException()
    {
        using var ms = new MemoryStream([0x7F, 0xFF, 0xFF, 0xFF]);
        await Assert.ThrowsAsync<InvalidDataException>(() => NetworkMessage.ReadFrameAsync(ms, CancellationToken.None));
    }
}
