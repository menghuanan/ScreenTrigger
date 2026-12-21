@echo off
setlocal
cd /d "%~dp0"
if not exist ".venv\Scripts\python.exe" (
  echo Missing repository Python environment: .venv\Scripts\python.exe
  pause
  exit /b 2
)
".venv\Scripts\python.exe" -B -X utf8 tools\test_delivery.py --run --open-report actions
set "result=%errorlevel%"
if not "%result%"=="0" pause
exit /b %result%
