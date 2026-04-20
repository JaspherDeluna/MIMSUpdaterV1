@echo off
cd /d "D:\MIMS Auto\src"
"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" ^
    /nologo /target:winexe ^
    "/out:D:\MIMS Auto\MIMS-Update.exe" ^
    /reference:System.dll ^
    /reference:System.Windows.Forms.dll ^
    /reference:System.Drawing.dll ^
    /reference:System.Data.dll ^
    /reference:System.Core.dll ^
    MimsUpdate.cs
echo Exit: %ERRORLEVEL%
