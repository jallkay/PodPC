@echo off
rem Builds PodPC.exe with the C# compiler that ships with Windows (no SDK needed).
cd /d "%~dp0"
set F=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
set W=%WINDIR%\System32\WinMetadata
"%F%\csc.exe" /nologo /nowarn:1701,1702,618 /target:winexe /platform:x64 /optimize /win32icon:installer\podpc.ico /out:PodPC.exe ^
 /r:"%F%\WPF\PresentationFramework.dll" /r:"%F%\WPF\PresentationCore.dll" /r:"%F%\WPF\WindowsBase.dll" /r:"%F%\WPF\UIAutomationProvider.dll" /r:"%F%\WPF\UIAutomationTypes.dll" /r:"%F%\System.Xaml.dll" ^
 /r:"%F%\System.Windows.Forms.dll" /r:"%F%\System.Drawing.dll" /r:"%F%\System.Security.dll" /r:"%F%\System.Core.dll" ^
 /r:"%W%\Windows.Foundation.winmd" /r:"%W%\Windows.Devices.winmd" /r:"%W%\Windows.Storage.winmd" /r:"%W%\Windows.Media.winmd" ^
 /r:"%F%\System.Runtime.WindowsRuntime.dll" /r:"%F%\System.Runtime.dll" /r:"%F%\System.Runtime.InteropServices.WindowsRuntime.dll" ^
 /r:"%F%\System.IO.Compression.dll" /r:"%F%\System.Management.dll" /r:"%F%\System.ServiceProcess.dll" ^
 PodPC.cs AppAap.cs Aap.cs Glass.cs Audio.cs Diagnostics.cs Devices.cs DevicesPage.cs NewPods.cs NewPage.cs MorePage.cs Access.cs Updates.cs Comfort.cs MicStream.cs Pods.cs Hush.cs Links.cs Calls.cs PodMic.cs AirPodsMic.cs Aim.cs MicTests.cs SelfTest.cs
if errorlevel 1 exit /b 1
"%F%\csc.exe" /nologo /platform:x64 /optimize /out:hfp.exe hfp.cs
