@echo off
setlocal
cd /d "%~dp0"

set "EXE_PATH=%~dp0ToraSpeechOverlay.exe"
if exist "%EXE_PATH%" goto :run

set "EXE_PATH=%~dp0bin\Release\net9.0-windows\win-x64\ToraSpeechOverlay.exe"
if exist "%EXE_PATH%" goto :run

echo [INFO] ToraSpeechOverlay.exe not found. Building from source...
dotnet build "%~dp0ToraSpeechOverlay.csproj" -c Release
if errorlevel 1 (
    echo [ERROR] Build failed.
    pause
    exit /b 1
)

:run
start "" "%EXE_PATH%" %*
endlocal
