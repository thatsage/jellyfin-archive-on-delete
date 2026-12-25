using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using System.Globalization;
using System.Collections.Concurrent;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace Jellyfin.Plugin.ArchiveOnDelete;

public class StubCandidate
{
    public string ItemId { get; set; }
    public string Name { get; set; }
    public string Kind { get; set; }
    public int? Year { get; set; }
    public string Path { get; set; }
    public long FileSize { get; set; }
    public bool Played { get; set; }
    public string WatchedBy { get; set; }
    public DateTime? LastPlayed { get; set; }
    /// <summary>Most recent playback activity by ANY user (including unfinished playback). Used for auto-stub age gating.</summary>
    public DateTime? LastActivity { get; set; }
    public bool Stubbed { get; set; }
    public string SeriesName { get; set; }
    public string EpisodeText { get; set; }
}

public class StubService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    private readonly ILibraryManager _library;
    private readonly IUserDataManager _userData;
    private readonly IUserManager _users;
    private readonly StubRegistry _registry;
    private readonly ISessionManager _sessions;
    private readonly ILogger<StubService> _log;
    private bool _journalCorrupted;
    /// <summary>Play-to-restore in-flight guard (itemId): a second play attempt while one
    /// restoration request is running does nothing - duplicate prevention on top of the
    /// registry state machine.</summary>
    private readonly ConcurrentDictionary<string, byte> _playbackRestoreInFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _badgeLastApply = new(StringComparer.Ordinal);

    /// <summary>Test seam: swap the provider HTTP transport (null = real HttpClient).</summary>
    public Func<HttpRequestMessage, HttpResponseMessage> Sender { get; set; }

    /// <summary>Test seam: swap Seerr client construction (url, key) -> client (null = default).</summary>
    public Func<string, string, SeerrClient> SeerrClientFactory { get; set; }
    private HttpResponseMessage Send(HttpRequestMessage req) => Sender != null ? Sender(req) : Http.Send(req);

    // ---------- archive visibility markers (standard Jellyfin metadata only) ----------
    public const string TitleMarker = " [Archived]";
    /// <summary>The "Archived" metadata tag - a real Jellyfin tag on the item, visible on
    /// the item details page. Added once next to the title marker and description notice;
    /// every other tag is preserved. On verified restore ONLY a tag the plugin itself added
    /// (registry TagAdded) is removed - a pre-existing user/provider "Archived" tag is the
    /// user's and stays exactly as it is.</summary>
    public const string ArchiveTag = "Archived";
    public const string OverviewNotice = "ARCHIVED — This video is no longer stored locally. ";
    /// <summary>The older notice wording. Never added anymore; items archived with the
    /// old text keep it (it is still truthful) and BOTH wordings strip on restore.</summary>
    public const string LegacyOverviewNotice = "This video has been archived to save storage space. The original video is no longer stored locally. ";
    /// <summary>The FIXED play-to-restore sentence, appended right after OverviewNotice while
    /// play-to-restore is enabled and omitted with it off. Self-qualifying ("if a compatible
    /// provider is configured"): description generation never queries provider availability -
    /// acquisition management stays with Radarr, Sonarr and Seerr. Stripped together with
    /// OverviewNotice - in either flag state. Separated from the original description (kept
    /// verbatim underneath) by one paragraph break.</summary>
    public const string PlayRestoreNotice = "Press Play to request restoration if a compatible provider is configured. ";
    /// <summary>Legacy sentence wording. Never added anymore; still stripped on restore and
    /// upgraded to the fixed sentence at the next settings-change resweep.</summary>
    public const string LegacyPlayRestoreNotice = "Pressing Play now requests its restoration: the placeholder is removed and the provider re-grabs the real file in the background (the play itself fails until it arrives). ";
    public const string LegacyNoProviderRestoreNotice = "No restoration provider is linked to this title, so pressing Play cannot bring it back automatically - it must be restored manually. ";

    /// <summary>Apply the three archive indicators (title suffix, description notice,
    /// Archived tag) - each only when missing. Idempotent by design: a library refresh
    /// that overwrites them gets them back on the next item update, and re-archiving
    /// never duplicates anything. Persists ONLY when something changed (the persist
    /// raises ItemUpdated inline - persisting on every event would bounce). Returns
    /// whether anything changed.</summary>
    /// <summary>Per-item gate shared by ApplyMarkers AND StripMarkers: the startup
    /// reconciliation thread, ItemUpdated event threads and restores can all touch one
    /// item at once; the check-then-set of each marker (and the removal of it) must not
    /// interleave - a lost race would double the suffix/tag, or re-mark a restored item.
    /// Same-thread re-entrancy is safe (a lock is re-entrant). CROSS-THREAD it is not:
    /// Jellyfin may deliver ItemUpdated from a thread-pool continuation while the gate
    /// holder is itself blocked in UpdateToRepositoryAsync(...).GetResult() waiting for
    /// that very continuation - a blocking lock there is a circular wait (the PrMeta
    /// purge hang, evidence 2026-12-24). EVENT-DRIVEN callers therefore never block on
    /// the gate: they pass eventDriven and defer via the pending flags when it is busy
    /// (the next event/repair/reconcile converges - nothing is dropped silently).</summary>
    private readonly ConcurrentDictionary<string, object> _markerGates = new(StringComparer.Ordinal);

    /// <summary>Records a gate-busy deferral of an event-driven marker APPLY: the
    /// pending flag forces the next pass (next item update / repair / startup
    /// reconcile) to re-run the full apply even when nothing changed in memory -
    /// without the flag the deferred event would be silently dropped.</summary>
    private void DeferMarkerApply(string id)
    {
        try
        {
            var ent = _registry.FindByItem(id);
            if (ent != null && IsFulfillable(ent.State) && !ent.ApplyPending)
            {
                _registry.Mutate(id, x => x.ApplyPending = true);
                _registry.Save();
            }
        }
        catch (Exception ex) { _log.LogDebug(ex, "Archive on Delete: recording a deferred marker apply for {Id} failed - the next event/pass retries anyway", id); }
    }

    /// <summary>Records a gate-busy deferral of an event-driven marker STRIP:
    /// MarkersPending keeps the strip pending until a pass completes it (the same
    /// flag the persist-deferred retries use). Containers carry no registry entry:
    /// their next ItemUpdated re-runs RecomputeContainer anyway.</summary>
    private void DeferMarkerStrip(BaseItem item)
    {
        try
        {
            var ent = _registry.FindByItem(item.Id.ToString());
            if (ent != null && !ent.MarkersPending)
            {
                _registry.Mutate(ent.ItemId, x => x.MarkersPending = true);
                _registry.Save();
            }
        }
        catch (Exception ex) { _log.LogDebug(ex, "Archive on Delete: recording a deferred marker strip for {Id} failed - the next event/pass retries anyway", item.Id); }
    }

    /// <summary>Push a verified library-state change to Jellyfin's native change-
    /// notification pipeline. Jellyfin's LibraryChangedNotifier watches
    /// ILibraryManager.ItemUpdated and broadcasts ONE batched LibraryChanged message
    /// per debounce window to every connected client session; stock clients react in
    /// their own way (what each client refreshes is up to that client - documented in
    /// the README). Operations that change item metadata already raise this through
    /// the normal persist; purge, unstub and idempotent re-archives deliberately leave
    /// metadata alone, so nothing else would tell other sessions the file state
    /// changed. UpdateItemAsync with ItemUpdateType.None is the native entry point:
    /// no metadata refresh, no extra persistence, no client modifications, no new
    /// dependencies, no full rescan. Best effort only - a failed notification never
    /// fails the operation and never retries on its own (the next verified change or
    /// a client-side refresh catches up).</summary>
    private void NotifyLibraryChanged(BaseItem item)
    {
        if (item == null) return;
        try
        {
            var notifyParent = item.GetParent();
            _log.LogDebug("Archive on Delete: raising native library-change notification for {Id} (parent {Parent})", item.Id, notifyParent == null ? "null" : notifyParent.Id.ToString());
            var task = _library.UpdateItemAsync(item, item.GetParent(), ItemUpdateType.None, CancellationToken.None);
            if (task != null && !task.IsCompleted)
                task.ContinueWith(f => _log.LogDebug(f.Exception, "Archive on Delete: library-change notification failed for {Id} - clients refresh on their own schedule", item.Id), TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Archive on Delete: library-change notification could not be raised for {Id} - clients refresh on their own schedule", item.Id);
        }
    }

    private bool ApplyMarkers(BaseItem item, bool eventDriven = false)
    {
        if (item == null) return false;
        var id = item.Id.ToString();
        var gate = _markerGates.GetOrAdd(id, _ => new object());
        if (eventDriven)
        {
            // Event-driven: NEVER block on the gate (see the _markerGates comment -
            // a blocking wait here is a circular wait against Jellyfin's cross-thread
            // ItemUpdated continuation). Busy -> defer via ApplyPending: the next
            // event / repair pass / startup reconcile converges on it.
            if (!Monitor.TryEnter(gate)) { DeferMarkerApply(id); return false; }
            try { return ApplyMarkersCore(item, id); }
            finally { Monitor.Exit(gate); }
        }
        lock (gate) { return ApplyMarkersCore(item, id); }
    }

    private bool ApplyMarkersCore(BaseItem item, string id)
    {
        {
            // Containers (Series/Season) are never archive targets themselves: their
            // markers are DERIVED from the episodes - only a FULLY archived container
            // is marked, and no registry entry of its own ever exists. Leaves keep the
            // registry gate: a restore that completed while this call was waiting (or a
            // stale refresh event) must never be re-marked.
            var container = IsArchiveContainer(item);
            StubEntry ent = null;
            if (container)
            {
                if (!ContainerFullyArchived(item)) return false;
            }
            else
            {
                ent = _registry.FindByItem(id);
                if (ent == null || !IsFulfillable(ent.State)) return false;
            }
            var changed = false;
            var nameAdded = false;
            if (!(item.Name ?? "").EndsWith(TitleMarker, StringComparison.Ordinal)) { item.Name = (item.Name ?? "") + TitleMarker; changed = true; nameAdded = true; }
            var ov = item.Overview ?? "";
            var noticeAdded = false;
            if (!ov.StartsWith(OverviewNotice, StringComparison.Ordinal) && !ov.StartsWith(LegacyOverviewNotice, StringComparison.Ordinal))
            { item.Overview = OverviewNotice + RestoreSentence() + (ov.Length > 0 ? "\n\n" + ov : ""); changed = true; noticeAdded = true; }
            else
            {
                // Self-heal on every marker pass: the sentence must match the CURRENT
                // play-to-restore flag and never the legacy wording. Jellyfin does not
                // raise ConfigurationUpdated for plugin-config saves, so
                // a live flag toggle is corrected here on the next item update / startup
                // pass; the ConfigurationUpdated resweep stays as the fast path.
                // Containers: heal ONLY our own notice - a user-authored notice wearing
                // our prefix belongs to the user (the sidecar "notice" claim is the
                // proof). Leaves carry a registry entry proving the plugin archived them.
                var healable = !container || ParseContainerClaims(ReadContainerClaimsText(id)).Contains("notice");
                if (healable)
                {
                    var healed = RebuildSentence(ov);
                    if (healed != null) { item.Overview = healed; changed = true; }
                }
            }
            var tagOurs = false;
            if (!HasArchiveTag(item))
            {
                AddArchiveTag(item);
                changed = true;
                tagOurs = true;
                _tagOwnershipPending[id] = item.Tags; // retry can record ownership even if this persist fails
                // Remember that OUR tag is on the item: only this tag is removed on
                // verified restore; a pre-created "Archived" tag is never touched.
                // Ownership is recorded in the registry only after a successful metadata persist.
            }
            else if (ent != null && !ent.TagAdded && _tagOwnershipPending.TryGetValue(id, out var pendTags))
            {
                // Same-session retry: we added it earlier, persist failed before ownership
                // recorded. It is ONLY ours while the item still carries the EXACT array we
                // built - a since-replaced array is the user's (TAG1/TAG2), never claim it.
                if (ReferenceEquals(pendTags, item.Tags)) tagOurs = true;
                else _tagOwnershipPending.TryRemove(id, out _); // stale: array replaced, discard
            }
            if (container)
            {
                // The sidecar is the plugin's ownership proof for THIS CONTAINER:
                // a per-marker claim list ("name" / "notice" / "tag"), sticky
                // across passes - ONLY markers the plugin actually added are
                // claimed. A user-authored marker that already existed is never
                // claimed and never removed; a never-archived container has no
                // sidecar at all.
                // A remembered claims write from a failed pass goes first (the file
                // is still missing); a successful retry clears the memory itself.
                if (!HasContainerTagMarker(id) && _containerClaimRetry.TryGetValue(id, out var pending)) WriteContainerTagMarker(id, pending);
                var curText = HasContainerTagMarker(id) ? ReadContainerClaimsText(id) : "";
                var claims = ParseContainerClaims(curText);
                if (nameAdded) claims.Add("name");
                if (noticeAdded) claims.Add("notice");
                if (tagOurs) claims.Add("tag");
                if (claims.Count > 0)
                {
                    var text = string.Join(" ", new[] { "name", "notice", "tag" }.Where(claims.Contains));
                    if (text != curText) WriteContainerTagMarker(id, text);
                }
            }
            // A persist the repository DEFERRED leaves ApplyPending: retry it even when
            // the in-memory metadata already looks right (the markers are there - only
            // the repository write is missing).
            var applyPending = ent?.ApplyPending ?? false;
            // Skip a retry persist while this item's apply is already on the stack:
            // the inline ItemUpdated it raises would otherwise bounce back here with
            // the flag still set (cleared only after the persist returns) and recurse.
            // The deferred retry simply runs on the next event/pass.
            if (changed || (applyPending && !_applyInFlight.ContainsKey(id)))
            {
                _applyInFlight.TryAdd(id, 0);
                var persisted = true;
                try
                {
                    persisted = PersistItem(item);
                    if (persisted)
                    {
                        var needTag = (tagOurs || (_tagOwnershipPending.TryGetValue(id, out var pendRetry) && ReferenceEquals(pendRetry, item.Tags))) && ent != null && !ent.TagAdded;
                        if (needTag || applyPending)
                        {
                            // Known limitation (audit #5, deferred to 1.3.2): ownership is
                            // durable only when THIS save lands. If it fails and no later
                            // save precedes a restart, TagAdded is lost while the repo
                            // carries the tag - the strip then (correctly) cannot prove
                            // ownership and a stale Archived tag survives. Full closure
                            // needs a journal-backed record (new mechanism, disproportionate
                            // for the contrived trigger).
                            _registry.Mutate(id, x => { if (needTag) x.TagAdded = true; if (applyPending) x.ApplyPending = false; });
                            _registry.Save();
                        }
                        if (needTag || (ent != null && ent.TagAdded) || ent == null) _tagOwnershipPending.TryRemove(id, out _);
                    }
                    else if (ent != null && !applyPending) { _registry.Mutate(id, x => x.ApplyPending = true); _registry.Save(); }
                }
                finally { _applyInFlight.TryRemove(id, out _); }
                // Honest reporting (secondary finding S2): a marker pass the repository did
                // NOT confirm is not a completed repair - the deferred retry (ApplyPending)
                // re-persists on the next event/pass. Never count an attempt as success.
                if (!persisted) changed = false;
            }
            return changed;
        }
    }

    /// <summary>The restore sentence: FIXED self-qualifying text while play-to-restore is
    /// enabled, nothing with it off. No provider lookup, no registry read, no probe -
    /// description generation must stay provider-free. Whether a compatible provider
    /// actually exists is decided at PLAY time; the sentence says so itself ("if a
    /// compatible provider is configured").</summary>
    private string RestoreSentence() => Cfg.RestoreOnPlayback ? PlayRestoreNotice : "";

    // ---------- restore-notice correction on settings change ----------
    // The restore sentence follows ONE setting (play-to-restore itself). When the settings
    // change it must be re-applied - in BOTH directions - and any legacy sentence
    // upgraded to the fixed one. Jellyfin's own ConfigurationUpdated event drives it: no
    // polling, no new dependencies, no full library rescan, and the sweep never queries a
    // provider.

    private void OnConfigUpdatedResweep(object sender, EventArgs e)
    {
        // Off the settings-save thread: a large library must never stall the settings
        // pipeline. Registry reads are lock-guarded; the per-item marker gates serialize
        // the sweep against concurrent delete/restore operations.
        Task.Run(() =>
        {
            try { ResweepRestoreSentences(); }
            catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: restore-notice resweep after a settings change failed - the next item update or startup pass corrects it"); }
        });
    }

    /// <summary>Re-apply the restore sentence on EVERY still-archived item: present while
    /// play-to-restore is on, absent with it off - both directions - and any legacy
    /// sentence upgraded to the fixed one. Metadata-only (registry + item lookups + the
    /// standard persist path): NO provider query, no rescan, and only items that actually
    /// change are persisted.</summary>
    public void ResweepRestoreSentences()
    {
        var entries = _registry.All();
        var corrected = 0;
        foreach (var ent in entries)
        {
            if (ent.State != "stubbed") continue;
            try { if (RefreshRestoreSentence(ent.ItemId)) corrected++; }
            catch (Exception ex) { _log.LogDebug(ex, "Archive on Delete: restore-notice resweep skipped {ItemId}", ent.ItemId); }
        }
        _log.LogDebug("Archive on Delete: restore-notice resweep over {Count} entries, {Corrected} corrected (play-to-restore {Flag})", entries.Count, corrected, Cfg.RestoreOnPlayback);
    }

    /// <summary>Rebuild one overview so the sentence matches the current flag state:
    /// fixed sentence while play-to-restore is on, omitted with it off, legacy RC wording
    /// upgraded, exactly one paragraph break between sentence and original description
    /// (legacy items never had one: a leading "\n\n" there is the user's own text and
    /// stays). null = nothing to change (no notice prefix, pre-sentence-era text, or
    /// already correct).</summary>
    private string RebuildSentence(string o)
    {
        var prefix = o.StartsWith(OverviewNotice, StringComparison.Ordinal) ? OverviewNotice
            : o.StartsWith(LegacyOverviewNotice, StringComparison.Ordinal) ? LegacyOverviewNotice
            : null;
        if (prefix == null) return null; // unmarked (or user-edited away): leave it alone
        var rest = o.Substring(prefix.Length);
        var oldSentence = rest.StartsWith(PlayRestoreNotice, StringComparison.Ordinal) ? PlayRestoreNotice
            : rest.StartsWith(LegacyPlayRestoreNotice, StringComparison.Ordinal) ? LegacyPlayRestoreNotice
            : rest.StartsWith(LegacyNoProviderRestoreNotice, StringComparison.Ordinal) ? LegacyNoProviderRestoreNotice
            : "";
        if (oldSentence.Length == 0)
        {
            // No sentence under the notice: the flag-off bare form keeps our "\n\n"
            // separator (correct it when the flag flips on); anything else is the
            // pre-sentence era and stays exactly as it is.
            if (!rest.StartsWith("\n\n", StringComparison.Ordinal)) return null;
            rest = rest.Substring(2);
        }
        else
        {
            var legacySentence = string.Equals(oldSentence, LegacyPlayRestoreNotice, StringComparison.Ordinal)
                || string.Equals(oldSentence, LegacyNoProviderRestoreNotice, StringComparison.Ordinal);
            rest = rest.Substring(oldSentence.Length); // any text after the sentence (the original description included) is kept
            // Legacy applies never added a paragraph break: a leading "\n\n" there is the
            // user's own text and stays exactly as it is.
            if (!legacySentence && rest.StartsWith("\n\n", StringComparison.Ordinal)) rest = rest.Substring(2); // the paragraph break is ours, not the user's
        }
        var rebuilt = prefix + RestoreSentence() + (rest.Length > 0 ? "\n\n" + rest : "");
        return string.Equals(rebuilt, o, StringComparison.Ordinal) ? null : rebuilt;
    }

    private bool RefreshRestoreSentence(string itemId)
    {
        var item = GetItemById(itemId);
        if (item == null) return false; // item gone from the library: nothing to correct
        var gate = _markerGates.GetOrAdd(itemId, _ => new object());
        lock (gate)
        {
            // Revalidate under the gate: a restore that completed while this sweep was
            // waiting must never be re-noticed.
            var live = _registry.FindByItem(itemId);
            if (live == null || live.State != "stubbed") return false;
            var o = item.Overview ?? "";
            var rebuilt = RebuildSentence(o);
            if (rebuilt == null) return false; // unmarked / no sentence under the notice / nothing to correct
            item.Overview = rebuilt;
            if (!PersistItem(item)) { _registry.Mutate(itemId, x => x.ApplyPending = true); _registry.Save(); } // deferred persist retries via the next event/pass
            return true;
        }
    }

    private static bool HasArchiveTag(BaseItem item) =>
        item.Tags != null && item.Tags.Any(t => string.Equals(t, ArchiveTag, StringComparison.OrdinalIgnoreCase));

    private static void AddArchiveTag(BaseItem item)
    {
        // BaseItem.Tags is a string[]: rebuild the array with our tag appended
        // (everything the user/provider had is kept, in order).
        item.Tags = (item.Tags ?? Array.Empty<string>()).Concat(new[] { ArchiveTag }).ToArray();
    }

    /// <summary>Remove ONLY the markers Archive on Delete added (exact suffix / exact notice prefix).
    /// User edits, provider data and anything else are left exactly as they are.</summary>
    // ONE strip per item at a time. Jellyfin raises ItemUpdated INLINE
    // from UpdateToRepositoryAsync, so a deferred-persist retry can re-enter StripMarkers
    // for the same item while the first strip's persist is still on the stack (the pending
    // flag is only cleared after the persist returns). Unbounded that recursion is a stack
    // overflow; a blocked retry simply runs on the next pass.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _stripInFlight = new();
    // Mirror on the APPLY side: a deferred-persist retry (ApplyPending) persists even
    // when nothing changed in memory, and the persist raises ItemUpdated INLINE -
    // without this guard the nested unchanged-retry would recurse until the stack
    // dies (exactly the hazard _stripInFlight exists for on the removal side).
    private readonly ConcurrentDictionary<string, byte> _applyInFlight = new();
    // Session-only: we added the Archived tag in memory but metadata persist failed before
    // ownership could be recorded. Same-session retry must still record TagAdded (restart
    // is covered because the failed persist left no tag in DB, so apply will re-add it).
    // The value is the exact Tags array instance we built: a strip may only remove THAT
    // instance (ours, never persisted) - a since-replaced array is someone else's tag.
    private readonly ConcurrentDictionary<string, string[]> _tagOwnershipPending = new(StringComparer.Ordinal);

    private bool StripMarkers(BaseItem item, bool eventDriven = false)
    {
        if (item == null) return false;
        var gk = item.Id.ToString();
        if (!_stripInFlight.TryAdd(gk, 0)) return false;
        // Same per-item gate as ApplyMarkers: application and removal never interleave
        // on one item (a strip running under an in-flight apply would be re-marked).
        var gate = _markerGates.GetOrAdd(gk, _ => new object());
        bool changed;
        if (eventDriven)
        {
            // Event-driven: NEVER block on the gate (see the _markerGates comment).
            // Busy -> defer via MarkersPending: the next item update / repair /
            // reconcile retries the strip until it sticks.
            if (!Monitor.TryEnter(gate))
            {
                _stripInFlight.TryRemove(gk, out _);
                DeferMarkerStrip(item);
                return false;
            }
            try { changed = StripMarkersCore(item); }
            finally { _stripInFlight.TryRemove(gk, out _); Monitor.Exit(gate); }
        }
        else
        {
            lock (gate)
            {
                try { changed = StripMarkersCore(item); }
                finally { _stripInFlight.TryRemove(gk, out _); }
            }
        }
        // A stripped leaf episode no longer keeps its container FULLY archived: recompute
        // the Series/Season ancestors right here - restore detection, manual unstub,
        // reconciliation and play-to-restore all funnel through this method. Containers
        // themselves are handled by their own recompute (RecomputeContainer), never here.
        if (item is Episode or Video)
        {
            try { RecomputeAncestors(item, false, eventDriven: eventDriven); } // a strip can never COMPLETE a container - strip-only walk
            catch (Exception ex) { _log.LogDebug(ex, "Archive on Delete: container ancestor recompute after stripping {Id} skipped (cosmetic)", item.Id); }
        }
        return changed;
    }

    private bool StripMarkersCore(BaseItem item)
    {
        var ent = _registry.FindByItem(item.Id.ToString());
        // Stale-event guard (removal direction): an entry that is - or is becoming - an
        // ACTIVE archive ("stubbing"/"stubbed") is NEVER stripped by a late event: the item
        // was restored and re-archived in between, and this strip belongs to the old cycle.
        // Internal restore flows flip the state BEFORE calling StripMarkers, so they are
        // unaffected; only stale event-driven retries are refused here.
        if (ent != null && (ent.State == "stubbed" || ent.State == "stubbing")) return false;
        // OWNERSHIP, not marker presence: a leaf's registry history proves the plugin
        // archived it; a container's proof is the sidecar's PER-MARKER claims - only
        // what the plugin actually added is removed. A user-authored suffix, notice
        // or tag that already existed is never claimed, and a never-archived
        // container has no sidecar at all.
        var container = IsArchiveContainer(item);
        var claims = container ? ParseContainerClaims(ReadContainerClaimsText(item.Id.ToString())) : null;
        // Pending in-memory claims from a FAILED sidecar write count as ownership too:
        // a restore before the retry succeeded must still strip the plugin's markers
        // (no stale markers) - the strip's DeleteContainerTagMarker then clears the
        // memory, so old claims can never resurrect.
        if (container && _containerClaimRetry.TryGetValue(item.Id.ToString(), out var pendingClaims))
            foreach (var c in ParseContainerClaims(pendingClaims)) claims.Add(c);
        // Known asymmetry (audit #7, documented not changed): a LEAF assumes it owns its
        // name suffix / notice (its registry history proves the plugin archived it), so a
        // USER-authored marker wearing the exact plugin string on a leaf is removed on
        // restore. Containers carry per-marker sidecar claims and are exact. Closing the
        // leaf gap needs per-marker registry fields + a legacy fallback - disproportionate
        // for the atypical cosmetic trigger.
        var ownsName = !container || claims.Contains("name");
        var ownsNotice = !container || claims.Contains("notice");
        var changed = false;
        var n = item.Name ?? "";
        if (ownsName && n.EndsWith(TitleMarker, StringComparison.Ordinal)) { item.Name = n.Substring(0, n.Length - TitleMarker.Length); changed = true; }
        var o = item.Overview ?? "";
        var noticeStripped = false;
        if (ownsNotice)
        {
            if (o.StartsWith(OverviewNotice, StringComparison.Ordinal)) { o = o.Substring(OverviewNotice.Length); changed = true; noticeStripped = true; }
            else if (o.StartsWith(LegacyOverviewNotice, StringComparison.Ordinal)) { o = o.Substring(LegacyOverviewNotice.Length); changed = true; noticeStripped = true; }
            // The play-to-restore sentence is stripped in EITHER flag state (current AND legacy
            // wording): an archive made while the option was on must clean up even if the
            // option is off by now. Only our notice comes off - the original description below
            // stays exactly as it was.
            var legacySentence = false;
            if (o.StartsWith(PlayRestoreNotice, StringComparison.Ordinal)) { o = o.Substring(PlayRestoreNotice.Length); changed = true; }
            else if (o.StartsWith(LegacyPlayRestoreNotice, StringComparison.Ordinal)) { o = o.Substring(LegacyPlayRestoreNotice.Length); changed = true; legacySentence = true; }
            else if (o.StartsWith(LegacyNoProviderRestoreNotice, StringComparison.Ordinal)) { o = o.Substring(LegacyNoProviderRestoreNotice.Length); changed = true; legacySentence = true; }
            // Legacy applies never added the paragraph break: only strip it when the sentence we
            // just removed was the current one (a legacy-era leading "\n\n" is the user's text).
            if (noticeStripped && !legacySentence && o.StartsWith("\n\n", StringComparison.Ordinal)) { o = o.Substring(2); changed = true; } // the paragraph break we added
        }
        if (changed) item.Overview = o;
        var badgeChanged = StripBadgeItem(item);
        if (badgeChanged) changed = true;
        // The Archived tag: ONLY the one the plugin added (registry TagAdded) is removed -
        // a pre-existing user/provider tag with the same name stays exactly as it is, and
        // an entry with no record of adding ours leaves the tag alone too.
        var tags = item.Tags;
        if (tags != null && tags.Any(t => string.Equals(t, ArchiveTag, StringComparison.OrdinalIgnoreCase)))
        {
            // Leaves: ONLY the tag the plugin recorded adding (registry TagAdded) goes -
            // a pre-existing user/provider tag stays. The one exception: a tag whose
            // ownership persist FAILED this session is provably ours when the item still
            // carries the exact array instance we built (a restore before any retry must
            // not ship it to the repository); a replaced array is never ours to remove.
            // Containers have no registry entry; the sidecar carries the same proof.
            var removeTag = ent != null
                ? (ent.TagAdded || (_tagOwnershipPending.TryGetValue(item.Id.ToString(), out var pendTags) && ReferenceEquals(pendTags, item.Tags)))
                : claims != null && claims.Contains("tag");
            if (removeTag)
            {
                item.Tags = tags.Where(t => !string.Equals(t, ArchiveTag, StringComparison.OrdinalIgnoreCase)).ToArray();
                changed = true;
            }
        }
        // A deferred persist leaves the cleanup PENDING - the flags
        // make reconciliation and the next item update RETRY the persist and the cleanup
        // until the repository accepts it (nothing is lost either way). ApplyPending rides
        // along: a strip that finally sticks also supersedes any deferred re-apply.
        var pending = ent != null && ent.MarkersPending;
        var applyPend = ent != null && ent.ApplyPending;
        // Container strip: in-memory markers may already be clean but a previous persist
        // failed (sidecar/claims were retained). Retry the persist so same-session
        // cleanup can complete; restart is covered by the sidecar on disk.
        var containerStripRetry = container && ent == null && !changed && (_containerClaimRetry.ContainsKey(item.Id.ToString()) || HasContainerTagMarker(item.Id.ToString()));
        var persisted = true;
        if (changed || pending || applyPend || containerStripRetry)
        {
            persisted = PersistItem(item);
            // The pending flag lives until ALL of the
            // cleanup is done - repository accepted the new image paths (persist), every
            // badge reference is restored (no ImageInfo points at badge artwork) AND the
            // stash folder delete actually completed. Any gap keeps the flag: the next
            // reconcile pass / item update retries (nothing is lost either way).
            var done = persisted;
            // Cleanup is attempted on EVERY accepted strip: badgeChanged/pending alone
            // would orphan the stash folder forever when a metadata refresh replaced the
            // badged picture (nothing references it anymore, so neither flag is ever set).
            // TryDeleteBadgeFolder refuses while anything still references badge artwork
            // and returns true when no folder is left - nothing is ever lost either way.
            if (persisted)
            {
                var df = BadgeDataFolder();
                var stillReferenced = !string.IsNullOrEmpty(df) &&
                    (item.ImageInfos ?? Array.Empty<ItemImageInfo>()).Any(x => StubBadge.IsBadgePath(df, x.Path));
                done = !stillReferenced && TryDeleteBadgeFolder(item);
            }
            if (ent != null && (ent.MarkersPending != !done || (done && ent.ApplyPending)))
            {
                _registry.Mutate(ent.ItemId, x => { x.MarkersPending = !done; if (done) x.ApplyPending = false; });
                _registry.Save();
            }
            // The sidecar proof goes once a strip cleared the container's plugin
            // markers AND the repository confirmed the persist. A deferred/failed
            // persist keeps the sidecar + in-memory claims so same-session and
            // post-restart retries can still prove ownership.
            if (ent == null && container && (changed || containerStripRetry) && persisted) DeleteContainerTagMarker(item.Id.ToString());
        }
        // Honest reporting (mirrors ApplyMarkers / S2): a strip whose metadata persist the
        // repository did NOT confirm is a pending retry (MarkersPending), not a completed
        // repair - the in-memory cleanup happened, the counts must not claim success.
        if (changed && !persisted) changed = false;
        return changed;
    }

    // ---------- ARCHIVED picture badge ----------

    private static bool IsBadgeableImage(ItemImageInfo ii) =>
        ii != null && !string.IsNullOrEmpty(ii.Path) &&
        (ii.Type == MediaBrowser.Model.Entities.ImageType.Primary || ii.Type == MediaBrowser.Model.Entities.ImageType.Thumb);

    /// <summary>Folder for badge stashes: the plugin data folder; falls back to the registry
    /// folder (the same folder in production - keeps the flow exercisable without a host).</summary>
    private string BadgeDataFolder()
    {
        try { var df = Plugin.Instance?.DataFolderPath; if (!string.IsNullOrEmpty(df)) return df; }
        catch { /* host not fully constructed - registry folder is the same place in prod */ }
        return Path.GetDirectoryName(_registry.RegistryPath);
    }

    /// <summary>Delete a badge stash folder - VALIDATED: only a real Guid item id can name
    /// one of our stash folders, so a corrupt registry id can never steer the delete.</summary>
    private void TryDeleteBadgeStash(string itemId)
    {
        if (!Guid.TryParse(itemId, out _)) return;
        var dfo = BadgeDataFolder();
        if (string.IsNullOrEmpty(dfo)) return;
        try { Directory.Delete(StubBadge.ImagesFolder(dfo, itemId), true); }
        catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: badge stash cleanup failed for item {Item}", itemId); }
    }

    private void OnItemAddedDetectRestore(object sender, ItemChangeEventArgs e)
    {
        try
        {
            var item = e?.Item;
            if (item == null) return;
            var entry = _registry.FindByItem(item.Id.ToString());
            if (entry == null)
            {
                // Archive fulfilment: a brand-new item carrying the exact native identity of
                // an obsolete archive record (renamed restoration / independent replacement)
                // retires it. Runs BEFORE the ancestor recompute so a Case-B stub removal is
                // already reflected when the container status is re-derived.
                try { TryFulfillFromItem(item); }
                catch (Exception ex) { _log.LogDebug(ex, "Archive on Delete: fulfilment check on item-added skipped"); }
                // Brand-new title, no archive history - but a new episode/season under a
                // marked container can break its fully-archived status: recompute
                // ancestors. addWalk: a marked container that STILL qualifies (e.g. an
                // empty season added under a fully archived show) keeps its indicators;
                // a real unarchived episode still strips them.
                if (item is Episode or Season)
                {
                    try { RecomputeAncestors(item, false, addWalk: true, eventDriven: true); }
                    catch (Exception ex) { _log.LogDebug(ex, "Archive on Delete: container ancestor recompute after item-added skipped"); }
                }
                return;
            }
            TryDetectRestore(item, entry);
        }
        catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: restore detection on item-added skipped"); DiagnosticsLog.Record("restore-detection-failed", "Restore detection on item-added failed - will retry on the next event"); }
    }

    /// <summary>Single-entry restore detection for Jellyfin's own item events (a library
    /// scan raises ItemUpdated for a re-resolved title, ItemAdded when a purged title is
    /// re-resolved): a DEFINITELY real file back at an archived entry's path is a verified
    /// restoration - flipped with the SAME evidence checks and per-path lock as
    /// reconciliation, never a provider request. Busy paths defer to the next event; no
    /// full-registry pass runs per event. Returns true when the entry was flipped
    /// (restored/missing) so callers skip marker re-apply.</summary>
    private bool TryDetectRestore(BaseItem item, StubEntry entry)
    {
        if (_registry.DestructiveOpsBlocked) return false;
        var lk = StubRegistry.PathLock(entry.Path);
        if (!System.Threading.Monitor.TryEnter(lk)) return false; // an active op owns this path - defer
        try
        {
            var live = _registry.FindByItem(entry.ItemId); // reload under lock - never act through a stale snapshot
            if (live == null) return false;
            if (live.State == "stubbed")
            {
                var pfs = ArchiveFileProbe.Probe(live.Path);
                if (pfs == ArchiveFileState.Uncertain) return false; // unreachable storage - keep state
                if (pfs == ArchiveFileState.VerifiedMissing)
                {
                    // NEVER call a missing file "restored" - it is missing
                    _registry.Mutate(live.ItemId, x => x.State = "missing");
                    if (!_registry.Save()) _log.LogWarning("Archive on Delete: registry save failed after restore detection of {ItemId} - a restart reconciles from the file evidence", live.ItemId);
                    return true;
                }
                var k = StubFormat.Inspect(live.Path).Kind;
                if (k == StubFormat.Kind.Confirmed || k == StubFormat.Kind.Legacy || k == StubFormat.Kind.Ambiguous)
                    return false; // healthy stub / ambiguous - caller re-applies markers
                // a DEFINITELY real (non-stub) file is back at the path: restoration verified
                _registry.Mutate(live.ItemId, x => x.State = "restored");
                if (!_registry.Save()) _log.LogWarning("Archive on Delete: registry save failed after restore detection of {ItemId} - a restart reconciles from the file evidence", live.ItemId);
                StripMarkers(item, eventDriven: true); // event thread: never block on the gate (defer via MarkersPending)
                _log.LogInformation("Archive on Delete: restored \"{Title}\" - real file detected at the recorded path (item event)", live.Title);
                return true;
            }
            if (live.State == "awaiting-restoration" || live.State == "re-requested" || live.State == "missing" || live.State == "deleted")
            {
                // placeholder gone; a DEFINITELY real file dropped back - by hand OR by the
                // provider after a re-request - is a verified restoration
                if (ArchiveFileProbe.Probe(live.Path) == ArchiveFileState.Exists && IsDefinitelyReal(live.Path))
                {
                    _registry.Mutate(live.ItemId, x => x.State = "restored");
                    if (!_registry.Save()) _log.LogWarning("Archive on Delete: registry save failed after restore detection of {ItemId} - a restart reconciles from the file evidence", live.ItemId);
                    StripMarkers(item, eventDriven: true); // event thread: never block on the gate (defer via MarkersPending)
                    _log.LogInformation("Archive on Delete: restored \"{Title}\" - real file detected at the recorded path (item event)", live.Title);
                    return true;
                }
            }
            return false;
        }
        finally { System.Threading.Monitor.Exit(lk); }
    }

    // ---------- archive fulfilment (renamed restorations / redundant archives) ----------

    /// <summary>States a fulfilment match may retire. "deleted" (intentional purge
    /// tombstone), "restored", "stubbing" and "aborted" are NEVER fulfilled - the record
    /// stays exactly as it is.</summary>
    private static readonly string[] FulfillableStates = { "stubbed", "missing", "awaiting-restoration", "re-requested" };

    private static bool IsFulfillable(string state) => Array.IndexOf(FulfillableStates, state) >= 0;

    /// <summary>Provider-id snapshot: non-empty values only, null when nothing remains
    /// (no evidence). Case-insensitive keys - Jellyfin's provider ids are case-stable.</summary>
    private static Dictionary<string, string> SnapshotProviderIds(IDictionary<string, string> src)
    {
        if (src == null) return null;
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in src) if (!string.IsNullOrWhiteSpace(kv.Value)) d[kv.Key] = kv.Value;
        return d.Count > 0 ? d : null;
    }

    /// <summary>Resolver-level series identity of an episode: the property the scanner
    /// fills, falling back to the on-demand resolver (rare). Null = no evidence.</summary>
    private static string SeriesPukOf(Episode ep)
    {
        try { return !string.IsNullOrEmpty(ep.SeriesPresentationUniqueKey) ? ep.SeriesPresentationUniqueKey : ep.FindSeriesPresentationUniqueKey(); }
        catch { return null; }
    }

    /// <summary>True when the candidate item was created AFTER the record was stubbed - the
    /// minimal evidence that the item is a restoration/replacement and not a copy that
    /// already existed when the user archived the title. Fail CLOSED: an unparseable or
    /// missing StubbedAt (corrupt/legacy record) proves nothing, so fulfilment is refused -
    /// the record stays for manual review instead of retiring on guesswork.</summary>
    private static bool PostdatesRecord(BaseItem item, StubEntry live)
    {
        try
        {
            if (!DateTime.TryParse(live.StubbedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var stubbed)) return false;
            return AsUtc(item.DateCreated) > AsUtc(stubbed);
        }
        catch { return false; }
    }

    private static DateTime AsUtc(DateTime d) => d.Kind switch
    {
        DateTimeKind.Utc => d,
        DateTimeKind.Local => d.ToUniversalTime(),
        _ => DateTime.SpecifyKind(d, DateTimeKind.Utc) // Unspecified: Jellyfin stores UTC
    };

    /// <summary>Physical root of the item's library (the first covered-library root that
    /// contains the item's folder), normalized - the fulfilment scope key. "" = unresolved:
    /// an entry with an empty root is never matched, and an item whose root cannot be
    /// resolved matches nothing (fail closed).</summary>
    private string LibraryRootOf(BaseItem item)
    {
        try
        {
            var itemPath = (item.ContainingFolderPath ?? (string.IsNullOrEmpty(item.Path) ? "" : Path.GetDirectoryName(item.Path))) ?? "";
            if (itemPath.Length == 0) return "";
            var norm = NormalizePath(itemPath);
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            // A1: a typo'd id list makes the scope key unresolvable - fail closed ("" matches nothing).
            if (!TrySplitIdList(Cfg.EnabledLibraryIds, out var ids) || !TrySplitIdList(Cfg.ExcludedLibraryIds, out var excludedIds)) return "";
            var (roots, allResolved, _) = ResolveLibraryRoots(ids, excludedIds);
            if (!allResolved) return "";
            foreach (var root in roots)
                if (norm.Equals(root, cmp) || norm.StartsWith(root + "/", cmp)) return root;
            return "";
        }
        catch { return ""; }
    }

    /// <summary>Collection-membership keys (e.g. "TmdbCollection") are never identity:
    /// two DIFFERENT movies in the same franchise share them (blocker B1). They can
    /// neither confirm a match nor veto one.</summary>
    private static bool IsCollectionKey(string key)
        => key != null && key.EndsWith("collection", StringComparison.OrdinalIgnoreCase);

    /// <summary>Exact provider-id evidence: at least one shared NON-COLLECTION key with
    /// an equal value, and NO conflicting key (a key present on both sides with different
    /// values is a different title - never a match). An empty snapshot never matches.</summary>
    private static bool ProviderIdentityMatch(StubEntry e, BaseItem item)
    {
        if (e.IdentityProviderIds == null || e.IdentityProviderIds.Count == 0) return false;
        var cur = item.ProviderIds;
        foreach (var kv in e.IdentityProviderIds)
        {
            if (IsCollectionKey(kv.Key)) continue;
            if (cur != null && cur.TryGetValue(kv.Key, out var v) && !string.Equals(v, kv.Value, StringComparison.Ordinal)) return false; // conflict
        }
        return e.IdentityProviderIds.Any(kv => !IsCollectionKey(kv.Key) && cur != null && cur.TryGetValue(kv.Key, out var v2) && string.Equals(v2, kv.Value, StringComparison.Ordinal));
    }

    private static bool ProviderConflict(IDictionary<string, string> snap, IDictionary<string, string> cur)
    {
        if (snap == null || cur == null) return false;
        foreach (var kv in snap)
        {
            if (IsCollectionKey(kv.Key)) continue; // collection membership is neither identity nor conflict (B1)
            if (cur.TryGetValue(kv.Key, out var v) && !string.Equals(v, kv.Value, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>Exact native-metadata identity check between an entry's snapshot and a
    /// candidate item. Episodes: resolver-level series identity (SeriesPresentationUniqueKey)
    /// + season/episode numbers must agree exactly; provider ids may only corroborate (a
    /// conflict vetoes). Everything else: provider-id evidence is required. Pure in-memory -
    /// no file system, no library enumeration (the library-root equality is checked by the
    /// caller, which alone pays for the config resolution).</summary>
    private static bool IdentityEvidence(StubEntry e, BaseItem item)
    {
        // Media types never fulfil each other's records (blocker B2): a numeric provider
        // id can collide ACROSS types (an episode's id equal to a movie's) - only the
        // same kind may ever pair. Legacy records without a Kind keep prior behaviour.
        var itemKind = item is Episode ? "episode" : item is Movie ? "movie" : item is Video ? "video" : null;
        if (itemKind == null) return false;
        if (!string.IsNullOrEmpty(e.Kind) && !string.Equals(e.Kind, itemKind, StringComparison.Ordinal)) return false;
        if (item is Episode ep)
        {
            if (string.IsNullOrEmpty(e.IdentitySeriesPuk)) return false;
            if (!string.Equals(ep.SeriesPresentationUniqueKey, e.IdentitySeriesPuk, StringComparison.Ordinal)) return false;
            if (ep.ParentIndexNumber == null || ep.IndexNumber == null) return false;
            if (e.IdentitySeason != ep.ParentIndexNumber || e.IdentityEpisode != ep.IndexNumber) return false;
            // Episode range must match exactly. Legacy records without a captured range are ambiguous -> refuse.
            if (!e.IdentityEpisodeRangeCaptured) return false;
            if (e.IdentityEpisodeEnd != ep.IndexNumberEnd) return false;
            return !ProviderConflict(e.IdentityProviderIds, item.ProviderIds);
        }
        return ProviderIdentityMatch(e, item);
    }

    /// <summary>Re-entry guard for fulfilment's DeleteItem calls. Jellyfin 13 raises
    /// ItemUpdated SYNCHRONOUSLY on the calling thread from inside DeleteItem (the
    /// version-group branch persists the remaining alternates with
    /// UpdateToRepositoryAsync(...).GetAwaiter().GetResult()). A fulfilment re-entered
    /// from that inline event would call DeleteItem on the same still-active record
    /// before RetireRecord runs - unbounded recursion and a stack overflow (reproduced
    /// live on 13.0.0: depth 400+ within ~0.3 s, WER 0xc00000fd). The path lock cannot
    /// help (re-entrant on this thread); a thread-local flag can: while this thread is
    /// inside our own DeleteItem, a re-entrant fulfilment attempt is a no-op - the
    /// outer call completes and retires the record, and any later event re-checks
    /// from a clean stack.</summary>
    [ThreadStatic] private static bool _fulfilDeletingItem;

    /// <summary>Archive fulfilment, event-driven: a brand-new library item (no registry
    /// entry of its own) that carries the EXACT native identity of an obsolete archive
    /// record - same library, same provider ids (or series identity + episode numbers) -
    /// retires that record. Covers renamed restorations (the replacement lives under a new
    /// name) and independent replacements next to a surviving stub. Never a provider
    /// request, never a search, never a library enumeration: the candidate scan is an
    /// in-memory registry filter, the guards and the file evidence are checked only for
    /// the rare candidate. Ambiguous matches, conflicting identities, grouped multi-version
    /// siblings, uncertain storage and identity-less legacy records are all left alone
    /// (one documented exception: a verified plugin stub at the recorded path - see
    /// TryFulfill).</summary>
    private bool TryFulfillFromItem(BaseItem item)
    {
        if (_fulfilDeletingItem) { _log.LogDebug("Archive on Delete: fulfilment re-entry suppressed - this thread is inside its own DeleteItem"); return false; }
        if (_registry.DestructiveOpsBlocked) return false;
        if (!(item is Video)) return false; // movies, episodes, home videos - never containers or other media
        // O(1) fast path (perf audit 2026-12-24): EVERY fulfilment candidate must carry
        // identity evidence (a non-empty IdentityLibraryRoot). A registry with none can
        // never produce a candidate - skip the full-list copy + scan that every item
        // event used to pay for. Behaviour-identical: the slow path's set is empty too.
        if (!_registry.AnyIdentityEvidence) return false;
        // Locked filtered scan (perf audit 2026-12-24): no All() copy per event. Safe
        // because TryFulfill re-reads the live record under the path lock before any
        // destructive step ("never act through a stale snapshot").
        var candidates = _registry.FindAll(e => IsFulfillable(e.State) && !string.IsNullOrEmpty(e.IdentityLibraryRoot) && IdentityEvidence(e, item));
        _log.LogDebug("Archive on Delete: fulfil-check '{Title}' ({Id}) - {Total} records, {Count} candidate(s)", item.Name, item.Id, _registry.Count, candidates.Count);
        if (candidates.Count == 0) return false;
        var root = LibraryRootOf(item); // config resolution only when a candidate exists
        if (root.Length == 0) { _log.LogDebug("Archive on Delete: fulfilment for '{Title}' - library root unresolved", item.Name); return false; }
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        candidates = candidates.Where(e => string.Equals(e.IdentityLibraryRoot, root, cmp)).ToList();
        if (candidates.Count == 0) { _log.LogDebug("Archive on Delete: fulfilment for '{Title}' - no candidate in library root {Root}", item.Name, root); return false; }
        if (candidates.Count > 1)
        {
            _log.LogDebug("Archive on Delete: '{Title}' matches {Count} archive records - ambiguous, nothing retired", item.Name, candidates.Count);
            return false;
        }
        return TryFulfill(candidates[0], item);
    }

    /// <summary>The single-candidate fulfilment, under the recorded path's lock with a
    /// fresh registry reload. File evidence at the RECORDED path decides the case:
    /// stub gone -> retire the obsolete record (+ defensive stale-item cleanup);
    /// verified plugin stub still present -> remove the stub (file + entry-only library
    /// delete) and retire; a real file back at the path -> the exact-path restoration flow
    /// owns it, never touched here. Every failure keeps the record for a later event.</summary>
    private bool TryFulfill(StubEntry entry, BaseItem item)
    {
        var lk = StubRegistry.PathLock(entry.Path);
        if (!System.Threading.Monitor.TryEnter(lk)) { _log.LogDebug("Archive on Delete: fulfilment deferred - {Path} is busy", entry.Path); return false; } // an active op owns this path - a later event retries
        try
        {
            var live = _registry.FindByItem(entry.ItemId); // reload under lock - never act through a stale snapshot
            if (live == null || !IsFulfillable(live.State)) { _log.LogDebug("Archive on Delete: fulfilment for '{Title}' - record gone or state {State}", entry.Title, live?.State); return false; }
            // Excluded paths are out of the plugin's scope: while the recorded stub's (or
            // the replacement's) path is excluded, auto-fulfilment must not act - defer
            // and keep everything (secondary finding S1).
            if (IsExcluded(live.Path) || IsExcluded(item.Path ?? "")) { _log.LogDebug("Archive on Delete: fulfilment for '{Title}' - path excluded, deferred (nothing removed)", entry.Title); return false; }
            if (string.IsNullOrEmpty(live.IdentityLibraryRoot)) { _log.LogDebug("Archive on Delete: fulfilment for '{Title}' - no library identity", entry.Title); return false; }
            var root = LibraryRootOf(item);
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (root.Length == 0 || !string.Equals(root, live.IdentityLibraryRoot, cmp)) { _log.LogDebug("Archive on Delete: fulfilment for '{Title}' - root mismatch ({Root} vs {Lib})", entry.Title, root, live.IdentityLibraryRoot); return false; }
            if (!IdentityEvidence(live, item)) { _log.LogDebug("Archive on Delete: fulfilment for '{Title}' - identity evidence mismatch", entry.Title); return false; }
            // A copy that already existed when the user archived this title is not a
            // restoration of it: an alternate/grouped version must never retire an
            // intentional archive record on its next item event.
            if (!PostdatesRecord(item, live)) { _log.LogDebug("Archive on Delete: fulfilment for '{Title}' - replacement predates the archive record", entry.Title); return false; }

            // The replacement must be a DEFINITELY real file at a DIFFERENT path.
            if (string.IsNullOrEmpty(item.Path) || string.Equals(item.Path, live.Path, StubRegistry.PathCmp)) { _log.LogDebug("Archive on Delete: fulfilment for '{Title}' - replacement missing or at the recorded path", entry.Title); return false; }
            if (!File.Exists(item.Path)) { _log.LogDebug("Archive on Delete: fulfilment for '{Title}' - replacement file vanished", entry.Title); return false; }
            if (StubFormat.Inspect(item.Path).Kind != StubFormat.Kind.NotStub) { _log.LogDebug("Archive on Delete: fulfilment for '{Title}' - replacement is not a definitely real file", entry.Title); return false; }

            // LookupItem distinguishes DEFINITE ABSENCE (oldItem null, guard/gaps below are
            // then exact) from LOOKUP FAILURE (the item says nothing - defer, remove nothing;
            // a failed lookup must never be read as "no stale entry").
            // The lookup runs BEFORE the recorded path is probed: it is the slow, re-entrant
            // step, and verifying first would leave a check-to-delete window in which a
            // restoration could plant a REAL file at the recorded path (FF21).
            var (oldItem, oldItemLookupFailed) = LookupItem(live.ItemId);
            if (oldItemLookupFailed) { _log.LogDebug("Archive on Delete: fulfilment for '{Title}' - old-item lookup failed, deferred (nothing removed)", entry.Title); DiagnosticsLog.Record("fulfilment-lookup-failed", "Fulfilment deferred - old-item lookup failed, nothing removed"); return false; }
            var pfs = ArchiveFileProbe.Probe(live.Path);
            if (pfs == ArchiveFileState.Uncertain) { _log.LogDebug("Archive on Delete: fulfilment for '{Title}' - recorded-path storage uncertain", entry.Title); return false; } // unreachable storage - fail closed
            var insp = pfs == ArchiveFileState.Exists ? StubFormat.Inspect(live.Path) : null;
            // Grouped multi-version items share a presentation key: a sibling version is
            // not an independent replacement - never guess between them. Exception: when the
            // recorded path holds THIS plugin's verified stub (header OpId present on both
            // sides and matching - ownership proven, fail closed otherwise), the record is
            // obsolete by construction and the old item is only the library shell over that
            // stub - and Jellyfin folds same-episode files into one version group on its own
            // ("Demoting old primary ... to alternate of new primary ..."), so the Case-B
            // pairing would otherwise never be able to fulfil. A REAL file at the recorded
            // path never reaches the guard (the branch below returns first), and a vanished
            // file keeps the conservative guard (FF7).
            bool verifiedStub = insp != null
                && (insp.Kind == StubFormat.Kind.Confirmed || insp.Kind == StubFormat.Kind.Legacy)
                && !string.IsNullOrEmpty(live.OpId) && !string.IsNullOrEmpty(insp.OpId)
                && string.Equals(live.OpId, insp.OpId, StringComparison.Ordinal);
            if (oldItem != null && !verifiedStub && !string.IsNullOrEmpty(oldItem.PresentationUniqueKey)
                && string.Equals(oldItem.PresentationUniqueKey, item.PresentationUniqueKey, StringComparison.OrdinalIgnoreCase))
            { _log.LogDebug("Archive on Delete: fulfilment for '{Title}' - presentation-key sibling (grouped multi-version), skipped", entry.Title); DiagnosticsLog.Record("fulfilment-ambiguous-sibling", "Fulfilment skipped - grouped multi-version sibling, ambiguous"); return false; }

            // The replacement's OWN evidence must be FRESH at cleanup time (blockers B3/B4):
            // it was verified before the (slow) lookup, and the lookup is exactly the window
            // in which a restoration can undo it (file vanishes) or replace it with another
            // stub. Re-check existence + definitely-real right before anything destructive;
            // defer and remove NOTHING otherwise.
            if (!File.Exists(item.Path) || StubFormat.Inspect(item.Path).Kind != StubFormat.Kind.NotStub)
            { _log.LogDebug("Archive on Delete: fulfilment for '{Title}' - replacement evidence stale at cleanup time, deferred (nothing removed)", entry.Title); DiagnosticsLog.Record("fulfilment-replacement-stale", "Fulfilment deferred - replacement no longer a definitely real file at cleanup time, nothing removed"); return false; }

            if (pfs == ArchiveFileState.Exists)
            {
                if (insp.Kind != StubFormat.Kind.Confirmed && insp.Kind != StubFormat.Kind.Legacy) { _log.LogDebug("Archive on Delete: fulfilment for '{Title}' - recorded path holds {Kind}, not a plugin stub", entry.Title, insp.Kind); return false; } // real file / ambiguous / unknown: not this flow's case
                // Stub present alongside an independent replacement: remove ONLY the verified plugin stub.
                // Re-verify ownership IMMEDIATELY before the delete (FF21): a fresh probe +
                // header inspection + OpId match shrinks the check-to-delete window to the
                // two file reads - a file planted between verification and deletion is never removed.
                if (!StubStillVerified(live)) { _log.LogDebug("Archive on Delete: fulfilment for '{Title}' - stub ownership not proven at delete time (matching non-empty OpId required)", entry.Title); DiagnosticsLog.Record("fulfilment-ownership-unproven", "Fulfilment skipped - stub ownership not proven"); return false; } // not provably our stub - fail closed
                var oldItemSamePath = oldItem != null && !string.IsNullOrEmpty(oldItem.Path) && string.Equals(NormalizePath(oldItem.Path), NormalizePath(live.Path), StubRegistry.PathCmp);
                if (oldItem != null && !oldItemSamePath)
                {
                    _log.LogInformation("Archive on Delete: fulfilment for '{Title}' - old library item not at recorded path; stale entry will not be removed", live.Title);
                    DiagnosticsLog.Record("fulfilment-olditem-moved", "Fulfilment skipped stale-entry removal - old item path differs from recorded path");
                }
                try { File.Delete(live.Path); }
                catch (Exception ex)
                {
                    _log.LogError(ex, "Archive on Delete: fulfilment could not remove the stub at {Path} - record kept", live.Path);
                    return false;
                }
                if (oldItem != null && oldItemSamePath)
                {
                    _fulfilDeletingItem = true;
                    try { _library.DeleteItem(oldItem, EntryOnlyDelete); } // entry-only: the file is already gone
                    catch (Exception ex)
                    {
                        _log.LogError(ex, "Archive on Delete: fulfilment could not remove the stale library entry for {Path} - record kept (the next scan cleans the entry; the retry retires the record)", live.Path);
                        return false;
                    }
                    finally { _fulfilDeletingItem = false; }
                }
                RetireRecord(live, item, "renamed restoration fulfilled (stub removed)");
                return true;
            }

            // VerifiedMissing: the obsolete record is retired; a lingering stale item is
            // removed entry-only (defensive - the scan normally already dropped it).
            if (oldItem != null)
            {
                var same = !string.IsNullOrEmpty(oldItem.Path) && string.Equals(NormalizePath(oldItem.Path), NormalizePath(live.Path), StubRegistry.PathCmp);
                if (same)
                {
                    _fulfilDeletingItem = true;
                    try { _library.DeleteItem(oldItem, EntryOnlyDelete); }
                    catch (Exception ex)
                    {
                        _log.LogError(ex, "Archive on Delete: fulfilment stale-item cleanup failed for {Path} - record kept", live.Path);
                        return false;
                    }
                    finally { _fulfilDeletingItem = false; }
                }
                else
                {
                    _log.LogInformation("Archive on Delete: fulfilment for '{Title}' - old library item not at recorded path; stale entry not removed", live.Title);
                    DiagnosticsLog.Record("fulfilment-olditem-moved", "Fulfilment skipped stale-entry removal - old item path differs from recorded path");
                }
            }
            RetireRecord(live, item, "renamed restoration fulfilled");
            return true;
        }
        finally { System.Threading.Monitor.Exit(lk); }
    }

    /// <summary>Final ownership gate immediately before stub deletion (FF21): the recorded
    /// path must STILL hold this record's verified plugin stub - fresh probe + header
    /// inspection + matching non-empty OpId. Shrinks the check-to-delete window to the
    /// unavoidable minimum; a file planted mid-flow is never removed.</summary>
    private bool StubStillVerified(StubEntry live)
    {
        if (ArchiveFileProbe.Probe(live.Path) != ArchiveFileState.Exists) return false;
        var insp = StubFormat.Inspect(live.Path);
        return (insp.Kind == StubFormat.Kind.Confirmed || insp.Kind == StubFormat.Kind.Legacy)
            && !string.IsNullOrEmpty(live.OpId) && !string.IsNullOrEmpty(insp.OpId)
            && string.Equals(live.OpId, insp.OpId, StringComparison.Ordinal);
    }

    /// <summary>Retire a fulfilled record: badge stash cleanup, registry removal, honest
    /// persistence reporting. The replacement item keeps everything native (watch history
    /// included - Jellyfin carries it over itself); no metadata is touched, ever.</summary>
    private void RetireRecord(StubEntry live, BaseItem item, string reason)
    {
        TryDeleteBadgeStash(live.ItemId);
        if (!_registry.Remove(live.ItemId))
            _log.LogWarning("Archive on Delete: fulfilment of '{Title}' found no record to retire - nothing persisted", live.Title);
        else if (!_registry.Save())
            _log.LogError("Archive on Delete: fulfilment of '{Title}' changed library state but the registry save FAILED - a restart reconciles from the file evidence", live.Title);
        else
            _log.LogInformation("Archive on Delete: {Title} - {Reason}; obsolete archive record retired", live.Title, reason);
        try { NotifyLibraryChanged(item); }
        catch (Exception ex) { _log.LogDebug(ex, "Archive on Delete: library-change notification failed after fulfilment of {Title}", live.Title); }
    }

    private void OnItemUpdatedForBadge(object sender, ItemChangeEventArgs e)
    {
        try
        {
            var item = e?.Item;
            if (item == null) return;
            var id = item.Id.ToString();
            // Containers (Series/Season) never carry registry entries: their indicators
            // are DERIVED from the episodes - recompute on every update (idempotent;
            // persist-only-on-change makes our own persist's inline bounce a no-op).
            if (IsArchiveContainer(item)) { RecomputeContainer(item, eventDriven: true); return; }
            var entry = _registry.FindByItem(id);
            if (entry != null && TryDetectRestore(item, entry)) return; // restored from file evidence - never re-apply markers
            if (entry == null || entry.State != "stubbed")
            {
                // Archive fulfilment on the post-scrape update: the replacement item only
                // grows its provider ids / series identity AFTER the metadata resolvers run,
                // so the add event often cannot match yet - this update is the retry.
                if (entry == null)
                {
                    try { TryFulfillFromItem(item); }
                    catch (Exception ex) { _log.LogDebug(ex, "Archive on Delete: fulfilment check on item-update skipped"); }
                }
                // Deferred-cleanup retry - a restore whose metadata
                // persistence was deferred left markers/badge stash pending; the next
                // item update retries the strip until it sticks. The manifest is NOT
                // required: a badge-less archive defers its metadata cleanup the same way.
                if (entry != null && entry.MarkersPending) StripMarkers(item, eventDriven: true);
                return;
            }
            // Refresh survival: a metadata re-scrape can overwrite the archive indicators
            // (title / description / tags) - put them back. ApplyMarkers is idempotent and
            // persists only on change, so the inline ItemUpdated raised by that persist is
            // a no-op re-entry (no bounce); a CROSS-THREAD delivery never blocks here
            // (eventDriven defer - see the _markerGates comment).
            ApplyMarkers(item, eventDriven: true);
            if (!Cfg.BadgeEnabled) return;
            if (_badgeLastApply.TryGetValue(id, out var last) && (DateTime.UtcNow - last).TotalSeconds < 5) return;
            var df = BadgeDataFolder();
            if (string.IsNullOrEmpty(df)) return;
            // Already-badged pictures are NOT skipped here: an upgrade may carry an
            // outdated badge - ApplyBadgeIfPossible rebuilds it from the stashed original
            // and skips the write when the current composite already matches on disk.
            if (!(item.ImageInfos ?? Array.Empty<ItemImageInfo>()).Any(x => IsBadgeableImage(x) && File.Exists(x.Path))) return;
            // Under the per-item gate with a FRESH registry revalidation: the entry read
            // above can be stale by now (a restore may have completed while this event
            // waited) - a restored/re-archived item is never re-badged by a late event.
            ApplyBadgeGated(item, eventDriven: true);
        }
        catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: marker/badge re-apply after item update skipped"); }
    }

    /// <summary>Badge application under the SAME per-item gate as the markers, with a FRESH
    /// registry revalidation: a restore that completed while this call waited (or a stale
    /// event aimed at a restored/re-archived item) must never be badged. Only a live
    /// "stubbed" entry gets artwork stamped.</summary>
    private void ApplyBadgeGated(BaseItem item, bool eventDriven = false)
    {
        var id = item.Id.ToString();
        var gate = _markerGates.GetOrAdd(id, _ => new object());
        if (eventDriven)
        {
            // Event-driven: never block (see the _markerGates comment). Badges carry no
            // pending flag and a defer schedules no verify round: the next item event,
            // the repair pass or the startup reconcile re-stamps.
            if (!Monitor.TryEnter(gate)) return;
            try { ApplyBadgeGatedCore(item, id); }
            finally { Monitor.Exit(gate); }
            return;
        }
        lock (gate) { ApplyBadgeGatedCore(item, id); }
    }

    private void ApplyBadgeGatedCore(BaseItem item, string id)
    {
        var ent = _registry.FindByItem(id);
        if (ent == null || !IsFulfillable(ent.State)) return;
        ApplyBadgeIfPossible(item);
    }

    /// <summary>Stamp the badge onto Primary/Thumb pictures: stash originals under the data
    /// folder, write badged copies beside them, repoint the item's ImageInfos, persist.
    /// The manifest is written ATOMICALLY and only then the artwork is repointed - an item
    /// never references badge files that undo could not find. Best effort only - a failure
    /// here must never fail an archive.</summary>
    private void ApplyBadgeIfPossible(BaseItem item)
    {
        if (!Cfg.BadgeEnabled) return; // enforced at EVERY badge application entry point
        var df = BadgeDataFolder();
        if (string.IsNullOrEmpty(df)) return;
        var id = item.Id.ToString();
        var folder = StubBadge.ImagesFolder(df, id);
        var applied = new List<StubBadgeManifestEntry>();
        var repoints = new List<(ItemImageInfo Info, string BadgePath)>();
        var touched = false;
        foreach (var ii in (item.ImageInfos ?? Array.Empty<ItemImageInfo>()).Where(IsBadgeableImage).ToList())
        {
            // An upgrade must not strand an outdated badge: when the item already points
            // at badge artwork, rebuild from the STASHED ORIGINAL - never from the badged
            // file (that would double-darken) and never overwrite the stash. The manifest
            // (and its OrigPath semantics) stays exactly as it was: only the badge bytes
            // are refreshed in place, and the write is skipped when the current composite
            // already matches on disk.
            var alreadyBadged = StubBadge.IsBadgePath(df, ii.Path);
            var origPath = alreadyBadged ? StubBadge.OrigPath(df, id, ii.Type.ToString()) : ii.Path;
            if (alreadyBadged && !File.Exists(origPath)) continue; // nothing to rebuild from - leave as it is
            byte[] bytes;
            try { bytes = File.ReadAllBytes(origPath); } catch { DiagnosticsLog.Record("badge-image-unreadable", "Badge application failed - image unavailable"); continue; }
            var jpeg = StubBadge.LooksJpeg(bytes);
            byte[] badged;
            try { badged = StubBadge.Composite(bytes); } catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: badge composite failed for {Path} (cosmetic)", ii.Path); DiagnosticsLog.Record("badge-composite-failed", "Badge composite failed - image left unchanged"); continue; }
            if (alreadyBadged)
            {
                if (File.Exists(ii.Path))
                {
                    try { if (File.ReadAllBytes(ii.Path).SequenceEqual(badged)) continue; } catch { /* unreadable: rewrite */ }
                }
                Directory.CreateDirectory(Path.GetDirectoryName(ii.Path));
                File.WriteAllBytes(ii.Path, badged);
                touched = true;
                ii.DateModified = DateTime.UtcNow;
                continue;
            }
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(StubBadge.OrigPath(df, id, ii.Type.ToString()), bytes);
            var bp = StubBadge.BadgePathFor(df, id, ii.Type.ToString(), jpeg);
            File.WriteAllBytes(bp, badged);
            applied.Add(new StubBadgeManifestEntry { Type = ii.Type.ToString(), OrigPath = ii.Path, BadgePath = bp });
            repoints.Add((ii, bp)); // repointed ONLY after the manifest committed below
        }
        if (applied.Count > 0)
        {
            // A re-stamp (upgrade) leaves its manifest entry EXACTLY as it was; freshly
            // stamped types replace their own old entries - a mixed set (one fresh + one
            // re-badged picture) must never lose the untouched entry.
            var merged = new List<StubBadgeManifestEntry>(applied);
            try
            {
                var man = StubBadge.ManifestPath(df, id);
                if (File.Exists(man))
                {
                    var old = Newtonsoft.Json.JsonConvert.DeserializeObject<List<StubBadgeManifestEntry>>(File.ReadAllText(man));
                    if (old != null) foreach (var oe in old) if (!applied.Any(a => string.Equals(a.Type, oe.Type, StringComparison.Ordinal))) merged.Add(oe);
                }
            }
            catch { /* unreadable old manifest: the fresh entries stand */ }
            try
            {
                StubBadge.WriteAtomic(StubBadge.ManifestPath(df, id), System.Text.Encoding.UTF8.GetBytes(Newtonsoft.Json.JsonConvert.SerializeObject(merged)));
            }
            catch (Exception ex)
            {
                // Manifest NOT committed: the artwork is NOT repointed - an item must never
                // reference badge files that undo could not find. The next pass retries the
                // whole stamp (stash/badge writes are idempotent overwrites).
                _log.LogWarning(ex, "Archive on Delete: badge manifest write failed for {Item} - artwork NOT repointed (retry pending)", id);
                applied.Clear();
                repoints.Clear();
            }
        }
        if (applied.Count == 0 && !touched) { _badgeLastApply[id] = DateTime.UtcNow; return; }
        foreach (var rp in repoints) { rp.Info.Path = rp.BadgePath; rp.Info.DateModified = DateTime.UtcNow; }
        _badgeLastApply[id] = DateTime.UtcNow;
        try { item.UpdateToRepositoryAsync(MediaBrowser.Controller.Library.ItemUpdateType.ImageUpdate, CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: badge image persistence deferred (in-memory values stand)"); }
        // The repoint above runs INSIDE Jellyfin's save pipeline whenever the badge is
        // applied from an ItemUpdated event: the pipeline's own commit can land after us
        // and restore the pre-badge image row, silently reverting the repoint (observed
        // live: badges applied from the reconcile thread stick, badges applied from an
        // event were reverted by the resolver's commit). Verify + re-apply until stable.
        if (applied.Count > 0) ScheduleBadgeVerify(id);
    }

    // ---------- badge repoint convergence ----------
    private const int BadgeVerifyRounds = 6;
    private readonly ConcurrentDictionary<string, byte> _badgeVerifyScheduled = new();

    /// <summary>Bounded verify loop: after the initial repoint, re-read the item and
    /// re-stamp until the repoint holds two rounds in a row (or the rounds run out).
    /// Convergence, not assumption: an outer-save overwrite can land at any point around
    /// the event, so the loop keeps checking instead of trusting one background retry.
    /// One loop per item at a time; _badgeVerifyScheduled guards against pile-ups.</summary>
    private void ScheduleBadgeVerify(string id)
    {
        if (!_badgeVerifyScheduled.TryAdd(id, 0)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var stable = 0;
                for (var round = 0; round < BadgeVerifyRounds && stable < 2; round++)
                {
                    await Task.Delay(400 * (round + 1));
                    var live = GetItemById(id);
                    if (live == null) break; // item left the library: nothing to hold
                    var outcome = VerifyBadgeRound(id, live);
                    if (outcome == BadgeVerifyOutcome.NotArchived) return; // a restore landed between rounds: the strip path owns the cleanup, never re-badge
                    stable = outcome == BadgeVerifyOutcome.Holds ? stable + 1 : 0;
                }
            }
            catch (Exception ex) { _log.LogDebug(ex, "Archive on Delete: badge verify loop ended early for {Id}", id); }
            finally { _badgeVerifyScheduled.TryRemove(id, out _); }
        });
    }

    internal enum BadgeVerifyOutcome { NotArchived, Holds, Restamped }

    /// <summary>One verify-convergence round UNDER THE PER-ITEM GATE: a FRESH archive
    /// revalidation first (the same gate and the same checks as every other badge entry
    /// point: container -> ContainerFullyArchived, leaf -> a live "stubbed" registry
    /// entry; StripMarkers takes this same gate, so a restore's cleanup can never
    /// interleave with the check-then-restamp), then the repoint check. NotArchived =
    /// the item was restored between rounds: stop, the strip path owns the cleanup.</summary>
    internal BadgeVerifyOutcome VerifyBadgeRound(string id, BaseItem live)
    {
        if (!Cfg.BadgeEnabled) return BadgeVerifyOutcome.NotArchived; // toggled off mid-loop: the loop was scheduled by an enabled apply; a disabled badge never converges
        var gate = _markerGates.GetOrAdd(id, _ => new object());
        lock (gate)
        {
            bool archived;
            if (live is Series or Season) archived = ContainerFullyArchived(live);
            else { var ent = _registry.FindByItem(id); archived = ent != null && ent.State == "stubbed"; }
            if (!archived) return BadgeVerifyOutcome.NotArchived;
            return RebadgeIfOverwritten(live) ? BadgeVerifyOutcome.Holds : BadgeVerifyOutcome.Restamped;
        }
    }

    /// <summary>True when every manifest badge path is still what the item references.
    /// Re-stamps (one round) and returns false when an outer save reverted the repoint;
    /// the next round confirms. Pure convergence check - callable from the verify loop
    /// and from the regression harness.</summary>
    internal bool RebadgeIfOverwritten(BaseItem item)
    {
        var df = BadgeDataFolder();
        if (string.IsNullOrEmpty(df) || item == null) return false;
        var man = ReadBadgeManifest(df, item.Id.ToString());
        if (man == null || man.Count == 0) return true; // nothing claimed: nothing to verify
        var holds = true;
        foreach (var e in man)
        {
            var ii = (item.ImageInfos ?? Array.Empty<ItemImageInfo>()).FirstOrDefault(x => x.Type.ToString() == e.Type);
            if (ii == null) { holds = false; continue; }
            if (!string.Equals(ii.Path, e.BadgePath, StubRegistry.PathCmp))
            {
                holds = false;
                ii.Path = e.BadgePath;
                ii.DateModified = DateTime.UtcNow;
            }
        }
        if (holds) return true;
        try { item.UpdateToRepositoryAsync(MediaBrowser.Controller.Library.ItemUpdateType.ImageUpdate, CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: badge repoint re-apply deferred for {Id}", item.Id); return false; }
        return false; // re-stamped this round: the next round confirms
    }

    private static List<StubBadgeManifestEntry> ReadBadgeManifest(string df, string id)
    {
        try
        {
            var p = StubBadge.ManifestPath(df, id);
            return File.Exists(p) ? Newtonsoft.Json.JsonConvert.DeserializeObject<List<StubBadgeManifestEntry>>(File.ReadAllText(p)) : null;
        }
        catch { return null; }
    }

    /// <summary>Put the untouched provider pictures back (rebuilding the file from the stash
    /// when the provider copy is gone) and repoint the ImageInfos. Deletes NOTHING itself:
    /// until metadata persistence succeeds the item may still reference the badge files -
    /// StripMarkers removes the stash only after the repository accepted the update.
    /// Returns true when any ImageInfo was repointed (caller persists).</summary>
    private bool StripBadgeItem(BaseItem item)
    {
        var df = BadgeDataFolder();
        if (string.IsNullOrEmpty(df)) return false;
        var id = item.Id.ToString();
        List<StubBadgeManifestEntry> list;
        try
        {
            var man = StubBadge.ManifestPath(df, id);
            list = File.Exists(man) ? Newtonsoft.Json.JsonConvert.DeserializeObject<List<StubBadgeManifestEntry>>(File.ReadAllText(man)) : null;
        }
        catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: badge manifest unreadable for {Item} - badges left in place", id); return false; }
        if (list == null || list.Count == 0) return false;
        var changed = false;
        foreach (var e in list)
        {
            // EVERY ImageInfo pointing at the badge file is repointed -
            // a partial restore that leaves one reference behind is exactly how still-
            // referenced artwork would get deleted with the folder.
            var targets = (item.ImageInfos ?? Array.Empty<ItemImageInfo>())
                .Where(x => x.Type.ToString() == e.Type && string.Equals(x.Path, e.BadgePath, StubRegistry.PathCmp)).ToList();
            if (targets.Count == 0) continue;
            if (!File.Exists(e.OrigPath))
            {
                // The provider image is gone (cache cleared, refresh replaced it): the
                // stash is the only untouched copy - put it back BEFORE repointing so
                // the item never references a missing file.
                var stash = StubBadge.OrigPath(df, id, e.Type);
                if (!File.Exists(stash)) { _log.LogWarning("Archive on Delete: stashed original missing for {Type} of {Item} - badge left in place", e.Type, id); continue; }
                try { Directory.CreateDirectory(Path.GetDirectoryName(e.OrigPath)); File.Copy(stash, e.OrigPath, true); }
                catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: could not restore the stashed original for {Type} of {Item} - badge left in place", e.Type, id); continue; }
            }
            foreach (var ii in targets) { ii.Path = e.OrigPath; ii.DateModified = DateTime.UtcNow; }
            changed = true;
        }
        return changed;
    }

    /// <summary>Delete the badge stash folder once it is safe AND done. False while the
    /// item still references badge artwork OR the delete itself fails (locked file,
    /// permissions): the caller keeps the pending flag so a later pass retries
    
    /// </summary>
    private bool TryDeleteBadgeFolder(BaseItem item)
    {
        var df = BadgeDataFolder();
        if (string.IsNullOrEmpty(df)) return true;
        var folder = StubBadge.ImagesFolder(df, item.Id.ToString());
        if (!Directory.Exists(folder)) return true; // nothing left to clean
        // Partial-restoration defense - a badge file the item STILL
        // points at (e.g., a second ImageInfo the repoint did not cover) is never deleted.
        try
        {
            if ((item.ImageInfos ?? Array.Empty<ItemImageInfo>()).Any(x => StubBadge.IsBadgePath(df, x.Path)))
            {
                _log.LogWarning("Archive on Delete: badge folder kept - '{Name}' still references badge artwork", item.Name);
                return false;
            }
        }
        catch { /* best effort: the delete below stays guarded by its own try/catch */ }
        try { Directory.Delete(folder, true); return true; }
        catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: badge folder cleanup failed for {Item} - kept, cleanup stays pending", item.Id); return false; }
    }

    // ---------- container (Series/Season) derived indicators ----------

    /// <summary>Series and Season are containers, never archive targets themselves - but
    /// when EVERY episode inside one is archived the container carries the SAME
    /// indicators a stubbed leaf gets (title suffix, description notice, Archived tag,
    /// badge). Status is DERIVED from the children on every pass: no registry entry is
    /// ever created for a container.</summary>
    private static bool IsArchiveContainer(BaseItem item) => item is Series or Season;

    /// <summary>True when the container holds at least one episode and EVERY episode of
    /// it has a live fulfillable archive registry entry. Partially archived, empty and
    /// unresolvable containers are all false - only FULLY archived ones get marked.</summary>
    private bool ContainerFullyArchived(BaseItem container) => ContainerArchiveStatus(container) == true;

    /// <summary>One episode query per container per evaluation, shared by every derived
    /// view (tri-state status, repair evidence conflict, diagnostic census). Query +
    /// registry only - NO filesystem I/O: discovery and ordinary event paths must never
    /// pay for probes.</summary>
    private sealed class ContainerEpisodeSnapshot
    {
        public bool QueryFailed; // GetItemList threw or returned null - every view fails closed
        public int Virtual;      // placeholders excluded (IsVirtualItem)
        public readonly List<StubEntry> PhysicalEntries = new(); // registry entry of each physical (non-virtual) episode; null when absent
    }

    private ContainerEpisodeSnapshot SnapshotContainerEpisodes(BaseItem container)
    {
        var snap = new ContainerEpisodeSnapshot();
        try
        {
            var q = new InternalItemsQuery { Recursive = true, IncludeItemTypes = new[] { BaseItemKind.Episode }, AncestorIds = new[] { container.Id } };
            var eps = _library.GetItemList(q);
            if (eps == null) { snap.QueryFailed = true; return snap; }
            foreach (var ep in eps.OfType<Episode>())
            {
                // Jellyfin mints pathless PLACEHOLDER episodes for missing/unaired ones
                // (BaseItem.IsVirtualItem - its own queries filter them the same way:
                // NextUp, user views, search). A placeholder is not a physical episode
                // and must never block full-archive classification. Uncertain file
                // evidence is NOT virtual: only the repository's own flag counts,
                // never a missing/unreadable file.
                if (ep.IsVirtualItem) { snap.Virtual++; continue; }
                snap.PhysicalEntries.Add(_registry.FindByItem(ep.Id.ToString()));
            }
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Archive on Delete: container episode lookup failed for {Id} - unknown (no destructive action)", container.Id);
            DiagnosticsLog.Record("container-lookup-failed", "Container episode lookup failed - treated as unknown");
            snap.QueryFailed = true;
        }
        return snap;
    }

    /// <summary>Tri-state archive status for a container: true=fully archived, false=definitely not fully archived,
    /// null=unknown (episode lookup failed) - unknown must NEVER trigger destructive stripping.</summary>
    private bool? ContainerArchiveStatus(ContainerEpisodeSnapshot snap)
    {
        if (snap.QueryFailed) return null;
        if (snap.PhysicalEntries.Count == 0) return false; // an empty container is never "fully archived"
        foreach (var ent in snap.PhysicalEntries)
            if (ent == null || !IsFulfillable(ent.State)) return false;
        return true;
    }

    private bool? ContainerArchiveStatus(BaseItem container)
    {
        if (!IsArchiveContainer(container)) return false;
        return ContainerArchiveStatus(SnapshotContainerEpisodes(container));
    }

    /// <summary>Repair-only file-evidence guard: the registry says "fully archived", but a
    /// fulfillable episode holds DEFINITELY real media (or uncertain storage) at its recorded
    /// path - a restoration that happened without events or reconciliation. Repair is
    /// cosmetic: conflicting evidence must neither MARK the container (the episode is not
    /// actually archived) nor STRIP it (stripping stays for a definite false status). Never
    /// runs on the event path - the per-episode file I/O stays scoped to the manual pass.</summary>
    private bool ContainerFileEvidenceConflicts(ContainerEpisodeSnapshot snap)
    {
        if (snap.QueryFailed) return false; // ContainerArchiveStatus already answered null for that case
        foreach (var ent in snap.PhysicalEntries)
        {
            if (ent == null || !IsFulfillable(ent.State)) continue;
            var pfs = ArchiveFileProbe.Probe(ent.Path);
            if (pfs == ArchiveFileState.Uncertain) return true;
            if (pfs == ArchiveFileState.Exists && !StubEvidenceOurs(ent)) return true;
        }
        return false;
    }

    /// <summary>Ownership verdict shared by the two enforcement points that act on a
    /// recorded placeholder: manual removal (RemoveStubVerified) and the repair evidence
    /// gate (StubEvidenceOurs). A confirmed/legacy placeholder is OURS when it carries a
    /// matching non-empty op-id, or when the record predates op-ids, or when the header
    /// itself predates them (legacy tolerance). Callers still re-inspect at action time -
    /// this is only the shared verdict. The journal-recovery sites (reconcile match,
    /// staged-temp cleanup) deliberately keep their OWN stricter rules and do not use
    /// this helper.</summary>
    private static bool StubOwnershipVerdict(StubFormat.Inspection insp, string recordOpId)
    {
        if (!insp.IsConfirmedStub) return false;
        return insp.Kind != StubFormat.Kind.Confirmed
            || string.IsNullOrEmpty(recordOpId)
            || (!string.IsNullOrEmpty(insp.OpId) && string.Equals(insp.OpId, recordOpId, StringComparison.Ordinal));
    }

    /// <summary>Repair evidence gate: the file at a recorded path proves "this record is
    /// archived" ONLY when it is a confirmed plugin stub - and for a modern record with an
    /// op-id, one whose op-id matches (the RemoveStubVerified / AUD5 rule). Real media,
    /// ambiguous files and another operation's stub prove nothing: repair is cosmetic and
    /// must never mark on those.</summary>
    private static bool StubEvidenceOurs(StubEntry e)
        => StubOwnershipVerdict(StubFormat.Inspect(e.Path), e.OpId);

    /// <summary>Recompute one container's derived indicators: FULLY archived -> apply the
    /// leaf markers (and the badge, same throttle/gates); otherwise strip them. Idempotent:
    /// the per-item gates + persist-only-on-change make the inline ItemUpdated bounce a
    /// no-op. Driven by the existing Jellyfin events only - no scheduled task.
    /// allowApply=false (ancestor walks from a STRIP or an ITEM-ADD) can never complete a
    /// container, so it skips the episode query entirely for containers that look unmarked
    /// - a plain library scan of an unarchived TV library costs no queries per event.
    /// addWalk=true (ITEM-ADD walks): a marked container that STILL fully qualifies keeps
    /// its indicators - only a genuine loss of qualification strips (an empty season
    /// added under a fully archived show changes nothing; a real unarchived episode
    /// still strips). Returns true when the container ends up marked/kept.</summary>
    private bool RecomputeContainer(BaseItem container, bool allowApply = true, bool addWalk = false, bool eventDriven = false)
    {
        if (!allowApply && !ContainerLooksMarked(container)) return false; // nothing marked -> nothing to strip
        var status = ContainerArchiveStatus(container);
        if (status == null) return ContainerLooksMarked(container); // unknown evidence: never strip/apply destructively
        if (allowApply && status == true)
        {
            ApplyMarkers(container, eventDriven);
            if (!Cfg.BadgeEnabled) return true;
            var id = container.Id.ToString();
            if (_badgeLastApply.TryGetValue(id, out var last) && (DateTime.UtcNow - last).TotalSeconds < 5) return true;
            var df = BadgeDataFolder();
            if (string.IsNullOrEmpty(df)) return true;
            if (!(container.ImageInfos ?? Array.Empty<ItemImageInfo>()).Any(x => IsBadgeableImage(x) && File.Exists(x.Path)))
            {
                DiagnosticsLog.Record("badge-skipped-no-image", "Badge application skipped - no badgeable image available");
                return true;
            }
            ApplyBadgeContainerGated(container, eventDriven);
            return true;
        }
        if (status == false)
        {
            StripMarkers(container, eventDriven);
            return false;
        }
        return ContainerLooksMarked(container);
    }

    /// <summary>Cheap in-memory check: did the plugin mark this container at all? Guards
    /// the strip-only recompute paths so an untouched container never pays an episode
    /// query per event. OWNERSHIP-based, not marker presence: only the plugin's own
    /// artifacts (sidecar / badge manifest) count - a user-authored "[Archived]" suffix
    /// or matching notice on a never-archived container proves nothing and must not
    /// trigger a strip.</summary>
    private bool ContainerLooksMarked(BaseItem container)
    {
        if (HasContainerTagMarker(container.Id.ToString())) return true;
        if (_containerClaimRetry.ContainsKey(container.Id.ToString())) return true; // pending claims = marked; the strip-only walk must consider them
        var df = BadgeDataFolder();
        return !string.IsNullOrEmpty(df) && File.Exists(StubBadge.ManifestPath(df, container.Id.ToString()));
    }

    /// <summary>Walk up from a leaf and recompute every Series/Season ancestor (bounded:
    /// episode -&gt; season -&gt; series; a broken/unresolvable chain fails open - the
    /// container indicators are cosmetic and the next event/pass corrects them).
    /// addWalk is passed through to the container recompute (see RecomputeContainer).</summary>
    private void RecomputeAncestors(BaseItem item, bool allowApply = true, bool addWalk = false, bool eventDriven = false)
    {
        var cur = item;
        for (var i = 0; cur != null && i < 6; i++)
        {
            if (cur.ParentId == Guid.Empty) break;
            BaseItem parent;
            try { parent = _library.GetItemById(cur.ParentId); }
            catch { return; }
            if (parent == null) break;
            if (IsArchiveContainer(parent)) RecomputeContainer(parent, allowApply, addWalk, eventDriven);
            cur = parent;
        }
    }

    /// <summary>Badge gate for containers: the SAME per-item gate as every other badge
    /// application, with the DERIVED fully-archived status as the revalidation.</summary>
    private void ApplyBadgeContainerGated(BaseItem item, bool eventDriven = false)
    {
        var id = item.Id.ToString();
        var gate = _markerGates.GetOrAdd(id, _ => new object());
        if (eventDriven)
        {
            // Event-driven: never block (see the _markerGates comment); a deferred badge
            // re-stamps on the next item event / repair pass / startup reconcile.
            if (!Monitor.TryEnter(gate)) return;
            try { ApplyBadgeContainerGatedCore(item); }
            finally { Monitor.Exit(gate); }
            return;
        }
        lock (gate) { ApplyBadgeContainerGatedCore(item); }
    }

    private void ApplyBadgeContainerGatedCore(BaseItem item)
    {
        if (!ContainerFullyArchived(item)) return;
        ApplyBadgeIfPossible(item);
    }

    // Container marker sidecar: leaves record ownership in the registry entry
    // (TagAdded); containers have no entry, so a tiny best-effort file in the plugin
    // data folder carries the facts. CONTENT = a space-separated list of the
    // markers the PLUGIN actually added ("name" / "notice" / "tag", any order,
    // sticky across passes) - a strip removes only claimed markers, so a
    // user-authored suffix, notice or tag that already existed is never touched.
    // No file = nothing claimed = nothing stripped. Written when markers are
    // applied, deleted when a strip cleared them. A failed write REMEMBERS the
    // claims in _containerClaimRetry and the next marking pass re-attempts them -
    // ownership is never lost to a transient failure (worst case across a restart:
    // no file, a later strip leaves the markers alone - the safe direction).
    private readonly ConcurrentDictionary<string, string> _containerClaimRetry = new();

    private string ContainerTagMarkerPath(string id)
    {
        var df = BadgeDataFolder();
        return string.IsNullOrEmpty(df) ? null : Path.Combine(df, "container-tag-" + id);
    }

    private bool WriteContainerTagMarker(string id, string claims)
    {
        try
        {
            var p = ContainerTagMarkerPath(id);
            if (p == null) return false;
            File.WriteAllText(p, claims);
            _containerClaimRetry.TryRemove(id, out _);
            return true;
        }
        catch (Exception ex)
        {
            _containerClaimRetry[id] = claims; // retry on the next marking pass
            _log.LogDebug(ex, "Archive on Delete: container marker sidecar write failed for {Id} - claims remembered, retried on the next pass", id);
            return false;
        }
    }

    private bool HasContainerTagMarker(string id)
    {
        try { var p = ContainerTagMarkerPath(id); return p != null && File.Exists(p); }
        catch { return false; }
    }

    private string ReadContainerClaimsText(string id)
    {
        try { var p = ContainerTagMarkerPath(id); return p != null && File.Exists(p) ? File.ReadAllText(p) : ""; }
        catch { return ""; }
    }

    private static HashSet<string> ParseContainerClaims(string text) =>
        new(text.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    private void DeleteContainerTagMarker(string id)
    {
        _containerClaimRetry.TryRemove(id, out _); // the proof is intentionally gone - never resurrect it
        try { var p = ContainerTagMarkerPath(id); if (p != null && File.Exists(p)) File.Delete(p); }
        catch (Exception ex) { _log.LogDebug(ex, "Archive on Delete: container marker sidecar cleanup failed for {Id} - kept", id); }
    }

    // ---------- optional Seerr integration ----------

    private readonly object _seerrLock = new();
    private (string Url, bool Enabled)? _moonfinHint;
    private readonly IApplicationPaths _aodPaths;
    private DateTime _seerrProbeAt = DateTime.MinValue;
    private bool _seerrProbeOk;

    private const string SeerrDefaultUrl = "http://127.0.0.1:5055";

    /// <summary>Where another portal plugin's config file may live. Jellyfin's own plugin
    /// configurations dir first ({DataPath}/plugins/configurations on every platform), then
    /// the app data dir, then install-dir locations kept for very old layouts. No
    /// machine-specific literals: Docker/Linux installs resolve through the injected paths.</summary>
    public List<string> MoonfinHintCandidates()
    {
        var list = new List<string>();
        try
        {
            if (!string.IsNullOrEmpty(_aodPaths?.PluginConfigurationsPath)) list.Add(Path.Combine(_aodPaths.PluginConfigurationsPath, "Moonfin.Server.xml"));
            if (!string.IsNullOrEmpty(_aodPaths?.DataPath)) list.Add(Path.Combine(_aodPaths.DataPath, "configurations", "Moonfin.Server.xml"));
        }
        catch { /* paths unavailable - the install-dir candidates below still apply */ }
        var baseDir = AppContext.BaseDirectory ?? "";
        list.Add(Path.Combine(baseDir, "configurations", "Moonfin.Server.xml"));
        list.Add(Path.Combine(baseDir, "plugins", "configurations", "Moonfin.Server.xml"));
        return list;
    }

    /// <summary>Which Seerr URL to use: explicit config wins; otherwise a Moonfin/Moonbase
    /// hint (runtime-only read of that plugin's public URL setting - never credentials, never
    /// persisted into our config). null = nothing resolvable.</summary>
    private (string Url, string Source) ResolveSeerrUrl()
    {
        var cfg = (Cfg.SeerrUrl ?? "").Trim();
        if (cfg.Length > 0)
        {
            // A6: an unusable configured URL (not absolute http(s), embedded credentials,
            // other scheme) is ignored - it is never sent anywhere.
            if (SeerrClient.IsUsableSeerrUrl(cfg)) return (cfg, "config");
            _log.LogWarning("Archive on Delete: the configured Seerr URL is not a usable http(s) URL without embedded credentials - ignoring it");
        }
        lock (_seerrLock)
        {
            if (_moonfinHint == null)
            {
                _moonfinHint = SeerrClient.ReadMoonfinSeerrHint(MoonfinHintCandidates());
                if (!string.IsNullOrEmpty(_moonfinHint.Value.Url))
                    _log.LogInformation("Archive on Delete: Moonfin/Moonbase Seerr hint detected at {Url} (enabled={Enabled}) - used only while Seerr is enabled and no URL is configured", _moonfinHint.Value.Url, _moonfinHint.Value.Enabled);
            }
            var hint = SeerrClient.ResolveSeerrUrl(null, _moonfinHint.Value.Url, _moonfinHint.Value.Enabled);
            if (hint != null) return (hint, "moonfin");
        }
        return (null, null);
    }

    /// <summary>Client for live operations: config URL, then Moonfin hint, then a cached
    /// (5 min) probe of the Seerr default port. null = not enabled/unresolvable, no API
    /// key configured, or the URL was AUTO-DISCOVERED (A6: the configured key is only
    /// ever sent to the admin-typed URL - an auto-discovered endpoint is a different
    /// trust domain and would receive the key in the clear of its own logs).
    /// Probing is anonymous and never touches credentials.</summary>
    private SeerrClient SeerrClientForOps()
    {
        if (!Cfg.SeerrEnabled) return null;
        var (url, source) = ResolveSeerrUrl();
        if (url == null)
        {
            bool ok;
            lock (_seerrLock)
            {
                if ((DateTime.UtcNow - _seerrProbeAt).TotalSeconds >= 300)
                {
                    ok = new SeerrClient(SeerrDefaultUrl, "").ProbeAsync().GetAwaiter().GetResult().ok;
                    _seerrProbeAt = DateTime.UtcNow;
                    _seerrProbeOk = ok;
                }
                else ok = _seerrProbeOk;
            }
            if (!ok) return null;
            url = SeerrDefaultUrl;
            source = "default-port";
        }
        // A6: the key is only ever attached to the admin-TYPED URL. An auto-discovered
        // endpoint (Moonfin hint, default-port probe) never receives it.
        var key = source == "config" ? (Cfg.SeerrApiKey ?? "").Trim() : "";
        if (key.Length == 0) return null;
        return SeerrClientFactory != null ? SeerrClientFactory(url, key) : new SeerrClient(url, key);
    }

    /// <summary>TMDB id for a Seerr match: movies - Jellyfin provider id first, then the
    /// recorded Radarr match (tmdbId), then the identity persisted at removal. Episodes
    /// (TV + anime) carry NO TMDB id of their own: the parent
    /// SERIES (walked up from the item) ALWAYS decides - an episode-level id on the item,
    /// when one exists, is never used. The item being gone -> the identity persisted when
    /// the placeholder was removed stands (it was verified then). null = unresolvable.</summary>
    private string ResolveSeerrTmdbId(StubEntry entry, BaseItem item)
    {
        if (entry.Kind == "episode")
        {
            var series = item != null ? ResolveSeriesItem(item) : null;
            var spid = series?.GetProviderId(MetadataProvider.Tmdb);
            if (!string.IsNullOrWhiteSpace(spid)) return spid.Trim();
            var persisted = (entry.SeerrTmdbId ?? "").Trim();
            return persisted.Length == 0 ? null : persisted;
        }
        var pid = item?.GetProviderId(MetadataProvider.Tmdb);
        if (!string.IsNullOrWhiteSpace(pid)) return pid.Trim();
        if (entry.RadarrMovieId != null && TryRadarrConfig(out var url, out var key))
        {
            try
            {
                var j = JObject.Parse(GetJson(url + "/api/v3/movie/" + entry.RadarrMovieId.Value, key));
                // The stored id is only a lookup hint - the
                // movie must STILL be the recorded file before its tmdbId may drive a
                // Seerr request (a recycled/stale id must never request a wrong title).
                if (!RadarrIdentityOk(j, entry)) return null;
                var t = j["tmdbId"]?.Value<int?>();
                if (t != null) return t.Value.ToString(CultureInfo.InvariantCulture);
            }
            catch { /* best effort */ }
        }
        var persistedM = (entry.SeerrTmdbId ?? "").Trim();
        return persistedM.Length == 0 ? null : persistedM;
    }

    /// <summary>Play-to-restore gate for the OPTIONAL Seerr path (: movies AND
    /// episodes - TV and anime alike; direct Radarr/Sonarr still win whenever they are
    /// configured AND matched). Movies: title-level. Episodes: the SPECIFIC season that
    /// contains the episode is requested - never the whole series just for one episode,
    /// but Seerr then re-acquires the ENTIRE season, not the single episode (always
    /// stated). (ok, reason): ok = Seerr could act on exactly this title/season (or
    /// already has a live request covering it); not-ok = the placeholder stays untouched.
    /// </summary>
    private (bool ok, string reason) VerifySeerrPlaybackRestore(StubEntry entry, BaseItem item)
    {
        if (entry.Kind != "movie" && entry.Kind != "episode")
            return (false, "Seerr fallback covers movies and episodes only (stub stays)");
        // shared multi-episode files
        // stay manual on EVERY path - and the verdict must be FRESH: the registry copy is
        // only a floor (a recorded-shared file stays manual), while the live Jellyfin
        // sibling count + Sonarr check catch a file that turned shared since. Unverifiable
        // = fail closed.
        if (entry.Kind == "episode")
        {
            var (sh, known) = FreshSharedVerdict(entry, item);
            if (!known) return (false, "shared-file status could not be verified - Seerr will not act on it (stub stays)");
            if (sh) return (false, "shared multi-episode file - manual restore stays (stub stays)");
        }
        var seerr = SeerrClientForOps();
        if (seerr == null) return (false, "not enabled / unreachable / no API key (stub stays)");
        var tmdb = ResolveSeerrTmdbId(entry, item);
        if (string.IsNullOrEmpty(tmdb)) return (false, "no TMDB id for this title - Seerr cannot be matched (stub stays)");
        if (entry.Kind == "episode") return VerifySeerrSeason(entry, item, seerr, tmdb);
        var (media, err) = seerr.GetMediaAsync("movie", tmdb).GetAwaiter().GetResult();
        if (media == null) return (false, (err ?? "Seerr lookup failed") + " (stub stays)");
        // identity: when Seerr knows the Jellyfin item for this title it must BE this item
        if (!string.IsNullOrEmpty(media.JellyfinMediaId)
            && !string.Equals(SeerrClient.NormJellyfinId(media.JellyfinMediaId), SeerrClient.NormJellyfinId(entry.ItemId), StringComparison.Ordinal))
            return (false, "Seerr's entry points at a different Jellyfin item - stub stays (identity unverifiable)");
        if (!SeerrClient.IsRequestable(media.Status))
            return (false, "Seerr status '" + SeerrClient.StatusName(media.Status ?? 0) + "' - it cannot re-acquire this title (stub stays)");
        if (SeerrClient.HasLiveRequest(media.Requests))
            return (true, "Seerr already has a live request for this title - no duplicate will be made");
        return (true, "Seerr can request this title (status '" + SeerrClient.StatusName(media.Status ?? 0) + "')");
    }

    /// <summary>Season-level Seerr verification for an episode: the series must be
    /// identifiable (Jellyfin identity when Seerr states it), the series requestable, and -
    /// when Seerr lists its seasons - the SPECIFIC season present and requestable itself
    /// (a previously available season is still re-requestable: Seerr accepts AVAILABLE).
    /// Dedupe is season-level: a live request covering this season (or a live whole-series
    /// request) short-circuits. Anything unverifiable fails closed - the stub stays.</summary>
    private (bool ok, string reason) VerifySeerrSeason(StubEntry entry, BaseItem item, SeerrClient seerr, string tmdb)
    {
        var season = ResolveSeerrSeason(entry, item); // the episode's season
        if (season == null || season < 0) return (false, "no season number for this episode - Seerr cannot target a season (stub stays)");
        var (media, err) = seerr.GetMediaAsync("tv", tmdb).GetAwaiter().GetResult();
        if (media == null) return (false, (err ?? "Seerr lookup failed") + " (stub stays)");
        // identity: when Seerr knows the Jellyfin SERIES for this show it must BE this item's series
        if (!string.IsNullOrEmpty(media.JellyfinMediaId))
        {
            var series = item != null ? ResolveSeriesItem(item) : null;
            if (item != null && series == null)
                return (false, "Seerr's entry points at a different series - stub stays (identity unverifiable)");
            // The item being GONE leaves nothing to compare against -
            // the persisted tmdb/season were verified when they were written; Seerr's own
            // requestability + dedupe still gate the re-request.
            if (series != null && !string.Equals(SeerrClient.NormJellyfinId(media.JellyfinMediaId), SeerrClient.NormJellyfinId(series.Id.ToString()), StringComparison.Ordinal))
                return (false, "Seerr's entry points at a different series - stub stays (identity unverifiable)");
        }
        if (!SeerrClient.IsRequestable(media.Status))
            return (false, "Seerr status '" + SeerrClient.StatusName(media.Status ?? 0) + "' - it cannot re-acquire this title (stub stays)");
        if (media.Seasons.Count > 0) // season-level check only when Seerr actually breaks the show down
        {
            var listed = media.Seasons.FirstOrDefault(s => s.Number == season.Value);
            if (listed == null)
                return (false, "Seerr does not list season " + season + " of this show - the season is not requestable (stub stays)");
            if (listed.Status != null && !SeerrClient.IsRequestable(listed.Status))
                return (false, "Seerr season status '" + SeerrClient.StatusName(listed.Status.Value) + "' - season " + season + " is not requestable (stub stays)");
        }
        if (SeerrClient.HasLiveRequestForSeason(media.Requests, season.Value))
            return (true, "Seerr already has a live request covering season " + season + " - no duplicate will be made");
        return (true, "Seerr can request season " + season + " of this title (status '" + SeerrClient.StatusName(media.Status ?? 0) + "') - note: Seerr re-acquires the WHOLE season, not just one episode");
    }

    /// <summary>Walk up to the parent SERIES of an episode item (ep -&gt; season -&gt; series,
    /// bounded). Uses the library's direct id lookup (the item-type-filtered wrapper would
    /// never return seasons/series). null when unresolvable - callers fail closed on it.</summary>
    private BaseItem ResolveSeriesItem(BaseItem item)
    {
        var cur = item;
        for (var i = 0; cur != null && i < 3; i++)
        {
            if (cur is Series) return cur;
            if (cur.ParentId == Guid.Empty) break;
            try { cur = _library.GetItemById(cur.ParentId); }
            catch { return null; }
        }
        return null;
    }

    /// <summary>FRESH shared-file verdict for the Seerr restore
    /// gates. The registry copy is a FLOOR - a recorded-shared file stays manual and the
    /// flag is never loosened here - while on top of it a live Jellyfin sibling count at
    /// the recorded path (the same probe archive-time uses) and - when Sonarr is
    /// configured - a live FindSonarrEpisodes catch a file that turned shared since.
    /// (shared, known): known=false means NO probe could run - callers fail closed.
    /// The Jellyfin item being gone leaves nothing to probe: the recorded floor stands
    /// (documented degradation - the re-request stays possible, shared files stay manual).
    /// </summary>
    private (bool shared, bool known) FreshSharedVerdict(StubEntry entry, BaseItem item)
    {
        if (item == null) return (entry.SonarrSharedFile, true);
        if (string.IsNullOrEmpty(entry.Path)) return (entry.SonarrSharedFile, false);
        var shared = entry.SonarrSharedFile;
        var known = false;
        var n = CountItemsWithPath(entry.Path);
        if (n >= 0) { known = true; if (n > 1) shared = true; }
        if (TrySonarrConfig(out _, out _))
        {
            // A FAILED Sonarr lookup is NOT a verified non-shared
            // result - a swallowed exception never passes as successful verification.
            // The Jellyfin-side count stays as it is; the verdict itself goes UNKNOWN
            // (fail closed) because the Sonarr net could not run.
            var (_, _, sh, lok) = FindSonarrEpisodes(entry, item);
            if (!lok) return (shared, false);
            known = true; if (sh) shared = true;
        }
        return (shared, known);
    }

    /// <summary>Persist the Seerr restoration identity (movie/series
    /// TMDB id + episode season) on the registry entry BEFORE the placeholder is removed -
    /// a Seerr retry must still work after Jellyfin drops the item. False = the identity
    /// could not be written: callers fail closed and keep the placeholder.</summary>
    private bool PersistSeerrIdentity(StubEntry entry)
    {
        if (entry.Kind != "movie" && entry.Kind != "episode") return true;
        var item = GetItemById(entry.ItemId);
        var tmdb = ResolveSeerrTmdbId(entry, item);
        var season = ResolveSeerrSeason(entry, item);
        if (string.IsNullOrEmpty(tmdb) && season == null) return true; // Seerr could not act anyway - nothing to strand
        try
        {
            _registry.Mutate(entry.ItemId, x =>
            {
                if (!string.IsNullOrEmpty(tmdb)) x.SeerrTmdbId = tmdb;
                if (season != null && entry.Kind == "episode") x.SeerrSeason = season;
            });
            if (!_registry.Save())
            {
                _log.LogWarning("Archive on Delete: Seerr identity for {ItemId} could not be persisted yet - the placeholder stays until a retry sticks", entry.ItemId);
                return false;
            }
        }
        catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: Seerr identity persistence threw for {ItemId} - placeholder stays", entry.ItemId); return false; }
        return true;
    }

    /// <summary>The episode's season number - live from the item, persisted fallback
    /// when Jellyfin dropped it. null = unknown.</summary>
    private static int? ResolveSeerrSeason(StubEntry entry, BaseItem item)
        => item?.ParentIndexNumber ?? entry.SeerrSeason;

    /// <summary>Post the Seerr request: movies title-level, episodes (TV + anime)
    /// as a request for the SPECIFIC season containing the episode - never the whole
    /// series just for one episode. Never duplicates: a live request covering the target
    /// short-circuits. Seerr re-acquires the entire requested season (not one episode) -
    /// the returned message always says so. Seerr's permissions/approval rules apply.</summary>
    private (bool ok, string msg) RequestSeerrMedia(StubEntry entry, BaseItem item)
    {
        var seerr = SeerrClientForOps();
        if (seerr == null) return (false, "Seerr not available - request the title manually");
        var tmdb = ResolveSeerrTmdbId(entry, item);
        if (string.IsNullOrEmpty(tmdb)) return (false, "no TMDB id - request the title manually in Seerr");
        if (entry.Kind == "episode")
        {
            // The shared verdict must be FRESH before any Seerr
            // request - the registry copy is only a floor. Item gone -> the recorded floor
            // stands (nothing left to probe); a shared file still refuses.
            if (item != null)
            {
                var (sh, known) = FreshSharedVerdict(entry, item);
                if (!known) return (false, "shared-file status could not be verified - request the season manually in Seerr");
                if (sh) return (false, "shared multi-episode file - manual restore stays");
            }
            else if (entry.SonarrSharedFile)
                return (false, "shared multi-episode file - manual restore stays");
            var season = ResolveSeerrSeason(entry, item); // persisted fallback when the item is gone
            if (season == null || season < 0) return (false, "no season number for this episode - request the season manually in Seerr");
            var (media, err) = seerr.GetMediaAsync("tv", tmdb).GetAwaiter().GetResult();
            if (media == null) return (false, err ?? "Seerr lookup failed");
            if (SeerrClient.HasLiveRequestForSeason(media.Requests, season.Value))
                return (true, "already live in Seerr covering season " + season + " (no duplicate request)");
            var (ok2, msg2) = seerr.RequestTvSeasonAsync(tmdb, season.Value).GetAwaiter().GetResult();
            if (!ok2) return (false, msg2);
            _log.LogInformation("Archive on Delete: Seerr SEASON request submitted for '{Title}' season {S} (tmdb {Tmdb}) - Seerr re-acquires the WHOLE season, not one episode: {Msg}",
                entry.Title, season.Value, tmdb, msg2);
            return (true, msg2 + " - Seerr re-acquires the whole season (not just this episode)");
        }
        var (mediaM, errM) = seerr.GetMediaAsync("movie", tmdb).GetAwaiter().GetResult();
        if (mediaM == null) return (false, errM ?? "Seerr lookup failed");
        if (SeerrClient.HasLiveRequest(mediaM.Requests)) return (true, "already live in Seerr (no duplicate request)");
        var (ok, msg) = seerr.RequestMovieAsync(tmdb).GetAwaiter().GetResult();
        if (!ok) return (false, msg);
        _log.LogInformation("Archive on Delete: Seerr request submitted for '{Title}' (tmdb {Tmdb}) - {Msg}", entry.Title, tmdb, msg);
        return (true, msg);
    }

    /// <summary>Archive-time advice (best effort, never fails an archive): tell the operator
    /// whether play-to-restore via Seerr would actually work for this title (movies AND,
    /// since, episodes - TV/anime, season-level). Read-only.</summary>
    private void AdviseSeerrIfEnabled(StubEntry entry, BaseItem item)
    {
        try
        {
            if (!Cfg.SeerrEnabled || (entry.Kind != "movie" && entry.Kind != "episode")) return;
            // The advisory only informs about a SEERR-dependent restore promise: when a
            // configured provider link already carries restoration (Radarr movie id /
            // Sonarr episode identity, non-shared), the Seerr call adds nothing - skip it
            // (a bulk movie delete used to fire one advisory request per movie).
            if (entry.Kind == "movie" && entry.RadarrMovieId != null && TryRadarrConfig(out _, out _)) return;
            if (entry.Kind == "episode" && entry.SonarrSeriesId != null && !entry.SonarrSharedFile && !string.IsNullOrEmpty(entry.SonarrEpisodeIds) && TrySonarrConfig(out _, out _)) return;
            var seerr = SeerrClientForOps();
            if (seerr == null)
            {
                _log.LogInformation("Archive on Delete: Seerr is enabled but not reachable/keyed - '{Title}' has no Seerr fallback (manual restore stays)", entry.Title);
                return;
            }
            var tmdb = ResolveSeerrTmdbId(entry, item);
            if (string.IsNullOrEmpty(tmdb))
            {
                _log.LogInformation("Archive on Delete: '{Title}' has no TMDB id - Seerr fallback unavailable (manual restore stays)", entry.Title);
                return;
            }
            if (entry.Kind == "episode")
            {
                var season = item?.ParentIndexNumber;
                if (season == null || season < 0)
                {
                    _log.LogInformation("Archive on Delete: '{Title}' has no season number - Seerr season fallback unavailable (manual restore stays)", entry.Title);
                    return;
                }
                var (mediaE, errE) = seerr.GetMediaAsync("tv", tmdb).GetAwaiter().GetResult();
                if (mediaE == null)
                {
                    _log.LogInformation("Archive on Delete: Seerr does not know '{Title}' ({Err}) - placeholder is one-way for it (manual restore stays)", entry.Title, errE);
                    return;
                }
                if (!SeerrClient.IsRequestable(mediaE.Status) && !SeerrClient.HasLiveRequest(mediaE.Requests))
                    _log.LogWarning("Archive on Delete: Seerr status for '{Title}' is '{St}' - it may NOT be able to re-acquire season {S} (manual restore stays)", entry.Title, SeerrClient.StatusName(mediaE.Status ?? 0), season.Value);
                else
                    _log.LogInformation("Archive on Delete: Seerr can re-acquire season {S} of '{Title}' on play (Seerr fetches the WHOLE season, not just one episode)", season.Value, entry.Title);
                return;
            }
            var (media, err) = seerr.GetMediaAsync("movie", tmdb).GetAwaiter().GetResult();
            if (media == null)
            {
                _log.LogInformation("Archive on Delete: Seerr does not know '{Title}' ({Err}) - placeholder is one-way for it (manual restore stays)", entry.Title, err);
                return;
            }
            if (!SeerrClient.IsRequestable(media.Status) && !SeerrClient.HasLiveRequest(media.Requests))
                _log.LogWarning("Archive on Delete: Seerr status for '{Title}' is '{St}' - it may NOT be able to re-acquire this title (manual restore stays)", entry.Title, SeerrClient.StatusName(media.Status ?? 0));
        }
        catch (Exception ex) { _log.LogDebug(ex, "Archive on Delete: Seerr advice skipped"); }
    }

    /// <summary>Status echo for /ArchiveOnDelete/Status: what the Seerr integration would do
    /// right now. Never throws, never blocks the dashboard.</summary>
    public async Task<object> SeerrStatusAsync()
    {
        string url = null, source = null, detail = null;
        bool reachable = false;
        try
        {
            (url, source) = ResolveSeerrUrl();
            if (url != null)
            {
                var (ok, ver) = await new SeerrClient(url, "").ProbeAsync().ConfigureAwait(false);
                reachable = ok;
                detail = ver;
            }
        }
        catch (Exception ex) { detail = ex.Message; }
        return new
        {
            seerrEnabled = Cfg.SeerrEnabled,
            seerrUrl = url,
            seerrUrlSource = source,
            seerrReachable = reachable,
            seerrDetail = detail,
            seerrKeyConfigured = !string.IsNullOrWhiteSpace(Cfg.SeerrApiKey),
            seerrMoonfinHint = _moonfinHint == null ? null : _moonfinHint.Value.Url
        };
    }

    /// <summary>Persist item metadata. True only when the repository accepted the update -
    /// callers that delete stashed badge files wait for this (restore files must survive a
    /// deferred persist). Virtual so the regression harness can pin both outcomes.</summary>
    protected virtual bool PersistItem(BaseItem item)
    {
        try { item.UpdateToRepositoryAsync(MediaBrowser.Controller.Library.ItemUpdateType.MetadataEdit, CancellationToken.None).GetAwaiter().GetResult(); return true; }
        catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: metadata persistence deferred (in-memory values stand)"); return false; }
    }

    public StubService(ILibraryManager library, IUserDataManager userData, IUserManager users, StubRegistry registry, ISessionManager sessions, ILogger<StubService> log, IApplicationPaths applicationPaths = null, IConfigurationManager configurationManager = null)
    {
        _library = library; _userData = userData; _users = users; _registry = registry; _sessions = sessions; _log = log;
        _aodPaths = applicationPaths;
        // Play-to-restore hook: ISessionManager.PlaybackStart is verified present on the
        // Jellyfin 13 assemblies. Subscription must never break startup.
        try { _sessions.PlaybackStart += OnPlaybackStart; }
        catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: could not subscribe to PlaybackStart - play-to-restore stays off"); }
        // Re-apply after refresh: a provider re-scrape can replace the badged pictures or
        // overwrite the archive indicators; when that happens the item updates and we stamp
        // again (markers idempotent, badge throttled, stubbed-only).
        try { _library.ItemUpdated += OnItemUpdatedForBadge; }
        catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: could not subscribe to ItemUpdated - re-apply after refresh stays off"); }
        // Restore detection on re-resolved titles: a library scan raises ItemAdded when a
        // purged title's file is back (the item id is reused) - same evidence check.
        try { _library.ItemAdded += OnItemAddedDetectRestore; }
        catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: could not subscribe to ItemAdded - purged-title detection stays startup/dashboard-driven"); }
        // Settings changed: re-apply the FIXED restore sentence on every archived item
        // (present/absent with the play-to-restore flag; legacy wording upgraded).
        // Jellyfin's own event - no polling, no new dependencies. Best-effort only:
        // Jellyfin does not raise it for plugin-config saves, so ApplyMarkers
        // self-heals the sentence on the next item update / startup pass.
        try { if (configurationManager != null) configurationManager.ConfigurationUpdated += OnConfigUpdatedResweep; }
        catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: could not subscribe to ConfigurationUpdated - notice corrections stay event/restart-driven"); }
        try { Reconcile(); } catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: startup reconciliation failed"); }
        try { SelfHealContainers(); } catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: startup container self-heal failed"); DiagnosticsLog.Record("selfheal-failed", "Startup container self-heal failed - indicators may be stale until the next event"); }
    }

    /// <summary>Startup self-heal: containers (series/season) carry no registry entry, so
    /// the reconcile never revisits them - their derived indicators (and badge repoint) can
    /// be stale after an upgrade or an overwritten image row, and no item event is
    /// guaranteed to fire again (an unchanged re-scrape saves nothing). Re-derive every
    /// container that owns at least one stubbed episode, OUTSIDE any save pipeline so the
    /// image repoint sticks like every other startup pass.</summary>
    private void SelfHealContainers()
    {
        var ids = CollectArchivedContainerIds();
        var checkedCount = ids.Count;
        var marked = 0;
        var skipped = 0;
        var n = 0;
        foreach (var id in ids)
        {
            n++;
            try
            {
                var c = GetItemById(id);
                if (c == null)
                {
                    skipped++;
                    DiagnosticsLog.Record("selfheal-parent-missing", "Self-heal: container #" + n + " parent lookup failed - skipped");
                    continue;
                }
                if (RecomputeContainer(c)) marked++;
            }
            catch (Exception ex)
            {
                // A10: one bad container must not kill the whole pass (mirrors the
                // RepairIndicators per-item guard).
                skipped++;
                _log.LogWarning(ex, "Archive on Delete: self-heal skipped container #{N} - continuing with the rest", n);
                DiagnosticsLog.Record("selfheal-item-error", "Self-heal: container #" + n + " error - skipped");
            }
        }
        DiagnosticsLog.Record("selfheal-summary", "Startup self-heal - " + checkedCount + " containers checked, " + marked + " marked, " + skipped + " skipped");
    }

    /// <summary>Container ids (series + seasons) that own at least one stubbed registry
    /// entry, resolved through each episode's SeriesId AND parent chain - the fallback
    /// covers rows with an empty SeriesId so the SERIES still gets healed (a season-only
    /// recompute would leave it unmarked) - PLUS every container whose ownership sidecar
    /// still exists (a container can outlive its last fulfillable entry; see the scan
    /// below). GetItemById is a primary-key lookup: no enumeration per episode, dedup
    /// via the set. Shared by the startup self-heal and the manual repair pass.</summary>
    private HashSet<string> CollectArchivedContainerIds()
    {
        var ids = new HashSet<string>();
        foreach (var e in _registry.Snapshot())
        {
            // Fulfillable states (stubbed AND missing/awaiting-restoration/re-requested):
            // containers must follow the SAME "archived record" definition
            // ContainerArchiveStatus uses, so a container whose episodes all went missing
            // is still visited instead of silently overlooked.
            if (!IsFulfillable(e.State)) continue;
            var ep = GetItemById(e.ItemId) as Episode;
            if (ep == null) continue;
            if (ep.SeriesId != Guid.Empty) ids.Add(ep.SeriesId.ToString());
            if (ep.ParentId != Guid.Empty)
            {
                ids.Add(ep.ParentId.ToString());
                if (ep.SeriesId == Guid.Empty)
                {
                    var parent = GetItemById(ep.ParentId.ToString());
                    if (parent is Series s) ids.Add(s.Id.ToString());
                    else if (parent is Season sea)
                    {
                        if (sea.SeriesId != Guid.Empty) ids.Add(sea.SeriesId.ToString());
                        // FF18c/RP4b: episode AND season rows both lack a SeriesId -
                        // the grandparent IS the show whenever it resolves to one.
                        else if (sea.ParentId != Guid.Empty && GetItemById(sea.ParentId.ToString()) is Series s2) ids.Add(s2.Id.ToString());
                    }
                }
            }
        }
        // Orphaned containers: when the LAST archived episode of a container restores, no
        // fulfillable entry points at it anymore - yet a strip deferred under gate
        // contention recorded nothing (containers carry no registry entry) and no further
        // episode event can ever come. The plugin's ownership sidecar still proves the
        // markers: scan it so the startup self-heal and the repair pass revisit what the
        // episode data no longer revisits. Best effort - the registry-driven collection
        // stands on its own if the scan fails.
        try
        {
            var df = BadgeDataFolder();
            if (!string.IsNullOrEmpty(df))
            {
                foreach (var f in Directory.GetFiles(df, "container-tag-*"))
                {
                    var cid = Path.GetFileName(f).Substring("container-tag-".Length);
                    if (Guid.TryParse(cid, out _)) ids.Add(cid);
                }
            }
        }
        catch (Exception ex) { _log.LogDebug(ex, "Archive on Delete: container sidecar scan during collection failed - registry-driven collection stands"); }
        return ids;
    }

    /// <summary>Episode census of one container for the repair diagnostics: physical
    /// episodes, how many are archived, and how many virtual placeholders were excluded
    /// (same eligibility rule as ContainerFullyArchived). Ordinals/counts only - never
    /// titles or ids.</summary>
    private (int Total, int Archived, int Virtual) ArchiveCensus(ContainerEpisodeSnapshot snap)
    {
        if (snap.QueryFailed) return (0, 0, 0);
        var archived = 0;
        foreach (var ent in snap.PhysicalEntries)
            if (ent != null && IsFulfillable(ent.State)) archived++; // same eligibility rule as the status view
        return (snap.PhysicalEntries.Count, archived, snap.Virtual);
    }

    private int _repairInFlight;

    /// <summary>Manual, strictly COSMETIC repair pass (dashboard button; admin-only via
    /// the controller gate): re-derives the plugin-owned indicators (suffix / notice /
    /// tag / poster badge) for every container and archived leaf the registry can still
    /// resolve, and strips stale plugin-owned indicators where the existing ownership
    /// checks allow. Settings (badge on/off) and ownership protections apply exactly as
    /// everywhere else; archives from earlier plugin versions resolve through the same
    /// registry. NEVER touches media or stubs, registry lifecycle states, providers,
    /// watch history, or a forced metadata refresh. Overlap-guarded: a concurrent second
    /// call is refused, not queued. Honest counts: a container counts as repaired only
    /// when ApplyMarkers/StripMarkers actually changed something.</summary>
    public (int Checked, int Repaired, int Partial, int Unresolved, string Message) RepairIndicators()
    {
        if (System.Threading.Interlocked.CompareExchange(ref _repairInFlight, 1, 0) != 0)
            return (0, 0, 0, 0, "a repair pass is already running");
        try
        {
            var checkedN = 0; var repaired = 0; var partial = 0; var unresolved = 0; var n = 0;
            // containers first (series + seasons owning stubbed episodes)
            foreach (var id in CollectArchivedContainerIds())
            {
                checkedN++; n++;
                try
                {
                    var c = GetItemById(id);
                    if (c == null)
                    {
                        unresolved++;
                        DiagnosticsLog.Record("repair-lookup-failed", "Repair: container #" + n + " parent lookup failed - skipped");
                        continue;
                    }
                    // ONE episode query per container feeds all three derived views
                    var snap = SnapshotContainerEpisodes(c);
                    var cStatus = ContainerArchiveStatus(snap);
                    // registry says archived, file evidence says otherwise (silent restoration):
                    // treat as unknown for this cosmetic pass - neither mark nor strip
                    var conflict = cStatus == true && ContainerFileEvidenceConflicts(snap);
                    if (conflict) cStatus = null;
                    if (cStatus == null)
                    {
                        unresolved++;
                        DiagnosticsLog.Record(conflict ? "repair-container-evidence-conflict" : "repair-container-unknown",
                            "Repair: container #" + n + (conflict ? " episode file evidence conflicts with registry - skipped" : " episode evidence unknown - skipped"));
                    }
                    else if (cStatus == true)
                    {
                        if (ApplyMarkers(c)) repaired++;
                        if (Cfg.BadgeEnabled) ApplyBadgeContainerGated(c);
                    }
                    else
                    {
                        var (total, archived, virt) = ArchiveCensus(snap);
                        var isPartial = archived > 0 && archived < total;
                        if (ContainerLooksMarked(c))
                        {
                            if (StripMarkers(c)) repaired++; // stale plugin-owned indicators; ownership-checked
                            if (isPartial)
                            {
                                partial++;
                                DiagnosticsLog.Record("repair-partial", "Repair: container #" + n + " - " + archived + "/" + total + " episodes archived" + (virt > 0 ? " (+" + virt + " virtual excluded)" : "") + " - indicators stripped");
                            }
                        }
                        else if (isPartial)
                        {
                            partial++;
                            DiagnosticsLog.Record("repair-partial", "Repair: container #" + n + " - " + archived + "/" + total + " episodes archived" + (virt > 0 ? " (+" + virt + " virtual excluded)" : "") + " - not fully archived");
                        }
                        // else: not archived at all and not marked - nothing to do
                    }
                }
                catch (Exception ex)
                {
                    unresolved++;
                    _log.LogWarning(ex, "Archive on Delete: repair skipped a container (item #{N})", n);
                    DiagnosticsLog.Record("repair-item-error", "Repair: container #" + n + " error - skipped");
                }
            }
            // archived leaves (movies / episodes / other video) with a registry entry
            foreach (var e in _registry.Snapshot())
            {
                checkedN++; n++;
                try
                {
                    var item = GetItemById(e.ItemId);
                    if (item == null)
                    {
                        unresolved++;
                        DiagnosticsLog.Record("repair-lookup-failed", "Repair: item #" + n + " lookup failed - skipped");
                        continue;
                    }
                    if (IsFulfillable(e.State))
                    {
                        var pfs = ArchiveFileProbe.Probe(e.Path);
                        if (pfs == ArchiveFileState.Uncertain)
                        {
                            unresolved++;
                            DiagnosticsLog.Record("repair-uncertain", "Repair: item #" + n + " file evidence uncertain - skipped");
                        }
                        else if (pfs == ArchiveFileState.Exists && !StubEvidenceOurs(e))
                        {
                            unresolved++;
                            DiagnosticsLog.Record("repair-evidence-not-ours", "Repair: item #" + n + " file at recorded path proves no archive of this record (real/ambiguous/foreign stub) - skipped");
                        }
                        else
                        {
                            if (ApplyMarkers(item)) repaired++;
                            if (Cfg.BadgeEnabled) ApplyBadgeGated(item);
                        }
                    }
                    else if (e.State == "restored" || e.State == "deleted")
                    {
                        if (StripMarkers(item)) repaired++; // stale plugin-owned indicators; ownership-checked
                    }
                    // stubbing/aborted: leave alone
                }
                catch (Exception ex)
                {
                    unresolved++;
                    _log.LogWarning(ex, "Archive on Delete: repair skipped an item (item #{N})", n);
                    DiagnosticsLog.Record("repair-item-error", "Repair: item #" + n + " error - skipped");
                }
            }
            var msg = "Checked " + checkedN + " item(s) - " + repaired + " repaired, " + partial + " partially archived, " + unresolved + " unresolved";
            DiagnosticsLog.Record("repair-summary", "Manual repair - " + msg);
            return (checkedN, repaired, partial, unresolved, msg);
        }
        finally { System.Threading.Interlocked.Exchange(ref _repairInFlight, 0); }
    }

    public PluginConfiguration Cfg => Plugin.Config;

    // ---------- eligibility (single source of truth for every entry point) ----------

    /// <summary>Media kind of an archivable item, or null when the type is not archivable.
    /// With library coverage on (default) any video kind qualifies and the library gate
    /// (ResolveScope) decides; otherwise the legacy per-kind toggles apply (movies always,
    /// episodes/other video opt-in).</summary>
    public string KindOf(BaseItem item)
    {
        string kind = item is Movie ? "movie" : item is Episode ? "episode" : item is Video ? "video" : null;
        if (kind == null) return null; // series/season containers, collections, playlists, audio, books, photos, live TV: never
        if (Cfg.UseLibrarySelection) return kind;
        if (kind == "episode" && !Plugin.Config.StubEpisodes) return null;
        if (kind == "video" && !Plugin.Config.StubOtherVideo) return null;
        return kind;
    }

    private static string NormLibId(string id) => Guid.TryParse(id, out var g) ? g.ToString("D") : id.Trim();

    /// <summary>A1: split a comma-separated library-id list into distinct, GUID-normalized
    /// ids. Returns FALSE when ANY token is not a GUID (a typo): silently dropping invalid
    /// entries turned a typo'd allow-list into "cover everything" (empty list = the default)
    /// and a typo'd exclusion into "no exclusion". Callers fail closed (scope unresolved)
    /// instead of guessing.</summary>
    private static bool TrySplitIdList(string raw, out string[] ids)
    {
        var tokens = (raw ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new List<string>(tokens.Length);
        foreach (var t in tokens)
        {
            if (!Guid.TryParse(t, out var g)) { ids = Array.Empty<string>(); return false; }
            var n = g.ToString("D");
            if (!result.Contains(n)) result.Add(n);
        }
        ids = result.ToArray();
        return true;
    }

    /// <summary>Scope result of the library policy for one item.</summary>
    public enum ScopeVerdict { OutOfScope, InScope, Unresolved }

    public static bool IsContainerLike(BaseItem item)
        => item is Series or Season or Folder;

    /// <summary>Tri-state library policy. InScope = inside a covered library's physical roots
    /// (empty selection = every library, new ones included automatically; individual libraries
    /// can be excluded). OutOfScope = positively outside every covered library (including
    /// excluded ones): delete there is a normal Jellyfin delete. Unresolved = the library
    /// configuration could not be resolved - callers that guard DESTRUCTIVE actions must
    /// refuse, never treat this as "outside".</summary>
    public ScopeVerdict ResolveScope(BaseItem item)
    {
        if (!Cfg.UseLibrarySelection) return ScopeVerdict.InScope; // legacy mode: kind toggles gate
        // A1: empty = every library (fresh default). A typo'd (non-GUID) entry in EITHER
        // list fails closed - it used to mean "cover everything" (allow-list) or vanish
        // silently (exclusion), the exact opposite of the admin's intent.
        if (!TrySplitIdList(Cfg.EnabledLibraryIds, out var ids) || !TrySplitIdList(Cfg.ExcludedLibraryIds, out var excludedIds))
        {
            _log.LogWarning("Archive on Delete: library selection contains an invalid (non-GUID) entry - scope unresolved until EnabledLibraryIds/ExcludedLibraryIds are fixed (destructive operations refuse)");
            return ScopeVerdict.Unresolved;
        }
        var (roots, allResolved, excludedRoots) = ResolveLibraryRoots(ids, excludedIds);
        if (!allResolved)
        {
            _log.LogWarning("Archive on Delete: library scope could not be fully resolved - destructive operations on ambiguous items must refuse");
            return ScopeVerdict.Unresolved;
        }
        if (roots.Count == 0) return ScopeVerdict.OutOfScope; // no libraries at all, or every one excluded
        var itemPath = (item.ContainingFolderPath ?? (string.IsNullOrEmpty(item.Path) ? "" : Path.GetDirectoryName(item.Path))) ?? "";
        if (itemPath.Length == 0) return ScopeVerdict.OutOfScope; // record-only: no file, archiving never applies
        var norm = NormalizePath(itemPath);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var root in excludedRoots) // exclusions ALWAYS win - even when an excluded library nests inside a covered root
        {
            if (norm.Equals(root, cmp) || norm.StartsWith(root + "/", cmp)) return ScopeVerdict.OutOfScope;
        }
        foreach (var root in roots)
        {
            if (norm.Equals(root, cmp) || norm.StartsWith(root + "/", cmp)) return ScopeVerdict.InScope;
        }
        return ScopeVerdict.OutOfScope;
    }

    /// <summary>Physical roots of the covered libraries: every Locations entry of each
    /// VirtualFolderInfo (libraries may have multiple roots), falling back to the library
    /// folder's own path. ids empty = every library EXCEPT those in ExcludedLibraryIds (so
    /// libraries created later are covered automatically); a non-empty ids list is an explicit
    /// allow-list. Resolved fresh on every call - no permanent cache, so settings or
    /// library-location changes take effect immediately. AllResolved is false when a covered
    /// library could not be mapped (partial resolution = unresolved, fail closed).</summary>
    private (List<string> Roots, bool AllResolved, List<string> ExcludedRoots) ResolveLibraryRoots(string[] ids, string[] excludedIds)
    {
        var roots = new List<string>();
        var exclRoots = new List<string>();
        var allResolved = true;
        try
        {
            var want = ids.Length > 0 ? new HashSet<string>(ids.Select(NormLibId)) : null; // null = every library
            var folders = _library.GetVirtualFolders();
            if (folders == null)
            {
                // no folder list at all: only an explicit allow-list can still resolve (fallback below)
                if (want == null)
                {
                    _log.LogWarning("Archive on Delete: library manager returned no folders - scope unresolved");
                    return (roots, false, exclRoots);
                }
                folders = new List<MediaBrowser.Model.Entities.VirtualFolderInfo>();
            }
            var excluded = new HashSet<string>(excludedIds);
            var matched = new HashSet<string>();
            foreach (var vf in folders)
            {
                if (vf.ItemId == null || !Guid.TryParse(vf.ItemId, out var vfg)) continue;
                var nid = NormLibId(vf.ItemId);
                if (excluded.Contains(nid))
                {
                    var gotExcl = false;
                    foreach (var loc in vf.Locations ?? Array.Empty<string>()) // remember excluded roots: they win over any covered parent
                    {
                        var x = NormalizePath(loc);
                        if (x.Length > 0 && !exclRoots.Contains(x)) { exclRoots.Add(x); gotExcl = true; }
                    }
                    if (!gotExcl)
                    {
                        // A9: mirror the covered-library fallback - an excluded library
                        // without Locations resolves through the folder itself; if that
                        // fails too, the exclusion boundary is UNCONFIRMED (fail closed):
                        // items under it could otherwise be treated as in-scope.
                        var folder = _library.GetItemById<Folder>(vfg);
                        var p = folder == null ? "" : NormalizePath(folder.Path ?? "");
                        if (p.Length > 0) { if (!exclRoots.Contains(p)) exclRoots.Add(p); }
                        else { allResolved = false; _log.LogWarning("Archive on Delete: excluded library {0} could not be resolved - scope unresolved", vf.Name ?? nid); }
                    }
                    continue;
                }
                if (want != null && !want.Contains(nid)) continue;
                matched.Add(nid);
                var got = false;
                foreach (var loc in vf.Locations ?? Array.Empty<string>())
                {
                    var n = NormalizePath(loc);
                    if (n.Length > 0 && !roots.Contains(n)) { roots.Add(n); got = true; }
                }
                if (!got)
                {
                    // fallback: the library view folder itself
                    var folder = _library.GetItemById<Folder>(vfg);
                    var p = folder == null ? "" : NormalizePath(folder.Path ?? "");
                    if (p.Length > 0) { if (!roots.Contains(p)) roots.Add(p); }
                    else { allResolved = false; _log.LogWarning("Archive on Delete: library {0} could not be resolved", vf.Name ?? nid); }
                }
            }
            if (want != null)
            {
                foreach (var id in ids)
                {
                    if (excluded.Contains(NormLibId(id))) continue; // exclusions always win, fallback path included
                    if (matched.Contains(NormLibId(id))) continue;
                    Guid.TryParse(id, out var gid);
                    var folder = _library.GetItemById<Folder>(gid);
                    var p = folder == null ? "" : NormalizePath(folder.Path ?? "");
                    if (p.Length > 0) { if (!roots.Contains(p)) roots.Add(p); }
                    else { allResolved = false; _log.LogWarning("Archive on Delete: configured library {Id} could not be resolved", id); }
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Archive on Delete: library root resolution failed - scope is unresolved");
            allResolved = false;
        }
        return (roots, allResolved, exclRoots);
    }

    internal static string NormalizePath(string p) // shared with the bulk dedupe (RunBulk)
    {
        var raw = p ?? "";
        if (raw.Length == 0) return "";
        // Windows 8.3 short-path expansion BEFORE separator normalization: the same directory can be
        // spelled short in library config and long in item paths (Jellyfin scans resolve to long
        // form). A short-form library root vs long-form episode path would otherwise silently
        // fall out of scope and let deletes through to native.
        var norm = TryExpandLongPath(raw).Replace('\\', '/').TrimEnd('/');
        // fold case on Windows so the same file spelled
        // differently collapses to ONE key - matching the per-path lock (NormKey) and
        // every comparison site, which are case-insensitive on Windows anyway.
        return OperatingSystem.IsWindows() ? norm.ToLowerInvariant() : norm;
    }

    private static string TryExpandLongPath(string path)
    {
        if (!OperatingSystem.IsWindows()) return path;
        try
        {
            int cap = Math.Max(512, path.Length + 2);
            var sb = new System.Text.StringBuilder(cap);
            uint len = GetLongPathName(path, sb, (uint)cap);
            if (len == 0) return path; // not resolvable (missing/nonexistent): keep as-is
            if (len >= cap)
            {
                cap = (int)len + 1;
                sb = new System.Text.StringBuilder(cap);
                len = GetLongPathName(path, sb, (uint)cap);
                if (len == 0 || len >= cap) return path;
            }
            return sb.ToString(0, (int)len);
        }
        catch { return path; }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint GetLongPathName(string lpszPath, System.Text.StringBuilder lpszShortPath, uint cchBuffer);

    /// <summary>User-scoped lookups mirroring LibraryController.DeleteItem/DeleteItems authorization.
    /// Exceptions PROPAGATE on purpose: the caller must be able to tell a genuine
    /// authorization denial from a failed probe (a failed probe must never fall
    /// through to destructive native deletion).</summary>
    public User FindUser(Guid userId) => _users.GetUserById(userId);

    /// <summary>Username lookup for principals that carry a name instead of a GUID id
    /// (Jellyfin 13 internal-claim layout); case-insensitive on Name/Username.</summary>
    public User FindUserByName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        foreach (var u in _users.GetUsers())
            if (string.Equals(u.Username, name, StringComparison.OrdinalIgnoreCase)) return u;
        return null;
    }

    public BaseItem FindItemUserScoped(Guid id, User user)
        => user == null ? _library.GetItemById<BaseItem>(id) : _library.GetItemById<BaseItem>(id, user);
    /// <summary>Directory-boundary-aware exclusion match (no "M:\Movies" matching "M:\Movies2").</summary>
    public bool IsExcluded(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var norm = NormalizePath(path);
        foreach (var raw in (Cfg.ExcludedPaths ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = NormalizePath(raw);
            if (p.Length == 0) continue;
            if (norm.Equals(p, cmp)) return true;
            if (norm.StartsWith(p + "/", cmp) && norm.Length > p.Length + 1) return true;
        }
        return false;
    }

    // RG1 contract on EVERY stub-failure path: Put() already evicted records sharing
    // the ItemId or the Path (another item's tombstone at this path, this item's own
    // prior record) - restore them so a failed archive never destroys registry history.
    private void RollbackDisplaced(StubEntry entry, StubEntry prevItem, StubEntry prevPathOther)
    {
        _registry.Remove(entry.ItemId);
        if (prevItem != null) _registry.Put(prevItem);
        if (prevPathOther != null) _registry.Put(prevPathOther);
    }

    private (List<string> who, DateTime? lastWatched, DateTime? lastActivity) WatchState(BaseItem item)
    {
        var who = new List<string>();
        DateTime? lastWatched = null;
        DateTime? lastActivity = null;
        foreach (var user in _users.GetUsers())
        {
            var ud = _userData.GetUserData(user, item);
            if (ud == null) continue;
            if (ud.LastPlayedDate is DateTime lp)
            {
                if (lastActivity == null || lp > lastActivity) lastActivity = lp;
                if (ud.Played && (lastWatched == null || lp > lastWatched)) lastWatched = lp;
            }
            if (ud.Played) who.Add(user.Username ?? user.Id.ToString());
        }
        // Fallback: if no LastPlayedDate was recorded but item is marked played, keep nulls (no fabricated time).
        return (who, lastWatched, lastActivity);
    }

    public bool IsPlayingNow(BaseItem item) => IsPlaying(item);
    public bool IsWatchedByAnyone(BaseItem item) => WatchState(item).who.Count > 0;

    private bool IsPlaying(BaseItem item)
    {
        try
        {
            // isApiKey=true: the trusted enumeration - sees EVERY session. The
            // false+empty-user form filters to sessions of the (empty) requested user
            // and is blind to all real sessions (audit: dead playing-guard).
            foreach (var s in _sessions.GetSessions(Guid.Empty, null, null, null, true))
                if (s.NowPlayingItem?.Id == item.Id) return true;
        }
        catch
        {
            // Fail closed: if playback state cannot be verified, refuse to archive.
            _log.LogWarning("Archive on Delete: session lookup failed - refusing to archive {ItemId} (fail closed)", item.Id);
            return true;
        }
        return false;
    }


    internal sealed class FileIdentity
    {
        public long Length;
        public long LastWriteUtcTicks;
        public long CreationUtcTicks;
        public byte[] Head = Array.Empty<byte>();
        public ulong? VolumeSerial;
        public ulong? FileIndex;
    }

    private static byte[] ReadHead(string path, int bytes)
    {
        try
        {
            var fi = new FileInfo(path);
            var len = (int)Math.Min(bytes, fi.Length);
            var buf = new byte[len];
            using var fs = fi.OpenRead();
            fs.ReadExactly(buf, 0, len);
            return buf;
        }
        catch { return null; }
    }

    internal static FileIdentity CaptureFileIdentity(string path, int headBytes = 4096)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return null;
            fi.Refresh();
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var len = (int)Math.Min(headBytes, fs.Length);
            var head = new byte[len];
            if (len > 0) fs.ReadExactly(head, 0, len);
            var id = new FileIdentity
            {
                Length = fs.Length,
                LastWriteUtcTicks = fi.LastWriteTimeUtc.Ticks,
                CreationUtcTicks = fi.CreationTimeUtc.Ticks,
                Head = head
            };
            if (OperatingSystem.IsWindows()) TryFillFsIdWindows(fs.SafeFileHandle, id);
            return id;
        }
        catch { return null; }
    }

    private static bool FileIdentityMatches(string path, FileIdentity expected)
    {
        // Narrows but does not eliminate the check-to-swap TOCTOU. fs-id hardening is Windows-only;
        // on other platforms comparison falls back to size+head+timestamps.
        if (expected == null) return false;
        var cur = CaptureFileIdentity(path, expected.Head?.Length ?? 4096);
        if (cur == null) return false;
        if (cur.Length != expected.Length) return false;
        if (cur.LastWriteUtcTicks != expected.LastWriteUtcTicks) return false;
        if (cur.CreationUtcTicks != expected.CreationUtcTicks) return false;
        if (cur.Head.Length != expected.Head.Length || !cur.Head.AsSpan().SequenceEqual(expected.Head)) return false;
        // If both sides have filesystem identity, require it to match (catches same-size/head/timestamp-preserved replacement on Windows).
        if (expected.VolumeSerial.HasValue && cur.VolumeSerial.HasValue && expected.VolumeSerial.Value != cur.VolumeSerial.Value) return false;
        if (expected.FileIndex.HasValue && cur.FileIndex.HasValue && expected.FileIndex.Value != cur.FileIndex.Value) return false;
        // If we could read fs identity before but cannot now, fail closed.
        if ((expected.VolumeSerial.HasValue || expected.FileIndex.HasValue) && (!cur.VolumeSerial.HasValue || !cur.FileIndex.HasValue)) return false;
        return true;
    }

    // Back-compat overload (used by older tests/tools): size + head bytes only.
    private static bool FileIdentityUnchanged(string path, long size, byte[] head)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length != size) return false;
            var h = ReadHead(path, head?.Length ?? 0);
            return h != null && head != null && h.Length == head.Length && h.AsSpan().SequenceEqual(head);
        }
        catch { return false; }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    private static void TryFillFsIdWindows(Microsoft.Win32.SafeHandles.SafeFileHandle hFile, FileIdentity id)
    {
        try
        {
            if (GetFileInformationByHandle(hFile, out var info))
            {
                id.VolumeSerial = info.VolumeSerialNumber;
                id.FileIndex = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
            }
        }
        catch { /* best-effort: timestamp+size+head still enforced */ }
    }

    private int CountItemsWithPath(string path)
    {
        // Targeted first: ask the library for items AT the path. The archived item itself
        // lives at the path, so a non-empty exact-path answer proves the filter was
        // honoured; an empty answer is AMBIGUOUS (unsupported filter semantics, or the
        // item genuinely gone) and the fail-closed enumeration baseline decides. Both
        // answers are filtered to EXACT path equality, so prefix-style Path semantics can
        // only over-deliver, never under-deliver - the shared-file count stays exact.
        try
        {
            var q = new InternalItemsQuery { Recursive = true, Path = path, IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.Video } };
            var exact = _library.GetItemList(q).Count(i => string.Equals(i.Path, path, StubRegistry.PathCmp));
            if (exact > 0) return exact;
        }
        catch { /* targeted lookup unusable - fall through to the enumeration baseline */ }
        try
        {
            var q = new InternalItemsQuery { Recursive = true, IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.Video } };
            return _library.GetItemList(q).Count(i => string.Equals(i.Path, path, StubRegistry.PathCmp));
        }
        catch { return -1; } // fail closed: unknown => refuse, never assume "not shared"
    }

    // ---------- candidates ----------

    public List<StubCandidate> GetCandidates(bool onlyWatched = true)
    {
        var kinds = new List<BaseItemKind> { BaseItemKind.Movie };
        if (Cfg.UseLibrarySelection || Cfg.StubEpisodes) kinds.Add(BaseItemKind.Episode);
        if (Cfg.UseLibrarySelection || Cfg.StubOtherVideo) kinds.Add(BaseItemKind.Video);
        var query = new InternalItemsQuery { IncludeItemTypes = kinds.ToArray(), Recursive = true, IsVirtualItem = false };
        var outList = new List<StubCandidate>();
        foreach (var item in _library.GetItemList(query))
        {
            var kind = KindOf(item);
            if (kind == null) continue;
            if (ResolveScope(item) != ScopeVerdict.InScope) continue; // unresolved/out-of-scope never auto-archives
            var path = item.Path;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
            if (IsExcluded(path)) continue; // excluded paths are never listed (StubItemCore stays the execution authority)
            long size;
            try { size = new FileInfo(path).Length; }
            catch { continue; } // vanished between probe and read - skip, never sink the whole listing
            var (watchedBy, lastWatched, lastActivity) = WatchState(item);
            if (onlyWatched && watchedBy.Count == 0) continue;
            var insp = StubFormat.Inspect(path);
            outList.Add(new StubCandidate
            {
                ItemId = item.Id.ToString(),
                Name = item.Name,
                Kind = kind,
                Year = item.ProductionYear,
                Path = path,
                FileSize = size,
                Played = watchedBy.Count > 0,
                WatchedBy = string.Join(", ", watchedBy),
                LastPlayed = lastWatched,
                LastActivity = lastActivity,
                Stubbed = insp.IsConfirmedStub || _registry.FindByPath(path) != null || insp.Kind == StubFormat.Kind.Ambiguous,
                SeriesName = (item as Episode)?.SeriesName,
                EpisodeText = EpisodeTextOf(item as Episode)
            });
        }
        return outList.OrderBy(c => c.Kind == "episode" ? c.SeriesName + "|" + (c.EpisodeText ?? "") : c.Name).ToList();
    }

    private static string EpisodeTextOf(Episode ep)
    {
        if (ep == null) return null;
        if (ep.ParentIndexNumber is int s && ep.IndexNumber is int e) return "S" + s.ToString("00") + "E" + e.ToString("00");
        if (ep.IndexNumber is int only) return "E" + only.ToString("00");
        return null;
    }

    // ---------- stub (transactional: journal intent first, file swap second) ----------

    public (bool ok, string message) StubItem(string itemId)
    {
        var item = GetItemById(itemId);
        if (item == null) return (false, "Item not found: " + itemId);
        return StubItemCore(item);
    }

    /// <summary>Marker for "physically archived but persistence pending" outcomes: the file WAS
    /// replaced, so callers must report that honestly and NEVER claim the original was kept.</summary>
    public const string PersistPendingMarker = "File archived BUT registry commit failed";
    public static bool IsPersistPending(string message)
        => message != null && message.StartsWith(PersistPendingMarker, StringComparison.Ordinal);

    /// <summary>A4: honest refusal message - a registry that could not be READ (transient
    /// IO failure, nothing quarantined) must not be reported as corrupted: the operator's
    /// fix is a restart/retry, not restoring registry.json.</summary>
    private string RegistryBlockedMessage()
        => _registry.LoadFailed && !_registry.CorruptionDetected
            ? "Registry could not be read this run (file locked or volume offline) - entries unknown, operation refused; restart to retry"
            : "Registry is corrupted and quarantined - restore registry.json";

    /// <summary>The transactional core shared by every entry point (API, delete
    /// filter, auto-stub): validate, journal, stage, swap, commit - in that order.</summary>
    public (bool ok, string message) StubItemCore(BaseItem item)
    {
        if (_registry.DestructiveOpsBlocked) return (false, RegistryBlockedMessage() + " before any archive operation");
        // check the PERSISTENT lock live as well: an operator may have resolved it
        // (restored journal.json + Resolve) after this instance started
        if (_journalCorrupted || StubJournal.IsLockedOut(JournalPath())) return (false, "Journal is corrupted and quarantined - restore journal.json before any archive operation");
        var kind = KindOf(item);
        if (kind == null) return (false, "Not archivable (type/library policy): " + item.Name);
        var scope = ResolveScope(item);
        if (scope == ScopeVerdict.Unresolved) return (false, "Cannot verify library scope (library configuration unresolved) - archive refused, file untouched");
        if (scope == ScopeVerdict.OutOfScope) return (false, "Library is excluded or not covered (scope policy) - nothing touched; delete here stays a normal Jellyfin delete");
        var path = item.Path;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return (false, "No file at item path");
        if (IsExcluded(path)) return (false, "Path is excluded by configuration");
        var shared = CountItemsWithPath(path);
        if (shared < 0)
            return (false, "Cannot verify how many library items use this file - refusing (fail closed): " + Path.GetFileName(path));
        if (shared > 1)
            return (false, "File is shared by multiple library items - refusing to guess (" + Path.GetFileName(path) + ")");
        var ident = CaptureFileIdentity(path, 4096);
        if (ident == null) return (false, "Cannot read file identity for verification - refusing (fail closed)");
        var size = ident.Length;
        var insp = StubFormat.Inspect(path);
        if (insp.IsConfirmedStub) return (false, "Already stubbed");
        if (insp.Kind == StubFormat.Kind.Ambiguous)
            return (false, "File looks like a stub-sized file without a valid marker - review manually (not auto-deleting)");
        if (Cfg.RequireWatched && WatchState(item).who.Count == 0)
            return (false, "Not watched (RequireWatched is on)");
        if (IsPlaying(item))
            return (false, "Actively playing - try again after playback stops");

        var opId = Guid.NewGuid().ToString("N");
        var lockObj = StubRegistry.PathLock(path);
        lock (lockObj)
        {
            // re-validate under the lock: identity must still match (size/head/timestamps/fs id)
            if (!File.Exists(path)) return (false, "File vanished during validation");
            if (StubFormat.Inspect(path).IsConfirmedStub) return (false, "Already stubbed");
            if (!FileIdentityMatches(path, ident)) return (false, "File changed during validation - aborting");

            var staged = path + ".aod-" + opId + ".tmp";
            var epSnap = item as Episode;
            var entry = new StubEntry
            {
                ItemId = item.Id.ToString(),
                Title = item.Name,
                Path = path,
                Kind = kind,
                SeriesName = epSnap?.SeriesName,
                EpisodeText = EpisodeTextOf(epSnap),
                OriginalSize = size,
                OpId = opId,
                FormatVersion = StubFormat.CurrentVersion,
                State = "stubbing",
                StubbedAt = DateTime.UtcNow.ToString("o"),
                // Native-identity snapshot (archive fulfilment): captured ONCE here, from the
                // item's own scraped metadata + resolved library scope. Empty/absent = no
                // evidence = the record is never identity-matched (legacy entries included).
                IdentityProviderIds = SnapshotProviderIds(item.ProviderIds),
                IdentityLibraryRoot = LibraryRootOf(item),
                IdentitySeriesPuk = epSnap == null ? null : SeriesPukOf(epSnap),
                IdentitySeason = epSnap?.ParentIndexNumber,
                IdentityEpisode = epSnap?.IndexNumber,
                IdentityEpisodeEnd = epSnap?.IndexNumberEnd,
                IdentityEpisodeRangeCaptured = epSnap != null
            };
            var (who, lastWatched, lastActivity) = WatchState(item);
            entry.WatchedBy = string.Join(", ", who);
            entry.LastPlayed = (lastWatched ?? lastActivity)?.ToString("o");
            var jf = JournalPath();

            // 1. journal intent MUST persist before anything else
            if (!StubJournal.Upsert(jf, new JournalEntry { OpId = opId, Phase = JournalPhase.Preparing, Action = "stub", ItemId = entry.ItemId, Path = path, TempPath = staged, Kind = entry.Kind, CreatedAt = entry.StubbedAt }))
                return (false, "Journal could not be persisted - archive aborted, original file untouched");
            // capture displaced in-memory state so a failed pre-swap save can roll back fully
            var prevItem = _registry.FindByItem(entry.ItemId);
            StubEntry prevPathOther = _registry.FindDisplaced(entry.ItemId, path);
            _registry.Put(entry);
            if (!_registry.Save())
            {
                // rollback in-memory state to pre-Put (journal removed; original media untouched)
                RollbackDisplaced(entry, prevItem, prevPathOther);
                StubJournal.Remove(jf, opId);
                _log.LogError("Archive on Delete: registry save failed for {Path} - original file untouched", path);
                return (false, "Registry save failed - archive aborted, original file untouched");
            }

            // 2. prepare stub on the same volume, flush
            try
            {
                var marker = (Cfg.MarkerTemplate ?? "ARCHIVED-BY-JELLYFIN-ARCHIVE-ON-DELETE\n{title}\n{path}\n{size} bytes\n{watched}\n{date}")
                    .Replace("{title}", item.Name ?? "")
                    .Replace("{path}", path)
                    .Replace("{size}", size.ToString("N0"))
                    .Replace("{watched}", who.Count > 0 ? string.Join(", ", who) : "nobody")
                    .Replace("{watchedBy}", who.Count > 0 ? string.Join(", ", who) : "nobody")
                    .Replace("{original}", path)
                    .Replace("{originalSize}", size.ToString("N0"))
                    .Replace("{date}", DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
                File.WriteAllBytes(staged, StubFormat.Build(opId, marker, Math.Max(0, Cfg.StubSizeBytes)));
                using (var fs = new FileStream(staged, FileMode.Open, FileAccess.Write)) fs.Flush(true);
            }
            catch (Exception ex)
            {
                TryDelete(staged);
                StubJournal.Remove(jf, opId);
                RollbackDisplaced(entry, prevItem, prevPathOther);
                _registry.Save();
                return (false, "Could not prepare stub file - original untouched: " + ex.Message);
            }

            // 3. FINAL identity revalidation immediately before the swap - after
            //    journal persistence and placeholder preparation, under the lock.
            if (!FileIdentityMatches(path, ident))
            {
                TryDelete(staged);
                StubJournal.Remove(jf, opId);
                RollbackDisplaced(entry, prevItem, prevPathOther);
                _registry.Save();
                return (false, "File changed after placeholder preparation - swap aborted, original untouched");
            }

            // swap (atomic replace on same volume)
            try
            {
                File.Move(staged, path, true);
            }
            catch (Exception ex)
            {
                TryDelete(staged);
                StubJournal.Remove(jf, opId);
                RollbackDisplaced(entry, prevItem, prevPathOther);
                _registry.Save();
                return (false, "File swap failed - original untouched: " + ex.Message);
            }

            // 4. commit: registry first; journal record is retained until the
            //    commit succeeds so a crash in between stays recoverable.
            entry.State = "stubbed";
            _registry.Put(entry);
            if (!_registry.Save())
            {
                // The file IS already swapped - report that honestly. The retained
                // journal record lets startup recovery finish the registry update.
                _log.LogError("Archive on Delete: file for {Path} was replaced but the registry commit FAILED - journal retained for recovery", path);
                return (true, PersistPendingMarker + " - a recovery pass will reconcile this on restart");
            }
            // Everything after the swap is best effort: the file IS replaced from here on,
            // so a housekeeping failure must never turn into a false "original kept" report.
            try { StubJournal.Remove(jf, opId); }
            catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: journal cleanup failed after archiving {Path} - recovery will reconcile", path); }
            _log.LogInformation("Archive on Delete: archived {Kind} {Title} ({Bytes:N0} bytes freed)", kind, item.Name, size);
            // Provider identity FIRST: restoration needs the resolved link (Radarr/Sonarr
            // id or Seerr identity) recorded here. The description notice is FIXED text
            // and never queries providers, so the sync result cannot change it.
            try { SyncToProvider(entry, item); }
            catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: provider sync failed after archiving {Path} - archive itself succeeded", path); }
            // A normal archive persists markers and that persist fires ItemUpdated
            // natively. Only when NOTHING was persisted (idempotent re-archive, no
            // deferred retry) raise the native change ourselves, once - Jellyfin's
            // notifier batches/dedupes, so a second client-visible message for the
            // same window is impossible either way.
            var markersChanged = false;
            try { markersChanged = ApplyMarkers(item); }
            catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: marker refresh failed after archiving {Path} (cosmetic)", path); }
            if (!markersChanged)
            {
                var deferred = false;
                try { deferred = _registry.FindByItem(item.Id.ToString())?.ApplyPending == true; } catch { }
                if (!deferred) NotifyLibraryChanged(item);
            }
            try { ApplyBadgeGated(item); }
            catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: badge stamp failed after archiving {Path} (cosmetic)", path); }
            // An archived episode can COMPLETE its container (fully archived -> markers):
            // recompute the Series/Season ancestors. Cosmetic - never fails the archive.
            try { if (item is Episode or Video) RecomputeAncestors(item); }
            catch (Exception ex) { _log.LogDebug(ex, "Archive on Delete: container ancestor recompute after archiving {Path} skipped (cosmetic)", path); }
            return (true, "Archived (" + FormatBytes(size) + " freed) - item and history stay");
        }
    }
    public (bool ok, string message) UnstubItem(string itemId, bool remonitor = true)
    {
        if (_registry.DestructiveOpsBlocked) return (false, RegistryBlockedMessage() + " first");
        var entry = _registry.FindByItem(itemId);
        if (entry == null) return (false, "Not archived");
        var removedNow = false;
        var msg = "";
        if (entry.State == "stubbed")
        {
            // The Seerr restoration identity is persisted BEFORE the
            // placeholder is removed - a retry must still work after Jellyfin drops the
            // item. Write failure = fail closed: the stub stays.
            if (Cfg.SeerrEnabled && !PersistSeerrIdentity(entry))
                return (false, "Seerr restoration identity could not be persisted - stub stays archived (retry Unarchive; a Seerr re-request after the item drops would have nothing to re-request)");
            var (ok, m) = RemoveStubVerified(entry, "unstub", e =>
            {
                // Removing the placeholder is NOT restoration: the title now AWAITS the real file.
                e.State = "awaiting-restoration";
                _registry.Put(e);
            }, "Placeholder removed - title awaits restoration");
            if (!ok) return (false, m);
            removedNow = true;
            msg = m;
        }
        else if (entry.State == "awaiting-restoration")
        {
            // RETRY path (acquisition/provider side failed earlier, or nothing was
            // configured): re-running Unarchive is safe and idempotent - the placeholder
            // is already gone, so only the provider side is redone. A real file that
            // landed in the meantime is recognized immediately.
            // A file the probe cannot REACH is not "gone" - only
            // a confirmed absence clears the placeholder claim, and the restored-state
            // commit reloads registry state under the per-file lock.
            var rfs = ArchiveFileProbe.Probe(entry.Path);
            if (rfs == ArchiveFileState.Exists && IsDefinitelyReal(entry.Path))
            {
                var rlk = StubRegistry.PathLock(entry.Path);
                if (!System.Threading.Monitor.TryEnter(rlk))
                    return (false, "Real file detected but the path is being worked on - retry after the current operation finishes");
                try
                {
                    var live = _registry.FindByItem(entry.ItemId);
                    if (live == null) return (false, "Registry entry vanished - nothing changed");
                    if (live.State != "awaiting-restoration") return (false, "State changed meanwhile (" + live.State + ") - nothing changed");
                    _registry.Mutate(live.ItemId, x => x.State = "restored");
                    var savedNow = _registry.Save();
                    var (ritem, ritemFailed) = LookupItem(live.ItemId);
                    if (ritemFailed)
                    {
                        _registry.Mutate(live.ItemId, x => x.MarkersPending = true);
                        _registry.Save();
                    }
                    else if (ritem != null) StripMarkers(ritem);
                    else { _registry.Mutate(live.ItemId, x => { x.MarkersPending = false; x.ApplyPending = false; }); _registry.Save(); TryDeleteBadgeStash(live.ItemId); }
                    if (!savedNow) _log.LogWarning("Archive on Delete: registry save failed after restoring {ItemId} - a restart reconciles from the file evidence", live.ItemId);
                }
                finally { System.Threading.Monitor.Exit(rlk); }
                return (true, "Real file detected at the path - title is restored; markers cleared");
            }
            if (rfs == ArchiveFileState.Exists)
                return (false, "File at the recorded path is not a confirmed real file yet - retry NOT run; retry once the real file is back at " + entry.Path);
            if (rfs == ArchiveFileState.Uncertain)
                return (false, "Filesystem state at the recorded path is uncertain (storage inaccessible?) - retry NOT run; check the drive/network and try again");
            msg = "Retry: placeholder already removed - re-running the provider side";
        }
        else if (entry.State == "missing")
            return (false, "No file at the recorded path and no committed archive to remove - the placeholder is gone. Drop the real file back at " + entry.Path + " (detected when the library item still exists), or re-request the title (Reacquire)");
        else return (false, "Nothing to unarchive (state: " + entry.State + ")");
        var remNote = "";
        var providerFailed = false;
        var providerRan = false;
        // Stored numeric ids are NEVER trusted alone. The
        // provider match is verified LIVE against the recorded media identity before
        // anything is re-marked; a stale match is re-resolved by the conservative path
        // identity and ambiguous/unverifiable matches refuse to guess. The Seerr retry
        // selection uses the same verified view, so a stale Radarr record can no longer
        // mask a failed Seerr request.
        BaseItem opItem = null;
        var verifiedRadarr = (int?)null;
        var verifiedSonarr = (string)null;
        var verifiedShared = false;
        var wantProviders = (remonitor && Cfg.RemonitorOnUnstub) || (!removedNow && entry.Kind == "movie");
        if (wantProviders)
        {
            opItem = GetItemById(entry.ItemId);
            var vp = VerifyProviders(entry, opItem);
            verifiedRadarr = vp.RadarrId;
            verifiedSonarr = vp.SonarrCsv;
            verifiedShared = vp.SonarrShared;
            if (vp.Note.Length > 0) _log.LogInformation("Archive on Delete: {Title} provider identity: {Note}", entry.Title, vp.Note);
        }
        if (remonitor && Cfg.RemonitorOnUnstub)
        {
            // one wording for both providers: success note or honest FAILED note
            string ReMarkNote(string label, string err) => err == null
                ? "; " + label + " re-marked monitored" + (Cfg.TriggerSearchOnUnstub ? " + targeted search" : "")
                : "; " + label + " re-mark FAILED (" + err + ") - run Unarchive again to retry";
            if (verifiedRadarr != null)
            {
                providerRan = true;
                var remErr = UpdateRadarrMonitored(entry, true, verifiedRadarr, Cfg.TriggerSearchOnUnstub);
                remNote = ReMarkNote("Radarr", remErr);
                if (remErr != null) providerFailed = true;
            }
            if (verifiedShared) remNote += "; Sonarr skipped (shared multi-episode file)";
            else if (verifiedSonarr != null)
            {
                providerRan = true;
                var serr = UpdateSonarrMonitored(entry, true, verifiedSonarr, Cfg.TriggerSearchOnUnstub);
                remNote += ReMarkNote("Sonarr", serr);
                if (serr != null) providerFailed = true;
            }
        }
        // Seerr fallback retry: play-to-restore
        // may have removed the placeholder and then FAILED the Seerr request. Retrying
        // Unarchive re-runs exactly that request whenever NO direct provider is verified for
        // the title (movies: no verified Radarr; episodes: no verified Sonarr match - shared
        // files stay manual) - a stale Radarr/Sonarr record no longer counts as "owned", it
        // must verify live. Dedupe is season-level for episodes. A re-request that did not go
        // through is reported as failed - never as success.
        var seerrNote = "";
        var seerrEligible = entry.Kind == "movie"
            ? verifiedRadarr == null && verifiedSonarr == null
            : entry.Kind == "episode" && !entry.SonarrSharedFile && verifiedSonarr == null;
        if (!removedNow && seerrEligible)
        {
            providerRan = true;
            // episode retries skip VerifyProviders when
            // re-monitor is off, leaving opItem null - but the Seerr TMDB/season identity
            // walks up from the EPISODE itself, so resolve it here instead of failing
            // every retry with "no TMDB id".
            opItem ??= GetItemById(entry.ItemId);
            var (sok, smsg) = RequestSeerrMedia(entry, opItem);
            if (sok) seerrNote = "; Seerr " + smsg;
            else return (false, msg + " - Seerr re-request FAILED (" + smsg + ") - run Unarchive again to retry");
        }
        // Markers deliberately STAY: removing the placeholder is not restoration -
        // the title still awaits its real file, and reconciliation clears the
        // markers the moment a verified real file is back at the path.
        if (providerFailed && !removedNow) return (false, msg + remNote);
        if (!removedNow && !providerRan)
            return (false, "Retry: placeholder already removed, but no restoration provider is configured for this title - drop the real file back at " + entry.Path);
        return (true, msg + ". Drop the real file back at " + entry.Path + "; [Archived] markers stay until the real file is back" + remNote + seerrNote);
    }

    public (bool ok, string message) Reacquire(string itemId)
    {
        var entry = _registry.FindByItem(itemId);
        if (entry == null) return (false, "No registry entry for that item");
        // "deleted" (tombstoned) AND "missing" (Reconcile's verdict for a CONFIRMED
        // absence of the file) are both re-requestable: no file exists either way, so a
        // provider re-request risks nothing.
        if (entry.State != "deleted" && entry.State != "missing") return (false, entry.State == "stubbed" ? "Still archived - use Unstub instead" : "Entry is neither archived nor removed (state: " + entry.State + ")");
        // Provider acceptance FIRST: never report success the provider did not accept,
        // and never claim automation where there is none. State changes only after acceptance.
        var isMovie = entry.Kind == "movie";
        var hasSonarr = !string.IsNullOrEmpty(entry.SonarrEpisodeIds) && !entry.SonarrSharedFile;
        // The direct provider decides first (Stored ids are never trusted alone;
        // when it CANNOT act, the agreed Seerr fallback - extended to tombstones in round
        // 4 - is offered before we give up. The original failure message
        // stands whenever Seerr cannot act either; the state stays untouched.
        string directFail = null;
        if (!isMovie && !hasSonarr)
            directFail = "No restoration provider for " + entry.Kind + " titles yet (automation pending) - drop the real file back at " + entry.Path;
        else if (isMovie && !TryRadarrConfig(out _, out _))
            directFail = "No restoration provider configured - drop the real file back at " + entry.Path;
        else if (!isMovie && !TrySonarrConfig(out _, out _))
            directFail = "No restoration provider configured - drop the real file back at " + entry.Path;
        else
        {
            // The match is verified LIVE (stored ids alone are
            // never trusted) BEFORE anything is re-marked; an unreachable provider is
            // reported as such, never as "accepted".
            var vp = VerifyProviders(entry, GetItemById(entry.ItemId));
            if (isMovie && vp.RadarrId == null)
            {
                var why = vp.Unreachable
                    ? "Radarr unreachable or the movie is gone"
                    : (vp.Note.Length > 0 ? vp.Note : "no verified Radarr match for the recorded path");
                directFail = "Re-request NOT accepted (" + why + ") - state unchanged; retry, or restore manually at " + entry.Path;
            }
            else if (!isMovie && vp.SonarrShared)
                directFail = "No restoration provider for episode titles yet (shared multi-episode file - manual restore stays) - drop the real file back at " + entry.Path;
            else if (!isMovie && vp.SonarrCsv == null)
            {
                var why2 = vp.Unreachable
                    ? "Sonarr unreachable or the episode is gone"
                    : (vp.Note.Length > 0 ? vp.Note : "no verified Sonarr match for the recorded file");
                directFail = "Re-request NOT accepted (" + why2 + ") - state unchanged; retry, or restore manually at " + entry.Path;
            }
            else
            {
                var err = isMovie
                    ? UpdateRadarrMonitored(entry, true, vp.RadarrId, Cfg.TriggerSearchOnReacquire)
                    : UpdateSonarrMonitored(entry, true, vp.SonarrCsv, Cfg.TriggerSearchOnReacquire);
                if (err != null)
                    directFail = "Re-request NOT accepted (" + err + ") - state unchanged; retry, or restore manually at " + entry.Path;
                else
                {
                    // No marker stripping here either: the provider ACCEPTED the re-request, but
                    // no real file exists yet. Reconciliation strips when the file verifiably lands.
                    // The commit reloads registry state under the per-file lock.
                    var clk = StubRegistry.PathLock(entry.Path);
                    lock (clk)
                    {
                        var live = _registry.FindByItem(entry.ItemId);
                        if (live == null) return (false, "Registry entry vanished - the re-request stands in the provider; registry state unknown");
                        if (live.State != "deleted" && live.State != "missing") return (false, "State changed meanwhile (" + live.State + ") - re-request not committed");
                        live.State = "re-requested";
                        live.DeletedAt = null;
                        _registry.Put(live);
                        if (!_registry.Save())
                            return (true, "Provider accepted, BUT the registry save failed - the re-request stands in the provider; a restart will reconcile state");
                    }
                    return (true, "Re-requested and accepted by the provider" + (Cfg.TriggerSearchOnReacquire ? " (search triggered)" : " (re-marked monitored, search not triggered)"));
                }
            }
        }
        var (sok, smsg) = TrySeerrReacquire(entry);
        if (sok) return (true, smsg);
        return (false, directFail);
    }

    /// <summary>Seerr re-request for a tombstoned title - the agreed
    ///  fallback (movies title-level; episodes the SPECIFIC season, whole-season
    /// re-acquisition always stated), gated by the SAME verification play-to-restore uses
    /// (identity + requestability + season dedupe + fresh shared verdict), then the
    /// identical commit (deleted -> re-requested under the per-file lock, honest save
    /// reporting). (ok, message): false = Seerr could not act - the caller keeps its
    /// direct-provider failure message and the state stays deleted.</summary>
    private (bool ok, string msg) TrySeerrReacquire(StubEntry entry)
    {
        if (SeerrClientForOps() == null) return (false, "Seerr fallback unavailable");
        var item = GetItemById(entry.ItemId); // may be gone - the persisted identity then stands
        var (sev, sevReason) = VerifySeerrPlaybackRestore(entry, item);
        if (!sev) return (false, sevReason);
        var (ok2, msg2) = RequestSeerrMedia(entry, item);
        if (!ok2) return (false, msg2);
        var clk = StubRegistry.PathLock(entry.Path);
        lock (clk)
        {
            var live = _registry.FindByItem(entry.ItemId);
            if (live == null) return (true, "Seerr accepted, BUT the registry entry vanished - the re-request stands in Seerr; registry state unknown");
            if (live.State != "deleted" && live.State != "missing") return (true, "State changed meanwhile (" + live.State + ") - re-request not committed");
            live.State = "re-requested";
            live.DeletedAt = null;
            _registry.Put(live);
            if (!_registry.Save())
                return (true, "Seerr accepted, BUT the registry save failed - the re-request stands in Seerr; a restart will reconcile state");
        }
        return (true, entry.Kind == "episode"
            ? "Re-requested and accepted by Seerr - Seerr re-acquires the WHOLE season, not one episode: " + msg2
            : "Re-requested and accepted by Seerr: " + msg2);
    }

    // ---------- play-to-restore (opt-in; Cfg.RestoreOnPlayback, OFF by default) ----------

    /// <summary>ISessionManager.PlaybackStart hook. Fires for every playback start on the
    /// server; gated by Cfg.RestoreOnPlayback and NEVER on the playback path: the actual
    /// work runs on the thread pool and every exception is swallowed here, so playback
    /// behaviour is identical with the feature on or off.</summary>
    // 13 types the event EventHandler<PlaybackProgressEventArgs> (instances are
    // PlaybackStartEventArgs, which derives from it); only base members are used.
    private void OnPlaybackStart(object sender, PlaybackProgressEventArgs e)
    {
        try
        {
            if (!Cfg.RestoreOnPlayback) return;
            var item = e?.Item;
            if (item == null) return;
            var session = e.Session;
            // User access: act only on an attributable, authenticated playback session.
            if (session == null || session.UserId == Guid.Empty)
            {
                _log.LogDebug("Archive on Delete: playback start for '{Item}' without a resolvable session user - play-to-restore skipped", item.Name);
                return;
            }
            var itemId = item.Id.ToString();
            // Duplicate guard: a second play attempt while one request is running does nothing.
            if (!_playbackRestoreInFlight.TryAdd(itemId, 0)) return;
            Task.Run(() =>
            {
                try
                {
                    var (ok, msg) = RequestRestorationOnPlayback(item, session.UserId);
                    if (ok) _log.LogInformation("Archive on Delete: play-to-restore requested for '{Title}' by {User}: {Msg}", item.Name, session.UserName ?? session.UserId.ToString(), msg);
                    else if ((msg ?? "").StartsWith("PARTIAL", StringComparison.Ordinal)) _log.LogWarning("Archive on Delete: play-to-restore PARTIAL for '{Title}' by {User}: {Msg}", item.Name, session.UserName ?? session.UserId.ToString(), msg);
                    else _log.LogDebug("Archive on Delete: play-to-restore not requested for '{Title}': {Msg}", item.Name, msg);
                }
                catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: play-to-restore failed for {ItemId} - playback unaffected", item.Id); }
                finally { _playbackRestoreInFlight.TryRemove(itemId, out _); }
            });
        }
        catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: PlaybackStart hook error - playback unaffected"); }
    }

    /// <summary>Play-to-restore core (synchronous; the event handler runs it off the playback
    /// path). Acts ONLY on verified archives whose provider match is confirmed live:
    /// stubbed -> remove the verified placeholder + re-mark/targeted search per configuration
    /// (the normal unarchive workflow); deleted (tombstone) -> Reacquire. Everything else -
    /// unmanaged videos, unmatched titles, outstanding requests, provider failures - leaves
    /// item, stub and history exactly as they are. Never throws.</summary>
    public (bool ok, string message) RequestRestorationOnPlayback(BaseItem item, Guid userId)
    {
        if (item == null) return (false, "no item");
        if (!Cfg.RestoreOnPlayback) return (false, "play-to-restore is disabled");
        var user = FindUser(userId);
        if (user == null) return (false, "session user not resolvable - nothing touched");
        if (_registry.DestructiveOpsBlocked) return (false, RegistryBlockedMessage() + "; nothing touched");
        var entry = _registry.FindByItem(item.Id.ToString());
        if (entry == null) return (false, "not an archived title - untouched");
        // Native Jellyfin authorization: the same user-scoped item lookup the API layer
        // uses (LibraryController pattern) - null means this user cannot access the item
        // at all. Fail closed: never act on a title the playing user cannot see.
        if (FindItemUserScoped(item.Id, user) == null) return (false, "session user has no access to this item - nothing touched");
        switch (entry.State)
        {
            case "stubbed":
            {
                // A real file already back at the path is a verified restoration by the
                // FILE itself (the same evidence reconciliation uses - no provider
                // interaction): restore, never fire a redundant provider request.
                // Unreachable storage is not "no file", and the
                // commit reloads registry state under the per-file lock (busy -> defer,
                // never race an active operation on the same file).
                var pfs = ArchiveFileProbe.Probe(entry.Path);
                if (pfs == ArchiveFileState.Exists && IsDefinitelyReal(entry.Path))
                {
                    var plk = StubRegistry.PathLock(entry.Path);
                    if (!System.Threading.Monitor.TryEnter(plk))
                        return (false, "file at the path is being worked on - play-to-restore deferred, playback unaffected");
                    var committed = false;
                    try
                    {
                        var live = _registry.FindByItem(entry.ItemId);
                        if (live != null && live.State == "stubbed")
                        {
                            _registry.Mutate(live.ItemId, x => x.State = "restored");
                            // same honesty as the Unarchive retry branch - a
                            // deferred persist is logged (the file evidence stands either way).
                            if (!_registry.Save()) _log.LogWarning("Archive on Delete: registry save failed after play-to-restore of {ItemId} - a restart reconciles from the file evidence", entry.ItemId);
                            StripMarkers(item);
                            committed = true;
                        }
                    }
                    finally { System.Threading.Monitor.Exit(plk); }
                    // Only claim success when the commit actually ran -
                    // a vanished/changed entry leaves everything alone and says so.
                    return committed
                        ? (true, "real file already at the path - title restored, markers cleared")
                        : (false, "state changed meanwhile (or the entry vanished) - play-to-restore left it alone");
                }
                if (pfs == ArchiveFileState.Uncertain)
                    return (false, "filesystem state at the recorded path is uncertain (storage inaccessible?) - nothing touched");
                // Configuration first: if unarchiving cannot re-mark the provider, NO
                // automatic reacquisition will ever happen - removing the placeholder
                // would strand the title with nothing to bring the file back. Stub stays.
                if (!Cfg.RemonitorOnUnstub)
                    return (false, "configuration prevents automatic reacquisition (re-monitor on unarchive is off) - stub stays archived; use Unarchive or enable the option");
                // A provider must be configured AND the media identity verified live
                // BEFORE the stub is touched - never remove a stub merely because a
                // provider is configured or a stored numeric id merely still exists.
                var (verified, reason) = VerifyPlaybackProvider(entry, item);
                if (!verified)
                {
                    // Optional Seerr path (Movies;  TV + anime seasons: direct
                    // providers win whenever they are configured AND matched - Seerr is consulted
                    // only when they cannot restore (not configured, or no verified match). Movies
                    // are requested title-level; episodes the SPECIFIC season containing them
                    // (Seerr then re-acquires the WHOLE season, not one episode). The placeholder
                    // is removed ONLY after Seerr confirms it could act on the title/season;
                    // otherwise the stub stays untouched.
                    var (sev, seerrReason) = VerifySeerrPlaybackRestore(entry, item);
                    if (!sev) return (false, reason + " | Seerr: " + seerrReason);
                    var resS = UnstubItem(entry.ItemId, false);
                    if (!resS.ok) return resS;
                    var (sok, smsg) = RequestSeerrMedia(entry, item);
                    if (!sok) return (false, "PARTIAL: placeholder removed but the Seerr request failed - " + smsg + " - retry Unarchive or request the title in Seerr");
                    return (true, resS.message + "; Seerr request " + smsg);
                }
                var res = UnstubItem(entry.ItemId, Cfg.RemonitorOnUnstub);
                // Honest reporting: UnstubItem may have removed the placeholder and
                // STILL failed on the provider side - that is a partial failure and
                // must never be reported as a successful restoration request.
                if (res.ok && (res.message ?? "").Contains("FAILED"))
                    return (false, "PARTIAL: placeholder removed but the provider side failed - " + res.message + " - run Unarchive again to retry");
                return res;
            }
            case "deleted":
                return Reacquire(entry.ItemId);
            default:
                // awaiting-restoration / re-requested / restored / stubbing / missing: a request
                // is already outstanding (or nothing to restore) - never double-request from play.
                return (false, "state " + entry.State + " - no new request (retry from the dashboard if needed)");
        }
    }

    // ---------- live provider identity ----------

    /// <summary>Parse a comma-delimited id list (unparseable/zero entries dropped).</summary>
    private static List<int> ParseIdCsv(string csv) =>
        (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => int.TryParse(x, out var v) ? v : 0).Where(v => v != 0).ToList();

    /// <summary>Radarr identity: the movie must still BE the recorded file - exact
    /// movieFile path, or the recorded folder while the movie's own file is not sitting
    /// elsewhere in it. A moved/renamed/replaced movie under a recycled id fails.</summary>
    private static bool RadarrIdentityOk(JObject movie, StubEntry entry)
    {
        var target = NormalizePath(entry.Path);
        var folder = NormalizePath(Path.GetDirectoryName(entry.Path) ?? "");
        var fp = movie["movieFile"]?["path"]?.Value<string>();
        var mp = movie["path"]?.Value<string>();
        if (fp != null && NormalizePath(fp) == target) return true;
        if (mp != null && NormalizePath(mp).TrimEnd('/') == folder.TrimEnd('/'))
            return fp == null || NormalizePath(fp) == target;
        return false;
    }

    /// <summary>Sonarr identity for ONE stored episode id: the EXACT episode, never series
    /// membership alone. The resource must belong to the recorded series (id or path
    /// boundary); season/episode numbers disprove a match only when the provider states
    /// them; the episode FILE the provider knows must BE the recorded path (a file moved
    /// away under the same episode id is stale); when the provider holds NO file record
    /// the STABLE identity decides (series + episode numbers) so restoration stays
    /// possible. Unreachable/unverifiable = false.</summary>
    private bool SonarrEpisodeIdentityOk(string surl, string skey, int epId, StubEntry entry, BaseItem item)
    {
        try
        {
            var ep = JObject.Parse(GetJson(surl + "/api/v3/episode/" + epId, skey));
            var epSeriesId = ep["series"]?["id"]?.Value<int>();
            var sp = ep["series"]?["path"]?.Value<string>();
            var efolder = NormalizePath(Path.GetDirectoryName(entry.Path) ?? "");
            var spNorm = sp == null ? "" : NormalizePath(sp);
            var seriesOk = (epSeriesId.HasValue && entry.SonarrSeriesId == epSeriesId.Value)
                || (spNorm.Length > 0 && (string.Equals(spNorm, efolder, StubRegistry.PathCmp) || efolder.StartsWith(spNorm + "/", StubRegistry.PathCmp)));
            if (!seriesOk) return false;
            if (item is Episode iep)
            {
                var sn = ep["seasonNumber"];
                var en = ep["episodeNumber"];
                if (sn != null && sn.Value<int>() != (iep.ParentIndexNumber ?? int.MinValue)) return false;
                if (en != null && en.Value<int>() != (iep.IndexNumber ?? int.MinValue)) return false;
            }
            else
            {
                // The Jellyfin item is GONE - the RECORDED identity
                // stands in for it: the numbers recorded at archive time (SxxEyy) must
                // match whatever the provider states. No recorded numbers = the exact
                // episode is unverifiable: fail closed (series membership alone never
                // pins an exact episode).
                var (rs, re) = RecordedEpisodeNumbers(entry);
                if (rs == null || re == null) return false;
                var rsTok = ep["seasonNumber"];
                var reTok = ep["episodeNumber"];
                if (rsTok != null && rsTok.Value<int>() != rs.Value) return false;
                if (reTok != null && reTok.Value<int>() != re.Value) return false;
            }
            var fid = ep["episodeFileId"]?.Value<int>();
            if (fid == 0) fid = null;
            if (fid == null) fid = ep["episodeFile"]?["id"]?.Value<int>();
            var fpath = ep["episodeFile"]?["path"]?.Value<string>();
            if (fpath == null && fid != null)
                fpath = JObject.Parse(GetJson(surl + "/api/v3/episodefile/" + fid, skey))["path"]?.Value<string>();
            if (fid == null && fpath == null)
            {
                // Sonarr may DROP the episode-file record
                // (file removed on its side, upgrade in flight) - restoration must stay
                // possible. Without a file record the STABLE identity decides: the series
                // match above + the season/episode numbers when the provider states them
                // (checked above) pin the EXACT episode. The numeric id alone - or series
                // membership alone - is never enough. a GONE Jellyfin
                // item no longer blocks this - the numbers recorded at archive time (and
                // the recorded series boundary) pin the exact episode instead; an entry
                // with no parseable numbers fails closed above.
                return true;
            }
            return fpath != null && string.Equals(NormalizePath(fpath), NormalizePath(entry.Path), StubRegistry.PathCmp);
        }
        catch { return false; }
    }

    /// <summary>Record a freshly re-acquired provider match on the LIVE registry entry and
    /// persist (Mutate reloads under the lock - never a stale pre-lock copy). The save
    /// result is intentionally unchecked here, as it always was: the in-memory registry is
    /// authoritative for the current operation.</summary>
    private void RecordProviderMatch(string itemId, Action<StubEntry> change)
    {
        _registry.Mutate(itemId, change);
        _registry.Save();
    }

    /// <summary>Verified provider selection: ONE view for Unarchive, Reacquire,
    /// play-to-restore and their retries. Stored numeric ids are never trusted alone:
    /// Radarr re-checks the movie against the recorded file (stale -> re-resolve by the
    /// conservative path identity, ambiguity -> none); Sonarr re-checks EVERY stored
    /// episode as the EXACT episode of the recorded file (stale -> re-resolve). Shared
    /// files are flagged, never re-marked.</summary>
    private (int? RadarrId, string SonarrCsv, bool SonarrShared, string Note, bool Unreachable) VerifyProviders(StubEntry entry, BaseItem item)
    {
        var radarr = (int?)null; var sonarr = (string)null; var shared = false; var note = "";
        var unreachable = false;
        if (entry.Kind == "movie" && TryRadarrConfig(out var rurl, out var rkey))
        {
            var id = entry.RadarrMovieId;
            if (id != null)
            {
                JObject movie = null;
                try { movie = JObject.Parse(GetJson(rurl + "/api/v3/movie/" + id, rkey)); }
                catch { note = "Radarr movie " + id + " unreachable or gone"; unreachable = true; }
                if (movie == null) id = null; // unreachable: fail closed - never act on the stored id alone
                else if (!RadarrIdentityOk(movie, entry)) { note = "stored Radarr id " + id + " no longer matches the recorded file (stale)"; id = null; }
            }
            // An unreachable provider fails closed - never re-resolve
            // behind a failing provider and never act on the stored id alone.
            if (id == null && !unreachable)
            {
                // Re-resolve through the SAME listing match as at archive time: a
                // folder candidate only counts when the movie holds no competing
                // file record (ambiguity refuses - the identity rules never relax).
                id = FindRadarrMovieId(entry);
                if (id != null) RecordProviderMatch(entry.ItemId, x => x.RadarrMovieId = id);
            }
            radarr = id;
        }
        else if (entry.Kind == "episode" && TrySonarrConfig(out var surl, out var skey))
        {
            if (entry.SonarrSharedFile) shared = true;
            else
            {
                var ids = ParseIdCsv(entry.SonarrEpisodeIds);
                if (ids.Count > 0 && ids.All(x => SonarrEpisodeIdentityOk(surl, skey, x, entry, item)))
                    sonarr = entry.SonarrEpisodeIds;
                else
                {
                    if (ids.Count > 0) note = "stored Sonarr episode ids no longer matches the recorded series/file (stale)";
                    var (sid, eids, sh, _) = FindSonarrEpisodes(entry, item);
                    // Persist through Mutate (reloads under the registry
                    // lock) - never write a stale pre-lock entry copy back over live state.
                    if (sh)
                    {
                        shared = true;
                        if (!entry.SonarrSharedFile) RecordProviderMatch(entry.ItemId, x => x.SonarrSharedFile = true);
                    }
                    else if (eids != null && eids.Count > 0)
                    {
                        sonarr = string.Join(",", eids);
                        var csv = sonarr; var seriesId = sid;
                        RecordProviderMatch(entry.ItemId, x => { x.SonarrSeriesId = seriesId; x.SonarrEpisodeIds = csv; x.SonarrSharedFile = false; });
                    }
                    else if (sid != null && entry.SonarrSeriesId == null) RecordProviderMatch(entry.ItemId, x => x.SonarrSeriesId = sid);
                }
            }
        }
        return (radarr, sonarr, shared, note, unreachable);
    }

    /// <summary>Play-to-restore gate: the provider must be configured and the match VERIFIED
    /// live through the SAME VerifyProviders view Unarchive/Reacquire use: stored
    /// ids are never trusted alone, Sonarr verifies the EXACT episode file, ambiguity and
    /// stale matches refuse). Returns (verified, reason).</summary>
    private (bool verified, string reason) VerifyPlaybackProvider(StubEntry entry, BaseItem item)
    {
        if (entry.Kind == "movie")
        {
            if (!TryRadarrConfig(out _, out _)) return (false, "no Radarr configured - stub stays archived");
            var (radarr, _, _, note, _) = VerifyProviders(entry, item);
            if (radarr == null)
                return (false, (note.Length > 0 ? note + " - " : "") + "no verified Radarr match for the recorded path - stub stays archived");
            return (true, "Radarr match verified");
        }
        if (entry.Kind == "episode")
        {
            if (!TrySonarrConfig(out _, out _)) return (false, "no Sonarr configured - stub stays archived");
            var (_, sonarr, shared, note2, _) = VerifyProviders(entry, item);
            if (shared) return (false, "shared multi-episode file - never auto-restored; manual restore stays");
            if (sonarr == null)
                return (false, (note2.Length > 0 ? note2 + " - " : "") + "no verified Sonarr match for the recorded path - stub stays archived");
            return (true, "Sonarr match verified");
        }
        return (false, "kind '" + entry.Kind + "' has no restoration provider - untouched");
    }

    /// <summary>Shared verified placeholder removal (Unstub + Purge): under the path
    /// lock, RELOAD the registry state, require a confirmed placeholder with a matching
    /// operation id, delete with surfaced errors, commit the new state, and report
    /// persistence failures honestly.</summary>
    private (bool ok, string message) RemoveStubVerified(StubEntry recorded, string action, Action<StubEntry> commit, string successMessage)
    {
        var lockObj = StubRegistry.PathLock(recorded.Path);
        lock (lockObj)
        {
            var entry = _registry.FindByItem(recorded.ItemId); // reload under the lock - the pre-lock probe may be stale
            if (entry == null) return (false, "Registry entry vanished - nothing removed");
            if (entry.State != "stubbed") return (false, "Not archived (state: " + entry.State + ") - nothing removed");
            if (!File.Exists(entry.Path)) return (false, "No file at recorded path - nothing removed");
            // Ownership verdict shared with the repair evidence gate: legacy compatibility
            // and modern op-id strictness preserved; action-time revalidation happens here
            // (the journal-recovery sites keep their own stricter rules). The two distinct
            // rejection messages are preserved verbatim per failure kind.
            var insp = StubFormat.Inspect(entry.Path);
            if (!StubOwnershipVerdict(insp, entry.OpId))
                return (false, insp.IsConfirmedStub
                    ? "Placeholder header does not match the registry record - file may have been replaced or damaged, refusing"
                    : "File at recorded path is not a confirmed placeholder - refusing to delete it (it may have been restored)");
            if (IsExcluded(entry.Path)) return (false, "Path is excluded by configuration");
            try { File.Delete(entry.Path); }
            catch (Exception ex)
            {
                _log.LogError(ex, "Archive on Delete: {Action} removal failed for {Path} - state unchanged", action, entry.Path);
                return (false, "Could not remove placeholder (file locked?): " + ex.Message);
            }
            commit(entry);
            if (!_registry.Save())
            {
                _log.LogError("Archive on Delete: registry save FAILED after {Action} of {Path} - file state changed but registry did not persist", action, entry.Path);
                return (false, successMessage + " - BUT the registry save failed; a restart will reconcile the file/registry mismatch");
            }
            // Purge and unstub leave the item's metadata untouched by design, so no
            // persist - and no ItemUpdated - fires for them. Push the verified state
            // change through the native pipeline so connected clients hear about it.
            // Best effort; never turns a completed operation into a failure.
            try
            {
                if (Guid.TryParse(recorded.ItemId, out var notifyId)) NotifyLibraryChanged(_library.GetItemById(notifyId));
            }
            catch (Exception ex) { _log.LogDebug(ex, "Archive on Delete: library-change notification failed after {Action} of {Path}", action, entry.Path); }
            _log.LogInformation("Archive on Delete: {Action} of '{Title}' completed", action, entry.Title);
            return (true, successMessage);
        }
    }

    // ---------- startup reconciliation ----------

    public void Reconcile()
    {
        // A quarantined registry runs EMPTY: reconciling over it would Save an empty
        // registry.json (which ResolveCorruption would then accept as "restored" - history
        // silently lost) and would consume the journal records (the only recovery
        // evidence). Reconciliation is meaningless without registry state - wait for
        // the operator. Archive/purge/unstub refuse on CorruptionDetected themselves,
        // and the journal lockout is checked live at every mutation.
        if (_registry.DestructiveOpsBlocked)
        {
            _log.LogWarning("Archive on Delete: {0} - reconciliation skipped", RegistryBlockedMessage());
            return;
        }
        var jf = JournalPath();
        var journal = StubJournal.Load(jf, out var journalCorrupted);
        // the lockout marker persists across restarts: quarantine is not self-healing
        _journalCorrupted = journalCorrupted || StubJournal.IsLockedOut(jf);
        if (journalCorrupted) _log.LogError("Archive on Delete: journal.json corrupted and quarantined - crash recovery skipped; archive refused until an operator restores it");
        var changed = false;
        var resolvedOpIds = new List<string>();
        var restoredItemIds = new List<string>();

        // 1. crash recovery for unfinished operations
        foreach (var j in journal)
        {
            // Share the per-file lock with active stub/unstub operations: crash recovery
            // must never race a live archive of the same file. A busy file is deferred
            // (journal record kept) instead of interfering.
            var lk = StubRegistry.PathLock(j.Path);
            if (!System.Threading.Monitor.TryEnter(lk))
            {
                _log.LogWarning("Archive on Delete: crash recovery for op {Op} deferred - {Path} is being worked on", j.OpId, j.Path);
                continue;
            }
            try
            {
                // Reload journal AND registry state AFTER the lock -
                // a concurrent op may have resolved this record (or moved the item on)
                // while we waited; never act through the stale snapshot.
                var fresh = StubJournal.Load(jf, out _);
                var fj = fresh.FirstOrDefault(x => x.OpId == j.OpId);
                if (fj == null) continue; // resolved concurrently - leave it alone
                var regEntry = _registry.FindByItem(fj.ItemId);
                // A newer op owns this item - leave the record alone. Known limitation
                // (audit A1-D1, deferred by decision): while the newer entry persists the
                // record can never match file evidence again and is deferred on every
                // startup (journal growth + one log line; no media/state impact). Journal
                // garbage collection is out of scope for this release.
                if (regEntry != null && regEntry.OpId != fj.OpId) continue;

                var pfs = ArchiveFileProbe.Probe(fj.Path);
                var insp = pfs == ArchiveFileState.Exists ? StubFormat.Inspect(fj.Path) : null;
                if (pfs == ArchiveFileState.Exists && insp != null && insp.Kind == StubFormat.Kind.Confirmed && string.Equals(insp.OpId, fj.OpId, StringComparison.Ordinal))
                {
                    // swap DID happen (crash between move and journal cleanup) - finish the commit
                    if (regEntry == null)
                    {
                        _registry.Put(new StubEntry
                        {
                            ItemId = fj.ItemId,
                            Path = fj.Path,
                            OpId = fj.OpId,
                            State = "stubbed",
                            StubbedAt = fj.CreatedAt,
                            Kind = string.IsNullOrEmpty(fj.Kind) ? "movie" : fj.Kind, // legacy journal records predate Kind
                            Title = fj.Path == null ? null : System.IO.Path.GetFileNameWithoutExtension(fj.Path)
                        });
                        changed = true;
                        _log.LogWarning("Archive on Delete: crash recovery rebuilt missing registry entry for op {Op} from journal evidence", fj.OpId);
                    }
                    else
                    {
                        _registry.Mutate(fj.ItemId, e => { if (e.OpId == fj.OpId) e.State = "stubbed"; });
                    }
                    resolvedOpIds.Add(fj.OpId);
                }
                else if (pfs == ArchiveFileState.VerifiedMissing
                    || (pfs == ArchiveFileState.Exists && insp != null && insp.Kind == StubFormat.Kind.NotStub))
                {
                    // original (or some real non-stub file) still in place, or the path
                    // VERIFIABLY empty (swap never landed / stub removed since): abort
                    // cleanly. A CONCLUSIVE absence must never defer: branch 2 keeps a
                    // stubbing entry while the journal references its OpId, so deferring
                    // it dead-ends the pair (the item refuses every operation until the
                    // registry is hand-edited). Only genuinely inconclusive evidence
                    // (uncertain storage, ambiguous format, foreign stub) defers.
                    // Only remove the staged temp when it verifiably is OUR stub for THIS operation.
                    if (!string.IsNullOrEmpty(fj.TempPath) && File.Exists(fj.TempPath) && fj.TempPath.Contains(fj.OpId))
                    {
                        var t = StubFormat.Inspect(fj.TempPath);
                        if (t.IsConfirmedStub && string.Equals(t.OpId, fj.OpId, StringComparison.Ordinal))
                        {
                            TryDelete(fj.TempPath);
                        }
                        else
                        {
                            _log.LogWarning("Archive on Delete: staged temp {Temp} does not match op {Op} - left in place for manual review", fj.TempPath, fj.OpId);
                            continue; // keep the journal record; do not resolve
                        }
                    }
                    if (regEntry != null && regEntry.State == "stubbing" && regEntry.OpId == fj.OpId)
                    {
                        _registry.RemoveForPath(fj.Path);
                        _log.LogWarning("Archive on Delete: recovered interrupted archive of {Path} - original preserved", fj.Path);
                    }
                    resolvedOpIds.Add(fj.OpId);
                }
                else
                {
                    // Uncertain/inaccessible/ambiguous/different-stub/missing-unproven: keep evidence and retry.
                    _log.LogWarning("Archive on Delete: crash recovery for op {Op} deferred - file evidence inconclusive (probe={Probe}, kind={Kind})", fj.OpId, pfs, insp?.Kind.ToString() ?? "none");
                    continue;
                }
                changed = true;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Archive on Delete: journal recovery for op {Op} deferred to next startup", j.OpId);
            }
            finally { System.Threading.Monitor.Exit(lk); }
        }

        // 2. registry vs filesystem
        foreach (var e in _registry.Snapshot())
        {
            // same per-file lock: registry-vs-filesystem healing must not interleave
            // with an active operation on the file either
            var lk = StubRegistry.PathLock(e.Path);
            if (!System.Threading.Monitor.TryEnter(lk)) continue;
            try
            {
            // RELOAD the entry under the lock - the snapshot may be
            // stale (a concurrent op completed or removed it while we waited). Never
            // mutate current entries through a stale snapshot.
            var live = _registry.FindByItem(e.ItemId);
            if (live == null) continue;
            if (live.State == "stubbing")
            {
                // orphan stubbing entry with no journal record: drop it (the file
                // was never swapped - journaled ones are handled by branch 1). The
                // journal is re-read under the lock too - never through the stale list.
                if (!_journalCorrupted && !StubJournal.Load(jf).Any(x => x.OpId == live.OpId)) { _registry.RemoveForPath(live.Path); changed = true; }
                continue;
            }
            if (live.State == "stubbed")
            {
                var pfs = ArchiveFileProbe.Probe(live.Path);
                if (pfs == ArchiveFileState.Uncertain)
                {
                    // Unreachable storage is NOT a missing file -
                    // keep the state, let a later pass decide
                    _log.LogDebug("Archive on Delete: {Path} unreachable/inaccessible - state kept, not flipped to missing", live.Path);
                    continue;
                }
                if (pfs == ArchiveFileState.VerifiedMissing)
                {
                    // NEVER call a missing file "restored" - it is missing
                    _registry.Mutate(live.ItemId, x => x.State = "missing");
                    changed = true;
                    continue;
                }
                var k = StubFormat.Inspect(live.Path).Kind;
                if (k == StubFormat.Kind.Confirmed || k == StubFormat.Kind.Legacy)
                {
                    // Healthy stub - but a library refresh may have overwritten the archive
                    // indicators while the server was not watching: put them back
                    // (idempotent; persists only when something changed).
                    var mitem = GetItemById(live.ItemId);
                    if (mitem != null)
                    {
                        ApplyMarkers(mitem);
                        // Upgrade path: a stubbed item carrying a badge from an older
                        // version gets it rebuilt from the stashed original here (the
                        // write is skipped when the badge on disk is already current).
                        // Gated + revalidated like every other badge application: a
                        // concurrent restore during reconciliation is never re-badged.
                        try { ApplyBadgeGated(mitem); }
                        catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: badge re-apply during reconciliation skipped (cosmetic)"); }
                    }
                    continue;
                }
                if (k == StubFormat.Kind.Ambiguous)
                {
                    // unreadable / small unsigned file: neither a confirmed stub nor a
                    // confirmed real file - keep the state, let a later pass decide
                    _log.LogDebug("Archive on Delete: {Path} is ambiguous (unreadable or unsigned) - state kept, not restored", live.Path);
                    continue;
                }
                // a DEFINITELY real (non-stub) file is back at the path: restoration verified
                _registry.Mutate(live.ItemId, x => x.State = "restored");
                restoredItemIds.Add(live.ItemId);
                changed = true;
                continue;
            }
            if (live.State == "restored" && (live.MarkersPending || live.ApplyPending))
            {
                // A restore whose marker/badge cleanup the
                // repository deferred retries here until it sticks (StripMarkers clears
                // the flag when the persist finally succeeds).
                var (ritem, ritemFailed) = LookupItem(live.ItemId);
                if (ritemFailed)
                {
                    // The lookup FAILED (storage blip): that says NOTHING about whether
                    // the item still exists or still references its artwork. Keep the
                    // flags and the stash and let a later pass decide - never treat a
                    // transient error as proof of disappearance.
                    _log.LogDebug("Archive on Delete: item lookup failed for {Item} - deferred cleanup kept", live.ItemId);
                }
                else if (ritem == null)
                {
                    // The item is POSITIVELY gone (lookup succeeded, no such item) - it can
                    // no longer reference any artwork: clear the flag and drop the stash
                    // instead of bookkeeping forever. Registry record + restoration history
                    // are untouched; only the orphaned plugin-owned artwork is removed.
                    _registry.Mutate(live.ItemId, x => { x.MarkersPending = false; x.ApplyPending = false; });
                    _registry.Save();
                    TryDeleteBadgeStash(live.ItemId);
                    changed = true;
                }
                else
                {
                    StripMarkers(ritem);
                    var after = _registry.FindByItem(live.ItemId);
                    if (after != null && !after.MarkersPending) changed = true;
                }
                continue;
            }
            // awaiting-restoration / re-requested / missing / deleted: the placeholder
            // is gone; a DEFINITELY real file dropped back - by hand OR by the provider
            // after a re-request - is a verified restoration and the only place markers
            // clear. Ambiguous files are never "restored"; uncertain storage is never
            // "missing".
            if (live.State == "awaiting-restoration" || live.State == "re-requested" || live.State == "missing" || live.State == "deleted")
            {
                var pfs2 = ArchiveFileProbe.Probe(live.Path);
                if (pfs2 == ArchiveFileState.Exists && IsDefinitelyReal(live.Path))
                {
                    _registry.Mutate(live.ItemId, x => x.State = "restored");
                    restoredItemIds.Add(live.ItemId);
                    changed = true;
                }
                else if (pfs2 == ArchiveFileState.Exists)
                {
                    var insp2 = StubFormat.Inspect(live.Path);
                    if (insp2.IsConfirmedStub)
                    {
                        // Mirror RemoveStubVerified (AUD5): a modern record requires a
                        // matching non-empty op-id on a modern confirmed stub; a damaged
                        // (op-id-less) modern header proves nothing, legacy stays compatible.
                        var opMatch = string.IsNullOrEmpty(live.OpId) || insp2.Kind != StubFormat.Kind.Confirmed
                            || (!string.IsNullOrEmpty(insp2.OpId) && string.Equals(live.OpId, insp2.OpId, StringComparison.Ordinal));
                        if (live.State == "missing" && opMatch)
                        {
                            _registry.Mutate(live.ItemId, x => x.State = "stubbed"); // owned placeholder returned
                            changed = true;
                        }
                        else if (live.State == "deleted")
                        {
                            // Intentional purge tombstone: keep deleted history even if a stub file reappears.
                            _log.LogDebug("Archive on Delete: confirmed stub exists at tombstoned path for {Item} - tombstone preserved", live.ItemId);
                        }
                        // awaiting-restoration/re-requested: keep request state; placeholder is still a stub (not a restoration).
                    }
                }
                // file absent (or uncertain/ambiguous): awaiting/re-requested titles may
                // still be fetched by the provider; missing stays missing. Never invent
                // a restoration.
            }
            }
            catch (Exception ex)
            {
                // A10: one bad entry must not kill the whole reconciliation pass
                // (mirrors the RepairIndicators per-item guard).
                _log.LogWarning(ex, "Archive on Delete: reconciliation skipped an entry ({ItemId}) - continuing with the rest", e.ItemId);
            }
            finally { System.Threading.Monitor.Exit(lk); }
        }

        // 3. persist BEFORE clearing journal records - a crash in between must
        //    re-run recovery, not lose it
        if (changed && !_registry.Save())
        {
            _log.LogError("Archive on Delete: reconciliation could not persist registry - journal records retained for next startup");
            return;
        }
        foreach (var id in restoredItemIds)
        {
            var (ritem, ritemFailed) = LookupItem(id);
            if (ritemFailed)
            {
                _registry.Mutate(id, x => x.MarkersPending = true);
                _registry.Save(); // best effort: ensures restored+pending retry branch can run next pass
            }
            else if (ritem != null) StripMarkers(ritem);
            else { _registry.Mutate(id, x => { x.MarkersPending = false; x.ApplyPending = false; }); _registry.Save(); TryDeleteBadgeStash(id); }
        }
        foreach (var op in resolvedOpIds) StubJournal.Remove(jf, op);
    }
private string JournalPath() => Path.GetDirectoryName(_registry.RegistryPath);
    private static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }
    private static string FormatBytes(long b) => b < 1024 ? b + " B" : b < 1048576 ? (b / 1024.0).ToString("0.#") + " kB" : b < 1073741824 ? (b / 1048576.0).ToString("0.#") + " MB" : (b / 1073741824.0).ToString("0.0") + " GB";
    // ---------- scheduled auto-stub ----------

    public async Task AutoStubAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (Cfg.AutoStubDaysOld <= 0) { progress.Report(100); return; }
        var cutoff = DateTime.UtcNow.AddDays(-Cfg.AutoStubDaysOld);
        var candidates = GetCandidates(true)
            .Where(c =>
            {
                // The age gate needs an ESTABLISHED completed-watch date; playback activity
                // from ANY user at/after the cutoff (including unfinished) vetoes archival.
                return !c.Stubbed && c.LastPlayed != null && c.LastPlayed < cutoff
                    && (c.LastActivity == null || c.LastActivity < cutoff);
            })
            .OrderBy(c => c.LastPlayed)
            .ToList();
        var done = 0;
        foreach (var c in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Revalidate immediately before execution: recent playback (including unfinished) or state changes must block.
            var item = GetItemById(c.ItemId);
            if (item == null) { done++; progress.Report(candidates.Count > 0 ? 100.0 * done / candidates.Count : 100); continue; }
            var (watchedBy, lastWatched, lastActivity) = WatchState(item);
            // Revalidate immediately before execution: an established completed-watch date
            // gates the age; recent activity from anyone (incl. unfinished) or playing vetoes.
            if (watchedBy.Count == 0 || lastWatched == null || lastWatched >= cutoff
                || (lastActivity != null && lastActivity >= cutoff) || IsPlaying(item))
            {
                done++; progress.Report(candidates.Count > 0 ? 100.0 * done / candidates.Count : 100); continue;
            }
            var (ok, msg) = StubItemCore(item);
            if (!ok) _log.LogWarning("Archive on Delete auto-stub skipped {Title}: {Message}", c.Name, msg);
            done++;
            progress.Report(candidates.Count > 0 ? 100.0 * done / candidates.Count : 100);
        }
        progress.Report(100);
    }

    // ---------- purge: permanent removal of a VERIFIED archive (delete-filter second delete, admin API) ----------

    /// <summary>Registry record for an item (null when absent) - read-only, used by the delete
    /// filter to vouch a placeholder (stubbed state + op-id) before a delete may purge it.</summary>
    public StubEntry FindEntry(string itemId) => _registry.FindByItem(itemId);

    /// <summary>Discovery-filter support: is this container (series/season) FULLY
    /// archived? Shares the exact derived status the container indicators use - one
    /// source of truth for both features. Never creates registry entries; uncertain
    /// child states answer false (the item stays visible - never hide on doubt).</summary>
    public bool IsFullyArchivedContainer(Guid itemId)
    {
        var item = GetItemById(itemId.ToString());
        return item != null && ContainerFullyArchived(item);
    }

    /// <summary>Delete-filter purge entry point: a SECOND delete of a verified archive. The
    /// filter verified the caller's native delete permissions - but the purge NEVER relies
    /// solely on that: a batch/bulk verdict is not this item's verdict,
    /// so a named initiating user is re-checked HERE (user-scoped access + native CanDelete,
    /// fail closed). Then the exact purge logic - signature + op-id re-verified under the
    /// per-file lock, tombstone kept for re-acquisition. Restored real media can never
    /// reach it (not a confirmed stub).</summary>
    public (bool ok, string message) PurgeItemForUser(string itemId, string initiatedBy)
    {
        _log.LogInformation("Archive on Delete: purge of {ItemId} initiated by user {User}", itemId, initiatedBy ?? "unknown");
        // A5 backstop at the purge layer: EVERY user-initiated purge (single/bulk filter
        // verdicts, container children, any future caller) inherits the age gate here, so a
        // delayed delete-retry can never destroy a fresh placeholder. The admin API
        // (PurgeItem) deliberately bypasses the gate - an explicit, confirmed operator
        // action is not an ambiguous client retry.
        var freshEntry = _registry.FindByItem(itemId);
        if (freshEntry != null && StubOnDeleteFilter.IsTooYoung(freshEntry.StubbedAt))
            return (false, "this archive is younger than one minute - a placeholder this fresh is never purged (a delayed retry of the first delete must not destroy it). Wait a moment and delete again.");
        if (!string.IsNullOrEmpty(initiatedBy) && initiatedBy != "api-key" && initiatedBy != "unknown")
        {
            User user = null;
            try { user = Guid.TryParse(initiatedBy, out var ug) ? FindUser(ug) : FindUserByName(initiatedBy); }
            catch { user = null; }
            if (user == null)
            {
                _log.LogWarning("Archive on Delete: purge of {ItemId} refused - initiating user '{InitiatedBy}' could not be resolved (fail closed)", itemId, initiatedBy);
                return (false, "the initiating user could not be resolved (" + initiatedBy + ") - purge refused");
            }
            if (!Guid.TryParse(itemId, out var gid)) return (false, "bad item id - purge refused");
            BaseItem scoped;
            try { scoped = FindItemUserScoped(gid, user); }
            catch { return (false, "user-scoped access could not be verified - purge refused (fail closed)"); }
            if (scoped == null) return (false, "the initiating user has no access to this item - purge refused");
            bool can;
            try { can = scoped.CanDelete(user); }
            catch { return (false, "delete permission could not be verified - purge refused (fail closed)"); }
            if (!can) return (false, "the initiating user cannot delete this item - purge refused");
        }
        return PurgeItem(itemId);
    }

    /// <summary>EXACT purge logic (signature + op-id re-verified under the per-file lock).
    /// ADMIN-ONLY entry point - deliberately BYPASSES the A5 purge-age gate: an explicit,
    /// confirmed operator action (dashboard "Purge (really delete)" with its confirm dialog,
    /// admin API) is not an ambiguous client retry. User-initiated paths go through
    /// PurgeItemForUser, which enforces the gate.</summary>
    public (bool ok, string message) PurgeItem(string itemId)
    {
        if (_registry.DestructiveOpsBlocked) return (false, RegistryBlockedMessage() + " first");
        var entry = _registry.FindByItem(itemId);
        if (entry == null) return (false, "No registry entry for that item");
        if (entry.State != "stubbed") return (false, "Only archived (stubbed) titles can be purged (state: " + entry.State + ")");
        // Tombstones feed the Reacquire Seerr fallback - persist the
        // restoration identity before the placeholder goes (fail closed on write failure).
        if (Cfg.SeerrEnabled && !PersistSeerrIdentity(entry))
            return (false, "Seerr restoration identity could not be persisted - purge refused, the archive stays (retry once the registry/storage is healthy)");
        var (ok, msg) = RemoveStubVerified(entry, "purge", e =>
        {
            e.State = "deleted";
            e.DeletedAt = DateTime.UtcNow.ToString("o");
            _registry.Put(e);
        }, "Purged - tombstoned; the title can be re-requested later");
        return (ok, msg);
    }

    /// <summary>Delete-filter entry point: attributes the archive operation to the initiating user.</summary>
    public (bool ok, string message) StubItemCoreForUser(BaseItem item, string initiatedBy)
    {
        if (item == null) return (false, "Item not found");
        _log.LogInformation("Archive on Delete: archive of '{Title}' initiated by user {User}", item.Name, initiatedBy ?? "unknown");
        return StubItemCore(item);
    }

    /// <summary>Container batch: a season/series delete is processed as a batch of the
    /// EXISTING individual archival operations - one transactional StubItemCore call per eligible
    /// episode, same registry/journal/provider flow, nothing new underneath. Enumeration: season
    /// (or folder) -> episodes with ParentId == container; series -> all episodes with the series
    /// among their ancestors. Per child the delete filter's gates are re-applied (kind policy,
    /// library scope incl. exclusions, excluded paths, existing file, stub format, watched-only,
    /// not playing, the initiating user's native CanDelete), shared paths are deduplicated and
    /// the shared-file safety check stays inside the core. The batch REUSES the authenticated
    /// user: enumeration is user-scoped and a named identity that cannot be resolved refuses the
    /// whole batch (fail closed - never unrestricted access). Unwatched/protected/already-archived
    /// children are skipped with an honest reason, never deleted. Children whose file was
    /// replaced but whose registry commit failed are reported separately as persistence-pending
    /// (the file WAS replaced - never claim it was kept). The container item itself is never
    /// touched: its entry, metadata and the episodes' watch history survive.
///  batch-mode rule: the mode is decided BEFORE any file is touched - every child is
/// classified read-only first (same gates as the execution pass): all regular -> archive;
/// mixed -> archive the regular videos and PRESERVE existing stubs; all archived -> purge the
/// eligible stubs, but only when the caller allows it (a single container delete always does;
/// a bulk selection only when the WHOLE selection is archived). One file never gets two
/// actions in one request.
/// Archived children pass the initiating user's native CanDelete
/// before this batch may purge them (PurgeItemForUser re-checks access + delete right -
/// never caller-only authorization), and ANY protected/skipped/unverifiable child vetoes
/// purge-only mode: the stubs are then preserved, exactly as in a mixed selection.</summary>
    public (int Archived, int AlreadyArchived, int Purged, List<string> Skipped, List<string> Failed, List<string> PersistPending) ArchiveContainer(BaseItem container, string initiatedBy, bool allowPurge = false)
    {
        var archived = 0; var already = 0; var purged = 0;
        var skipped = new List<string>(); var failed = new List<string>(); var pending = new List<string>();
        if (container == null) { failed.Add("container item not found"); return (archived, already, purged, skipped, failed, pending); }
        // Reuse the authenticated user for the WHOLE batch: enumeration is user-scoped and every
        // child passes that user's CanDelete. A named identity that cannot be resolved FAILS
        // CLOSED (batch refused) - it must never degrade to unrestricted access.
        User user = null;
        if (!string.IsNullOrEmpty(initiatedBy) && initiatedBy != "api-key" && initiatedBy != "unknown")
        {
            try
            {
                user = Guid.TryParse(initiatedBy, out var ug) ? FindUser(ug) : FindUserByName(initiatedBy);
            }
            catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: user lookup threw for '{InitiatedBy}' - batch refused", initiatedBy); }
            if (user == null)
            {
                _log.LogWarning("Archive on Delete: container '{Name}' batch refused - initiating user '{InitiatedBy}' could not be resolved (fail closed)", container.Name, initiatedBy);
                failed.Add("the initiating user could not be resolved (" + initiatedBy + ") - batch refused; archiving without user-scoped access is not allowed");
                return (archived, already, purged, skipped, failed, pending);
            }
        }
        IReadOnlyList<BaseItem> children;
        try { children = ContainerChildren(container); }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Archive on Delete: could not enumerate children of container '{Name}'", container.Name);
            failed.Add("child list could not be resolved - nothing archived, nothing deleted");
            return (archived, already, purged, skipped, failed, pending);
        }

        // MODE BEFORE MUTATION: classify every child read-only, then act on the decided
        // mode. A file archived BY this batch is never purged by it (classification sees the
        // pre-request state; the single-class-per-file plan makes the guarantee structural).
        var plan = ClassifyContainerChildren(children, user);
        var nRegular = plan.Count(x => x.Class == ClsArchive);
        var nKeep = plan.Count(x => x.Class == ClsKeep);
        // Purge-only mode is POSITIVELY established only when EVERY
        // child is an affirmatively vouched stub (a same-file dedupe skip included) or a
        // confirmed tombstoned/file-gone residue (ClsGone: nothing on disk, no action -
        // NEUTRAL, it must not veto purging the remaining verified stubs). Any
        // protected, skipped, failed or unvouched child makes the selection mixed: the
        // regular videos archive and the stubs are PRESERVED.
        var purgeMode = allowPurge && AllChildrenPurgeEligible(plan);
        // A5 (container side): a delayed retry of a container DELETE carries the same
        // ambiguity as the single-item case - it must not purge the very stubs the first
        // (just-finished) delete created. A FRESH vouched stub vetoes purge mode: the
        // batch is held (children kept, one honest skipped line explains why). The
        // per-child PurgeItemForUser backstop enforces the same gate for every other
        // user-initiated path; the admin API (PurgeItem) deliberately bypasses it.
        if (purgeMode && plan.Any(x => x.Class == ClsArchived && StubTooYoung(x.Child)))
        {
            purgeMode = false;
            skipped.Add("batch held by the purge-age gate: at least one archive is younger than the gate - a delayed retry of a just-completed delete must not purge fresh placeholders; wait a moment and delete again");
            _log.LogWarning("Archive on Delete: container '{Name}' purge held by the purge-age gate (fresh child stub) - stubs preserved", container.Name);
        }

        // One provider-lookup cache for the whole batch: the children of a season/series
        // share the same Radarr/Sonarr listings - re-scanning them per child is the single
        // biggest delete-path cost (measured). Single deletes never open a scope.
        using (BeginProviderCacheScope())
        foreach (var (child, label, cls, reason) in plan)
        {
            if (cls == ClsGone) { continue; } // tombstoned residue - no action, no block
            if (cls == ClsSkip || cls == ClsDup) { skipped.Add(label + ": " + reason); continue; }
            if (cls == ClsFailed) { failed.Add(label + ": " + reason); continue; }
            if (cls == ClsKeep) { already++; continue; } // unvouched placeholder: preserved
            try
            {
                if (cls == ClsArchived)
                {
                    if (!purgeMode) { already++; continue; } // mixed/regular mode: PRESERVE existing stubs
                    var (pok, pmsg) = PurgeItemForUser(child.Id.ToString(), initiatedBy);
                    if (pok) purged++;
                    else failed.Add(label + ": " + pmsg);
                    continue;
                }
                var (ok, msg) = StubItemCoreForUser(child, initiatedBy);
                if (ok)
                {
                    archived++;
                    if (IsPersistPending(msg)) pending.Add(label + ": " + msg + " (the file WAS replaced - it was NOT kept)");
                }
                else failed.Add(label + ": " + msg);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Archive on Delete: container child '{Name} failed during batch", label);
                failed.Add(label + ": " + ex.Message);
            }
        }
        _log.LogInformation("Archive on Delete: container '{Name}' batch - archived {A}, already {Al}, purged {Pu}, skipped {S}, failed {F}, pending {P}",
            container.Name, archived, already, purged, skipped.Count, failed.Count, pending.Count);
        return (archived, already, purged, skipped, failed, pending);
    }

    /// <summary>A5 shared age gate: true when the child's registry stamp says its stub is
    /// younger than StubOnDeleteFilter.MinStubAge (single source of truth - the filter
    /// verdicts use the same predicate). A missing entry is never young.</summary>
    private bool StubTooYoung(BaseItem child)
    {
        var e = child == null ? null : FindEntry(child.Id.ToString());
        return e != null && StubOnDeleteFilter.IsTooYoung(e.StubbedAt);
    }

    /// <summary>Shared purge-eligibility predicate: at least one vouched stub AND every
    /// child is a vouched stub, a same-file dedupe skip, or a confirmed ClsGone residue
    /// (neutral - tombstoned, nothing on disk). Used by ArchiveContainer's purge mode AND
    /// ContainerAllArchived so the two decisions can never diverge.</summary>
    private static bool AllChildrenPurgeEligible(List<(BaseItem Child, string Label, int Class, string Reason)> plan)
        => plan.Any(x => x.Class == ClsArchived)
           && plan.All(x => x.Class == ClsArchived || x.Class == ClsDup || x.Class == ClsGone);

    private IReadOnlyList<BaseItem> ContainerChildren(BaseItem container)
    {
        // All archivable video kinds: episodes (TV/anime), movies, home videos/music videos.
        // Series: all descendant video items. Season/Folder: direct children (native item relationship).
        var query = new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Episode, BaseItemKind.Movie, BaseItemKind.Video, BaseItemKind.MusicVideo }
        };
        // B1: AncestorIds is ALREADY recursive (v12.4 source-verified: the query matches
        // e.Parents against the ancestor closure table at every depth; Recursive only
        // reshapes ParentId queries). Setting it here too keeps both branches consistent
        // and immune to a future semantics change - a no-op for this query shape.
        if (container is Series) { query.AncestorIds = new[] { container.Id }; query.Recursive = true; }
        else { query.ParentId = container.Id; query.Recursive = true; } // nested media must not be missed
        return _library.GetItemList(query) ?? new List<BaseItem>();
    }

    /// <summary>Entry-only delete options: remove the library entry, NEVER touch files
    /// (Jellyfin's DeleteItem otherwise resolves delete paths - including containing
    /// directories for video items - and removes them recursively).</summary>
    private static readonly DeleteOptions EntryOnlyDelete = new DeleteOptions { DeleteFileLocation = false };

    /// <summary>True when any recursive descendant of a container has a file present at its
    /// recorded path (media reappeared under the container). The entry-only container delete
    /// cascades descendant entry removal inside Jellyfin, so such descendants must keep their
    /// entries. Enumeration reuses the same child query as classification; a failed probe
    /// fails closed (treated as restored).</summary>
    public bool HasRestoredDescendant(BaseItem container)
    {
        if (container == null) return false;
        try
        {
            foreach (var child in ContainerChildren(container))
            {
                if (child == null || string.IsNullOrEmpty(child.Path)) continue; // record-only child
                var fs = ArchiveFileProbe.Probe(child.Path);
                // Only a CONFIRMED absence means "no media here"; uncertain storage fails
                // closed (treated as restored) - File.Exists==false is not proof.
                if (fs != ArchiveFileState.VerifiedMissing) return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Archive on Delete: descendant probe failed for '{Name}' - entries kept", container.Name);
            return true;
        }
    }

    /// <summary>Remove one already-purged library entry WITHOUT any filesystem operation.
    /// Used by the single-item purge path and by tombstoned retries.
    /// DeleteItem with DeleteFileLocation=false performs the normal entry cleanup -
    /// recursive-descendant DB removal with per-child ItemRemoved events, internal
    /// metadata-path cleanup (data dir only, never the media tree) - and skips ALL
    /// media-file/directory deletion. For a container the cascade covers every
    /// descendant, so no explicit child loop is needed (and none is done).
    /// The descendant safety check is centralized HERE, at ACTION time (audit A2-1):
    /// a caller pre-check alone is a window, and the own-path probe is vacuous for a
    /// directory. Returns false (entry kept, honest) when the item's file is present
    /// (reappeared - never discard an entry whose media is back), when a descendant's
    /// media is present or storage uncertain at action time, or when the delete throws.</summary>
    public bool RemoveEntryOnly(BaseItem item)
    {
        if (item == null) return false;
        try
        {
            // A7: the own-path probe applies to VIDEO items only. For containers the
            // path is a directory by definition - "the path is a folder" proves nothing
            // either way (and a directory now answers Uncertain), while the descendant
            // check below is the real media guard for containers.
            if (!string.IsNullOrEmpty(item.Path) && !IsContainerLike(item))
            {
                var fs = ArchiveFileProbe.Probe(item.Path);
                // Only a CONFIRMED absence allows entry removal; uncertain storage fails
                // closed (entry kept) - File.Exists==false is not proof.
                if (fs != ArchiveFileState.VerifiedMissing)
                {
                    _log.LogInformation("Archive on Delete: '{Name}' has media (or uncertain storage) at its path - library entry kept", item.Name);
                    return false;
                }
            }
            // Container: the cascade removes descendant entries recursively, so re-check
            // descendants HERE - at action time. Fail-closed: uncertain storage or a
            // lookup failure keeps the entry (HasRestoredDescendant fails closed itself).
            if (IsContainerLike(item) && HasRestoredDescendant(item))
            {
                _log.LogInformation("Archive on Delete: '{Name}' descendant media reappeared (or storage uncertain) at action time - entry kept", item.Name);
                return false;
            }
            _library.DeleteItem(item, EntryOnlyDelete);
            return true;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Archive on Delete: entry-only delete failed for '{Name}' - entry kept", item.Name);
            return false;
        }
    }

    // classification outcomes (Batch mode
    private const int ClsSkip = 0, ClsArchive = 1, ClsArchived = 2, ClsFailed = 3, ClsKeep = 4, ClsDup = 5, ClsGone = 6;

    /// <summary>READ-ONLY classification of every child with the exact gates the execution pass
    /// uses (The batch mode is decided before any file is touched. Shared by
    /// ArchiveContainer and ContainerAllArchived - no mutation, no journal, no locks.</summary>
    private List<(BaseItem Child, string Label, int Class, string Reason)> ClassifyContainerChildren(IReadOnlyList<BaseItem> children, User user)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var plan = new List<(BaseItem, string, int, string)>();
        foreach (var child in children)
        {
            var label = child == null ? "(unknown child)" : (child.Name ?? "(untitled)");
            try
            {
                if (child == null) { plan.Add((child, label, ClsSkip, "not an archivable kind under the current policy")); continue; }
                // User-scoped access for EVERY child (same lookup the delete filter
                // authorizes with) BEFORE any name is echoed: a title hidden from the
                // initiating user must never leak its name through the batch report.
                if (user != null)
                {
                    BaseItem scoped;
                    try { scoped = FindItemUserScoped(child.Id, user); }
                    catch { plan.Add((child, "(inaccessible child)", ClsSkip, "user-scoped access could not be verified (probe failed)")); continue; }
                    if (scoped == null) { plan.Add((child, "(inaccessible child)", ClsSkip, "not accessible to the initiating user")); continue; }
                }
                if (KindOf(child) == null) { plan.Add((child, label, ClsSkip, "not an archivable kind under the current policy")); continue; }
                var scope = ResolveScope(child);
                if (scope == ScopeVerdict.Unresolved) { plan.Add((child, label, ClsSkip, "library scope unverifiable")); continue; }
                if (scope != ScopeVerdict.InScope) { plan.Add((child, label, ClsSkip, "outside archive scope")); continue; }
                var p = child.Path;
                if (string.IsNullOrEmpty(p) || !File.Exists(p))
                {
                    var goneEntry = _registry.FindByItem(child.Id.ToString());
                    if (goneEntry != null && string.Equals(goneEntry.State, "deleted", StringComparison.OrdinalIgnoreCase))
                    { plan.Add((child, label, ClsGone, "tombstoned, file already removed")); continue; }
                    plan.Add((child, label, ClsSkip, "no file at the recorded path")); continue;
                }
                if (IsExcluded(p)) { plan.Add((child, label, ClsSkip, "path excluded by configuration")); continue; }
                var insp = StubFormat.Inspect(p);
                if (insp.IsConfirmedStub)
                {
                    // vouch (same rule as the delete filter's purge verdict): the registry must
                    // know this placeholder as this child's archive - stubbed state + path + op-id
                    var entry = FindEntry(child.Id.ToString());
                    var vouched = entry != null && entry.State == "stubbed"
                        && string.Equals(entry.Path, p, StubRegistry.PathCmp)
                        && !( !string.IsNullOrEmpty(entry.OpId) && insp.Kind == StubFormat.Kind.Confirmed
                             && (string.IsNullOrEmpty(insp.OpId) || !string.Equals(entry.OpId, insp.OpId, StringComparison.Ordinal)) );
                    if (!vouched) { plan.Add((child, label, ClsKeep, null)); continue; } // existing placeholder, unvouched: preserved, never purged
                    // A vouched stub is purged by this batch only when
                    // the initiating user can actually delete it - the same native gate
                    // regular children pass (user-scoped access was checked above for
                    // EVERY child; PurgeItemForUser re-checks both itself as well).
                    if (user != null)
                    {
                        bool can;
                        try { can = child.CanDelete(user); }
                        catch { plan.Add((child, label, ClsSkip, "delete permission could not be verified (probe failed)")); continue; }
                        if (!can) { plan.Add((child, label, ClsSkip, "the initiating user cannot delete it")); continue; }
                    }
                    // A same-file dedupe skip is NOT a mixed selection
                    // (one file, one action) - it must not veto purge-only mode.
                    if (!seen.Add(NormalizePath(p))) { plan.Add((child, label, ClsDup, "same file already handled in this batch")); continue; }
                    plan.Add((child, label, ClsArchived, null));
                    continue;
                }
                if (insp.Kind == StubFormat.Kind.Ambiguous) { plan.Add((child, label, ClsSkip, "file cannot be safely identified")); continue; }
                if (Cfg.RequireWatched && !IsWatchedByAnyone(child)) { plan.Add((child, label, ClsSkip, "not watched (watched-only protection)")); continue; }
                if (IsPlayingNow(child)) { plan.Add((child, label, ClsSkip, "currently playing")); continue; }
                if (user != null)
                {
                    bool can;
                    try { can = child.CanDelete(user); }
                    catch { plan.Add((child, label, ClsSkip, "delete permission could not be verified (probe failed)")); continue; }
                    if (!can) { plan.Add((child, label, ClsSkip, "the initiating user cannot delete it")); continue; }
                }
                if (!seen.Add(NormalizePath(p))) { plan.Add((child, label, ClsSkip, "same file already handled in this batch")); continue; }
                plan.Add((child, label, ClsArchive, null));
            }
            catch (Exception ex) { plan.Add((child, label, ClsFailed, ex.Message)); }
        }
        return plan;
    }

    /// <summary>READ-ONLY pre-scan: true
    /// only when EVERY child of the container is a registry-vouched stub (a same-file dedupe
    /// skip included) - any protected, skipped, failed, unvouched or regular video makes the
    /// selection mixed and the stubs must be preserved. Never mutates anything - the bulk
    /// path decides the operation mode before touching a file. An identity that cannot be
    /// resolved refuses classification (fail closed -> false).</summary>
    public bool ContainerAllArchived(BaseItem container, string initiatedBy)
    {
        if (container == null) return false;
        User user = null;
        if (!string.IsNullOrEmpty(initiatedBy) && initiatedBy != "api-key" && initiatedBy != "unknown")
        {
            try { user = Guid.TryParse(initiatedBy, out var ug) ? FindUser(ug) : FindUserByName(initiatedBy); }
            catch { return false; }
            if (user == null) return false;
        }
        IReadOnlyList<BaseItem> children;
        try { children = ContainerChildren(container); }
        catch { return false; }
        var plan = ClassifyContainerChildren(children, user);
        return AllChildrenPurgeEligible(plan);
    }
    // ---------- per-batch provider lookup caches (delete-path performance) ----------
    // A season/bulk delete re-resolves the SAME Radarr/Sonarr listings for every child:
    // the scans are cached for the duration of ONE batch scope (ArchiveContainer, RunBulk).
    // Single deletes keep the uncached early-exit behaviour. Only COMPLETED lookups are
    // cached (a failed lookup must never pass as verified - fail closed).
    //
    // The cache belongs to the ASYNC FLOW that opened the scope (AsyncLocal): only the
    // archival batch that created it can ever read it, concurrent batches never share
    // one, and EVERY other path - restoration verification (Unarchive/Reacquire/
    // play-to-restore), single-item archives, marker passes - always scans FRESH
    // provider data, even while a batch scope is open somewhere else. The cache dies
    // with the outermost scope of its own flow.

    private readonly AsyncLocal<ProviderCacheBatch> _providerBatchCache = new();

    private sealed class ProviderCacheBatch
    {
        public int Depth;
        public List<(int Id, string FilePath, string FolderPath)> RadarrMovies = new();
        public bool RadarrCold = true;
        public string RadarrFp;
        public List<(int Id, string NormPath)> SonarrSeries = new();
        public Dictionary<int, List<JToken>> SonarrEpisodes = new();
        public bool SonarrCold = true;
        public string SonarrFp;
    }

    /// <summary>Opens a provider-lookup cache scope. Nesting-safe WITHIN one flow (only
    /// the outermost scope creates and clears); a scope opened in a different async flow
    /// gets its own cache. Batch entry points (container, bulk) wrap their child loop in
    /// it; single-item and restoration paths never do - they always read fresh data.</summary>
    public IDisposable BeginProviderCacheScope()
    {
        var batch = _providerBatchCache.Value;
        if (batch == null) { batch = new ProviderCacheBatch(); _providerBatchCache.Value = batch; }
        batch.Depth++;
        return new ProviderCacheScope(_providerBatchCache, batch);
    }

    private sealed class ProviderCacheScope : IDisposable
    {
        private readonly AsyncLocal<ProviderCacheBatch> _local;
        private readonly ProviderCacheBatch _batch;
        private bool _disposed;
        public ProviderCacheScope(AsyncLocal<ProviderCacheBatch> local, ProviderCacheBatch batch) { _local = local; _batch = batch; }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _batch.Depth--;
            if (_batch.Depth <= 0) _local.Value = null;
        }
    }

    // ---------- provider sync (Radarr for movies; episodes/Sonarr handled conservatively) ----------

    private void SyncToProvider(StubEntry entry, BaseItem item)
    {
        // Movie -> Radarr: remember the stable id, optionally unmonitor (policy below)
        if (entry.Kind == "movie")
        {
            var rid = FindRadarrMovieId(entry);
            if (rid != null)
            {
                // Identity goes through Mutate (reloads the LIVE entry under the registry
                // lock): the local copy was taken before the provider lookup and must
                // never be written back over state that changed meanwhile (a concurrent
                // restore, a concurrent identity write). Save only when something
                // actually changed - a retry that resolves the same id adds no write.
                var changed = false;
                _registry.Mutate(entry.ItemId, x => { if (x.RadarrMovieId != rid) { x.RadarrMovieId = rid; changed = true; } });
                if (changed) _registry.Save();
                entry.RadarrMovieId = rid; // mirror the resolved id into THIS call's copy: the Seerr
                // advise-skip reads it right after the sync. Local only - the registry write
                // already went through Mutate; this copy is never written back.
                if (Cfg.UnmonitorOnStub)
                {
                    var rerr = UpdateRadarrMonitored(entry, false, rid);
                    if (rerr != null) { _log.LogWarning("Archive on Delete: Radarr unmonitor failed for {Title}: {Err} (archive itself succeeded)", entry.Title, rerr); DiagnosticsLog.Record("radarr-unmonitor-failed", "Radarr unmonitor failed" + HttpCodeSuffix(rerr) + " - archive itself succeeded"); }
                }
            }
            AdviseSeerrIfEnabled(entry, item);
        }
        // episode -> Sonarr: episode-level identity by FILE PATH, never names alone.
        else if (entry.Kind == "episode" && TrySonarrConfig(out _, out _))
        {
            var (sid, eids, shared, _) = FindSonarrEpisodes(entry, item);
            var eidStr = eids != null ? string.Join(",", eids) : null;
            // Identity goes through Mutate (reloads the LIVE entry under the registry
            // lock) - the local copy predates the lookup and must never clobber state
            // that changed meanwhile. No identity change -> NO registry write: a
            // retry/re-archive that resolves the same identity must not add a save
            // (bulk deletes wrote one per child for nothing).
            var identityChanged = false;
            _registry.Mutate(entry.ItemId, x =>
            {
                if (sid != null && x.SonarrSeriesId != sid) { x.SonarrSeriesId = sid; identityChanged = true; }
                if (eidStr != null && x.SonarrEpisodeIds != eidStr) { x.SonarrEpisodeIds = eidStr; identityChanged = true; }
                if (shared && !x.SonarrSharedFile) { x.SonarrSharedFile = true; identityChanged = true; }
            });
            if (identityChanged) _registry.Save();
            // Mirror the resolved identity into THIS call's copy (the Seerr advise-skip
            // reads it right after the sync). Local only - the registry write went
            // through Mutate; this copy is never written back.
            if (sid != null) entry.SonarrSeriesId = sid;
            if (eidStr != null) entry.SonarrEpisodeIds = eidStr;
            if (shared) entry.SonarrSharedFile = true;
            if (shared)
            {
                _log.LogInformation("Archive on Delete: {Title} shares one file with other episodes - Sonarr left untouched (manual restore stays supported)", entry.Title);
            }
            else if (eidStr != null && Cfg.UnmonitorOnStub)
            {
                var uerr = UpdateSonarrMonitored(entry, false, eidStr, false);
                if (uerr != null) { _log.LogWarning("Archive on Delete: Sonarr unmonitor failed for {Title}: {Err} (archive itself succeeded)", entry.Title, uerr); DiagnosticsLog.Record("sonarr-unmonitor-failed", "Sonarr unmonitor failed" + HttpCodeSuffix(uerr) + " - archive itself succeeded"); }
            }
        }
        // video: no provider concept - local archive state + manual restore note.
    }

    private BaseItem GetItemById(string itemId)
    {
        if (!Guid.TryParse(itemId, out var gid)) return null;
        // direct repository lookup - never enumerates the library for a known id
        try { return _library.GetItemById(gid); }
        catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: item lookup failed"); return null; }
    }

    /// <summary>Safe diagnostics suffix for a provider error string: ONLY the HTTP status
    /// code is extracted (never the message - it can carry titles/URLs). Empty when no
    /// 4xx/5xx code is present.</summary>
    private static string HttpCodeSuffix(string err)
    {
        var m = System.Text.RegularExpressions.Regex.Match(err ?? "", @"\b([45]\d{2})\b");
        return m.Success ? " - HTTP " + m.Value : "";
    }

    /// <summary>Item lookup that distinguishes DEFINITELY ABSENT from LOOKUP FAILED:
    /// exceptions surface as null through GetItemById too, and the two must never be
    /// conflated when authorizing a destructive cleanup (a failed lookup says NOTHING
    /// about the item - it may exist and reference its artwork). Failed = keep everything.
    /// An UNPARSEABLE id is a failed lookup, never a positive disappearance.</summary>
    private (BaseItem Item, bool Failed) LookupItem(string itemId)
    {
        if (!Guid.TryParse(itemId, out var gid)) return (null, true);
        try { return (_library.GetItemById(gid), false); }
        catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: item lookup failed"); return (null, true); }
    }

    /// <summary>Resolve the Radarr movie for an archived file. Identity is the FILE
    /// PATH: an exact movieFile.path match wins outright; a movie-folder match is only
    /// accepted when exactly one movie claims that folder. Filename-only matching is
    /// never used (two movies can share a filename in different folders) - on
    /// ambiguity the archive proceeds WITHOUT a provider link, the same conservative
    /// posture as shared Sonarr files.</summary>
    private int? FindRadarrMovieId(StubEntry entry)
    {
        if (!TryRadarrConfig(out var url, out var key)) return null;
        try
        {
            var target = NormalizePath(entry.Path);
            var folder = NormalizePath(Path.GetDirectoryName(entry.Path) ?? "");
            if (string.IsNullOrEmpty(folder)) return null;
            // Batch scope (SAME async flow only): the movie listing is scanned ONCE per
            // batch and every child matches in memory. Without a scope - single deletes
            // AND every restoration/verification path - the listing is read fresh
            // (one request; the endpoints do not paginate - see ScanRadarrListing).
            List<(int Id, string FilePath, string FolderPath)> listing = null;
            var fp = url + "|" + key;
            var batch = _providerBatchCache.Value;
            if (batch != null && !batch.RadarrCold && batch.RadarrFp == fp) listing = batch.RadarrMovies;
            if (listing == null)
            {
                // The scan holds NO lock: concurrent operations in other flows own
                // separate caches. Scan into a local list, then publish - and never
                // publish into a scope that ended mid-scan.
                var scanned = new List<(int Id, string FilePath, string FolderPath)>();
                ScanRadarrListing(url, key, scanned); // throws -> nothing cached (fail closed)
                if (batch != null && ReferenceEquals(_providerBatchCache.Value, batch) && batch.Depth > 0)
                {
                    batch.RadarrMovies = scanned; batch.RadarrFp = fp; batch.RadarrCold = false;
                }
                listing = scanned;
            }
            return MatchRadarrListing(listing, target, folder, entry.Title);
        }
        catch (Exception ex) { _log.LogDebug(ex, "Archive on Delete: Radarr movie lookup failed (archive itself succeeded)"); }
        return null;
    }

    /// <summary>Full movie listing into `into` (batch-scope cache fill AND fresh reads).
    /// ONE request, no pagination: the *arr list endpoints IGNORE pageSize/page (probed
    /// live: pageSize=1&amp;page=2 returns the FULL list), so paginating would only
    /// repeat identical requests.</summary>
    private void ScanRadarrListing(string url, string key, List<(int Id, string FilePath, string FolderPath)> into)
    {
        into.Clear();
        var arr = JArray.Parse(GetJson(url + "/api/v3/movie", key));
        foreach (var m in arr)
        {
            var id = m["id"]?.Value<int>();
            if (id == null) continue;
            var fpath = m["movieFile"]?["path"]?.Value<string>();
            var mpath = m["path"]?.Value<string>();
            into.Add((id.Value, fpath == null ? null : NormalizePath(fpath), mpath == null ? null : NormalizePath(mpath)));
        }
    }

    /// <summary>Radarr movie match over a listing (cached or freshly scanned): an exact
    /// movieFile.path match wins outright; a unique folder claim matches; ambiguity (a
    /// competing file record, or two movies on one folder) refuses to guess. Folder paths
    /// in the listing are pre-normalized (not trimmed - trimmed here).</summary>
    private int? MatchRadarrListing(List<(int Id, string FilePath, string FolderPath)> listing, string target, string folder, string title)
    {
        int? folderHit = null;
        var folderAmbiguous = false;
        var targetFolder = folder.TrimEnd('/');
        foreach (var (id, fpth, mp) in listing)
        {
            if (fpth != null && fpth == target) return id; // exact full file path
            if (mp != null && mp.TrimEnd('/') == targetFolder)
            {
                // A movie whose own file record is NOT the archived file competes for
                // the folder -> ambiguous, ALWAYS (archive time included): linking it
                // would unmonitor/search a title the user never archived.
                if (fpth != null && fpth != target) { folderAmbiguous = true; continue; }
                if (folderHit != null && folderHit != id) folderAmbiguous = true;
                folderHit = id;
            }
        }
        if (folderAmbiguous)
        {
            _log.LogInformation("Archive on Delete: {Title} - several Radarr movies claim {Folder}; no provider link (manual restore stays supported)", title, folder);
            return null;
        }
        return folderHit;
    }

    /// <summary>Shared *arr config gate: a usable provider needs a non-empty http(s) URL
    /// AND an API key. Radarr and Sonarr config fields both feed this - one check, one rule.</summary>
    private static bool TryProviderConfig(string rawUrl, string rawKey, out string url, out string key)
    {
        url = (rawUrl ?? "").TrimEnd('/');
        key = rawKey ?? "";
        return url.Length > 0 && key.Length > 0
            && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
    }

    private bool TryRadarrConfig(out string url, out string key) => TryProviderConfig(Cfg.RadarrUrl, Cfg.RadarrApiKey, out url, out key);

    /// <summary>Flip Radarr monitoring (movies). Returns null on success, error string otherwise.</summary>
    private string UpdateRadarrMonitored(StubEntry entry, bool monitored, int? movieId = null, bool triggerSearch = false)
    {
        if (!TryRadarrConfig(out var url, out var key)) return "Radarr not configured";
        var id = movieId ?? entry.RadarrMovieId;
        if (id == null) return "No Radarr movie id recorded";
        try
        {
            var err = SetMonitored("Radarr", url, key, "movie", id.Value, monitored);
            if (err != null) return err;
            if (triggerSearch)
            {
                var serr = PostSearchCommand(url, key, "MoviesSearch", "movieIds", new[] { id.Value });
                if (serr != null) return "Re-marked monitored, but " + serr;
            }
            return null;
        }
        catch (Exception ex) { return "Radarr update failed: " + ex.Message; }
    }

    private bool TrySonarrConfig(out string url, out string key) => TryProviderConfig(Cfg.SonarrUrl, Cfg.SonarrApiKey, out url, out key);

    /// <summary>GET-modify-PUT the FULL object and flip monitoring: a partial PUT would let
    /// the provider re-serialize every absent field as default and wipe real data.
    /// null = success, error string otherwise (shared by the Radarr and Sonarr updates).</summary>
    private string SetMonitored(string label, string url, string key, string resource, int id, bool monitored)
    {
        var target = url + "/api/v3/" + resource + "/" + id;
        var obj = JObject.Parse(GetJson(target, key));
        obj["monitored"] = monitored;
        var req = new HttpRequestMessage(HttpMethod.Put, target) { Content = new StringContent(obj.ToString(Newtonsoft.Json.Formatting.None), System.Text.Encoding.UTF8, "application/json") };
        req.Headers.Add("X-Api-Key", key);
        using var resp = Send(req);
        return resp.IsSuccessStatusCode ? null : label + " PUT failed: " + (int)resp.StatusCode;
    }

    /// <summary>Targeted provider search command (MoviesSearch / EpisodeSearch). The id
    /// list is ALWAYS sent: without it the command re-searches the WHOLE library.
    /// null = success, error string otherwise.</summary>
    private string PostSearchCommand(string url, string key, string commandName, string idProp, int[] ids)
    {
        var body = new JObject { ["name"] = commandName, [idProp] = new JArray(ids) };
        var req = new HttpRequestMessage(HttpMethod.Post, url + "/api/v3/command") { Content = new StringContent(body.ToString(Newtonsoft.Json.Formatting.None), System.Text.Encoding.UTF8, "application/json") };
        req.Headers.Add("X-Api-Key", key);
        using var resp = Send(req);
        return resp.IsSuccessStatusCode ? null : "search command failed: " + (int)resp.StatusCode;
    }

    /// <summary>Resolve the Sonarr series + episode for an archived episode file.
    /// Identity is the FILE PATH (series folder - flat or standard Season N subfolder -
    /// plus season/episode number, then episode-file path verification), never titles
    /// alone. When one file covers several episodes the result is flagged shared and
    /// callers must leave Sonarr alone (conservative: no unmonitor, no re-monitor, no
    /// search for shared files). Ambiguous series matches refuse to guess.
    /// (SeriesId, EpisodeIds, Shared, LookupOk): LookupOk distinguishes a COMPLETED
    /// lookup (including "found nothing") from a FAILED one: a swallowed exception
    /// must never pass as a successful verification.</summary>
    private (int? SeriesId, List<int> EpisodeIds, bool Shared, bool LookupOk) FindSonarrEpisodes(StubEntry entry, BaseItem item)
    {
        if (!TrySonarrConfig(out var url, out var key)) return (null, null, false, true);
        try
        {
            var folder = NormalizePath(Path.GetDirectoryName(entry.Path) ?? "");
            // Standard layouts keep episode files in <series path>\Season N\... and flat
            // layouts directly in <series path>: the series matches when the file folder
            // IS the series path or sits inside it on a directory boundary.
            // Batch scope (SAME async flow only): the series listing is scanned ONCE per
            // batch and the per-series episode listing ONCE per series - every child
            // matches in memory. Without a scope - single deletes AND every
            // restoration/verification path - the listings are read fresh (one request
            // each; the endpoints do not paginate - see ScanSonarrSeries).
            var fp = url + "|" + key;
            var batch = _providerBatchCache.Value;
            List<(int Id, string NormPath)> seriesListing = null;
            if (batch != null && !batch.SonarrCold && batch.SonarrFp == fp) seriesListing = batch.SonarrSeries;
            if (seriesListing == null)
            {
                // Scan OUTSIDE any lock (HTTP must never block concurrent operations in
                // other flows); publish only while THIS scope is still open.
                var scanned = new List<(int Id, string NormPath)>();
                ScanSonarrSeries(url, key, scanned); // throws -> nothing cached (fail closed)
                if (batch != null && ReferenceEquals(_providerBatchCache.Value, batch) && batch.Depth > 0)
                {
                    batch.SonarrSeries = scanned; batch.SonarrFp = fp; batch.SonarrCold = false;
                    batch.SonarrEpisodes = new Dictionary<int, List<JToken>>();
                }
                seriesListing = scanned;
            }
            var seriesHits = new List<int>();
            foreach (var (sid, norm) in seriesListing)
            {
                if (norm.Length == 0) continue;
                if (string.Equals(norm, folder, StubRegistry.PathCmp) || folder.StartsWith(norm + "/", StubRegistry.PathCmp))
                {
                    if (!seriesHits.Contains(sid)) seriesHits.Add(sid);
                }
            }
            if (seriesHits.Count > 1)
            {
                _log.LogInformation("Archive on Delete: {Title} - several Sonarr series match {Folder}; no provider link (manual restore stays supported)", entry.Title, folder);
                return (null, null, false, true);
            }
            if (seriesHits.Count == 0) return (null, null, false, true);
            var seriesId = seriesHits[0];
            var matched = (int?)null;
            // The item may be gone - the recorded SxxEyy stand in.
            var wantSeason = item != null ? GetSeason(item) : RecordedEpisodeNumbers(entry).season;
            var wantEpisode = item != null ? GetEpisodeNumber(item) : RecordedEpisodeNumbers(entry).episode;
            List<JToken> episodes;
            var b = _providerBatchCache.Value;
            if (b != null && b.SonarrEpisodes.TryGetValue(seriesId, out episodes)) { /* batch cache hit */ }
            else
            {
                // Scan OUTSIDE any lock; publish only into THIS flow's batch, and only
                // while its scope is still open (never into a scope that ended mid-scan).
                var scanned = new List<JToken>();
                ScanSonarrEpisodes(url, key, seriesId, scanned); // throws -> nothing cached
                if (b != null && ReferenceEquals(_providerBatchCache.Value, b) && b.Depth > 0 && !b.SonarrEpisodes.ContainsKey(seriesId))
                    b.SonarrEpisodes[seriesId] = scanned;
                episodes = scanned;
            }
            foreach (var ep in episodes)
            {
                if (ep["seasonNumber"]?.Value<int>() == wantSeason && ep["episodeNumber"]?.Value<int>() == wantEpisode) { matched = ep["id"]?.Value<int>(); }
            }
            if (matched == null) return (seriesId, null, false, true);
            // Path verification when the episode file path is knowable. Live Sonarr
            // contract: episodeFileId is a SINGULAR int on the episode resource
            // (0 = no file); the nested episodeFile object only appears on
            // single-episode responses. There is no episodeFileIds array.
            var epTok = episodes.FirstOrDefault(e => e["id"]?.Value<int>() == matched);
            var fid = epTok?["episodeFileId"]?.Value<int>();
            if (fid == 0) fid = null;
            if (fid == null) fid = epTok?["episodeFile"]?["id"]?.Value<int>();
            var fpath = epTok?["episodeFile"]?["path"]?.Value<string>();
            if (fpath == null && fid != null)
            {
                fpath = JObject.Parse(GetJson(url + "/api/v3/episodefile/" + fid, key))["path"]?.Value<string>();
            }
            if (fpath != null && !string.Equals(NormalizePath(fpath), NormalizePath(entry.Path), StubRegistry.PathCmp))
                return (seriesId, null, false, true); // recorded file does not match the archived path: refuse to guess
            var ids = new List<int> { matched.Value };
            // shared multi-episode file? other episodes referencing the same file id
            if (fid != null)
                foreach (var e2 in episodes)
                {
                    if (e2["id"]?.Value<int>() == matched) continue;
                    var f2 = e2["episodeFileId"]?.Value<int>();
                    if (f2 == null) f2 = e2["episodeFile"]?["id"]?.Value<int>();
                    if (f2 == fid) return (seriesId, null, true, true);
                }
            return (seriesId, ids, false, true);
        }
        catch (Exception ex) { _log.LogDebug(ex, "Archive on Delete: Sonarr episode lookup failed (archive itself succeeded)"); return (null, null, false, false); }
    }

    /// <summary>Full series listing into `into` (batch-scope cache fill AND fresh reads).
    /// ONE request, no pagination - the endpoints ignore pageSize/page (see
    /// ScanRadarrListing), so paginating would only repeat identical requests.</summary>
    private void ScanSonarrSeries(string url, string key, List<(int Id, string NormPath)> into)
    {
        into.Clear();
        var arr = JArray.Parse(GetJson(url + "/api/v3/series", key));
        foreach (var s in arr)
        {
            var sp = s["path"]?.Value<string>();
            var sid = s["id"]?.Value<int>();
            if (sp == null || sid == null) continue;
            var norm = NormalizePath(sp);
            if (norm.Length == 0) continue;
            into.Add((sid.Value, norm));
        }
    }

    /// <summary>Every episode of one series into `into` (batch-scope cache fill AND fresh
    /// reads), so match AND shared-file detection reuse one scan for the whole batch.</summary>
    private void ScanSonarrEpisodes(string url, string key, int seriesId, List<JToken> into)
    {
        into.Clear();
        into.AddRange(JArray.Parse(GetJson(url + "/api/v3/episode?seriesId=" + seriesId, key)));
    }

    /// <summary>Only a DEFINITELY real file (inspected as NotStub) counts as a
    /// restoration. Ambiguous (unreadable, or small unsigned) and stub-like files are
    /// never "restored" - the entry keeps its state and a later pass decides.</summary>
    private static bool IsDefinitelyReal(string path) => StubFormat.Inspect(path).Kind == StubFormat.Kind.NotStub;

    private static int? GetSeason(BaseItem item) => item is Episode ep ? ep.ParentIndexNumber : null;
    private static int? GetEpisodeNumber(BaseItem item) => item is Episode ep ? ep.IndexNumber : null;

    /// <summary>The season/episode numbers RECORDED in the entry
    /// (the SxxEyy from EpisodeText) - they stand in for the Jellyfin item's own numbers
    /// when the item is gone. (null, null) = unparseable: exact identity unverifiable.</summary>
    private static (int? season, int? episode) RecordedEpisodeNumbers(StubEntry entry)
    {
        var m = System.Text.RegularExpressions.Regex.Match(entry.EpisodeText ?? "", @"S(\d+)\s*E(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!m.Success) return (null, null);
        return (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
    }

    /// <summary>Flip Sonarr monitoring (episode level). Full-object GET-modify-PUT,
    /// targeted EpisodeSearch with the recorded ids when asked. null = success.</summary>
    private string UpdateSonarrMonitored(StubEntry entry, bool monitored, string episodeIdsCsv, bool triggerSearch)
    {
        if (!TrySonarrConfig(out var url, out var key)) return "Sonarr not configured";
        var ids = (episodeIdsCsv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => int.TryParse(x, out var v) ? v : (int?)null).Where(v => v != null).Select(v => v.Value).ToList();
        if (ids.Count == 0) return "No Sonarr episode ids recorded";
        try
        {
            foreach (var id in ids)
            {
                var err = SetMonitored("Sonarr", url, key, "episode", id, monitored);
                if (err != null) return err;
            }
            if (triggerSearch)
            {
                var serr = PostSearchCommand(url, key, "EpisodeSearch", "episodeIds", ids.ToArray());
                if (serr != null) return "Re-marked monitored, but " + serr;
            }
            return null;
        }
        catch (Exception ex) { return "Sonarr update failed: " + ex.Message; }
    }

    /// <summary>Operator resolution of a journal corruption lockout: journal.json must
    /// exist again and deserialize (restored by hand from the .corrupt- copy if needed)
    /// before the lock is lifted - same model as the registry.</summary>
    public bool ResolveJournalCorruption()
    {
        var ok = StubJournal.Resolve(JournalPath());
        if (ok) _journalCorrupted = false; // this instance's view follows the operator's resolution
        return ok;
    }

    private string GetJson(string url, string key)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("X-Api-Key", key);
        using var resp = Send(req); // responses are disposed (connection hygiene)
        resp.EnsureSuccessStatusCode();
        return resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
    }
}
