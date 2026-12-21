using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ArchiveOnDelete;

/// <summary>
/// Management API. Everything here is admin-only: candidates reveal library
/// titles and filesystem paths, the registry reveals watcher names, and every
/// write is destructive. Anonymous and ordinary-user callers get 401/403.
/// </summary>
[Authorize(Roles = "Administrator")]
[Route("/ArchiveOnDelete")]
public class StubController : ControllerBase
{
    private readonly StubService _svc;
    private readonly StubRegistry _registry;
    private readonly ILogger<StubController> _log;

    public StubController(StubService svc, StubRegistry registry, ILogger<StubController> log)
    {
        _svc = svc; _registry = registry; _log = log;
    }

    public class ItemRequest { public string ItemId { get; set; } }
    public class BatchRequest { public List<string> ItemIds { get; set; } = new(); }

    /// <summary>Archivable items (watched only, or all with ?all=true). Movies always; episodes/generic video per config.</summary>
    [HttpGet("Candidates")]
    public ActionResult<object> Candidates([FromQuery] bool all = false)
    {
        var list = _svc.GetCandidates(!all);
        return Ok(new { count = list.Count, items = list });
    }

    /// <summary>Registry of archived/restored/deleted entries (all media kinds).
    /// Reconciles first (idempotent, admin-only): the dashboard refresh then always
    /// shows the CURRENT file/registry truth - restoration markers clear without a
    /// server restart once the real file is back.</summary>
    [HttpGet("List")]
    public ActionResult<object> List()
    {
        try { _svc.Reconcile(); } catch { /* listing must never fail on reconciliation */ }
        return Ok(new { entries = _registry.Snapshot() });
    }

    /// <summary>Archive one item (replace file with stub, keep Jellyfin item + history).</summary>
    [HttpPost("Stub")]
    public ActionResult<object> Stub([FromBody] ItemRequest req)
    {
        var (ok, msg) = _svc.StubItem(req?.ItemId);
        _log.LogInformation("Archive on Delete API stub {Ok}: {Msg}", ok, msg);
        return ok ? Ok(new { ok = true, message = msg }) : BadRequest(new { ok = false, message = msg });
    }

    [HttpPost("StubBatch")]
    public ActionResult<object> StubBatch([FromBody] BatchRequest req)
    {
        var results = (req?.ItemIds ?? new List<string>()).Select(id => { var (ok, msg) = _svc.StubItem(id); return new { itemId = id, ok, message = msg }; }).ToList();
        return Ok(new { ok = results.All(r => r.ok), results });
    }

    /// <summary>Remove the stub file so the real file can be restored (drops stub at recorded path).</summary>
    [HttpPost("Unstub")]
    public ActionResult<object> Unstub([FromBody] ItemRequest req)
    {
        var (ok, msg) = _svc.UnstubItem(req?.ItemId, Plugin.Config.RemonitorOnUnstub);
        _log.LogInformation("Archive on Delete API unstub {Ok}: {Msg}", ok, msg);
        return ok ? Ok(new { ok = true, message = msg }) : BadRequest(new { ok = false, message = msg });
    }

    /// <summary>Re-request a really-deleted (tombstoned) title; Radarr re-mark for movies when configured.</summary>
    [HttpPost("Reacquire")]
    public ActionResult<object> Reacquire([FromBody] ItemRequest req)
    {
        var (ok, msg) = _svc.Reacquire(req?.ItemId);
        _log.LogInformation("Archive on Delete API reacquire {Ok}: {Msg}", ok, msg);
        return ok ? Ok(new { ok = true, message = msg }) : BadRequest(new { ok = false, message = msg });
    }

    /// <summary>Explicitly and permanently remove an archived title: stub file gone, tombstone kept
    /// for re-request. The native delete path reaches the same purge on a SECOND delete of a
    /// verified stub - this endpoint is the explicit one-shot version.</summary>
    [HttpPost("Purge")]
    public ActionResult<object> Purge([FromBody] ItemRequest req)
    {
        var (ok, msg) = _svc.PurgeItem(req?.ItemId);
        _log.LogInformation("Archive on Delete API purge {Ok}: {Msg}", ok, msg);
        return ok ? Ok(new { ok = true, message = msg }) : BadRequest(new { ok = false, message = msg });
    }

    /// <summary>Clear corruption lockouts after the operator restored/replaced
    /// registry.json and/or journal.json. Each lock lifts only when its file is
    /// valid again; the response reports what was actually resolved.</summary>
    [HttpPost("ResolveCorruption")]
    public ActionResult<object> ResolveCorruption()
    {
        var reg = _registry.ResolveCorruption();
        var jrn = _svc.ResolveJournalCorruption();
        return (reg || jrn)
            ? Ok(new { ok = true, registry = reg, journal = jrn })
            : BadRequest(new { ok = false, message = "registry.json / journal.json still missing or unreadable - restore them from the .corrupt- copies first" });
    }

    [HttpGet("Status")]
    public async Task<ActionResult<object>> Status()
    {
        var seerr = await _svc.SeerrStatusAsync().ConfigureAwait(false);
        return Ok(new
    {
        plugin = "Archive on Delete " + (typeof(Plugin).Assembly.GetName().Version?.ToString(3) ?? "1.0.1"),
        stubbed = _registry.CountByState("stubbed"),
        tombstoned = _registry.CountByState("deleted"),
        requireWatched = Plugin.Config.RequireWatched,
        stubOnDelete = Plugin.Config.StubOnDelete,
        stubEpisodes = Plugin.Config.StubEpisodes,
        stubOtherVideo = Plugin.Config.StubOtherVideo,
        autoStubDaysOld = Plugin.Config.AutoStubDaysOld,
        enabledLibraries = Plugin.Config.EnabledLibraryIds ?? "",
        restoreOnPlayback = Plugin.Config.RestoreOnPlayback,
        badge = Plugin.Config.BadgeEnabled,
        radarrConfigured = !string.IsNullOrWhiteSpace(Plugin.Config.RadarrUrl),
        seerr
        });
    }

    /// <summary>Support diagnostics: in-memory ring buffer (max 100 events / 24 h, cleared
    /// on restart). Privacy-bounded by construction - predefined event codes and safe
    /// numeric values only, never titles, paths, identifiers, credentials or raw errors.
    /// Admin-only like everything else in this controller.</summary>
    [HttpGet("Diagnostics")]
    public ActionResult<object> Diagnostics()
        => Ok(new
        {
            plugin = typeof(Plugin).Assembly.GetName().Version?.ToString(3) ?? "unknown",
            jellyfin = SafeVersion(typeof(MediaBrowser.Controller.Library.ILibraryManager).Assembly),
            events = DiagnosticsLog.Snapshot()
        });

    [HttpPost("Diagnostics/Clear")]
    public ActionResult<object> DiagnosticsClear()
    {
        DiagnosticsLog.Clear();
        return Ok(new { ok = true });
    }

    /// <summary>Manual, strictly cosmetic indicator repair (admin-only by the class
    /// gate): re-derives plugin-owned markers/badges and strips stale ones. Honest
    /// outcome counts for the dashboard summary.</summary>
    [HttpPost("RepairIndicators")]
    public ActionResult<object> RepairIndicators()
    {
        var r = _svc.RepairIndicators();
        return Ok(new { ok = true, @checked = r.Checked, repaired = r.Repaired, partial = r.Partial, unresolved = r.Unresolved, message = r.Message });
    }

    private static string SafeVersion(System.Reflection.Assembly a)
    {
        try { return a.GetName().Version?.ToString(2) ?? "unknown"; }
        catch { return "unknown"; }
    }
}