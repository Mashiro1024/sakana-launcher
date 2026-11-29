# Product Brief

## Product Identity

- **Product name:** Sakana Launcher
- **Software name:** Sakana
- **Project identifier:** `SAKANA`
- **Executable:** `Sakana_Launcher.exe`
- **GitHub repository:** `Mashiro1024/sakana-launcher`
- **Versioning:** Calendar-Cycle Versioning `YY.Cycle.Patch` (first stable release: **`26.1.1`**)
- **License:** GNU General Public License v3.0 or later (`GPL-3.0-or-later`)
- **Platform:** Windows 11 (22000+)
- **Tagline:** A new way to play Minecraft.

Sakana is an independent, modpack-first Windows 11 launcher and customization workspace for Minecraft: Java Edition, built natively with WinUI 3 and .NET 10. Fluent design supplies native navigation, accessibility, theme/accent fidelity, and high-DPI ergonomics, while Sakana's own engine handles isolated instances, multi-format modpacks, advanced mod management, worlds/servers, and 3D skin/cape/elytra previews.

## Product Principles

1. **Native Windows 11:** Mica backdrop, Light/Dark/Follow-System themes, Windows accent colors, keyboard shortcuts (`Alt+Left`, `Ctrl+F`, `Ctrl+N`), drag-and-drop, and high-DPI sharpness.
2. **Clear & Honest:** Separate resolving, downloading, verifying, extracting, and ready states with real-time throughput telemetry and structured crash diagnostics.
3. **Reliable & Isolated:** Every instance lives in its own directory (`instances/<name>/game`) so modifying, updating, or repairing one pack never affects another.
4. **Private & Legitimate:** Microsoft OAuth 2.0 PKCE sign-in (with device-code fallback) for accounts owning Minecraft: Java Edition; no offline or cracked launch mode. Credentials are protected with Windows Credential Manager + DPAPI and redacted from all logs.
5. **Multilingual & Accessible:** Instant restart-free switching between Follow System and 6 languages (`简体中文（中国大陆）`, `繁體中文（中國台灣）`, `English`, `日本語`, `한국어`, `Українська`), plus selectable bundled SIL OFL 1.1 open-source fonts (Google Noto Sans/Serif CJK, Inter, IBM Plex Sans) alongside Windows 11's native system font.

## Feature Overview (`26.1.1`)

| Area | Capabilities |
| --- | --- |
| **Home** | Quick-continue hero card, compact instance overview, active game processes with live elapsed time, recent launch history, account/playtime/storage/mirror summary, and quick tools |
| **Instances (Library)** | Grid/List views, search, groups, tags, loader/state filters, sorting, saved filter views, custom icons, drag-and-drop import, desktop shortcuts (`--launch`), and selective instance cloning |
| **Instance Detail** | Unified workspace (`BreadcrumbBar` + `SelectorBar`) for version/loader editing (Release/Snapshot/Beta/Alpha), virtualized mod management (conflict detection, filter/sort, inspector, batch update, modlist export), resource/shader/data packs, worlds & atomic ZIP backups, server shortcuts & Quick Play, logs & crash reports, and per-instance launch settings |
| **Discover** | Online Modrinth search for modpacks, mods, resource packs, shaders, and world-scoped data packs with version/loader compatibility filtering |
| **Multi-Format Import & Export** | Auto-detecting local import for Modrinth `.mrpack`, CurseForge `manifest.json` `.zip` (pure local parsing + manual completion list), MultiMC/Prism `.zip`, generic `.zip` modpacks (layout/version/loader inference), Sakana `.sakanapack`, and `.minecraft` / PCL2 / HMCL folders; smart `.mrpack` export with automatic Modrinth SHA-512 matching |
| **Skins & Capes** | Interactive 360° nearest-neighbor 3D skin/cape/elytra studio, Classic/Slim switcher, official cape selector, local skin wardrobe (file / URL / Mojang username / drag-and-drop), and Mojang skin upload |
| **Downloads** | Unified task center with live bandwidth, bounded parallel download pool, in-flight SHA-1/SHA-512 verification, BMCLAPI mirror auto-selection with circuit-breaker fallback, cancel, and retry |
| **Logs & Screenshots** | Real-time UTF-8/GBK console streaming, Log4j2 XML parsing, level filtering, automated crash diagnosis, and full screenshot viewer |
| **Accounts** | Multi-account Microsoft OAuth 2.0 PKCE sign-in, session switching, and per-instance account binding |
| **Settings** | Theme, Follow System + 6-language UI, Noto CJK font picker, post-launch window behavior (`KeepOpen` / `MinimizeToTaskbar` / `MinimizeToTray`), global Java/memory/window/hook defaults, download mirrors & encrypted HTTP/SOCKS5 proxy, custom data directory migration, disk usage breakdown, cache cleanup, and Velopack in-app updates |

## Distribution (`26.1.1`)

Sakana ships two zero-dependency Windows 11 distributions (`SelfContained=true` + `WindowsAppSDKSelfContained=true`):

- **Single-File Installer (`Sakana_Launcher_26.1.1_x64_Setup.exe`)** via Velopack with desktop/Start Menu shortcuts and delta auto-updates.
- **Portable ZIP (`Sakana_Launcher_26.1.1_win-x64.zip`)** with clean root launcher stub (`current/` runtime isolation) and optional in-place updates.
