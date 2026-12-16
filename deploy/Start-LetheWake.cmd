@echo off
setlocal
if not "%~1"=="" goto existing
"%~dp0web\lethewake-web.exe" --workspace "%LOCALAPPDATA%\LetheWake\Projects" --webroot "%~dp0web\wwwroot" --open-browser
goto finished
:existing
"%~dp0web\lethewake-web.exe" --workspace "%LOCALAPPDATA%\LetheWake\Projects" --webroot "%~dp0web\wwwroot" --config "%~f1" --open-browser
:finished
if errorlevel 1 pause
