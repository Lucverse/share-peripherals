using FlowDesk.Core.Models;

namespace FlowDesk.Core.State;

public readonly record struct TrackedKey(ushort VirtualKey, ushort ScanCode, bool IsExtended);

/// <summary>
/// Tracks pressed keys and mouse buttons on both sender and receiver sides so
/// ownership transitions or unexpected disconnects never leave stuck modifiers or held clicks.
/// </summary>
public sealed class KeyStateTracker
{
    private readonly Lock _gate = new();
    private readonly HashSet<TrackedKey> _pressedKeys = [];
    private readonly HashSet<MouseButton> _pressedButtons = [];

    public bool HasAnyPressedMouseButton
    {
        get { lock (_gate) return _pressedButtons.Count > 0; }
    }

    public void RecordKey(ushort virtualKey, ushort scanCode, bool isExtended, bool isDown)
    {
        var key = new TrackedKey(virtualKey, scanCode, isExtended);
        lock (_gate)
        {
            if (isDown)
            {
                _pressedKeys.Add(key);
            }
            else
            {
                _pressedKeys.Remove(key);
                // Also remove any variant in case extended flag differed on release
                _pressedKeys.RemoveWhere(k => k.VirtualKey == virtualKey);
            }
        }
    }

    public void RecordMouseButton(MouseButton button, bool isDown)
    {
        lock (_gate)
        {
            if (isDown)
            {
                _pressedButtons.Add(button);
            }
            else
            {
                _pressedButtons.Remove(button);
            }
        }
    }

    public bool IsKeyPressed(ushort virtualKey)
    {
        lock (_gate)
        {
            foreach (var k in _pressedKeys)
            {
                if (k.VirtualKey == virtualKey)
                {
                    return true;
                }
            }
            return false;
        }
    }

    public (TrackedKey[] Keys, MouseButton[] Buttons) DrainAll()
    {
        lock (_gate)
        {
            var keys = _pressedKeys.ToArray();
            var buttons = _pressedButtons.ToArray();
            _pressedKeys.Clear();
            _pressedButtons.Clear();
            return (keys, buttons);
        }
    }
}
