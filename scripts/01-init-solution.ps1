#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Generates the Cheriva .NET 8 solution structure, projects, and references.
.DESCRIPTION
    Run with PowerShell 7 (pwsh) from the repository root. Idempotent: creates missing
    directories, solution file, and project references without overwriting existing source code.
#>
[CmdletBinding()]
param(
    [string]$RootPath = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Write-Host "Initializing Cheriva solution at: $RootPath" -ForegroundColor Cyan

$directories = @(
    "config",
    "db",
    "docs",
    "scripts",
    "src/Cheriva.Shared/Models",
    "src/Cheriva.Shared/Protocol",
    "src/Cheriva.Shared/Security",
    "src/Cheriva.RelayServer/Data",
    "src/Cheriva.RelayServer/Security",
    "src/Cheriva.RelayServer/Services",
    "src/Cheriva.ChildAgent/Tray",
    "src/Cheriva.ChildAgent/Data",
    "src/Cheriva.ChildAgent/Monitoring",
    "src/Cheriva.ChildAgent/RemoteAssistance",
    "src/Cheriva.ChildAgent/Networking",
    "src/Cheriva.ParentApp/Services",
    "src/Cheriva.ParentApp/ViewModels",
    "src/Cheriva.ParentApp/Views",
    "tests/Cheriva.Shared.Tests",
    "tests/Cheriva.RelayServer.Tests",
    "tests/Cheriva.ChildAgent.Tests"
)

foreach ($dir in $directories) {
    $fullPath = Join-Path $RootPath $dir
    if (-not (Test-Path $fullPath)) {
        New-Item -ItemType Directory -Path $fullPath -Force | Out-Null
        Write-Verbose "Created directory: $dir"
    }
}

$slnPath = Join-Path $RootPath "Cheriva.sln"
if (-not (Test-Path $slnPath)) {
    Push-Location $RootPath
    try {
        dotnet new sln -n Cheriva --format sln | Out-Null
        Write-Host "Created Cheriva.sln" -ForegroundColor Green
    }
    finally {
        Pop-Location
    }
}

$projects = @(
    "src/Cheriva.Shared/Cheriva.Shared.csproj",
    "src/Cheriva.RelayServer/Cheriva.RelayServer.csproj",
    "src/Cheriva.ChildAgent/Cheriva.ChildAgent.csproj",
    "src/Cheriva.ParentApp/Cheriva.ParentApp.csproj",
    "tests/Cheriva.Shared.Tests/Cheriva.Shared.Tests.csproj",
    "tests/Cheriva.RelayServer.Tests/Cheriva.RelayServer.Tests.csproj",
    "tests/Cheriva.ChildAgent.Tests/Cheriva.ChildAgent.Tests.csproj"
)

Push-Location $RootPath
try {
    foreach ($proj in $projects) {
        if (Test-Path $proj) {
            dotnet sln Cheriva.sln add --in-root $proj | Out-Null
        }
    }
    Write-Host "Solution projects registered." -ForegroundColor Green
}
finally {
    Pop-Location
}
