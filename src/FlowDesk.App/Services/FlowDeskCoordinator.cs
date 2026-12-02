using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using FlowDesk.Core.Display;
using FlowDesk.Core.Logging;
using FlowDesk.Core.Models;
using FlowDesk.Core.Protocol;
using FlowDesk.Core.State;
using FlowDesk.Network.Discovery;
using FlowDesk.Network.Security;
using FlowDesk.Network.Transport;
using FlowDesk.Windows.Clipboard;
using FlowDesk.Windows.Display;
using FlowDesk.Windows.Input;
using Microsoft.Win32;

namespace FlowDesk.App.Services;

public sealed class FlowDeskCoordinator : IAsyncDisposable
{
    private const int FileChunkBytes = 64 * 1024;

    private readonly SettingsStore _settingsStore;
    private readonly DeviceCertificateManager _certManager;
    private readonly ScreenManager _screenManager = new();
    private readonly EdgeDetector _localEdgeDetector = new();
    private readonly EdgeDetector _remoteReturnEdgeDetector = new();
    private readonly InputInjector _injector = new();
    private readonly KeyStateTracker _remoteSentTracker = new();

    private readonly InputHookEngine _hookEngine;
    private readonly ClipboardBridge _clipboard;
    private readonly PeerDiscoveryService _discovery;
    private readonly FlowDeskNetworkHost _networkHost;

    private readonly ConcurrentDictionary<Guid, IncomingTransferState> _incomingTransfers = new();
    private readonly ConcurrentDictionary<Guid, List<string>> _completedBatchFiles = new();
    private readonly ConcurrentDictionary<Guid, int> _expectedBatchCounts = new();

    private readonly CancellationTokenSource _cts = new();
    private Task? _inputLoopTask;

    private ScreenEdge _enteredFromEdge = ScreenEdge.Left;
    private double _deltaRemainderX;
    private double _deltaRemainderY;
    private CapturedClipboardSnapshot? _latestLocalClipboard;
    private ClipboardOfferPayload? _latestRemoteOffer;
    private DateTimeOffset _lastAutoConnectAttempt = DateTimeOffset.MinValue;

    public FlowDeskLogger Logger { get; } = new();
    public AppSettings Settings { get; }
    public OwnershipStateMachine StateMachine { get; } = new();
    public FlowDeskNetworkHost NetworkHost => _networkHost;
    public PeerDiscoveryService Discovery => _discovery;
    public string CertificateThumbprint => _certManager.ThumbprintSha256;

    public event Action<string>? LogAdded;
    public event Action<FileTransferProgress>? FileTransferProgressed;
    public event Action<double>? LatencyUpdated;
    public event Action? StateChanged;

    private sealed class IncomingTransferState : IDisposable
    {
        public Guid TransferId { get; init; }
        public Guid BatchOfferId { get; init; }
        public string FileName { get; init; } = "";
        public string TempPath { get; init; } = "";
        public string FinalPath { get; init; } = "";
        public long ExpectedSize { get; init; }
        public string ExpectedSha256 { get; init; } = "";
        public int TotalFiles { get; init; }
        public FileStream Stream { get; init; } = null!;
        public long BytesReceived { get; set; }

        public void Dispose() => Stream.Dispose();
    }

    public FlowDeskCoordinator(SettingsStore settingsStore)
    {
        _settingsStore = settingsStore;
        Logger.EnableFileLogging(Path.Combine(_settingsStore.AppDataDirectory, "logs"));
        Logger.EntryLogged += entry => LogAdded?.Invoke(entry.FormattedConsoleLine);

        Settings = _settingsStore.Load();

        _certManager = DeviceCertificateManager.LoadOrCreate(
            Settings.LocalDeviceId,
            Settings.LocalDeviceName,
            _settingsStore.AppDataDirectory);

        _hookEngine = new InputHookEngine(StateMachine);
        _clipboard = new ClipboardBridge(Settings.LocalDeviceId);
        _discovery = new PeerDiscoveryService(
            Settings.LocalDeviceId,
            () => Settings.LocalDeviceName,
            Settings.ControlPort,
            Settings.DiscoveryPort,
            _certManager.ThumbprintSha256,
            Logger);

        _networkHost = new FlowDeskNetworkHost(
            Settings,
            _certManager,
            () =>
            {
                var r = _screenManager.GetVirtualScreenBounds();
                return (r.Width, r.Height);
            },
            Logger);

        WireEvents();
    }

    private void WireEvents()
    {
        StateMachine.ConnectionChanged += (_, next) =>
        {
            Logger.Info("STATE", $"Connection -> {next}");
            StateChanged?.Invoke();
        };
        StateMachine.OwnershipChanged += (prev, next, epoch) =>
        {
            Logger.Info("INPUT", $"Ownership: {prev} -> {next} (epoch {epoch})");
            StateChanged?.Invoke();
        };

        _networkHost.PeerPaired += _ => SaveSettings();
        _networkHost.SessionConnected += OnSessionConnected;
        _networkHost.SessionDisconnected += OnSessionDisconnected;

        _discovery.PeersChanged += OnPeersDiscovered;
        _clipboard.ClipboardCaptured += OnLocalClipboardCaptured;

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
    }

    public void Start()
    {
        _hookEngine.Start();
        Logger.Info("INPUT", $"Hooks active — Keyboard:{_hookEngine.IsKeyboardHookActive}, Mouse:{_hookEngine.IsMouseHookActive}, RawInput:{_hookEngine.IsRawInputActive}");

        _clipboard.Start();
        _networkHost.Start();
        _discovery.Start();

        _inputLoopTask = Task.Run(() => ProcessCapturedInputsAsync(_cts.Token));
        Logger.Info("APP", $"FlowDesk ready as '{Settings.LocalDeviceName}' (ID {Settings.LocalDeviceId.ToString()[..8]})");
    }

    public void SaveSettings() => _settingsStore.Save(Settings);

    public void ForceReturnToLocal(string reason, bool notifyPeer = true)
    {
        var previous = StateMachine.Ownership;
        _hookEngine.UnparkCursor();
        _injector.ReleaseAllInjected();
        _remoteSentTracker.DrainAll();
        _localEdgeDetector.Reset(150);
        _remoteReturnEdgeDetector.Reset(150);

        if (previous != InputOwnership.Local)
        {
            StateMachine.ReturnToLocal();
            var session = _networkHost.ActiveSession;
            if (notifyPeer && session != null)
            {
                if (previous == InputOwnership.Remote)
                {
                    session.SendControl(NetworkMessage.CreateEmpty(MessageType.ReleaseAllInputs, epoch: StateMachine.Epoch));
                }
                else if (previous == InputOwnership.ReceivingRemote)
                {
                    session.SendControl(NetworkMessage.CreateEmpty(MessageType.OwnershipReclaim, epoch: StateMachine.Epoch));
                }
            }
            Log($"Returned control to Local ({reason})");
        }
    }

    public void SwitchControlToRemoteManual()
    {
        var session = _networkHost.ActiveSession;
        if (session == null || StateMachine.Connection != ConnectionState.Connected)
        {
            Log("Cannot switch control: no connected peer.");
            return;
        }

        if (StateMachine.Ownership != InputOwnership.Local)
        {
            ForceReturnToLocal("Manual toggle");
            return;
        }

        if (StateMachine.TryTakeRemoteControl(out long epoch))
        {
            var bounds = _screenManager.GetVirtualScreenBounds();
            _hookEngine.ParkCursor(bounds.CenterX, bounds.CenterY);
            _localEdgeDetector.Reset(150);

            session.SendControl(NetworkMessage.Create(
                MessageType.OwnershipTakeover,
                new EdgeTransitionPayload
                {
                    EnteredFromEdge = Settings.Layout.PeerEdge.Opposite(),
                    NormalizedPositionAlongEdge = 0.5
                },
                epoch: epoch), flushMouseDeltaFirst: true);

            Log($"Switched control to {session.PeerDeviceName}");
        }
    }

    private async Task ProcessCapturedInputsAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var item in _hookEngine.Events.ReadAllAsync(ct).ConfigureAwait(false))
            {
                switch (item.Kind)
                {
                    case CapturedEventKind.EmergencyEscape:
                        ForceReturnToLocal("Emergency hotkey Ctrl+Alt+Shift+F12");
                        break;

                    case CapturedEventKind.LocalPhysicalReclaim:
                        if (Settings.ReclaimOnLocalInput && StateMachine.Ownership == InputOwnership.ReceivingRemote)
                        {
                            ForceReturnToLocal("Physical input on local device");
                        }
                        break;

                    case CapturedEventKind.LocalCursorProbe:
                        HandleLocalCursorProbe(item);
                        break;

                    case CapturedEventKind.MouseDelta:
                        HandleCapturedMouseDelta(item.MouseDelta);
                        break;

                    case CapturedEventKind.Keyboard:
                        HandleCapturedKeyboard(item.Keyboard);
                        break;

                    case CapturedEventKind.MouseButton:
                        HandleCapturedMouseButton(item.MouseButton);
                        break;

                    case CapturedEventKind.MouseScroll:
                        HandleCapturedMouseScroll(item.MouseScroll);
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void HandleLocalCursorProbe(CapturedInputItem item)
    {
        if (StateMachine.Ownership != InputOwnership.Local ||
            StateMachine.Connection != ConnectionState.Connected)
        {
            return;
        }

        var session = _networkHost.ActiveSession;
        if (session == null) return;

        var bounds = _screenManager.GetVirtualScreenBounds();
        var trigger = _localEdgeDetector.EvaluateLocalMove(
            item.CursorX,
            item.CursorY,
            item.MouseDelta.DeltaX,
            item.MouseDelta.DeltaY,
            bounds,
            Settings.Layout,
            item.IsMouseButtonHeld,
            Settings.Layout.PeerEdge);

        if (trigger == null) return;

        if (StateMachine.TryTakeRemoteControl(out long epoch))
        {
            _hookEngine.ParkCursor(bounds.CenterX, bounds.CenterY);
            _localEdgeDetector.Reset(150);
            _deltaRemainderX = 0;
            _deltaRemainderY = 0;

            session.SendControl(NetworkMessage.Create(
                MessageType.OwnershipTakeover,
                new EdgeTransitionPayload
                {
                    EnteredFromEdge = trigger.Value.ExitEdge.Opposite(),
                    NormalizedPositionAlongEdge = trigger.Value.NormalizedPositionAlongEdge
                },
                epoch: epoch), flushMouseDeltaFirst: true);
        }
    }

    private void HandleCapturedMouseDelta(MouseDeltaEvent ev)
    {
        if (StateMachine.Ownership != InputOwnership.Remote) return;
        var session = _networkHost.ActiveSession;
        if (session == null) return;

        double sens = Math.Clamp(Settings.MouseSensitivityMultiplier, 0.2, 3.0);
        double scaledX = ev.DeltaX * sens + _deltaRemainderX;
        double scaledY = ev.DeltaY * sens + _deltaRemainderY;
        int sendX = (int)Math.Truncate(scaledX);
        int sendY = (int)Math.Truncate(scaledY);
        _deltaRemainderX = scaledX - sendX;
        _deltaRemainderY = scaledY - sendY;

        if (sendX != 0 || sendY != 0)
        {
            session.EnqueueMouseDelta(sendX, sendY, ev.Sequence, StateMachine.Epoch);
        }
    }

    private void HandleCapturedKeyboard(KeyboardEvent ev)
    {
        if (StateMachine.Ownership != InputOwnership.Remote) return;
        var session = _networkHost.ActiveSession;
        if (session == null) return;

        _remoteSentTracker.RecordKey(ev.VirtualKey, ev.ScanCode, ev.IsExtended, ev.IsKeyDown);
        session.SendControl(NetworkMessage.Create(
            MessageType.KeyboardInput,
            new KeyboardInputPayload
            {
                VirtualKey = ev.VirtualKey,
                ScanCode = ev.ScanCode,
                IsKeyDown = ev.IsKeyDown,
                IsExtended = ev.IsExtended
            },
            ev.Sequence,
            StateMachine.Epoch));
    }

    private void HandleCapturedMouseButton(MouseButtonEvent ev)
    {
        if (StateMachine.Ownership != InputOwnership.Remote) return;
        var session = _networkHost.ActiveSession;
        if (session == null) return;

        _remoteSentTracker.RecordMouseButton(ev.Button, ev.IsDown);
        session.SendControl(NetworkMessage.Create(
            MessageType.MouseButton,
            new MouseButtonPayload
            {
                Button = ev.Button,
                IsDown = ev.IsDown
            },
            ev.Sequence,
            StateMachine.Epoch), flushMouseDeltaFirst: true);
    }

    private void HandleCapturedMouseScroll(MouseScrollEvent ev)
    {
        if (StateMachine.Ownership != InputOwnership.Remote) return;
        var session = _networkHost.ActiveSession;
        if (session == null) return;

        session.SendControl(NetworkMessage.Create(
            MessageType.MouseScroll,
            new MouseScrollPayload
            {
                Delta = ev.Delta,
                IsHorizontal = ev.IsHorizontal
            },
            ev.Sequence,
            StateMachine.Epoch));
    }

    private void OnSessionConnected(DualChannelSession session)
    {
        session.ControlMessageReceived += OnControlMessageReceived;
        session.BulkMessageReceived += OnBulkMessageReceived;
        session.LatencyUpdated += (_, ms) => LatencyUpdated?.Invoke(ms);

        StateMachine.SetConnectionState(ConnectionState.Connected, session.PeerDeviceId);
        SaveSettings();
    }

    private void OnSessionDisconnected(string reason)
    {
        _hookEngine.UnparkCursor();
        _injector.ReleaseAllInjected();
        _remoteSentTracker.DrainAll();
        StateMachine.SetConnectionState(ConnectionState.Disconnected);
    }

    private void OnControlMessageReceived(DualChannelSession session, NetworkMessage msg)
    {
        switch (msg.Type)
        {
            case MessageType.OwnershipTakeover:
            {
                var p = msg.DeserializePayload<EdgeTransitionPayload>();
                if (StateMachine.TryAcceptIncomingControl(msg.Epoch))
                {
                    _enteredFromEdge = p.EnteredFromEdge != ScreenEdge.None
                        ? p.EnteredFromEdge
                        : Settings.Layout.PeerEdge;

                    var bounds = _screenManager.GetVirtualScreenBounds();
                    var (x, y) = EdgeDetector.MapEntryPosition(_enteredFromEdge, p.NormalizedPositionAlongEdge, bounds);
                    _screenManager.SetCursorPosition(x, y);
                    _remoteReturnEdgeDetector.Reset(150);

                    session.SendControl(NetworkMessage.CreateEmpty(MessageType.OwnershipAck, epoch: StateMachine.Epoch));
                }
                else
                {
                    session.SendControl(NetworkMessage.CreateEmpty(MessageType.OwnershipReject, epoch: msg.Epoch));
                }
                break;
            }

            case MessageType.OwnershipReject:
                if (StateMachine.Ownership == InputOwnership.Remote)
                {
                    ForceReturnToLocal("Peer rejected ownership", notifyPeer: false);
                }
                break;

            case MessageType.OwnershipReclaim:
                if (StateMachine.Ownership == InputOwnership.Remote)
                {
                    ForceReturnToLocal("Peer reclaimed physical control", notifyPeer: false);
                }
                break;

            case MessageType.EdgeReturn:
            {
                var p = msg.DeserializePayload<EdgeTransitionPayload>();
                if (StateMachine.ReturnToLocal(msg.Epoch))
                {
                    _hookEngine.UnparkCursor();
                    _remoteSentTracker.DrainAll();
                    var bounds = _screenManager.GetVirtualScreenBounds();
                    var (x, y) = EdgeDetector.MapEntryPosition(Settings.Layout.PeerEdge, p.NormalizedPositionAlongEdge, bounds);
                    _screenManager.SetCursorPosition(x, y);
                    _localEdgeDetector.Reset(150);
                }
                break;
            }

            case MessageType.KeyboardInput:
                if (StateMachine.ShouldInjectRemoteInput(msg.Epoch))
                {
                    var k = msg.DeserializePayload<KeyboardInputPayload>();
                    _injector.InjectKeyboard(new KeyboardEvent(k.VirtualKey, k.ScanCode, k.IsKeyDown, k.IsExtended, msg.Sequence));
                }
                break;

            case MessageType.MouseDelta:
                if (StateMachine.ShouldInjectRemoteInput(msg.Epoch))
                {
                    var m = msg.DeserializePayload<MouseDeltaPayload>();
                    _injector.InjectMouseDelta(m.DeltaX, m.DeltaY);

                    var (cx, cy) = _screenManager.GetCursorPosition();
                    var bounds = _screenManager.GetVirtualScreenBounds();
                    var returnTrigger = _remoteReturnEdgeDetector.EvaluateLocalMove(
                        cx, cy, m.DeltaX, m.DeltaY,
                        bounds, Settings.Layout, isMouseButtonHeld: false, activeEdge: _enteredFromEdge);

                    if (returnTrigger != null)
                    {
                        _injector.ReleaseAllInjected();
                        StateMachine.ReturnToLocal(msg.Epoch);
                        session.SendControl(NetworkMessage.Create(
                            MessageType.EdgeReturn,
                            new EdgeTransitionPayload
                            {
                                EnteredFromEdge = _enteredFromEdge,
                                NormalizedPositionAlongEdge = returnTrigger.Value.NormalizedPositionAlongEdge
                            },
                            epoch: StateMachine.Epoch));
                    }
                }
                break;

            case MessageType.MouseButton:
                if (StateMachine.ShouldInjectRemoteInput(msg.Epoch))
                {
                    var b = msg.DeserializePayload<MouseButtonPayload>();
                    _injector.InjectMouseButton(new MouseButtonEvent(b.Button, b.IsDown, msg.Sequence));
                }
                break;

            case MessageType.MouseScroll:
                if (StateMachine.ShouldInjectRemoteInput(msg.Epoch))
                {
                    var s = msg.DeserializePayload<MouseScrollPayload>();
                    _injector.InjectMouseScroll(new MouseScrollEvent(s.Delta, s.IsHorizontal, msg.Sequence));
                }
                break;

            case MessageType.ReleaseAllInputs:
                _injector.ReleaseAllInjected();
                if (StateMachine.Ownership == InputOwnership.ReceivingRemote)
                {
                    StateMachine.ReturnToLocal(msg.Epoch);
                }
                break;
        }
    }

    private void OnLocalClipboardCaptured(CapturedClipboardSnapshot snapshot)
    {
        if (!Settings.ClipboardSyncEnabled) return;
        if (snapshot.Offer.DataType == ClipboardDataType.ImagePng && !Settings.SyncClipboardImages) return;
        if (snapshot.Offer.DataType == ClipboardDataType.FileList && !Settings.SyncClipboardFiles) return;

        _latestLocalClipboard = snapshot;
        var session = _networkHost.ActiveSession;
        if (session == null || !session.HasBulkChannel) return;

        session.SendBulk(NetworkMessage.Create(
            MessageType.ClipboardOffer,
            new ClipboardOfferPayload
            {
                OfferId = snapshot.Offer.OfferId,
                OriginDeviceId = snapshot.Offer.OriginDeviceId,
                DataType = snapshot.Offer.DataType,
                ContentHashSha256 = snapshot.Offer.ContentHashSha256,
                EstimatedBytes = snapshot.Offer.EstimatedBytes,
                FileNames = snapshot.Offer.FileNames,
                FileSizes = snapshot.Offer.FileSizes
            }));
    }

    private void OnBulkMessageReceived(DualChannelSession session, NetworkMessage msg)
    {
        switch (msg.Type)
        {
            case MessageType.ClipboardOffer:
                HandleRemoteClipboardOffer(session, msg.DeserializePayload<ClipboardOfferPayload>());
                break;

            case MessageType.ClipboardContentRequest:
                HandleRemoteClipboardRequest(session, msg.DeserializePayload<ClipboardContentRequestPayload>());
                break;

            case MessageType.ClipboardContentData:
                _ = HandleRemoteClipboardDataAsync(msg.DeserializePayload<ClipboardContentDataPayload>());
                break;

            case MessageType.FileTransferStart:
                HandleFileTransferStart(msg.DeserializePayload<FileTransferStartPayload>());
                break;

            case MessageType.FileTransferChunk:
                HandleFileTransferChunk(msg.DeserializePayload<FileTransferChunkPayload>());
                break;

            case MessageType.FileTransferComplete:
                _ = HandleFileTransferCompleteAsync(msg.DeserializePayload<FileTransferCompletePayload>());
                break;
        }
    }

    private void HandleRemoteClipboardOffer(DualChannelSession session, ClipboardOfferPayload offer)
    {
        if (!Settings.ClipboardSyncEnabled) return;
        if (offer.OriginDeviceId == Settings.LocalDeviceId) return;
        if (offer.DataType == ClipboardDataType.ImagePng && !Settings.SyncClipboardImages) return;
        if (offer.DataType == ClipboardDataType.FileList &&
            (!Settings.SyncClipboardFiles || offer.EstimatedBytes > Settings.MaxFileTransferBytes))
        {
            if (offer.EstimatedBytes > Settings.MaxFileTransferBytes)
            {
                Log($"Skipped remote file clipboard ({offer.EstimatedBytes / (1024 * 1024)} MB exceeds limit).");
            }
            return;
        }

        _latestRemoteOffer = offer;
        session.SendBulk(NetworkMessage.Create(
            MessageType.ClipboardContentRequest,
            new ClipboardContentRequestPayload { OfferId = offer.OfferId }));
    }

    private void HandleRemoteClipboardRequest(DualChannelSession session, ClipboardContentRequestPayload req)
    {
        var snapshot = _latestLocalClipboard;
        if (snapshot == null || snapshot.Offer.OfferId != req.OfferId) return;

        if (snapshot.Offer.DataType == ClipboardDataType.Text)
        {
            session.SendBulk(NetworkMessage.Create(
                MessageType.ClipboardContentData,
                new ClipboardContentDataPayload
                {
                    OfferId = snapshot.Offer.OfferId,
                    DataType = ClipboardDataType.Text,
                    ContentHashSha256 = snapshot.Offer.ContentHashSha256,
                    TextContent = snapshot.TextContent
                }));
        }
        else if (snapshot.Offer.DataType == ClipboardDataType.ImagePng)
        {
            session.SendBulk(NetworkMessage.Create(
                MessageType.ClipboardContentData,
                new ClipboardContentDataPayload
                {
                    OfferId = snapshot.Offer.OfferId,
                    DataType = ClipboardDataType.ImagePng,
                    ContentHashSha256 = snapshot.Offer.ContentHashSha256,
                    BinaryContent = snapshot.ImagePngBytes
                }));
        }
        else if (snapshot.Offer.DataType == ClipboardDataType.FileList)
        {
            _ = Task.Run(() => StreamFilesToPeerAsync(session, snapshot));
        }
    }

    private async Task StreamFilesToPeerAsync(DualChannelSession session, CapturedClipboardSnapshot snapshot)
    {
        int total = snapshot.FilePaths.Length;
        for (int i = 0; i < total; i++)
        {
            string path = snapshot.FilePaths[i];
            if (!File.Exists(path)) continue;

            Guid transferId = Guid.NewGuid();
            var info = new FileInfo(path);
            string sha256 = await ComputeFileSha256Async(path).ConfigureAwait(false);

            session.SendBulk(NetworkMessage.Create(
                MessageType.FileTransferStart,
                new FileTransferStartPayload
                {
                    TransferId = transferId,
                    BatchOfferId = snapshot.Offer.OfferId,
                    FileName = info.Name,
                    FileSize = info.Length,
                    Sha256 = sha256,
                    FileIndex = i,
                    TotalFiles = total
                }));

            long offset = 0;
            byte[] buffer = new byte[FileChunkBytes];
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

            while (true)
            {
                int read = await fs.ReadAsync(buffer).ConfigureAwait(false);
                if (read <= 0) break;

                byte[] chunk = read == buffer.Length ? buffer.ToArray() : buffer[..read];
                session.SendBulk(NetworkMessage.Create(
                    MessageType.FileTransferChunk,
                    new FileTransferChunkPayload
                    {
                        TransferId = transferId,
                        Offset = offset,
                        Data = chunk
                    }));

                offset += read;
                FileTransferProgressed?.Invoke(new FileTransferProgress(
                    transferId, info.Name, offset, info.Length,
                    IsIncoming: false, IsCompleted: false, SavedPath: null, Error: null));
            }

            session.SendBulk(NetworkMessage.Create(
                MessageType.FileTransferComplete,
                new FileTransferCompletePayload
                {
                    TransferId = transferId,
                    Success = true,
                    Sha256 = sha256
                }));

            FileTransferProgressed?.Invoke(new FileTransferProgress(
                transferId, info.Name, info.Length, info.Length,
                IsIncoming: false, IsCompleted: true, SavedPath: path, Error: null));
        }
    }

    private async Task HandleRemoteClipboardDataAsync(ClipboardContentDataPayload data)
    {
        if (!Settings.ClipboardSyncEnabled) return;

        if (data.DataType == ClipboardDataType.Text && data.TextContent != null)
        {
            await _clipboard.ApplyTextAsync(data.TextContent, data.ContentHashSha256).ConfigureAwait(false);
            Log("Synced text clipboard from peer.");
        }
        else if (data.DataType == ClipboardDataType.ImagePng && data.BinaryContent != null && Settings.SyncClipboardImages)
        {
            await _clipboard.ApplyImagePngAsync(data.BinaryContent, data.ContentHashSha256).ConfigureAwait(false);
            Log($"Synced image clipboard ({data.BinaryContent.Length / 1024} KB) from peer.");
        }
    }

    private void HandleFileTransferStart(FileTransferStartPayload p)
    {
        if (!Settings.SyncClipboardFiles || p.FileSize > Settings.MaxFileTransferBytes) return;

        Directory.CreateDirectory(Settings.ReceivedFilesFolder);
        string safeName = Path.GetFileName(p.FileName);
        if (string.IsNullOrWhiteSpace(safeName)) safeName = $"file_{p.TransferId:N}";

        string finalPath = GetUniqueDestinationPath(Settings.ReceivedFilesFolder, safeName);
        string tempPath = finalPath + ".part";

        var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None);
        var state = new IncomingTransferState
        {
            TransferId = p.TransferId,
            BatchOfferId = p.BatchOfferId,
            FileName = safeName,
            TempPath = tempPath,
            FinalPath = finalPath,
            ExpectedSize = p.FileSize,
            ExpectedSha256 = p.Sha256,
            TotalFiles = Math.Max(1, p.TotalFiles),
            Stream = fs
        };

        _expectedBatchCounts[p.BatchOfferId] = state.TotalFiles;
        _incomingTransfers[p.TransferId] = state;

        FileTransferProgressed?.Invoke(new FileTransferProgress(
            p.TransferId, safeName, 0, p.FileSize,
            IsIncoming: true, IsCompleted: false, SavedPath: null, Error: null));
    }

    private void HandleFileTransferChunk(FileTransferChunkPayload p)
    {
        if (!_incomingTransfers.TryGetValue(p.TransferId, out var state)) return;
        if (state.BytesReceived + p.Data.Length > Settings.MaxFileTransferBytes) return;

        state.Stream.Write(p.Data, 0, p.Data.Length);
        state.BytesReceived += p.Data.Length;

        FileTransferProgressed?.Invoke(new FileTransferProgress(
            state.TransferId, state.FileName, state.BytesReceived, state.ExpectedSize,
            IsIncoming: true, IsCompleted: false, SavedPath: null, Error: null));
    }

    private async Task HandleFileTransferCompleteAsync(FileTransferCompletePayload p)
    {
        if (!_incomingTransfers.TryRemove(p.TransferId, out var state)) return;

        try
        {
            await state.Stream.FlushAsync().ConfigureAwait(false);
            state.Dispose();

            string actualHash = await ComputeFileSha256Async(state.TempPath).ConfigureAwait(false);
            if (!p.Success || !string.Equals(actualHash, state.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(state.TempPath); } catch { }
                FileTransferProgressed?.Invoke(new FileTransferProgress(
                    state.TransferId, state.FileName, state.BytesReceived, state.ExpectedSize,
                    IsIncoming: true, IsCompleted: true, SavedPath: null, Error: "SHA-256 verification failed"));
                return;
            }

            File.Move(state.TempPath, state.FinalPath, overwrite: true);
            Log($"Received file '{state.FileName}' -> {state.FinalPath}");

            FileTransferProgressed?.Invoke(new FileTransferProgress(
                state.TransferId, state.FileName, state.ExpectedSize, state.ExpectedSize,
                IsIncoming: true, IsCompleted: true, SavedPath: state.FinalPath, Error: null));

            var batchList = _completedBatchFiles.GetOrAdd(state.BatchOfferId, _ => []);
            List<string>? readyFiles = null;
            lock (batchList)
            {
                batchList.Add(state.FinalPath);
                if (_expectedBatchCounts.TryGetValue(state.BatchOfferId, out int expected) &&
                    batchList.Count >= expected)
                {
                    readyFiles = [.. batchList];
                }
            }

            if (readyFiles != null)
            {
                _completedBatchFiles.TryRemove(state.BatchOfferId, out _);
                _expectedBatchCounts.TryRemove(state.BatchOfferId, out _);
                string hash = _latestRemoteOffer?.ContentHashSha256 ?? actualHash;
                await _clipboard.ApplyFileDropListAsync(readyFiles, hash).ConfigureAwait(false);
                Log($"Ready to paste {readyFiles.Count} file(s) via Ctrl+V.");
            }
        }
        catch (Exception ex)
        {
            Log($"File receive error ({state.FileName}): {ex.Message}");
        }
    }

    private void OnPeersDiscovered(IReadOnlyList<DiscoveredPeer> peers)
    {
        if (StateMachine.Connection != ConnectionState.Disconnected) return;
        if ((DateTimeOffset.UtcNow - _lastAutoConnectAttempt).TotalSeconds < 4) return;

        foreach (var peer in peers)
        {
            TrustedPeer? trusted;
            lock (Settings.TrustedPeers)
            {
                trusted = Settings.TrustedPeers.FirstOrDefault(t => t.DeviceId == peer.DeviceId);
            }

            // Deterministic glare tie-breaker: only the lower DeviceId initiates auto-reconnect
            if (trusted != null && Settings.LocalDeviceId.CompareTo(peer.DeviceId) < 0)
            {
                _lastAutoConnectAttempt = DateTimeOffset.UtcNow;
                _ = _networkHost.ConnectOrPairAsync(peer.Address, peer.ControlPort, _cts.Token);
                break;
            }
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            ForceReturnToLocal("System suspending");
        }
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect)
        {
            ForceReturnToLocal("Windows session locked");
        }
    }

    private static string GetUniqueDestinationPath(string folder, string fileName)
    {
        string path = Path.Combine(folder, fileName);
        if (!File.Exists(path)) return path;

        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        for (int i = 1; i < 1000; i++)
        {
            string candidate = Path.Combine(folder, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(folder, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    private static async Task<string> ComputeFileSha256Async(string filePath)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] hash = await SHA256.HashDataAsync(fs).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private void Log(string message) => Logger.Info("APP", message);

    public async ValueTask DisposeAsync()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;

        ForceReturnToLocal("Application shutdown");
        _cts.Cancel();

        _discovery.Dispose();
        await _networkHost.DisposeAsync().ConfigureAwait(false);
        _clipboard.Dispose();
        _hookEngine.Dispose();
        SaveSettings();
        Logger.Dispose();
        _cts.Dispose();
    }
}
