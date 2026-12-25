@echo off
setlocal
set "ROOT=%~dp0"
set "DIST_EXE=%ROOT%dist\RPHandStudio-Avalonia-win-x64\RPHandStudio.exe"

if exist "%DIST_EXE%" (
    start "" "%DIST_EXE%" %*
    exit /b 0
)

dotnet run --project "%ROOT%src\RpHand.Studio\RpHand.Studio.csproj" -- %*
