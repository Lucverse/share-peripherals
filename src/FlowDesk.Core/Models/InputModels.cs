namespace FlowDesk.Core.Models;

public enum ScreenEdge
{
    None = 0,
    Left = 1,
    Right = 2,
    Top = 3,
    Bottom = 4
}

public static class ScreenEdgeExtensions
{
    public static ScreenEdge Opposite(this ScreenEdge edge) => edge switch
    {
        ScreenEdge.Left => ScreenEdge.Right,
        ScreenEdge.Right => ScreenEdge.Left,
        ScreenEdge.Top => ScreenEdge.Bottom,
        ScreenEdge.Bottom => ScreenEdge.Top,
        _ => ScreenEdge.None
    };
}

public readonly record struct ScreenRect(int Left, int Top, int Width, int Height)
{
    public int Right => Left + Width;
    public int Bottom => Top + Height;
    public int CenterX => Left + Width / 2;
    public int CenterY => Top + Height / 2;
}

public readonly record struct KeyboardEvent(
    ushort VirtualKey,
    ushort ScanCode,
    bool IsKeyDown,
    bool IsExtended,
    long Sequence);

public readonly record struct MouseDeltaEvent(
    int DeltaX,
    int DeltaY,
    long Sequence);

public enum MouseButton
{
    Left = 1,
    Right = 2,
    Middle = 3,
    XButton1 = 4,
    XButton2 = 5
}

public readonly record struct MouseButtonEvent(
    MouseButton Button,
    bool IsDown,
    long Sequence);

public readonly record struct MouseScrollEvent(
    int Delta,
    bool IsHorizontal,
    long Sequence);

public sealed class ScreenLayoutConfig
{
    /// <summary>
    /// Which edge of the local screen transitions to the paired peer.
    /// </summary>
    public ScreenEdge PeerEdge { get; set; } = ScreenEdge.Right;

    /// <summary>
    /// Vertical offset normalized to local screen height (-0.5 to +0.5) to align physical screens.
    /// </summary>
    public double VerticalOffsetNormalized { get; set; } = 0.0;

    /// <summary>
    /// Horizontal offset normalized to local screen width (-0.5 to +0.5) for Top/Bottom layouts.
    /// </summary>
    public double HorizontalOffsetNormalized { get; set; } = 0.0;

    /// <summary>
    /// Outward pixels of mouse delta required past the edge to trigger switching (prevents accidental grazing).
    /// </summary>
    public int EdgePushThresholdPx { get; set; } = 16;

    /// <summary>
    /// Dead-zone at the corners of the screen edge (pixels) so closing maximized windows doesn't switch screens.
    /// </summary>
    public int CornerDeadZonePx { get; set; } = 40;

    /// <summary>
    /// Prevent edge-switching while holding a mouse button (drag protection).
    /// </summary>
    public bool BlockSwitchWhileDragging { get; set; } = true;
}
