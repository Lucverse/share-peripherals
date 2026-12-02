using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FlowDesk.Core.Logging;
using FlowDesk.Core.Models;

namespace FlowDesk.Network.Discovery;

/// <summary>
/// Discovers FlowDesk peers on the same Wi-Fi/LAN by broadcasting & multicasting across
/// every active IPv4 network interface (including directed subnet broadcast so multi-NIC
/// laptops with Hyper-V/WSL/VPN adapters always advertise on Wi-Fi/LAN).
/// </summary>
public sealed class PeerDiscoveryService : IDisposable
{
    private static readonly IPAddress MulticastGroup = IPAddress.Parse("239.255.77.88");

    private readonly Guid _localDeviceId;
    private readonly Func<string> _getDeviceName;
    private readonly int _controlPort;
    private readonly int _discoveryPort;
    private readonly string _thumbprint;
    private readonly FlowDeskLogger? _logger;
    private readonly ConcurrentDictionary<Guid, DiscoveredPeer> _peers = new();

    private UdpClient? _listener;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private Task? _announceTask;
    private bool _loggedFirstBeacon;

    public event Action<IReadOnlyList<DiscoveredPeer>>? PeersChanged;

    private sealed record DiscoveryBeacon(
        Guid DeviceId,
        string DeviceName,
        int ControlPort,
        string Thumbprint,
        string[]? CandidateIps = null);

    public PeerDiscoveryService(
        Guid localDeviceId,
        Func<string> getDeviceName,
        int controlPort,
        int discoveryPort,
        string thumbprint,
        FlowDeskLogger? logger = null)
    {
        _localDeviceId = localDeviceId;
        _getDeviceName = getDeviceName;
        _controlPort = controlPort;
        _discoveryPort = discoveryPort;
        _thumbprint = thumbprint;
        _logger = logger;
    }

    public IReadOnlyList<DiscoveredPeer> GetCurrentPeers()
    {
        return _peers.Values.OrderBy(p => p.DeviceName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static IReadOnlyList<(string InterfaceName, IPAddress Address, IPAddress Mask)> GetActiveIPv4Interfaces()
    {
        var results = new List<(string, IPAddress, IPAddress)>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(ua.Address)) continue;

                    // Skip APIPA 169.254.x.x link-local unless nothing else exists
                    byte[] b = ua.Address.GetAddressBytes();
                    if (b[0] == 169 && b[1] == 254) continue;

                    var mask = ua.IPv4Mask ?? IPAddress.Parse("255.255.255.0");
                    results.Add((ni.Name, ua.Address, mask));
                }
            }
        }
        catch
        {
            // Best effort
        }
        return results;
    }

    public void Start()
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();

        _listener = new UdpClient();
        _listener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Client.Bind(new IPEndPoint(IPAddress.Any, _discoveryPort));
        _listener.EnableBroadcast = true;

        TryJoinMulticastGroups(_listener);

        var nics = GetActiveIPv4Interfaces();
        string nicSummary = nics.Count == 0
            ? "none"
            : string.Join(", ", nics.Select(n => $"{n.InterfaceName}={n.Address}"));
        _logger?.Info("DISC", $"Listening on UDP {_discoveryPort} (active IPv4 interfaces: {nicSummary})");

        _listenTask = Task.Run(() => ListenLoopAsync(_cts.Token));
        _announceTask = Task.Run(() => AnnounceLoopAsync(_cts.Token));
    }

    private void TryJoinMulticastGroups(UdpClient client)
    {
        try
        {
            client.JoinMulticastGroup(MulticastGroup);
        }
        catch (Exception ex)
        {
            _logger?.Debug("DISC", $"Default JoinMulticastGroup skipped: {ex.Message}");
        }

        foreach (var (name, ip, _) in GetActiveIPv4Interfaces())
        {
            try
            {
                client.JoinMulticastGroup(MulticastGroup, ip);
            }
            catch (Exception ex)
            {
                _logger?.Debug("DISC", $"JoinMulticastGroup failed on {name} ({ip}): {ex.Message}");
            }
        }
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                var result = await _listener.ReceiveAsync(ct).ConfigureAwait(false);
                var beacon = JsonSerializer.Deserialize<DiscoveryBeacon>(result.Buffer);
                if (beacon == null || beacon.DeviceId == Guid.Empty || beacon.DeviceId == _localDeviceId)
                {
                    continue;
                }

                string ip = result.RemoteEndPoint.Address.MapToIPv4().ToString();
                var peer = new DiscoveredPeer
                {
                    DeviceId = beacon.DeviceId,
                    DeviceName = beacon.DeviceName,
                    Address = ip,
                    ControlPort = beacon.ControlPort,
                    CertificateThumbprint = beacon.Thumbprint,
                    LastSeenUtc = DateTimeOffset.UtcNow
                };

                bool isNew = !_peers.TryGetValue(beacon.DeviceId, out var existing);
                bool changed = isNew ||
                               existing!.Address != peer.Address ||
                               existing.DeviceName != peer.DeviceName ||
                               existing.ControlPort != peer.ControlPort;

                _peers[beacon.DeviceId] = peer;

                if (changed)
                {
                    _logger?.Info("DISC", $"Discovered peer '{peer.DeviceName}' at {peer.Address}:{peer.ControlPort} (ID {peer.DeviceId.ToString()[..8]})");
                    PeersChanged?.Invoke(GetCurrentPeers());
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger?.Warn("DISC", $"Discovery receive error: {ex.Message}");
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task AnnounceLoopAsync(CancellationToken ct)
    {
        var multicastEp = new IPEndPoint(MulticastGroup, _discoveryPort);
        var broadcastEp = new IPEndPoint(IPAddress.Broadcast, _discoveryPort);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var nics = GetActiveIPv4Interfaces();
                var beacon = new DiscoveryBeacon(
                    _localDeviceId,
                    _getDeviceName(),
                    _controlPort,
                    _thumbprint,
                    nics.Select(n => n.Address.ToString()).ToArray());
                byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(beacon));

                int sentCount = 0;
                foreach (var (name, ip, mask) in nics)
                {
                    try
                    {
                        using var nicSender = new UdpClient(new IPEndPoint(ip, 0));
                        nicSender.EnableBroadcast = true;
                        nicSender.MulticastLoopback = false;

                        try
                        {
                            nicSender.Client.SetSocketOption(
                                SocketOptionLevel.IP,
                                SocketOptionName.MulticastInterface,
                                ip.GetAddressBytes());
                        }
                        catch { }

                        // 1. Multicast on this specific NIC
                        await nicSender.SendAsync(bytes, bytes.Length, multicastEp).ConfigureAwait(false);

                        // 2. Directed subnet broadcast (e.g. 10.222.209.255)
                        var directedBroadcast = ComputeDirectedBroadcast(ip, mask);
                        if (!directedBroadcast.Equals(IPAddress.Broadcast))
                        {
                            await nicSender.SendAsync(bytes, bytes.Length, new IPEndPoint(directedBroadcast, _discoveryPort)).ConfigureAwait(false);
                        }

                        // 3. Limited broadcast on this NIC
                        await nicSender.SendAsync(bytes, bytes.Length, broadcastEp).ConfigureAwait(false);
                        sentCount++;
                    }
                    catch (Exception ex)
                    {
                        _logger?.Debug("DISC", $"Beacon send failed on {name} ({ip}): {ex.Message}");
                    }
                }

                if (!_loggedFirstBeacon)
                {
                    _loggedFirstBeacon = true;
                    _logger?.Info("DISC", $"Discovery beacon active across {sentCount} IPv4 interface(s)");
                }

                // Expire stale peers unseen for 12 seconds
                bool pruned = false;
                var cutoff = DateTimeOffset.UtcNow.AddSeconds(-12);
                foreach (var kv in _peers)
                {
                    if (kv.Value.LastSeenUtc < cutoff && _peers.TryRemove(kv.Key, out var removed))
                    {
                        _logger?.Info("DISC", $"Peer '{removed.DeviceName}' ({removed.Address}) timed out from discovery");
                        pruned = true;
                    }
                }
                if (pruned)
                {
                    PeersChanged?.Invoke(GetCurrentPeers());
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger?.Warn("DISC", $"Announce loop error: {ex.Message}");
            }

            try
            {
                await Task.Delay(2000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static IPAddress ComputeDirectedBroadcast(IPAddress ip, IPAddress mask)
    {
        byte[] ipBytes = ip.GetAddressBytes();
        byte[] maskBytes = mask.GetAddressBytes();
        byte[] broadcast = new byte[4];
        for (int i = 0; i < 4; i++)
        {
            broadcast[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
        }
        return new IPAddress(broadcast);
    }

    public void Dispose()
    {
        _cts?.Cancel();
        try { _listener?.Dispose(); } catch { }
        _cts?.Dispose();
        _cts = null;
    }
}
