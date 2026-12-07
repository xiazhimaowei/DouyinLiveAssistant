@echo off
rem Douyin live chat capture GUI launcher.
rem Keep this .bat in the SAME folder as douyin_chat_capture_gui.ps1
rem NOTE: If antivirus deletes this file, add this folder to its whitelist.
setlocal
if not exist "%~dp0douyin_chat_capture_gui.ps1" (
  echo [ERROR] douyin_chat_capture_gui.ps1 not found in this folder.
  pause
  exit /b 1
)
if exist "%~dp0launcher_error.txt" del /q "%~dp0launcher_error.txt"
start "" powershell.exe -NoProfile -ExecutionPolicy Bypass -STA -WindowStyle Hidden -Command "try { & '%~dp0douyin_chat_capture_gui.ps1' } catch { $_ | Out-File '%~dp0launcher_error.txt' -Encoding utf8 }"
exit /b 0
