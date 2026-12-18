@echo off
cd /d "%~dp0.."
dotnet publish src/Cheriva.ChildAgent/Cheriva.ChildAgent.csproj -c Release -r win-x64 --self-contained true -o ChildAgent-Portable
echo.
echo Done! Copy the ChildAgent-Portable folder to the child laptop.
pause
