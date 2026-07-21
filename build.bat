@echo off
setlocal enableextensions

rem === PS2HDDFS: close running instance, rebuild and (optionally) relaunch ===
rem Self-elevates to administrator so it can close the elevated PS2HDDFS.exe.

net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting administrator privileges...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

cd /d "%~dp0PS2DFB"

echo ============================================
echo  Closing PS2HDDFS if running...
echo ============================================
taskkill /IM PS2HDDFS.exe /F >nul 2>&1
taskkill /IM PS2DFB.exe   /F >nul 2>&1

echo.
echo ============================================
echo  Building (Release)...
echo ============================================
dotnet build -c Release -v minimal
if errorlevel 1 (
    echo.
    echo *** BUILD FAILED ***
    echo.
    pause
    exit /b 1
)

echo.
echo Build succeeded. Launching PS2HDDFS...
start "" "bin\Release\net8.0-windows\PS2HDDFS.exe"

endlocal
exit
