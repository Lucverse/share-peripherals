namespace FlowDesk.Core.Models;

public enum ConnectionState
{
    Disconnected = 0,
    Discovering = 1,
    Pairing = 2,
    Connecting = 3,
    Connected = 4,
    Reconnecting = 5
}

public enum InputOwnership
{
    /// <summary>
    /// Local physical input controls the local machine.
    /// </summary>
    Local = 0,

    /// <summary>
    /// Local physical input is captured and forwarded to the paired peer.
    /// </summary>
    Remote = 1,

    /// <summary>
    /// Local machine is currently receiving and injecting input from the paired peer.
    /// </summary>
    ReceivingRemote = 2
}

public sealed class TrustedPeer
{
    public Guid DeviceId { get; set; }
    public string DeviceName { get; set; } = "";
    public string CertificateThumbprint { get; set; } = "";
    public string LastKnownAddress { get; set; } = "";
    public int LastKnownPort { get; set; } = 48750;
    public DateTimeOffset PairedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class DiscoveredPeer
{
    public Guid DeviceId { get; init; }
    public string DeviceName { get; init; } = "";
    public string Address { get; init; } = "";
    public int ControlPort { get; init; }
    public string CertificateThumbprint { get; init; } = "";
    public DateTimeOffset LastSeenUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AppSettings
{
    public Guid LocalDeviceId { get; set; } = Guid.NewGuid();
    public string LocalDeviceName { get; set; } = Environment.MachineName;
    public int ControlPort { get; set; } = 48750;
    public int BulkPort { get; set; } = 48751;
    public int DiscoveryPort { get; set; } = 48752;

    public ScreenLayoutConfig Layout { get; set; } = new();

    public bool ClipboardSyncEnabled { get; set; } = true;
    public bool SyncClipboardImages { get; set; } = true;
    public bool SyncClipboardFiles { get; set; } = true;
    public long MaxFileTransferBytes { get; set; } = 512L * 1024 * 1024; // 512 MB default limit
    public string ReceivedFilesFolder { get; set; } = "";

    public bool ReclaimOnLocalInput { get; set; } = true;
    public bool StartWithWindows { get; set; } = false;
    public double MouseSensitivityMultiplier { get; set; } = 1.0;

    public List<TrustedPeer> TrustedPeers { get; set; } = [];
}
