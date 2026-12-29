@echo off
setlocal
cd /d "%~dp0"
set DOTNET_CLI_TELEMETRY_OPTOUT=1
set DOTNET_NOLOGO=1
echo Building MyLink Personal for Windows x64...
dotnet publish windows/MyLink -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -o artifacts/MyLink-win-x64
if errorlevel 1 goto failed
echo Checking the packaged Windows interface...
"artifacts\MyLink-win-x64\MyLink.exe" --check-package
if errorlevel 1 goto failed
echo Ready: %~dp0artifacts\MyLink-win-x64\MyLink.exe
if /i not "%~1"=="--ci" pause
exit /b 0

:failed
echo Build or package check failed. Check the build log and the .NET 10 SDK installation.
if /i not "%~1"=="--ci" pause
exit /b 1
