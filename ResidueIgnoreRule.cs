using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Resolvers;
using MediaBrowser.Model.IO;

namespace Jellyfin.Plugin.ArchiveOnDelete;

/// <summary>
/// Suppresses the directory remnants a purge leaves behind (empty or sidecar-only
/// directories under a tombstoned record's path) so a later library scan does not
/// re-import them as empty Series/Season/Movie shells - the resurrection this
/// plugin's purges used to cause.
///
/// Design constraints (v1.3.2):
/// - Candidates come ONLY from existing deletion records (registry states
///   "deleted" and "re-requested" - a purged title whose re-request was accepted
///   keeps its directory remnant until the media lands, and an empty/sidecar-only
///   directory would re-import as a shell in the wait): the recorded path's
///   containing directory plus its ancestors up to (never including) a library
///   root. No registry expansion, no new state.
/// - A candidate is hidden only while it is positively a remnant: every entry
///   beneath it is empty, a known sidecar (nfo/image/subtitle), or an empty or
///   sidecar-only subdirectory. Anything else - media, unknown files, reparse
///   points, inaccessible storage, deep trees - stays VISIBLE (fail open).
/// - Reacquisition is automatic: real media present => not a remnant => visible
///   at the next resolution. Nothing is written to the media tree; no files,
///   no .ignore, no tasks, no polling, no settings.
/// - The candidate index is rebuilt when the registry changes (version counter)
///   OR when the root-recheck window elapses: GetVirtualFolders is disk enumeration
///   per call and this rule runs for EVERY directory of EVERY scan, so root drift is
///   re-enumerated at most once per RootRecheckIntervalMs window - never per
///   directory. Drift is rare and late detection is safe (a candidate set built on
///   a slightly stale root is no wider than before the change). The per-resolver-call
///   hot path is one version probe plus one clock read; the candidate probe itself
///   stays one dictionary hit. When root discovery fails (throw/null/zero roots) NO
///   index is built or widened: candidates stay inside confirmed library boundaries,
///   directories stay visible, and the next window retries on its own - no registry
///   mutation involved.
/// </summary>
public class ResidueIgnoreRule : IResolverIgnoreRule
{
    /// <summary>Sidecar file types that never carry media. A directory whose
    /// entries are all (recursively) empty/sidecar is a remnant. Deliberately a
    /// small, unambiguous set: anything unknown keeps the directory visible.</summary>
    private static readonly HashSet<string> SidecarExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".nfo", ".jpg", ".jpeg", ".png", ".webp", ".tbn", ".gif", ".svg", ".bmp",
        ".srt", ".ass", ".ssa", ".sub", ".idx",
    };

    private const int MaxDepth = 16;
    private const int MaxAncestors = 32;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly StubRegistry _registry;
    private readonly ILibraryManager _library;

    /// <summary>Root re-enumeration window in monotonic ms: GetVirtualFolders does
    /// disk enumeration per call and EnsureIndex runs for every scanned directory,
    /// so root drift is picked up at most once per window - the per-call hot path
    /// must never enumerate.</summary>
    internal const long RootRecheckIntervalMs = 30_000;

    private volatile HashSet<string> _candidates = new(PathComparer);
    private long _indexedVersion = long.MinValue;
    private long _nextRootRecheckMs; // deadline (ClockMs) for the next root re-enumeration; 0 = due immediately
    private long _failedVersion = long.MinValue; // A8: version whose last build attempt FAILED (throttles doomed retries; Volatile-accessed)
    private readonly object _rebuildLock = new();

    /// <summary>Test/inspection seam: monotonic milliseconds (default: system tick clock).</summary>
    internal Func<long> ClockMs { get; set; } = () => Environment.TickCount64;

    public ResidueIgnoreRule(StubRegistry registry, ILibraryManager library)
    {
        _registry = registry;
        _library = library;
    }

    /// <summary>Test/inspection seam: the current candidate set (normalized).</summary>
    internal HashSet<string> CandidatesForTest => _candidates;

    public bool ShouldIgnore(FileSystemMetadata fileInfo, BaseItem parent)
    {
        try
        {
            if (fileInfo == null || !fileInfo.IsDirectory || !fileInfo.Exists) return false;
            EnsureIndex();
            var candidates = _candidates;
            if (candidates.Count == 0) return false;
            if (!candidates.Contains(Normalize(fileInfo.FullName))) return false;
            // The candidate directory ITSELF must not be a link: GetFileSystemEntries
            // would follow a junction sitting at the candidate and judge the target
            // through it. One stat, on a candidate hit only.
            if ((File.GetAttributes(fileInfo.FullName) & FileAttributes.ReparsePoint) != 0) return false;
            return IsRemnant(fileInfo.FullName, 0);
        }
        catch
        {
            return false; // never hide on doubt
        }
    }

    private void EnsureIndex()
    {
        var version = _registry.Version;
        // Hot path: one version probe + one clock read. Root enumeration (disk work)
        // and any rebuild happen only when the registry changed OR the recheck window
        // elapsed - never per scanned directory. A FAILED build counts as "handled" for
        // its version too (A8): the retry is throttled to the next window instead of
        // re-running for every scanned directory.
        if ((Volatile.Read(ref _indexedVersion) == version || Volatile.Read(ref _failedVersion) == version) && !RootRecheckDue()) return;
        lock (_rebuildLock)
        {
            version = _registry.Version;
            // Re-check under the lock BEFORE any disk work: another thread may have
            // completed (or failed) the very build this thread came to do.
            if ((Volatile.Read(ref _indexedVersion) == version || Volatile.Read(ref _failedVersion) == version) && !RootRecheckDue()) return;
            var roots = LibraryRoots();
            if (roots == null)
            {
                // Boundary unconfirmed: keep the last good set; back the retry off to the
                // next window so a persistently throwing lookup cannot tax every directory.
                Volatile.Write(ref _nextRootRecheckMs, ClockMs() + RootRecheckIntervalMs);
                return;
            }
            if (!TryBuildCandidateSet(roots, out var set))
            {
                // A8: build failed - stamp the failed version AND back the retry off to the
                // next window. Without the stamp, every subsequent scanned directory would
                // re-run the doomed build (registry copy + ancestor walk) until it sticks.
                Volatile.Write(ref _failedVersion, version);
                Volatile.Write(ref _nextRootRecheckMs, ClockMs() + RootRecheckIntervalMs);
                return;
            }
            Volatile.Write(ref _failedVersion, long.MinValue);
            _candidates = set;
            Volatile.Write(ref _indexedVersion, version);
            Volatile.Write(ref _nextRootRecheckMs, ClockMs() + RootRecheckIntervalMs);
        }
    }

    private bool RootRecheckDue() => ClockMs() >= Volatile.Read(ref _nextRootRecheckMs);

    /// <summary>Candidate set: for every deletion record ("deleted" and
    /// "re-requested" - both are purged-title states whose directory remnant must
    /// stay hidden until real media returns), the recorded path's containing
    /// directory plus its ancestors, stopping below the first library root. A
    /// record that never reaches a confirmed root is OUTSIDE the plugin's scope:
    /// it derives no candidates at all (fail open - never an unbounded walk).
    /// Pure string work - no filesystem access here.</summary>
    private bool TryBuildCandidateSet(HashSet<string> roots, out HashSet<string> set)
    {
        set = new HashSet<string>(PathComparer);
        try
        {
            foreach (var entry in _registry.All())
            {
                if (entry == null || !IsCandidateState(entry.State) || string.IsNullOrEmpty(entry.Path)) continue;
                var dir = Path.GetDirectoryName(entry.Path);
                var chain = new List<string>();
                var hitRoot = false;
                for (int i = 0; i < MaxAncestors; i++)
                {
                    if (string.IsNullOrEmpty(dir)) break;
                    var norm = Normalize(dir);
                    if (norm.Length == 0) break;
                    if (roots.Contains(norm)) { hitRoot = true; break; } // the library root itself is never a candidate
                    chain.Add(norm);
                    var parentDir = Path.GetDirectoryName(dir);
                    if (string.IsNullOrEmpty(parentDir) || string.Equals(parentDir, dir, StringComparison.Ordinal)) break;
                    dir = parentDir;
                }
                if (!hitRoot) continue; // record outside every confirmed library boundary: derive nothing
                foreach (var c in chain) set.Add(c);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Re-entrancy guard: Jellyfin's GetVirtualFolders enumerates paths
    /// THROUGH this resolver, so a lookup started inside IgnoreFile can have the
   /// whole chain called back on the SAME thread (the rebuild lock is reentrant
   /// and cannot stop it). On a cold query cache the nested GetVirtualFolders
   /// recursed until the stack died (observed 2026-12-24, fresh disposable DB).
    /// A nested lookup therefore declines: the boundary reads UNCONFIRMED, the
   /// last good set stands, and the outer (completing) lookup feeds the build.
    /// Thread-static: the nesting is synchronous on one thread.</summary>
    [ThreadStatic] private static bool _rootsLookupActive;

    /// <summary>Normalized library roots for the ancestor-walk boundary (virtual
    /// folder locations). Roots are only a boundary, never a candidate source.
    /// NULL = boundary UNCONFIRMED (lookup threw, returned null, zero roots, or
    /// re-entrant): the caller must not build an index then - an unbounded walk
    /// would suppress directories outside the library. The last good set stands
    /// and the next recheck window retries; nothing here ever touches the registry.</summary>
    private HashSet<string> LibraryRoots()
    {
        if (_rootsLookupActive) return null;
        _rootsLookupActive = true;
        try
        {
            var roots = new HashSet<string>(PathComparer);
            var vfs = _library?.GetVirtualFolders();
            if (vfs == null) return null;
            foreach (var vf in vfs)
            foreach (var loc in vf?.Locations ?? Array.Empty<string>())
            {
                var p = Normalize(loc ?? "");
                if (p.Length > 0) roots.Add(p);
            }
            return roots.Count == 0 ? null : roots;
        }
        catch
        {
            return null;
        }
        finally
        {
            _rootsLookupActive = false;
        }
    }

    /// <summary>Registry states whose records make their directory a residue
    /// candidate: "deleted" (purged tombstone) and "re-requested" (purged, re-request
    /// accepted - the remnant persists until the provider's media lands; hiding the
    /// shell-only directory costs nothing because returned media makes it visible
    /// again). "stubbed"/"stubbing" keep a stub file (visible by definition),
    /// "restored" means the title is back, "missing"/"awaiting-restoration" are not
    /// purge remnants - unchanged behavior.</summary>
    private static bool IsCandidateState(string state) =>
        state == "deleted" || state == "re-requested";

    /// <summary>True when the directory can only ever resolve to an empty shell:
    /// empty, or every entry (recursively) empty/sidecar. Fail open on
    /// reparse points, inaccessible storage, unknown files and depth overflow.</summary>
    private static bool IsRemnant(string dir, int depth)
    {
        if (depth > MaxDepth) return false;
        string[] entries;
        try { entries = Directory.GetFileSystemEntries(dir); }
        catch (Exception) { return false; } // inaccessible => visible

        foreach (var e in entries)
        {
            // ONE stat per entry: GetAttributes yields the Directory and ReparsePoint
            // flags alike (Directory.Exists would be a second round-trip - the cost
            // doubles on SMB shares).
            FileAttributes attr;
            try { attr = File.GetAttributes(e); }
            catch (Exception) { return false; } // inaccessible => visible
            if ((attr & FileAttributes.ReparsePoint) != 0) return false; // links: never judge, stay visible

            if ((attr & FileAttributes.Directory) != 0)
            {
                if (!IsRemnant(e, depth + 1)) return false;
            }
            else
            {
                var ext = Path.GetExtension(e);
                if (!SidecarExts.Contains(ext)) return false; // media, unknown or user files => visible
            }
        }
        return true;
    }

    private static string Normalize(string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        var sep = Path.DirectorySeparatorChar;
        var alt = sep == '\\' ? '/' : '\\';
        var p = path.Trim();
        if (alt != sep) p = p.Replace(alt, sep);
        while (p.Length > 1 && p.EndsWith(sep.ToString(), StringComparison.Ordinal)) p = p.Substring(0, p.Length - 1);
        return p;
    }
}
