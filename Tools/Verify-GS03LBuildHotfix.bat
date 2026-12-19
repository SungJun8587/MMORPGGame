@echo off
setlocal
pushd "%~dp0.." || exit /b 1
where dotnet >nul 2>&1 || goto :failed
dotnet build GameServer\GatewayServer\Game.GatewayServer.csproj -c Release
if errorlevel 1 goto :failed
dotnet build GameServer\Game.sln -c Release
if errorlevel 1 goto :failed
dotnet test GameServer\Tests\GS01CG\Game.Persistence.GS01CG.Tests.csproj -c Release
if errorlevel 1 goto :failed
dotnet test GameServer\Tests\GS03A\Game.Zone.GS03A.Tests.csproj -c Release
if errorlevel 1 goto :failed
echo Build and selected tests passed.
popd
exit /b 0
:failed
echo Build or test failed. Review the first error above.
popd
exit /b 1
