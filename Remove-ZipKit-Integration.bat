@echo off
setlocal
set "app=%~dp0ZipKit.exe"

if not exist "%app%" (
    echo ZipKit.exe was not found. Keep this BAT in the ZipKit folder.
    pause
    exit /b 1
)

set "wasDefault="
for %%E in (.zip .7z .rar .tar .gz .bz2 .xz) do (
    "%SystemRoot%\System32\reg.exe" query "HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\%%E\UserChoice" /v ProgId 2>nul | "%SystemRoot%\System32\findstr.exe" /i /l /c:"NuriZip.Archive." >nul
    if not errorlevel 1 set "wasDefault=1"
)

start "" /wait "%app%" --uninstall
set "result=%errorlevel%"
if not "%result%"=="0" (
    echo ZipKit could not remove its Explorer registration. Exit code: %result%
    pause
    exit /b %result%
)

echo ZipKit Explorer registration removed for this Windows user.
if defined wasDefault echo Choose your preferred archive app in Settings ^> Apps ^> Default apps if prompted.
pause
exit /b 0
