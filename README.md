# Cheriva

A Windows 10/11 parental monitoring and remote technical assistance system built with **C# / .NET 8**, **WPF**, **WinForms**, **ASP.NET Core 8 WebSockets (TLS)**, and **SQLite**.

As children’s activity in the digital world increases day by day, parents’ responsibility toward them is becoming increasingly important. With this app, which runs lightly in the background while the child uses the computer, I aimed to make it easier for parents to monitor their children.

<hr/>

<p align="center">
  <a href="https://github.com/ballimix/Cheriva/releases/latest/download/Cheriva-Parent-v0.1.4-win-x64.zip">
    <img src="https://img.shields.io/badge/Download_for_Parent-Windows_x64-7C3AED?style=for-the-badge&logo=windows&logoColor=white" alt="Download Cheriva Parent App" />
  </a>
</p>
<p align="center">
  <a href="https://github.com/ballimix/Cheriva/releases/latest/download/Cheriva-Child-v0.1.4-win-x64.zip">
    <img src="https://img.shields.io/badge/Download_for_Child-Windows_x64-7C3AED?style=for-the-badge&logo=windows&logoColor=white" alt="Download Cheriva Child Agent" />
  </a>
</p>

## Screenshots

**Child Agent:** </p>
<img src="docs/screenshots/screenshot_1.PNG" alt="Child Agent Setup" width="700" />

**Pairing Child Device form Parent App:** </p>
<img src="docs/screenshots/screenshot_0.PNG" alt="Add Child Device" /> 

**Parent App Settings:** </p>
<img src="docs/screenshots/screenshot_2.PNG" alt="Parent Dashboard & Settings" /> 

## Download & Run (No SDK / No Commands)

Download the latest pre-built Windows x64 packages from the **[Releases](https://github.com/ballimix/Cheriva/releases)** page:

1. **On the Parent PC**:
   - Download and unzip `Cheriva-Parent-v0.1.3-win-x64.zip`.
   - Run **`Start-Cheriva-Parent.cmd`**.
   - Choose **`[1] Local Only`** (same PC or same Wi-Fi/LAN, no tunnel) or **`[2] Use Tunnel`** (Cloudflare Tunnel for different networks).
   - On first run it automatically creates a private local signing key and TLS certificate, starts `RelayServer`, copies the active server URL to your clipboard, and opens the **Cheriva** Parent App.
   - Sign up / sign in and click **+** to generate a pairing code, which is valid for 10 minutes.
2. **On the Child PC**:
   - Download and unzip `Cheriva-Child-v0.1.3-win-x64.zip`.
   - Run **`Start-Cheriva-Child.cmd`**.
   - Paste the Relay Server URL (e.g. `https://localhost:8443` or `https://...trycloudflare.com`) and the 5 character pairing code into the setup window.

> **Tip for different Wi-Fi networks:** Install `cloudflared` once on the parent PC (`winget install Cloudflare.cloudflared`) so choosing option `2` in `Start-Cheriva-Parent.cmd` creates a tunnel across networks.

## Features (v0.1.4)

- **Works anywhere**: Connect on the same WiFi or across different networks with built in tunneling, with no router setup needed.
- **Multiple devices**: Easily pair multiple child PCs and remove old devices
- **Live screen view, audio & remote control**: Watch your child's screen in real time, hear their PC audio, pause or freeze the stream when needed, or unlock full remote control to help directly. FPS and image quality is customizable in `child.appsettings.json`.
- **Two way voice**: Talk to your child or listen to their microphone with echo prevention and customizable volume boost (up to 1000%).
- **Live webcam view**: Open your child's webcam in a standalone window or a movable, resizable popup right inside the stream.
- **Instant parent and child chat**: Send quick messages back and forth directly between the Parent App and your child's desktop.
- **Connection status**: Get notified the moment your child's PC comes online and check live connection strength at a glance.
- **Weekly activity & PC history**: See which apps were used and for how long over the past 7 days with simple charts, plus PC startup and shutdown history.
- **Quiet background startup**: The Child Agent runs cleanly in the Windows system tray and starts automatically with Windows.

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

To build selfcontained portable release zips locally, run `scripts\Build-Release-Packages.cmd` (or push a `v*` tag to trigger the automatic GitHub Actions release workflow).

## Security & Privacy Notes

- **Before deploying a standalone Relay Server publicly**, replace `Relay:JwtSigningKeyBase64` in `config/relay.appsettings.json` with a strong random 32-byte Base64 secret and use a valid TLS certificate. (The portable launcher generates and stores a private local key automatically.)
- Interactive remote control, child camera, and child microphone sessions require explicit user consent on the child machine and are automatically revoked when the Windows session locks.
- Credentials stored on the child machine are protected using Windows DPAPI (`DataProtectionScope.CurrentUser`).

See [`docs/setup-and-deployment.md`](docs/setup-and-deployment.md) for cross network deployment (including Named Cloudflare Tunnel and reverse proxy notes).

## License

Licensed under the [MIT License](LICENSE).
