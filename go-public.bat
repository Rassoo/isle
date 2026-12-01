@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0"
rem One-off: code -> private Rassoo/isle-src, public Rassoo/isle with README + releases only.
set "GIT=%ProgramFiles%\Git\cmd\git.exe"
set "GH=%ProgramFiles%\GitHub CLI\gh.exe"
set "LOG=%~dp0go-public.log"
echo [%time%] start > "%LOG%"

rem 1. the current repo (with the code) becomes the private isle-src
"%GH%" repo rename isle-src --repo Rassoo/isle --yes >> "%LOG%" 2>&1
echo [%time%] rename exit %errorlevel% >> "%LOG%"
"%GIT%" remote set-url origin https://github.com/Rassoo/isle-src.git
"%GH%" release delete v0.4.0 --repo Rassoo/isle-src --yes --cleanup-tag >> "%LOG%" 2>&1

rem 2. a new public isle with only the README and the logo
"%GH%" repo create Rassoo/isle --public --description "Isle - a Dynamic Island for Windows" >> "%LOG%" 2>&1
echo [%time%] create exit %errorlevel% >> "%LOG%"
set "PUB=%TEMP%\isle-public"
if exist "%PUB%" rmdir /s /q "%PUB%"
mkdir "%PUB%"
copy /y "public\README.md" "%PUB%\README.md" >nul
copy /y "public\isle.png" "%PUB%\isle.png" >nul
pushd "%PUB%"
"%GIT%" init -b main >nul
"%GIT%" config user.name "Rassoo"
"%GIT%" config user.email "Rassoo@users.noreply.github.com"
"%GIT%" add -A
"%GIT%" commit -m "Isle" >nul
"%GIT%" remote add origin https://github.com/Rassoo/isle.git
"%GIT%" push -u origin main >> "%LOG%" 2>&1
echo [%time%] readme push exit %errorlevel% >> "%LOG%"
popd

rem 3. the release goes to the public repo
"%GH%" release create v0.4.0 "release\Isle.exe" --repo Rassoo/isle --title "Isle 0.4.0" --notes-file RELEASE_NOTES.md >> "%LOG%" 2>&1
echo [%time%] release exit %errorlevel% >> "%LOG%"
echo [%time%] finished >> "%LOG%"
echo.
echo  Done: https://github.com/Rassoo/isle
pause
