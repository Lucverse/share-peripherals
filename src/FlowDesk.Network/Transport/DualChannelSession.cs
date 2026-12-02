using System.Collections.Concurrent;
using System.Net.Security;
using System.Net.Sockets;
using FlowDesk.Core.Models;
using FlowDesk.Core.Protocol;

namespace FlowDesk.Network.Transport;

/// <summary>
/// Represents an active authenticated connection to one peer laptop over two TLS streams:
/// - Control/Input TCP stream (NoDelay = true, coalesced mouse deltas, zero bulk head-of-line blocking)
/// - Bulk TCP stream (clipboard payloads & chunked file transfers)
/// </summary>
public sealed class DualChannelSession : IAsyncDisposable
{
    private readonly TcpClient _controlTcp;
    private readonly SslStream _controlSsl;
    private readonly ConcurrentQueue<NetworkMessage> _controlQueue = new();
    private readonly Lock _deltaLock = new();
    private readonly SemaphoreSlim _controlSignal = new(0);

    private readonly ConcurrentQueue<NetworkMessage> _bulkQueue = new();
    private readonly SemaphoreSlim _bulkSignal = new(0);
    private readonly Lock _bulkAttachLock = new();

    private TcpClient? _bulkTcp;
    private SslStream? _bulkSsl;
    private CancellationTokenSource? _cts;
    private Task? _controlReadTask;
    private Task? _controlWriteTask;
    private Task? _bulkReadTask;
    private Task? _bulkWriteTask;
    private Task? _heartbeatTask;

    private int _pendingDeltaX;
    private int _pendingDeltaY;
    private long _pendingDeltaSeq;
    private long _pendingDeltaEpoch;
    private bool _hasPendingDelta;
    private long _lastHeartbeatSentTicks;
    private int _disposed;

    public Guid PeerDeviceId { get; }
    public string PeerDeviceName { get; }
    public string PeerAddress { get; }
    public int PeerBulkPort { get; }
    public string PeerThumbprint { get; }
    public double LatencyMs { get; private set; }
    public bool HasBulkChannel { get { lock (_bulkAttachLock) return _bulkSsl != null; } }

    public event Action<DualChannelSession, NetworkMessage>? ControlMessageReceived;
    public event Action<DualChannelSession, NetworkMessage>? BulkMessageReceived;
    public event Action<DualChannelSession, double>? LatencyUpdated;
    public event Action<DualChannelSession, string>? Disconnected;

    public DualChannelSession(
        Guid peerDeviceId,
        string peerDeviceName,
        string peerAddress,
        int peerBulkPort,
        string peerThumbprint,
        TcpClient controlTcp,
        SslStream controlSsl)
    {
        PeerDeviceId = peerDeviceId;
        PeerDeviceName = peerDeviceName;
        PeerAddress = peerAddress;
        PeerBulkPort = peerBulkPort;
        PeerThumbprint = peerThumbprint;
        _controlTcp = controlTcp;
        _controlSsl = controlSsl;
        _controlTcp.NoDelay = true;
    }

    public void Start()
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _controlReadTask = Task.Run(() => ReadLoopAsync(_controlSsl, isControl: true, ct));
        _controlWriteTask = Task.Run(() => ControlWriteLoopAsync(ct));
        _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(ct));
    }

    public void AttachBulkStream(TcpClient bulkTcp, SslStream bulkSsl)
    {
        lock (_bulkAttachLock)
        {
            _bulkTcp?.Dispose();
            _bulkSsl?.Dispose();
            _bulkTcp = bulkTcp;
            _bulkSsl = bulkSsl;
        }

        if (_cts != null && !_cts.IsCancellationRequested)
        {
            var ct = _cts.Token;
            _bulkReadTask = Task.Run(() => ReadLoopAsync(bulkSsl, isControl: false, ct));
            _bulkWriteTask = Task.Run(() => BulkWriteLoopAsync(bulkSsl, ct));
        }
    }

    public void EnqueueMouseDelta(int dx, int dy, long sequence, long epoch)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        lock (_deltaLock)
        {
            _pendingDeltaX += dx;
            _pendingDeltaY += dy;
            _pendingDeltaSeq = sequence;
            _pendingDeltaEpoch = epoch;
            _hasPendingDelta = true;
        }

        if (_controlSignal.CurrentCount == 0)
        {
            _controlSignal.Release();
        }
    }

    public void SendControl(NetworkMessage message, bool flushMouseDeltaFirst = false)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        if (flushMouseDeltaFirst)
        {
            FlushMouseDeltaToQueue();
        }

        _controlQueue.Enqueue(message);
        if (_controlSignal.CurrentCount == 0)
        {
            _controlSignal.Release();
        }
    }

    public void SendBulk(NetworkMessage message)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _bulkQueue.Enqueue(message);
        if (_bulkSignal.CurrentCount == 0)
        {
            _bulkSignal.Release();
        }
    }

    private void FlushMouseDeltaToQueue()
    {
        lock (_deltaLock)
        {
            if (!_hasPendingDelta) return;
            if (_pendingDeltaX != 0 || _pendingDeltaY != 0)
            {
                _controlQueue.Enqueue(NetworkMessage.Create(
                    MessageType.MouseDelta,
                    new MouseDeltaPayload { DeltaX = _pendingDeltaX, DeltaY = _pendingDeltaY },
                    _pendingDeltaSeq,
                    _pendingDeltaEpoch));
            }
            _pendingDeltaX = 0;
            _pendingDeltaY = 0;
            _hasPendingDelta = false;
        }
    }

    private async Task ControlWriteLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _controlSignal.WaitAsync(ct).ConfigureAwait(false);

                while (_controlQueue.TryDequeue(out var msg))
                {
                    await NetworkMessage.WriteFrameAsync(_controlSsl, msg, ct).ConfigureAwait(false);
                }

                NetworkMessage? deltaMsg = null;
                lock (_deltaLock)
                {
                    if (_hasPendingDelta)
                    {
                        if (_pendingDeltaX != 0 || _pendingDeltaY != 0)
                        {
                            deltaMsg = NetworkMessage.Create(
                                MessageType.MouseDelta,
                                new MouseDeltaPayload { DeltaX = _pendingDeltaX, DeltaY = _pendingDeltaY },
                                _pendingDeltaSeq,
                                _pendingDeltaEpoch);
                        }
                        _pendingDeltaX = 0;
                        _pendingDeltaY = 0;
                        _hasPendingDelta = false;
                    }
                }

                if (deltaMsg != null)
                {
                    await NetworkMessage.WriteFrameAsync(_controlSsl, deltaMsg, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            NotifyDisconnected($"Control write error: {ex.Message}");
        }
    }

    private async Task BulkWriteLoopAsync(SslStream bulkSsl, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _bulkSignal.WaitAsync(ct).ConfigureAwait(false);
                while (_bulkQueue.TryDequeue(out var msg))
                {
                    await NetworkMessage.WriteFrameAsync(bulkSsl, msg, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            NotifyDisconnected($"Bulk write error: {ex.Message}");
        }
    }

    private async Task ReadLoopAsync(SslStream stream, bool isControl, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var msg = await NetworkMessage.ReadFrameAsync(stream, ct).ConfigureAwait(false);
                if (msg == null)
                {
                    NotifyDisconnected(isControl ? "Peer closed control connection" : "Peer closed bulk connection");
                    break;
                }

                if (isControl)
                {
                    if (msg.Type == MessageType.Heartbeat)
                    {
                        var hb = msg.DeserializePayload<HeartbeatPayload>();
                        SendControl(NetworkMessage.Create(MessageType.HeartbeatAck, hb));
                        continue;
                    }
                    if (msg.Type == MessageType.HeartbeatAck)
                    {
                        var ack = msg.DeserializePayload<HeartbeatPayload>();
                        long rttTicks = DateTime.UtcNow.Ticks - ack.TimestampTicksUtc;
                        if (rttTicks >= 0)
                        {
                            LatencyMs = TimeSpan.FromTicks(rttTicks).TotalMilliseconds;
                            LatencyUpdated?.Invoke(this, LatencyMs);
                        }
                        continue;
                    }
                    if (msg.Type == MessageType.Disconnect)
                    {
                        NotifyDisconnected("Peer requested disconnect");
                        break;
                    }

                    ControlMessageReceived?.Invoke(this, msg);
                }
                else
                {
                    BulkMessageReceived?.Invoke(this, msg);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            NotifyDisconnected(ex.Message);
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(2000, ct).ConfigureAwait(false);
                long now = DateTime.UtcNow.Ticks;
                _lastHeartbeatSentTicks = now;
                SendControl(NetworkMessage.Create(MessageType.Heartbeat, new HeartbeatPayload
                {
                    TimestampTicksUtc = _lastHeartbeatSentTicks
                }));
            }
        }
        catch (OperationCanceledException) { }
    }

    private void NotifyDisconnected(string reason)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts?.Cancel();
        Disconnected?.Invoke(this, reason);
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        _cts?.Cancel();

        try { _controlSsl.Dispose(); } catch { }
        try { _controlTcp.Dispose(); } catch { }
        lock (_bulkAttachLock)
        {
            try { _bulkSsl?.Dispose(); } catch { }
            try { _bulkTcp?.Dispose(); } catch { }
        }

        _cts?.Dispose();
        _controlSignal.Dispose();
        _bulkSignal.Dispose();
        await Task.CompletedTask;
    }
}
