@echo off
cd /d "%~dp0"

where dotnet >nul 2>nul
if errorlevel 1 (
  echo .NET SDK not found. Install it first:
  echo     winget install Microsoft.DotNet.SDK.10
  pause
  exit /b 1
)

dotnet publish src\AlbumArtWidget.csproj -c Release -o publish
if errorlevel 1 (
  echo.
  echo Build failed. Make sure the .NET 10 SDK is installed:
  echo     winget install Microsoft.DotNet.SDK.10
  pause
  exit /b 1
)

echo.
echo Done: %~dp0publish\AlbumArtWidget.exe
pause
