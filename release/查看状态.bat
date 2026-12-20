@echo off
setlocal EnableExtensions EnableDelayedExpansion
cd /d "%~dp0"
set "STATUS=%~dp0capture_status.txt"

echo ==========================================
echo   捕获状态
echo ==========================================
set "TOTAL=-" & set "SENT=-" & set "RUNF=0" & set "ST=尚未启动" & set "UPD=-"
if exist "!STATUS!" (
  for /f "usebackq tokens=1,2,3,4,5 delims=|" %%a in ("!STATUS!") do (
    set "TOTAL=%%a" & set "SENT=%%b" & set "RUNF=%%c" & set "ST=%%d" & set "UPD=%%e"
  )
)
if "!RUNF!"=="1" (set "RUN=运行中") else (set "RUN=未运行")
echo   状态    : !ST!
echo   捕获    : !TOTAL! 条
echo   已发送  : !SENT! 条
echo   更新时间: !UPD!
echo ==========================================
pause
