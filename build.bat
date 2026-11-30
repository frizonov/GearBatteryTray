@echo off
setlocal
set CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (
    echo .NET Framework 4.x csc.exe not found at %CSC%
    exit /b 1
)
"%CSC%" /nologo /target:winexe /optimize+ ^
  /r:System.Drawing.dll ^
  /r:System.Windows.Forms.dll ^
  /r:System.Xaml.dll ^
  /r:System.Runtime.dll ^
  /r:System.Runtime.InteropServices.WindowsRuntime.dll ^
  /r:"%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\WPF\PresentationCore.dll" ^
  /r:"%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\WPF\WindowsBase.dll" ^
  /r:"%SystemRoot%\System32\WinMetadata\Windows.Devices.winmd" ^
  /r:"%SystemRoot%\System32\WinMetadata\Windows.Foundation.winmd" ^
  /r:"%SystemRoot%\System32\WinMetadata\Windows.Storage.winmd" ^
  /resource:assets\tray.pages,tray.pages ^
  /out:MouseBatteryTray.exe ^
  Program.cs

if %errorlevel% neq 0 exit /b %errorlevel%
echo Built MouseBatteryTray.exe successfully.
