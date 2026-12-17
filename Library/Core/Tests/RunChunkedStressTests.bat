@echo off
setlocal
set "CHUNKED_TEST_ROUNDS=10"
set "CHUNKED_TEST_ITERATIONS=5000"
if not "%~1"=="" set "CHUNKED_TEST_ROUNDS=%~1"
if not "%~2"=="" set "CHUNKED_TEST_ITERATIONS=%~2"
dotnet test "%~dp0Core.Tests.csproj" -c Release --filter "FullyQualifiedName~Core.Tests.ChunkedTests"
exit /b %errorlevel%
