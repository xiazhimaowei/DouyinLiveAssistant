@echo off
setlocal EnableExtensions EnableDelayedExpansion
cd /d "%~dp0"
title 弹幕捕获器 - 启动脚本生成器

echo ==========================================
echo   弹幕捕获器 - 启动脚本生成器
echo ==========================================
echo.
echo 本工具会逐项询问你的配置，然后生成一个启动脚本。
echo 以后双击生成的脚本，就会按你的配置自动运行。
echo.

set /p "ROOM=[1] 直播间链接或房间号: "
if "!ROOM!"=="" (
  echo 房间号不能为空，已取消。
  pause
  exit /b 1
)

set /p "MINS=[2] 捕获时长分钟数(0=不限,直接回车=0): "
if "!MINS!"=="" set "MINS=0"

echo [3] 自动感谢开关（输入 y 开启，其他一律关闭）
set /p "AW=  进场欢迎: "
set /p "AL=  点赞:     "
set /p "AG=  送礼:     "
set /p "AF=  关注/粉丝团/推荐/会员: "
set "FLAGS="
if /i "!AW!"=="y" set "FLAGS=!FLAGS! -AutoWelcome"
if /i "!AL!"=="y" set "FLAGS=!FLAGS! -AutoLike"
if /i "!AG!"=="y" set "FLAGS=!FLAGS! -AutoGift"
if /i "!AF!"=="y" set "FLAGS=!FLAGS! -AutoFollow"

set /p "OUT=[4] 弹幕记录文件名(直接回车=弹幕记录.txt): "
if "!OUT!"=="" set "OUT=弹幕记录.txt"

set "TARGET=%~dp0我的捕获配置.bat"
echo @echo off > "!TARGET!"
echo cd /d "%%~dp0" >> "!TARGET!"
echo start "" "%%~dp0dy_capture_1.4.5.exe" -Room "!ROOM!" -Out "%%~dp0!OUT!" -Mins !MINS!!FLAGS! >> "!TARGET!"
echo echo 已按你的配置启动弹幕捕获器（关掉本窗口不影响捕获）。 >> "!TARGET!"
echo pause >> "!TARGET!"

echo.
echo ==========================================
echo 已生成启动脚本：
echo   !TARGET!
echo 以后双击它即可按以上配置运行。
echo.
pause
