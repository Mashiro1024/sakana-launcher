# Roadmap and Decisions

## Phases

### 0. Foundation Preview — **Complete**

- WinUI 3 shell, Fluent design tokens, Mica backdrop, and responsive Light/Dark/System themes.
- Home, Library, Discover, Skins, Downloads, Logs, Screenshots, Accounts, and Settings navigation.
- SQLite WAL database with explicit schema migrations, structured logging, and Sakana data root.

### 1. Core Minecraft Engine — **Complete**

- Official Mojang metadata resolution, bounded parallel downloads with in-flight SHA-1/SHA-512 hashing, native extraction, and Repair verification.
- Full Vanilla, Fabric, Quilt, Forge (including modern 1.20.1 BootstrapLauncher), and NeoForge (including 1.21.1+) installation, launch planning, and verified end-to-end launching on Windows 11.
- Automatic system Java detection and on-demand Mojang Java runtime management (Java 8 / 16 / 17 / 21 / 25).
- Microsoft OAuth 2.0 PKCE + Device Code sign-in with Xbox/XSTS/Minecraft ownership verification and dual-layer Credential Manager + DPAPI vault.
- Lossless UTF-8 / GBK console decoding, Log4j2 XML parsing, playtime tracking, and automated crash diagnosis.

### 2. Instance Quality — **Complete**

- [x] File verification and non-destructive Repair for game files, loaders, and Java runtimes.
- [x] Global defaults and per-instance overrides for Java, auto/manual memory, JVM presets/arguments, environment variables, window size/fullscreen, and pre-launch/post-exit hooks.
- [x] Snapshots and historical (`old_beta` / `old_alpha`) version toggles plus in-place version & loader switching.
- [x] Rename, selective content cloning, desktop shortcuts (`--launch`), and `.sakanapack` full backup export/import.
- [x] World NBT metadata inspection, duplicate/rename/delete, atomic managed ZIP backup/restore, `servers.dat` discovery/import, and Quick Play compatibility checks.
- [x] Screenshot gallery with preview, copy, rename, and delete.

### 3. Mod Ecosystem — **Complete**

- [x] Modrinth online discovery for modpacks, mods, resource packs, shaders, and world-scoped data packs.
- [x] Unified multi-format local import: Modrinth `.mrpack`, CurseForge `manifest.json` `.zip` (pure local parsing + manual completion list), MultiMC/Prism `.zip`, generic `.zip` modpacks (layout/version/loader inference), `.sakanapack`, and `.minecraft` / PCL2 / HMCL folders.
- [x] Virtualized mod manager supporting Fabric, Quilt, Forge, NeoForge, Jar-in-Jar wrappers, and legacy `mcmod.info`, with metadata caching across `.jar` ↔ `.jar.disabled` toggles.
- [x] Advanced mod tools: duplicate `ModId` conflict detection, status filter & sort, mod details inspector, batch Modrinth SHA-512 tracking, one-click missing dependency install/re-enable, selective checkbox batch update, and Markdown/TXT modlist export.
- [x] Smart `.mrpack` export (auto-matching local JARs via Modrinth SHA-512 before packaging) and linked modpack diff/in-place updates with rollback backups.

### 4. Localization, Typography & Performance — **Complete**

- [x] Instant restart-free localization with **Follow System** plus 6 languages: `简体中文（中国大陆）`, `繁體中文（中國台灣）`, `English`, `日本語`, `한국어`, and `Українська`.
- [x] Bundled SIL OFL 1.1 open-source fonts (Google Noto Sans CJK & Noto Serif CJK static OTFs + Inter + IBM Plex Sans + Noto Sans/Serif Latin/Cyrillic variable TTFs, 44.18 MB total) alongside Windows 11 system font.
- [x] High-mod-count UI virtualization (`ModsListView`), debounced search, low-CPU hash gate, and `BelowNormal` loader installer priority.
- [x] Interactive 360° 3D skin, cape, and two-sided elytra studio + local skin wardrobe + Mojang upload.

### 5. Release Readiness (`26.1.1`) — **Complete**

- [x] Distribution channels finalized: **Velopack single-file installer** (`Sakana_Launcher_26.1.1_x64_Setup.exe`) and **Portable ZIP** (`Sakana_Launcher_26.1.1_win-x64.zip`), both self-contained for `.NET 10` and `Windows App SDK 2.7` with zero WebView2 or VC++ Redistributable dependencies.
- [x] Velopack delta auto-update integration (`AppUpdateService`) with `GitHubReleaseUpdateChecker` fallback.
- [x] Calendar-Cycle Versioning (`26.1.1`), `Sakana_Launcher.exe` binary naming, `GPL-3.0-or-later` license, reproducible packaging script (`scripts/package-release.ps1`), and GitHub Actions workflow with Sigstore attestations (`.github/workflows/release.yml`).

## Post-`26.1.1` Backlog

- Clean Windows 11 Sandbox / ARM64 real-hardware verification.
- Optional open-source code signing (e.g., SignPath.io or Microsoft Store MSIX channel) to eliminate Windows SmartScreen prompts on fresh downloads.
- [x] Reusable "装扮方案" for named resource-pack + shader combinations, with an apply preview and a reversible restore point.
- Cross-instance content sync.
- Multi-root game library support and custom protocol links (`sakana://`).

## Key Decisions Recorded

| Decision | Choice | Notes |
| --- | --- | --- |
| Product & Binary | Sakana Launcher / `Sakana_Launcher.exe` | Versioned via `Directory.Build.props` (`YY.Cycle.Patch`, starting `26.1.1`) |
| License | `GPL-3.0-or-later` | Protects open-source derivatives; compatible with all NuGet deps and SIL OFL 1.1 bundled fonts |
| OS & UI | Windows 11 / WinUI 3 + .NET 10 | Native Fluent UI, Mica backdrop, Windows App SDK 2.7.0 |
| Process Model | Modular monolith; game as child process | Core services decomposed into focused collaborators under `Sakana.Application` |
| Auth & Security | OAuth 2.0 PKCE + Device Code fallback | No offline/cracked mode; Credential Manager KEK + DPAPI + log redaction |
| Mod Ecosystem | Modrinth online + multi-format local import | Pure-local CurseForge `manifest.json` parsing without external CurseForge API |
| Distribution | Velopack `Setup.exe` + Portable ZIP | Self-contained `.NET 10` + `WindowsAppSDKSelfContained=true`; `PublishTrimmed=False`, `PublishReadyToRun=True` |
