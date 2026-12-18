#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Generates a self-signed TLS 1.3 development certificate for the Relay Server.
#>
[CmdletBinding()]
param(
    [string]$OutputDir = (Join-Path (Resolve-Path (Join-Path $PSScriptRoot "..")).Path "certs"),
    [string]$DnsName = "localhost",
    [string]$Password = "DevRelayCert!2026"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Test-Path $OutputDir)) {
    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
}

$pfxPath = Join-Path $OutputDir "relay-dev.pfx"

if ($IsWindows) {
    $cert = New-SelfSignedCertificate `
        -DnsName $DnsName, "127.0.0.1" `
        -CertStoreLocation "Cert:\CurrentUser\My" `
        -KeyAlgorithm ECDSA_nistP256 `
        -HashAlgorithm SHA256 `
        -NotAfter (Get-Date).AddYears(2) `
        -FriendlyName "Cheriva Relay Dev TLS"

    $securePwd = ConvertTo-SecureString -String $Password -Force -AsPlainText
    Export-PfxCertificate -Cert $cert -FilePath $pfxPath -Password $securePwd | Out-Null

    Write-Host "Exported PFX: $pfxPath" -ForegroundColor Green
    Write-Host "Thumbprint  : $($cert.Thumbprint)" -ForegroundColor Yellow
    Write-Host "Set Relay:CertificatePath and Relay:PinnedCertThumbprint in appsettings.json if pinning." -ForegroundColor Cyan
}
else {
    $keyPath = Join-Path $OutputDir "relay-dev.key"
    $crtPath = Join-Path $OutputDir "relay-dev.crt"
    openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 `
        -keyout $keyPath -out $crtPath -days 730 -nodes `
        -subj "/CN=$DnsName" -addext "subjectAltName=DNS:$DnsName,IP:127.0.0.1"
    openssl pkcs12 -export -out $pfxPath -inkey $keyPath -in $crtPath -passout "pass:$Password"
    $thumbprint = (openssl x509 -in $crtPath -noout -fingerprint -sha256).Split('=')[1].Replace(':', '')
    Write-Host "Exported PFX: $pfxPath" -ForegroundColor Green
    Write-Host "SHA-256     : $thumbprint" -ForegroundColor Yellow
}
