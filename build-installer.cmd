@echo off
setlocal
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\publish-desktop-release.ps1"
set "QBOX_PACK_EXIT=%ERRORLEVEL%"
if not "%QBOX_PACK_EXIT%"=="0" echo Build failed. Exit code: %QBOX_PACK_EXIT%
if /i not "%~1"=="--no-pause" pause
exit /b %QBOX_PACK_EXIT%
