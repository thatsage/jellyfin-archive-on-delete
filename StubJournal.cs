using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace Jellyfin.Plugin.ArchiveOnDelete;

public enum JournalPhase { Preparing = 0, Committed = 1 }

public class JournalEntry
{
    public string OpId { get; set; }
    public JournalPhase Phase { get; set; }
    public string Action { get; set; }          // "stub"
    public string ItemId { get; set; }
    public string Path { get; set; }
    public string TempPath { get; set; }        // staged stub waiting to be swapped in
    public string Kind { get; set; }            // item kind at intent time ("movie"/"episode"/...); null on legacy records
    public string CreatedAt { get; set; }
}

/// <summary>
/// Tiny crash journal for stub operations. An intent record is written BEFORE
/// the file swap and REMOVED once the commit lands - recovery keys off the
/// file evidence (stub signature + op-id), not a phase flag, so the Committed
/// enum value is never written. On startup, records whose swap never happened
/// are cleaned up (staged temp stubs removed) so a power cut mid-operation can
/// never leave the library in a lie.
/// </summary>
public static class StubJournal
{
    private static readonly object Lock = new();

    private static string FileFor(string dataFolder) => Path.Combine(dataFolder, "journal.json");
    private static string LockFileFor(string dataFolder) => Path.Combine(dataFolder, "journal.corruption.lock");

    public static List<JournalEntry> Load(string dataFolder) => Load(dataFolder, out _);

    /// <summary>True while a corruption lockout stands. The marker file survives
    /// restarts (same operator-recovery model as registry.corruption.lock): losing
    /// crash-recovery records silently is not allowed, so the lockout only lifts
    /// when an operator restores journal.json and calls Resolve.</summary>
    public static bool IsLockedOut(string dataFolder) => File.Exists(LockFileFor(dataFolder));

    /// <summary>Load the journal. A CORRUPT journal is NOT silently treated as empty:
    /// it is quarantined (journal.json.corrupt-&lt;ts&gt;, same operator-recovery model as
    /// the registry) and <paramref name="corrupted"/> is set so recovery and archive
    /// operations can refuse until an operator restores it. Losing recovery records
    /// silently is how a crash mid-archive leaves the library lying about its state.</summary>
    public static List<JournalEntry> Load(string dataFolder, out bool corrupted)
    {
        lock (Lock)
        {
            corrupted = false;
            if (IsLockedOut(dataFolder)) { corrupted = true; return new List<JournalEntry>(); }
            var f = FileFor(dataFolder);
            if (!File.Exists(f)) return new List<JournalEntry>();
            try
            {
                var list = JsonConvert.DeserializeObject<List<JournalEntry>>(File.ReadAllText(f));
                // A top-level null is NOT an empty record - it is corruption: quarantine
                // it, never hand callers an invented empty journal. Within the array, a
                // null element is corruption too (callers dereference OpId/Path).
                if (list == null) throw new JsonException("null journal document");
                if (list.Any(e => e == null)) throw new JsonException("null journal entry");
                return DedupeByOpId(list); // duplicate OpIds: the LAST record wins
            }
            catch (JsonException)
            {
                QuarantineCorrupt(dataFolder, f);
                corrupted = true;
                return new List<JournalEntry>();
            }
            catch (Exception)
            {
                // A4: a TRANSIENT IO failure (locked file, offline volume, AV blip) is NOT
                // corruption: refuse for this run, quarantine nothing - the file may be
                // perfectly fine and a restart retries the read. Only JsonException takes
                // the quarantine path.
                corrupted = true;
                return new List<JournalEntry>();
            }
        }
    }

    /// <summary>Move a corrupt journal aside and set the persistent lockout marker
    /// (best effort: the in-memory/caller flag still blocks this run even if the
    /// marker write fails). Shared by Load and the mutating methods so a corrupt
    /// file is NEVER overwritten with a fresh empty journal.</summary>
    private static void QuarantineCorrupt(string dataFolder, string f)
    {
        try { File.Move(f, f + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"), true); } catch { }
        try { File.WriteAllText(LockFileFor(dataFolder), DateTime.UtcNow.ToString("o")); } catch { }
    }

    /// <summary>Operator resolution of the journal lockout: journal.json must exist
    /// again and deserialize (restored by hand from the .corrupt- copy if needed).
    /// Only then is the lock marker removed.</summary>
    public static bool Resolve(string dataFolder)
    {
        lock (Lock)
        {
            var f = FileFor(dataFolder);
            if (!File.Exists(f)) return false;
            try
            {
                var list = JsonConvert.DeserializeObject<List<JournalEntry>>(File.ReadAllText(f));
                if (list == null) return false;
                if (list.Any(e => e == null)) return false; // A3: a null element is not a restorable journal
            }
            catch { return false; }
            var lf = LockFileFor(dataFolder);
            try { if (File.Exists(lf)) File.Delete(lf); }
            catch { return false; } // the marker could not be removed: the lockout STANDS - report failure, never a lie
            return true;
        }
    }

    /// <summary>Returns false when the journal could NOT be persisted - callers that
    /// gate destructive operations on the journal must treat false as abort. Mutations
    /// REFUSE corrupted/locked-out state themselves (they never rely on the caller's
    /// lockout check): writing over a corrupt journal would silently destroy the
    /// recovery records and re-arm archives.</summary>
    public static bool Write(string dataFolder, List<JournalEntry> entries)
    {
        lock (Lock)
        {
            string tmp = null;
            try
            {
                if (IsLockedOut(dataFolder)) return false; // lockout stands: refuse, never write
                var f = FileFor(dataFolder);
                if (File.Exists(f))
                {
                    try
                    {
                        var existing = JsonConvert.DeserializeObject<List<JournalEntry>>(File.ReadAllText(f));
                        // a top-level null is corrupt like any other unreadable document:
                        // quarantine it - never overwrite it with a fresh empty journal
                        if (existing == null) throw new JsonException("null journal document");
                        if (existing.Any(e => e == null)) throw new JsonException("null journal entry");
                    }
                    catch (JsonException) { QuarantineCorrupt(dataFolder, f); return false; } // corrupt existing: quarantine + lock, refuse
                    catch { return false; } // A4: transient IO failure: refuse this write, quarantine NOTHING
                }
                Directory.CreateDirectory(dataFolder);
                tmp = f + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(entries, Formatting.None), new System.Text.UTF8Encoding(false));
                using (var fs = new FileStream(tmp, FileMode.Open, FileAccess.Write)) fs.Flush(true); // power-cut durability before the rename
                File.Move(tmp, f, true);
                tmp = null; // renamed: nothing left to clean
                return true;
            }
            catch { if (tmp != null) { try { File.Delete(tmp); } catch { } } return false; } // failed-write litter never stays behind
        }
    }

    public static bool Upsert(string dataFolder, JournalEntry entry)
    {
        lock (Lock)
        {
            if (IsLockedOut(dataFolder)) return false; // corrupt state: refuse the mutation itself
            var all = Load(dataFolder);
            all.RemoveAll(e => e.OpId == entry.OpId);
            all.Add(entry);
            return Write(dataFolder, all);
        }
    }

    public static void Remove(string dataFolder, string opId)
    {
        lock (Lock)
        {
            if (IsLockedOut(dataFolder)) return; // corrupt state: refuse the mutation itself
            var all = Load(dataFolder);
            if (all.RemoveAll(e => e.OpId == opId) > 0) Write(dataFolder, all);
        }
    }

    /// <summary>A3: duplicate OpIds collapse to the LAST record (a re-issued operation
    /// replaces its own stale intent); records without an OpId are never deduped.</summary>
    private static List<JournalEntry> DedupeByOpId(List<JournalEntry> list)
    {
        var last = new Dictionary<string, JournalEntry>(StringComparer.Ordinal);
        foreach (var e in list) if (!string.IsNullOrEmpty(e.OpId)) last[e.OpId] = e;
        var result = new List<JournalEntry>(list.Count);
        foreach (var e in list) if (string.IsNullOrEmpty(e.OpId) || ReferenceEquals(last[e.OpId], e)) result.Add(e);
        return result;
    }
}
