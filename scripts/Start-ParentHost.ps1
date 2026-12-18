<#
.SYNOPSIS
    One-click launcher for portable Cheriva Parent package.
    Auto-generates local JWT secret & TLS cert on first run, starts RelayServer,
    optionally starts Cloudflare Quick Tunnel, updates ParentApp config, and launches Cheriva.
#>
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

# 4. Optionally start Cloudflare Quick Tunnel if cloudflared is installed
$httpUrl = "https://localhost:8443"
$wsUrl = "wss://localhost:8443/ws/parent"
$cfProc = $null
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
        Write-Host "  Relay Server URL (copied to clipboard):" -ForegroundColor Green
        Write-Host "  $tunnelUrl" -ForegroundColor Yellow
        Write-Host "  Paste this URL + your pairing code on the child laptop." -ForegroundColor Gray
        Write-Host "============================================================" -ForegroundColor Green
        Write-Host ""
    } else {
        Write-Host "Could not detect tunnel URL yet; falling back to https://localhost:8443" -ForegroundColor Yellow
    }
} else {
    Write-Host "Note: 'cloudflared' not found. Running locally on https://localhost:8443." -ForegroundColor Yellow
    Write-Host "To connect across different Wi-Fi networks, install it once:" -ForegroundColor Gray
    Write-Host "  winget install Cloudflare.cloudflared" -ForegroundColor Gray
}

# 5. Update ParentApp config with the active URL
if (Test-Path $parentConfig) {
    $cfg = Get-Content -Path $parentConfig -Raw | ConvertFrom-Json
    $cfg.ParentApp.RelayHttpBaseUrl = $httpUrl
    $cfg.ParentApp.RelayWebSocketUrl = $wsUrl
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
