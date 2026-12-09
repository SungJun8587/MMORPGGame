@echo off
setlocal EnableExtensions DisableDelayedExpansion
chcp 65001 >nul
cd /d "%~dp0" || exit /b 1
if not exist ".\Tools\Start-AccountStack.ps1" (
    echo [FAILED] Tools\Start-AccountStack.ps1 not found.
    pause
    exit /b 1
)
echo [WARNING] Forced shutdown may lose unsaved game data.
echo All Account, Gateway and Zone server instances on this PC will be stopped.
choice /C YN /N /M "Restart Account stack and Zone1? [Y/N]: "
if errorlevel 2 exit /b 0
if not errorlevel 1 exit /b 1
echo [1/2] Stopping servers...
powershell.exe -NoProfile -Command "$names=@('Game.GatewayServer','Game.ZoneServer','Game.AccountServer'); foreach($name in $names){ $items=@(Get-Process -Name $name -ErrorAction SilentlyContinue); if($items.Count -eq 0){ Write-Host ('[NOT RUNNING] '+$name); continue }; foreach($p in $items){ try { Stop-Process -InputObject $p -Force -ErrorAction Stop; Write-Host ('[STOP REQUESTED] '+$name+' PID='+$p.Id) } catch { Write-Warning ($name+' PID='+$p.Id+': '+$_.Exception.Message) } } }; Start-Sleep -Milliseconds 1000; $remaining=@(Get-Process -Name $names -ErrorAction SilentlyContinue); if($remaining.Count -gt 0){ $remaining | Format-Table ProcessName,Id; Write-Host '[FAILED] Server processes remain. Try running as administrator.'; exit 1 }; Write-Host '[OK] No matching server processes remain.'; exit 0"
if errorlevel 1 (
    echo [FAILED] Restart cancelled because shutdown failed.
    pause
    exit /b 1
)
echo [2/2] Starting Account stack and Zone1...
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "& '.\Tools\Start-AccountStack.ps1' -Zones 1 %*"
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" (
    echo [FAILED] Startup script returned %RC%.
    pause
)
exit /b %RC%
