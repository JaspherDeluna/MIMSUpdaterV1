@echo off
setlocal
echo ============================================================
echo  MIMS Update Tool - Build
echo ============================================================

set CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
    echo ERROR: csc.exe not found at:
    echo   %SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
    echo   %SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe
    echo .NET Framework 4.0 may not be installed.
    pause & exit /b 1
)

echo Compiler: %CSC%
echo.

"%CSC%" ^
    /target:winexe ^
    /out:"..\MIMS-Update.exe" ^
    /reference:System.dll ^
    /reference:System.Windows.Forms.dll ^
    /reference:System.Drawing.dll ^
    /reference:System.Data.dll ^
    /reference:System.Core.dll ^
    MimsUpdate.cs

if %ERRORLEVEL%==0 (
    echo.
    echo ============================================================
    echo  BUILD SUCCESS
    echo  EXE: D:\MIMS Auto\MIMS-Update.exe
    echo ============================================================
) else (
    echo.
    echo BUILD FAILED - check errors above
)
endlocal
pause
