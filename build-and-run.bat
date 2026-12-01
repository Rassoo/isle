@echo off
setlocal
cd /d "%~dp0"

rem --- Use the 64-bit .NET install directly (PATH can point to an old/x86 dotnet) ---
set "DOTNET=%ProgramFiles%\dotnet\dotnet.exe"
if not exist "%DOTNET%" set "DOTNET=dotnet"

"%DOTNET%" --list-sdks > sdks.log 2>&1
findstr /r "^[89]\. ^1[0-9]\." sdks.log >nul
if errorlevel 1 (
  echo.
  echo  .NET 8 SDK not found. Installing it with winget...
  winget install --id Microsoft.DotNet.SDK.8 -e --accept-source-agreements --accept-package-agreements
  echo.
  echo  Done. CLOSE this window, then double-click build-and-run.bat again.
  pause
  exit /b 0
)

:build
del /q retry.flag 2>nul
taskkill /im Isle.exe /f >nul 2>nul
timeout /t 1 /nobreak >nul
del /q "publish\Isle.exe" 2>nul
echo.
echo  Building Isle...
"%DOTNET%" publish Isle.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish > build.log 2>&1
if exist "%~dp0publish\Isle.exe" goto run
findstr /c:"error" build.log
echo.
echo  Build failed - waiting for a fix (it rebuilds automatically when retry.flag appears).
:wait
timeout /t 3 /nobreak >nul
if exist retry.flag goto build
goto wait

:run
echo.
echo  Built: %~dp0publish\Isle.exe
start "" "%~dp0publish\Isle.exe"
