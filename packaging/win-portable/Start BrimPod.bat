@echo off
chcp 65001 >nul
rem BrimPod Portable Launcher: launch self-contained BrimPod.exe directly
if exist "%~dp0BrimPod.exe" (
    start "" "%~dp0BrimPod.exe" %*
    exit /b 0
)
echo [BrimPod] BrimPod.exe not found in "%~dp0".
pause
exit /b 1
