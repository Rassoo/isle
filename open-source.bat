@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0"
rem One-off: Isle becomes open source. The code moves into the public github.com/Rassoo/isle,
rem next to the downloads (the releases there stay as they are). The private isle-src is archived as a backup.

set "GIT=%ProgramFiles%\Git\cmd\git.exe"
set "GH=%ProgramFiles%\GitHub CLI\gh.exe"
set "LOG=%~dp0open-source.log"
echo [%time%] start > "%LOG%"

"%GH%" auth status >nul 2>&1
if errorlevel 1 (
  echo.
  echo  ===  Sign in to GitHub: a browser page opens, paste the code shown here  ===
  "%GH%" auth login --hostname github.com --git-protocol https --web
)
"%GH%" auth setup-git >nul 2>&1

echo.
echo  This makes the Isle source code PUBLIC on https://github.com/Rassoo/isle (MIT license).
echo  The download page and all releases stay. Close this window to cancel.
echo.
pause

rem 1. the files of the old two-repository setup go
"%GIT%" rm -r -q --ignore-unmatch public go-public.bat publish.ok >> "%LOG%" 2>&1
"%GIT%" config user.name >nul 2>&1 || "%GIT%" config user.name "Rassoo"
"%GIT%" config user.email >nul 2>&1 || "%GIT%" config user.email "Rassoo@users.noreply.github.com"
"%GIT%" add -A
"%GIT%" commit -m "Isle is open source (MIT)" >> "%LOG%" 2>&1
echo [%time%] commit exit %errorlevel% >> "%LOG%"

rem 2. the code (with its history) replaces the README-only page of the public repository
"%GIT%" remote set-url origin https://github.com/Rassoo/isle.git
"%GIT%" push --force -u origin main >> "%LOG%" 2>&1
if errorlevel 1 ( echo [%time%] push failed >> "%LOG%" & echo  Push failed - see open-source.log & pause & exit /b 1 )
echo [%time%] pushed >> "%LOG%"

rem 3. the page: description, topics, issues on
"%GH%" repo edit Rassoo/isle --description "Isle - a Dynamic Island for Windows. Free and open source." --homepage "https://github.com/Rassoo/isle/releases/latest" --enable-issues --add-topic dynamic-island --add-topic windows --add-topic wpf --add-topic dotnet --add-topic csharp >> "%LOG%" 2>&1
echo [%time%] edit exit %errorlevel% >> "%LOG%"

rem 4. the private copy becomes a read-only backup (un-archive or delete it any time on GitHub)
"%GH%" repo archive Rassoo/isle-src --yes >> "%LOG%" 2>&1
echo [%time%] archive exit %errorlevel% >> "%LOG%"

echo [%time%] finished >> "%LOG%"
echo.
echo  Done: https://github.com/Rassoo/isle
start "" https://github.com/Rassoo/isle
pause
