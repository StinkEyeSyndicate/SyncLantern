@echo off
setlocal
cd /d "%~dp0"
set "FRAMEWORK=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319"
if not exist "%FRAMEWORK%\csc.exe" set "FRAMEWORK=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319"
if not exist "%FRAMEWORK%\csc.exe" (
    echo The Windows .NET Framework C# compiler is unavailable.
    exit /b 1
)
if not exist bin mkdir bin
set "OUTPUT=bin\SyncLantern for OneDrive.exe"
if not "%~1"=="" set "OUTPUT=%~1"
"%FRAMEWORK%\csc.exe" /nologo /target:winexe /platform:anycpu /optimize+ /warnaserror ^
    /out:"%OUTPUT%" /resource:MonitorWindow.xaml,MonitorWindow.xaml ^
    /win32icon:assets\branding\SL-ICON-006.ico /resource:assets\branding\SL-ICON-006.ico,SyncLantern.ico ^
    /reference:"%FRAMEWORK%\WPF\WindowsBase.dll" ^
    /reference:"%FRAMEWORK%\WPF\PresentationCore.dll" ^
    /reference:"%FRAMEWORK%\WPF\PresentationFramework.dll" /reference:System.Xaml.dll ^
    /reference:System.Drawing.dll /reference:System.Windows.Forms.dll /reference:Microsoft.VisualBasic.dll ^
    Program.cs MonitorInstance.cs MonitorWindow.cs SyncMonitor.cs WindowsSync.cs OneDriveClient.cs QueueHealth.cs TransferTelemetry.cs FileIconCache.cs StallPrompt.cs SyncHistory.cs SyncReportWindow.cs
exit /b %errorlevel%
