@echo off
setlocal
if "%~1"=="" goto usage
if not exist "%~1\." mkdir "%~1"
if errorlevel 1 exit /b 1
pushd "%~1"
if errorlevel 1 exit /b 1
cl /nologo /std:c++17 /EHsc /W4 /O2 /MT /utf-8 "%~dp0check_draw_identity.cpp" /link d3d11.lib d3dcompiler.lib bcrypt.lib
if errorlevel 1 goto failed
check_draw_identity.exe
if errorlevel 1 goto failed
popd
exit /b 0
:failed
popd
exit /b 1
:usage
echo Usage: check_draw_identity.cmd OUTPUT_DIRECTORY
echo Run from an x64 Native Tools Command Prompt for Visual Studio.
exit /b 2
