#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Restores, builds, and executes all unit and integration tests for Cheriva.
#>
[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
Push-Location $root
try {
    Write-Host "Restoring NuGet packages..." -ForegroundColor Cyan
    dotnet restore Cheriva.sln

    Write-Host "Building solution ($Configuration)..." -ForegroundColor Cyan
    dotnet build Cheriva.sln -c $Configuration --no-restore

    Write-Host "Running tests..." -ForegroundColor Cyan
    dotnet test Cheriva.sln -c $Configuration --no-build --verbosity normal
}
finally {
    Pop-Location
}
