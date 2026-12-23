@echo off
rem Republishes the latest code and launches it.
cd /d "%~dp0"
dotnet publish .\GPUDash.csproj --configuration Release
if errorlevel 1 (
    echo.
    echo Publish failed - see errors above.
    pause
    exit /b 1
)
start "" ".\bin\Release\net10.0-windows\publish\GPUDash.exe"
