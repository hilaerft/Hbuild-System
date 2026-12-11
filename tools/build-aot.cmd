@echo off
REM ============================================================================
REM  build-aot.cmd - NativeAOT publish for HBuild.Cli (docs/SPEC.md section 8.3)
REM
REM  Produces a single self-contained hbuild.exe: no coreclr.dll, no managed dll.
REM  Pure ASCII. All caches stay in .scratch because the C: drive is denied.
REM
REM  NOTE: this script deliberately uses GOTO labels instead of "if (...)" blocks.
REM        Paths contain "(x86)", and a parenthesised variable inside an if-block
REM        breaks cmd parsing with "\Microsoft was unexpected at this time".
REM
REM  Requires once:
REM    .scratch\nuget\runtime.win-x64.microsoft.dotnet.ilcompiler\10.0.15
REM    plus the other 7 runtime packages (copy a working NativeAOT cache).
REM
REM  Override dotnet:  set HBUILD_DOTNET=<path-to-dotnet.exe>
REM ============================================================================
setlocal EnableExtensions

set "TOOLS=%~dp0"
pushd "%TOOLS%.."
set "ROOT=%CD%"
popd
set "SCRATCH=%ROOT%\.scratch"
set "PKG=%SCRATCH%\nuget"
set "CLIHOME=%SCRATCH%\home"
set "TMPD=%SCRATCH%\tmp"

if not exist "%TMPD%" mkdir "%TMPD%"
if not exist "%CLIHOME%" mkdir "%CLIHOME%"

REM --- locate dotnet ---------------------------------------------------------
if not defined HBUILD_DOTNET set "HBUILD_DOTNET=D:\Backup\dotnet\dotnet.exe"
if not exist "%HBUILD_DOTNET%" goto :no_dotnet

for %%i in ("%HBUILD_DOTNET%") do set "DOTNET_DIR=%%~dpi"
set "DOTNET_ROOT=%DOTNET_DIR:~0,-1%"
set "DOTNET_ROOT_X86=%DOTNET_ROOT%"

REM --- MSVC x64 tools --------------------------------------------------------
set "MSVCVER=14.29.30133"
set "BT=D:\Program Files (x86)\Microsoft Visual Studio\2019\BuildTools"
set "MSVCX64=%BT%\VC\Tools\MSVC\%MSVCVER%\bin\Hostx64\x64"
set "MSVCLIB=%BT%\VC\Tools\MSVC\%MSVCVER%\lib\x64"
set "SDKLIB=C:\Program Files (x86)\Windows Kits\10\Lib\10.0.19041.0"

if not exist "%MSVCX64%\link.exe" goto :no_link

REM --- caches + toolchain env ------------------------------------------------
set "TEMP=%TMPD%"
set "TMP=%TMPD%"
set "DOTNET_CLI_HOME=%CLIHOME%"
set "NUGET_PACKAGES=%PKG%"
set "PATH=%MSVCX64%;%PATH%"
set "LIB=%SDKLIB%\um\x64;%SDKLIB%\ucrt\x64;%MSVCLIB%"

set "ILCPKG=%PKG%\runtime.win-x64.microsoft.dotnet.ilcompiler\10.0.15"
if not exist "%ILCPKG%" goto :no_ilc

echo [aot] dotnet      : %HBUILD_DOTNET%
echo [aot] DOTNET_ROOT : %DOTNET_ROOT%
echo [aot] ILCompiler  : %ILCPKG%
echo.

"%HBUILD_DOTNET%" publish "%ROOT%\src\HBuild.Cli\HBuild.Cli.csproj" -c Release -r win-x64 ^
  -p:HbuildAot=true ^
  -p:IlcUseEnvironmentalTools=true ^
  -p:IlcHostPackagePath="%ILCPKG%" ^
  -p:CppLinker="%MSVCX64%\link.exe" ^
  -p:CppLibCreator="%MSVCX64%\lib.exe" ^
  -p:DisableUnsupportedError=true ^
  --no-restore --nologo

if errorlevel 1 goto :publish_failed

echo.
echo [aot] DONE:
echo   %ROOT%\src\HBuild.Cli\bin\Release\net10.0\win-x64\publish\hbuild.exe
exit /b 0

:no_dotnet
echo [aot] ERROR: dotnet not found. Set HBUILD_DOTNET to dotnet.exe
exit /b 1

:no_link
echo [aot] ERROR: link.exe not found
echo       %MSVCX64%\link.exe
exit /b 1

:no_ilc
echo [aot] ERROR: ILCompiler package not found
echo       %ILCPKG%
echo [aot] hint: copy runtime.win-x64.microsoft.dotnet.ilcompiler and the other
echo       7 runtime packages from a working NativeAOT project cache
exit /b 1

:publish_failed
echo.
echo [aot] ERROR: publish failed
exit /b 1
