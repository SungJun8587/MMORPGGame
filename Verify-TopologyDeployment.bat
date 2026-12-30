@echo off
setlocal
py -3 "%~dp0GameTool\Scripts\Server\Diagnostics\Verify-TopologyDeployment.py" --config "%~dp0GameServer\Config" --bin "%~dp0GameServer\Bin\Release" %*
exit /b %ERRORLEVEL%
