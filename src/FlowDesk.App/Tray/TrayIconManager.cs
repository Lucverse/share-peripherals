using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using FlowDesk.App.Services;
using FlowDesk.Core.Models;

namespace FlowDesk.App.Tray;

public sealed class TrayIconManager : IDisposable
{
    private readonly FlowDeskCoordinator _coordinator;
    private readonly Action _showSettingsWindow;
    private readonly Action _exitApplication;

    private readonly System.Windows.Forms.NotifyIcon _notifyIcon;
    private readonly System.Windows.Forms.ToolStripMenuItem _statusItem;
    private readonly System.Windows.Forms.ToolStripMenuItem _clipboardToggleItem;
    private readonly System.Windows.Forms.ToolStripMenuItem _switchControlItem;
    private readonly System.Windows.Forms.ToolStripMenuItem _disconnectItem;
    private readonly Icon _trayIcon;

    public TrayIconManager(
        FlowDeskCoordinator coordinator,
        Action showSettingsWindow,
        Action exitApplication)
    {
        _coordinator = coordinator;
        _showSettingsWindow = showSettingsWindow;
        _exitApplication = exitApplication;

        _trayIcon = CreateFlowDeskIcon();
        _statusItem = new System.Windows.Forms.ToolStripMenuItem("Status: Disconnected") { Enabled = false };
        _switchControlItem = new System.Windows.Forms.ToolStripMenuItem("Switch Control", null, (_, _) => _coordinator.SwitchControlToRemoteManual());
        _clipboardToggleItem = new System.Windows.Forms.ToolStripMenuItem("Clipboard Sync", null, (_, _) => ToggleClipboardSync())
        {
            Checked = _coordinator.Settings.ClipboardSyncEnabled
        };
        _disconnectItem = new System.Windows.Forms.ToolStripMenuItem("Disconnect", null, (_, _) => _ = _coordinator.NetworkHost.DisconnectAsync());

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add(_switchControlItem);
        menu.Items.Add("Return Control Local (Ctrl+Alt+Shift+F12)", null, (_, _) => _coordinator.ForceReturnToLocal("Tray menu"));
        menu.Items.Add(_clipboardToggleItem);
        menu.Items.Add("Open Received Files Folder", null, (_, _) => OpenReceivedFolder());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Settings...", null, (_, _) => _showSettingsWindow());
        menu.Items.Add(_disconnectItem);
        menu.Items.Add("Exit FlowDesk", null, (_, _) => _exitApplication());

        _notifyIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = _trayIcon,
            Text = "FlowDesk — Disconnected",
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => _showSettingsWindow();

        _coordinator.StateChanged += RefreshStatus;
        RefreshStatus();
    }

    public void RefreshStatus()
    {
        var conn = _coordinator.StateMachine.Connection;
        var own = _coordinator.StateMachine.Ownership;
        var peerName = _coordinator.NetworkHost.ActiveSession?.PeerDeviceName;

        string statusText = conn == ConnectionState.Connected
            ? $"Connected to {peerName} ({own})"
            : $"Status: {conn}";

        _statusItem.Text = statusText;
        _switchControlItem.Enabled = conn == ConnectionState.Connected;
        _disconnectItem.Enabled = conn == ConnectionState.Connected;
        _clipboardToggleItem.Checked = _coordinator.Settings.ClipboardSyncEnabled;

        string tooltip = conn == ConnectionState.Connected
            ? $"FlowDesk — {peerName} [{own}]"
            : $"FlowDesk — {conn}";
        _notifyIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;
    }

    private void ToggleClipboardSync()
    {
        _coordinator.Settings.ClipboardSyncEnabled = !_coordinator.Settings.ClipboardSyncEnabled;
        _coordinator.SaveSettings();
        RefreshStatus();
    }

    private void OpenReceivedFolder()
    {
        try
        {
            System.IO.Directory.CreateDirectory(_coordinator.Settings.ReceivedFilesFolder);
            Process.Start(new ProcessStartInfo
            {
                FileName = _coordinator.Settings.ReceivedFilesFolder,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private static Icon CreateFlowDeskIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgBrush = new SolidBrush(Color.FromArgb(30, 64, 175));
        g.FillEllipse(bgBrush, 2, 2, 28, 28);

        using var pen = new Pen(Color.White, 2.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(pen, 8, 16, 24, 16);
        g.DrawLine(pen, 18, 10, 24, 16);
        g.DrawLine(pen, 18, 22, 24, 16);

        return Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose()
    {
        _coordinator.StateChanged -= RefreshStatus;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _trayIcon.Dispose();
    }
}
