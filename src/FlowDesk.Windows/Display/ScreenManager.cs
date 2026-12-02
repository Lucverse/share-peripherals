using FlowDesk.Core.Models;
using FlowDesk.Windows.Native;

namespace FlowDesk.Windows.Display;

public sealed class ScreenManager
{
    public ScreenRect GetVirtualScreenBounds()
    {
        int left = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        int top = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        int width = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
        int height = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);

        if (width <= 0 || height <= 0)
        {
            return new ScreenRect(0, 0, 1920, 1080);
        }

        return new ScreenRect(left, top, width, height);
    }

    public (int X, int Y) GetCursorPosition()
    {
        return NativeMethods.GetCursorPos(out var pt) ? (pt.X, pt.Y) : (0, 0);
    }

    public void SetCursorPosition(int x, int y)
    {
        NativeMethods.SetCursorPos(x, y);
    }
}
