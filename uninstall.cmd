@echo off
setlocal
chcp 65001 >nul
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" -Remove %*
set "RC=%ERRORLEVEL%"
echo.
if not "%NAVEXBRIDGE_NO_PAUSE%"=="1" pause
exit /b %RC%
