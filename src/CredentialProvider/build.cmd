@echo off
rem Kompilacja dostawcy poswiadczen (x64). Wynik: StraznikCP.dll obok tego pliku.
setlocal
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
set VCVARS=
for /f "usebackq delims=" %%i in (`call "%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VCVARS=%%i\VC\Auxiliary\Build\vcvars64.bat"
if not defined VCVARS (echo Brak kompilatora C++ & exit /b 1)
call "%VCVARS%" >nul 2>nul || exit /b 1
cd /d "%~dp0"
if not exist obj mkdir obj
cl /nologo /LD /O2 /GS /guard:cf /EHsc /W4 /WX /utf-8 /MT /DUNICODE /D_UNICODE /std:c++17 /Foobj\ StraznikCP.cpp /Feobj\StraznikCP.dll /link /DEF:StraznikCP.def /DYNAMICBASE /NXCOMPAT /guard:cf || exit /b 1
copy /y obj\StraznikCP.dll StraznikCP.dll >nul
echo OK: %~dp0StraznikCP.dll
