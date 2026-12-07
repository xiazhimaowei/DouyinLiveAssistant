# 直播间感谢助手（DouyinLiveAssistant）

一款 Windows 直播弹幕监听与自动感谢工具。实时捕获直播间弹幕、进场、关注、送礼、点赞等事件，按模板自动发送感谢话术，让主播不漏掉每一位观众。

> 📦 **微软应用商店直达**：[https://apps.microsoft.com/detail/9P99V54V5M60](https://apps.microsoft.com/detail/9P99V54V5M60)

## 主要功能

- **实时弹幕捕获**：通过 CDP（Chrome DevTools Protocol）对接 Edge / Chrome 浏览器，捕获直播间弹幕、进场、关注、送礼、点赞等事件
- **自动感谢**：按可自定义的话术模板自动发送感谢，支持昵称映射（观众称呼替换）、礼物数量识别、多条话术轮换
- **多主播配置**：每个主播独立保存一套配置，切换直播间自动套用
- **定时发送**：支持定时轮播话术
- **运行稳定**：捕获时长限制、断线自动重连、后台进程心跳自愈、崩溃留痕（agent_error.log）
- **历史记录**：弹幕与送礼记录本地留存，支持查看

## 版本说明

| 版本 | 形态 | 当前版本 | 获取方式 |
|------|------|----------|----------|
| **UWP 商店版**（推荐） | UWP + FullTrust Agent，.NET Native 编译 | 2.3.11.0 | [微软应用商店](https://apps.microsoft.com/detail/9P99V54V5M60) 安装，自动更新 |
| **UWP 离线侧载版** | 与商店版同源，本地签名 msix | 2.3.11.0 | 从本仓库 `release/` 目录下载 msix + 证书手动安装 |
| **v1 PowerShell 版** | 单文件 exe（由 PowerShell 脚本打包） | 1.4.5（历史终版） | 从本仓库 `release/` 目录下载 `dy_capture.exe`，或用 `v1-capture/` 源码自行构建 |

> 1.x 系列共发布 10 个版本（1.3.1 → 1.4.5），源码保留在 `v1-capture/` 目录，完整版本更新历史见 `v1-capture/README.txt`。

## 安装方法

### 微软应用商店版（推荐）

直接点击上面的商店链接，或在商店搜索"直播间感谢助手"安装，无需任何额外步骤。

### UWP 离线侧载版

1. 到 [Releases 发行版页面](../../releases) 下载 `DouyinAssistant_2.3.11.0_x64.msix` 和证书 `DouyinAssistantTest.cer`（证书只随 Release 附件发布，仓库内不存放）
2. 双击 `DouyinAssistantTest.cer` → 安装证书 → 选择"本地计算机" → 将证书放入 **"受信任的人"** 存储
3. 双击 msix 文件安装（需要 Windows 10 17763 及以上、x64 系统）

### v1 PowerShell 版（绿色单文件）

1. 到 [Releases 发行版页面](../../releases) 下载 `dy_capture_1.4.5.exe`
2. 直接双击运行，配置文件会生成在同目录
3. 如需 msix 封装版，下载 `DouyinChatCapture_1.4.5.0_x86_signed.msix` 并安装 Release 附件中的对应证书

## 目录结构

```
├── uwp/               # UWP 商店版源码（主力版本，2.3.11.0）
│   ├── App/           #   UWP 前端（XAML + C#）
│   ├── Agent/         #   FullTrust 后台进程（.NET 8，捕获引擎）
│   ├── build_app.py   #   一键构建脚本
│   └── sign_msix.py   #   侧载包签名脚本
├── v1-capture/        # v1 历史版源码（1.4.5，PowerShell）
├── release/           # 可安装产物（msix / exe，证书见 Releases 页附件）
└── tools/             # SDK 安装脚本
```

## 构建方法（UWP 版）

环境要求：Windows 10/11 x64、Visual Studio 2022 BuildTools（含"通用 Windows 平台构建工具"工作负载）、.NET 8 SDK、Windows 10 SDK（10.0.26100）。

```bash
cd uwp
python build_app.py                                  # 构建侧载测试包
python build_app.py "-p:UapAppxPackageBuildMode=StoreUpload"  # 构建商店上传包
python sign_msix.py                                  # 用本地测试证书签名侧载包
```

构建脚本会自动处理：NuGet 还原 → .NET Native 编译（Agent 走托管编译）→ 打包。商店包为 msixupload 格式，可直接上传到合作伙伴中心。

**已知坑**（供参考）：
- 商店包版本号第四段（修订号）必须为 0（如 2.3.11.0），由商店保留
- StoreUpload 打包映射可能遗漏 .NET Native 编译产物，交付前务必校验包内含 `DouyinAssistant.dll`
- .NET Native 编译器（ilc.exe）缺失时构建会静默产出缺主程序集的坏包

## 隐私

本工具仅在本地运行，不上传任何用户数据到第三方服务器。隐私政策见 `uwp/隐私政策.txt`。

## 免责声明

本工具为第三方辅助工具，与抖音官方无关，仅供个人学习与直播运营辅助使用。使用时请遵守平台规则，理性直播。
