using FlowDesk.Core.Models;
using FlowDesk.Core.State;
using Xunit;

namespace FlowDesk.Core.Tests;

public sealed class KeyStateTrackerTests
{
    [Fact]
    public void DrainAllReturnsAndClearsPressedKeysAndButtons()
    {
        var tracker = new KeyStateTracker();
        tracker.RecordKey(0xA2, 0x1D, false, true);  // LCtrl down
        tracker.RecordKey(0x43, 0x2E, false, true);  // C down
        tracker.RecordKey(0x43, 0x2E, false, false); // C up
        tracker.RecordMouseButton(MouseButton.Left, true);

        Assert.True(tracker.HasAnyPressedMouseButton);
        Assert.True(tracker.IsKeyPressed(0xA2));
        Assert.False(tracker.IsKeyPressed(0x43));

        var (keys, buttons) = tracker.DrainAll();
        Assert.Single(keys);
        Assert.Equal((ushort)0xA2, keys[0].VirtualKey);
        Assert.Single(buttons);
        Assert.Equal(MouseButton.Left, buttons[0]);
        Assert.False(tracker.HasAnyPressedMouseButton);
    }
}
