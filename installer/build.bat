@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" %*
if errorlevel 1 (
    echo.
    echo Build failed - see error above.
    echo Please install Inno Setup 6 if ISCC.exe not found: https://jrsoftware.org/isdl.php
    pause
    exit /b 1
)
echo.
echo Build succeeded - installer in installer\output
pause
