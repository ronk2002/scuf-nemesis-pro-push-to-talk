# Builds "Z Push to Talk.exe" in this folder using the C# compiler included with Windows.
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /target:winexe /platform:x64 /optimize+ /win32icon:"$PSScriptRoot\z.ico" /out:"$PSScriptRoot\Z Push to Talk.exe" `
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll "$PSScriptRoot\ZPushToTalk.cs"