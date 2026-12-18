# Cheriva

A Windows 10/11 parental monitoring and consent-based remote technical assistance system built with **C# / .NET 8**, **WPF**, **WinForms**, **ASP.NET Core 8 WebSockets (TLS)**, and **SQLite**.

## Download & Run (No SDK / No Commands)

Download the latest pre-built Windows x64 packages from the **[Releases](https://github.com/ballimix/Cheriva/releases)** page:

1. **On the Parent PC**:
   - Download and unzip `Cheriva-Parent-v0.1.2-win-x64.zip`.
   - Double-click **`Start-Cheriva-Parent.cmd`**.
   - On first run it automatically creates a private local signing key and TLS certificate, starts `RelayServer`, starts a Cloudflare Tunnel (if `cloudflared` is installed) and copies the server URL to your clipboard, then opens the **Cheriva** Parent App.
   - Sign up / sign in and click **+** to generate a 10-minute pairing code.
2. **On the Child PC**:
   - Download and unzip `Cheriva-Child-v0.1.2-win-x64.zip`.
   - Double-click **`Start-Cheriva-Child.cmd`**.
   - Paste the Relay Server URL and the 8-character pairing code into the setup window.

> **Tip for different Wi-Fi networks:** Install `cloudflared` once on the parent PC (`winget install Cloudflare.cloudflared`) so `Start-Cheriva-Parent.cmd` automatically creates a tunnel across networks.

## Features (v0.1.2)

- **Cross-Network Relay Architecture**: Both Parent App and Child Agent connect outbound over WSS to `Cheriva.RelayServer`, requiring no router port forwarding.
- **Live Screen Viewing & Remote Assistance**:
  - 10-second live screen preview thumbnail on the dashboard.
  - Low-latency adaptive screen streaming with latest-frame-wins flow control.
  - Starts in **View-Only (Locked)** mode; press **F3** (or click the lock button) to request interactive keyboard/mouse control after explicit child consent.
  - Press **Alt+Enter** for edge-to-edge full-screen viewing.
  - Optional desktop audio streaming toggle (WASAPI loopback via NAudio).
- **Consent-Gated Communication**:
  - Real-time parent/child text chat.
  - Parent-to-child voice (**Talk to child**).
  - Consent-gated child microphone (**Listen to mic**) and child webcam (**Access camera** / Picture-in-Picture in viewer), each requiring explicit **Accept / Decline** confirmation on the child PC and automatically stopping when Windows locks.
- **Activity & Power History**:
  - Foreground application usage tracking with 7-day rolling SQLite retention and LiveCharts2 visualizations.
  - Chronological startup, shutdown, and unexpected-interruption history.
  - Security audit log viewer.

## Architecture

1. **`src/Cheriva.Shared`** — Shared models, JSON control envelope (`WireEnvelope`), 25-byte binary frame codec (`BinaryFrameCodec`), PBKDF2/ECDSA P-256 helpers, and RBAC roles.
2. **`src/Cheriva.RelayServer`** — ASP.NET Core 8 WebSocket & REST relay broker handling parent accounts, single-use pairing codes, role-scoped JWTs, presence tracking, and audit logs.
3. **`src/Cheriva.ChildAgent`** — Lightweight Windows tray agent (`NotifyIcon`) with activity/power logging, OS lock-state watcher (`WTSRegisterSessionNotification`), screen/audio/camera/mic capture, and explicit consent dialogs.
4. **`src/Cheriva.ParentApp`** — WPF parent desktop console with device pairing, real-time status, chat, activity/audit logs, remote viewer, and camera viewer.

## Building from Source (Developers)

Prerequisites: [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) and [PowerShell 7 (`pwsh`)](https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-windows).

```powershell
pwsh ./scripts/01-init-solution.ps1
pwsh ./scripts/02-generate-dev-certs.ps1
dotnet restore Cheriva.sln
dotnet build Cheriva.sln -c Release --no-restore
```

To build self-contained portable release zips locally, double-click `scripts\Build-Release-Packages.cmd` (or push a `v*` tag to trigger the automatic GitHub Actions release workflow).

## Security & Privacy Notes

- **Before deploying a standalone Relay Server publicly**, replace `Relay:JwtSigningKeyBase64` in `config/relay.appsettings.json` with a strong random 32-byte Base64 secret and use a valid TLS certificate. (The portable launcher generates and stores a private local key automatically.)
- Interactive remote control, child camera, and child microphone sessions require explicit user consent on the child machine and are automatically revoked when the Windows session locks.
- Credentials stored on the child machine are protected using Windows DPAPI (`DataProtectionScope.CurrentUser`).

See [`docs/setup-and-deployment.md`](docs/setup-and-deployment.md) for cross-network deployment (including Named Cloudflare Tunnel and reverse proxy notes).

## License

Licensed under the [MIT License](LICENSE).
