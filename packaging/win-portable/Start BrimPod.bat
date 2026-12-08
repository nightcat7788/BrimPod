@echo off
chcp 65001 >nul
rem BrimPod Portable Launcher: launch self-contained Island.App.exe directly
if exist "%~dp0Island.App.exe" (
    start "" "%~dp0Island.App.exe" %*
    exit /b 0
)
echo [BrimPod] Island.App.exe not found in "%~dp0".
pause
exit /b 1
