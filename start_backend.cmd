@echo off
setlocal

cd /d "%~dp0"

if not defined AGRO_RunStoreRoot set "AGRO_RunStoreRoot=%~dp0runstore"

dotnet build AgroServer/AgroServer.csproj -c Release -f net10.0 -m:1 -v:minimal
if errorlevel 1 exit /b %errorlevel%

dotnet run --no-build -c Release -f net10.0 --project AgroServer/AgroServer.csproj -- %*
