@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0GameServer" || exit /b 1
set "EXE=Bin\Release\XlsxConverter.exe"
if not exist "%EXE%" set "EXE=Bin\Debug\XlsxConverter.exe"
if not exist "%EXE%" (
 echo Build XlsxConverter first.
 exit /b 1
)
"%EXE%" "%~dp0GameData" --out "%~dp0GameData" --cs-gen-out "GameCommon\Generated" --cs-gen-namespace Game.Generated --cs-client-proto-out "..\GameViewer\Core\Protocol\Generated" --cs-client-proto-namespace GameViewer.Core.Protocol --proto-sizes-out "GameTest\GameViewer.Tests\cpp_packet_sizes.txt" %*
exit /b %ERRORLEVEL%
