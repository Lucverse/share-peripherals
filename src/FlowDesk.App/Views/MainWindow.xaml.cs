using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using FlowDesk.App.Services;
using FlowDesk.App.ViewModels;
using FlowDesk.Core.Models;

namespace FlowDesk.App.Views;

public partial class MainWindow : Window
{
    private readonly FlowDeskCoordinator _coordinator;
    private readonly MainViewModel _viewModel;
    private bool _allowClose;

    public MainWindow(FlowDeskCoordinator coordinator)
    {
        InitializeComponent();
        _coordinator = coordinator;
        _viewModel = new MainViewModel(coordinator, Dispatcher);
        DataContext = _viewModel;

        _coordinator.NetworkHost.OutgoingPairingCodeGenerated += req =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _viewModel.PairingBannerText =
                    $"Pairing with {req.PeerDeviceName} — verify code {req.VerificationCode[..3]} {req.VerificationCode[3..]} on the other laptop...";
            });
        };

        _coordinator.StateChanged += () =>
        {
            if (_coordinator.StateMachine.Connection == ConnectionState.Connected)
            {
                Dispatcher.BeginInvoke(() => _viewModel.PairingBannerText = "");
            }
        };
    }

    public void AllowRealClose() => _allowClose = true;

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void OnSwitchControlClick(object sender, RoutedEventArgs e)
        => _coordinator.SwitchControlToRemoteManual();

    private void OnReturnLocalClick(object sender, RoutedEventArgs e)
        => _coordinator.ForceReturnToLocal("UI button");

    private void OnDisconnectClick(object sender, RoutedEventArgs e)
        => _ = _coordinator.NetworkHost.DisconnectAsync();

    private void OnConnectDiscoveredClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: DiscoveredPeer peer })
        {
            _ = ConnectAsync(peer.Address, peer.ControlPort);
        }
    }

    private void OnManualConnectClick(object sender, RoutedEventArgs e)
    {
        string host = _viewModel.ManualHost.Trim();
        if (string.IsNullOrEmpty(host)) return;
        if (!int.TryParse(_viewModel.ManualPort, out int port)) port = 48750;
        _ = ConnectAsync(host, port);
    }

    private async Task ConnectAsync(string host, int port)
    {
        bool ok = await _coordinator.NetworkHost.ConnectOrPairAsync(host, port);
        if (!ok)
        {
            await Dispatcher.InvokeAsync(() => _viewModel.PairingBannerText = "");
        }
    }

    private void OnForgetTrustedClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: TrustedPeer peer })
        {
            lock (_coordinator.Settings.TrustedPeers)
            {
                _coordinator.Settings.TrustedPeers.RemoveAll(p => p.DeviceId == peer.DeviceId);
            }
            _coordinator.SaveSettings();
            _viewModel.RefreshTrustedPeers();
        }
    }

    private void OnOpenReceivedFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_coordinator.Settings.ReceivedFilesFolder);
            Process.Start(new ProcessStartInfo
            {
                FileName = _coordinator.Settings.ReceivedFilesFolder,
                UseShellExecute = true
            });
        }
        catch { }
    }
}
