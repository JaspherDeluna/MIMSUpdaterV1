@echo off
"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" ^
  /target:winexe ^
  /out:"D:\MIMS Auto\MIMS-Update.exe" ^
  /reference:System.dll ^
  /reference:System.Windows.Forms.dll ^
  /reference:System.Drawing.dll ^
  /reference:System.Data.dll ^
  /reference:System.Core.dll ^
  "D:\MIMS Auto\src\MimsUpdate.cs"
