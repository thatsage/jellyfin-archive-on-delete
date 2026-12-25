using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json;

namespace Jellyfin.Plugin.ArchiveOnDelete;

/// <summary>Registry entry. Schema v2: media-kind agnostic (movie | episode | video).</summary>
public class StubEntry
{
    public string ItemId { get; set; }
    public string Title { get; set; }
    public string Path { get; set; }
    public string Kind { get; set; } = "movie";   // movie | episode | video
    public string SeriesName { get; set; }        // episodes: show name
    public string EpisodeText { get; set; }       // episodes: S01E02 style
    public long OriginalSize { get; set; }
    public string WatchedBy { get; set; }
    public string LastPlayed { get; set; }
    public string StubbedAt { get; set; }
    public string DeletedAt { get; set; }
    public string OpId { get; set; }              // archive operation id (matches stub header)
    public int FormatVersion { get; set; }        // stub format version used (0 = legacy)
    public string State { get; set; } = "stubbed"; // stubbing | stubbed | restored | deleted | re-requested | aborted | missing
    public int? RadarrMovieId { get; set; }
    public int? SonarrSeriesId { get; set; }      // episodes: resolved Sonarr series id
    public string SonarrEpisodeIds { get; set; }  // episodes: csv of resolved Sonarr episode ids
    public bool SonarrSharedFile { get; set; }    // one file covers several episodes: Sonarr left untouched
    public string SeerrTmdbId { get; set; }       // Persisted Seerr identity (movie id / SERIES tmdb id) - a retry survives a dropped Jellyfin item
    public int? SeerrSeason { get; set; }         // Persisted season number (episodes) for the same reason
    public string RestoreNote { get; set; }       // optional manual-restoration instructions
    /// <summary>: marker/badge cleanup was attempted but the repository DEFERRED
    /// persistence - our markers (and the badge stash) are still pending; reconciliation
    /// retries the cleanup until it sticks.</summary>
    public bool MarkersPending { get; set; }
    /// <summary>Set when the PLUGIN itself added the "Archived" tag: only this tag is removed on
    /// verified restore - a pre-existing user/provider "Archived" tag is the user's and stays.</summary>
    public bool TagAdded { get; set; }
    /// <summary>: markers were applied in memory but the repository DEFERRED the persist -
    /// reconciliation and the next item update retry the persist until it sticks, even though
    /// the in-memory metadata already looks right.</summary>
    public bool ApplyPending { get; set; }

    // ---- native-identity snapshot (archive fulfillment) ----
    // All four are OPTIONAL: a record without them carries no identity evidence and is never
    // matched by fulfillment (legacy entries stay untouched). Populated once, at stub time.
    /// <summary>Provider-id snapshot at archive time (Tmdb/Imdb/...): exact-key identity for
    /// renamed restorations. Null/empty = no evidence.</summary>
    public Dictionary<string, string> IdentityProviderIds { get; set; }
    /// <summary>Normalized physical root of the item's library at archive time: the scope key
    /// (a replacement must live in the SAME library). Empty = unresolved = never matched.</summary>
    public string IdentityLibraryRoot { get; set; }
    /// <summary>Episodes: SeriesPresentationUniqueKey ({seriesImdb}-{libraryItemId}) - resolver-
    /// level series identity, stable across renames and item recreation.</summary>
    public string IdentitySeriesPuk { get; set; }
    /// <summary>Episodes: season / episode numbers (resolver-level, from the filename or the
    /// parent chain) - part of the exact identity together with IdentitySeriesPuk.</summary>
    public int? IdentitySeason { get; set; }
    public int? IdentityEpisode { get; set; }
    /// <summary>Episodes: end episode number for multi-episode files (S01E01-E02). Null for single episodes.</summary>
    public int? IdentityEpisodeEnd { get; set; }
    /// <summary>True when episode range (including null end) was captured at stub time. Legacy records without this are ambiguous for range matching.</summary>
    public bool IdentityEpisodeRangeCaptured { get; set; }

    public StubEntry ShallowCopy() => (StubEntry)base.MemberwiseClone();

    /// <summary>A2: full value copy - memberwise plus a COPY of the IdentityProviderIds
    /// dictionary. MemberwiseClone alone lets the original and the copy share one
    /// dictionary: a caller mutating its copy's ids would silently rewrite the live
    /// registry record (and vice versa). Every entry crossing the registry boundary
    /// (in via Put, out via a read) is a DeepCopy.</summary>
    public StubEntry DeepCopy()
    {
        var c = (StubEntry)base.MemberwiseClone();
        if (IdentityProviderIds != null) c.IdentityProviderIds = new Dictionary<string, string>(IdentityProviderIds);
        return c;
    }
}

/// <summary>
/// Persistent JSON registry. All access goes through synchronized methods; callers
/// get copies, never the live list. Per-path operation locks are shared with the
/// service and the delete filter so manual/auto/batch/delete operations on one
/// file can never interleave.
/// </summary>
public class StubRegistry
{
    private readonly string _dataFolder;
    private readonly object _lock = new();
    /// <summary>Path comparison semantics: case-insensitive on Windows, case-sensitive
    /// (ordinal) everywhere else - Linux/Docker file systems are case-sensitive, so two paths
    /// differing only in case are two different files there.</summary>
    public static StringComparison PathCmp => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly ConcurrentDictionary<string, object> PathLocks = new(PathComparer);
    private List<StubEntry> _entries = new();

    /// <summary>Monotonic in-memory change counter (NOT persisted - the registry
    /// schema is untouched). Consumers that cache derived indexes (the residue
    /// ignore rule) invalidate on it instead of re-reading the registry per call.</summary>
    private long _version;
    public long Version => Interlocked.Read(ref _version);
    private void BumpVersion() => Interlocked.Increment(ref _version);

    public string RegistryPath => Path.Combine(_dataFolder, "registry.json");

    /// <summary>Canonical lock key: unified separators, trimmed, case-insensitive on Windows.</summary>
    private static string NormKey(string path)
    {
        var k = (path ?? "").Trim().Replace('\\', '/').TrimEnd('/');
        return OperatingSystem.IsWindows() ? k.ToLowerInvariant() : k;
    }
    public static object PathLock(string path)
    {
        var key = NormKey(path);
        if (PathLocks.TryGetValue(key, out var existing)) return existing;
        var created = new object();
        return PathLocks.GetOrAdd(key, created);
    }

    /// <summary>True when registry.json existed but could not be deserialized.
    /// The corrupted file is preserved (renamed aside) and destructive operations
    /// are blocked until an administrator restores it - history is never silently lost.</summary>
    public bool CorruptionDetected { get; private set; }

    /// <summary>A4: True when registry.json could not be READ this run (transient IO
    /// failure: locked file, offline volume, ...). Unlike CorruptionDetected this is
    /// in-memory only and never quarantines anything - the file may be perfectly fine.
    /// Entries are unknown: destructive operations and Save are refused until a restart
    /// reads it again (a successful ResolveCorruption also clears it).</summary>
    public bool LoadFailed { get; private set; }

    /// <summary>True when destructive operations must refuse: the registry is quarantined
    /// (corrupt) or could not be read this run (entries unknown).</summary>
    public bool DestructiveOpsBlocked => CorruptionDetected || LoadFailed;

    /// <summary>Count of entries carrying archive-fulfilment identity evidence (a
    /// non-empty IdentityLibraryRoot) - maintained by every mutator under _lock,
    /// read WITHOUT the lock on the event hot path. Lets TryFulfillFromItem skip
    /// the full-list copy + scan in O(1) when no record can ever match
    /// (perf audit 2026-12-24; behaviour-identical: the candidate set is empty).</summary>
    private volatile int _identityEvidence;

    /// <summary>True when at least one registry record carries identity evidence.</summary>
    public bool AnyIdentityEvidence => _identityEvidence > 0;

    /// <summary>Recompute the evidence counter from the entries (caller holds _lock;
    /// the ctor calls it unlocked - no other thread exists mid-construction).</summary>
    private void RecountEvidence()
        => _identityEvidence = _entries.Count(e => !string.IsNullOrEmpty(e.IdentityLibraryRoot));
    /// <summary>Set when legacy migration was aborted (backup could not be created).</summary>
    public string MigrationWarning { get; private set; }

    private string CorruptionMarker => Path.Combine(_dataFolder, "registry.corruption.lock");

    /// <summary>True when a corrupt-registry quarantine copy survives in the data
    /// folder (the lockout marker may have failed to persist - see the ctor).</summary>
    private bool HasQuarantinedCorruption()
    {
        try { return Directory.GetFiles(_dataFolder, Path.GetFileName(RegistryPath) + ".corrupt-*").Length > 0; }
        catch { return false; } // data folder absent (first start) or unreadable: nothing proven
    }

    public StubRegistry(string dataFolder)
    {
        _dataFolder = dataFolder;
        // the lockout marker survives restarts: quarantine is not self-healing
        if (File.Exists(CorruptionMarker)) CorruptionDetected = true;
        // ...and the lockout must survive even when the marker write itself FAILED
        // (disk-full hits the allocating marker write, not the metadata-only move):
        // a surviving quarantine copy without a live registry.json is conclusive.
        if (!CorruptionDetected && !File.Exists(RegistryPath) && HasQuarantinedCorruption()) CorruptionDetected = true;
        if (!File.Exists(RegistryPath)) { _entries = new List<StubEntry>(); return; }
        try
        {
            var raw = File.ReadAllText(RegistryPath);
            var list = JsonConvert.DeserializeObject<List<StubEntry>>(raw);
            // Sanitize BEFORE migrate/recount: a top-level null is corruption (not an
            // invented empty registry), and so is a null element - both take the
            // quarantine path below. Duplicate item ids / paths collapse to the LAST
            // record so the live list never holds two claims on one item/file.
            if (list == null) throw new JsonException("null registry document");
            if (list.Any(e => e == null)) throw new JsonException("null registry entry");
            _entries = DedupeEntries(list);
        }
        catch (JsonException)
        {
            // Never overwrite a corrupted registry: preserve it for manual recovery,
            // run empty, and let the service block destructive operations.
            CorruptionDetected = true;
            _entries = new List<StubEntry>();
            try { File.Move(RegistryPath, RegistryPath + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"), true); }
            catch { /* even preservation failed; flag still set, ops stay blocked */ }
            try { File.WriteAllText(CorruptionMarker, DateTime.UtcNow.ToString("o")); }
            catch { /* marker best-effort; in-memory flag still blocks this run */ }
        }
        catch (Exception)
        {
            // A4: a TRANSIENT IO failure (locked file, offline volume, AV blip) is NOT
            // corruption: run empty and refuse for this run, but quarantine NOTHING and
            // write NO persistent marker - the file may be perfectly fine and a restart
            // must be able to read it again.
            LoadFailed = true;
            _entries = new List<StubEntry>();
        }
        if (!CorruptionDetected && !LoadFailed) MigrateLegacyEntries();
        RecountEvidence(); // unlocked: construction is single-threaded
    }

    /// <summary>Schema v2 migration: back up once, then fill in defaults. Non-destructive, idempotent.</summary>
    private void MigrateLegacyEntries()
    {
        var legacy = _entries.Where(e => string.IsNullOrEmpty(e.Kind) || e.FormatVersion == 0).ToList();
        if (legacy.Count == 0) return;
        try
        {
            var bak = RegistryPath + ".pre-v2.bak";
            if (!File.Exists(bak)) File.Copy(RegistryPath, bak);
        }
        catch
        {
            // No backup => no migration. The registry stays usable in memory
            // (Kind defaults to "movie") but nothing is persisted over the original.
            MigrationWarning = "Legacy registry migration aborted: backup could not be created.";
            return;
        }
        foreach (var e in legacy)
        {
            if (string.IsNullOrEmpty(e.Kind)) e.Kind = "movie"; // legacy registry was movies-only
            if (e.FormatVersion == 0) e.FormatVersion = 0;      // stubs carry the legacy marker
        }
        Save();
    }

    /// <summary>Explicit admin resolution of a corruption lockout: registry.json must
    /// exist again and deserialize (restored by hand from the .corrupt- copy if needed).
    /// Only then is the lock marker removed and destructive operations re-enabled.</summary>
    public bool ResolveCorruption()
    {
        lock (_lock)
        {
            if (!File.Exists(RegistryPath)) return false; // operator must restore it from the .corrupt- copy first
            // RELOAD the entries: without this, destructive ops would resume against the
            // empty list loaded at corruption time until a restart (history looks "gone").
            List<StubEntry> list;
            try
            {
                list = JsonConvert.DeserializeObject<List<StubEntry>>(File.ReadAllText(RegistryPath));
                if (list == null) return false;
                if (list.Any(e => e == null)) return false; // A3: a null element is not a restorable registry
            }
            catch { return false; }
            _entries = DedupeEntries(list); // A3: sanitize before recount
            // Recount + invalidate BEFORE the lockout lifts: a failed marker delete must
            // never leave a half-resolved registry with a stale evidence counter.
            RecountEvidence(); // entries reloaded
            BumpVersion(); // entries reloaded: any cached derived index is stale
            try { if (File.Exists(CorruptionMarker)) File.Delete(CorruptionMarker); }
            catch { return false; }
            CorruptionDetected = false;
            LoadFailed = false; // a successful read proves an earlier IO failure is over
            return true;
        }
    }

    public IReadOnlyList<StubEntry> Snapshot()
    {
        lock (_lock) return _entries.Select(e => e.DeepCopy()).ToList(); // A2: deep - copies never alias the live list
    }

    public int CountByState(string state)
    {
        lock (_lock) return _entries.Count(e => e.State == state);
    }

    private static string NormId(string id) => Guid.TryParse(id, out var g) ? g.ToString() : (id ?? "");

    /// <summary>A3: collapse duplicate claims - same item id (Guid-normalized) or same
    /// path (platform comparer): the LAST record in the list wins. Runs on every load so
    /// the live list never holds two entries claiming one item/file.</summary>
    private static List<StubEntry> DedupeEntries(List<StubEntry> list)
    {
        var lastById = new Dictionary<string, StubEntry>(StringComparer.OrdinalIgnoreCase);
        var lastByPath = new Dictionary<string, StubEntry>(PathComparer);
        foreach (var e in list)
        {
            var id = NormId(e.ItemId);
            if (id.Length > 0) lastById[id] = e;
            if (!string.IsNullOrEmpty(e.Path)) lastByPath[e.Path] = e;
        }
        var result = new List<StubEntry>(list.Count);
        foreach (var e in list)
        {
            var id = NormId(e.ItemId);
            var okId = id.Length == 0 || ReferenceEquals(lastById[id], e);
            var okPath = string.IsNullOrEmpty(e.Path) || ReferenceEquals(lastByPath[e.Path], e);
            if (okId && okPath) result.Add(e);
        }
        return result;
    }

    public StubEntry FindByPath(string path)
    {
        lock (_lock) return _entries.FirstOrDefault(e => e.State == "stubbed" && string.Equals(e.Path, path, PathCmp))?.DeepCopy();
    }

    /// <summary>First entry claiming this path under a DIFFERENT item id (a displaced
    /// archive claim), or null. Single locked pass, one copy - callers that only need
    /// the displaced record never pay for an All() copy of the whole registry
    /// (perf audit 2026-12-24; semantics identical to the former caller-side scan).</summary>
    public StubEntry FindDisplaced(string itemId, string path)
    {
        lock (_lock)
        {
            return _entries.FirstOrDefault(e =>
                !string.Equals(e.ItemId ?? "", itemId ?? "", StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.Path ?? "", path ?? "", PathCmp))?.DeepCopy(); // A2: deep copy
        }
    }

    public StubEntry FindByItem(string itemId)
    {
        var norm = NormId(itemId);
        if (norm.Length == 0) return null;
        lock (_lock) return _entries.FirstOrDefault(e => NormId(e.ItemId) == norm)?.DeepCopy(); // A2: deep copy
    }

    public StubEntry FindByOpId(string opId)
    {
        if (string.IsNullOrEmpty(opId)) return null;
        lock (_lock) return _entries.FirstOrDefault(e => e.OpId == opId)?.DeepCopy(); // A2: deep copy
    }

    /// <summary>Add or replace the entry for this item/path (caller holds the path lock).
    /// A2: the registry stores a DEEP COPY - a later mutation of the caller's object
    /// (State, IdentityProviderIds, ...) can never reach into the live list.</summary>
    public void Put(StubEntry entry)
    {
        lock (_lock)
        {
            _entries.RemoveAll(e =>
                (entry.ItemId != null && NormId(e.ItemId) == NormId(entry.ItemId)) ||
                (entry.Path != null && string.Equals(e.Path, entry.Path, PathCmp)));
            _entries.Add(entry.DeepCopy());
            RecountEvidence();
            BumpVersion();
        }
    }

    /// <summary>Drop every entry for a path (used before re-stubbing: no duplicate tombstones).</summary>
    public void RemoveForPath(string path)
    {
        lock (_lock) { var n = _entries.RemoveAll(e => string.Equals(e.Path, path, PathCmp)); if (n > 0) { RecountEvidence(); BumpVersion(); } }
    }

    /// <summary>Retire exactly one record by item id (archive fulfilment). True when a
    /// record was removed. Only ever called with a verified identity match - never a sweep.</summary>
    public bool Remove(string itemId)
    {
        var norm = NormId(itemId);
        if (norm.Length == 0) return false;
        lock (_lock) { var n = _entries.RemoveAll(e => NormId(e.ItemId) == norm); if (n > 0) { RecountEvidence(); BumpVersion(); } return n > 0; }
    }

    /// <summary>Total number of records.</summary>
    public int Count { get { lock (_lock) return _entries.Count; } }

    /// <summary>Filtered scan under the lock: the predicate sees each LIVE entry
    /// (no detached copy), matches are copied out. Callers that only need rare
    /// matches never pay for an All() copy of the whole registry - the event
    /// hot path's candidate filter (perf audit 2026-12-24). The predicate must
    /// be a pure field/property read: it runs while _lock is held.</summary>
    public List<StubEntry> FindAll(Func<StubEntry, bool> match)
    {
        lock (_lock) return _entries.Where(match).Select(e => e.DeepCopy()).ToList(); // A2: deep copies
    }

    /// <summary>Read-only snapshot of every entry (under the lock): safe for sweeps
    /// that must not hold the registry lock while working.</summary>
    public List<StubEntry> All()
    {
        lock (_lock) return _entries.Select(e => e.DeepCopy()).ToList(); // A2: deep copies
    }

    public StubEntry Mutate(string itemId, Action<StubEntry> change)
    {
        var norm = NormId(itemId);
        lock (_lock)
        {
            var e = _entries.FirstOrDefault(x => NormId(x.ItemId) == norm);
            if (e == null) return null;
            change(e);
            RecountEvidence(); // the callback could touch identity fields; keep the counter exact
            BumpVersion();
            return e.DeepCopy(); // A2: the returned copy never aliases the live entry
        }
    }

    /// <summary>Atomic persist: temp file + full flush (power-cut durability) + rename.
    /// Virtual seam for the save-failure tests (FailAfterSave); never let a partial
    /// write escape - the temp+rename contract is what makes that true.</summary>
    public virtual bool Save()
    {
        lock (_lock)
        {
            // A4: entries are unknown after a failed read - persisting the empty list
            // would destroy a registry.json that is probably perfectly fine.
            if (LoadFailed) { DiagnosticsLog.Record("registry-save-failed", "Registry could not be read this run - Save refused (entries unknown; restart to retry)"); return false; }
            string tmp = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RegistryPath));
                var snapshot = _entries.Select(e => e.ShallowCopy()).ToList();
                tmp = RegistryPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(snapshot, Formatting.Indented), new UTF8Encoding(false));
                using (var fs = new FileStream(tmp, FileMode.Open, FileAccess.Write)) fs.Flush(true); // power-cut durability before the rename
                File.Move(tmp, RegistryPath, true);
                tmp = null; // renamed: nothing left to clean
                return true;
            }
            catch { TryCleanupTmp(tmp); DiagnosticsLog.Record("registry-save-failed", "Registry persistence failed - changes are in memory only and will be retried"); return false; }
        }
    }

    /// <summary>Best-effort removal of a half-written temp file (failed-save litter).</summary>
    private static void TryCleanupTmp(string tmp)
    {
        if (tmp == null) return;
        try { File.Delete(tmp); } catch { }
    }
}