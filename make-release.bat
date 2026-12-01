@echo off
setlocal
cd /d "%~dp0"
rem Builds one Isle.exe that runs on any Windows 10/11 PC without installing .NET.
rem Upload release\Isle.exe to a new GitHub release (tag v0.4.0 etc.) and every Isle offers the update.

set "DOTNET=%ProgramFiles%\dotnet\dotnet.exe"
if not exist "%DOTNET%" set "DOTNET=dotnet"

echo.
echo  Building the release Isle.exe ...
"%DOTNET%" publish Isle.csproj -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true ^
  -o release > release.log 2>&1
if not exist "release\Isle.exe" (
  findstr /c:"error" release.log
  echo.
  echo  Build failed - see release.log
  pause
  exit /b 1
)
del /q release\*.pdb 2>nul
echo.
echo  Done: %~dp0release\Isle.exe
explorer "%~dp0release"
pause
