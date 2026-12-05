@echo off
cd /d "%~dp0"
start /wait "" "publish\Isle.exe" --voice-test "%~dp0notes\test.wav" base
