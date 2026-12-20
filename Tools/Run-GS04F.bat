@echo off
setlocal
pushd "%~dp0.."
py -3 Tools\Run-GS04F.py %*
set "rc=%errorlevel%"
popd
exit /b %rc%
