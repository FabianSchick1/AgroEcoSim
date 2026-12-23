@echo off
setlocal

cd /d "%~dp0ThreeFrontend"

if not exist "node_modules" (
    echo Installing frontend dependencies...
    call npm install
    if errorlevel 1 exit /b %errorlevel%
)

call npm run dev
