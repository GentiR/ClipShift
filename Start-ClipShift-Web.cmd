@echo off
setlocal
cd /d "%~dp0"

set "NODE_EXE="
where /q node.exe
if not errorlevel 1 set "NODE_EXE=node.exe"
if not defined NODE_EXE if exist "%ProgramFiles%\nodejs\node.exe" set "NODE_EXE=%ProgramFiles%\nodejs\node.exe"
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
if not defined NODE_EXE if exist "%VSWHERE%" (
    for /f "usebackq delims=" %%I in (`powershell.exe -NoProfile -Command "& $env:VSWHERE -products '*' -find 'MSBuild\Microsoft\VisualStudio\NodeJs\node.exe'"`) do if not defined NODE_EXE set "NODE_EXE=%%I"
)

if not defined NODE_EXE (
    echo Install Node.js LTS from https://nodejs.org/en/download, then run this file again.
    pause
    exit /b 1
)

set "HOST=127.0.0.1"
set "PORT=4173"
"%NODE_EXE%" "%~dp0server\start.mjs" --open
if errorlevel 1 pause
