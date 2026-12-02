namespace FlowDesk.Core.Protocol;

public enum MessageType : ushort
{
    // Session & Health
    Handshake = 1,
    HandshakeAck = 2,
    Heartbeat = 3,
    HeartbeatAck = 4,
    Disconnect = 5,

    // Pairing
    PairRequest = 10,
    PairChallenge = 11,
    PairConfirm = 12,
    PairRejected = 13,

    // Ownership (Epoch-fenced)
    OwnershipTakeover = 20,   // Sender -> Receiver: entering remote screen at normalized pos
    OwnershipAck = 21,        // Receiver -> Sender: confirmed
    OwnershipReject = 22,     // Receiver -> Sender: roll back
    OwnershipReclaim = 23,    // Receiver -> Sender: physical input on receiver reclaimed local control
    EdgeReturn = 24,          // Receiver -> Sender: remote cursor crossed return edge

    // Real-time Input (Control socket, NoDelay=true)
    KeyboardInput = 30,
    MouseDelta = 31,
    MouseButton = 32,
    MouseScroll = 33,
    ReleaseAllInputs = 34,

    // Clipboard & Bulk File Transfer (Bulk socket)
    ClipboardOffer = 40,
    ClipboardContentRequest = 41,
    ClipboardContentData = 42,
    FileTransferStart = 50,
    FileTransferChunk = 51,
    FileTransferComplete = 52,
    FileTransferCancel = 53
}
