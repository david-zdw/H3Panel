@echo off
rem Rebuild H3Panel.exe from H3Panel.cs with the C# compiler that ships with Windows (.NET Framework 4.8).
rem No SDK required. The source is UTF-8 (with or without BOM); /codepage:65001 keeps the Chinese strings intact.
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (echo cannot find %CSC% & exit /b 1)
"%CSC%" /nologo /target:winexe /codepage:65001 /out:"%~dp0H3Panel.exe" /win32manifest:"%~dp0H3Panel.manifest" /win32icon:"%~dp0H3Panel.ico" /r:System.Web.Extensions.dll "%~dp0H3Panel.cs"
if errorlevel 1 (echo build failed) else (echo built: %~dp0H3Panel.exe)
