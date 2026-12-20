# Archive on Delete

[![Release](https://img.shields.io/github/v/release/thatsage/jellyfin-archive-on-delete?label=release)](https://github.com/thatsage/jellyfin-archive-on-delete/releases/latest)
[![CI](https://github.com/thatsage/jellyfin-archive-on-delete/actions/workflows/ci.yml/badge.svg)](https://github.com/thatsage/jellyfin-archive-on-delete/actions/workflows/ci.yml)
[![License: MIT (source)](https://img.shields.io/badge/license-MIT-blue)](LICENSE) [![Binaries: GPL-3.0](https://img.shields.io/badge/binaries-GPL--3.0-blue)](licenses/GPL-3.0.txt)
[![Jellyfin 12.4+ / 13](https://img.shields.io/badge/Jellyfin-12.4%2B%20%C2%B7%20tested%20on%2013-success)](#compatibility-and-limits)

**Free up disk space without losing your Jellyfin collection.**

Delete a title and Archive on Delete replaces its media file with a tiny (~3 kB)
stub — the library item, metadata and watch history stay. Delete it again to
remove the archived placeholder and its library entry for good; a small deletion
record remains, so the title can still be re-requested. Press Play on an archived
title to request it back through Radarr, Sonarr or Seerr. Movies, TV shows, anime,
whole seasons and entire series are supported; no modified clients are needed —
standard Jellyfin apps work as-is.

![Library grid: archived titles carry a centered ARCHIVED badge on a darkened poster](docs/images/library-grid.png)

> **Not a backup.** Archiving removes the original media file and leaves a small stub. Restoration depends on your providers having the content. Keep backups for anything you can't re-acquire.

## Installation

**Catalog (recommended):** Dashboard → Plugins → Repositories, add:

    https://raw.githubusercontent.com/thatsage/jellyfin-archive-on-delete/main/manifest.json

Install **Archive on Delete** from the catalog and restart Jellyfin.

**Manual:** download the zip from the [latest release](https://github.com/thatsage/jellyfin-archive-on-delete/releases/latest)
and extract `Jellyfin.Plugin.ArchiveOnDelete.dll` and `meta.json` into a folder of
your choice under `<data dir>/plugins/` — e.g. `ArchiveOnDelete` —
(`C:\ProgramData\Jellyfin\Server\plugins` on Windows, `/config/plugins` in Docker,
`/var/lib/jellyfin/plugins` on Linux package installs), then restart Jellyfin. On
Windows the plugin folder must stay writable by the service account: if the server
fails to start with an `UnauthorizedAccessException` on `meta.json`, grant modify
access to `NT AUTHORITY\NETWORK SERVICE` on that folder (the catalog installer
handles this for you).

## What deleting does

| Action | Result |
| --- | --- |
| Delete a title | File becomes a ~3 kB stub; space freed, item and history stay |
| Delete an archived title again | The archived stub is removed after verification and the library entry is deleted (a deletion record remains — still re-requestable); real media is protected from accidental deletion |
| Delete a season or series | Batch: every eligible episode is archived; a fully archived season/series has its stubs removed and its entry deleted on the second delete (histories and deletion records stay). Mixed selections keep everything |
| Bulk / multi-select delete | Same per-file rules and batch behaviour |
| Delete inside an excluded library | Normal Jellyfin delete |
| Delete on storage the server cannot reach | Refused, not executed |

Cleared directories are intentionally retained: the plugin does not remove directories or unrelated
files. In testing, empty or leftover directories were not re-indexed by normal library scans.

Archived titles keep their metadata and watch history. The item page shows a fixed notice above the original description, an `Archived` tag, a ` [Archived]` title suffix, and an optional poster badge; indicators are re-applied after refreshes and removed on verified restore. Changes use Jellyfin's native library notifications (no rescan, no client changes). When EVERY episode of a season or series is archived, the season/series itself carries the same indicators (poster badge included) - status is derived from its episodes, and the container indicators come off as soon as any episode is restored or new media is added.

![Item details: the ARCHIVED notice above the original description, the Archived tag and the Play button](docs/images/item-details.png)

## Restoring

- **Play to request:** a configured provider re-acquires the title (Radarr movies, Sonarr TV/anime; Seerr optional fallback). With no provider configured, Play cannot re-acquire - but it still restores from file evidence when the real file is already back (see manual restore).
- **Conservative by default:** the provider match is re-verified live; unknown or ambiguous matches are refused rather than guessed. Repeated plays do not create duplicate requests.
- **Manual restore:** dropping the real file back at the recorded path is detected automatically - detection depends on Jellyfin emitting item events during library scans (no polling, no background task). Pressing Play restores immediately from the same file evidence - no provider integration needed - when "Request restoration when playing archived videos" is enabled; the dashboard also reconciles when opened.
- **Renamed or duplicated replacement:** when the same title comes back under a different file name - or as an independent file next to a surviving stub - the plugin recognises it by native library metadata identity (same library, same provider ids; for episodes: same series identity and episode numbers) and retires the obsolete archive record, removing only a verified plugin stub. The replacement itself is never touched and no provider call is made; ambiguous, conflicting and identity-less matches are left alone, and genuine version groupings are never guessed between - a verified plugin stub at the recorded path is the sole exception, removed even when Jellyfin itself folds the pair into one version group.
- Playback stays unavailable until the real file is back.

## Configuration

Dashboard → Plugins → **Archive on Delete**. Settings persist across restarts/upgrades; an explicit *off* stays off.

| Setting | Default |
| --- | --- |
| Archive on delete | On |
| Library coverage | Every video library (new libraries included) |
| Only archive watched titles | Off |
| Request restoration when playing archived videos | On |
| Show an ARCHIVED badge on pictures | On (cosmetic; tag and notice still apply) |
| Hide archived content from recommendations, home-screen suggestions and the Latest rows | On (browsing, search, favorites and collections untouched; rows may come back shorter) |
| Radarr / Sonarr / Seerr (URL + API key) | Off until configured |
| Advanced: stub size, auto-stub age, path exclusions, marker text, re-monitor/search on unarchive | Conservative defaults |

The dashboard also lists archived/deleted titles with **Unarchive**, **Purge** and **Request again** (admin only).

## Compatibility and limits

- **Jellyfin 12.4+** (.NET 10). Tested on 12.4 and 13; CI runs on Windows and Linux.
- **Standalone:** no integration required unless configured. Provider-path identity checks refuse ambiguous matches (all sides must see the same library paths).
- **Limits:** a delayed delete retry can look like a second delete (delete once, wait for the response); archived titles are unplayable until restored.

## Development

Build, server API and regression harness (including CI coverage): [docs/DEVELOPER.md](docs/DEVELOPER.md).

## Licensing

Source code is MIT ([LICENSE](LICENSE)). Compiled plugin binaries are **GPL-3.0**: plugins link
against Jellyfin's GPLv3 NuGet assemblies, so the GPL applies to the compiled form (see the
[official plugin-template licensing guidance](https://github.com/jellyfin/jellyfin-plugin-template#licensing)).
Release zips include both license texts.

## AI-assisted development

Built with AI assistance under human direction (code/tests/docs AI-drafted; maintainer reviews and approves). Each release is gated by the CI regression suite; artifacts are checksummed.
