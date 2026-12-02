using System.Net;
using System.Net.Sockets;
using FlowDesk.Core.Models;
using FlowDesk.Core.Protocol;
using FlowDesk.Network.Security;
using FlowDesk.Network.Transport;
using Xunit;

namespace FlowDesk.Network.Tests;

public sealed class DualChannelIntegrationTests
{
    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task TwoPeersCanPairOverTls13AndExchangeControlAndBulkMessages()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "FlowDeskNetTests_" + Guid.NewGuid().ToString("N"));
        string dirA = Path.Combine(tempRoot, "A");
        string dirB = Path.Combine(tempRoot, "B");

        try
        {
            var settingsA = new AppSettings
            {
                LocalDeviceId = Guid.NewGuid(),
                LocalDeviceName = "Laptop-A",
                ControlPort = GetFreePort(),
                BulkPort = GetFreePort(),
                DiscoveryPort = GetFreePort()
            };
            var settingsB = new AppSettings
            {
                LocalDeviceId = Guid.NewGuid(),
                LocalDeviceName = "Laptop-B",
                ControlPort = GetFreePort(),
                BulkPort = GetFreePort(),
                DiscoveryPort = GetFreePort()
            };

            var certA = DeviceCertificateManager.LoadOrCreate(settingsA.LocalDeviceId, settingsA.LocalDeviceName, dirA);
            var certB = DeviceCertificateManager.LoadOrCreate(settingsB.LocalDeviceId, settingsB.LocalDeviceName, dirB);

            await using var hostA = new FlowDeskNetworkHost(settingsA, certA, () => (1920, 1080));
            await using var hostB = new FlowDeskNetworkHost(settingsB, certB, () => (2560, 1440));

            string? generatedCode = null;
            string? receivedCode = null;

            hostA.OutgoingPairingCodeGenerated += req => generatedCode = req.VerificationCode;
            hostB.ApproveIncomingPairingAsync = req =>
            {
                receivedCode = req.VerificationCode;
                return Task.FromResult(true);
            };

            var sessionBReady = new TaskCompletionSource<DualChannelSession>();
            hostB.SessionConnected += s => sessionBReady.TrySetResult(s);

            hostA.Start();
            hostB.Start();

            bool connected = await hostA.ConnectOrPairAsync("127.0.0.1", settingsB.ControlPort);
            Assert.True(connected);
            Assert.NotNull(generatedCode);
            Assert.Equal(generatedCode, receivedCode);

            var sessionA = hostA.ActiveSession;
            var sessionB = await sessionBReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(sessionA);
            Assert.Single(settingsA.TrustedPeers);
            Assert.Single(settingsB.TrustedPeers);

            // Wait briefly for bulk channel attachment on responder
            for (int i = 0; i < 20 && !sessionB.HasBulkChannel; i++)
            {
                await Task.Delay(50);
            }
            Assert.True(sessionA.HasBulkChannel);
            Assert.True(sessionB.HasBulkChannel);

            // Verify control message delivery
            var receivedControl = new TaskCompletionSource<NetworkMessage>();
            sessionB.ControlMessageReceived += (_, msg) => receivedControl.TrySetResult(msg);

            sessionA.EnqueueMouseDelta(12, -5, sequence: 1, epoch: 1);
            sessionA.EnqueueMouseDelta(8, 10, sequence: 2, epoch: 1);
            sessionA.SendControl(NetworkMessage.Create(
                MessageType.KeyboardInput,
                new KeyboardInputPayload { VirtualKey = 0x41, ScanCode = 0x1E, IsKeyDown = true },
                sequence: 3,
                epoch: 1), flushMouseDeltaFirst: true);

            var firstMsg = await receivedControl.Task.WaitAsync(TimeSpan.FromSeconds(3));
            // flushMouseDeltaFirst guarantees the coalesced MouseDelta arrives before KeyboardInput
            Assert.Equal(MessageType.MouseDelta, firstMsg.Type);
            var delta = firstMsg.DeserializePayload<MouseDeltaPayload>();
            Assert.Equal(20, delta.DeltaX);
            Assert.Equal(5, delta.DeltaY);

            // Verify bulk message delivery
            var receivedBulk = new TaskCompletionSource<NetworkMessage>();
            sessionB.BulkMessageReceived += (_, msg) => receivedBulk.TrySetResult(msg);

            sessionA.SendBulk(NetworkMessage.Create(
                MessageType.ClipboardOffer,
                new ClipboardOfferPayload
                {
                    OfferId = Guid.NewGuid(),
                    OriginDeviceId = settingsA.LocalDeviceId,
                    DataType = ClipboardDataType.Text,
                    ContentHashSha256 = "abc123",
                    EstimatedBytes = 128
                }));

            var bulkMsg = await receivedBulk.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(MessageType.ClipboardOffer, bulkMsg.Type);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
