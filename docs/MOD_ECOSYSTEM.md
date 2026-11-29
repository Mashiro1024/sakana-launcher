# Mod Ecosystem Architecture & Implementation Status

Sakana focuses on the **Modrinth online ecosystem** paired with **safe multi-format local modpack import**, staying strictly Windows 11 / WinUI 3 with Microsoft account authentication.

## Implemented Capabilities (`26.1.1`)

1. **Loader-Aware Instance Model & Verified Launchers**
   - Supports Vanilla, Fabric, Quilt, Forge (including modern 1.20.1 BootstrapLauncher), and NeoForge (1.21.1+).
   - Official installer JARs run with `BelowNormal` priority to minimize CPU/fan spikes; launch plans inject UTF-8 console flags, `file:///...` Log4j config URIs, and inherited client JAR `ignoreList` rules.
2. **Online Modrinth Discovery & Compatibility**
   - Dedicated `DiscoverPage` for modpacks, mods, resource packs, shaders, and world-scoped data packs with Minecraft version and loader filters, pagination, and sort orders.
3. **Unified Multi-Format Local Import (`ExternalArchiveAnalyzer`)**
   - Automatically detects and safely previews/imports:
     - Modrinth `.mrpack` (SHA-1/SHA-512 validation, optional client file picker, `overrides/` & `client-overrides/` precedence, ForgeCDN/Modrinth mirrors).
     - CurseForge `manifest.json` `.zip` (pure local parsing, custom `overrides` extraction, and manual mod completion list — zero CurseForge API dependency).
     - MultiMC / Prism Launcher `.zip`.
     - Generic `.zip` modpacks (automatic directory layout, Minecraft version, and loader inference from nested mod JARs).
     - Sakana `.sakanapack` portable instance backups.
     - Existing `.minecraft` / PCL2 / HMCL directories.
4. **Advanced Per-Instance Mod Management (`InstanceDetailPage`)**
   - Virtualized `ListView` with 150 ms debounced search and disk-stat metadata caching across `.jar` ↔ `.jar.disabled` toggles.
   - Parses Fabric (`fabric.mod.json`), Quilt (`quilt.mod.json`), Forge (`mods.toml`), NeoForge (`neoforge.mods.toml`), legacy `mcmod.info`, Jar-in-Jar wrappers, and `MANIFEST.MF` fallbacks.
   - Duplicate `ModId` conflict detection with quick-filter, status filter & sort, mod details inspector, batch SHA-512 Modrinth tracking, one-click missing dependency install/re-enable, selective checkbox batch updates (`old → new`), and Markdown/TXT modlist export.
5. **Smart `.mrpack` Export & Linked Updates**
   - Automatically identifies untracked local mods against Modrinth via SHA-512 before exporting `.mrpack` so packs stay compact and index-backed.
   - Linked Modrinth packs support previewing file diffs, creating isolated updated copies, or safe in-place updates with automatic backups and per-file conflict choices.
6. **Resource Packs, Shaders & Data Packs**
   - Per-instance listing, caching, formatting-code cleanup (`§`/PUA glyph stripping), drag-and-drop import, enable/disable, and removal. Data packs install into the selected save's `datapacks/` folder.

## Import Safety & Integrity Rules

- All archives and JSON manifests are treated as untrusted input: absolute paths, drive-prefixed paths, `..` traversal, and destination escapes are rejected.
- Downloads stage to `.part` files, compute SHA-1/SHA-512 in-flight via `IncrementalHash`, and commit atomically only after verification.
- Server-only files (`env.client == "unsupported"`) and `server-overrides/` are excluded from client instances; optional client files prompt the user.
- Existing `overrides/` edits are preserved during repairs.

## Product References

- [Modrinth App](https://modrinth.com/app) & [Modrinth `.mrpack` specification](https://support.modrinth.com/en/articles/8802351-modrinth-modpack-format-mrpack)
- [Prism Launcher](https://prismlauncher.org/)
- [HMCL](https://github.com/HMCL-dev/HMCL) & [PCL](https://github.com/Meloong-Git/PCL)
