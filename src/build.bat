@echo off
rem Baut KabelTV mit dem in Windows eingebauten C#-Compiler, Visual Studio ist nicht noetig
setlocal
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set OPT=/nologo /codepage:65001 /optimize+ /target:winexe /win32icon:icon.ico /resource:icon.ico,icon.ico /resource:logo.png,logo.png /resource:fernbedienung.png,fernbedienung.png /r:System.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll
"%CSC%" %OPT% /platform:anycpu /out:..\KabelTV.exe KabelTV.cs || goto fehler
"%CSC%" %OPT% /platform:x86 /out:..\KabelTV-32bit.exe KabelTV.cs || goto fehler
echo Fertig: KabelTV.exe und KabelTV-32bit.exe
if not defined CI pause
exit /b 0
:fehler
echo Bauen fehlgeschlagen.
if not defined CI pause
exit /b 1
