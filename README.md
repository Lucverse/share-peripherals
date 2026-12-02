# FlowDesk — Native Windows Peripheral & Clipboard Sharing

A peer-to-peer Windows 10/11 application for sharing keyboard, mouse, and clipboard (text, PNG images, and files) seamlessly between two laptops over Wi-Fi/LAN.

## Key Capabilities & Engineering Improvements
- **Smooth Relative Mouse Engine (`WM_INPUT` + `WH_MOUSE_LL`)**: Uses low-level hooks for suppression/edge detection and Raw Input (`WM_INPUT`) for relative mouse deltas, preventing screen-edge clamping and preserving native cursor acceleration across mixed resolutions and DPIs.
- **Per-Monitor DPI v2 + Safe Cursor Parking**: Configured with `PerMonitorV2` in `app.manifest` and hides the local cursor during remote control using a 1×1 layered transparent `CursorParkWindow` (no `SetSystemCursor` risk).
- **Zero-Lag Edge Switching**: Uses outward push-resistance (`EdgePushThresholdPx`), corner dead-zones (`CornerDeadZonePx`), drag protection, and optimistic epoch-fenced handoffs (`OwnershipStateMachine`).
- **Dual-Channel TLS 1.3 Transport**: Mutual ECDSA P-256 certificate authentication with 6-digit pairing verification and DPAPI storage; separates real-time input (`NoDelay = true` + mouse delta coalescing) from bulk clipboard/file transfers.
- **Clipboard & File Sync**: Supports text, PNG screenshots, and chunked SHA-256-verified file transfers saved to `%UserProfile%\Downloads\FlowDesk Received` and automatically placed onto the peer's `CF_HDROP` clipboard for `Ctrl+V`.
- **Safety Guarantees**: Emergency local escape shortcut (`Ctrl + Alt + Shift + F12`), stuck-key/button release (`KeyStateTracker`), power/lock-screen listeners, and optional physical input reclaim on the target laptop.

## Build & Run
```powershell
# Ensure .NET 10 SDK is on PATH (installed in %LocalAppData%\Microsoft\dotnet if installed per-user)
$env:PATH = "$env:LOCALAPPDATA\Microsoft\dotnet;$env:PATH"

dotnet build FlowDesk.slnx -c Release
dotnet test FlowDesk.slnx -c Release
dotnet run --project src\FlowDesk.App\FlowDesk.App.csproj -c Release
```

## Notes for Two-Laptop Testing
1. Run `FlowDesk.exe` on both laptops on the same private Wi-Fi/LAN.
2. Allow Windows Firewall prompt on Private networks (TCP ports `48750`, `48751` and UDP `48752`).
3. If your router blocks multicast, enter the peer laptop's IP address in **Devices → Manual IP Fallback**.
4. To control elevated (Admin) windows such as Task Manager on the remote laptop, run FlowDesk elevated (or via a highest-privilege Task Scheduler logon task).
