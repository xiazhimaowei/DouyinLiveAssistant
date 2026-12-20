# -*- coding: utf-8 -*-
"""
弹幕捕获器 1.4.5 脚本化操作（进阶版）
用法示例：
  powershell -ExecutionPolicy Bypass -File 捕获脚本.ps1 -Room 123456
  powershell -ExecutionPolicy Bypass -File 捕获脚本.ps1 -Room "https://live.douyin.com/123456" -Mins 60 -AutoWelcome -AutoGift
  powershell -ExecutionPolicy Bypass -File 捕获脚本.ps1 -Room 123456 -RestartHours 2 -Log 捕获日志.txt
"""
param(
  [Parameter(Mandatory=$true)][string]$Room,
  [string]$Out = "",
  [int]$Mins = 0,
  [switch]$AutoWelcome,
  [switch]$AutoLike,
  [switch]$AutoGift,
  [switch]$AutoFollow,
  [int]$RestartHours = 0,
  [string]$Log = ""
)

$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'dy_capture_1.4.5.exe'
if (-not (Test-Path $exe)) { throw "未找到 $exe" }

function Write-Log($msg) {
  $line = "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] $msg"
  Write-Host $line
  if ($Log) { Add-Content -Path $Log -Value $line -Encoding UTF8 }
}

if (-not $Out) { $Out = Join-Path $PSScriptRoot '弹幕记录.txt' }
$argsList = @('-Room', $Room)
if ($Out)  { $argsList += @('-Out', $Out) }
if ($Mins -gt 0) { $argsList += @('-Mins', $Mins) }
if ($AutoWelcome) { $argsList += '-AutoWelcome' }
if ($AutoLike)    { $argsList += '-AutoLike' }
if ($AutoGift)    { $argsList += '-AutoGift' }
if ($AutoFollow)  { $argsList += '-AutoFollow' }

if ($RestartHours -le 0) {
  Write-Log "启动捕获: $Room (时长 $Mins 分钟)"
  $p = Start-Process -FilePath $exe -ArgumentList $argsList -PassThru
  Write-Log "进程 PID=$($p.Id)，等待退出..."
  $statusFile = Join-Path $PSScriptRoot 'capture_status.txt'
  while (-not $p.WaitForExit(3000)) {
    $total='-'; $sent='-'; $st='正在启动...'; $upd='-'
    if (Test-Path -LiteralPath $statusFile) {
      try {
        $parts = (Get-Content -LiteralPath $statusFile -ErrorAction Stop) -split '\|'
        if ($parts.Count -ge 5) { $total=$parts[0]; $sent=$parts[1]; $st=$parts[3]; $upd=$parts[4] }
      } catch {}
    }
    Write-Log "状态: $st | 捕获: $total 条 | 已发送: $sent 条 | 更新: $upd"
  }
  Write-Log "进程退出，代码: $($p.ExitCode)"
} else {
  Write-Log "循环守护模式：每 $RestartHours 小时自动重启一次，Ctrl+C 停止"
  while ($true) {
    Write-Log "启动捕获: $Room"
    $p = Start-Process -FilePath $exe -ArgumentList $argsList -PassThru
    if ($p.WaitForExit($RestartHours * 3600 * 1000)) {
      Write-Log "进程提前退出，代码: $($p.ExitCode)，5 秒后重启"
      Start-Sleep -Seconds 5
    } else {
      Write-Log "运行满 $RestartHours 小时，关闭并重启"
      Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
      Start-Sleep -Seconds 5
    }
  }
}
