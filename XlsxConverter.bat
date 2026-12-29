@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0" || exit /b 1
set "EXE=XlsxConverter\Bin\Release\XlsxConverter.exe"
if not exist "%EXE%" set "EXE=XlsxConverter\Bin\Debug\XlsxConverter.exe"
if not exist "%EXE%" (
 echo Build XlsxConverter first: dotnet build XlsxConverter\XlsxConverter.csproj -c Release
 exit /b 1
)
"%EXE%" "%~dp0GameData" --out "%~dp0GameData" --cs-gen-out "GameServer\GameCommon\Generated" --cs-gen-namespace Game.Generated --cs-client-proto-out "GameViewer\Core\Protocol\Generated" --cs-client-proto-namespace GameViewer.Core.Protocol --proto-sizes-out "GameTest\GameViewer.Tests\cpp_packet_sizes.txt" %*
exit /b %ERRORLEVEL%
