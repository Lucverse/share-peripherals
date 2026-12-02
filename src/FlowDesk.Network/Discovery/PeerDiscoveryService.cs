using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FlowDesk.Core.Models;

namespace FlowDesk.Network.Discovery;

/// <summary>
/// Discovers FlowDesk peers on the same Wi-Fi/LAN using UDP multicast (with broadcast fallback)
/// so devices find each other without manual IP entry, while supporting manual IP fallback when
/// AP client isolation blocks multicast.
/// </summary>
public sealed class PeerDiscoveryService : IDisposable
{
    private static readonly IPAddress MulticastGroup = IPAddress.Parse("239.255.77.88");

    private readonly Guid _localDeviceId;
    private readonly Func<string> _getDeviceName;
    private readonly int _controlPort;
    private readonly int _discoveryPort;
    private readonly string _thumbprint;
    private readonly ConcurrentDictionary<Guid, DiscoveredPeer> _peers = new();

    private UdpClient? _listener;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private Task? _announceTask;

    public event Action<IReadOnlyList<DiscoveredPeer>>? PeersChanged;

    private sealed record DiscoveryBeacon(
        Guid DeviceId,
        string DeviceName,
        int ControlPort,
        string Thumbprint);

    public PeerDiscoveryService(
        Guid localDeviceId,
        Func<string> getDeviceName,
        int controlPort,
        int discoveryPort,
        string thumbprint)
    {
        _localDeviceId = localDeviceId;
        _getDeviceName = getDeviceName;
        _controlPort = controlPort;
        _discoveryPort = discoveryPort;
        _thumbprint = thumbprint;
    }

    public IReadOnlyList<DiscoveredPeer> GetCurrentPeers()
    {
        return _peers.Values.OrderBy(p => p.DeviceName, StringComparer.OrdinalIgnoreCase).ToList();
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

        _listenTask = Task.Run(() => ListenLoopAsync(_cts.Token));
        _announceTask = Task.Run(() => AnnounceLoopAsync(_cts.Token));
    }

    private static void TryJoinMulticastGroups(UdpClient client)
    {
        try
        {
            client.JoinMulticastGroup(MulticastGroup);
        }
        catch
        {
            // Ignore if default interface fails
        }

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
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        try
                        {
                            client.JoinMulticastGroup(MulticastGroup, ua.Address);
                        }
                        catch
                        {
                            // Best effort per NIC
                        }
                    }
                }
            }
        }
        catch
        {
            // Best effort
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

                bool addedOrChanged = !_peers.TryGetValue(beacon.DeviceId, out var existing) ||
                                      existing.Address != peer.Address ||
                                      existing.DeviceName != peer.DeviceName ||
                                      existing.ControlPort != peer.ControlPort;

                _peers[beacon.DeviceId] = peer;

                if (addedOrChanged)
                {
                    PeersChanged?.Invoke(GetCurrentPeers());
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task AnnounceLoopAsync(CancellationToken ct)
    {
        using var sender = new UdpClient();
        sender.EnableBroadcast = true;
        var multicastEp = new IPEndPoint(MulticastGroup, _discoveryPort);
        var broadcastEp = new IPEndPoint(IPAddress.Broadcast, _discoveryPort);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var beacon = new DiscoveryBeacon(
                    _localDeviceId,
                    _getDeviceName(),
                    _controlPort,
                    _thumbprint);
                byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(beacon));

                await sender.SendAsync(bytes, bytes.Length, multicastEp).ConfigureAwait(false);
                await sender.SendAsync(bytes, bytes.Length, broadcastEp).ConfigureAwait(false);

                // Expire stale peers unseen for 10 seconds
                bool pruned = false;
                var cutoff = DateTimeOffset.UtcNow.AddSeconds(-10);
                foreach (var kv in _peers)
                {
                    if (kv.Value.LastSeenUtc < cutoff && _peers.TryRemove(kv.Key, out _))
                    {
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
            catch
            {
                // Best effort when Wi-Fi is switching or offline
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

    public void Dispose()
    {
        _cts?.Cancel();
        try { _listener?.Dispose(); } catch { }
        _cts?.Dispose();
        _cts = null;
    }
}
