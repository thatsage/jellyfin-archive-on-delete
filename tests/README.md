# Archive on Delete regression harness

Synthetic, dependency-free regression tests for the plugin: every Jellyfin service is
a fake (`DispatchProxy` interfaces / `BaseItem` subclasses), every HTTP context is a
synthetic `DefaultHttpContext`, and every file lives in a disposable temp directory.
**Nothing here touches a real Jellyfin server, a real library, or production media** —
passing these checks is regression coverage, NOT a live integration test (the
"Not covered" section below lists what remains unverified).

## Requirements

- .NET 10 SDK — that is all.
- No Jellyfin installation needed: the default build compiles against the official
  Jellyfin 12.4 NuGet packages. To compile against a specific server's assemblies
  instead, pass `-p:JfDir="<Jellyfin server dir>"` (trailing separator optional).

## Run

```
dotnet run --project tests -v q          # official 12.4 NuGet references (default)
dotnet run --project tests -v q -p:JfDir="<Jellyfin server dir>"   # server assemblies
```

Expected output ends with a `=== N passed, 0 failed ===` summary (N varies by platform -
the platform checks exercise the real host filesystem).

Exit code is 0 only when everything passes (usable in CI — `.github/workflows/ci.yml`
runs this on ubuntu-latest and windows-latest).

## What is covered

- **Delete-to-stub lifecycle:** stub creation under the path lock, op-id revalidation,
  second-delete purge + entry-only removal + persisted tombstones (incl. tombstoned retries and bulk), journal commit/quarantine, crash
  reconciliation (recovered stubs, missing ≠ restored, foreign temp files preserved).
- **Authorization & scope:** admin vs non-admin delete semantics, tri-state auth probes,
  library-scope resolution (id + physical roots, case-aware boundaries), fail-closed
  refusals (unresolved scope, batch containers, storage probes), user-scoped per-child
  checks for season/series deletes.
- **Play-to-restore:** the `PlaybackStart` hook, provider identity verification (Radarr
  path-first movie identity; Sonarr episode-level + recorded SxxExx identity), Seerr
  movie/TV/anime fallback rules, honest failure reporting, retry semantics.
- **Platform compatibility:** OS-aware path comparisons, real case-differing files on
  POSIX, non-root permission failures, data-dir derivation + the atomic restart-safe
  legacy migration, proxy-safe settings page + 12.x web-client credential lookup,
  host-derived provider hints, no machine-specific literals anywhere.
- **Badges:** ARCHIVED pill compositing, stash/restore safety, cleanup honesty.
- **Container indicators:** fully archived series/seasons carry the leaf indicators (derived from episodes, no container registry entries); strip on restore/new child; user-authored markers (tags, suffix, notice) are never claimed or removed - a sidecar claim list proves per-marker ownership, notice self-heal is gated on that ownership, failed sidecar writes are retried on the next pass and pending claims still strip on a restore before the retry lands, and never-archived containers are left byte-identical.
- **Discovery filtering:** native suggestion rows (Suggestions, movie Recommendations, Latest, Resume, global NextUp + legacy variants) drop archived titles / fully archived containers; series-scoped NextUp is exempt; setting-off passthrough; browsing/search routes untouched.
- **Dashboard:** settings page behavior (prefill, Save gating, library discovery),
  status endpoints, honest standalone wording.

Harness fidelity notes: the default library fake is query-aware when given an `items:`
pool (`AncestorIds` via a generic parent-chain walk, `IncludeItemTypes`), and the user
fake is a registry with a permission-scoped `GetItemById` overload - so wrongly-scoped
queries and cross-user visibility boundaries fail instead of being silently absorbed.
Video/audio items carry the same persist overrides as the Movie family, giving their
persist-success path positive coverage.

## Not covered (needs a real server)

Live authentication against a real Jellyfin, whether Web / Android TV / Moonfin clients
actually expose Delete for authorized non-admin accounts, write-side Radarr/Sonarr/Seerr
behavior against live instances, production-shaped registry migration, filesystem race
behavior, and full Docker integration (volumes, PUID/PGID, container replacement,
reverse proxies).
