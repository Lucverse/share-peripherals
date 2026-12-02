using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using FlowDesk.Core.Models;
using FlowDesk.Windows.Native;

namespace FlowDesk.Windows.Clipboard;

public sealed record CapturedClipboardSnapshot(
    ClipboardOffer Offer,
    string? TextContent,
    byte[]? ImagePngBytes,
    string[] FilePaths);

/// <summary>
/// Thread-safe clipboard monitor & writer using a hidden STA message window + AddClipboardFormatListener,
/// retry logic for Windows clipboard lock contention, and SHA-256 origin loop suppression.
/// </summary>
public sealed class ClipboardBridge : IDisposable
{
    private const uint WM_APP_APPLY_CLIPBOARD = 0x8010;

    private readonly Guid _localDeviceId;
    private readonly Lock _gate = new();
    private readonly ConcurrentQueue<Action> _applyQueue = new();
    private readonly ManualResetEventSlim _ready = new(false);

    private Thread? _staThread;
    private uint _staThreadId;
    private IntPtr _hwnd;
    private NativeMethods.WndProcDelegate? _wndProc;
    private volatile bool _running;

    private string? _lastSuppressedHash;
    private DateTimeOffset _suppressUntilUtc = DateTimeOffset.MinValue;

    public event Action<CapturedClipboardSnapshot>? ClipboardCaptured;

    public ClipboardBridge(Guid localDeviceId)
    {
        _localDeviceId = localDeviceId;
    }

    public void Start()
    {
        if (_running) return;
        _running = true;

        _staThread = new Thread(RunStaLoop)
        {
            Name = "FlowDesk.ClipboardStaThread",
            IsBackground = true
        };
        _staThread.SetApartmentState(ApartmentState.STA);
        _staThread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    public void SuppressHashTemporarily(string sha256)
    {
        lock (_gate)
        {
            _lastSuppressedHash = sha256;
            _suppressUntilUtc = DateTimeOffset.UtcNow.AddSeconds(3);
        }
    }

    public Task ApplyTextAsync(string text, string sha256)
    {
        return RunOnClipboardStaAsync(() =>
        {
            SuppressHashTemporarily(sha256);
            RetryClipboardAction(() => System.Windows.Clipboard.SetText(text));
        });
    }

    public Task ApplyImagePngAsync(byte[] pngBytes, string sha256)
    {
        return RunOnClipboardStaAsync(() =>
        {
            SuppressHashTemporarily(sha256);
            using var ms = new MemoryStream(pngBytes);
            var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            frame.Freeze();
            RetryClipboardAction(() => System.Windows.Clipboard.SetImage(frame));
        });
    }

    public Task ApplyFileDropListAsync(IReadOnlyList<string> filePaths, string sha256)
    {
        return RunOnClipboardStaAsync(() =>
        {
            var list = new StringCollection();
            foreach (var p in filePaths)
            {
                if (File.Exists(p))
                {
                    list.Add(p);
                }
            }

            if (list.Count == 0) return;

            SuppressHashTemporarily(sha256);
            RetryClipboardAction(() => System.Windows.Clipboard.SetFileDropList(list));
        });
    }

    private Task RunOnClipboardStaAsync(Action work)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_running || _hwnd == IntPtr.Zero)
        {
            tcs.TrySetResult();
            return tcs.Task;
        }

        _applyQueue.Enqueue(() =>
        {
            try
            {
                work();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        PostMessage(_hwnd, WM_APP_APPLY_CLIPBOARD, IntPtr.Zero, IntPtr.Zero);
        return tcs.Task;
    }

    private void RunStaLoop()
    {
        _staThreadId = NativeMethods.GetCurrentThreadId();
        _wndProc = WndProc;

        IntPtr hInstance = NativeMethods.GetModuleHandle(null);
        string className = $"FlowDesk_Clipboard_{Environment.ProcessId}_{Guid.NewGuid():N}";
        var wc = new NativeMethods.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            lpszClassName = className
        };
        NativeMethods.RegisterClassEx(ref wc);

        _hwnd = NativeMethods.CreateWindowEx(
            0, className, string.Empty, 0,
            0, 0, 0, 0,
            NativeMethods.HWND_MESSAGE, IntPtr.Zero, hInstance, IntPtr.Zero);

        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.AddClipboardFormatListener(_hwnd);
        }

        _ready.Set();

        while (_running && NativeMethods.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            NativeMethods.TranslateMessage(ref msg);
            NativeMethods.DispatchMessage(ref msg);
        }

        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.RemoveClipboardFormatListener(_hwnd);
            NativeMethods.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == NativeMethods.WM_CLIPBOARDUPDATE)
        {
            HandleClipboardChanged();
            return IntPtr.Zero;
        }

        if (msg == WM_APP_APPLY_CLIPBOARD)
        {
            while (_applyQueue.TryDequeue(out var action))
            {
                action();
            }
            return IntPtr.Zero;
        }

        return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void HandleClipboardChanged()
    {
        CapturedClipboardSnapshot? snapshot = null;

        RetryClipboardAction(() =>
        {
            if (System.Windows.Clipboard.ContainsFileDropList())
            {
                var files = System.Windows.Clipboard.GetFileDropList();
                var paths = new List<string>(files.Count);
                var names = new List<string>(files.Count);
                var sizes = new List<long>(files.Count);
                long totalBytes = 0;

                foreach (string? path in files)
                {
                    if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
                    var info = new FileInfo(path);
                    paths.Add(path);
                    names.Add(info.Name);
                    sizes.Add(info.Length);
                    totalBytes += info.Length;
                }

                if (paths.Count == 0) return;

                string hash = ComputeSha256(string.Join('|', names) + "|" + string.Join('|', sizes));
                if (IsSuppressed(hash)) return;

                snapshot = new CapturedClipboardSnapshot(
                    new ClipboardOffer(
                        Guid.NewGuid(),
                        _localDeviceId,
                        ClipboardDataType.FileList,
                        hash,
                        totalBytes,
                        names.ToArray(),
                        sizes.ToArray()),
                    null,
                    null,
                    paths.ToArray());
            }
            else if (System.Windows.Clipboard.ContainsImage())
            {
                var bmp = System.Windows.Clipboard.GetImage();
                if (bmp == null) return;

                using var ms = new MemoryStream();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bmp));
                encoder.Save(ms);
                byte[] png = ms.ToArray();
                string hash = ComputeSha256(png);
                if (IsSuppressed(hash)) return;

                snapshot = new CapturedClipboardSnapshot(
                    new ClipboardOffer(
                        Guid.NewGuid(),
                        _localDeviceId,
                        ClipboardDataType.ImagePng,
                        hash,
                        png.Length,
                        [],
                        []),
                    null,
                    png,
                    []);
            }
            else if (System.Windows.Clipboard.ContainsText())
            {
                string text = System.Windows.Clipboard.GetText();
                if (string.IsNullOrEmpty(text)) return;

                byte[] utf8 = Encoding.UTF8.GetBytes(text);
                string hash = ComputeSha256(utf8);
                if (IsSuppressed(hash)) return;

                snapshot = new CapturedClipboardSnapshot(
                    new ClipboardOffer(
                        Guid.NewGuid(),
                        _localDeviceId,
                        ClipboardDataType.Text,
                        hash,
                        utf8.Length,
                        [],
                        []),
                    text,
                    null,
                    []);
            }
        });

        if (snapshot != null)
        {
            ClipboardCaptured?.Invoke(snapshot);
        }
    }

    private bool IsSuppressed(string hash)
    {
        lock (_gate)
        {
            if (_lastSuppressedHash == hash && DateTimeOffset.UtcNow <= _suppressUntilUtc)
            {
                return true;
            }
            return false;
        }
    }

    private static void RetryClipboardAction(Action action)
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (COMException)
            {
                Thread.Sleep(15);
            }
            catch (ExternalException)
            {
                Thread.Sleep(15);
            }
        }
    }

    public static string ComputeSha256(string value) => ComputeSha256(Encoding.UTF8.GetBytes(value));

    public static string ComputeSha256(byte[] bytes)
    {
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(hash);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    public void Dispose()
    {
        if (!_running) return;
        _running = false;
        if (_staThreadId != 0)
        {
            NativeMethods.PostThreadMessage(_staThreadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }
        _staThread?.Join(TimeSpan.FromSeconds(2));
        _ready.Dispose();
    }
}
