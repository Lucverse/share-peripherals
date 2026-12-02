using System.Runtime.InteropServices;
using System.Threading.Channels;
using FlowDesk.Core.Models;
using FlowDesk.Core.State;
using FlowDesk.Windows.Native;

namespace FlowDesk.Windows.Input;

public enum CapturedEventKind : byte
{
    Keyboard = 1,
    MouseDelta = 2,
    MouseButton = 3,
    MouseScroll = 4,
    LocalCursorProbe = 5,
    EmergencyEscape = 6,
    LocalPhysicalReclaim = 7
}

public readonly record struct CapturedInputItem(
    CapturedEventKind Kind,
    KeyboardEvent Keyboard,
    MouseDeltaEvent MouseDelta,
    MouseButtonEvent MouseButton,
    MouseScrollEvent MouseScroll,
    int CursorX,
    int CursorY,
    bool IsMouseButtonHeld);

/// <summary>
/// High-priority dedicated Win32 message-loop engine hosting WH_KEYBOARD_LL, WH_MOUSE_LL,
/// Raw Input (WM_INPUT), and CursorParkWindow.
/// Hook callbacks do zero blocking/IO/allocation and write directly to a single-writer Channel.
/// </summary>
public sealed class InputHookEngine : IDisposable
{
    private readonly OwnershipStateMachine _stateMachine;
    private readonly Channel<CapturedInputItem> _channel;

    private Thread? _hookThread;
    private uint _hookThreadId;
    private IntPtr _keyboardHook;
    private IntPtr _mouseHook;
    private IntPtr _rawInputHwnd;
    private CursorParkWindow? _parkWindow;

    // Keep delegates rooted to prevent GC collection while native hooks are active
    private NativeMethods.HookProc? _keyboardProc;
    private NativeMethods.HookProc? _mouseProc;
    private NativeMethods.WndProcDelegate? _rawWndProc;

    private long _sequence;
    private int _heldButtonMask;
    private int _lastKnownCursorX;
    private int _lastKnownCursorY;
    private volatile bool _running;
    private readonly ManualResetEventSlim _startedEvent = new(false);

    public bool IsKeyboardHookActive => _keyboardHook != IntPtr.Zero;
    public bool IsMouseHookActive => _mouseHook != IntPtr.Zero;
    public bool IsRawInputActive { get; private set; }
    public ChannelReader<CapturedInputItem> Events => _channel.Reader;

    public InputHookEngine(OwnershipStateMachine stateMachine)
    {
        _stateMachine = stateMachine;
        _channel = Channel.CreateUnbounded<CapturedInputItem>(new UnboundedChannelOptions
        {
            SingleWriter = true,
            SingleReader = true,
            AllowSynchronousContinuations = false
        });
    }

    public void Start()
    {
        if (_running) return;
        _running = true;

        _hookThread = new Thread(RunMessageLoop)
        {
            Name = "FlowDesk.Win32InputHookThread",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _hookThread.Start();
        _startedEvent.Wait(TimeSpan.FromSeconds(5));
    }

    public void ParkCursor(int x, int y) => _parkWindow?.PostParkAt(x, y);
    public void UnparkCursor() => _parkWindow?.PostHide();

    private void RunMessageLoop()
    {
        _hookThreadId = NativeMethods.GetCurrentThreadId();
        IntPtr hMod = NativeMethods.GetModuleHandle(null);

        _keyboardProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;
        _rawWndProc = RawInputWndProc;

        _parkWindow = new CursorParkWindow();
        _rawInputHwnd = CreateRawInputMessageWindow(hMod);

        if (_rawInputHwnd != IntPtr.Zero)
        {
            var rid = new[]
            {
                new NativeMethods.RAWINPUTDEVICE
                {
                    usUsagePage = 0x01, // Generic Desktop
                    usUsage = 0x02,     // Mouse
                    dwFlags = NativeMethods.RIDEV_INPUTSINK,
                    hwndTarget = _rawInputHwnd
                }
            };
            IsRawInputActive = NativeMethods.RegisterRawInputDevices(rid, 1, (uint)Marshal.SizeOf<NativeMethods.RAWINPUTDEVICE>());
        }

        _keyboardHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _keyboardProc, hMod, 0);
        _mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseProc, hMod, 0);

        if (NativeMethods.GetCursorPos(out var pt))
        {
            _lastKnownCursorX = pt.X;
            _lastKnownCursorY = pt.Y;
        }

        _startedEvent.Set();

        while (_running && NativeMethods.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            NativeMethods.TranslateMessage(ref msg);
            NativeMethods.DispatchMessage(ref msg);
        }

        CleanupHooks();
    }

    private IntPtr CreateRawInputMessageWindow(IntPtr hInstance)
    {
        string className = $"FlowDesk_RawInput_{Environment.ProcessId}_{Guid.NewGuid():N}";
        var wc = new NativeMethods.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_rawWndProc!),
            hInstance = hInstance,
            lpszClassName = className
        };
        NativeMethods.RegisterClassEx(ref wc);

        return NativeMethods.CreateWindowEx(
            0, className, string.Empty, 0,
            0, 0, 0, 0,
            NativeMethods.HWND_MESSAGE, IntPtr.Zero, hInstance, IntPtr.Zero);
    }

    private unsafe IntPtr RawInputWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == NativeMethods.WM_INPUT)
        {
            uint size = (uint)sizeof(NativeMethods.RAWINPUT_MOUSE);
            byte* stackBuf = stackalloc byte[64];
            uint copied = NativeMethods.GetRawInputData(
                lParam,
                NativeMethods.RID_INPUT,
                (IntPtr)stackBuf,
                ref size,
                (uint)sizeof(NativeMethods.RAWINPUTHEADER));

            if (copied != unchecked((uint)-1) && size >= sizeof(NativeMethods.RAWINPUT_MOUSE))
            {
                var raw = *(NativeMethods.RAWINPUT_MOUSE*)stackBuf;
                // Ignore synthetic SendInput raw events (hDevice == IntPtr.Zero) and absolute pointer devices
                if (raw.header.dwType == NativeMethods.RIM_TYPEMOUSE &&
                    raw.header.hDevice != IntPtr.Zero &&
                    (raw.mouse.usFlags & NativeMethods.MOUSE_MOVE_ABSOLUTE) == 0)
                {
                    int dx = raw.mouse.lLastX;
                    int dy = raw.mouse.lLastY;
                    if (dx != 0 || dy != 0)
                    {
                        var ownership = _stateMachine.Ownership;
                        if (ownership == InputOwnership.Remote)
                        {
                            long seq = Interlocked.Increment(ref _sequence);
                            _channel.Writer.TryWrite(new CapturedInputItem(
                                CapturedEventKind.MouseDelta,
                                default,
                                new MouseDeltaEvent(dx, dy, seq),
                                default,
                                default,
                                0, 0, false));
                        }
                        else if (ownership == InputOwnership.Local)
                        {
                            if (NativeMethods.GetCursorPos(out var pt))
                            {
                                _lastKnownCursorX = pt.X;
                                _lastKnownCursorY = pt.Y;
                            }
                            _channel.Writer.TryWrite(new CapturedInputItem(
                                CapturedEventKind.LocalCursorProbe,
                                default,
                                new MouseDeltaEvent(dx, dy, 0),
                                default,
                                default,
                                _lastKnownCursorX,
                                _lastKnownCursorY,
                                _heldButtonMask != 0));
                        }
                        else if (ownership == InputOwnership.ReceivingRemote)
                        {
                            var elapsedMs = (DateTimeOffset.UtcNow - _stateMachine.LastTransitionUtc).TotalMilliseconds;
                            if (elapsedMs > 250 && (Math.Abs(dx) + Math.Abs(dy)) >= 6)
                            {
                                _channel.Writer.TryWrite(new CapturedInputItem(
                                    CapturedEventKind.LocalPhysicalReclaim,
                                    default, default, default, default, 0, 0, false));
                            }
                        }
                    }
                }
            }
            return IntPtr.Zero;
        }

        return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var kb = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);

            // Never intercept our own SendInput events
            if (kb.dwExtraInfo == NativeMethods.InjectedInputMarker)
            {
                return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
            }

            int msg = wParam.ToInt32();
            bool isDown = msg is NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN;
            bool isUp = msg is NativeMethods.WM_KEYUP or NativeMethods.WM_SYSKEYUP;

            if (isDown || isUp)
            {
                ushort vk = (ushort)kb.vkCode;
                bool isExtended = (kb.flags & NativeMethods.LLKHF_EXTENDED) != 0;

                // Emergency local escape shortcut: Ctrl + Alt + Shift + F12 (never forwarded)
                if (isDown && vk == NativeMethods.VK_F12 && IsEmergencyComboHeld())
                {
                    _channel.Writer.TryWrite(new CapturedInputItem(
                        CapturedEventKind.EmergencyEscape,
                        default, default, default, default, 0, 0, false));
                    return (IntPtr)1;
                }

                var ownership = _stateMachine.Ownership;
                if (ownership == InputOwnership.Remote)
                {
                    long seq = Interlocked.Increment(ref _sequence);
                    _channel.Writer.TryWrite(new CapturedInputItem(
                        CapturedEventKind.Keyboard,
                        new KeyboardEvent(vk, (ushort)kb.scanCode, isDown, isExtended, seq),
                        default, default, default, 0, 0, false));
                    return (IntPtr)1; // Suppress local key
                }

                if (ownership == InputOwnership.ReceivingRemote && (kb.flags & NativeMethods.LLKHF_INJECTED) == 0)
                {
                    var elapsedMs = (DateTimeOffset.UtcNow - _stateMachine.LastTransitionUtc).TotalMilliseconds;
                    if (elapsedMs > 250)
                    {
                        _channel.Writer.TryWrite(new CapturedInputItem(
                            CapturedEventKind.LocalPhysicalReclaim,
                            default, default, default, default, 0, 0, false));
                    }
                }
            }
        }

        return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var ms = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);

            // Never intercept our own SendInput events
            if (ms.dwExtraInfo == NativeMethods.InjectedInputMarker)
            {
                return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
            }

            int msg = wParam.ToInt32();
            var ownership = _stateMachine.Ownership;

            if (msg == NativeMethods.WM_MOUSEMOVE)
            {
                if (ownership == InputOwnership.Remote)
                {
                    return (IntPtr)1; // Keep cursor parked locally; deltas come from WM_INPUT
                }

                _lastKnownCursorX = ms.pt.X;
                _lastKnownCursorY = ms.pt.Y;
                return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
            }

            if (TryMapMouseButton(msg, ms.mouseData, out var button, out bool isDown))
            {
                if (ownership == InputOwnership.Local)
                {
                    int bit = 1 << (int)button;
                    if (isDown) _heldButtonMask |= bit;
                    else _heldButtonMask &= ~bit;
                    return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
                }

                if (ownership == InputOwnership.Remote)
                {
                    long seq = Interlocked.Increment(ref _sequence);
                    _channel.Writer.TryWrite(new CapturedInputItem(
                        CapturedEventKind.MouseButton,
                        default,
                        default,
                        new MouseButtonEvent(button, isDown, seq),
                        default, 0, 0, false));
                    return (IntPtr)1;
                }

                if (ownership == InputOwnership.ReceivingRemote && (ms.flags & NativeMethods.LLMHF_INJECTED) == 0)
                {
                    var elapsedMs = (DateTimeOffset.UtcNow - _stateMachine.LastTransitionUtc).TotalMilliseconds;
                    if (elapsedMs > 250)
                    {
                        _channel.Writer.TryWrite(new CapturedInputItem(
                            CapturedEventKind.LocalPhysicalReclaim,
                            default, default, default, default, 0, 0, false));
                    }
                }
            }
            else if (msg is NativeMethods.WM_MOUSEWHEEL or NativeMethods.WM_MOUSEHWHEEL)
            {
                if (ownership == InputOwnership.Remote)
                {
                    short wheelDelta = unchecked((short)((ms.mouseData >> 16) & 0xFFFF));
                    bool isHorizontal = msg == NativeMethods.WM_MOUSEHWHEEL;
                    long seq = Interlocked.Increment(ref _sequence);
                    _channel.Writer.TryWrite(new CapturedInputItem(
                        CapturedEventKind.MouseScroll,
                        default, default, default,
                        new MouseScrollEvent(wheelDelta, isHorizontal, seq),
                        0, 0, false));
                    return (IntPtr)1;
                }
            }
        }

        return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private static bool TryMapMouseButton(int msg, uint mouseData, out MouseButton button, out bool isDown)
    {
        switch (msg)
        {
            case NativeMethods.WM_LBUTTONDOWN: button = MouseButton.Left; isDown = true; return true;
            case NativeMethods.WM_LBUTTONUP: button = MouseButton.Left; isDown = false; return true;
            case NativeMethods.WM_RBUTTONDOWN: button = MouseButton.Right; isDown = true; return true;
            case NativeMethods.WM_RBUTTONUP: button = MouseButton.Right; isDown = false; return true;
            case NativeMethods.WM_MBUTTONDOWN: button = MouseButton.Middle; isDown = true; return true;
            case NativeMethods.WM_MBUTTONUP: button = MouseButton.Middle; isDown = false; return true;
            case NativeMethods.WM_XBUTTONDOWN:
                button = ((mouseData >> 16) == NativeMethods.XBUTTON2) ? MouseButton.XButton2 : MouseButton.XButton1;
                isDown = true;
                return true;
            case NativeMethods.WM_XBUTTONUP:
                button = ((mouseData >> 16) == NativeMethods.XBUTTON2) ? MouseButton.XButton2 : MouseButton.XButton1;
                isDown = false;
                return true;
            default:
                button = default;
                isDown = false;
                return false;
        }
    }

    private static bool IsEmergencyComboHeld()
    {
        bool ctrl = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0
                    || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LCONTROL) & 0x8000) != 0
                    || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_RCONTROL) & 0x8000) != 0;
        bool alt = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0
                   || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LMENU) & 0x8000) != 0
                   || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_RMENU) & 0x8000) != 0;
        bool shift = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0
                     || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LSHIFT) & 0x8000) != 0
                     || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_RSHIFT) & 0x8000) != 0;
        return ctrl && alt && shift;
    }

    private void CleanupHooks()
    {
        if (_keyboardHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
        if (_mouseHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        if (_rawInputHwnd != IntPtr.Zero)
        {
            NativeMethods.DestroyWindow(_rawInputHwnd);
            _rawInputHwnd = IntPtr.Zero;
        }
        _parkWindow?.Dispose();
        _parkWindow = null;
    }

    public void Dispose()
    {
        if (!_running) return;
        _running = false;
        if (_hookThreadId != 0)
        {
            NativeMethods.PostThreadMessage(_hookThreadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }
        _hookThread?.Join(TimeSpan.FromSeconds(2));
        _channel.Writer.TryComplete();
        _startedEvent.Dispose();
    }
}
