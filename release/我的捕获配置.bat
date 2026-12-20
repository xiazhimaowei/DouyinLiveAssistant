@echo off
cd /d "%~dp0"
start "" "%~dp0dy_capture_1.4.5.exe" -Room "https://live.douyin.com/55968615072" -Out "%~dp0弹幕记录.txt" -Mins 0 -AutoLike -AutoGift -AutoFollow
echo 已按你的配置启动弹幕捕获器（关掉本窗口不影响捕获）。
pause
