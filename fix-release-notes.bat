@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0"
rem Corrects the notes of releases 0.5.0 - 0.5.4 on GitHub and removes the one-time open-source.bat.
set "GIT=%ProgramFiles%\Git\cmd\git.exe"
set "GH=%ProgramFiles%\GitHub CLI\gh.exe"
set "LOG=%~dp0fix-release-notes.log"
echo [%time%] start > "%LOG%"
for %%v in (0.5.0 0.5.1 0.5.2 0.5.3 0.5.4) do (
  "%GH%" release edit v%%v --repo Rassoo/isle --notes-file "notes\v%%v.md" >> "%LOG%" 2>&1
  echo [%time%] v%%v exit %errorlevel% >> "%LOG%"
)
"%GIT%" rm -q --ignore-unmatch open-source.bat >> "%LOG%" 2>&1
"%GIT%" add -A
"%GIT%" commit -m "Release notes for 0.5.0 - 0.5.4" >> "%LOG%" 2>&1
"%GIT%" push >> "%LOG%" 2>&1
echo [%time%] push exit %errorlevel% >> "%LOG%"
echo.
echo  Done: https://github.com/Rassoo/isle/releases
pause
