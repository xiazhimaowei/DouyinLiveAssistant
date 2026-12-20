@echo off
setlocal EnableExtensions EnableDelayedExpansion
cd /d "%~dp0"

set "EXE=%~dp0dy_capture_1.4.5.exe"
set "STATUS=%~dp0capture_status.txt"
set "ROOM=%~1"
set "OUT=%~2"
set "MINS=%~3"
set "FLAGS=%~4"

if "!OUT!"=="" set "OUT=弹幕记录.txt"
if "!MINS!"=="" set "MINS=0"
set "OUTFILE=%~dp0!OUT!"

if not exist "%EXE%" (
  echo 未找到 dy_capture_1.4.5.exe，请把本脚本和 exe 放在同一目录。
  pause
  exit /b 1
)

if exist "!STATUS!" del "!STATUS!" /q 2>NUL
start "" "%EXE%" -Room "!ROOM!" -Out "!OUTFILE!" -Mins !MINS! !FLAGS!

echo ==========================================
echo   捕获已启动，正在读取软件状态
echo   房间  : !ROOM!
echo   输出  : !OUTFILE!
echo   提示  : 按 Ctrl+C 停止监控（不影响后台捕获）
echo ==========================================
echo.

:loop
  set "TOTAL=-" & set "SENT=-" & set "RUNF=0" & set "ST=正在启动..." & set "UPD=-"
  if exist "!STATUS!" (
    for /f "usebackq tokens=1,2,3,4,5 delims=|" %%a in ("!STATUS!") do (
      set "TOTAL=%%a" & set "SENT=%%b" & set "RUNF=%%c" & set "ST=%%d" & set "UPD=%%e"
    )
  )
  if "!RUNF!"=="1" (set "RUN=运行中") else (set "RUN=未运行")
  echo [!time!] 状态: !ST!  ^|  捕获: !TOTAL! 条  ^|  已发送: !SENT! 条  ^|  更新: !UPD!
  ping -n 4 127.0.0.1 >NUL
goto loop
