@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0"
rem Sends the source to the private github.com/Rassoo/isle-src and publishes Isle.exe on the public github.com/Rassoo/isle.
rem First run installs Git and GitHub CLI with winget, then asks you to sign in to GitHub in the browser once.

set "GIT=%ProgramFiles%\Git\cmd\git.exe"
set "GH=%ProgramFiles%\GitHub CLI\gh.exe"
set "REPO=Rassoo/isle"
set "SRC=Rassoo/isle-src"
set "LOG=%~dp0publish.log"
echo [%time%] start > "%LOG%"

if not exist "%GIT%" (
  echo  Installing Git...
  winget install --id Git.Git -e --silent --accept-source-agreements --accept-package-agreements >> "%LOG%" 2>&1
  echo [%time%] git install exit %errorlevel% >> "%LOG%"
)
if not exist "%GH%" (
  echo  Installing GitHub CLI...
  winget install --id GitHub.cli -e --silent --accept-source-agreements --accept-package-agreements >> "%LOG%" 2>&1
  echo [%time%] gh install exit %errorlevel% >> "%LOG%"
)
if not exist "%GIT%" ( echo [%time%] no git >> "%LOG%" & echo  Git did not install. & pause & exit /b 1 )
if not exist "%GH%" ( echo [%time%] no gh >> "%LOG%" & echo  GitHub CLI did not install. & pause & exit /b 1 )
echo [%time%] tools ok >> "%LOG%"

"%GH%" auth status >nul 2>&1
if errorlevel 1 (
  echo.
  echo  ===  Sign in to GitHub: a browser page opens, paste the code shown here  ===
  "%GH%" auth login --hostname github.com --git-protocol https --web
)
"%GH%" auth status >> "%LOG%" 2>&1
echo [%time%] auth exit %errorlevel% >> "%LOG%"
"%GH%" auth setup-git >nul 2>&1

rem ---- version from Isle.csproj ----
for /f "tokens=3 delims=<>" %%v in ('findstr /c:"<Version>" Isle.csproj') do set "VER=%%v"
echo.
echo  Isle %VER%

rem ---- source ----
if not exist ".git" (
  "%GIT%" init -b main >nul
  "%GIT%" remote add origin https://github.com/%SRC%.git
)
"%GIT%" config user.name >nul 2>&1 || "%GIT%" config user.name "Rassoo"
"%GIT%" config user.email >nul 2>&1 || "%GIT%" config user.email "Rassoo@users.noreply.github.com"
"%GIT%" add -A
"%GIT%" commit -m "Isle %VER%" >nul
"%GIT%" push -u origin main >> "%LOG%" 2>&1
if errorlevel 1 ( echo [%time%] push failed >> "%LOG%" & echo  Push failed. & pause & exit /b 1 )
echo [%time%] pushed >> "%LOG%"

rem ---- release ----
echo.
echo  Building the release Isle.exe (one file, runs without .NET) ...
set "DOTNET=%ProgramFiles%\dotnet\dotnet.exe"
"%DOTNET%" publish Isle.csproj -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true ^
  -o release > release.log 2>&1
if not exist "release\Isle.exe" ( findstr /c:"error" release.log & echo  Build failed. & pause & exit /b 1 )

"%GH%" release view v%VER% --repo %REPO% >nul 2>&1
if errorlevel 1 (
  "%GH%" release create v%VER% "release\Isle.exe" --repo %REPO% --title "Isle %VER%" --notes-file RELEASE_NOTES.md
) else (
  "%GH%" release upload v%VER% "release\Isle.exe" --repo %REPO% --clobber
)
if errorlevel 1 ( echo [%time%] release failed >> "%LOG%" & echo  Release failed. & pause & exit /b 1 )
echo [%time%] released >> "%LOG%"
echo.
echo  Done: https://github.com/%REPO%/releases/tag/v%VER%
echo done> publish.ok
pause
