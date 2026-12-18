<#
.SYNOPSIS
    Builds self-contained Windows x64 portable release zips for GitHub Releases:
      - publish/releases/Cheriva-Parent-v<Version>-win-x64.zip
      - publish/releases/Cheriva-Child-v<Version>-win-x64.zip
#>
[CmdletBinding()]
param(
    [string]$Version = "0.1.2"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$stageRoot = Join-Path $repoRoot "publish\stage"
$releaseDir = Join-Path $repoRoot "publish\releases"

if (Test-Path $stageRoot) { Remove-Item $stageRoot -Recurse -Force }
New-Item -ItemType Directory -Path $stageRoot -Force | Out-Null
New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null

$parentStage = Join-Path $stageRoot "Cheriva-Parent"
$childStage = Join-Path $stageRoot "Cheriva-Child"

Write-Host "=== Publishing Cheriva.ParentApp (win-x64 self-contained) ===" -ForegroundColor Cyan
dotnet publish (Join-Path $repoRoot "src\Cheriva.ParentApp\Cheriva.ParentApp.csproj") `
    -c Release -r win-x64 --self-contained true `
    -o (Join-Path $parentStage "ParentApp")

Write-Host "=== Publishing Cheriva.RelayServer (win-x64 self-contained) ===" -ForegroundColor Cyan
dotnet publish (Join-Path $repoRoot "src\Cheriva.RelayServer\Cheriva.RelayServer.csproj") `
    -c Release -r win-x64 --self-contained true `
    -o (Join-Path $parentStage "RelayServer")

Write-Host "=== Publishing Cheriva.ChildAgent (win-x64 self-contained) ===" -ForegroundColor Cyan
dotnet publish (Join-Path $repoRoot "src\Cheriva.ChildAgent\Cheriva.ChildAgent.csproj") `
    -c Release -r win-x64 --self-contained true `
    -o (Join-Path $childStage "ChildAgent")

# Add one-click launchers to Parent portable package
Copy-Item (Join-Path $repoRoot "scripts\Start-ParentHost.ps1") (Join-Path $parentStage "Start-ParentHost.ps1") -Force
@"
@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Start-ParentHost.ps1"
"@ | Set-Content -Path (Join-Path $parentStage "Start-Cheriva-Parent.cmd") -Encoding ASCII

# Add one-click launcher to Child portable package
@"
@echo off
start "" "%~dp0ChildAgent\Cheriva.ChildAgent.exe"
"@ | Set-Content -Path (Join-Path $childStage "Start-Cheriva-Child.cmd") -Encoding ASCII

$parentZip = Join-Path $releaseDir "Cheriva-Parent-v$Version-win-x64.zip"
$childZip = Join-Path $releaseDir "Cheriva-Child-v$Version-win-x64.zip"

if (Test-Path $parentZip) { Remove-Item $parentZip -Force }
if (Test-Path $childZip) { Remove-Item $childZip -Force }

Write-Host "=== Creating Release Archives ===" -ForegroundColor Cyan
Compress-Archive -Path (Join-Path $parentStage "*") -DestinationPath $parentZip -CompressionLevel Optimal
Compress-Archive -Path (Join-Path $childStage "*") -DestinationPath $childZip -CompressionLevel Optimal

Write-Host ""
Write-Host "Release packages created:" -ForegroundColor Green
Write-Host "  $parentZip" -ForegroundColor Yellow
Write-Host "  $childZip" -ForegroundColor Yellow
