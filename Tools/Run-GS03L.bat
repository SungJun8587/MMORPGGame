@echo off
setlocal
pushd "%~dp0.." || exit /b 1
where dotnet >nul 2>&1
if errorlevel 1 goto fail
echo [1/5] dotnet build GameServer\Game.sln -c Release -p:SkipXlsxGeneration=true -p:CoreIsolatedOutput=true
dotnet build GameServer\Game.sln -c Release -p:SkipXlsxGeneration=true -p:CoreIsolatedOutput=true
if errorlevel 1 goto fail
echo [2/5] dotnet test GameServer\Tests\GS03A\Game.Zone.GS03A.Tests.csproj -c Release -p:SkipXlsxGeneration=true -p:CoreIsolatedOutput=true
dotnet test GameServer\Tests\GS03A\Game.Zone.GS03A.Tests.csproj -c Release -p:SkipXlsxGeneration=true -p:CoreIsolatedOutput=true
if errorlevel 1 goto fail
echo [3/5] dotnet test Library\Core\Tests\Core.Tests.csproj --filter "Category!=Integration" -c Release -p:SkipXlsxGeneration=true -p:CoreIsolatedOutput=true
dotnet test Library\Core\Tests\Core.Tests.csproj --filter "Category!=Integration" -c Release -p:SkipXlsxGeneration=true -p:CoreIsolatedOutput=true
if errorlevel 1 goto fail
echo [4/5] dotnet run --project GameServer\Tools\ZoneLoad\Game.ZoneLoad.csproj -c Release -p:SkipXlsxGeneration=true -p:CoreIsolatedOutput=true -- 10 4 1000 0
dotnet run --project GameServer\Tools\ZoneLoad\Game.ZoneLoad.csproj -c Release -p:SkipXlsxGeneration=true -p:CoreIsolatedOutput=true -- 10 4 1000 0
if errorlevel 1 goto fail
echo [5/5] dotnet run --project GameServer\Tools\ZoneLoad\Game.ZoneLoad.csproj -c Release -p:SkipXlsxGeneration=true -p:CoreIsolatedOutput=true -- 10 4 10000 500
dotnet run --project GameServer\Tools\ZoneLoad\Game.ZoneLoad.csproj -c Release -p:SkipXlsxGeneration=true -p:CoreIsolatedOutput=true -- 10 4 10000 500
if errorlevel 1 goto fail
echo GS03 validation commands completed.
popd
exit /b 0
:fail
echo GS03 validation failed. See output above.
popd
exit /b 1
