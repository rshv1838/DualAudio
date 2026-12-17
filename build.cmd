@echo off
rem Builds a self-contained single-file DualAudio.exe into .\dist (needs the .NET 10 SDK).
setlocal
set RID=%1
if "%RID%"=="" set RID=win-x64
dotnet test tests\DualAudio.Core.Tests -c Release || exit /b 1
dotnet publish src\DualAudio -c Release -r %RID% --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o dist\%RID% || exit /b 1
echo.
echo Built dist\%RID%\DualAudio.exe
