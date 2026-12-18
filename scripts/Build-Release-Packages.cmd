@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Build-Release-Packages.ps1"
pause
