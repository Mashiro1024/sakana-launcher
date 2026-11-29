# Sakana Launcher `v26.1.1` Release Notes

> **2026 年首个正式版本（2026 Cycle 1, Release 1）**
> 面向 Windows 11 的独立开源 Minecraft: Java Edition 原生 WinUI 3 启动器。

---

## 下载选择 / Downloads

| 文件名 | 适用场景 | 运行环境依赖 |
| --- | --- | --- |
| **`Sakana_Launcher_26.1.1_x64_Setup.exe`** | **单文件安装版（推荐）**：基于 Velopack，双击快速安装、自动创建桌面与开始菜单快捷方式，支持后续版本启动器内一键增量更新 | **零外部依赖**（已自包含 .NET 10 + Windows App SDK 2.7，不向系统安装全局运行库，不依赖 WebView2 / VC++） |
| **`Sakana_Launcher_26.1.1_win-x64.zip`** | **绿色免安装便携版**：解压后直接运行，运行时文件位于 `current/`。启动器数据默认存放在 `%LOCALAPPDATA%\Sakana` | **零外部依赖**（同上，同样支持便携版原地检测/更新） |
| **`Sakana_Launcher_26.1.1_arm64_Setup.exe`** / **`Sakana_Launcher_26.1.1_win-arm64.zip`** | Windows 11 ARM64 的安装版和便携版 | 已自包含运行时，真机验收覆盖 x64 |

> 若需校验文件完整性，可核对对应架构的 `SHA256SUMS` 文件和 GitHub 构建来源证明。
> *提示：首次运行未商业签名的 `.exe` 时，Windows SmartScreen 可能会提示“未知发布者”，核对校验值后点击“更多信息 → 仍要运行”即可。*

---

## 核心功能亮点 / Highlights

### 1. 完整实例与加载器引擎
- 支持 **Vanilla / Fabric / Quilt / Forge / NeoForge** 独立隔离实例（包含现代 Forge 1.20.1 与 NeoForge 1.21.1+、快照版与 Beta/Alpha 历史版本）。
- 支持就地切换游戏版本与加载器、按类别勾选克隆实例、桌面快捷方式直启（`--launch`）、实例分组/标签/筛选视图与自定义图标。
- 自动检测本机兼容 Java，缺失时按版本需求自动下载对应 Mojang 官方 Java 运行时（Java 8 / 16 / 17 / 21 / 25）。

### 2. 多格式整合包导入与 Modrinth 在线生态
- 内置 **Discover（发现）** 页面，一站式浏览下载 Modrinth 整合包、模组、资源包、光影包与世界数据包。
- 统一自动识别导入：Modrinth `.mrpack`、CurseForge `manifest.json` `.zip`（纯本地解析 + 手动补齐清单）、MultiMC / Prism `.zip`、通用 `.zip` 整合包（自动推断目录结构、MC 版本与加载器）、Sakana `.sakanapack` 备份，以及 `.minecraft` / PCL2 / HMCL 目录。
- 支持智能导出 `.mrpack`（导出前自动通过 SHA-512 反查 Modrinth 索引）以及关联整合包差异预览与安全就地更新。

### 3. 进阶模组管理与流畅体验
- **虚拟化模组列表 + 磁盘元数据缓存**：246+ 模组秒开无卡顿，切换启用/停用零磁盘重读；完整解析 Fabric / Quilt / Forge / NeoForge / Jar-in-Jar 与旧版 `mcmod.info`。
- **进阶工具**：重复 `ModId` 冲突检测与一键筛选、状态筛选/排序、模组详情弹窗、批量 SHA-512 反查与缺失前置一键补装、勾选式批量更新（展示新旧版本差异）、导出 Markdown/TXT 模组清单。
- **低负载下载引擎**：有界并发下载、流式边下边算 SHA-1/SHA-512 校验、独立低并发哈希闸门、BMCLAPI / 官方源自动测速优选与熔断回退、支持 HTTP/SOCKS5/系统代理（凭据加密存储）。

### 4. 3D 皮肤、披风与鞘翅工坊
- 内置 360° 像素锐利 3D 预览（最近邻采样），支持经典/苗条模型切换、外层、行走姿态、官方披风与完整双面鞘翅展示。
- 支持本地皮肤衣柜（拖放 / 文件 / URL / Mojang 玩家名导入）与直接上传至正版账户。

### 5. 世界备份、服务器、日志与多语言
- 世界 NBT 信息读取、原子化 ZIP 备份与安全还原、`servers.dat` 导入及 Quick Play 直达。
- 实时日志支持 UTF-8，并兼容 Windows ANSI 与常见 GBK 输出。内置 Log4j2 XML 解析与崩溃自动诊断。
- **即时无重启多语言切换**：支持 **跟随系统语言** 及 **简体中文（中国大陆）**、**繁體中文（中國台灣）**、**English**、**日本語**、**한국어**、**Українська**。
- 游戏日志计数、退出状态和应用内通知随界面语言显示。实例名和游戏输出保留原文。
- 左侧导航展开和收起时，导航图标与账户头像位置对齐。
- 首次启动默认跟随 Windows 的深浅色设置，也可在「外观与行为」手动选择。
- **内置开源多语言字体（SIL OFL 1.1）**：默认跟随 Windows 11 系统字体，可选切换 Google Noto Sans/Serif CJK、Inter、IBM Plex Sans。

---

## 系统要求与说明 / Requirements & Notes

- **操作系统**：Windows 11（Build 22000 及以上）。
- **正版账号**：启动 Minecraft 需要拥有 Minecraft: Java Edition 的 Microsoft 正版账户（采用 OAuth 2.0 PKCE 浏览器安全登录，附设备代码备用；不提供离线/盗版启动）。
- **开源协议**：本软件源码采用 **GNU General Public License v3.0 or later (`GPL-3.0-or-later`)** 开源许可；内置字体采用 SIL Open Font License 1.1。
- Sakana Launcher 为独立第三方开源项目，非 Minecraft 官方产品，与 Mojang 或 Microsoft 无关。

---

## English Summary

**Sakana Launcher `v26.1.1`** is our first stable release of 2026 — a native Windows 11 WinUI 3 Minecraft: Java Edition launcher built on .NET 10.

- **Zero-Dependency Windows 11 Builds**: Both `Sakana_Launcher_26.1.1_x64_Setup.exe` (Velopack installer with delta auto-updates) and `Sakana_Launcher_26.1.1_win-x64.zip` (Portable) bundle `.NET 10` and `Windows App SDK 2.7` side-by-side — no global runtime installation, no VC++ Redistributable, and no WebView2 required.
- **Full Loader & Modpack Ecosystem**: Isolated Vanilla, Fabric, Quilt, Forge, and NeoForge instances; Modrinth discovery; multi-format local import (`.mrpack`, CurseForge `manifest.json` `.zip`, MultiMC/Prism, generic `.zip`, `.sakanapack`, `.minecraft`/PCL2/HMCL); smart `.mrpack` export.
- **Advanced Mod Management**: Virtualized mod list, duplicate `ModId` conflict detection, filter/sort, inspector, SHA-512 tracking, missing dependency auto-install, selective batch updates, and modlist export.
- **3D Skin, Cape & Elytra Studio**: Sharp nearest-neighbor 360° preview, local wardrobe, and official Mojang upload.
- **Multilingual & Open-Source Fonts**: Follow System + 6 languages (`简体中文（中国大陆）`, `繁體中文（中國台灣）`, `English`, `日本語`, `한국어`, `Українська`) and selectable SIL OFL 1.1 Google Noto CJK / Inter / IBM Plex Sans fonts.
- **Release checks**: The x64 portable package was tested with Microsoft sign-in and a Forge install and launch. ARM64 installer and portable builds are also available.
- **License**: `GPL-3.0-or-later`. Requires a legitimate Microsoft account owning Minecraft: Java Edition.
