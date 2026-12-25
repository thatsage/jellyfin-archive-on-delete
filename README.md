# Archive on Delete

[![Release](https://img.shields.io/github/v/release/thatsage/jellyfin-archive-on-delete?label=release)](https://github.com/thatsage/jellyfin-archive-on-delete/releases/latest)
[![CI](https://img.shields.io/github/actions/workflows/ci.yml/badge.svg)](https://github.com/thatsage/jellyfin-archive-on-delete/actions/workflows/ci.yml)
[![License: MIT (source)](https://img.shields.io/badge/license-MIT-blue)](LICENSE) [![Binaries: GPL-3.0](https://img.shields.io/badge/binaries-GPL--3.0-blue)](licenses/GPL-3.0.txt)
[![Jellyfin 12.4+ / 13](https://img.shields.io/badge/Jellyfin-12.4%2B%20%C2%B7%20tested%20on%2013-success)](#compatibility-and-limits)

**Free up disk space without losing your Jellyfin collection.**

Delete a movie or episode and its media file is replaced with a tiny placeholder (~3 kB).
The title, metadata and watch history stay in your library.

Works with standard Jellyfin clients. No additional software required.

![Library grid: archived titles carry a centered ARCHIVED badge on a darkened poster](docs/images/library-grid.png)

> **Important:** Archiving removes the original media file. This is not a backup.

## How it works

| Action | Result |
| --- | --- |
| Delete | Archive the title and free disk space |
| Delete again | Remove the archived entry (a placeholder younger than ~1 minute is never purged) |
| Press Play | Request restoration through an optional integration (off by default) |
| Restore the original file | Automatically remove archive indicators |

Entire seasons, series and multiple selections are supported.

Archived titles remain browsable and searchable, with clearly marked posters and
descriptions. Fully archived seasons and series receive the same treatment.

![Item details: the ARCHIVED notice above the original description, the Archived tag and the Play button](docs/images/item-details.png)

## Installation

**Catalog (recommended):** Dashboard → Plugins → Repositories, add:

    https://raw.githubusercontent.com/thatsage/jellyfin-archive-on-delete/main/manifest.json

Install **Archive on Delete** from the catalog and restart Jellyfin.

<details>
<summary>Manual installation</summary>

Download the zip from the [latest release](https://github.com/thatsage/jellyfin-archive-on-delete/releases/latest)
and extract `Jellyfin.Plugin.ArchiveOnDelete.dll` and `meta.json` into a folder under
`<data dir>/plugins/` — `C:\ProgramData\Jellyfin\Server\plugins` on Windows,
`/config/plugins` in Docker, `/var/lib/jellyfin/plugins` on Linux package installs —
then restart Jellyfin.
</details>

## Restoring media

- **Manually** — replace the placeholder with the real file at its original path and
  filename. Jellyfin's next library scan detects the restoration.
- **Automatically** — configure Radarr, Sonarr or Seerr to request archived titles
  through the Play button ("Request restoration when playing archived videos",
  **off by default** — opt in). Multi-user caveat: ANY user who can play an
  archived title triggers the restore and spends provider quota, so enable it
  deliberately.

Renamed replacements can also be recognized when Jellyfin provides sufficient matching
metadata. Provider matches are verified against your library; ambiguous matches are
refused, never guessed.

Playback becomes available once the real file returns.

## Configuration

Dashboard → Plugins → **Archive on Delete**. Settings persist across restarts and upgrades.

| Setting | Default |
| --- | --- |
| Archive on delete | On |
| Library coverage | Every video library |
| Only archive watched titles | Off |
| Request restoration when playing archived videos | Off (opt-in) |
| Show an ARCHIVED badge on pictures | On |
| Hide archived content from recommendations and suggestions | On (browsing and search untouched) |
| Radarr / Sonarr / Seerr (URL + API key) | Off until configured |

Automatic background archiving (auto-stub age) is **off** by default. Advanced options
(stub size, path exclusions, marker text, provider re-monitor/search) keep conservative
defaults. The dashboard also lists archived titles with **Unarchive**, **Purge** and
**Request again** (admin only).

Library ids in the coverage settings must be valid GUIDs: an invalid entry blocks
archiving (deletes are refused, never guessed) until it is fixed.

## Compatibility and limits

- Jellyfin 12.4+ (.NET 10); tested on 12.4 and 13. Works standalone — integrations are optional.
- Only verified plugin stubs are ever removed; deletes on storage the server cannot reach
  are refused; deletes inside excluded libraries pass through to Jellyfin.
- Archived titles are unplayable until restored. A second delete only purges after a
  short age gate (~60 s), so a delayed retry of the first delete cannot destroy a
  placeholder that just appeared.
- Deleting an archived title a second time ("purge") leaves its empty or sidecar-only
  directories on disk. The plugin keeps those remnants out of the library, so purged
  titles do not reappear as empty shells on later scans — including while a re-requested
  title waits for its media — and they become visible again by themselves if real media
  returns. The directories are never deleted by the plugin; note that removing the
  plugin can expose the residual directories to the next scan. Uninstalling also leaves
  the placeholder files themselves on disk — they are no longer archive entries once the
  plugin is gone; delete them like any unwanted media.

<details>
<summary>Troubleshooting</summary>

- **Windows: the server fails to start with `UnauthorizedAccessException` on `meta.json`** —
  the plugin folder must stay writable by the service account: grant modify access to
  `NT AUTHORITY\NETWORK SERVICE` on it. The catalog installer handles this for you.
- **Archive indicators look stale after an upgrade** — run Dashboard → Plugins →
  Archive on Delete → **Repair archive indicators**. It re-derives the plugin's markers
  and badges; strictly cosmetic, admin only.
</details>

## Development and licensing

Build, server API and regression harness: [docs/DEVELOPER.md](docs/DEVELOPER.md).
Source is MIT ([LICENSE](LICENSE)); compiled binaries are GPL-3.0 because they link
Jellyfin's GPLv3 assemblies ([template guidance](https://github.com/jellyfin/jellyfin-plugin-template#licensing)).
