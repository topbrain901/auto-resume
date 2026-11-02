@echo off
setlocal EnableExtensions

cd /d "%~dp0"

where dotnet >nul 2>nul
if errorlevel 1 (
    echo ERROR: The .NET 8 SDK is required to create a release.
    exit /b 1
)

set "RELEASE_TAG=%~1"
if not defined RELEASE_TAG (
    for /f %%I in ('powershell -NoProfile -Command "Get-Date -Format yyyyMMdd-HHmmss"') do set "RELEASE_TAG=%%I"
)

set "RID=%~2"
if not defined RID set "RID=win-x64"

set "RELEASE_NAME=RorexAutoResume-%RID%-%RELEASE_TAG%"
set "OUTPUT_DIR=%~dp0dist\%RELEASE_NAME%"
set "ZIP_PATH=%~dp0dist\%RELEASE_NAME%.zip"

echo.
echo Creating %RELEASE_NAME%
echo.

if exist "%OUTPUT_DIR%" rmdir /s /q "%OUTPUT_DIR%"
if exist "%ZIP_PATH%" del /q "%ZIP_PATH%"
if not exist "%~dp0dist" mkdir "%~dp0dist"

echo [1/4] Running tests...
dotnet test "%~dp0RorexAutoResume.sln" -c Release
if errorlevel 1 goto :failed

echo [2/4] Publishing self-contained application...
dotnet publish "%~dp0src\RorexAutoResume.App\RorexAutoResume.App.csproj" ^
    -c Release ^
    -r "%RID%" ^
    --self-contained true ^
    -p:PublishSingleFile=false ^
    -p:PublishReadyToRun=true ^
    -o "%OUTPUT_DIR%"
if errorlevel 1 goto :failed

echo [3/4] Adding setup instructions...
(
    echo ROREX AUTO RESUME - PORTABLE SETUP
    echo.
    echo Requirements
    echo - 64-bit Windows 10 or Windows 11
    echo - Microsoft Edge WebView2 Runtime
    echo - The Rorex browser extension
    echo - A ChatGPT account with access to the configured project
    echo - No .NET runtime or database installation is required
    echo.
    echo First launch
    echo 1. Extract the entire ZIP to a normal local folder.
    echo 2. Run RorexAutoResume.App.exe.
    echo 3. Open Settings and choose and confirm a writable output folder.
    echo 4. Click "Save ^& restart service".
    echo 5. Sign in to ChatGPT once in the Dashboard worker preview.
    echo 6. Wait for "API READY".
    echo 7. Reload the Rorex extension and test the Resume connection.
    echo.
    echo Local data
    echo - SQLite and settings are created automatically below:
    echo   %%LOCALAPPDATA%%\RorexAutoResume
    echo - Run only one copy at a time because the app owns port 8765.
) > "%OUTPUT_DIR%\SETUP.txt"

echo [4/4] Creating ZIP archive...
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
    "$ErrorActionPreference = 'Stop'; Compress-Archive -Path '%OUTPUT_DIR%\*' -DestinationPath '%ZIP_PATH%' -CompressionLevel Optimal"
if errorlevel 1 goto :failed

echo.
echo Release created successfully:
echo %ZIP_PATH%
echo.
powershell -NoProfile -Command ^
    "$file = Get-Item -LiteralPath '%ZIP_PATH%'; $hash = Get-FileHash -Algorithm SHA256 -LiteralPath $file.FullName; Write-Host ('Size: {0:N1} MB' -f ($file.Length / 1MB)); Write-Host ('SHA256: ' + $hash.Hash)"
exit /b 0

:failed
echo.
echo RELEASE FAILED.
exit /b 1
