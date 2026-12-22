@echo off
rem Kompilacja podgladu ekranu (x64). Wynik: StraznikScreen.exe obok tego pliku.
setlocal
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
set VCVARS=
for /f "usebackq delims=" %%i in (`call "%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VCVARS=%%i\VC\Auxiliary\Build\vcvars64.bat"
if not defined VCVARS (echo Brak kompilatora C++ & exit /b 1)
call "%VCVARS%" >nul 2>nul || exit /b 1
cd /d "%~dp0"
if not exist obj mkdir obj
cl /nologo /O2 /GS /guard:cf /EHsc /W4 /WX /utf-8 /MT /DUNICODE /D_UNICODE /std:c++17 /Foobj\ StraznikScreen.cpp /Feobj\StraznikScreen.exe /link /SUBSYSTEM:WINDOWS /DYNAMICBASE /NXCOMPAT /guard:cf || exit /b 1
copy /y obj\StraznikScreen.exe StraznikScreen.exe >nul
echo OK: %~dp0StraznikScreen.exe
