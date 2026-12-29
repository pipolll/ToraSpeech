@echo off
setlocal

set "SCRIPT_DIR=%~dp0"
if not defined VENV_PY (
    set "VENV_PY=%SCRIPT_DIR%.venv\Scripts\python.exe"
)

if not exist "%VENV_PY%" (
    echo [ERROR] Virtual environment not found: "%VENV_PY%"
    echo [ERROR] Run setup.bat first to install dependencies and models.
    pause
    exit /b 1
)

echo ToraSpeech Web UI: http://127.0.0.1:8765/
echo (Port can be changed via the "webui" section of config\app_settings.json. Press Ctrl+C to stop.)
"%VENV_PY%" "%SCRIPT_DIR%web_main.py" %*
if errorlevel 1 (
    echo.
    echo [ERROR] ToraSpeech Web UI exited with an error.
    pause
    exit /b 1
)
exit /b 0
