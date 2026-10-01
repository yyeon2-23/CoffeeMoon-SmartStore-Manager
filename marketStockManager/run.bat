@echo off
chcp 65001 >nul
cd /d "%~dp0"

echo ============================================
echo   SmartStore Stock Manager
echo ============================================

REM Check Python installation
where python >nul 2>nul
if errorlevel 1 goto NOPYTHON

REM Install required libraries (skips if already installed)
echo Checking / installing required libraries...
python -m pip install --quiet --disable-pip-version-check -r requirements.txt
if errorlevel 1 goto PIPFAIL

REM Run the app
python app.py
if errorlevel 1 goto RUNFAIL
goto END

:NOPYTHON
echo.
echo [ERROR] Python is not installed.
echo   Download it from https://www.python.org/downloads/
echo   During install, be sure to check "Add python.exe to PATH".
echo.
pause
exit /b 1

:PIPFAIL
echo [ERROR] Failed to install libraries. Check your internet connection.
pause
exit /b 1

:RUNFAIL
echo.
echo [ERROR] The program exited with an error.
pause
exit /b 1

:END
