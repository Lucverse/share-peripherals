using FlowDesk.Core.Display;
using FlowDesk.Core.Models;
using Xunit;

namespace FlowDesk.Core.Tests;

public sealed class EdgeDetectorTests
{
    [Fact]
    public void CornerDeadZonePreventsAccidentalSwitchNearWindowCloseButton()
    {
        var detector = new EdgeDetector();
        var bounds = new ScreenRect(0, 0, 1920, 1080);
        var layout = new ScreenLayoutConfig
        {
            PeerEdge = ScreenEdge.Right,
            CornerDeadZonePx = 40,
            EdgePushThresholdPx = 10
        };

        var trigger = detector.EvaluateLocalMove(
            x: 1919, y: 12, rawDeltaX: 30, rawDeltaY: 0,
            bounds, layout, isMouseButtonHeld: false, ScreenEdge.Right);

        Assert.Null(trigger);
    }

    [Fact]
    public void OutwardPushAccumulatesAndTriggersNormalizedY()
    {
        var detector = new EdgeDetector();
        var bounds = new ScreenRect(0, 0, 1920, 1080);
        var layout = new ScreenLayoutConfig
        {
            PeerEdge = ScreenEdge.Right,
            CornerDeadZonePx = 40,
            EdgePushThresholdPx = 15
        };

        Assert.Null(detector.EvaluateLocalMove(1919, 540, 8, 0, bounds, layout, false, ScreenEdge.Right));
        var trigger = detector.EvaluateLocalMove(1919, 540, 10, 0, bounds, layout, false, ScreenEdge.Right);

        Assert.NotNull(trigger);
        Assert.Equal(ScreenEdge.Right, trigger.Value.ExitEdge);
        Assert.InRange(trigger.Value.NormalizedPositionAlongEdge, 0.49, 0.51);
    }

    [Fact]
    public void DragGuardBlocksSwitchWhenMouseButtonHeld()
    {
        var detector = new EdgeDetector();
        var bounds = new ScreenRect(0, 0, 1920, 1080);
        var layout = new ScreenLayoutConfig
        {
            PeerEdge = ScreenEdge.Right,
            BlockSwitchWhileDragging = true,
            EdgePushThresholdPx = 5
        };

        var trigger = detector.EvaluateLocalMove(1919, 500, 30, 0, bounds, layout, isMouseButtonHeld: true, ScreenEdge.Right);
        Assert.Null(trigger);
    }

    [Fact]
    public void MapEntryPositionMapsNormalizedYAcrossDifferentResolutions()
    {
        var targetBounds = new ScreenRect(0, 0, 2560, 1440);
        var (x, y) = EdgeDetector.MapEntryPosition(ScreenEdge.Left, 0.5, targetBounds);
        Assert.Equal(6, x);
        Assert.InRange(y, 718, 721);
    }
}
