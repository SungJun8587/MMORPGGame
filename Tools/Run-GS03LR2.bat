@echo off
setlocal
pushd "%~dp0.." || exit /b 1
echo [1/6] Audit GS03L-R2 source paths
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "Tools\Test-GS03LR2.ps1"
if errorlevel 1 goto fail
where dotnet >nul 2>&1 || goto fail
set "PROPS=-p:SkipXlsxGeneration=true -p:CoreIsolatedOutput=true -p:SkipMySql=false"
echo [2/6] GS01CH stress project build
dotnet build GameServer\Tests\GS01CH\Game.Server.GS01CH.Stress.csproj -c Release %PROPS%
if errorlevel 1 goto fail
echo [3/6] GS01DE crash harness project build
dotnet build GameServer\Tests\GS01DE\Game.Server.GS01DE.CrashHarness.csproj -c Release %PROPS%
if errorlevel 1 goto fail
echo [4/6] JournalDoctor project build
dotnet build GameServer\Tools\JournalDoctor\Game.JournalDoctor.csproj -c Release %PROPS%
if errorlevel 1 goto fail
echo [5/6] Core test project build
dotnet build Library\Core\Tests\Core.Tests.csproj -c Release %PROPS%
if errorlevel 1 goto fail
echo [6/6] MySQL regression project build only
dotnet build GameServer\Tests\GS01DA\Game.Persistence.GS01DA.MySql.Tests.csproj -c Release %PROPS%
if errorlevel 1 goto fail
echo GS03L-R2 static and build checks passed. No runtime tests executed.
popd
exit /b 0
:fail
echo GS03L-R2 checks failed. Review the first reported error.
popd
exit /b 1
