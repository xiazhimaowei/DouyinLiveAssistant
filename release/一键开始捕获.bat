@echo off
chcp 65001 >nul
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
set "OUT=%~dp0弹幕记录.txt"

echo.
echo 启动弹幕捕获器 1.4.5
echo   房间: %ROOM%
echo   时长: %MINS% 分钟 (0=不限)
echo   输出: %OUT%
echo.
start "" "%EXE%" -Room "%ROOM%" -Out "%OUT%" -Mins %MINS%
echo 已启动。首次使用请在界面勾选要感谢的事件类型（配置会自动保存）。
