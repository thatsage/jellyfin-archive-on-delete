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
/// - The candidate index is rebuilt only when the registry changes (version
///   counter); per resolver call the hot path is one dictionary probe.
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

    private volatile HashSet<string> _candidates = new(PathComparer);
    private long _indexedVersion = long.MinValue;
    private readonly object _rebuildLock = new();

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
        if (Volatile.Read(ref _indexedVersion) == version) return;
        lock (_rebuildLock)
        {
            version = _registry.Version;
            if (Volatile.Read(ref _indexedVersion) == version) return;
            if (!TryBuildCandidateSet(out var set)) return; // build failed: retry next call, keep previous set
            _candidates = set;
            Volatile.Write(ref _indexedVersion, version);
        }
    }

    /// <summary>Candidate set: for every deletion record ("deleted" and
    /// "re-requested" - both are purged-title states whose directory remnant must
    /// stay hidden until real media returns), the recorded path's containing
    /// directory plus its ancestors, stopping below the first library root.
    /// Pure string work - no filesystem access here.</summary>
    private bool TryBuildCandidateSet(out HashSet<string> set)
    {
        set = new HashSet<string>(PathComparer);
        try
        {
            var roots = LibraryRoots();
            foreach (var entry in _registry.All())
            {
                if (entry == null || !IsCandidateState(entry.State) || string.IsNullOrEmpty(entry.Path)) continue;
                var dir = Path.GetDirectoryName(entry.Path);
                for (int i = 0; i < MaxAncestors; i++)
                {
                    if (string.IsNullOrEmpty(dir)) break;
                    var norm = Normalize(dir);
                    if (norm.Length == 0) break;
                    if (roots.Contains(norm)) break; // the library root itself is never a candidate
                    set.Add(norm);
                    var parentDir = Path.GetDirectoryName(dir);
                    if (string.IsNullOrEmpty(parentDir) || string.Equals(parentDir, dir, StringComparison.Ordinal)) break;
                    dir = parentDir;
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Normalized library roots for the ancestor-walk boundary (virtual
    /// folder locations). Roots are only a boundary, never a candidate source; if
    /// they cannot be resolved the walk simply widens - IsRemnant stays the
    /// safety net.</summary>
    private HashSet<string> LibraryRoots()
    {
        var roots = new HashSet<string>(PathComparer);
        try
        {
            var vfs = _library?.GetVirtualFolders();
            if (vfs != null)
                foreach (var vf in vfs)
                foreach (var loc in vf?.Locations ?? Array.Empty<string>())
                {
                    var p = Normalize(loc ?? "");
                    if (p.Length > 0) roots.Add(p);
                }
        }
        catch
        {
            // boundary unavailable: walk wider; IsRemnant still guards correctness
        }
        return roots;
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
