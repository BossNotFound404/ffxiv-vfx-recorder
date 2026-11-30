@echo off
setlocal
if not defined MULTIDRAW_VCVARS goto compile
call "%MULTIDRAW_VCVARS%" >nul
if errorlevel 1 exit /b 1
:compile
cl /nologo /std:c++17 /EHsc /O2 /W4 /utf-8 fixture.cpp /link d3d11.lib dxgi.lib user32.lib d3dcompiler.lib /out:fixture.exe
exit /b %errorlevel%
