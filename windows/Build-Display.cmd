@echo off
setlocal
set "vswhere=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
if not exist "%vswhere%" exit /b 1
for /f "usebackq tokens=*" %%i in (`"%vswhere%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "vspath=%%i"
if not defined vspath exit /b 1
call "%vspath%\VC\Auxiliary\Build\vcvars64.bat" >nul
if errorlevel 1 exit /b 1
if not exist "%~1" mkdir "%~1"
pushd "%~1"
cl /nologo /O2 /W4 /WX /MT /LD /guard:cf "%~dp0DisplayBridge.c" swdevice.lib user32.lib /link /out:MyLinkDisplay.dll /guard:cf /DYNAMICBASE /NXCOMPAT
if not errorlevel 1 cl /nologo /std:c++17 /O2 /W4 /WX /EHsc /MT /LD /guard:cf "%~dp0VideoBridge.cpp" mfplat.lib mfuuid.lib wmcodecdspuuid.lib ole32.lib d3d11.lib d3d9.lib user32.lib /link /out:MyLinkVideo.dll /guard:cf /DYNAMICBASE /NXCOMPAT
set result=%errorlevel%
popd
exit /b %result%
