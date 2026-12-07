# -*- coding: utf-8 -*-
"""用旧证书签名 MSIX（指纹 5413B523...，与 1.4.5 相同）"""
import subprocess

SIGNTOOL = r"C:\Program Files (x86)\Microsoft Visual Studio\Shared\NuGetPackages\microsoft.windows.sdk.buildtools\10.0.26100.1742\bin\10.0.26100.0\x64\signtool.exe"
MSIX = r"C:\Users\xiazhimaowei\Desktop\抖音直播助手\uwp\App\AppPackages\App_2.3.10.1_x64_Test\App_2.3.10.1_x64.msix"
THUMB = "5413B5234959E728C0A6047654A29CF96D6F34A2"

p = subprocess.run([SIGNTOOL, "sign", "/fd", "SHA256", "/sha1", THUMB, MSIX],
                   capture_output=True, text=True, encoding="utf-8", errors="replace")
print(p.stdout)
print(p.stderr)
print("EXIT:", p.returncode)

if p.returncode == 0:
    v = subprocess.run([SIGNTOOL, "verify", "/pa", MSIX],
                       capture_output=True, text=True, encoding="utf-8", errors="replace")
    print(v.stdout)
    print("VERIFY EXIT:", v.returncode)
