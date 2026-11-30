@echo off
setlocal
if "%~1"=="" goto usage
if "%~2"=="" goto usage
set "sdk=%~f1"
for %%I in ("%~dp0.") do set "src=%%~fI"
if not exist "%sdk%\reshade.hpp" goto usage
if not exist "%~2\." mkdir "%~2"
if errorlevel 1 exit /b 1
pushd "%~2"
if errorlevel 1 exit /b 1
cl /nologo /std:c++17 /EHsc /W4 /O2 /MT /utf-8 /experimental:deterministic "/pathmap:%src%=src" "/pathmap:%sdk%=ReShade/include" /c /I"%sdk%" "%~dp0draw_probe.cpp"
if errorlevel 1 goto failed
link /nologo /dll /Brepro draw_probe.obj kernel32.lib user32.lib bcrypt.lib d3dcompiler.lib dxguid.lib /out:FFxivGreenScreenDrawProbe.addon64
if errorlevel 1 goto failed
popd
exit /b 0
:failed
popd
exit /b 1
:usage
echo Usage: build_addon.cmd RESHADE_6_8_0_INCLUDE OUTPUT_DIRECTORY
echo Use an x64 Native Tools Command Prompt for Visual Studio.
exit /b 2
