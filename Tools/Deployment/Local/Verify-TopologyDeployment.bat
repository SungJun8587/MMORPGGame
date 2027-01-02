@echo off
setlocal
for %%I in ("%~dp0..\..\..") do set "ROOT=%%~fI"
cd /d "%ROOT%" || exit /b 1
py -3 "%ROOT%\GameTool\Scripts\Server\Diagnostics\Verify-TopologyDeployment.py" --config "%ROOT%\GameServer\Config" --bin "%ROOT%\GameServer\Bin\Release" %*
exit /b %ERRORLEVEL%
