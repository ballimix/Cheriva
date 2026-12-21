<#
.SYNOPSIS
    One-click launcher for portable Cheriva Parent package.
    Auto-generates local JWT secret & TLS cert on first run, lets the parent choose
    Local Only (no tunnel) or Remote Tunnel (Cloudflare Quick Tunnel), updates
    ParentApp config, and launches Cheriva.
#>
[CmdletBinding()]
param(
    [ValidateSet("Prompt", "Local", "Tunnel")]
    [string]$Mode = "Prompt"
)

$ErrorActionPreference = 'Stop'

$baseDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$relayExe = Join-Path $baseDir "RelayServer\Cheriva.RelayServer.exe"
$parentExe = Join-Path $baseDir "ParentApp\Cheriva.exe"
$parentConfig = Join-Path $baseDir "ParentApp\parent.appsettings.json"

if (-not (Test-Path $relayExe) -or -not (Test-Path $parentExe)) {
    Write-Host "ERROR: RelayServer or ParentApp binaries not found next to this script." -ForegroundColor Red
    Read-Host "Press Enter to exit"
    exit 1
}

# 0. Ask Parent whether to run Locally or with Cloudflare Tunnel
if ($Mode -eq "Prompt") {
    Write-Host ""
    Write-Host "============================================================" -ForegroundColor Cyan
    Write-Host "  Cheriva Parent Host - Choose Connection Mode" -ForegroundColor Cyan
    Write-Host "============================================================" -ForegroundColor Cyan
    Write-Host "  [1] Local Only (no tunnel - same PC or same Wi-Fi/LAN)" -ForegroundColor White
    Write-Host "  [2] Use Tunnel (Cloudflare Tunnel - across different networks)" -ForegroundColor White
    Write-Host "============================================================" -ForegroundColor Cyan
    while ($true) {
        $choice = (Read-Host "Enter 1 or 2").Trim()
        if ($choice -eq "1") {
            $Mode = "Local"
            break
        } elseif ($choice -eq "2") {
            $Mode = "Tunnel"
            break
        } else {
            Write-Host "Please enter 1 (Local Only) or 2 (Use Tunnel)." -ForegroundColor Yellow
        }
    }
    Write-Host ""
}

$dataDir = Join-Path $env:LOCALAPPDATA "Cheriva\RelayServer"
New-Item -ItemType Directory -Path $dataDir -Force | Out-Null

# 1. Persistent per-PC random 32-byte Base64 JWT signing key
$secretFile = Join-Path $dataDir "jwt.secret"
if (Test-Path $secretFile) {
    $jwtKey = (Get-Content -Path $secretFile -Raw).Trim()
} else {
    $bytes = New-Object byte[] 32
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $rng.GetBytes($bytes)
    $rng.Dispose()
    $jwtKey = [Convert]::ToBase64String($bytes)
    Set-Content -Path $secretFile -Value $jwtKey -NoNewline -Encoding ASCII
    Write-Host "Generated new local JWT signing key." -ForegroundColor Green
}

# 2. Local self-signed TLS certificate for RelayServer (first run only)
$certPath = Join-Path $dataDir "relay-local.pfx"
$certPwd = "CherivaLocalCert!2026"
if (-not (Test-Path $certPath)) {
    Write-Host "Generating local TLS certificate (first run only)..." -ForegroundColor Cyan
    $cert = New-SelfSignedCertificate `
        -DnsName "localhost", "127.0.0.1" `
        -CertStoreLocation "Cert:\CurrentUser\My" `
        -KeyAlgorithm ECDSA_nistP256 `
        -HashAlgorithm SHA256 `
        -NotAfter (Get-Date).AddYears(3) `
        -FriendlyName "Cheriva Relay Local TLS"
    $securePwd = ConvertTo-SecureString -String $certPwd -Force -AsPlainText
    Export-PfxCertificate -Cert $cert -FilePath $certPath -Password $securePwd | Out-Null
    Write-Host "Created local TLS certificate." -ForegroundColor Green
}

# 3. Start RelayServer
$env:Relay__JwtSigningKeyBase64 = $jwtKey
$env:Relay__CertificatePath = $certPath
$env:Relay__CertificatePassword = $certPwd

Write-Host "Starting Cheriva RelayServer on https://0.0.0.0:8443 ..." -ForegroundColor Cyan
$relayProc = Start-Process -FilePath $relayExe `
    -ArgumentList '--urls', 'https://0.0.0.0:8443' `
    -WorkingDirectory (Join-Path $baseDir "RelayServer") `
    -PassThru -WindowStyle Minimized

Start-Sleep -Seconds 2

# 4. Configure Local Only or Cloudflare Quick Tunnel
$httpUrl = "https://localhost:8443"
$wsUrl = "wss://localhost:8443/ws/parent"
$cfProc = $null

if ($Mode -eq "Tunnel") {
    $cfCmd = Get-Command cloudflared -ErrorAction SilentlyContinue
    if ($cfCmd) {
        $cfLog = Join-Path $dataDir "cloudflared.log"
        if (Test-Path $cfLog) { Remove-Item $cfLog -Force -ErrorAction SilentlyContinue }

        Write-Host "Starting Cloudflare Tunnel for cross-network access..." -ForegroundColor Cyan
        $cfProc = Start-Process -FilePath $cfCmd.Source `
            -ArgumentList 'tunnel', '--url', 'https://localhost:8443', '--no-tls-verify', '--logfile', $cfLog `
            -PassThru -WindowStyle Minimized

        $tunnelUrl = $null
        for ($i = 0; $i -lt 30; $i++) {
            Start-Sleep -Milliseconds 500
            if (Test-Path $cfLog) {
                $logText = Get-Content -Path $cfLog -Raw -ErrorAction SilentlyContinue
                if ($logText -match 'https://[a-z0-9-]+\.trycloudflare\.com') {
                    $tunnelUrl = $Matches[0]
                    break
                }
            }
        }

        if ($tunnelUrl) {
            $httpUrl = $tunnelUrl
            $wsUrl = ($tunnelUrl -replace '^https://', 'wss://') + "/ws/parent"
            try { Set-Clipboard -Value $tunnelUrl } catch { }
            Write-Host ""
            Write-Host "============================================================" -ForegroundColor Green
            Write-Host "  Relay Server Tunnel URL (copied to clipboard):" -ForegroundColor Green
            Write-Host "  $tunnelUrl" -ForegroundColor Yellow
            Write-Host "  Paste this URL + your pairing code on the child laptop." -ForegroundColor Gray
            Write-Host "============================================================" -ForegroundColor Green
            Write-Host ""
        } else {
            Write-Host "Could not detect tunnel URL yet; falling back to local mode (https://localhost:8443)." -ForegroundColor Yellow
        }
    } else {
        Write-Host "Note: 'cloudflared' is not installed. Falling back to local mode (https://localhost:8443)." -ForegroundColor Yellow
        Write-Host "To use Cloudflare Tunnel across different networks, install it once:" -ForegroundColor Gray
        Write-Host "  winget install Cloudflare.cloudflared" -ForegroundColor Gray
    }
} else {
    $lanIp = $null
    try {
        $lanIp = (Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
            Where-Object { $_.IPAddress -notlike '127.*' -and $_.IPAddress -notlike '169.254.*' -and $_.PrefixOrigin -ne 'WellKnown' } |
            Select-Object -First 1 -ExpandProperty IPAddress)
    } catch { }

    Write-Host ""
    Write-Host "============================================================" -ForegroundColor Green
    Write-Host "  Running in Local Mode (no tunnel)" -ForegroundColor Green
    Write-Host "  Same PC URL:   https://localhost:8443" -ForegroundColor Yellow
    if ($lanIp) {
        $lanUrl = "https://${lanIp}:8443"
        try { Set-Clipboard -Value $lanUrl } catch { }
        Write-Host "  Same Wi-Fi URL: $lanUrl  (copied to clipboard)" -ForegroundColor Yellow
    }
    Write-Host "============================================================" -ForegroundColor Green
    Write-Host ""
}

# 5. Update ParentApp config with the active URL and local cert pin (when local)
$pinnedThumb = ""
if ($httpUrl -eq "https://localhost:8443" -and (Test-Path $certPath)) {
    try {
        $loadedCert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($certPath, $certPwd)
        $pinnedThumb = $loadedCert.GetCertHashString([System.Security.Cryptography.HashAlgorithmName]::SHA256)
        $loadedCert.Dispose()
    } catch { }
}

if (Test-Path $parentConfig) {
    $cfg = Get-Content -Path $parentConfig -Raw | ConvertFrom-Json
    $cfg.ParentApp.RelayHttpBaseUrl = $httpUrl
    $cfg.ParentApp.RelayWebSocketUrl = $wsUrl
    $cfg.ParentApp.PinnedCertThumbprint = $pinnedThumb
    $cfg | ConvertTo-Json -Depth 5 | Set-Content -Path $parentConfig -Encoding UTF8
}

# 6. Launch ParentApp and wait until closed
Write-Host "Launching Cheriva Parent App... (Keep this window open while hosting)" -ForegroundColor Cyan
$parentProc = Start-Process -FilePath $parentExe `
    -WorkingDirectory (Join-Path $baseDir "ParentApp") `
    -PassThru

$parentProc.WaitForExit()

# 7. Clean shutdown when ParentApp closes
Write-Host "Shutting down RelayServer and tunnel..." -ForegroundColor Gray
if ($cfProc -and -not $cfProc.HasExited) { Stop-Process -Id $cfProc.Id -Force -ErrorAction SilentlyContinue }
if ($relayProc -and -not $relayProc.HasExited) { Stop-Process -Id $relayProc.Id -Force -ErrorAction SilentlyContinue }
