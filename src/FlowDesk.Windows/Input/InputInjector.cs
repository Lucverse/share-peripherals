using System.Runtime.InteropServices;
using FlowDesk.Core.Models;
using FlowDesk.Core.State;
using FlowDesk.Windows.Native;

namespace FlowDesk.Windows.Input;

/// <summary>
/// Injects received keyboard and mouse events into Windows using SendInput(),
/// stamping all injected inputs with NativeMethods.InjectedInputMarker so local hooks
/// ignore them and never create feedback loops.
/// </summary>
public sealed class InputInjector
{
    private readonly KeyStateTracker _remoteInjectedTracker = new();

    public void InjectKeyboard(KeyboardEvent ev)
    {
        _remoteInjectedTracker.RecordKey(ev.VirtualKey, ev.ScanCode, ev.IsExtended, ev.IsKeyDown);

        uint flags = 0;
        if (!ev.IsKeyDown) flags |= NativeMethods.KEYEVENTF_KEYUP;
        if (ev.IsExtended) flags |= NativeMethods.KEYEVENTF_EXTENDEDKEY;

        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            U = new NativeMethods.InputUnion
            {
                ki = new NativeMethods.KEYBDINPUT
                {
                    wVk = ev.VirtualKey,
                    wScan = ev.ScanCode,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = NativeMethods.InjectedInputMarker
                }
            }
        };

        NativeMethods.SendInput(1, [input], Marshal.SizeOf<NativeMethods.INPUT>());
    }

    public void InjectMouseDelta(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;

        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            U = new NativeMethods.InputUnion
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    dx = dx,
                    dy = dy,
                    mouseData = 0,
                    dwFlags = NativeMethods.MOUSEEVENTF_MOVE,
                    time = 0,
                    dwExtraInfo = NativeMethods.InjectedInputMarker
                }
            }
        };

        NativeMethods.SendInput(1, [input], Marshal.SizeOf<NativeMethods.INPUT>());
    }

    public void InjectMouseButton(MouseButtonEvent ev)
    {
        _remoteInjectedTracker.RecordMouseButton(ev.Button, ev.IsDown);

        uint flags = 0;
        uint mouseData = 0;

        switch (ev.Button)
        {
            case MouseButton.Left:
                flags = ev.IsDown ? NativeMethods.MOUSEEVENTF_LEFTDOWN : NativeMethods.MOUSEEVENTF_LEFTUP;
                break;
            case MouseButton.Right:
                flags = ev.IsDown ? NativeMethods.MOUSEEVENTF_RIGHTDOWN : NativeMethods.MOUSEEVENTF_RIGHTUP;
                break;
            case MouseButton.Middle:
                flags = ev.IsDown ? NativeMethods.MOUSEEVENTF_MIDDLEDOWN : NativeMethods.MOUSEEVENTF_MIDDLEUP;
                break;
            case MouseButton.XButton1:
                flags = ev.IsDown ? NativeMethods.MOUSEEVENTF_XDOWN : NativeMethods.MOUSEEVENTF_XUP;
                mouseData = NativeMethods.XBUTTON1;
                break;
            case MouseButton.XButton2:
                flags = ev.IsDown ? NativeMethods.MOUSEEVENTF_XDOWN : NativeMethods.MOUSEEVENTF_XUP;
                mouseData = NativeMethods.XBUTTON2;
                break;
        }

        if (flags == 0) return;

        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            U = new NativeMethods.InputUnion
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    dx = 0,
                    dy = 0,
                    mouseData = mouseData,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = NativeMethods.InjectedInputMarker
                }
            }
        };

        NativeMethods.SendInput(1, [input], Marshal.SizeOf<NativeMethods.INPUT>());
    }

    public void InjectMouseScroll(MouseScrollEvent ev)
    {
        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            U = new NativeMethods.InputUnion
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    dx = 0,
                    dy = 0,
                    mouseData = unchecked((uint)ev.Delta),
                    dwFlags = ev.IsHorizontal ? NativeMethods.MOUSEEVENTF_HWHEEL : NativeMethods.MOUSEEVENTF_WHEEL,
                    time = 0,
                    dwExtraInfo = NativeMethods.InjectedInputMarker
                }
            }
        };

        NativeMethods.SendInput(1, [input], Marshal.SizeOf<NativeMethods.INPUT>());
    }

    /// <summary>
    /// Releases all remotely held keys and mouse buttons on disconnect or ownership loss.
    /// </summary>
    public void ReleaseAllInjected()
    {
        var (keys, buttons) = _remoteInjectedTracker.DrainAll();
        var list = new List<NativeMethods.INPUT>(keys.Length + buttons.Length);

        foreach (var btn in buttons)
        {
            uint flags = btn switch
            {
                MouseButton.Left => NativeMethods.MOUSEEVENTF_LEFTUP,
                MouseButton.Right => NativeMethods.MOUSEEVENTF_RIGHTUP,
                MouseButton.Middle => NativeMethods.MOUSEEVENTF_MIDDLEUP,
                MouseButton.XButton1 or MouseButton.XButton2 => NativeMethods.MOUSEEVENTF_XUP,
                _ => 0
            };
            uint data = btn == MouseButton.XButton1 ? (uint)NativeMethods.XBUTTON1 :
                        btn == MouseButton.XButton2 ? (uint)NativeMethods.XBUTTON2 : 0u;

            if (flags != 0)
            {
                list.Add(new NativeMethods.INPUT
                {
                    type = NativeMethods.INPUT_MOUSE,
                    U = new NativeMethods.InputUnion
                    {
                        mi = new NativeMethods.MOUSEINPUT
                        {
                            dwFlags = flags,
                            mouseData = data,
                            dwExtraInfo = NativeMethods.InjectedInputMarker
                        }
                    }
                });
            }
        }

        foreach (var k in keys)
        {
            uint flags = NativeMethods.KEYEVENTF_KEYUP | (k.IsExtended ? NativeMethods.KEYEVENTF_EXTENDEDKEY : 0u);
            list.Add(new NativeMethods.INPUT
            {
                type = NativeMethods.INPUT_KEYBOARD,
                U = new NativeMethods.InputUnion
                {
                    ki = new NativeMethods.KEYBDINPUT
                    {
                        wVk = k.VirtualKey,
                        wScan = k.ScanCode,
                        dwFlags = flags,
                        dwExtraInfo = NativeMethods.InjectedInputMarker
                    }
                }
            });
        }

        if (list.Count > 0)
        {
            NativeMethods.SendInput((uint)list.Count, list.ToArray(), Marshal.SizeOf<NativeMethods.INPUT>());
        }
    }
}
