@echo off
setlocal EnableExtensions

cd /d "%~dp0"

where dotnet >nul 2>nul
if errorlevel 1 (
    echo ERROR: The .NET 8 SDK is required.
    echo Download it from https://dotnet.microsoft.com/download/dotnet/8.0
    pause
    exit /b 1
)

echo Building and running the latest Rorex Auto Resume source...
dotnet run --project "%~dp0src\RorexAutoResume.App\RorexAutoResume.App.csproj" -c Release

if errorlevel 1 (
    echo.
    echo Rorex Auto Resume stopped with an error.
    pause
    exit /b 1
)
