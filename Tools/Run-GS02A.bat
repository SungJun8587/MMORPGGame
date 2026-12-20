@echo off
setlocal
pushd "%~dp0.."
where dotnet >nul 2>nul
if errorlevel 1 (
    echo .NET 8 SDK is required.
    popd
    exit /b 1
)
dotnet build GameServer\GatewayServer\Game.GatewayServer.csproj -c Release -p:SkipXlsxGeneration=true -p:CoreIsolatedOutput=true
if errorlevel 1 goto :failed
dotnet test Library\Core\Tests\Core.Tests.csproj -c Release -p:SkipXlsxGeneration=true -p:CoreIsolatedOutput=true --filter "FullyQualifiedName~GS02AConnectionAdmissionTests|FullyQualifiedName~ServiceCloseTests|FullyQualifiedName~ShutdownContractTests|FullyQualifiedName~SocketRaceTests" --blame-hang-timeout 2m --blame-hang-dump-type none --logger "trx;LogFileName=GS02A.trx"
if errorlevel 1 goto :failed
echo GS02A build and tests completed.
popd
exit /b 0
:failed
echo GS02A build or test failed.
popd
exit /b 1
