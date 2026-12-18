# Setup, Security & Cross-Network Deployment Guide

## 1. Cross-Network Connectivity (Different Networks)

Because both `Cheriva.ParentApp` and `Cheriva.ChildAgent` open **outbound** `wss://` connections to `Cheriva.RelayServer`, neither the parent's nor the child's home router needs port forwarding or static IPs.

### Option A: Cloud VPS / Reverse Proxy (Recommended for Production)
- Host `Cheriva.RelayServer` on a VPS behind Caddy or Nginx with a valid Let's Encrypt TLS certificate.
- Update `RelayWebSocketUrl` and `RelayHttpBaseUrl` in `config/child.appsettings.json` and `config/parent.appsettings.json` to your public `wss://` and `https://` URLs.

### Option B: Cloudflare Tunnel (Self-Hosting from a Windows PC)
- **Quick testing only:**
  ```powershell
  cloudflared tunnel --url https://localhost:8443 --no-tls-verify
  ```
  Quick Tunnels (`*.trycloudflare.com`) are temporary and expire if the connection drops or the host PC sleeps.
- **Permanent setup:** Create a free **Named Cloudflare Tunnel** in the Cloudflare Zero Trust dashboard mapped to `https://localhost:8443` (with `noTLSVerify` enabled if using the dev cert). A named tunnel keeps a permanent hostname and reconnects automatically after reboots or network interruptions.
- Disable automatic sleep on the Windows PC hosting `Cheriva.RelayServer`.

## 2. Production Secrets & Certificates

- Generate a strong 32-byte Base64 signing key and set `Relay:JwtSigningKeyBase64` in `config/relay.appsettings.json`:
  ```powershell
  [Convert]::ToBase64String((1..32 | ForEach-Object { Get-Random -Minimum 0 -Maximum 256 }))
  ```
- Never commit `certs/`, `*.pfx`, `*.db`, or production `appsettings.json` secrets to version control.

## 3. Security & OS Integrity Guarantees

- **State A (Windows Session Locked):** `SessionLockWatcher` listens for `WTS_SESSION_LOCK`. Both `Cheriva.ChildAgent` (`AssistanceCoordinator`) and `Cheriva.RelayServer` (`RelayRouter`) immediately reject `Interactive` assistance requests and drop binary `InputEvent` frames while locked. Active interactive control, camera, and microphone sessions are automatically stopped on lock.
- **State B (Windows Session Unlocked):** Interactive keyboard/mouse control (`SendInput`) is only permitted while the Windows session is unlocked; camera viewing and child microphone listening require explicit approval via visible consent dialogs (`CameraConsentDialog`, `MicConsentDialog`). Either party can terminate a session at any time.
- **7-Day Rolling Retention:** `ChildDatabase.PurgeExpiredRecordsAsync(7)` runs on startup and every 6 hours to delete `AppUsageRecords` and `PowerEvents` older than 7 days.
- **DPAPI Credential Protection:** Device keys and tokens on the child machine are encrypted at rest via `ProtectedData.Protect(..., DataProtectionScope.CurrentUser)`.
- **Transparent Installation:** `04-install-child-agent.ps1` uses standard `HKCU\...\Run` and `HKCU\...\Uninstall` registry keys so the agent appears normally in Task Manager and Windows Installed Apps.
