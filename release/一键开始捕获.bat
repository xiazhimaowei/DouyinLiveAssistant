@echo off
setlocal EnableExtensions
cd /d "%~dp0"

set "EXE=%~dp0dy_capture_1.4.5.exe"
if not exist "%EXE%" (
  echo 未找到 dy_capture_1.4.5.exe，请把本脚本和 exe 放在同一目录。
  pause
  exit /b 1
)

if "%~1"=="" (
  set /p "ROOM=请输入直播间链接或房间号: "
) else (
  set "ROOM=%~1"
)
if "%~2"=="" (set "MINS=0") else (set "MINS=%~2")

echo 启动弹幕捕获器 1.4.5（带状态监控）
echo.
call "%~dp0捕获状态监控.bat" "%ROOM%" "弹幕记录.txt" %MINS% ""
