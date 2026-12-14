@echo off
setlocal
cd /d "%~dp0.."
echo 正在发布绿色版（自包含、单文件，首次需要联网下载运行时包）...
dotnet publish "src\ZlibGui.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "portable-single"
if errorlevel 1 (
  echo.
  echo 发布失败：请确认已安装 .NET 10 SDK 且能访问 nuget.org，然后重试。
  pause
  exit /b 1
)
if exist "zlib.exe" copy /y "zlib.exe" "portable-single\zlib.exe" >nul
echo.
echo 完成！绿色版已生成到：%~dp0..\portable-single
echo 请把上游 zlib.exe（https://github.com/heartleo/zlib/releases）放到 zlib-gui.exe 同目录。
pause
