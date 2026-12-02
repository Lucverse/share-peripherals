using System.Windows;
using FlowDesk.App.Services;
using FlowDesk.App.Tray;
using FlowDesk.App.Views;

namespace FlowDesk.App;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private FlowDeskCoordinator? _coordinator;
    private TrayIconManager? _tray;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(initiallyOwned: true, @"Local\FlowDeskSingleInstanceMutex", out bool isNew);
        if (!isNew)
        {
            System.Windows.MessageBox.Show(
                "FlowDesk is already running in the system tray.",
                "FlowDesk",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        var settingsStore = new SettingsStore();
        _coordinator = new FlowDeskCoordinator(settingsStore);
        _mainWindow = new MainWindow(_coordinator);

        _coordinator.NetworkHost.ApproveIncomingPairingAsync = req =>
            Dispatcher.InvokeAsync(() =>
            {
                var dlg = new PairingDialog(req);
                return dlg.ShowDialog() == true;
            }).Task;

        _tray = new TrayIconManager(_coordinator, ShowSettingsWindow, ExitApplication);
        _coordinator.Start();

        bool startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
        {
            ShowSettingsWindow();
        }
    }

    private void ShowSettingsWindow()
    {
        if (_mainWindow == null) return;
        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }
        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }
        _mainWindow.Activate();
    }

    private async void ExitApplication()
    {
        _tray?.Dispose();
        _tray = null;

        if (_mainWindow != null)
        {
            _mainWindow.AllowRealClose();
            _mainWindow.Close();
        }

        if (_coordinator != null)
        {
            await _coordinator.DisposeAsync();
            _coordinator = null;
        }

        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        Shutdown();
    }
}
