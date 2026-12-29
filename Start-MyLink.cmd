@echo off
setlocal
cd /d "%~dp0"
where node.exe >nul 2>nul || goto :missing
where npm.cmd >nul 2>nul || goto :missing
if not exist "node_modules\wrangler\bin\wrangler.js" (
  call npm.cmd ci
  if errorlevel 1 goto :failed
)
echo MyLink M1 - Local preview
echo Open http://127.0.0.1:8787/ when the server is ready. Press Ctrl+C to stop.
call npm.cmd run dev
if errorlevel 1 goto :failed
exit /b 0
:missing
echo Please install Node.js 24 with npm and try again.
:failed
pause
exit /b 1
