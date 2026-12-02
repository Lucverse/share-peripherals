using FlowDesk.Core.Models;
using FlowDesk.Core.State;
using Xunit;

namespace FlowDesk.Core.Tests;

public sealed class OwnershipStateMachineTests
{
    [Fact]
    public void CannotTakeRemoteControlWhenDisconnected()
    {
        var sm = new OwnershipStateMachine();
        bool ok = sm.TryTakeRemoteControl(out _);
        Assert.False(ok);
        Assert.Equal(InputOwnership.Local, sm.Ownership);
    }

    [Fact]
    public void DisconnectRestoresLocalOwnershipAndBumpsEpoch()
    {
        var sm = new OwnershipStateMachine();
        var peerId = Guid.NewGuid();
        sm.SetConnectionState(ConnectionState.Connected, peerId);

        Assert.True(sm.TryTakeRemoteControl(out long epoch1));
        Assert.Equal(InputOwnership.Remote, sm.Ownership);

        sm.SetConnectionState(ConnectionState.Disconnected);
        Assert.Equal(InputOwnership.Local, sm.Ownership);
        Assert.True(sm.Epoch > epoch1);
    }

    [Fact]
    public void StaleEpochPacketsAreRejected()
    {
        var sm = new OwnershipStateMachine();
        sm.SetConnectionState(ConnectionState.Connected, Guid.NewGuid());

        Assert.True(sm.TryAcceptIncomingControl(10));
        Assert.True(sm.ShouldInjectRemoteInput(10));
        Assert.False(sm.ShouldInjectRemoteInput(9));

        Assert.True(sm.ReturnToLocal());
        Assert.False(sm.ShouldInjectRemoteInput(10));
    }
}
