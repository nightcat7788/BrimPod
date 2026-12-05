@echo off
chcp 65001 >nul
rem BrimPod Portable Launcher: launch Island.App.exe directly, or fallback to pwsh in-memory loader on WDAC systems
if exist "%~dp0Island.App.exe" (
    start "" "%~dp0Island.App.exe" %*
    exit /b 0
)
where pwsh >nul 2>nul
if %errorlevel% equ 0 (
    pwsh -NoProfile -ExecutionPolicy Bypass -File "%~dp0run.ps1" -Dir "%~dp0" %*
    exit /b %errorlevel%
)
echo [BrimPod] Island.App.exe or PowerShell 7 (pwsh) not found.
pause
exit /b 1
