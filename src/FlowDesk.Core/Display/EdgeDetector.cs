using FlowDesk.Core.Models;

namespace FlowDesk.Core.Display;

public readonly record struct EdgeSwitchTrigger(
    ScreenEdge ExitEdge,
    double NormalizedPositionAlongEdge);

/// <summary>
/// Pure geometry & UX edge detector supporting:
/// - Virtual screen bounds (multi-monitor safe)
/// - Corner dead-zones (protects maximized window close button & taskbar corners)
/// - Outward push-threshold (prevents accidental 1px edge grazing without timer lag)
/// - Post-entry cooldown (prevents instant bounce-back)
/// - Drag protection (optional)
/// </summary>
public sealed class EdgeDetector
{
    private int _accumulatedPush;
    private int _lastX;
    private int _lastY;
    private bool _hasLastPoint;
    private long _cooldownUntilTimestampMs;

    public void Reset(long? cooldownMs = null)
    {
        _accumulatedPush = 0;
        _hasLastPoint = false;
        if (cooldownMs is > 0)
        {
            _cooldownUntilTimestampMs = Environment.TickCount64 + cooldownMs.Value;
        }
    }

    public EdgeSwitchTrigger? EvaluateLocalMove(
        int x,
        int y,
        int rawDeltaX,
        int rawDeltaY,
        ScreenRect bounds,
        ScreenLayoutConfig layout,
        bool isMouseButtonHeld,
        ScreenEdge activeEdge)
    {
        if (activeEdge == ScreenEdge.None)
        {
            return null;
        }

        if (Environment.TickCount64 < _cooldownUntilTimestampMs)
        {
            _lastX = x;
            _lastY = y;
            _hasLastPoint = true;
            _accumulatedPush = 0;
            return null;
        }

        if (layout.BlockSwitchWhileDragging && isMouseButtonHeld)
        {
            _lastX = x;
            _lastY = y;
            _hasLastPoint = true;
            _accumulatedPush = 0;
            return null;
        }

        if (!_hasLastPoint)
        {
            _lastX = x;
            _lastY = y;
            _hasLastPoint = true;
        }

        int dx = rawDeltaX != 0 ? rawDeltaX : x - _lastX;
        int dy = rawDeltaY != 0 ? rawDeltaY : y - _lastY;
        _lastX = x;
        _lastY = y;

        const int edgeTolerance = 2;
        bool atEdge = activeEdge switch
        {
            ScreenEdge.Right => x >= bounds.Right - 1 - edgeTolerance,
            ScreenEdge.Left => x <= bounds.Left + edgeTolerance,
            ScreenEdge.Top => y <= bounds.Top + edgeTolerance,
            ScreenEdge.Bottom => y >= bounds.Bottom - 1 - edgeTolerance,
            _ => false
        };

        if (!atEdge)
        {
            _accumulatedPush = 0;
            return null;
        }

        // Corner dead-zone check
        int deadZone = Math.Max(0, layout.CornerDeadZonePx);
        bool inDeadZone = activeEdge switch
        {
            ScreenEdge.Left or ScreenEdge.Right =>
                y < bounds.Top + deadZone || y > bounds.Bottom - 1 - deadZone,
            ScreenEdge.Top or ScreenEdge.Bottom =>
                x < bounds.Left + deadZone || x > bounds.Right - 1 - deadZone,
            _ => false
        };

        if (inDeadZone)
        {
            _accumulatedPush = 0;
            return null;
        }

        int outwardDelta = activeEdge switch
        {
            ScreenEdge.Right => dx,
            ScreenEdge.Left => -dx,
            ScreenEdge.Bottom => dy,
            ScreenEdge.Top => -dy,
            _ => 0
        };

        if (outwardDelta > 0)
        {
            _accumulatedPush += outwardDelta;
        }
        else if (outwardDelta < 0)
        {
            _accumulatedPush = 0;
            return null;
        }

        int threshold = Math.Max(1, layout.EdgePushThresholdPx);
        if (_accumulatedPush < threshold)
        {
            return null;
        }

        double normalized = activeEdge switch
        {
            ScreenEdge.Left or ScreenEdge.Right =>
                Math.Clamp((y - bounds.Top) / (double)Math.Max(1, bounds.Height - 1) + layout.VerticalOffsetNormalized, 0.0, 1.0),
            ScreenEdge.Top or ScreenEdge.Bottom =>
                Math.Clamp((x - bounds.Left) / (double)Math.Max(1, bounds.Width - 1) + layout.HorizontalOffsetNormalized, 0.0, 1.0),
            _ => 0.5
        };

        _accumulatedPush = 0;
        return new EdgeSwitchTrigger(activeEdge, normalized);
    }

    /// <summary>
    /// Computes the exact pixel coordinate on the receiving screen when a cursor enters from an edge.
    /// </summary>
    public static (int X, int Y) MapEntryPosition(
        ScreenEdge enteredOnLocalEdge,
        double normalizedAlongEdge,
        ScreenRect localBounds)
    {
        double clamped = Math.Clamp(normalizedAlongEdge, 0.0, 1.0);
        const int inset = 6; // Place cursor slightly inside the edge so it doesn't instantly re-trigger return

        return enteredOnLocalEdge switch
        {
            ScreenEdge.Left => (
                localBounds.Left + inset,
                localBounds.Top + (int)Math.Round(clamped * Math.Max(1, localBounds.Height - 1))),
            ScreenEdge.Right => (
                localBounds.Right - 1 - inset,
                localBounds.Top + (int)Math.Round(clamped * Math.Max(1, localBounds.Height - 1))),
            ScreenEdge.Top => (
                localBounds.Left + (int)Math.Round(clamped * Math.Max(1, localBounds.Width - 1)),
                localBounds.Top + inset),
            ScreenEdge.Bottom => (
                localBounds.Left + (int)Math.Round(clamped * Math.Max(1, localBounds.Width - 1)),
                localBounds.Bottom - 1 - inset),
            _ => (localBounds.CenterX, localBounds.CenterY)
        };
    }
}
