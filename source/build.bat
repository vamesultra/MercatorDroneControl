@echo off
setlocal
rem Builds DroneControl.dll with the C# compiler that ships with Windows (.NET Framework 4.x).
rem Run this from BepInEx\plugins\DroneControl\source\ - it writes ..\DroneControl.dll

cd /d "%~dp0"
for %%I in ("%~dp0..\..\..\..") do set "GAME=%%~fI"
set "MANAGED=%GAME%\NuclearOption_Data\Managed"
set "BEPCORE=%GAME%\BepInEx\core"
set "OUTDLL=%~dp0..\DroneControl.dll"
set "RSP=%TEMP%\dronecontrol_build.rsp"

set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" goto nocsc
if not exist "%MANAGED%\Assembly-CSharp.dll" goto nogame
if not exist "%BEPCORE%\BepInEx.dll" goto nogame

> "%RSP%" echo /nologo /target:library /optimize+ /nostdlib+ /warn:1
>> "%RSP%" echo /out:"%OUTDLL%"
for %%F in ("%MANAGED%\*.dll") do >> "%RSP%" echo /r:"%%~fF"
>> "%RSP%" echo /r:"%BEPCORE%\BepInEx.dll"
>> "%RSP%" echo /r:"%BEPCORE%\0Harmony.dll"
>> "%RSP%" echo "%~dp0DroneControl.cs"

echo Building DroneControl.dll ...
"%CSC%" /noconfig @"%RSP%" > "%~dp0build-log.txt" 2>&1
set "ERR=%ERRORLEVEL%"
type "%~dp0build-log.txt"
del "%RSP%" >nul 2>&1
if not "%ERR%"=="0" goto failed

echo.
echo SUCCESS: built %OUTDLL%
echo Start Nuclear Option - BepInEx will load the mod.
echo.
pause
exit /b 0

:failed
echo.
echo BUILD FAILED - the errors are above and in build-log.txt next to this script.
echo.
pause
exit /b 1

:nocsc
echo Could not find csc.exe under %WINDIR%\Microsoft.NET - .NET Framework 4.x is required.
pause
exit /b 1

:nogame
echo Could not find the game or BepInEx files. This folder must be:
echo   Nuclear Option\BepInEx\plugins\DroneControl\source
pause
exit /b 1
