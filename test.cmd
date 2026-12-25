@echo off
rem Builds and runs the tests in a temporary folder. The running app and hosts.json are not touched.
setlocal
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
set OUT=%TEMP%\CustomRemoteTests
if not exist "%OUT%" mkdir "%OUT%"
"%FW%\csc.exe" /nologo /target:exe /codepage:65001 /out:"%OUT%\Tests.exe" ^
  /r:System.Web.Extensions.dll /r:System.Security.dll "%~dp0src\Core.cs" "%~dp0tests\Tests.cs"
if errorlevel 1 exit /b 1
"%OUT%\Tests.exe"
