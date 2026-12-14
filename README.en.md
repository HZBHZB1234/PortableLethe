<div align="center">

# PortableLethe

**A single-player private-server framework for *Limbus Company* — private and official share one install; you pick one at launch**

[简体中文](README.md) · English

[![Framework version](https://img.shields.io/badge/version-v0.1.12-crimson)](https://github.com/HZBHZB1234/PortableLethe/releases/latest)
![Platform](https://img.shields.io/badge/platform-Windows%20x64-blue)

</div>

---

## What this is

*Limbus Company* is an online game that insists on a connection. The usual Lethe private-server setup redirects the game's requests to a private server; the cost is a second copy of the game, duplicate downloads whenever the private and official asset sets disagree, and server logic you cannot change. This project removes those costs.

| | Lethe private server (as usual) | This project |
|---|---|---|
| Disk usage | Two copies of the game (an extra 9 GB) | One copy + a 39 MiB framework |
| Assets | Sometimes out of sync with the official set, so switching re-downloads | Shares the local install and Unity cache — nothing is fetched twice |
| Server mods | Cannot be installed | Runs on your machine: drop in plugins, change the data |
| Network | Depends on an online server and CDN, which is sometimes slow | Connects to localhost: fast, and can run fully offline |

## Download and install

**Three steps:**

1. Download from [Releases](https://github.com/HZBHZB1234/PortableLethe/releases/latest)
2. Extract the zip into the **game root** (next to `LimbusCompany.exe`)
3. Launch the game from Steam (library page → Play)

The game directory looks like this afterwards:

```
Limbus Company\
  LimbusCompany.exe          ← untouched
  winhttp.dll                ← the launcher (our Doorstop fork)
  icon.ico                   ← project icon drawn by the start page / settings view
  doorstop_config.ini
  dotnet\                    ← CoreCLR used by the BepInEx host
  BepInEx\                   ← core / unity-libs / config / patchers / plugins
  PortableLethe\             ← runtime directory (settings, logs, server, static data)
  PortableLethe\official\    ← official-client mods (empty by default; a dll here adds the third start-page card)
```

The first private-server launch **takes 4–6 minutes longer**: BepInEx is generating the interop assemblies for this Unity version, and the prebuilt server package plus the .NET runtime still have to be downloaded.

## Playing

![Launcher](docs/pic/en.png)

A small panel appears on startup and decides how this run boots: vanilla, the private server,
or "Official + mods" (that third card only shows up once `PortableLethe\official\` holds a dll).

| | Play vanilla | Official + mods | Private server |
|---|---|---|---|
| BepInEx loaded | ❌ not at all | ✅ (only `PortableLethe\official\`) | ✅ (only `BepInEx\plugins\`) |
| Network | Same as official | Same as official | Localhost only (can run fully offline) |
| Save data | Official cloud | Official cloud | Local SQLite (`PortableLethe\data\`) |
| Mods | None | The ones you put in `PortableLethe\official\` | `Lethe.dll` and friends, synced for you |
| Account | Official account | Official account | Single user, no auth, no signup |

## Configuration

![Settings](docs/pic/settingEng.png)

Pressing **Settings** opens the settings dialog. The list below follows the dialog's order; the name in parentheses is the `PortableLethe\launcher.json` field, which you can also edit by hand:

- **Server port** (`ServerPort`, default `5180`) — the local server binds `127.0.0.1` only; pick another port if this one is taken.
- **Acceleration** (`AccelMode`, default `auto`) — `auto` routes by evidence (manifest direct → accelerator prefix, then region and capability probes once a download is real) / `proxy` prefers the prefix with direct as fallback / `direct` never accelerates.
- **Mod base URL** (`ModsBaseUrl`, default: the Lethe cloud) — where the common mods come from.
- **Server manifest** (`ServerManifestUrl`) — update source for the server package; defaults to this project's OpenLethe release.
- **Missing assets** (`AssetFetchMode`, default `cdn`) — `cdn` fetches a missing file from the official CDN; `local` trusts the disk cache only and errors when something is missing, **never touching the network**.
- **Other hosts** (`BlockUnknownHosts`, default `true`) — blocks every outbound request outside the three families (server manifest / API / assets); set it to `false` when troubleshooting.
- **Catalog source** (`AssetCatalogSource`, default `cdn`) — `cdn` uses the CDN copy, which matches what the official client sees; `bundled` uses the copy inside the game install, which is for offline use only, otherwise the client invents a few hundred MB of "content update".
- **Mod update policy** (`ModPolicy.<file name>`, default `auto`) — pick per mod: `auto` follows updates / `hold` freezes the current file / `untracked` means the framework never touches it; `Lethe.dll` is required and cannot be `untracked`.
- **Server auto-update** (`ServerUpdateMode`, default `on`) — upgrades only, never downgrades; `off` goes fully offline and uses whatever version is installed.
- **Launcher auto-check** (`FrameworkUpdateMode`, default `on`) — with `off` nothing is fetched at startup, but **Check for updates** in the dialog still works.
- **Language** (`Language`, default `auto`) — follow the system / `简体中文` / `English` / any tag you drop into `PortableLethe\i18n\` (the `README.md` in that folder lists every key).
- **Always on top** (`WindowTopMost`, default `false`) — with `true` the start page, the settings dialog, the update window and the save dashboard stay **above every other window** (the old behaviour); off by default, so any window can cover them. Saving applies it at once.

The remaining keys (`GeoEndpoints`, `ProbeBytes`, `RuntimeUrls`, `HealthTimeoutSeconds`, …) are routing and runtime details; see [`docs/02-使用说明.md`](docs/02-使用说明.md) (Chinese).

## Installing mods

Mods come in three kinds, and putting one in the wrong folder silently does nothing.

**Private-server mods (client plugins)** — same as any BepInEx private server, drop them into:

```
Limbus Company\BepInEx\plugins\
    YourMod.dll
```

- On startup the framework also syncs the handful of common mods listed under `Mods` in `launcher.json` (`Lethe.dll` and friends). To manage one yourself, set it to `untracked` under **Mod update policy** — the framework then stops checking, downloading, replacing and deleting it.
- `Lethe.dll` is required and accepts only `auto` / `hold`; if any file in `RequiredMods` is missing, the framework refuses to start rather than dropping you into a game you cannot log into.
- `PortableLethe.Redirect.dll` in that folder is the framework's own request-rewriting plugin — **do not delete it**.

**Official-client mods (only for vanilla)** — their own folder, which a private launch never reads:

```
Limbus Company\PortableLethe\official\
    YourMod.dll
```

- Only used when you pick **Official + mods** on the start page: BepInEx loads, only this folder is scanned, no local server runs, no request is rewritten, saves stay in the official cloud.
- The card appears only while this folder holds a dll; delete them and the page goes back to two cards.
- The framework never tracks, updates or deletes anything here, and the private mods in `BepInEx\plugins\` (`Lethe.dll`, `PortableLethe.Redirect.dll`) are never pulled into the official client.
- Like any BepInEx mod, configs are written to `BepInEx\config\` (shared by both modes).

**Server-side mods (DLL plugins)** — drop them into:

```
Limbus Company\PortableLethe\server\plugins\
    limto-schemacraft\                 ← subfolders are fine; the scan is recursive
      OpenLethe.LimtoSchemaCraft.dll
      LimtoSchemaCraft.Core.dll        ← the plugin's own private dependency, keep it alongside
```

- The host recursively scans **every** `*.dll` and instantiates each type implementing `OpenLethe.Plugins.IPlugin`; **no manifest file is needed**, and one DLL may hold several plugins.
- Disable: put `{"enabled": false}` in that subfolder, or rename the DLL to `*.dll.disabled`.

Examples: [limto-schemacraft](https://github.com/HZBHZB1234/limto-schemacraft) · [LimtoChess-CheatMenu](https://github.com/EpxilomDelta/LimtoChess-CheatMenu)

## Developer: build and release

```bat
:: launcher (needs MinGW gcc)
cd doorstop && build_mingw.bat

:: managed core + preloader patcher
cd core && dotnet build PortableLethe.Patcher\PortableLethe.Patcher.csproj -c Release

:: server package / framework package
powershell -File packaging\build-server.ps1 -Version 0.1.13
powershell -File packaging\build-pack.ps1  -Version 0.1.12

:: one-shot release (the two repos carry different version numbers: -Version / -PackVersion)
powershell -File packaging\release.ps1 -Version 0.1.13 -PackVersion 0.1.12 ^
    -ServerNotesFile packaging\notes\server-0.1.13.md ^
    -PackNotesFile packaging\notes\framework-0.1.12.md -SkipInterop
```

| Part | Location | Role |
|---|---|---|
| Launcher | `doorstop/` | fork of `NeighTools/UnityDoorstop`: start page, settings page, injection gate, self-update, i18n (native C) |
| Managed core | `core/PortableLethe.Core` | route selection, .NET runtime, server update, mod sync, server health check |
| Preloader hook | `core/PortableLethe.Patcher` | BepInEx preloader patcher that runs the core **before** plugins load (so a freshly updated mod takes effect on that same launch) |
| Request rewrite | `plugins/redirect` | rewrites the game's HTTP requests (server manifest / API / assets all point at localhost) |
| Packaging / tests | `packaging/` `tools/` | package and release; end-to-end and self-update verification scripts |

## License and disclaimer

- The release package contains modified LGPL components ([UnityDoorstop](https://github.com/HZBHZB1234/UnityDoorstop), [Il2CppInterop](https://github.com/HZBHZB1234/Il2CppInterop)); their sources are public in the forks linked here. If you redistribute, keep [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md) and the source links.
- The mods synced from the Lethe cloud at runtime (`Lethe.dll` and friends) belong to their authors and are not distributed with this package.
- Single-player / offline use only. Check for yourself how this relates to the game's terms of service; use at your own risk.
