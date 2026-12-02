using System.Runtime.InteropServices;
using FlowDesk.Windows.Native;

namespace FlowDesk.Windows.Input;

/// <summary>
/// Manages a 1x1 topmost, non-activating, nearly-invisible layered window with a blank cursor.
/// When Laptop A enters Remote mode, we park the physical cursor under this 1x1 window so the
/// local cursor vanishes cleanly without touching SetSystemCursor (if the app crashes, Windows
/// destroys this window automatically and the cursor immediately returns).
/// </summary>
internal sealed class CursorParkWindow : IDisposable
{
    private const uint WM_APP_SHOW_PARK = 0x8001;
    private const uint WM_APP_HIDE_PARK = 0x8002;

    private readonly NativeMethods.WndProcDelegate _wndProc;
    private readonly IntPtr _blankCursor;
    private IntPtr _hwnd;
    private bool _disposed;

    public CursorParkWindow()
    {
        _wndProc = WndProc;
        _blankCursor = CreateBlankCursor();

        IntPtr hInstance = NativeMethods.GetModuleHandle(null);
        string className = $"FlowDesk_CursorPark_{Environment.ProcessId}_{Guid.NewGuid():N}";

        var wc = new NativeMethods.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            hCursor = _blankCursor,
            lpszClassName = className
        };

        NativeMethods.RegisterClassEx(ref wc);

        _hwnd = NativeMethods.CreateWindowEx(
            NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_NOACTIVATE,
            className,
            string.Empty,
            NativeMethods.WS_POPUP,
            0, 0, 1, 1,
            IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);

        if (_hwnd != IntPtr.Zero)
        {
            // Alpha = 1 makes it visually invisible while still participating in cursor hit-testing
            NativeMethods.SetLayeredWindowAttributes(_hwnd, 0, 1, NativeMethods.LWA_ALPHA);
        }
    }

    public void ParkAt(int x, int y)
    {
        if (_hwnd == IntPtr.Zero) return;
        NativeMethods.SetCursorPos(x, y);
        NativeMethods.SetWindowPos(
            _hwnd,
            NativeMethods.HWND_TOPMOST,
            x - 1, y - 1, 3, 3,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    public void Hide()
    {
        if (_hwnd == IntPtr.Zero) return;
        NativeMethods.SetWindowPos(
            _hwnd,
            IntPtr.Zero,
            0, 0, 0, 0,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_HIDEWINDOW);
    }

    public void PostParkAt(int x, int y)
    {
        if (_hwnd == IntPtr.Zero) return;
        PostMessage(_hwnd, WM_APP_SHOW_PARK, x, y);
    }

    public void PostHide()
    {
        if (_hwnd == IntPtr.Zero) return;
        PostMessage(_hwnd, WM_APP_HIDE_PARK, 0, 0);
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_APP_SHOW_PARK)
        {
            ParkAt(wParam.ToInt32(), lParam.ToInt32());
            return IntPtr.Zero;
        }
        if (msg == WM_APP_HIDE_PARK)
        {
            Hide();
            return IntPtr.Zero;
        }
        return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private static IntPtr CreateBlankCursor()
    {
        int w = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXCURSOR));
        int h = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CYCURSOR));
        int byteCount = (w * h + 7) / 8;
        byte[] andMask = new byte[byteCount];
        byte[] xorMask = new byte[byteCount];
        Array.Fill(andMask, (byte)0xFF);
        return NativeMethods.CreateCursor(NativeMethods.GetModuleHandle(null), 0, 0, w, h, andMask, xorMask);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        if (_blankCursor != IntPtr.Zero)
        {
            NativeMethods.DestroyCursor(_blankCursor);
        }
    }
}
