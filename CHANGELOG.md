## [0.1.4] - 2026-12-28
### Added
- **Voice echo suppression**: Automatically suppresses acoustic echo on Parent App so parents no longer hear their own voice back.
- **Movable & resizable PiP camera**: The PiP child camera overlay inside the live stream window can now be dragged anywhere inside the viewer and resized.
- **Stream Pause / Resume button**: Added a Pause/Resume button in the right corner of the stream window toolbar to freeze the live video frame and pause stream audio without ending the session.
- **Configurable mic amplification ceiling (100%–1000%)**: Added a **Max Mic Amplification** dropdown in Settings (`100%` to `1000%`) that adjusts the upper range of both the `Talk to child` and `Listen to mic` sliders with smooth soft-limiting.
- **Copying pair code**: Clicking the generated pairing code in the Add Child modal copies it directly to the Windows clipboard with inline confirmation.
- **Automatic ChildAgent credential reset on updates & 401**: `credentials.dpapi` now tracks the agent version and automatically clears stale credentials on version upgrades or HTTP `401 Unauthorized` responses, plus a **Reset Pairing / Change Server...** option in the Child Agent tray menu.

# Changelog

## 0.1.3
- **Camera Always Above Stream**: Made `CameraViewerWindow` topmost and ensured it stays layered above `RemoteViewerWindow` even during fullscreen streaming.
- **Child Online Notification**: Added `"Send notification when the child is online"` toggle in Settings and a popup notification (`OnlineNotificationWindow`) when a child comes online.
- **Live Connection Strength**: Added a realtime RTT heartbeat indicator card in the Parent App showing signal strength for all online children and the parent.
- **Voice & Mic Amplification**: Added 100%–400% gain sliders below **Talk to child** and **Listen to mic**.
- **Stream Volume Slider**: Added an inline stream volume slider next to the mute button in `RemoteViewerWindow`.
- **Child Removal**: Right clicking a child in the selector dropdown opens a confirmation popup and unpairs/deletes the device via `DELETE /api/devices/{deviceId}`.
- **Child Setup URL Hint**: Kept `https://localhost:8443` as the default Relay URL with a clearer example hint (`e.g. https://localhost:8443 or https://...trycloudflare.com`).
- **Local vs. Tunnel Launcher**: Updated `Start-ParentHost.ps1` (`Start-Cheriva-Parent.cmd`) to let parents choose between `[1] Local Only` (no tunnel) and `[2] Use Tunnel` (Cloudflare Tunnel).