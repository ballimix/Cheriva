#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Publishes and registers Cheriva.ChildAgent for standard Windows Startup
    and normal Windows Apps & Features (Add/Remove Programs) visibility.
.DESCRIPTION
    Does not hide processes, bypass UAC, or conceal installation.
#>
[CmdletBinding()]
param(
    [string]$InstallDir = "$env:LOCALAPPDATA\Programs\Cheriva\ChildAgent",
    [switch]$Uninstall
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not $IsWindows) {
    throw "This installation script targets Windows 10 and Windows 11."
}

$runKeyPath = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
$uninstallKeyPath = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\CherivaChildAgent"
$appName = "CherivaChildAgent"

if ($Uninstall) {
    Write-Host "Uninstalling Cheriva Child Agent..." -ForegroundColor Yellow
    if (Test-Path $runKeyPath) {
        Remove-ItemProperty -Path $runKeyPath -Name $appName -ErrorAction SilentlyContinue
    }
    if (Test-Path $uninstallKeyPath) {
        Remove-Item -Path $uninstallKeyPath -Recurse -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path $InstallDir) {
        Remove-Item -Path $InstallDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    Write-Host "Uninstalled cleanly." -ForegroundColor Green
    return
}

$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$proj = Join-Path $root "src\Cheriva.ChildAgent\Cheriva.ChildAgent.csproj"

Write-Host "Publishing ChildAgent to $InstallDir..." -ForegroundColor Cyan
dotnet publish $proj -c Release -o $InstallDir --self-contained false

$exePath = Join-Path $InstallDir "Cheriva.ChildAgent.exe"
if (-not (Test-Path $exePath)) {
    throw "Published executable not found at $exePath"
}

# Standard per-user Windows Startup registration
New-Item -Path $runKeyPath -Force | Out-Null
Set-ItemProperty -Path $runKeyPath -Name $appName -Value "`"$exePath`""

# Standard Windows Installed Apps / Add-Remove Programs registration
New-Item -Path $uninstallKeyPath -Force | Out-Null
Set-ItemProperty -Path $uninstallKeyPath -Name "DisplayName" -Value "Cheriva Child Agent"
Set-ItemProperty -Path $uninstallKeyPath -Name "Publisher" -Value "Cheriva"
Set-ItemProperty -Path $uninstallKeyPath -Name "DisplayVersion" -Value "1.0.0"
Set-ItemProperty -Path $uninstallKeyPath -Name "InstallLocation" -Value $InstallDir
Set-ItemProperty -Path $uninstallKeyPath -Name "UninstallString" -Value "pwsh -ExecutionPolicy Bypass -File `"$PSCommandPath`" -Uninstall"
Set-ItemProperty -Path $uninstallKeyPath -Name "NoModify" -Value 1 -Type DWord
Set-ItemProperty -Path $uninstallKeyPath -Name "NoRepair" -Value 1 -Type DWord

Write-Host "Installed and registered in Windows Startup & Installed Apps." -ForegroundColor Green
Write-Host "Start now by running: `"$exePath`"" -ForegroundColor Cyan
