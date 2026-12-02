using FlowDesk.Core.Models;
using MessagePack;

namespace FlowDesk.Core.Protocol;

public enum ChannelKind : byte
{
    Control = 1,
    Bulk = 2
}

[MessagePackObject]
public sealed class HandshakePayload
{
    [Key(0)] public Guid DeviceId { get; set; }
    [Key(1)] public string DeviceName { get; set; } = "";
    [Key(2)] public string CertificateThumbprint { get; set; } = "";
    [Key(3)] public ChannelKind Channel { get; set; } = ChannelKind.Control;
    [Key(4)] public int BulkPort { get; set; } = 48751;
    [Key(5)] public int ScreenWidth { get; set; }
    [Key(6)] public int ScreenHeight { get; set; }
}

[MessagePackObject]
public sealed class HandshakeAckPayload
{
    [Key(0)] public bool Accepted { get; set; }
    [Key(1)] public bool RequiresPairing { get; set; }
    [Key(2)] public Guid DeviceId { get; set; }
    [Key(3)] public string DeviceName { get; set; } = "";
    [Key(4)] public string RejectReason { get; set; } = "";
    [Key(5)] public int BulkPort { get; set; } = 48751;
}

[MessagePackObject]
public sealed class PairRequestPayload
{
    [Key(0)] public Guid DeviceId { get; set; }
    [Key(1)] public string DeviceName { get; set; } = "";
    [Key(2)] public string CertificateThumbprint { get; set; } = "";
    [Key(3)] public string VerificationCode { get; set; } = "";
}

[MessagePackObject]
public sealed class PairDecisionPayload
{
    [Key(0)] public bool Approved { get; set; }
    [Key(1)] public string VerificationCode { get; set; } = "";
    [Key(2)] public string Reason { get; set; } = "";
}

[MessagePackObject]
public sealed class HeartbeatPayload
{
    [Key(0)] public long TimestampTicksUtc { get; set; }
}

[MessagePackObject]
public sealed class EdgeTransitionPayload
{
    [Key(0)] public ScreenEdge EnteredFromEdge { get; set; }
    [Key(1)] public double NormalizedPositionAlongEdge { get; set; }
}

[MessagePackObject]
public sealed class KeyboardInputPayload
{
    [Key(0)] public ushort VirtualKey { get; set; }
    [Key(1)] public ushort ScanCode { get; set; }
    [Key(2)] public bool IsKeyDown { get; set; }
    [Key(3)] public bool IsExtended { get; set; }
}

[MessagePackObject]
public sealed class MouseDeltaPayload
{
    [Key(0)] public int DeltaX { get; set; }
    [Key(1)] public int DeltaY { get; set; }
}

[MessagePackObject]
public sealed class MouseButtonPayload
{
    [Key(0)] public MouseButton Button { get; set; }
    [Key(1)] public bool IsDown { get; set; }
}

[MessagePackObject]
public sealed class MouseScrollPayload
{
    [Key(0)] public int Delta { get; set; }
    [Key(1)] public bool IsHorizontal { get; set; }
}

[MessagePackObject]
public sealed class ClipboardOfferPayload
{
    [Key(0)] public Guid OfferId { get; set; }
    [Key(1)] public Guid OriginDeviceId { get; set; }
    [Key(2)] public ClipboardDataType DataType { get; set; }
    [Key(3)] public string ContentHashSha256 { get; set; } = "";
    [Key(4)] public long EstimatedBytes { get; set; }
    [Key(5)] public string[] FileNames { get; set; } = [];
    [Key(6)] public long[] FileSizes { get; set; } = [];
}

[MessagePackObject]
public sealed class ClipboardContentRequestPayload
{
    [Key(0)] public Guid OfferId { get; set; }
}

[MessagePackObject]
public sealed class ClipboardContentDataPayload
{
    [Key(0)] public Guid OfferId { get; set; }
    [Key(1)] public ClipboardDataType DataType { get; set; }
    [Key(2)] public string ContentHashSha256 { get; set; } = "";
    [Key(3)] public string? TextContent { get; set; }
    [Key(4)] public byte[]? BinaryContent { get; set; }
}

[MessagePackObject]
public sealed class FileTransferStartPayload
{
    [Key(0)] public Guid TransferId { get; set; }
    [Key(1)] public Guid BatchOfferId { get; set; }
    [Key(2)] public string FileName { get; set; } = "";
    [Key(3)] public long FileSize { get; set; }
    [Key(4)] public string Sha256 { get; set; } = "";
    [Key(5)] public int FileIndex { get; set; }
    [Key(6)] public int TotalFiles { get; set; }
}

[MessagePackObject]
public sealed class FileTransferChunkPayload
{
    [Key(0)] public Guid TransferId { get; set; }
    [Key(1)] public long Offset { get; set; }
    [Key(2)] public byte[] Data { get; set; } = [];
}

[MessagePackObject]
public sealed class FileTransferCompletePayload
{
    [Key(0)] public Guid TransferId { get; set; }
    [Key(1)] public bool Success { get; set; }
    [Key(2)] public string Sha256 { get; set; } = "";
    [Key(3)] public string Error { get; set; } = "";
}
