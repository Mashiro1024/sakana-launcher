# Sakana Launcher

Sakana is an independent Windows 11 launcher for Minecraft: Java Edition, built with WinUI 3 and .NET 10. It combines isolated instances, Modrinth discovery, multi-format modpack import, and advanced mod management. Choose between the modern Fluent layout and a Windows 95–inspired classic layout.

**AI development disclosure:** Sakana is developed with substantial assistance from AI tools.

> Sakana is not an official Minecraft product and is not approved by or associated with Mojang or Microsoft.

## Highlights

- **Isolated instances**: Create and manage Vanilla, Fabric, Quilt, Forge, and NeoForge instances with groups, tags, search, and custom icons.
- **Multi-format local import**: Auto-detect and import Modrinth `.mrpack`, CurseForge `manifest.json` `.zip` (local manifest parsing with optional automatic downloads when mirrors are available), MultiMC / Prism `.zip`, generic `.zip` modpacks (auto layout/version/loader inference), Sakana `.sakanapack`, and `.minecraft` / PCL2 / HMCL directories.
- **Advanced mod management**: Virtualized mod lists, duplicate `ModId` conflict detection, status filtering and sorting, mod inspector, selective batch updates, Markdown/TXT modlist export, and smart `.mrpack` export with automatic Modrinth SHA-512 matching.
- **Worlds, servers & media**: Per-instance world NBT inspection, atomic ZIP backup/restore, server list import with Quick Play, real-time UTF-8/GBK game logs with crash diagnosis, and a screenshot gallery.
- **Accounts & skin wardrobe**: Multi-account Microsoft OAuth 2.0 PKCE sign-in, 3D front/back skin/cape/elytra preview, and local skin wardrobe.
- **6 UI languages & open-source fonts**: Live switching between `简体中文（中国大陆）`, `繁體中文（中國台灣）`, `English`, `日本語`, `한국어`, and `Українська`, plus selectable SIL OFL 1.1 fonts (Google Noto Sans/Serif CJK, Inter, IBM Plex Sans) alongside the Windows 11 system font.
- **Zero-dependency distribution & updates**: Self-contained Velopack single-file installer (`Setup.exe` with delta updates) and Portable ZIP (`Sakana_Launcher.exe`).

See the [roadmap](docs/ROADMAP.md) for architecture and implementation notes.

## Classic layout

Open **Settings → Appearance & Behavior → Window layout** and select **Classic layout** (`经典布局`). The Explorer-style workspace includes a menu bar, an address bar, a folder tree for instance groups, and Details and Large Icons views. Single-click an instance to select it, or double-click an installed instance to launch it. Use the same setting to switch back to the modern layout.

Thanks to [2QingShui](https://github.com/2QingShui) for suggesting the Windows 95–style layout.

## Runtime & Zero-Dependency Notes (Windows 11)

Release builds produced by `scripts/package-release.ps1` are verified for clean Windows 11 (22000+) systems:

- **.NET 10 Runtime**: Bundled (`SelfContained=true`, includes `coreclr.dll` / `hostfxr.dll`). No preinstalled .NET runtime required.
- **Windows App SDK 2.7 Runtime**: Bundled side-by-side (`WindowsAppSDKSelfContained=true`, includes `Microsoft.ui.xaml.dll` / `Microsoft.WindowsAppRuntime.dll`). No external Windows App Runtime install required.
- **Visual C++ Redistributable**: Verified via PE import inspection — zero bundled binaries statically import `vcruntime140.dll` or `msvcp140.dll` (all use Windows 11's built-in Universal CRT).
- **WebView2 Runtime**: Not used and not required (sign-in uses the system browser with loopback OAuth; UI and 3D skin preview are fully native).
- **Bundled Fonts (SIL OFL 1.1)**: Visually optional when using `跟随系统默认` (Windows 11 system fonts), bundled to support offline built-in switching to Google Noto CJK / Inter / IBM Plex Sans (WinUI 3 requires local `ms-appx:///Assets/Fonts/` files).

## Versioning

Sakana uses Calendar-Cycle Versioning (`YY.Cycle.Patch`, configured in `Directory.Build.props`):

- `26.1.1` — 2026, 1st release cycle, 1st stable release
- `26.1.2` — bugfix release in the same cycle
- `26.2.0` — 2nd release cycle of 2026
- `27.1.0` — 1st release cycle of 2027

## Build & Package from Source

### Requirements (Development)

- Windows 11
- .NET 10 SDK
- WinUI 3 / Windows App SDK 2.7

### Run locally

Open `Sakana.slnx` in Visual Studio, or run from PowerShell:

```powershell
Set-Location .\src\Sakana.App
dotnet run
```

### Build Velopack Setup.exe + Portable ZIP

```powershell
.\scripts\package-release.ps1 -Runtime win-x64
```

Outputs `Sakana_Launcher_<version>_x64_Setup.exe`, `Sakana_Launcher_<version>_win-x64.zip`, the Velopack update feed (`releases.win.json` / `.nupkg`), and `SHA256SUMS-win-x64.txt` under `artifacts\releases\win-x64\`.

### Game data

In the installed and portable builds, the launcher uses two folders under the same directory:

```text
Sakana_Launcher
├── current    Program files
└── Games      Instances, worlds, mods, settings, and shared files
```

The standard installation uses `%LOCALAPPDATA%\Sakana_Launcher\Games`. A portable ZIP uses `Games` beside its own `current` folder. MSIX installations use their writable local app data folder.

On the first launch after upgrading, Sakana copies the legacy default data from `%LOCALAPPDATA%\Sakana` (or `%LOCALAPPDATA%\Aurora`) and activates `Games` when the copy is complete. It keeps the source files and honors any custom data location you already selected. To see the active location, open **Settings → Local Data**.

A fresh installation requires a new or empty folder; it does not adopt an existing non-empty game data folder. Choose a different program folder, then use **Settings → Local Data** to select your existing data if needed.

The Windows uninstall dialog keeps `Games` by default, including worlds, mods, and settings. During uninstall it moves `Games` into the adjacent `Sakana_Launcher.SakanaData` folder. Running Sakana Setup again for the same install location restores `Games` before the launcher starts. You can explicitly confirm deletion in the uninstall dialog. Silent uninstall keeps game data. Back up `Games` before using an older release installer or its updater.

## Project Documentation

- [Product brief](docs/PRODUCT_BRIEF.md)
- [Architecture](docs/ARCHITECTURE.md)
- [Roadmap and decisions](docs/ROADMAP.md)
- [Microsoft account setup](docs/ACCOUNT_SETUP.md)
- [Mod ecosystem](docs/MOD_ECOSYSTEM.md)

## Privacy and Accounts

Sakana requires a Microsoft account that owns Minecraft: Java Edition before launching the game. It does not offer offline or cracked launching. Refresh credentials and optional proxy credentials are protected for the current Windows user with Windows Credential Manager + DPAPI.

## License

Sakana's own source code is licensed under the **GNU General Public License v3.0 or later (`GPL-3.0-or-later`)** — see [LICENSE](LICENSE).

Third-party NuGet packages, bundled SIL OFL 1.1 fonts (`src/Sakana.App/Assets/Fonts/LICENSES.txt`), and external services remain subject to their respective licenses and terms.

## Third-party Services

Sakana uses Mojang/Microsoft services for Minecraft metadata, game files, Java runtime components, and account verification, and Modrinth for online mods and content. The default download setting tries official sources before mirrors. The mirror setting prefers BMCLAPI for game files and loaders and MCIM for Modrinth browsing and CurseForge files that allow third-party distribution. CurseForge files with missing permissions, download information or verification remain in the manual list. Opening a manual CurseForge file link can use CFWidget or MCIM to resolve the public project ID. Each provider's terms apply when using its services.
