# Architecture

## Guiding Decision

Sakana is built as a **modular monolith**: a single WinUI 3 desktop process (`Sakana_Launcher.exe`) with clean layered project boundaries. Minecraft Java Edition runs as an isolated child process managed by the launcher.

WinUI 3 (Windows App SDK 2.7.0) on .NET 10 provides native Windows 11 presentation and performance while keeping the launcher engine decoupled in platform-neutral C# libraries.

## Dependency Direction

```mermaid
flowchart TD
    UI["Sakana.App\nWinUI 3 / XAML / ViewModels / i18n / Fonts / Velopack"] --> APP["Sakana.Application\nUse cases / Collaborators / 3D Skin Renderer"]
    APP --> DOMAIN["Sakana.Domain\nEntities / Records / Invariants"]
    INFRA["Sakana.Infrastructure\nSQLite / DPAPI Vault / Logging"] -. implements ports .-> APP
    MC["Sakana.Minecraft\nMojang / Loaders / Modrinth / Downloader / Process"] -. implements ports .-> APP
    HOST["Composition Root (App.xaml.cs)"] --> UI
    HOST --> INFRA
    HOST --> MC
```

The UI interacts with application services and ViewModels without touching SQLite, constructing raw JVM command lines, or spawning game processes directly.

## Solution Layout

```text
sakana-launcher/
├── Sakana.slnx
├── Directory.Build.props       # Single source of truth for CalVer (26.1.1) & GPL-3.0-or-later
├── global.json                 # Pinned .NET 10 SDK
├── .config/dotnet-tools.json   # Repo-local Velopack CLI (vpk 1.2.161)
├── scripts/
│   └── package-release.ps1     # Reproducible Setup.exe + Portable ZIP packager
├── .github/workflows/
│   └── release.yml             # Tag/manual CI build + Sigstore provenance attestations
├── src/
│   ├── Sakana.App/             # WinUI 3 shell, pages, ViewModels, i18n, Noto CJK fonts, Velopack
│   ├── Sakana.Application/     # LauncherService + extracted collaborators, 3D skin renderer, update checker
│   ├── Sakana.Domain/          # Immutable records, settings, instance/content/account models
│   ├── Sakana.Minecraft/       # Mojang/Fabric/Quilt/Forge/NeoForge adapters, Modrinth, parallel downloader
│   └── Sakana.Infrastructure/  # SQLite WAL store, Windows Credential Manager + DPAPI vault, redacting logger
├── tests/
│   └── Sakana.Tests/           # Self-contained unit & integration test suite (64+ checks)
└── docs/
```

## Refactored Core Collaborators (`Sakana.Application`)

To keep the core orchestration maintainable and testable, `LauncherService` delegates focused domains to cohesive collaborators:

- `ExternalArchiveAnalyzer`: multi-format archive inspection (`.mrpack`, CurseForge `manifest.json`, MultiMC/Prism, generic modpack ZIP inference, `.sakanapack`, `.minecraft` / PCL2 / HMCL).
- `DownloadTaskRegistry`: active/completed download task state transitions and listener notifications.
- `InstanceLogBufferManager`: per-instance buffered JSONL game console logging and safe file handle lifecycle.
- `InstanceLaunchSettingsValidator`: JVM argument, memory, window, and hook validation.
- `LocalStorageMaintenanceService`: disk usage breakdown and safe cache / `.part` / old-log cleanup.
- `MinecraftSkin3DRenderer`: pure-C# nearest-neighbor Z-buffered 3D skin, cape, and two-sided elytra software rasterizer.
- `GitHubReleaseUpdateChecker`: fallback GitHub Releases API checker supporting SemVer and CalVer (`26.1.1`).

## Core Workflows

### Install & Verify an Instance

`Create profile → resolve Mojang + loader metadata → bounded parallel download (in-flight SHA-1/SHA-512 via IncrementalHash + ArrayPool) → verify & atomically commit → extract Windows natives → run Forge/NeoForge installer (BelowNormal priority) when needed → ensure version-matched Java runtime → mark installed`

- `ParallelArtifactDownloader` uses bounded `Parallel.ForEachAsync` plus an independent low-concurrency local hash gate (2–4 threads) to keep CPU usage and fan noise low during large modpack downloads.
- `SakanaNetworkHandler` supports Automatic latency selection (Official vs BMCLAPI mirror) with a circuit breaker and encrypted HTTP/SOCKS5/System proxy routing.
- **Repair** forces full hash validation of game libraries, assets, and Java runtime components without modifying saves or configs.

### Launch a Game

`Select instance & verified Microsoft session → build Mojang/loader launch plan (with UTF-8 console flags & file:/// Log4j URI) → start javaw/java → decode UTF-8/GBK console streams losslessly & redact secrets → monitor exit code & update playtime/history → trigger crash diagnosis on non-zero exit`

## Data Layout

```text
Games\                   (beside current\ in installed and portable builds)
├── Sakana.db
├── ui-preferences.json
├── instances\<instance-name>\
│   ├── instance.json
│   ├── game\
│   │   ├── versions\  libraries\  mods\  resourcepacks\  shaderpacks\  saves\  screenshots\  logs\
│   ├── loader\
│   └── logs\game-console.jsonl
├── shared\assets\
├── runtimes\
├── downloads\
├── cache\
├── logs\
└── backups\
```

Startup resolves the configured custom location first. Otherwise, if `Games` does not already contain a store, startup checks the legacy defaults under `%LOCALAPPDATA%`. A migration copies into a staging folder on the destination volume, snapshots SQLite with committed WAL data, and renames the staged directory into place. The old directory remains available if copying fails. Windows MSIX keeps its default `Games` directory in package-local writable storage.

## Security & Secret Handling

- Primary sign-in uses Microsoft Public Client **OAuth 2.0 Authorization Code + PKCE (S256)** via the system browser and local loopback listener, with **Device Code Flow** as fallback.
- Refresh tokens and optional proxy credentials are protected via **Windows Credential Manager KEK + DPAPI (`CurrentUser`) + owner-only NTFS ACL**.
- Access tokens remain in memory only; `SensitiveDataRedactor` strips JWTs, Bearer tokens, Xbox/XSTS tokens, and proxy credentials from all logs and copied diagnostics.

## Localization & Typography (`Sakana.App`)

- `AppLocalizationCatalog` + `AppLocalizationTables` + `AppLanguageService` provide restart-free localization for **Follow System** plus 6 languages (`zh-CN`, `zh-TW`, `en-US`, `ja-JP`, `ko-KR`, `uk-UA`), traversing both the WinUI logical tree (reaching collapsed subpanels, flyouts, and ComboBoxes) and visual tree (including recycled `ItemsRepeater` templates).
- `AppFontService` bundles SIL OFL 1.1 Noto Sans/Serif CJK static OTFs + Noto Sans/Serif/Inter/IBM Plex Sans variable TTFs (44.18 MB total) while preserving monospace log fonts and Windows 11 system font as the default.

## Packaging & Zero-Dependency Deployment

- Release builds disable IL trimming (`PublishTrimmed=False`, preserving full reflection safety for `System.Text.Json` and WinRT projections) while keeping `PublishReadyToRun=True` for fast startup.
- Unpackaged Release builds enable both `SelfContained=true` (.NET 10 runtime) and `WindowsAppSDKSelfContained=true` (Windows App SDK 2.7 side-by-side). PE import verification confirms zero static imports of `vcruntime140.dll`, `msvcp140.dll`, or `WebView2`.
- `scripts/package-release.ps1` uses repo-local Velopack (`vpk 1.2.161`) to output both the single-file installer (`Sakana_Launcher_<ver>_<arch>_Setup.exe`) and Portable ZIP (`Sakana_Launcher_<ver>_win-<arch>.zip`), plus the GitHub Releases update feed (`releases.win.json` / `.nupkg`).
