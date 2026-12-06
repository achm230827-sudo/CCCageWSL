@echo off
setlocal DisableDelayedExpansion
pushd "%~dp0" || exit /b 1

set "DOTNET_ROOT_X64=%CD%\.artifacts\dotnet"
set "DOTNET_ROOT=%DOTNET_ROOT_X64%"
set "panel=%CD%\src\CCCageWSL.Workbench\bin\Release\net10.0-windows\CCCageWSL.Workbench.exe"

if not exist "%DOTNET_ROOT_X64%\dotnet.exe" goto :missing
if not exist "%panel%" goto :missing
start "" "%panel%" --quick-start
set "result=%errorlevel%"
if not "%result%"=="0" pause
popd
exit /b %result%

:missing
echo CCCageWSL requires the local .NET SDK and a Release build. See README.md.
pause
popd
exit /b 1
