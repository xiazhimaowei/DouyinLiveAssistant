# -*- coding: utf-8 -*-
"""构建 UWP 前端：调用 MSBuild 编译 App.csproj"""
import subprocess
import sys
import os

MSBUILD = r"C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\amd64\MSBuild.exe"
PROJ = r"C:\Users\xiazhimaowei\Desktop\抖音直播助手\uwp\App\App.csproj"

args = [
    MSBUILD, PROJ,
    "-t:Restore,Build",
    "-p:Configuration=Release",
    "-p:Platform=x64",
    "-p:AppxPackageSigningEnabled=false",
    "-v:m",
    "-nologo",
]

if len(sys.argv) > 1:
    args.append(sys.argv[1])

os.chdir(os.path.dirname(PROJ))
p = subprocess.run(args, capture_output=True, text=True, encoding="utf-8", errors="replace")
out = (p.stdout or "") + (p.stderr or "")
# 只输出关键行
lines = [l for l in out.splitlines() if l.strip()]
keywords = ("error", "警告", "错误", "Build succeeded", "已成功生成", "生成失败",
            "MSBUILD", "warning MSB", "error MSB", "->", "Appx", "Packaging")
for l in lines:
    if any(k.lower() in l.lower() for k in ("error", "错误", "失败", "成功生成", "build succeeded", "->")):
        print(l)
print("EXIT:", p.returncode)
