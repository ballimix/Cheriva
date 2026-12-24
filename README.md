# Cheriva

A Windows 10/11 parental monitoring and consent-based remote technical assistance system built with **C# / .NET 8**, **WPF**, **WinForms**, **ASP.NET Core 8 WebSockets (TLS)**, and **SQLite**.

## Screenshots

<img src="docs/screenshots/screenshot_1.PNG" alt="Child Agent Setup" width="700" />

| Pair Child Device | Parent Dashboard & Settings |
| :---: | :---: |
| <img src="docs/screenshots/screenshot_0.PNG" alt="Add Child Device" /> | <img src="docs/screenshots/screenshot_2.PNG" alt="Parent Dashboard & Settings" /> |

## Download & Run (No SDK / No Commands)

Download the latest pre-built Windows x64 packages from the **[Releases](https://github.com/ballimix/Cheriva/releases)** page:

1. **On the Parent PC**:
   - Download and unzip `Cheriva-Parent-v0.1.3-win-x64.zip`.
   - Double-click **`Start-Cheriva-Parent.cmd`**.
   - Choose **`[1] Local Only`** (same PC or same Wi-Fi/LAN, no tunnel) or **`[2] Use Tunnel`** (Cloudflare Tunnel for different networks).
   - On first run it automatically creates a private local signing key and TLS certificate, starts `RelayServer`, copies the active server URL to your clipboard, and opens the **Cheriva** Parent App.
   - Sign up / sign in and click **+** to generate a 10-minute pairing code.
2. **On the Child PC**:
   - Download and unzip `Cheriva-Child-v0.1.3-win-x64.zip`.
   - Double-click **`Start-Cheriva-Child.cmd`**.
   - Paste the Relay Server URL (e.g. `https://localhost:8443` or `https://...trycloudflare.com`) and the 8-character pairing code into the setup window.

> **Tip for different Wi-Fi networks:** Install `cloudflared` once on the parent PC (`winget install Cloudflare.cloudflared`) so choosing option `2` in `Start-Cheriva-Parent.cmd` creates a tunnel across networks.

## Features (v0.1.3)

- **Flexible Local or Cross-Network Hosting**: Run locally on your own PC/Wi-Fi with zero tunneling, or choose Cloudflare Tunnel when connecting across different networks.
- **Live Screen Viewing & Remote Assistance**:
  - 10-second live screen preview thumbnail on the dashboard.
  - Low-latency adaptive screen streaming with latest-frame-wins flow control.
  - Starts in **View Mode**; press **F3** (or click the lock button) for interactive keyboard/mouse control.
  - **Camera Window**: open camera windows remain layered above the live stream even in fullscreen.
  - Desktop audio streaming mute/unmute toggle with an inline volume slider and dynamic volume icons (`mute`, low `<50%`, full `>=50%`).
- **Parent-Controlled Audio & Connection Quality**:
  - Real time parent/child text chat and live **connection strength bars** for all online devices (including the parent).
  - Voice amplification (**Talk to child**) and child microphone amplification (**Listen to mic**) sliders starting at normal 100% level and boosting up to 400% with zero action needed on the child PC.
  - Optional **"Send notification when the child is online"** popup alert in Settings.
  - Right click any child in the dropdown selector to unpair/remove the device with confirmation.
  - Consent gated child microphone and webcam sessions automatically stop when Windows locks.
- **Activity & Power History**:
  - Foreground application usage tracking with 7-day rolling SQLite retention and LiveCharts2 visualizations.
  - Chronological startup, shutdown, and unexpected-interruption history.
  - Security audit log viewer.

## Architecture

1. **`src/Cheriva.Shared`** — Shared models, JSON control envelope (`WireEnvelope`), 25-byte binary frame codec (`BinaryFrameCodec`), PBKDF2/ECDSA P-256 helpers, and RBAC roles.
2. **`src/Cheriva.RelayServer`** — ASP.NET Core 8 WebSocket & REST relay broker handling parent accounts, single-use pairing codes, role-scoped JWTs, presence/latency tracking, device management, and audit logs.
3. **`src/Cheriva.ChildAgent`** — Lightweight Windows tray agent (`NotifyIcon`) with activity/power logging, OS lock-state watcher (`WTSRegisterSessionNotification`), screen/audio/camera/mic capture, and explicit consent dialogs.
4. **`src/Cheriva.ParentApp`** — WPF parent desktop console with device pairing/removal, live connection strength, online notifications, chat, voice/mic amplification, activity/audit logs, remote viewer, and always-on-top camera viewer.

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
