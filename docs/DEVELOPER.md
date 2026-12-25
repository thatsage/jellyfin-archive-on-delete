# Developer documentation

Build, test, API and implementation notes. User-facing docs: [README](../README.md).

## Build

`./build.ps1` — needs only the .NET 10 SDK; compiles against the official Jellyfin 12.4 NuGet
packages by default. `DOTNET` overrides the SDK executable; `JF_PLUGINS` copies the built dll into
a plugins folder; `-Package` builds `dist\ArchiveOnDelete_<version>.zip` (dll + meta.json + MIT
LICENSE + licenses/GPL-3.0.txt); `-p:JfDir="<server dir>"` compiles against a specific server's
assemblies (e.g. a Jellyfin 13 install). Restart Jellyfin after installing.

## Tests

`tests/` is a synthetic regression harness: faked Jellyfin interfaces + disposable temp files,
no server needed (expected output and platform differences: [tests/README.md](../tests/README.md)).
CI runs it on ubuntu-latest and windows-latest for pushes to `main`/`test` and pull requests.

```
dotnet run --project tests -v q                                # official 12.4 packages
dotnet run --project tests -v q -p:JfDir="<Jellyfin server dir>"   # server assemblies
```

[tests/README.md](../tests/README.md) defines the exact coverage boundary — these
are regression checks, not integration tests.

## Server API (relative to the Jellyfin base URL)

- `GET /ArchiveOnDelete/Candidates?all=false` — eligible titles available to archive
- `GET /ArchiveOnDelete/List` — registry (archived / restored / tombstoned)
- `POST /ArchiveOnDelete/Stub` / `StubBatch` — archive one title or a batch
- `POST /ArchiveOnDelete/Unstub` — remove the stub; item awaits restoration; re-marks in Radarr/Sonarr and presses the targeted search when configured
- `POST /ArchiveOnDelete/Reacquire` — re-request a purged title (once per title)
- `POST /ArchiveOnDelete/Purge`, `ResolveCorruption` — admin: remove / clear a registry-journal lockout
- `GET /ArchiveOnDelete/Status` — plugin state incl. Seerr reachability

All management endpoints are Administrator-only; the delete filter itself rides on
the caller's existing native delete permission.

## Implementation notes

- **Stub format:** versioned magic line (`JELLYFIN-STUBBER v1 <opId>`) plus a marker (original
  filename, size, watchers, date). Stubs are positively identifiable, never by
  size alone; the magic prefix must not change.
- **Fail-closed probe:** only a confirmed absence (FileNotFound) authorizes a
  native delete; DirectoryNotFound, permission errors, offline volumes and probe
  failures read "uncertain" and refuse. The same probe guards entry removal
  (uncertain storage keeps the entry). A non-GUID entry in the library coverage /
  exclusion settings makes scope unresolvable the same way - deletes refuse, never guess.
- **Two-delete lifecycle:** the first delete archives; the second purges verified
  stubs (never a placeholder younger than the purge-age gate - a delayed retry of the
  first delete must not destroy fresh stubs) and removes the library entry entry-only (`DeleteItem(item,
  DeleteFileLocation=false)` — Jellyfin cascades descendant entry removal and
  internal-metadata cleanup but skips all media-file deletion). Tombstoned/
  missing-file retries remove the leftover entry entry-only; entry-removal
  failures are reported honestly (entry kept, retryable); media that reappeared
  under a container keeps its entries; purged directories are retained (no
  directory cleanup - see the residue rule below).
- **Residue rule:** purges leave empty or sidecar-only directories behind, which a
  later scan would re-import as empty Series/Season/Movie shells. `ResidueIgnoreRule`
  (an `IResolverIgnoreRule` export) suppresses only positively identified remnants:
  candidates derive from existing deletion records alone (the recorded path's directory
  plus ancestors, stopping below the first library root - no registry expansion, no new
  persisted state), and a candidate is hidden only while everything beneath it is empty,
  a known sidecar, or an empty/sidecar-only subdirectory. Real media, unknown files,
  reparse points, inaccessible storage and depth overflow all fail open (visible); the
  index rebuilds only when the registry changes (in-memory version counter, never a
  per-call registry scan). The rule never mutates the filesystem - its only IO is one
  read-only stat per entry under candidate directories (and on candidates only);
  real-time monitoring is unaffected (it consults only the file-based `.ignore` rule),
  and visibility returns by itself when media returns. Candidates cover both
  purged-title states, `deleted` and `re-requested`: a re-requested title whose media
  has not arrived yet keeps its shell-only directory hidden instead of re-importing an
  empty shell in the wait (without the extension the shell re-imports immediately;
  returned media still makes the directory visible at the next resolution, so
  reacquisition is unaffected). Removing the plugin can re-expose the residual
  directories to the next scan.
- **Indicators:** ` [Archived]` suffix, `Archived` tag and a fixed description notice —
  applied idempotently, re-applied after refreshes, removed on verified restore
  (only a plugin-added tag goes; user tags/description untouched). The notice
  never queries providers; the original description stays verbatim underneath.
  The picture badge is separate cosmetics, re-stamped at startup from the stashed
  original — never double-darkened.
- **Notifications:** normal archive persists metadata, so Jellyfin's own chain
  tells clients; purge/unstub raise the same native chain best-effort (no rescan,
  no session code); refusals raise nothing.
- **Journal + registry:** intent journaled before the file swap, reconciled at
  startup; corruption is quarantined (`*.corrupt-*`) and destructive ops stay blocked until an
  admin restores the file and calls ResolveCorruption.
- **Concurrency:** per-file lock with fresh state reload; concurrent operations
  defer instead of racing; playback is never blocked.
- **Paths/OS:** case-insensitive on Windows, case-sensitive on Linux; 8.3
  expansion Windows-only.
- **Data:** registry, journal and badge stash live in
  `{data dir}/plugins/Jellyfin.Plugin.ArchiveOnDelete` on every platform; older-install data is
  copied atomically once (sources kept, rollback-safe).
- **Scheduled tasks:** auto-stub old watched titles (off by default).
- **Restore detection:** manual/provider restores are detected from Jellyfin's own item
  events (ItemUpdated for re-resolved titles during library scans, ItemAdded when a
  purged title is re-resolved) using the same evidence checks and per-path locking as
  reconciliation - no polling, no watchers; startup, the dashboard and Play remain the
  immediate paths.
- **Replacement identity matching:** when the same title comes back under a different
  file name - or as an independent file next to a surviving stub - it is matched by
  native library metadata identity (same library, same provider ids; for episodes:
  same series identity and episode numbers); the obsolete archive record is retired
  and only a verified plugin stub is removed. The replacement itself is never touched
  and no provider call is made; ambiguous, conflicting and identity-less matches are
  left alone, and genuine version groupings are never guessed between - a verified
  plugin stub at the recorded path is the sole exception, removed even when Jellyfin
  itself folds the pair into one version group.

## Optional Docker smoke test

1. `docker run -d --name jellyfin-aod -p 8096:8096 -v /srv/jellyfin/config:/config -v /srv/media:/data/media jellyfin/jellyfin:12.4`
2. Finish the wizard, install the plugin (catalog, or drop dll + meta.json into
   `/srv/jellyfin/config/plugins/ArchiveOnDelete/`) and restart.
3. Add a library on `/data/media`, delete a movie → stub + `registry.json`; delete again →
   purge + entry removal (tombstone kept, re-requestable). Replace the container (same volumes) → library, history, stubs intact.

Gotchas: the container user must write `/config` and the media mount; give Jellyfin and the
providers the same media path for the same host folder; never delete the config
volume on container replacement.
