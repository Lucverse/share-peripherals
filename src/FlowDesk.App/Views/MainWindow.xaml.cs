using System.Collections.Specialized;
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

        ((INotifyCollectionChanged)_viewModel.Logs).CollectionChanged += (_, _) =>
        {
            if (_viewModel.IsConsoleVisible && ConsoleListBox.Items.Count > 0)
            {
                ConsoleListBox.ScrollIntoView(ConsoleListBox.Items[^1]);
            }
        };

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
                Dispatcher.BeginInvoke(() =>
                {
                    _viewModel.IsConnecting = false;
                    _viewModel.PairingBannerText = "";
                });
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

    private void OnToggleConsoleClick(object sender, RoutedEventArgs e)
    {
        _viewModel.IsConsoleVisible = !_viewModel.IsConsoleVisible;
        if (_viewModel.IsConsoleVisible && ConsoleListBox.Items.Count > 0)
        {
            ConsoleListBox.ScrollIntoView(ConsoleListBox.Items[^1]);
        }
    }

    private void OnClearConsoleClick(object sender, RoutedEventArgs e)
        => _viewModel.Logs.Clear();

    private void OnCopyConsoleClick(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(string.Join(Environment.NewLine, _viewModel.Logs));
        }
        catch { }
    }

    private void OnDismissBannerClick(object sender, RoutedEventArgs e)
        => _viewModel.PairingBannerText = "";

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
            _ = ConnectAsync(peer.DeviceName, peer.Address, peer.ControlPort);
        }
    }

    private void OnManualConnectClick(object sender, RoutedEventArgs e)
    {
        string host = _viewModel.ManualHost.Trim();
        if (string.IsNullOrEmpty(host))
        {
            _viewModel.PairingBannerText = "Enter the other laptop's IP address before clicking Connect.";
            return;
        }
        if (!int.TryParse(_viewModel.ManualPort, out int port)) port = 48750;
        _ = ConnectAsync(host, host, port);
    }

    private async Task ConnectAsync(string displayName, string host, int port)
    {
        if (_viewModel.IsConnecting)
        {
            _coordinator.Logger.Warn("UI", "Connection attempt already in progress.");
            return;
        }

        _viewModel.IsConnecting = true;
        _viewModel.PairingBannerText = $"Connecting to {displayName} ({host}:{port})...";
        _coordinator.Logger.Info("UI", $"Connect requested -> {displayName} ({host}:{port})");

        try
        {
            await _coordinator.NetworkHost.ConnectOrPairAsync(host, port);
        }
        finally
        {
            await Dispatcher.InvokeAsync(() => _viewModel.IsConnecting = false);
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
            _coordinator.Logger.Info("UI", $"Removed trusted peer '{peer.DeviceName}'");
        }
    }

    private void OnOpenReceivedFolderClick(object sender, RoutedEventArgs e)
        => OpenFolder(_coordinator.Settings.ReceivedFilesFolder);

    private void OnOpenLogsFolderClick(object sender, RoutedEventArgs e)
        => OpenFolder(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FlowDesk",
            "logs"));

    private void OnRefreshNetworkClick(object sender, RoutedEventArgs e)
    {
        _viewModel.RefreshLocalIps();
        _coordinator.Logger.Info("UI", $"Active IPv4 interfaces: {_viewModel.LocalIpSummary}");
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch { }
    }
}
