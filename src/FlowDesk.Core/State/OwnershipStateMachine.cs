using FlowDesk.Core.Models;

namespace FlowDesk.Core.State;

/// <summary>
/// Thread-safe, epoch-fenced state machine enforcing FlowDesk's input ownership invariants:
/// 1. Only one machine owns physical input at a time.
/// 2. Ownership cannot transfer to a disconnected peer.
/// 3. Disconnection or emergency escape always restores Local ownership.
/// 4. Stale epoch packets are ignored so network reordering never causes split-brain control.
/// </summary>
public sealed class OwnershipStateMachine
{
    private readonly Lock _gate = new();
    private InputOwnership _ownership = InputOwnership.Local;
    private ConnectionState _connection = ConnectionState.Disconnected;
    private long _epoch;
    private Guid? _activePeerId;
    private DateTimeOffset _lastTransitionUtc = DateTimeOffset.MinValue;

    public InputOwnership Ownership
    {
        get { lock (_gate) return _ownership; }
    }

    public ConnectionState Connection
    {
        get { lock (_gate) return _connection; }
    }

    public long Epoch
    {
        get { lock (_gate) return _epoch; }
    }

    public Guid? ActivePeerId
    {
        get { lock (_gate) return _activePeerId; }
    }

    public DateTimeOffset LastTransitionUtc
    {
        get { lock (_gate) return _lastTransitionUtc; }
    }

    public event Action<InputOwnership, InputOwnership, long>? OwnershipChanged;
    public event Action<ConnectionState, ConnectionState>? ConnectionChanged;

    public void SetConnectionState(ConnectionState next, Guid? peerId = null)
    {
        ConnectionState prevConn;
        InputOwnership prevOwn = InputOwnership.Local;
        bool resetToLocal = false;
        long epochSnapshot;

        lock (_gate)
        {
            prevConn = _connection;
            _connection = next;
            if (peerId.HasValue)
            {
                _activePeerId = peerId;
            }

            if (next is ConnectionState.Disconnected or ConnectionState.Reconnecting)
            {
                if (_ownership != InputOwnership.Local)
                {
                    prevOwn = _ownership;
                    _ownership = InputOwnership.Local;
                    _epoch++;
                    _lastTransitionUtc = DateTimeOffset.UtcNow;
                    resetToLocal = true;
                }
                if (next == ConnectionState.Disconnected)
                {
                    _activePeerId = null;
                }
            }

            epochSnapshot = _epoch;
        }

        if (prevConn != next)
        {
            ConnectionChanged?.Invoke(prevConn, next);
        }

        if (resetToLocal)
        {
            OwnershipChanged?.Invoke(prevOwn, InputOwnership.Local, epochSnapshot);
        }
    }

    /// <summary>
    /// Optimistically transfers local input ownership to the connected peer.
    /// </summary>
    public bool TryTakeRemoteControl(out long newEpoch)
    {
        InputOwnership prev;
        lock (_gate)
        {
            if (_connection != ConnectionState.Connected || _ownership != InputOwnership.Local)
            {
                newEpoch = _epoch;
                return false;
            }

            prev = _ownership;
            _ownership = InputOwnership.Remote;
            _epoch++;
            _lastTransitionUtc = DateTimeOffset.UtcNow;
            newEpoch = _epoch;
        }

        OwnershipChanged?.Invoke(prev, InputOwnership.Remote, newEpoch);
        return true;
    }

    /// <summary>
    /// Accepts remote control from the peer (called on the receiving laptop).
    /// </summary>
    public bool TryAcceptIncomingControl(long incomingEpoch)
    {
        InputOwnership prev;
        long snapshot;
        lock (_gate)
        {
            if (_connection != ConnectionState.Connected)
            {
                return false;
            }

            if (incomingEpoch <= _epoch && _ownership == InputOwnership.ReceivingRemote)
            {
                return false;
            }

            prev = _ownership;
            _ownership = InputOwnership.ReceivingRemote;
            _epoch = Math.Max(_epoch + 1, incomingEpoch);
            _lastTransitionUtc = DateTimeOffset.UtcNow;
            snapshot = _epoch;
        }

        if (prev != InputOwnership.ReceivingRemote)
        {
            OwnershipChanged?.Invoke(prev, InputOwnership.ReceivingRemote, snapshot);
        }

        return true;
    }

    /// <summary>
    /// Returns ownership to Local from Remote or ReceivingRemote (e.g., edge return, emergency hotkey, or reclaim).
    /// </summary>
    public bool ReturnToLocal(long? expectedEpoch = null)
    {
        InputOwnership prev;
        long snapshot;
        lock (_gate)
        {
            if (_ownership == InputOwnership.Local)
            {
                return false;
            }

            if (expectedEpoch.HasValue && expectedEpoch.Value < _epoch)
            {
                return false;
            }

            prev = _ownership;
            _ownership = InputOwnership.Local;
            _epoch++;
            _lastTransitionUtc = DateTimeOffset.UtcNow;
            snapshot = _epoch;
        }

        OwnershipChanged?.Invoke(prev, InputOwnership.Local, snapshot);
        return true;
    }

    /// <summary>
    /// Validates whether an incoming input packet with a given epoch should be injected.
    /// </summary>
    public bool ShouldInjectRemoteInput(long packetEpoch)
    {
        lock (_gate)
        {
            return _connection == ConnectionState.Connected
                   && _ownership == InputOwnership.ReceivingRemote
                   && packetEpoch >= _epoch;
        }
    }
}
