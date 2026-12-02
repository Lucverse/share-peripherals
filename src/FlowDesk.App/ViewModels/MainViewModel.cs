using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using FlowDesk.App.Services;
using FlowDesk.Core.Models;
using FlowDesk.Network.Discovery;

namespace FlowDesk.App.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly FlowDeskCoordinator _coordinator;
    private readonly System.Windows.Threading.Dispatcher _dispatcher;

    private string _connectionBadge = "Disconnected";
    private string _ownershipBadge = "Local";
    private string _latencyText = "—";
    private string _activePeerText = "None";
    private string _manualHost = "";
    private string _manualPort = "48750";
    private string _pairingBannerText = "";
    private string _localIpSummary = "";
    private bool _isConsoleVisible;
    private bool _isConnecting;

    public ObservableCollection<DiscoveredPeer> DiscoveredPeers { get; } = [];
    public ObservableCollection<TrustedPeer> TrustedPeers { get; } = [];
    public ObservableCollection<FileTransferProgress> Transfers { get; } = [];
    public ObservableCollection<string> Logs { get; } = [];

    public string LocalDeviceName
    {
        get => _coordinator.Settings.LocalDeviceName;
        set
        {
            if (_coordinator.Settings.LocalDeviceName != value)
            {
                _coordinator.Settings.LocalDeviceName = value;
                _coordinator.SaveSettings();
                OnPropertyChanged();
            }
        }
    }

    public string LocalDeviceIdShort => _coordinator.Settings.LocalDeviceId.ToString()[..8];
    public string CertificateThumbprintShort => _coordinator.CertificateThumbprint[..16];
    public string PortSummary => $"Control TLS: {_coordinator.Settings.ControlPort} · Bulk TLS: {_coordinator.Settings.BulkPort} · Discovery UDP: {_coordinator.Settings.DiscoveryPort}";
    public string LocalIpSummary { get => _localIpSummary; private set { _localIpSummary = value; OnPropertyChanged(); } }

    public string ConnectionBadge { get => _connectionBadge; private set { _connectionBadge = value; OnPropertyChanged(); } }
    public string OwnershipBadge { get => _ownershipBadge; private set { _ownershipBadge = value; OnPropertyChanged(); } }
    public string LatencyText { get => _latencyText; private set { _latencyText = value; OnPropertyChanged(); } }
    public string ActivePeerText { get => _activePeerText; private set { _activePeerText = value; OnPropertyChanged(); } }
    public string ManualHost { get => _manualHost; set { _manualHost = value; OnPropertyChanged(); } }
    public string ManualPort { get => _manualPort; set { _manualPort = value; OnPropertyChanged(); } }
    public string PairingBannerText { get => _pairingBannerText; set { _pairingBannerText = value; OnPropertyChanged(); } }

    public bool IsConsoleVisible
    {
        get => _isConsoleVisible;
        set
        {
            if (_isConsoleVisible != value)
            {
                _isConsoleVisible = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ConsoleToggleLabel));
            }
        }
    }

    public string ConsoleToggleLabel => IsConsoleVisible ? "Hide Console" : "Show Console";

    public bool IsConnecting
    {
        get => _isConnecting;
        set { _isConnecting = value; OnPropertyChanged(); }
    }

    public ScreenEdge PeerEdge
    {
        get => _coordinator.Settings.Layout.PeerEdge;
        set { _coordinator.Settings.Layout.PeerEdge = value; _coordinator.SaveSettings(); OnPropertyChanged(); }
    }

    public double VerticalOffsetNormalized
    {
        get => _coordinator.Settings.Layout.VerticalOffsetNormalized;
        set { _coordinator.Settings.Layout.VerticalOffsetNormalized = Math.Round(value, 2); _coordinator.SaveSettings(); OnPropertyChanged(); }
    }

    public int EdgePushThresholdPx
    {
        get => _coordinator.Settings.Layout.EdgePushThresholdPx;
        set { _coordinator.Settings.Layout.EdgePushThresholdPx = value; _coordinator.SaveSettings(); OnPropertyChanged(); }
    }

    public int CornerDeadZonePx
    {
        get => _coordinator.Settings.Layout.CornerDeadZonePx;
        set { _coordinator.Settings.Layout.CornerDeadZonePx = value; _coordinator.SaveSettings(); OnPropertyChanged(); }
    }

    public bool BlockSwitchWhileDragging
    {
        get => _coordinator.Settings.Layout.BlockSwitchWhileDragging;
        set { _coordinator.Settings.Layout.BlockSwitchWhileDragging = value; _coordinator.SaveSettings(); OnPropertyChanged(); }
    }

    public bool ReclaimOnLocalInput
    {
        get => _coordinator.Settings.ReclaimOnLocalInput;
        set { _coordinator.Settings.ReclaimOnLocalInput = value; _coordinator.SaveSettings(); OnPropertyChanged(); }
    }

    public double MouseSensitivityMultiplier
    {
        get => _coordinator.Settings.MouseSensitivityMultiplier;
        set { _coordinator.Settings.MouseSensitivityMultiplier = Math.Round(value, 2); _coordinator.SaveSettings(); OnPropertyChanged(); }
    }

    public bool ClipboardSyncEnabled
    {
        get => _coordinator.Settings.ClipboardSyncEnabled;
        set { _coordinator.Settings.ClipboardSyncEnabled = value; _coordinator.SaveSettings(); OnPropertyChanged(); }
    }

    public bool SyncClipboardImages
    {
        get => _coordinator.Settings.SyncClipboardImages;
        set { _coordinator.Settings.SyncClipboardImages = value; _coordinator.SaveSettings(); OnPropertyChanged(); }
    }

    public bool SyncClipboardFiles
    {
        get => _coordinator.Settings.SyncClipboardFiles;
        set { _coordinator.Settings.SyncClipboardFiles = value; _coordinator.SaveSettings(); OnPropertyChanged(); }
    }

    public string ReceivedFilesFolder
    {
        get => _coordinator.Settings.ReceivedFilesFolder;
        set { _coordinator.Settings.ReceivedFilesFolder = value; _coordinator.SaveSettings(); OnPropertyChanged(); }
    }

    public bool StartWithWindows
    {
        get => _coordinator.Settings.StartWithWindows;
        set
        {
            _coordinator.Settings.StartWithWindows = value;
            StartupManager.SetStartWithWindows(value);
            _coordinator.SaveSettings();
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public MainViewModel(FlowDeskCoordinator coordinator, System.Windows.Threading.Dispatcher dispatcher)
    {
        _coordinator = coordinator;
        _dispatcher = dispatcher;

        // Backfill early startup logs
        foreach (var entry in _coordinator.Logger.GetHistory())
        {
            Logs.Add(entry.FormattedConsoleLine);
        }

        _coordinator.StateChanged += () => _dispatcher.BeginInvoke(RefreshState);
        _coordinator.LatencyUpdated += ms => _dispatcher.BeginInvoke(() => LatencyText = $"{ms:F1} ms");
        _coordinator.LogAdded += line => _dispatcher.BeginInvoke(() =>
        {
            Logs.Add(line);
            while (Logs.Count > 400) Logs.RemoveAt(0);
        });
        _coordinator.Discovery.PeersChanged += peers => _dispatcher.BeginInvoke(() => RefreshDiscoveredPeers(peers));
        _coordinator.NetworkHost.PeerPaired += _ => _dispatcher.BeginInvoke(RefreshTrustedPeers);
        _coordinator.NetworkHost.ConnectionFailed += reason => _dispatcher.BeginInvoke(() =>
        {
            IsConnecting = false;
            PairingBannerText = reason;
        });
        _coordinator.FileTransferProgressed += prog => _dispatcher.BeginInvoke(() => UpsertTransfer(prog));

        RefreshLocalIps();
        RefreshState();
        RefreshTrustedPeers();
        RefreshDiscoveredPeers(_coordinator.Discovery.GetCurrentPeers());
    }

    public void RefreshLocalIps()
    {
        var nics = PeerDiscoveryService.GetActiveIPv4Interfaces();
        LocalIpSummary = nics.Count == 0
            ? "No active IPv4 network"
            : string.Join(" · ", nics.Select(n => $"{n.InterfaceName}: {n.Address}"));
    }

    public void RefreshState()
    {
        ConnectionBadge = _coordinator.StateMachine.Connection.ToString();
        OwnershipBadge = _coordinator.StateMachine.Ownership.ToString();
        var session = _coordinator.NetworkHost.ActiveSession;
        ActivePeerText = session != null ? $"{session.PeerDeviceName} ({session.PeerAddress})" : "None";
        if (session == null) LatencyText = "—";
        RefreshLocalIps();
    }

    public void RefreshTrustedPeers()
    {
        TrustedPeers.Clear();
        lock (_coordinator.Settings.TrustedPeers)
        {
            foreach (var p in _coordinator.Settings.TrustedPeers)
            {
                TrustedPeers.Add(p);
            }
        }
    }

    private void RefreshDiscoveredPeers(IReadOnlyList<DiscoveredPeer> peers)
    {
        DiscoveredPeers.Clear();
        foreach (var p in peers)
        {
            DiscoveredPeers.Add(p);
        }
    }

    private void UpsertTransfer(FileTransferProgress progress)
    {
        for (int i = 0; i < Transfers.Count; i++)
        {
            if (Transfers[i].TransferId == progress.TransferId)
            {
                Transfers[i] = progress;
                return;
            }
        }
        Transfers.Insert(0, progress);
        while (Transfers.Count > 30) Transfers.RemoveAt(Transfers.Count - 1);
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
