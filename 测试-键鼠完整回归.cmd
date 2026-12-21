@echo off
setlocal
cd /d "%~dp0"
".venv\Scripts\python.exe" -B -X utf8 tools\action_regression.py --run
set "result=%errorlevel%"
if not "%result%"=="0" pause
exit /b %result%
