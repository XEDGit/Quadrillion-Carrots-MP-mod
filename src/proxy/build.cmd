@echo off
rem Builds build\version.dll (proxy loader). Run from any directory.
setlocal
rem Any Visual Studio (or Build Tools) with the C++ x64 tools.
set "PATH=%PATH%;%ProgramFiles(x86)%\Microsoft Visual Studio\Installer"
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
set VS=
for /f "usebackq delims=" %%i in (`"%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VS=%%i"
if not defined VS (echo Visual Studio with the C++ x64 tools not found & exit /b 1)
call "%VS%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
set ROOT=%~dp0..\..
set MH=%ROOT%\third_party\minhook
if not exist "%ROOT%\build\obj" mkdir "%ROOT%\build\obj"
cl /nologo /O2 /MT /W3 /LD /I"%MH%\include" /Fo"%ROOT%\build\obj\\" ^
  "%~dp0proxy.c" "%MH%\src\buffer.c" "%MH%\src\hook.c" "%MH%\src\trampoline.c" "%MH%\src\hde\hde64.c" ^
  /link /DEF:"%~dp0version.def" /OUT:"%ROOT%\build\version.dll" /IMPLIB:"%ROOT%\build\obj\version.lib" user32.lib kernel32.lib || exit /b 1
echo built %ROOT%\build\version.dll
