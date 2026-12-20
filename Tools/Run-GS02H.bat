@echo off
setlocal
pushd "%~dp0.." || exit /b 1
where dotnet >nul 2>nul || goto :failed
set "FLAGS=-c Release -p:SkipXlsxGeneration=true -p:CoreIsolatedOutput=true"
dotnet build GameServer\Game.sln %FLAGS% || goto :failed
dotnet test Library\Core\Tests\Core.Tests.csproj %FLAGS% --filter "FullyQualifiedName~GS02AConnectionAdmissionTests|FullyQualifiedName~SendBudgetTests|FullyQualifiedName~ReceiveByteLimiterTests|FullyQualifiedName~NetworkCountersTests|FullyQualifiedName~NetworkRateSamplerTests|FullyQualifiedName~RuntimeDiagnosticsTests|FullyQualifiedName~SlowClientBackpressureTests|FullyQualifiedName~SendQueueStressTests|FullyQualifiedName~NetworkBufferLifetimeTests|FullyQualifiedName~ServiceCloseTests|FullyQualifiedName~SocketRaceTests|FullyQualifiedName~ShutdownContractTests|FullyQualifiedName~TlsGracefulCloseTests" --blame-hang-timeout 2m --blame-hang-dump-type none --logger "trx;LogFileName=GS02H-Core.trx" || goto :failed
dotnet test GameServer\Tests\GS02D\Game.Gateway.GS02D.Tests.csproj %FLAGS% --blame-hang-timeout 2m --blame-hang-dump-type none --logger "trx;LogFileName=GS02H-Relay.trx" || goto :failed
dotnet build GameServer\Tools\GatewayLoadTest\Game.GatewayLoadTest.csproj %FLAGS% || goto :failed
dotnet build GameServer\Tools\RelayBenchmark\Game.RelayBenchmark.csproj %FLAGS% || goto :failed
echo GS02 build and regression commands completed. Review TRX test counts.
popd
exit /b 0
:failed
echo GS02 verification failed. Review the preceding output.
popd
exit /b 1
