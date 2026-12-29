@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0"
where node.exe >nul 2>nul || goto :missing
where npm.cmd >nul 2>nul || goto :missing
node -e "const [a,b]=process.versions.node.split('.').map(Number);process.exit(a>22 || a===22 && b>=19 ? 0 : 1)" || goto :missing
if not exist "node_modules\wrangler\bin\wrangler.js" (
  echo 正在安裝 MyLink 部署精靈所需的套件...
  call npm.cmd ci --no-audit --no-fund
  if errorlevel 1 goto :failed
)
call npm.cmd run setup
if errorlevel 1 goto :failed
exit /b 0
:missing
echo 請先安裝包含 npm 的 Node.js 24，再開啟部署精靈。
:failed
echo 部署精靈未能正常啟動。請查看上方訊息。
pause
exit /b 1
