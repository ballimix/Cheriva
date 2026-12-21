# Changelog

## 0.1.3
- **Maximize vs Fullscreen:** Separated maximizing of window (which keeps navigation buttons and Windows taskbar visible) with Alt+Enter in RemoteViewerWindow which hides chrome and taskbar.
- **Camera Always Above Stream:** Set CameraViewerWindow to top most, and kept it layered over RemoteViewerWindow even while streaming in full screen.
- **Child Online Notification**: Added "Send notification when the child is online" in Settings, and added Cheriva style pop up notification (OnlineNotificationWindow) when child comes online.
- **Live Connection Strength**: Added real time RTT heartbeat card on parent app with 4 bar signal strength for currently online children and parent.
- **Parent-Side Voice & Mic Amplification**: Added sliders for gain between 100% and 400% below the 'Talk to child' and 'Listen to mic' controls with soft-limited PCM16 amplification. No changes on the child's side.
- **Stream Volume Slider**: Added sliding scale for volume in RemoteViewerWindow with icons mute.png for mute, sound1.png for volume under 50%, and sound2.png for volume 50% or higher.
- **Child Removal**: Added pop up window to confirm unpairing/deletion of the device on right click on the child in selector drop down (DELETE /api/devices/{deviceId}).
- **Child Setup URL Hint**: Changed default Relay URL to https://localhost:8443 with a more explanatory example hint (e.g. https://localhost:8443 or [https://...trycloudflare.com](https://...trycloudflare.com)).
- **Local vs. Tunnel Launcher**: Added the options [1] Local Only (runs without a tunnel) and [2] Use Tunnel (runs with a Cloudflare Tunnel) to Start-ParentHost.ps1 (Start-Cheriva-Parent.cmd).
