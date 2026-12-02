# **Architecture: Windows keyboard & mouse sharing application**

I'd approach this as a native Windows utility with a small, event-driven networking engine, rather than a conventional desktop application.

Your requirements are now clear:

## **Project requirements**

Operating systems

**Windows 10 / 11**

Connected devices

**2 laptops**

Network

**Same Wi-Fi / LAN**

Input switching

**Automatic screen-edge detection**

Clipboard

**Text + files**

Application

**Native Windows system-tray app**

External hardware

**None**

I'd give the application a temporary name: **FlowDesk**.

The core design principle:

**Both laptops run the same application. Either laptop can become the active input source, and either can receive input.**

This is important because you don't want to build a permanent master-slave architecture. You want two peers with dynamically changing input ownership.

# **1. High-level architecture**

I'd divide the application into six major subsystems.

## **FlowDesk architecture**

**Native Windows application**

WPF settings window · System tray · Device configuration

**Input Engine**

Keyboard hooks

Mouse hooks

Edge detection

**Network Engine**

TCP transport

Discovery

Authentication

**Remote Input**

Event processing

Input injection

**Clipboard Engine**

Text synchronization

File transfer

**Device Manager**

Pairing

Connection state

**Configuration**

Screen layout

Preferences

**Windows integration layer**

Win32 APIs · SendInput · Raw Input · Clipboard APIs · Display APIs

These subsystems should be independent libraries wherever practical. The UI should not know how mouse events are transmitted, and the networking layer should not know how Windows cursor movement is implemented.

## **2. Technology stack**

I'd use C#/.NET for the Windows integration and WPF for the interface.

| Layer               | Technology                    |
| ------------------- | ----------------------------- |
| Language            | C#                            |
| Runtime             | .NET 10 LTS                   |
| UI                  | WPF                           |
| Windows integration | Win32 API / P/Invoke          |
| Input capture       | Low-level hooks + Raw Input   |
| Input injection     | `SendInput()`                 |
| Networking          | TCP sockets                   |
| Protocol            | MessagePack                   |
| Discovery           | UDP multicast / mDNS          |
| Encryption          | TLS 1.3                       |
| Authentication      | Device pairing + certificates |
| Clipboard           | Win32 Clipboard APIs          |
| File transfer       | TCP streaming                 |
| Persistence         | SQLite                        |
| Logging             | Serilog                       |
| Testing             | xUnit                         |

I'd use a native Windows message loop for input and clipboard integration rather than relying on WPF event handlers.

WPF should be the configuration surface, not the application engine.

# **3. Device architecture and connection model**

Each laptop runs the exact same executable.

**Laptop A**

Input owner

Captures physical input and transmits events

**Laptop B**

Remote target

Receives input and injects events

**Both devices simultaneously run:**

- Device discovery service
- Secure TCP listener
- Input capture subsystem
- Remote input subsystem
- Clipboard subsystem
- Connection state manager

### **Connection establishment**

1. Both applications start.
2. Both advertise their presence on the local network.
3. Each discovers the other.
4. The user pairs the devices using a short verification code.
5. They establish an authenticated TLS connection.
6. They exchange screen geometry and configuration.
7. The connection remains available until disconnected.

For discovery, I'd use mDNS if possible, with UDP multicast as an alternative. Don't depend exclusively on broadcast packets because some Wi-Fi access points isolate wireless clients.

### **Important: pairing is not discovery**

Discovery only tells us that a device exists.

Pairing establishes trust. A random laptop on the same Wi-Fi network must not be able to inject keystrokes into your machine.

# **4. The input engine — the most important subsystem**

This is where most of the engineering effort will go.

I'd split input processing into three separate pipelines.

## **4. Input engine design**

### **A. Keyboard pipeline**

**Physical keyboard**

**Windows Low-Level Keyboard Hook**

WH_KEYBOARD_LL

**Input ownership check**

Local or remote?

**Local**

Allow normal Windows processing

**Remote**

Suppress local event and transmit to peer

Use `SetWindowsHookEx(WH_KEYBOARD_LL, ...)` to capture keyboard events.

Each event should contain:

- Virtual key code.
- Scan code.
- Key-down or key-up.
- Extended-key flag.
- Modifier state.
- Sequence number.

Example internal event:

```
public record KeyboardEvent(
    int VirtualKey,
    int ScanCode,
    bool IsKeyDown,
    bool IsExtended,
    long Sequence
);
```

One important design decision: preserve both virtual key and scan code. This helps handle different keyboard layouts and special keys.

**Modifier-key handling is critical.**

Imagine you press Ctrl on Laptop A, switch to Laptop B, and then press C. Laptop B must receive Ctrl+C, not just C.

When switching machines, track pressed keys and release them on the previous machine. When disconnecting, explicitly release all remotely held keys to prevent stuck modifiers.

### **B. Mouse pipeline**

Mouse input needs more careful handling because it is continuous.

I'd capture:

- Mouse movement.
- Left/right/middle button transitions.
- Mouse wheel vertical and horizontal.
- Extra buttons (X1/X2).
- Screen-edge transitions.

Use `WH_MOUSE_LL` for initial implementation.

For mouse movement, transmit coordinates rather than relying on the remote laptop's physical cursor position.

Example:

```
public record MouseMoveEvent(
    double NormalizedX,
    double NormalizedY,
    long Sequence
);
```

Normalized coordinates range from 0 to 1.

This lets us translate coordinates across different resolutions.

For example:

| Laptop   | Resolution  |
| -------- | ----------- |
| Laptop A | 1920 × 1080 |
| Laptop B | 2560 × 1440 |

A position at 50% horizontal and 50% vertical maps to the center of both screens.

For multiple monitors, eventually use Windows' virtual screen metrics rather than assuming the primary monitor begins at `(0,0)`.

### **C. Input injection**

The remote laptop receives events and uses:

```
SendInput(...)
```

I would create a dedicated `InputInjector` class responsible for all injected input.

Its responsibilities:

- Translate protocol messages to Win32 INPUT structures.
- Preserve keyboard event ordering.
- Convert normalized mouse coordinates.
- Handle clicks and wheel events.
- Track currently pressed keys/buttons.
- Release all held inputs on disconnect.

**Important implementation detail:** use a custom `dwExtraInfo` marker for injected events and filter injected events in your local hooks. Otherwise, the application could accidentally capture its own simulated input and create feedback loops.

# **5. Edge-based cursor switching**

This is probably the most interesting feature from a user-experience perspective.

You want the cursor to move naturally between the laptops.

### **Screen arrangement**

I'd introduce a small display-layout model:

## **Your virtual workspace**

**Laptop A**

Primary

1920 × 1080

Position: Left

**Laptop B**

Secondary

2560 × 1440

Position: Right

Seamless cursor transition

### **Edge detection algorithm**

On Laptop A:

1. Monitor mouse position.
2. Detect when the cursor reaches the right boundary.
3. Check whether Laptop B is configured on the right.
4. Calculate the corresponding vertical position on Laptop B.
5. Switch input ownership.
6. Suppress local mouse movement.
7. Send the mouse position to Laptop B.

When the cursor reaches the left edge of Laptop B, ownership switches back.

I'd add a small configurable edge threshold, perhaps 2–5 pixels, and an optional dwell time of 50–100 ms to avoid accidental transitions.

### **Avoiding cursor-jumping issues**

Different screen sizes introduce an interesting problem.

If Laptop A has a 1080-pixel height and Laptop B has a 1440-pixel height, you cannot directly reuse the same Y coordinate.

Instead:

\\[ Y\_{normalized} = \frac{Y_A}{H_A} \\]

\\[ Y_B = Y\_{normalized} \times H_B \\]

You should also allow users to vertically offset the virtual screens so the cursor transitions at the intended physical alignment.

### **Cursor ownership state machine**

I'd explicitly model this instead of scattering boolean checks throughout the application.

\#chatgpt-mermaid-\_r_10k\_{font-family:-apple-system-body,ui-sans-serif,-apple-system,system-ui,"Segoe UI",Helvetica,"Apple Color Emoji",Arial,sans-serif,"Segoe UI Emoji","Segoe UI Symbol";font-size:16px;fill:rgb(237, 237, 237);}@keyframes edge-animation-frame{from{stroke-dashoffset:0;}}@keyframes dash{to{stroke-dashoffset:0;}}#chatgpt-mermaid-\_r_10k\_ .edge-animation-slow{stroke-dasharray:9,5!important;stroke-dashoffset:900;animation:dash 50s linear infinite;stroke-linecap:round;}#chatgpt-mermaid-\_r_10k\_ .edge-animation-fast{stroke-dasharray:9,5!important;stroke-dashoffset:900;animation:dash 20s linear infinite;stroke-linecap:round;}#chatgpt-mermaid-\_r_10k\_ .error-icon{fill:rgb(48, 48, 48);}#chatgpt-mermaid-\_r_10k\_ .error-text{fill:rgb(237, 237, 237);stroke:rgb(237, 237, 237);}#chatgpt-mermaid-\_r_10k\_ .edge-thickness-normal{stroke-width:1px;}#chatgpt-mermaid-\_r_10k\_ .edge-thickness-thick{stroke-width:3.5px;}#chatgpt-mermaid-\_r_10k\_ .edge-pattern-solid{stroke-dasharray:0;}#chatgpt-mermaid-\_r_10k\_ .edge-thickness-invisible{stroke-width:0;fill:none;}#chatgpt-mermaid-\_r_10k\_ .edge-pattern-dashed{stroke-dasharray:3;}#chatgpt-mermaid-\_r_10k\_ .edge-pattern-dotted{stroke-dasharray:2;}#chatgpt-mermaid-\_r_10k\_ .marker{fill:rgb(175, 175, 175);stroke:rgb(175, 175, 175);}#chatgpt-mermaid-\_r_10k\_ .marker.cross{stroke:rgb(175, 175, 175);}#chatgpt-mermaid-\_r_10k\_ svg{font-family:-apple-system-body,ui-sans-serif,-apple-system,system-ui,"Segoe UI",Helvetica,"Apple Color Emoji",Arial,sans-serif,"Segoe UI Emoji","Segoe UI Symbol";font-size:16px;}#chatgpt-mermaid-\_r_10k\_ p{margin:0;}#chatgpt-mermaid-\_r_10k\_ defs [id$="-barbEnd"]{fill:rgb(175, 175, 175);stroke:rgb(175, 175, 175);}#chatgpt-mermaid-\_r_10k\_ g.stateGroup text{fill:rgb(31, 78, 148);stroke:none;font-size:10px;}#chatgpt-mermaid-\_r_10k\_ g.stateGroup text{fill:rgb(237, 237, 237);stroke:none;font-size:10px;}#chatgpt-mermaid-\_r_10k\_ g.stateGroup .state-title{font-weight:bolder;fill:rgb(237, 237, 237);}#chatgpt-mermaid-\_r_10k\_ g.stateGroup rect{fill:rgb(9, 23, 44);stroke:rgb(31, 78, 148);}#chatgpt-mermaid-\_r_10k\_ g.stateGroup line{stroke:rgb(175, 175, 175);stroke-width:1;}#chatgpt-mermaid-\_r_10k\_ .transition{stroke:rgb(175, 175, 175);stroke-width:1;fill:none;}#chatgpt-mermaid-\_r_10k\_ .stateGroup .composit{fill:transparent;border-bottom:1px;}#chatgpt-mermaid-\_r_10k\_ .stateGroup .alt-composit{fill:#e0e0e0;border-bottom:1px;}#chatgpt-mermaid-\_r_10k\_ .state-note{stroke:rgb(58, 132, 63);fill:rgb(48, 48, 48);}#chatgpt-mermaid-\_r_10k\_ .state-note text{fill:rgb(237, 237, 237);stroke:none;font-size:10px;}#chatgpt-mermaid-\_r_10k\_ .stateLabel .box{stroke:none;stroke-width:0;fill:rgb(9, 23, 44);opacity:0.5;}#chatgpt-mermaid-\_r_10k\_ .edgeLabel .label rect{fill:rgb(9, 23, 44);opacity:0.5;}#chatgpt-mermaid-\_r_10k\_ .edgeLabel{background-color:rgb(0, 0, 0);text-align:center;}#chatgpt-mermaid-\_r_10k\_ .edgeLabel p{background-color:rgb(0, 0, 0);}#chatgpt-mermaid-\_r_10k\_ .edgeLabel rect{opacity:0.5;background-color:rgb(0, 0, 0);fill:rgb(0, 0, 0);}#chatgpt-mermaid-\_r_10k\_ .edgeLabel .label text{fill:rgb(237, 237, 237);}#chatgpt-mermaid-\_r_10k\_ .label div .edgeLabel{color:rgb(237, 237, 237);}#chatgpt-mermaid-\_r_10k\_ .stateLabel text{fill:rgb(237, 237, 237);font-size:10px;font-weight:bold;}#chatgpt-mermaid-\_r_10k\_ .node circle.state-start{fill:rgb(175, 175, 175);stroke:rgb(175, 175, 175);}#chatgpt-mermaid-\_r_10k\_ .node .fork-join{fill:rgb(175, 175, 175);stroke:rgb(175, 175, 175);}#chatgpt-mermaid-\_r_10k\_ .node circle.state-end{fill:rgb(31, 78, 148);stroke:transparent;stroke-width:1.5;}#chatgpt-mermaid-\_r_10k\_ .end-state-inner{fill:transparent;stroke-width:1.5;}#chatgpt-mermaid-\_r_10k\_ .node rect{fill:rgb(9, 23, 44);stroke:rgb(31, 78, 148);stroke-width:1px;}#chatgpt-mermaid-\_r_10k\_ .node polygon{fill:rgb(9, 23, 44);stroke:rgb(31, 78, 148);stroke-width:1px;}#chatgpt-mermaid-\_r_10k\_ [id$="-barbEnd"]{fill:rgb(175, 175, 175);}#chatgpt-mermaid-\_r_10k\_ .statediagram-cluster rect{fill:rgb(9, 23, 44);stroke:rgb(31, 78, 148);stroke-width:1px;}#chatgpt-mermaid-\_r_10k\_ .cluster-label,#chatgpt-mermaid-\_r_10k\_ .nodeLabel{color:rgb(237, 237, 237);}#chatgpt-mermaid-\_r_10k\_ .statediagram-cluster rect.outer{rx:5px;ry:5px;}#chatgpt-mermaid-\_r_10k\_ .statediagram-state .divider{stroke:rgb(31, 78, 148);}#chatgpt-mermaid-\_r_10k\_ .statediagram-state .title-state{rx:5px;ry:5px;}#chatgpt-mermaid-\_r_10k\_ .statediagram-cluster.statediagram-cluster .inner{fill:transparent;}#chatgpt-mermaid-\_r_10k\_ .statediagram-cluster.statediagram-cluster-alt .inner{fill:rgb(48, 48, 48);}#chatgpt-mermaid-\_r_10k\_ .statediagram-cluster .inner{rx:0;ry:0;}#chatgpt-mermaid-\_r_10k\_ .statediagram-state rect.basic{rx:5px;ry:5px;}#chatgpt-mermaid-\_r_10k\_ .statediagram-state rect.divider{stroke-dasharray:10,10;fill:rgb(48, 48, 48);}#chatgpt-mermaid-\_r_10k\_ .note-edge{stroke-dasharray:5;}#chatgpt-mermaid-\_r_10k\_ .statediagram-note rect{fill:rgb(48, 48, 48);stroke:rgb(58, 132, 63);stroke-width:1px;rx:0;ry:0;}#chatgpt-mermaid-\_r_10k\_ .statediagram-note rect{fill:rgb(48, 48, 48);stroke:rgb(58, 132, 63);stroke-width:1px;rx:0;ry:0;}#chatgpt-mermaid-\_r_10k\_ .statediagram-note text{fill:rgb(237, 237, 237);}#chatgpt-mermaid-\_r_10k\_ .statediagram-note .nodeLabel{color:rgb(237, 237, 237);}#chatgpt-mermaid-\_r_10k\_ .statediagram .edgeLabel{color:red;}#chatgpt-mermaid-\_r_10k\_ [id$="-dependencyStart"],#chatgpt-mermaid-\_r_10k\_ [id$="-dependencyEnd"]{fill:rgb(175, 175, 175);stroke:rgb(175, 175, 175);stroke-width:1;}#chatgpt-mermaid-\_r_10k\_ .statediagramTitleText{text-anchor:middle;font-size:18px;fill:rgb(237, 237, 237);}#chatgpt-mermaid-\_r_10k\_ [data-look="neo"].statediagram-cluster rect{fill:rgb(9, 23, 44);stroke:url(#chatgpt-mermaid-\_r_10k\_-gradient);stroke-width:1;}#chatgpt-mermaid-\_r_10k\_ [data-look="neo"].statediagram-cluster rect.outer{rx:5px;ry:5px;filter:drop-shadow( 1px 2px 2px rgba(185,185,185,1));}#chatgpt-mermaid-\_r_10k\_ .node .neo-node{stroke:rgb(31, 78, 148);}#chatgpt-mermaid-\_r_10k\_ [data-look="neo"].node rect,#chatgpt-mermaid-\_r_10k\_ [data-look="neo"].cluster rect,#chatgpt-mermaid-\_r_10k\_ [data-look="neo"].node polygon{stroke:url(#chatgpt-mermaid-\_r_10k\_-gradient);filter:drop-shadow( 1px 2px 2px rgba(185,185,185,1));}#chatgpt-mermaid-\_r_10k\_ [data-look="neo"].swimlane.cluster rect{filter:none;}#chatgpt-mermaid-\_r_10k\_ [data-look="neo"].node path{stroke:url(#chatgpt-mermaid-\_r_10k\_-gradient);stroke-width:1px;}#chatgpt-mermaid-\_r_10k\_ [data-look="neo"].node .outer-path{filter:drop-shadow( 1px 2px 2px rgba(185,185,185,1));}#chatgpt-mermaid-\_r_10k\_ [data-look="neo"].node .neo-line path{stroke:rgb(31, 78, 148);filter:none;}#chatgpt-mermaid-\_r_10k\_ [data-look="neo"].node circle{stroke:url(#chatgpt-mermaid-\_r_10k\_-gradient);filter:drop-shadow( 1px 2px 2px rgba(185,185,185,1));}#chatgpt-mermaid-\_r_10k\_ [data-look="neo"].node circle .state-start{fill:#000000;}#chatgpt-mermaid-\_r_10k\_ [data-look="neo"].icon-shape .icon{fill:url(#chatgpt-mermaid-\_r_10k\_-gradient);filter:drop-shadow( 1px 2px 2px rgba(185,185,185,1));}#chatgpt-mermaid-\_r_10k\_ [data-look="neo"].icon-shape .icon-neo path{stroke:url(#chatgpt-mermaid-\_r_10k\_-gradient);filter:drop-shadow( 1px 2px 2px rgba(185,185,185,1));}#chatgpt-mermaid-\_r_10k\_ :root{--mermaid-font-family:-apple-system-body,ui-sans-serif,-apple-system,system-ui,"Segoe UI",Helvetica,"Apple Color Emoji",Arial,sans-serif,"Segoe UI Emoji","Segoe UI Symbol";}LocalSwitchingToRemoteRemoteSwitchingToLocalCursor crosses edgeConnection readyTransition failedCursor crosses return edgeOwnership transferredTransfer failedConnection lost /emergency escape

A particularly important safeguard: provide an emergency shortcut such as `Ctrl + Alt + Shift + F12` to return control locally.

The shortcut should be handled locally and never forwarded.

# **6. Networking architecture**

I'd implement one authenticated TCP connection per paired laptop.

For the first version, don't create separate networking stacks for mouse, keyboard and clipboard. Use one connection with a multiplexed message protocol.

### **Connection architecture**

**Laptop A — Network Client**

TLS 1.3 / TCP

**Message Router**

Input channel

Clipboard channel

File channel

Control channel

**Laptop B — Network Server**

### **Message protocol**

I would define a common envelope:

```
public record NetworkMessage
{
    public Guid MessageId { get; init; }
    public Guid SessionId { get; init; }
    public MessageType Type { get; init; }
    public long Sequence { get; init; }
    public byte[] Payload { get; init; } = [];
}
```

Message types:

```
public enum MessageType
{
    Handshake,
    Heartbeat,

    KeyboardInput,
    MouseMove,
    MouseButton,
    MouseScroll,

    ClipboardChanged,
    FileTransferStart,
    FileTransferChunk,
    FileTransferComplete,

    OwnershipRequest,
    OwnershipGranted,
    OwnershipReleased,

    Disconnect
}
```

Use MessagePack for serialization.

TCP is a byte stream, not a message protocol. Therefore, each serialized message needs a length-prefixed frame so the receiver can identify complete messages.

### **Handling latency**

Mouse movements can generate hundreds of events per second.

You don't need to transmit every intermediate position.

I'd implement:

- Mouse movement coalescing.
- A bounded outbound queue.
- Priority for keyboard/button transitions.
- Sequence numbers.
- A dedicated send loop.
- Heartbeats and connection timeout detection.

For example, if 20 mouse positions are waiting to be sent, send the newest one rather than wasting bandwidth on stale positions.

Do not drop keyboard transitions or mouse button transitions.

TCP's ordered delivery is useful here, but it also introduces head-of-line blocking. If large file transfers are running, they must not starve input messages. Use bounded chunk sizes and prioritize input messages in the sender queue.

### **Discovery and pairing**

Discovery:

```
FlowDesk starts
    ↓
Advertises _flowdesk._tcp.local
    ↓
Laptop B discovers Laptop A
    ↓
User selects device
    ↓
Pairing challenge
    ↓
User verifies code on both laptops
    ↓
Certificates/keys are exchanged securely
    ↓
Authenticated connection
```

Use a stable device ID rather than relying on IP addresses. DHCP can change IP addresses.

# **7. Clipboard synchronization**

This should be its own subsystem, independent of mouse and keyboard forwarding.

I'd implement clipboard synchronization in two stages.

### **A. Text clipboard**

Use:

- `AddClipboardFormatListener()`
- `WM_CLIPBOARDUPDATE`
- `OpenClipboard()`
- `GetClipboardData()`
- `SetClipboardData()`

Workflow:

**Copy text on Laptop A**

**Clipboard monitor detects change**

**Check content hash and origin**

**Send encrypted clipboard message**

**Set clipboard on Laptop B**

You need to prevent synchronization loops.

For example:

1. Laptop A copies text.
2. Laptop B receives it and updates its clipboard.
3. Laptop B's clipboard listener detects the update.
4. Laptop B tries sending the same content back.

Prevent this using content hashes, message IDs and origin tracking.

### **B. File clipboard**

This requires more engineering.

Windows Explorer file copying uses formats such as:

- `CF_HDROP`
- `CFSTR_FILEDESCRIPTOR`
- `CFSTR_FILECONTENTS`

For an MVP, I'd implement file transfer as follows:

1. Detect copied file paths through `CF_HDROP`.
2. Send file metadata to the other laptop.
3. Transfer file contents in chunks.
4. Verify file size and SHA-256 hash.
5. Save the files into a designated FlowDesk receiving folder.
6. Notify the user and offer to open the destination folder.

For example:

**Architecture.pdf**

24 MB · Laptop A

Transferred

**Laptop B**

FlowDesk/Received/

This is reliable and relatively straightforward.

**Later enhancement:** implement a virtual clipboard file object so that copying files on one laptop and pasting directly into Explorer on the other laptop works naturally. That requires a custom COM `IDataObject` implementation and virtual file formats, so I'd keep it out of the first release.

Also consider file size limits, disk-space checks, path traversal prevention, overwrite confirmation and transfer cancellation.

# **8. Application UI and background architecture**

I'd keep the interface intentionally minimal.

### **System tray**

[Monduo Windows Installation | Simple Setup Tutorial](https://images.openai.com/static-rsc-4/ZW_NzTBonaPeVBuJLWS6hsvauu_-Hw0NyrBIPiRolzV7pBiRR1Ofu_trbetRtauZdUubeQdhNlf2y7pNmyTdQdoFtsA62qTBgmZ-ezDrfP7qQF85cN3leMkUYyy00z3gEhMzYFU2B3Pykekn_keRpeBOeOyv9h-kAD5tj-4v6PM?purpose=inline)

[monduo.co](https://monduo.co/help-support/windows-installation/?utm_source=chatgpt.com)

Tray menu:

- FlowDesk status
- Connected device
- Switch control
- Clipboard sync toggle
- Settings
- Disconnect
- Exit

### **Main settings window**

[Sefirah – הורדה ללא תשלום והתקנה ב- Windows | ‏Microsoft Store](https://images.openai.com/static-rsc-4/qMZ0Y0BsHltc8roLheEmKF5cZkMEVeW_O07XM5dv-TH9_-yPprBlgEUHxnUHIwJmrFEUDrPfPKT75v0TamFjsb9nia_UsY2PjLVYx4A9hWmC1CTn5P-ghDKFxbxaKEmfOyes6njiaDnIkST_p6FA5y4oQj6fXr-JXF9pjF3RoSQ?purpose=inline)

[apps.microsoft.com](https://apps.microsoft.com/detail/9pjv6d1jpg0h?gl=IL\&hl=he-IL\&utm_source=chatgpt.com)

I'd have four main sections:

| Section   | Features                                  |
| --------- | ----------------------------------------- |
| Devices   | Discover, pair, disconnect                |
| Layout    | Position laptops, edge selection          |
| Clipboard | Text/file synchronization settings        |
| General   | Startup, shortcuts, security, diagnostics |

The device screen should show connection status, latency, machine name and active ownership.

### **Background execution**

I'd avoid installing a Windows service initially.

Instead:

- Launch the app when the user signs in.
- Keep the networking and input engines in the same per-user process.
- Minimize the WPF window to the system tray.
- Keep input hooks and clipboard listeners active only when appropriate.

Why not a Windows service?

Windows services run in a different session from the interactive desktop. Input injection and clipboard operations need to work in the user's interactive session. A service would add unnecessary complexity and security concerns.

# **9. Suggested solution structure**

This is how I'd organize the actual repository.

```
FlowDesk/
│
├── src/
│   │
│   ├── FlowDesk.App/
│   │   ├── Views/
│   │   ├── ViewModels/
│   │   ├── Tray/
│   │   └── App.xaml
│   │
│   ├── FlowDesk.Core/
│   │   ├── Models/
│   │   ├── Interfaces/
│   │   ├── Events/
│   │   └── State/
│   │
│   ├── FlowDesk.Windows/
│   │   ├── Input/
│   │   │   ├── KeyboardHook.cs
│   │   │   ├── MouseHook.cs
│   │   │   └── InputInjector.cs
│   │   ├── Display/
│   │   │   ├── ScreenManager.cs
│   │   │   └── EdgeDetector.cs
│   │   ├── Clipboard/
│   │   └── Native/
│   │
│   ├── FlowDesk.Network/
│   │   ├── Discovery/
│   │   ├── Transport/
│   │   ├── Protocol/
│   │   ├── Security/
│   │   └── Messaging/
│   │
│   ├── FlowDesk.Clipboard/
│   │   ├── ClipboardMonitor.cs
│   │   ├── ClipboardSync.cs
│   │   ├── FileTransfer.cs
│   │   └── TransferManager.cs
│   │
│   └── FlowDesk.Infrastructure/
│       ├── Persistence/
│       ├── Logging/
│       └── Configuration/
│
├── tests/
│   ├── FlowDesk.Core.Tests/
│   ├── FlowDesk.Network.Tests/
│   ├── FlowDesk.Input.Tests/
│   └── FlowDesk.Integration.Tests/
│
├── docs/
│   ├── architecture.md
│   ├── protocol.md
│   └── security.md
│
└── FlowDesk.sln
```

The dependency direction should be:

```
App → Core
App → Windows
App → Network
App → Clipboard
App → Infrastructure

Windows → Core
Network → Core
Clipboard → Core
Infrastructure → Core
```

Core should never depend on WPF or Win32 directly.

# **10. Application state management**

I'd make input ownership an explicit domain concept.

For example:

```
public enum InputOwnership
{
    Local,
    Remote,
    Switching
}

public enum ConnectionState
{
    Disconnected,
    Discovering,
    Pairing,
    Connecting,
    Connected,
    Reconnecting
}

public class DeviceState
{
    public Guid DeviceId { get; set; }
    public string DeviceName { get; set; } = "";
    public ConnectionState Connection { get; set; }
    public InputOwnership Ownership { get; set; }
}
```

The application should enforce a few invariants:

1. Only one device owns physical input at a time.
2. Remote input is only accepted from the paired device.
3. Ownership cannot transfer to a disconnected device.
4. A disconnect always restores local input.
5. All pressed keys and mouse buttons are released during recovery.
6. Clipboard synchronization never creates infinite update loops.

I'd also make ownership changes transactional: the receiving machine must acknowledge readiness before the sender considers the transition complete.

# **11. Security architecture**

Because this application can remotely control another computer, security should be part of the initial design, not a later enhancement.

My recommendations:

| Area            | Implementation                            |
| --------------- | ----------------------------------------- |
| Pairing         | Six-digit verification code               |
| Authentication  | Mutual device authentication              |
| Transport       | TLS 1.3                                   |
| Device identity | Persistent device certificates            |
| Authorization   | Only paired device can inject input       |
| File transfer   | Explicit destination and overwrite checks |
| Clipboard       | User-configurable synchronization         |
| Network         | Bind to private network interfaces        |
| Recovery        | Reject unauthorized or stale sessions     |

Additional protections:

- Never accept input from an unpaired device.
- Do not expose the application listener to public networks.
- Use firewall rules restricted to private networks.
- Protect pairing keys using Windows DPAPI.
- Validate all incoming message sizes.
- Limit file-transfer sizes and concurrent transfers.
- Don't allow remote input on the Windows lock screen or UAC secure desktop.

I'd also provide an option to disable clipboard synchronization when working with sensitive information.

## **12. Performance targets**

These are engineering targets, not guaranteed performance figures.

| Metric                      | Initial target              |
| --------------------------- | --------------------------- |
| Local network input latency | Under 10 ms ideally         |
| Mouse event handling        | 120+ updates/sec            |
| Keyboard event loss         | Zero under normal operation |
| Idle CPU                    | Under 1%                    |
| Idle memory                 | Under 50 MB                 |
| Reconnection                | Under 3 seconds target      |
| Clipboard loop prevention   | 100%                        |
| File integrity              | SHA-256 verification        |

For a normal Wi-Fi 5/6 local network, these are reasonable goals to test against.

The biggest latency factors will be Wi-Fi quality, scheduling, queue management and Windows input processing.

# **13. Development roadmap**

I'd organize implementation into seven milestones.

## **Implementation plan**

1. **Milestone 1 — Windows input prototype**

   Start here
   - Create WPF application.
   - Implement keyboard hooks.
   - Implement mouse hooks.
   - Implement `SendInput()`.
   - Test local capture and injection.
   - Filter injected events.

   Deliverable: a working local input capture/injection prototype.
2. **Milestone 2 — Network communication**
   - Implement TCP server/client.
   - Define MessagePack protocol.
   - Implement event serialization.
   - Implement remote keyboard and mouse injection.
   - Add connection health checks.

   Deliverable: Laptop A controls Laptop B over Wi-Fi.
3. **Milestone 3 — Seamless switching**
   - Implement screen geometry.
   - Implement edge detection.
   - Implement ownership state machine.
   - Implement cursor coordinate mapping.
   - Implement emergency shortcut.

   Deliverable: seamless mouse and keyboard transitions.
4. **Milestone 4 — Device discovery and security**
   - Implement mDNS discovery.
   - Implement device pairing.
   - Implement certificate management.
   - Add TLS communication.
   - Add reconnection and recovery.

   Deliverable: devices connect without manual IP configuration.
5. **Milestone 5 — Clipboard**
   - Clipboard monitoring.
   - Text synchronization.
   - Loop prevention.
   - File metadata exchange.
   - Chunked file transfer.
   - Hash verification.

   Deliverable: copy on one laptop, paste or retrieve on the other.
6. **Milestone 6 — Native application experience**
   - System tray.
   - Settings window.
   - Device management.
   - Display arrangement editor.
   - Startup on login.
   - Logging and diagnostics.

   Deliverable: usable daily-driver application.
7. **Milestone 7 — Stabilization and release**
   - Multi-resolution testing.
   - Wi-Fi interruption testing.
   - Keyboard layout testing.
   - Security testing.
   - Performance profiling.
   - Windows installer and updates.

   Deliverable: distributable Windows application.

I'd estimate approximately 3–5 weeks for a focused MVP if you're developing part-time, with the full polished application taking longer depending on clipboard and Windows compatibility work.

# **14. Important technical risks**

These are the things I'd investigate early rather than discover near release.

| Risk                                     | Priority | Mitigation                                        |
| ---------------------------------------- | -------- | ------------------------------------------------- |
| Low-level hooks miss or delay events     | High     | Dedicated message loop, careful callback handling |
| Stuck Ctrl/Shift keys                    | Critical | Explicit key-state tracking and release           |
| Cursor jumps between resolutions         | High     | Normalized coordinates and geometry mapping       |
| Wi-Fi interruption during remote control | Critical | Automatic local recovery and emergency escape     |
| Large file transfer delays input         | High     | Prioritized bounded queues                        |
| Clipboard synchronization loops          | Medium   | Origin IDs and content hashes                     |
| UAC/elevated application limitations     | High     | Document integrity-level restrictions             |
| Different keyboard layouts               | Medium   | Preserve scan codes and virtual keys              |

One particular implementation detail deserves attention: low-level Windows hooks have execution-time constraints. Their callbacks should do almost no work. Don't serialize messages, write logs, or wait for network operations inside a hook callback. Capture the event, enqueue it, and return immediately.

Also, use a bounded queue with explicit overflow handling. Losing a mouse position is recoverable; losing a key-up event can leave a key stuck.

# **15. What I would build first**

I would deliberately postpone WPF dashboard design, file clipboard integration, and automatic device discovery.

The first proof of concept should have just three things:

## **First working prototype**

01

**Laptop A captures physical input**

02

**Laptop A transmits input to Laptop B**

03

**Laptop B injects the received input**

**Acceptance criteria**

- Typing on Laptop A produces typing on Laptop B.
- Mouse movement on Laptop A moves Laptop B's cursor.
- Mouse clicks and scrolling work.
- Modifier keys work correctly.
- Disconnecting Laptop B doesn't leave Laptop A unusable.

Once this works, the rest of the application has a solid foundation.

## **16. A few architectural decisions I'd lock in**

| Decision            | My recommendation                        |
| ------------------- | ---------------------------------------- |
| Architecture        | Peer-to-peer                             |
| Execution           | One process per interactive Windows user |
| Input transport     | TCP initially                            |
| Input serialization | MessagePack                              |
| Mouse movement      | Coalesced, normalized coordinates        |
| Keyboard            | Ordered key-down/key-up events           |
| Clipboard           | Separate subsystem                       |
| File transfer       | Chunked TCP                              |
| Discovery           | mDNS with fallback                       |
| UI                  | WPF + system tray                        |
| Configuration       | SQLite                                   |
| Security            | Mutual TLS + pairing                     |

One additional recommendation: design the network protocol around future extensibility, even though the first release supports only two laptops. Version the protocol from day one. This will save considerable effort if you eventually want three or more devices.

## **17. Recommended implementation order**

I'd suggest creating the solution in this order:

1. `FlowDesk.Core` — models, events, interfaces and ownership state.
2. `FlowDesk.Windows` — hooks, input injection and display APIs.
3. `FlowDesk.Network` — TCP transport and protocol.
4. `FlowDesk.App` — minimal WPF interface.
5. `FlowDesk.Clipboard` — text and file synchronization.

**Don't start with the UI. Start with the input engine.** That's the technically riskiest component and the one that determines whether the product is viable.

Useful Windows documentation:

- [Low-level keyboard hook](https://learn.microsoft.com/en-us/windows/win32/winmsg/lowlevelkeyboardproc?utm_source=chatgpt.com)
- [Low-level mouse hook](https://learn.microsoft.com/en-us/windows/win32/winmsg/lowlevelmouseproc?utm_source=chatgpt.com)
- [SendInput API](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-sendinput?utm_source=chatgpt.com)
- [Windows Clipboard API](https://learn.microsoft.com/en-us/windows/win32/dataxchg/clipboard?utm_source=chatgpt.com)
- [WPF documentation](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/?utm_source=chatgpt.com)
