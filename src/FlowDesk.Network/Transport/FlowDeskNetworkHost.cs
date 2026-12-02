using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FlowDesk.Core.Logging;
using FlowDesk.Core.Models;
using FlowDesk.Core.Protocol;
using FlowDesk.Network.Security;

namespace FlowDesk.Network.Transport;

public sealed record PairingApprovalRequest(
    Guid PeerDeviceId,
    string PeerDeviceName,
    string PeerAddress,
    string VerificationCode);

/// <summary>
/// Listens for incoming Control & Bulk TLS 1.3 connections, initiates outbound peer connections,
/// handles mutual certificate thumbprint verification, and orchestrates 6-digit pairing.
/// </summary>
public sealed class FlowDeskNetworkHost : IAsyncDisposable
{
    private readonly AppSettings _settings;
    private readonly DeviceCertificateManager _certManager;
    private readonly Func<(int Width, int Height)> _getScreenSize;
    private readonly FlowDeskLogger? _logger;
    private readonly Lock _sessionLock = new();

    private TcpListener? _controlListener;
    private TcpListener? _bulkListener;
    private CancellationTokenSource? _cts;
    private DualChannelSession? _activeSession;

    public DualChannelSession? ActiveSession
    {
        get { lock (_sessionLock) return _activeSession; }
    }

    /// <summary>
    /// Invoked on the responder when an untrusted peer requests pairing.
    /// Must return true if the user confirms the 6-digit verification code.
    /// </summary>
    public Func<PairingApprovalRequest, Task<bool>>? ApproveIncomingPairingAsync { get; set; }

    /// <summary>
    /// Invoked on the initiator to display the 6-digit code while waiting for the peer to confirm.
    /// </summary>
    public Action<PairingApprovalRequest>? OutgoingPairingCodeGenerated { get; set; }

    public event Action<DualChannelSession>? SessionConnected;
    public event Action<string>? SessionDisconnected;
    public event Action<TrustedPeer>? PeerPaired;
    public event Action<string>? DiagnosticLog;
    public event Action<string>? ConnectionFailed;

    public FlowDeskNetworkHost(
        AppSettings settings,
        DeviceCertificateManager certManager,
        Func<(int Width, int Height)> getScreenSize,
        FlowDeskLogger? logger = null)
    {
        _settings = settings;
        _certManager = certManager;
        _getScreenSize = getScreenSize;
        _logger = logger;
    }

    private void LogInfo(string msg)
    {
        _logger?.Info("NET", msg);
        DiagnosticLog?.Invoke(msg);
    }

    private void LogWarn(string msg)
    {
        _logger?.Warn("NET", msg);
        DiagnosticLog?.Invoke(msg);
    }

    private void LogError(string msg)
    {
        _logger?.Error("NET", msg);
        DiagnosticLog?.Invoke(msg);
    }

    public void Start()
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();

        _controlListener = new TcpListener(IPAddress.Any, _settings.ControlPort);
        _controlListener.Start();

        _bulkListener = new TcpListener(IPAddress.Any, _settings.BulkPort);
        _bulkListener.Start();

        _ = Task.Run(() => AcceptLoopAsync(_controlListener, isControl: true, _cts.Token));
        _ = Task.Run(() => AcceptLoopAsync(_bulkListener, isControl: false, _cts.Token));

        LogInfo($"Listening on TLS TCP ports {_settings.ControlPort} (control) / {_settings.BulkPort} (bulk)");
    }

    public async Task<bool> ConnectOrPairAsync(string host, int controlPort, CancellationToken ct = default)
    {
        TcpClient? controlTcp = null;
        SslStream? controlSsl = null;

        try
        {
            LogInfo($"Connecting TCP to {host}:{controlPort}...");
            controlTcp = new TcpClient { NoDelay = true };
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(5));
            await controlTcp.ConnectAsync(host, controlPort, connectCts.Token).ConfigureAwait(false);
            LogInfo($"TCP connected to {host}:{controlPort}. Starting mutual TLS handshake...");

            string? remoteThumbprint = null;
            controlSsl = new SslStream(
                controlTcp.GetStream(),
                leaveInnerStreamOpen: false,
                (_, cert, _, _) =>
                {
                    if (cert != null)
                    {
                        using var x509 = new X509Certificate2(cert);
                        remoteThumbprint = Convert.ToHexStringLower(x509.GetCertHash(HashAlgorithmName.SHA256));
                    }
                    return cert != null;
                });

            await controlSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "FlowDesk-Peer",
                ClientCertificates = [_certManager.Certificate],
                EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, connectCts.Token).ConfigureAwait(false);
            LogInfo($"TLS established ({controlSsl.SslProtocol}). Sending Handshake...");

            var (w, h) = _getScreenSize();
            await NetworkMessage.WriteFrameAsync(controlSsl, NetworkMessage.Create(
                MessageType.Handshake,
                new HandshakePayload
                {
                    DeviceId = _settings.LocalDeviceId,
                    DeviceName = _settings.LocalDeviceName,
                    CertificateThumbprint = _certManager.ThumbprintSha256,
                    Channel = ChannelKind.Control,
                    BulkPort = _settings.BulkPort,
                    ScreenWidth = w,
                    ScreenHeight = h
                }), connectCts.Token).ConfigureAwait(false);

            var ackFrame = await NetworkMessage.ReadFrameAsync(controlSsl, connectCts.Token).ConfigureAwait(false);
            if (ackFrame == null || ackFrame.Type != MessageType.HandshakeAck)
            {
                throw new InvalidOperationException("Missing HandshakeAck from peer.");
            }

            var ack = ackFrame.DeserializePayload<HandshakeAckPayload>();
            if (remoteThumbprint == null)
            {
                throw new InvalidOperationException("Peer did not present a TLS certificate.");
            }

            LogInfo($"HandshakeAck from {ack.DeviceName}: Accepted={ack.Accepted}, RequiresPairing={ack.RequiresPairing}, BulkPort={ack.BulkPort}");

            if (!ack.Accepted && ack.RequiresPairing)
            {
                string code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
                LogInfo($"Initiating pairing with {ack.DeviceName} — code {code}");
                OutgoingPairingCodeGenerated?.Invoke(new PairingApprovalRequest(ack.DeviceId, ack.DeviceName, host, code));

                await NetworkMessage.WriteFrameAsync(controlSsl, NetworkMessage.Create(
                    MessageType.PairRequest,
                    new PairRequestPayload
                    {
                        DeviceId = _settings.LocalDeviceId,
                        DeviceName = _settings.LocalDeviceName,
                        CertificateThumbprint = _certManager.ThumbprintSha256,
                        VerificationCode = code
                    }), ct).ConfigureAwait(false);

                using var pairTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                pairTimeout.CancelAfter(TimeSpan.FromSeconds(45));
                var decisionFrame = await NetworkMessage.ReadFrameAsync(controlSsl, pairTimeout.Token).ConfigureAwait(false);
                if (decisionFrame == null || decisionFrame.Type != MessageType.PairConfirm)
                {
                    throw new InvalidOperationException("Pairing failed or timed out waiting for peer approval.");
                }

                var decision = decisionFrame.DeserializePayload<PairDecisionPayload>();
                if (!decision.Approved || decision.VerificationCode != code)
                {
                    throw new InvalidOperationException(string.IsNullOrEmpty(decision.Reason)
                        ? "Pairing was rejected by the remote device."
                        : decision.Reason);
                }

                var trusted = SaveTrustedPeer(ack.DeviceId, ack.DeviceName, remoteThumbprint, host, controlPort);
                PeerPaired?.Invoke(trusted);
                LogInfo($"Paired and trusted {ack.DeviceName} ({remoteThumbprint[..12]}...)");
            }
            else if (!ack.Accepted)
            {
                throw new InvalidOperationException($"Connection rejected: {ack.RejectReason}");
            }
            else
            {
                // Verify pinned thumbprint for already-trusted peer
                var existing = FindTrustedPeer(ack.DeviceId);
                if (existing == null || !string.Equals(existing.CertificateThumbprint, remoteThumbprint, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Peer TLS certificate thumbprint does not match trusted record.");
                }
                existing.LastKnownAddress = host;
                existing.LastKnownPort = controlPort;
                existing.DeviceName = ack.DeviceName;
            }

            var session = new DualChannelSession(
                ack.DeviceId,
                ack.DeviceName,
                host,
                ack.BulkPort,
                remoteThumbprint,
                controlTcp,
                controlSsl);

            await ActivateSessionAsync(session).ConfigureAwait(false);

            // Establish outbound Bulk channel
            LogInfo($"Connecting Bulk TLS channel to {host}:{ack.BulkPort}...");
            await ConnectBulkChannelAsync(session, host, ack.BulkPort, remoteThumbprint, ct).ConfigureAwait(false);

            LogInfo($"Connected to {ack.DeviceName} ({host}) over {controlSsl.SslProtocol} (Control + Bulk ready)");
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            string reason = $"Timed out connecting to {host}:{controlPort} (5s). Check Windows Firewall on the other laptop (TCP {controlPort}/{_settings.BulkPort}).";
            LogError(reason);
            ConnectionFailed?.Invoke(reason);
            try { controlSsl?.Dispose(); } catch { }
            try { controlTcp?.Dispose(); } catch { }
            return false;
        }
        catch (Exception ex)
        {
            string reason = $"Connect to {host}:{controlPort} failed: {ex.Message}";
            LogError(reason);
            ConnectionFailed?.Invoke(reason);
            try { controlSsl?.Dispose(); } catch { }
            try { controlTcp?.Dispose(); } catch { }
            return false;
        }
    }

    private async Task ConnectBulkChannelAsync(
        DualChannelSession session,
        string host,
        int bulkPort,
        string expectedThumbprint,
        CancellationToken ct)
    {
        var bulkTcp = new TcpClient();
        await bulkTcp.ConnectAsync(host, bulkPort, ct).ConfigureAwait(false);

        string? actualThumbprint = null;
        var bulkSsl = new SslStream(
            bulkTcp.GetStream(),
            leaveInnerStreamOpen: false,
            (_, cert, _, _) =>
            {
                if (cert != null)
                {
                    using var x509 = new X509Certificate2(cert);
                    actualThumbprint = Convert.ToHexStringLower(x509.GetCertHash(HashAlgorithmName.SHA256));
                }
                return cert != null;
            });

        await bulkSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "FlowDesk-Peer",
            ClientCertificates = [_certManager.Certificate],
            EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck
        }, ct).ConfigureAwait(false);

        if (!string.Equals(actualThumbprint, expectedThumbprint, StringComparison.OrdinalIgnoreCase))
        {
            bulkSsl.Dispose();
            bulkTcp.Dispose();
            throw new InvalidOperationException("Bulk TLS thumbprint mismatch.");
        }

        var (w, h) = _getScreenSize();
        await NetworkMessage.WriteFrameAsync(bulkSsl, NetworkMessage.Create(
            MessageType.Handshake,
            new HandshakePayload
            {
                DeviceId = _settings.LocalDeviceId,
                DeviceName = _settings.LocalDeviceName,
                CertificateThumbprint = _certManager.ThumbprintSha256,
                Channel = ChannelKind.Bulk,
                BulkPort = _settings.BulkPort,
                ScreenWidth = w,
                ScreenHeight = h
            }), ct).ConfigureAwait(false);

        session.AttachBulkStream(bulkTcp, bulkSsl);
    }

    private async Task AcceptLoopAsync(TcpListener listener, bool isControl, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleIncomingClientAsync(client, isControl, ct));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                LogWarn($"Accept error ({(isControl ? "control" : "bulk")}): {ex.Message}");
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleIncomingClientAsync(TcpClient tcp, bool expectedControl, CancellationToken ct)
    {
        SslStream? ssl = null;
        bool transferredOwnership = false;
        string remoteIp = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address.MapToIPv4().ToString() ?? "unknown";

        try
        {
            LogInfo($"Incoming {(expectedControl ? "control" : "bulk")} TCP connection from {remoteIp}");
            if (expectedControl)
            {
                tcp.NoDelay = true;
            }

            string? clientThumbprint = null;
            ssl = new SslStream(
                tcp.GetStream(),
                leaveInnerStreamOpen: false,
                (_, cert, _, _) =>
                {
                    if (cert != null)
                    {
                        using var x509 = new X509Certificate2(cert);
                        clientThumbprint = Convert.ToHexStringLower(x509.GetCertHash(HashAlgorithmName.SHA256));
                    }
                    return cert != null;
                });

            using var authCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            authCts.CancelAfter(TimeSpan.FromSeconds(10));

            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = _certManager.Certificate,
                ClientCertificateRequired = true,
                EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, authCts.Token).ConfigureAwait(false);

            var hsFrame = await NetworkMessage.ReadFrameAsync(ssl, authCts.Token).ConfigureAwait(false);
            if (hsFrame == null || hsFrame.Type != MessageType.Handshake)
            {
                LogWarn($"Closed {remoteIp}: missing Handshake frame.");
                return;
            }

            var hs = hsFrame.DeserializePayload<HandshakePayload>();
            if (clientThumbprint == null ||
                !string.Equals(clientThumbprint, hs.CertificateThumbprint, StringComparison.OrdinalIgnoreCase))
            {
                LogWarn($"Rejected connection from {hs.DeviceName} ({remoteIp}): TLS thumbprint mismatch.");
                return;
            }

            if (hs.Channel == ChannelKind.Bulk)
            {
                var current = ActiveSession;
                if (current != null &&
                    current.PeerDeviceId == hs.DeviceId &&
                    string.Equals(current.PeerThumbprint, clientThumbprint, StringComparison.OrdinalIgnoreCase))
                {
                    current.AttachBulkStream(tcp, ssl);
                    transferredOwnership = true;
                    LogInfo($"Bulk TLS channel attached for {hs.DeviceName}");
                }
                else
                {
                    LogWarn($"Rejected Bulk channel from {hs.DeviceName}: no matching control session.");
                }
                return;
            }

            var trusted = FindTrustedPeer(hs.DeviceId);
            bool isTrusted = trusted != null &&
                             string.Equals(trusted.CertificateThumbprint, clientThumbprint, StringComparison.OrdinalIgnoreCase);

            if (!isTrusted)
            {
                LogInfo($"Untrusted peer {hs.DeviceName} ({remoteIp}) — requesting pairing confirmation.");
                await NetworkMessage.WriteFrameAsync(ssl, NetworkMessage.Create(
                    MessageType.HandshakeAck,
                    new HandshakeAckPayload
                    {
                        Accepted = false,
                        RequiresPairing = true,
                        DeviceId = _settings.LocalDeviceId,
                        DeviceName = _settings.LocalDeviceName,
                        BulkPort = _settings.BulkPort
                    }), ct).ConfigureAwait(false);

                using var pairTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                pairTimeout.CancelAfter(TimeSpan.FromSeconds(45));
                var pairFrame = await NetworkMessage.ReadFrameAsync(ssl, pairTimeout.Token).ConfigureAwait(false);
                if (pairFrame == null || pairFrame.Type != MessageType.PairRequest)
                {
                    LogWarn($"Pairing timed out or missing PairRequest from {hs.DeviceName}.");
                    return;
                }

                var pairReq = pairFrame.DeserializePayload<PairRequestPayload>();
                LogInfo($"Showing pairing prompt for {hs.DeviceName} (code {pairReq.VerificationCode})...");
                bool approved = false;
                if (ApproveIncomingPairingAsync != null)
                {
                    approved = await ApproveIncomingPairingAsync(new PairingApprovalRequest(
                        hs.DeviceId,
                        hs.DeviceName,
                        remoteIp,
                        pairReq.VerificationCode)).ConfigureAwait(false);
                }

                await NetworkMessage.WriteFrameAsync(ssl, NetworkMessage.Create(
                    MessageType.PairConfirm,
                    new PairDecisionPayload
                    {
                        Approved = approved,
                        VerificationCode = pairReq.VerificationCode,
                        Reason = approved ? "" : "Declined by user"
                    }), ct).ConfigureAwait(false);

                if (!approved)
                {
                    LogWarn($"Pairing declined for {hs.DeviceName}.");
                    return;
                }

                trusted = SaveTrustedPeer(hs.DeviceId, hs.DeviceName, clientThumbprint, remoteIp, _settings.ControlPort);
                PeerPaired?.Invoke(trusted);
                LogInfo($"Approved and saved trusted peer {hs.DeviceName}.");
            }
            else
            {
                await NetworkMessage.WriteFrameAsync(ssl, NetworkMessage.Create(
                    MessageType.HandshakeAck,
                    new HandshakeAckPayload
                    {
                        Accepted = true,
                        RequiresPairing = false,
                        DeviceId = _settings.LocalDeviceId,
                        DeviceName = _settings.LocalDeviceName,
                        BulkPort = _settings.BulkPort
                    }), ct).ConfigureAwait(false);

                trusted!.LastKnownAddress = remoteIp;
                trusted.DeviceName = hs.DeviceName;
            }

            var session = new DualChannelSession(
                hs.DeviceId,
                hs.DeviceName,
                remoteIp,
                hs.BulkPort,
                clientThumbprint,
                tcp,
                ssl);

            await ActivateSessionAsync(session).ConfigureAwait(false);
            transferredOwnership = true;
            LogInfo($"Accepted {ssl.SslProtocol} connection from {hs.DeviceName} ({remoteIp})");
        }
        catch (Exception ex)
        {
            LogWarn($"Incoming connection ({remoteIp}) closed: {ex.Message}");
        }
        finally
        {
            if (!transferredOwnership)
            {
                try { ssl?.Dispose(); } catch { }
                try { tcp.Dispose(); } catch { }
            }
        }
    }

    private async Task ActivateSessionAsync(DualChannelSession session)
    {
        DualChannelSession? previous;
        lock (_sessionLock)
        {
            previous = _activeSession;
            _activeSession = session;
        }

        if (previous != null)
        {
            await previous.DisposeAsync().ConfigureAwait(false);
        }

        session.Disconnected += OnSessionDisconnected;
        session.Start();
        SessionConnected?.Invoke(session);
    }

    private void OnSessionDisconnected(DualChannelSession session, string reason)
    {
        bool wasActive = false;
        lock (_sessionLock)
        {
            if (ReferenceEquals(_activeSession, session))
            {
                _activeSession = null;
                wasActive = true;
            }
        }

        if (wasActive)
        {
            DiagnosticLog?.Invoke($"Session disconnected: {reason}");
            SessionDisconnected?.Invoke(reason);
        }
    }

    public async Task DisconnectAsync()
    {
        DualChannelSession? session;
        lock (_sessionLock)
        {
            session = _activeSession;
            _activeSession = null;
        }

        if (session != null)
        {
            session.SendControl(NetworkMessage.CreateEmpty(MessageType.Disconnect));
            await Task.Delay(50).ConfigureAwait(false);
            await session.DisposeAsync().ConfigureAwait(false);
            SessionDisconnected?.Invoke("Disconnected by user");
        }
    }

    private TrustedPeer? FindTrustedPeer(Guid deviceId)
    {
        lock (_settings.TrustedPeers)
        {
            return _settings.TrustedPeers.FirstOrDefault(p => p.DeviceId == deviceId);
        }
    }

    private TrustedPeer SaveTrustedPeer(Guid deviceId, string name, string thumbprint, string address, int port)
    {
        lock (_settings.TrustedPeers)
        {
            var existing = _settings.TrustedPeers.FirstOrDefault(p => p.DeviceId == deviceId);
            if (existing != null)
            {
                existing.DeviceName = name;
                existing.CertificateThumbprint = thumbprint;
                existing.LastKnownAddress = address;
                existing.LastKnownPort = port;
                existing.PairedAtUtc = DateTimeOffset.UtcNow;
                return existing;
            }

            var peer = new TrustedPeer
            {
                DeviceId = deviceId,
                DeviceName = name,
                CertificateThumbprint = thumbprint,
                LastKnownAddress = address,
                LastKnownPort = port,
                PairedAtUtc = DateTimeOffset.UtcNow
            };
            _settings.TrustedPeers.Add(peer);
            return peer;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        try { _controlListener?.Stop(); } catch { }
        try { _bulkListener?.Stop(); } catch { }
        await DisconnectAsync().ConfigureAwait(false);
        _cts?.Dispose();
    }
}
