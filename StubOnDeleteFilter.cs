using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ArchiveOnDelete;

/// <summary>
/// Archive-on-delete. Authorization mirrors Jellyfin's own LibraryController.DeleteItem /
/// DeleteItems: NOT admin-only -
/// any authenticated user, resolved server-side, user-scoped item lookup, item.CanDelete(user).
/// Archive on Delete never archives what the caller could not delete anyway: unauthenticated,
/// inaccessible, unscoped or CanDelete-failing requests fall through so the core
/// produces its own 401/403/404 exactly as without Archive on Delete. API-key callers are
/// handled like upstream (no user, unscoped lookup, CanDelete skipped).
///
/// Inside archive scope (enabled libraries, or legacy kind toggles):
///   delete eligible video             -> archived as stub (204) - watched or not unless the
///                                        optional RequireWatched gate is on (off by default)
///   repeat delete on a VERIFIED archive -> purges the stub AND removes the library entry
///                                        entry-only (204; tombstoned, re-requestable; no 3rd
///                                        delete). A tombstoned/missing-file retry removes the
///                                        leftover entry entry-only - never the native delete.
///                                        Real media is NEVER purged: the placeholder signature
///                                        AND the recorded op-id must match the registry record
///                                        (re-verified under the per-file lock), else refused.
///   unwatched with RequireWatched on  -> refused 409, file kept
///   playing / uncertain / corrupt     -> refused (409/500), file kept (fail closed)
///   series/season containers          -> batch: every eligible episode is archived
///                                        through the existing per-file flow; the container
///                                        item itself is never really deleted. An
///                                        all-archived container/selection purges its eligible
///                                        stubs instead; a mixed selection preserves stubs
/// Bulk DELETE /Items?ids=...          -> per-item batch (same gates, honest summary) when
///                                        anything is in scope; never a native fall-through.
///                                         The mode rule is decided BEFORE any file is touched:
///                                        all regular -> archive; mixed -> archive the regular
///                                        videos and PRESERVE stubs; all archived -> purge the
///                                        eligible stubs. Real media is never permanently
///                                        deleted here, and one file never gets two actions
///                                        (archive + purge) within a single request.
/// Outside scope / excluded / file CONFIRMED absent (not tombstoned) -> normal Jellyfin behavior;
/// unreachable/uncertain storage -> refused (fail closed). Route matching
/// covers every native variation (trailing slash included).
/// Permanent removal: a second delete of a verified archive purges it, or the admin API
/// POST /ArchiveOnDelete/Purge. A placeholder YOUNGER than MinStubAge (60s) is never
/// purged - a delayed HTTP retry of the first delete (client timeout -> retry) would
/// otherwise destroy the very placeholder it caused. Beyond the gate a retry stays
/// indistinguishable from an intended second delete - unavoidable without a
/// client-side idempotency key.
/// </summary>
public class StubOnDeleteFilter : IAsyncActionFilter
{
    /// <summary>A5: minimum age of a stub before a second delete may purge it. Test
    /// seam: set to TimeSpan.Zero to disable the gate.</summary>
    public static TimeSpan MinStubAge = TimeSpan.FromSeconds(60);

    /// <summary>True when the registry stamp says the stub is younger than MinStubAge.
    /// A missing or unparseable stamp is NOT evidence of youth (allow): the record
    /// predates the field or was hand-edited - fail open on the age gate (the purge
    /// itself still re-verifies signature + op-id under the per-file lock).
    /// INTERNAL SHARED GATE: StubService enforces the same gate at the purge layer
    /// (PurgeItemForUser backstop + ArchiveContainer purge-mode veto) so container,
    /// bulk and single delete paths cannot diverge on it.</summary>
    internal static bool IsTooYoung(string stubbedAt)
    {
        var min = MinStubAge;
        if (min <= TimeSpan.Zero) return false;
        if (string.IsNullOrWhiteSpace(stubbedAt)) return false;
        if (!DateTime.TryParse(stubbedAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var dt)) return false;
        if (dt.Kind == DateTimeKind.Unspecified) dt = DateTime.SpecifyKind(dt, DateTimeKind.Utc); // the writer always stamps UTC
        return DateTime.UtcNow - dt < min;
    }
    // The native route (LibraryController.DeleteItem,
    // [HttpDelete("Items/{itemId}")]) ALSO answers trailing-slash URLs - verified live on
    // the installed  (DELETE /Items/{id}/ reaches the action; binder 400 vs route
    // 404 probe). The old $-anchor let /Items/{id}/ slip past interception into a native
    // delete. Case-insensitive already covered /items/{ID}.
    private static readonly Regex DeleteItemRoute =
        new(@"^/Items/([0-9a-fA-F-]{32,36})/?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex BulkDeleteRoute =
        new(@"^/Items/?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private enum VerdictKind { NotApplicable, Stub, Refused, Indeterminate, Purge, ArchiveContainer, EntryRemove }
    private sealed class Verdict
    {
        public VerdictKind Kind;
        public string Name;
        public string Path;
        public string ItemId;
        public MediaBrowser.Controller.Entities.BaseItem Item;
        public string Message;
        public int Status = 409;
        public Verdict(VerdictKind kind, string name = null, string path = null, string itemId = null, string message = null, int status = 409)
        { Kind = kind; Name = name; Path = path; ItemId = itemId; Message = message; Status = status; }
        public Verdict WithItem(MediaBrowser.Controller.Entities.BaseItem item) { Item = item; return this; }
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        if (!HttpMethods.IsDelete(http.Request.Method)) { await next(); return; }
        var pathValue = http.Request.Path.HasValue ? http.Request.Path.Value : string.Empty;
        var svc = http.RequestServices.GetRequiredService<StubService>();
        var log = http.RequestServices.GetRequiredService<ILogger<StubOnDeleteFilter>>();
        log.LogDebug("Archive on Delete delete-filter: {Method} {Path} authed={Authed} authType={AuthType}",
            http.Request.Method, pathValue, http.User?.Identity?.IsAuthenticated, http.User?.Identity?.AuthenticationType);

        // Bulk DELETE /Items?ids=a,b,c (native route: [FromQuery] comma-delimited ids).
        // When anything must not reach the native delete, the whole request is handled
        // as a batch with the SAME per-file logic (containers expand into their eligible
        // episodes); skipped/failed/out-of-scope targets are reported honestly.: the
        // mode rule lives in RunBulk - decided BEFORE any mutation, one file never gets two
        // actions (archive + purge) in one request, real media is never permanently deleted.
        if (BulkDeleteRoute.IsMatch(pathValue) && svc.Cfg.StubOnDelete)
        {
            // Parse the bulk ids ONCE: the gate and the batch share one array.
            var ids = (http.Request.Query["ids"].ToString() ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var blocked = BulkBlocked(svc, http, ids);
            if (blocked.Count > 0)
            {
                context.Result = RunBulk(svc, http, log, ids);
                return;
            }
            await next();
            return;
        }
        var match = DeleteItemRoute.Match(pathValue);
        if (!match.Success || !svc.Cfg.StubOnDelete) { await next(); return; }
        var itemId = match.Groups[1].Value;
        log.LogInformation("Archive on Delete delete-filter matched {ItemId}", itemId);

        Verdict verdict;
        try { verdict = Evaluate(http, svc, itemId); }
        catch (Exception ex)
        {
            log.LogError(ex, "Archive on Delete: delete interception probe threw for {ItemId}", itemId);
            verdict = new Verdict(VerdictKind.Indeterminate, itemId: itemId,
                message: "Archive on Delete could not verify this item's archive state - delete aborted to protect the file. Check the server log.", status: 500);
        }

        switch (verdict.Kind)
        {
            case VerdictKind.NotApplicable:
                await next();
                return;

            case VerdictKind.Refused:
                log.LogWarning("Archive on Delete: delete refused for '{Name}': {Message}", verdict.Name ?? itemId, verdict.Message);
                context.Result = new ObjectResult("Archive on Delete: " + verdict.Message) { StatusCode = verdict.Status };
                return;

            case VerdictKind.Indeterminate:
                log.LogError("Archive on Delete: cannot verify archive state for {ItemId} - delete refused (fail closed)", itemId);
                context.Result = new ObjectResult(verdict.Message ?? "Archive on Delete could not verify this item's archive state - delete aborted to protect the file. Check the server log.")
                { StatusCode = StatusCodes.Status500InternalServerError };
                return;

            case VerdictKind.EntryRemove:
                // Tombstoned retry: entry-only removal, never native fall-through.
                if (svc.RemoveEntryOnly(verdict.Item))
                {
                    log.LogInformation("Archive on Delete: tombstoned item '{Name}' - leftover entry removed (entry-only)", verdict.Name);
                    context.Result = new StatusCodeResult(StatusCodes.Status204NoContent);
                }
                else
                {
                    log.LogWarning("Archive on Delete: tombstoned item '{Name}' - entry removal did not complete; entry kept", verdict.Name);
                    context.Result = new ObjectResult("Archive on Delete: the library entry for '" + verdict.Name + "' could not be removed - kept. Retry the delete.")
                    { StatusCode = StatusCodes.Status500InternalServerError };
                }
                return;

            case VerdictKind.Purge:
                // A verified archive purges here - the purge
                // logic re-verifies signature + op-id under the per-file lock and tombstones the
                // record. Native delete permissions were already checked (Authorize); no admin.
                try
                {
                    var (ok, message) = svc.PurgeItemForUser(verdict.ItemId, CurrentInitiator(http));
                    if (ok)
                    {
                        // Purged: the stub file is gone and the registry entry is tombstoned
                        // (re-requestable by path). Remove the library entry directly, entry-only
                        // (DeleteFileLocation=false): Jellyfin's own delete resolves delete paths
                        // that can include the containing directory, so we never hand a purged item
                        // to native file-removing delete. No filesystem operation happens here.
                        if (svc.RemoveEntryOnly(verdict.Item))
                        {
                            log.LogInformation("Archive on Delete: repeat delete on verified archive '{Name}' - purged (tombstoned, re-requestable), entry removed", verdict.Name);
                            context.Result = new StatusCodeResult(StatusCodes.Status204NoContent);
                        }
                        else
                        {
                            // Purge succeeded (tombstoned) but the entry stayed - report honestly.
                            // A retry is safe: the tombstoned/missing-file path removes the entry entry-only.
                            log.LogWarning("Archive on Delete: '{Name}' purged but entry removal did not complete - entry kept; retry the delete to finish", verdict.Name);
                            context.Result = new ObjectResult("Archive on Delete: '" + verdict.Name + "' was purged (tombstoned, re-requestable) but its library entry could not be removed - entry kept. Retry the delete to finish.")
                            { StatusCode = StatusCodes.Status500InternalServerError };
                        }
                        return;
                    }
                    else
                    {
                        log.LogWarning("Archive on Delete: purge refused for '{Name}': {Message}", verdict.Name, message);
                        context.Result = new ObjectResult("Archive on Delete: " + message) { StatusCode = StatusCodes.Status409Conflict };
                    }
                }
                catch (Exception ex)
                {
                    log.LogError(ex, "Archive on Delete: purge threw for '{Name}' - keeping file", verdict.Name);
                    context.Result = new ObjectResult("Archive on Delete: could not purge '" + verdict.Name + "' - delete aborted, file kept")
                    { StatusCode = StatusCodes.Status500InternalServerError };
                }
                return;

            case VerdictKind.Stub:
                try
                {
                    var (ok, message) = svc.StubItemCoreForUser(verdict.Item, CurrentInitiator(http));
                    if (ok && StubService.IsPersistPending(message))
                    {
                        log.LogWarning("Archive on Delete: delete intercepted for '{Name}' - file replaced but {Message}", verdict.Name, message);
                        context.Result = new ObjectResult("Archive on Delete: " + message + " The file WAS replaced with a stub - it was NOT kept; startup recovery will reconcile the registry.")
                        { StatusCode = StatusCodes.Status200OK };
                    }
                    else if (ok)
                    {
                        log.LogInformation("Archive on Delete: delete intercepted for '{Name}' - archived as stub instead", verdict.Name);
                        context.Result = new StatusCodeResult(StatusCodes.Status204NoContent);
                    }
                    else
                    {
                        log.LogError("Archive on Delete: delete intercepted for '{Name}' but archiving failed: {Message}", verdict.Name, message);
                        context.Result = new ObjectResult(message) { StatusCode = StatusCodes.Status500InternalServerError };
                    }
                }
                catch (Exception ex)
                {
                    log.LogError(ex, "Archive on Delete: delete intercepted for '{Name}' but stubbing threw - keeping file", verdict.Name);
                    context.Result = new ObjectResult("Archive on Delete: could not archive '" + verdict.Name + "' - delete aborted, file kept")
                    { StatusCode = StatusCodes.Status500InternalServerError };
                }
                return;

            case VerdictKind.ArchiveContainer:
                try
                {
                    // A single container delete is its own selection - allowPurge: the
                    // container purges only when ALL its eligible children are verified stubs
                    var (a, al, pu, sk, fl, pp) = svc.ArchiveContainer(verdict.Item, CurrentInitiator(http), allowPurge: true);
                    var cname = verdict.Name ?? itemId;
                    var nothingManaged = a == 0 && al == 0 && pu == 0;
                    if (ContainerBatchClean(a, al, sk, fl, pp))
                    {
                        // Fully clean batch (nothing skipped/failed/pending/kept): remove the
                        // container's library entries entry-only (DeleteFileLocation=false).
                        // No filesystem operation of any kind happens here - directories
                        // (empty or not) are left exactly as they are.
                        // The entry-only container delete cascades descendant entry removal
                        // inside Jellyfin - never discard a descendant whose media reappeared.
                        // The descendant safety check is centralized inside RemoveEntryOnly
                        // (action time); the failure-path re-check below only refines the
                        // message - no extra enumeration on the happy path.
                        if (svc.RemoveEntryOnly(verdict.Item))
                        {
                            // Verified: DeleteFileLocation=false cascades the DB-entry removal to
                            // every recursive descendant with per-child ItemRemoved events and does
                            // normal internal-metadata cleanup; NO media file is ever deleted here.
                            log.LogInformation("Archive on Delete: '{Name}' container clean ({A} archived, {Pu} purged) - entries removed (entry-only, descendant cascade)", cname, a, pu);
                            context.Result = new StatusCodeResult(StatusCodes.Status204NoContent);
                        }
                        else if (svc.HasRestoredDescendant(verdict.Item))
                        {
                            log.LogWarning("Archive on Delete: '{Name}' clean batch but descendant media reappeared - container entries kept", cname);
                            context.Result = new ObjectResult("Archive on Delete: '" + cname + "' - media reappeared under this container; its entries were kept. Delete again to re-archive.")
                            { StatusCode = StatusCodes.Status409Conflict };
                        }
                        else
                        {
                            log.LogWarning("Archive on Delete: '{Name}' clean batch but container entry removal failed - entry kept; retry the delete", cname);
                            context.Result = new ObjectResult("Archive on Delete: '" + cname + "' was fully processed but its library entries could not be removed - kept. Retry the delete to finish.")
                            { StatusCode = StatusCodes.Status500InternalServerError };
                        }
                        return;
                    }
                    if (nothingManaged)
                    {
                        context.Result = new ObjectResult("Archive on Delete: '" + cname + "' has no episodes eligible for archiving - nothing was deleted. " +
                            (sk.Count > 0 ? "Skipped: " + string.Join(" | ", sk) : "No child episodes found."))
                        { StatusCode = StatusCodes.Status409Conflict };
                    }
                    else if (al == 0 && sk.Count == 0 && fl.Count == 0 && pp.Count == 0)
                    {
                        log.LogInformation("Archive on Delete: '{Name}' delete batched - {A} archived, {Pu} purged, container preserved", cname, a, pu);
                        context.Result = new StatusCodeResult(StatusCodes.Status204NoContent);
                    }
                    // al > 0 (kept already-archived children) falls through to the 200 summary:
                    // the same fact at top level is honestly reported, never a silent 204.
                    else
                    {
                        var parts = new List<string>();
                        if (a > 0) parts.Add("archived " + a + " episode(s)");
                        if (pu > 0) parts.Add("purged " + pu + " verified stub(s) - tombstoned, re-requestable");
                        if (al > 0) parts.Add("kept " + al + " already-archived");
                        var summary = "Archive on Delete: '" + cname + "' - " + string.Join(", ", parts) +
                            (sk.Count > 0 ? "; skipped: " + string.Join(" | ", sk) : "") +
                            (fl.Count > 0 ? "; failed: " + string.Join(" | ", fl) : "") +
                            (pp.Count > 0 ? "; persistence pending: " + string.Join(" | ", pp) : "") +
                            ". The season/series entry, its metadata and the episodes' watch history are preserved; skipped/failed episodes keep their files and were NOT deleted.";
                        context.Result = new ObjectResult(summary) { StatusCode = StatusCodes.Status200OK };
                    }
                }
                catch (Exception ex)
                {
                    log.LogError(ex, "Archive on Delete: container batch for '{Name}' threw - nothing deleted", verdict.Name);
                    context.Result = new ObjectResult("Archive on Delete: could not process '" + verdict.Name + "' - delete aborted, no files touched")
                    { StatusCode = StatusCodes.Status500InternalServerError };
                }
                return;
        }
    }

    /// <summary>User id claim candidates in priority order. Jellyfin (v12.4 source-verified:
    /// InternalClaimTypes.UserId + CustomAuthenticationHandler) puts the user GUID in the
    /// internal "Jellyfin-UserId" claim while ClaimTypes.Name carries the USERNAME, so a bare
    /// name must never be mistaken for an id.</summary>
    private static readonly string[] UserIdClaims = { "Jellyfin-UserId", ClaimTypes.NameIdentifier, "UserId", "Id" };

    private static string FirstClaimValue(HttpContext http, string[] types)
    {
        foreach (var t in types)
        {
            var v = http.User?.FindFirst(t)?.Value;
            if (!string.IsNullOrWhiteSpace(v)) return v!;
        }
        return null;
    }

    private static Initiator CurrentInitiator(HttpContext http)
    {
        var id = FirstClaimValue(http, UserIdClaims);
        if (id != null)
        {
            // A custom auth proxy may put a username (not a GUID) in an id claim -
            // it stays a USER identity and is resolved (or refused) like any other.
            if (Guid.TryParse(id, out var g)) return Initiator.FromUser(g.ToString());
            return Initiator.FromUser(id);
        }
        return IsApiKey(http) ? Initiator.ApiKey : Initiator.Anonymous;
    }

    /// <summary>API-key caller detection: Jellyfin.Api.dll ships
    /// ClaimsPrincipalExtensions.GetIsApiKey(ClaimsPrincipal), but plugins must not reference
    /// the web assembly, so its claim/scheme checks are replicated here.</summary>
    private static bool IsApiKey(HttpContext http)
    {
        var identity = http.User?.Identity;
        if (identity == null || !identity.IsAuthenticated) return false;
        if ((identity.AuthenticationType ?? "").Contains("ApiKey", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var t in new[] { "Jellyfin-IsApiKey", "IsApiKey", "ApiKey" })
            if (bool.TryParse(http.User.FindFirst(t)?.Value, out var v) && v) return true;
        return false;
    }

    private enum AuthOutcome { Authorized, Denied, ProbeFailed }
    private sealed class AuthResult
    {
        public AuthOutcome Outcome;
        public BaseItem Item;
        public User User;
        public string Reason;
    }

    /// <summary>Native authorization replica (LibraryController.DeleteItem/DeleteItems):
    /// resolve caller, user-scoped lookup, CanDelete - with the distinction
    /// DENIED means "the core would refuse this anyway" (fall through, core
    /// 401/403/404); PROBE FAILED means we could not establish permissions at all, so
    /// the request must NOT fall through to destructive native deletion (refuse instead).</summary>
    private static AuthResult Authorize(HttpContext http, StubService svc, string itemId)
    {
        var identity = http.User?.Identity;
        if (identity == null || !identity.IsAuthenticated) return new AuthResult { Outcome = AuthOutcome.Denied, Reason = "no identity" };
        if (!Guid.TryParse(itemId, out var guid)) return new AuthResult { Outcome = AuthOutcome.Denied, Reason = "bad guid " + itemId };

        User user = null;
        if (!IsApiKey(http))
        {
            var uid = FirstClaimValue(http, UserIdClaims);
            if (string.IsNullOrWhiteSpace(uid)) return new AuthResult { Outcome = AuthOutcome.Denied, Reason = "no uid claim among [" + string.Join(",", UserIdClaims) + "]" };
            try
            {
                if (Guid.TryParse(uid, out var ug)) user = svc.FindUser(ug);
                else user = svc.FindUserByName(uid!); // 13-style principals may carry a username
            }
            catch { return new AuthResult { Outcome = AuthOutcome.ProbeFailed, Reason = "user lookup threw (uid=" + uid + ")" }; }
            if (user == null) return new AuthResult { Outcome = AuthOutcome.Denied, Reason = "no user matches uid=" + uid };
        }
        BaseItem item;
        try { item = svc.FindItemUserScoped(guid, user); }
        catch { return new AuthResult { Outcome = AuthOutcome.ProbeFailed, Reason = "item lookup threw (id=" + itemId + ")" }; }
        if (item == null) return new AuthResult { Outcome = AuthOutcome.Denied, Reason = "item not found user-scoped (id=" + itemId + ", user=" + (user?.Username ?? "-") + ")" }; // forged/inaccessible -> core 404
        if (user != null)
        {
            bool can;
            try { can = item.CanDelete(user); }
            catch { return new AuthResult { Outcome = AuthOutcome.ProbeFailed, Reason = "CanDelete threw" }; }
            if (!can) return new AuthResult { Outcome = AuthOutcome.Denied, Reason = "CanDelete false (user=" + user.Username + ")" }; // core 401
        }
        return new AuthResult { Outcome = AuthOutcome.Authorized, Item = item, User = user };
    }

    /// <summary>Ids from a bulk DELETE ?ids=... that must NOT reach the native delete (they
    /// are handled as a batch with the same per-file gates; a failed authorization probe blocks
    /// the whole bulk, fail closed).</summary>
    private static List<string> BulkBlocked(StubService svc, HttpContext http, string[] ids)
    {
        var blocked = new List<string>();
        foreach (var id in ids)
            if (InArchiveScope(svc, http, id)) blocked.Add(id);
        return blocked;
    }

    /// <summary>The  bulk batch (extracted so the mode rule is regression-testable):
    /// phase 1 evaluates and classifies EVERY target READ-ONLY (containers expand through
    /// ContainerAllArchived), phase 2 acts on the decided mode - all regular: archive;
    /// mixed: archive regulars and PRESERVE stubs; all archived: purge the eligible stubs.
    /// seenPaths + the pre-request classification guarantee one file never gets two actions
    /// (archive + purge) within a single request.
    /// Purge-only mode must be POSITIVELY established - a Refused or
    /// Indeterminate target (protected/skipped/unverifiable) vetoes it and the stubs are
    /// KEPT. A NotApplicable target is not an archive target at all (out of scope, wrong
    /// kind, denied, or already gone): a request that is ENTIRELY out of scope rides the
    /// native delete, but once anything in the selection IS in scope the batch is decided
    /// as a whole and such targets are LEFT IN PLACE (reported honestly in the summary).</summary>
    private static IActionResult RunBulk(StubService svc, HttpContext http, ILogger<StubOnDeleteFilter> log, string[] ids)
    {
        var evals = new List<(string Id, Verdict V)>();
        foreach (var id in ids)
        {
            Verdict v;
            try { v = Evaluate(http, svc, id); }
            catch (Exception ex)
            {
                log.LogError(ex, "Archive on Delete: bulk probe threw for {ItemId} - treating as indeterminate", id);
                v = new Verdict(VerdictKind.Indeterminate, itemId: id, message: "archive state could not be verified");
            }
            evals.Add((id, v));
        }
        // phase 1: the mode decision - from the PRE-REQUEST state only, before any mutation
        int regular = 0, archivedSel = 0, blocked = 0;
        foreach (var (id, v) in evals)
        {
            switch (v.Kind)
            {
                case VerdictKind.Stub: regular++; break;
                case VerdictKind.Purge: archivedSel++; break;
                // A protected, skipped or unverifiable target makes
                // the selection mixed - it is NOT archived by this request, so existing
                // stubs must be KEPT unless the whole selection is positively archived.
                case VerdictKind.Refused:
                case VerdictKind.Indeterminate: blocked++; break;
                case VerdictKind.ArchiveContainer:
                    if (svc.ContainerAllArchived(v.Item, CurrentInitiator(http))) archivedSel++;
                    else regular++; // regular/mixed container: its regulars archive, stubs are kept
                    break;
            }
        }
        var purgeSelection = archivedSel > 0 && regular == 0 && blocked == 0;
        // phase 2: act on the decided mode
        int archived = 0, already = 0, purged = 0, failed = 0, pending = 0, entriesRemoved = 0, containersRemoved = 0;
        var report = new List<string>();
        var notes = new List<string>(); // archived-but-persistence-pending: honest, never "kept"
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        // One provider-lookup cache for the whole bulk selection (nesting-safe with the
        // container scope ArchiveContainer opens for a season child).
        using (svc.BeginProviderCacheScope())
        foreach (var (id, v) in evals)
        {
            var name = v.Name ?? id;
            switch (v.Kind)
            {
                case VerdictKind.Stub:
                    if (string.IsNullOrEmpty(v.Path) || !seenPaths.Add(StubService.NormalizePath(v.Path))) { report.Add(name + ": same file already handled in this selection"); break; }
                    try
                    {
                        var (ok, msg) = svc.StubItemCoreForUser(v.Item, CurrentInitiator(http));
                        if (ok)
                        {
                            archived++;
                            if (StubService.IsPersistPending(msg)) notes.Add(name + ": " + msg + " (the file WAS replaced - it was NOT kept)");
                        }
                        else { failed++; report.Add(name + ": " + msg); }
                    }
                    catch (Exception ex) { failed++; report.Add(name + ": " + ex.Message); }
                    break;
                case VerdictKind.Purge:
                    if (!purgeSelection)
                    {
                        //  mixed/regular selection: existing stubs are PRESERVED - stubs are
                        // purged only when the WHOLE selection is archived.
                        report.Add(name + ": already archived - KEPT (stubs are purged only when everything selected is archived)");
                        break;
                    }
                    if (string.IsNullOrEmpty(v.Path) || !seenPaths.Add(StubService.NormalizePath(v.Path))) { report.Add(name + ": same file already handled in this selection"); break; }
                    try
                    {
                        var (ok, msg) = svc.PurgeItemForUser(v.ItemId, CurrentInitiator(http));
                        if (ok)
                        {
                            purged++;
                            // Same entry-only removal as the single-item purge path: the
                            // tombstone stays for re-request, the entry goes with it.
                            if (!svc.RemoveEntryOnly(v.Item))
                                report.Add(name + ": purged (tombstoned, re-requestable) but library entry kept - retry the delete to finish");
                        }
                        else { failed++; report.Add(name + ": " + msg); }
                    }
                    catch (Exception ex) { failed++; report.Add(name + ": " + ex.Message); }
                    break;
                case VerdictKind.ArchiveContainer:
                    var (a, al, pu, sk, fl, pp) = svc.ArchiveContainer(v.Item, CurrentInitiator(http), allowPurge: purgeSelection);
                    archived += a; already += al; purged += pu; failed += fl.Count; pending += pp.Count;
                    foreach (var line in sk) report.Add(name + " > " + line);
                    foreach (var line in fl) report.Add(name + " > " + line);
                    foreach (var line in pp) notes.Add(name + " > " + line);
                    // Same clean rule as the single-item container path (shared
                    // predicate - one definition of "fully clean batch").
                    if (ContainerBatchClean(a, al, sk, fl, pp))
                    {
                        // Same centralized action-time descendant check as the single path;
                        // the failure-path re-check only refines the report line.
                        if (svc.RemoveEntryOnly(v.Item)) containersRemoved++;
                        else if (svc.HasRestoredDescendant(v.Item))
                            report.Add(name + ": media reappeared under the container - entry kept (delete again to re-archive)");
                        else report.Add(name + ": container entry kept - retry the delete to finish");
                    }
                    break;
                case VerdictKind.EntryRemove:
                    // Tombstoned retry in a bulk selection: remove the leftover entry
                    // entry-only - never native, never a filesystem operation.
                    if (svc.RemoveEntryOnly(v.Item)) entriesRemoved++;
                    else { failed++; report.Add(name + ": leftover entry could not be removed - kept"); }
                    break;
                case VerdictKind.Refused:
                case VerdictKind.Indeterminate:
                    report.Add(name + ": " + (v.Message ?? "kept - not verifiable"));
                    break;
                default: // NotApplicable: outside scope/kind - left untouched, reported
                    report.Add(name + ": outside archive scope - left in place (delete separately in Jellyfin if intended)");
                    break;
            }
        }
        var mode = purgeSelection ? "all-archived: purge" : (archivedSel > 0 ? "mixed: keep stubs" : "regular: archive");
        log.LogInformation("Archive on Delete: bulk batch ({Mode}) - archived {A}, already {Al}, purged {Pu}, failed {F}, pending {P}, report {R} line(s)",
            mode, archived, already, purged, failed, pending, report.Count);
        // already > 0 (a container batch kept already-archived children) is REPORTED, never
        // silently clean: the same fact at top level produces a KEPT line (200).
        var clean = already == 0 && archived + purged + entriesRemoved + containersRemoved > 0 && report.Count == 0 && notes.Count == 0;
        var summary = "Archive on Delete bulk: archived " + archived +
            (already > 0 ? ", already archived and kept " + already : "") +
            (purged > 0 ? ", purged " + purged + " verified archive(s) - stub removed, tombstoned and re-requestable" : "") +
            (entriesRemoved > 0 ? ", removed " + entriesRemoved + " leftover entr" + (entriesRemoved == 1 ? "y" : "ies") + " of tombstoned item(s)" : "") +
            (containersRemoved > 0 ? ", removed " + containersRemoved + " fully purged container entr" + (containersRemoved == 1 ? "y" : "ies") : "") +
            (pending > 0 ? " (" + pending + " file(s) replaced but registry persistence pending recovery)" : "") +
            ", kept/failed " + report.Count + ". Real media was never permanently deleted through this request; " +
            "library entries and watch history are preserved." +
            (report.Count > 0 ? " Details: " + string.Join(" | ", report) : "") +
            (notes.Count > 0 ? " Persistence pending: " + string.Join(" | ", notes) : "");
        return clean
            ? new StatusCodeResult(StatusCodes.Status204NoContent)
            : (IActionResult)new ObjectResult(summary) { StatusCode = StatusCodes.Status200OK };
    }

    /// <summary>The shared "fully clean container batch" rule (single-container path AND
    /// bulk): nothing newly archived, nothing kept-archived, nothing skipped, failed or
    /// persistence-pending (purges are allowed) - covers fully purged, already-empty and
    /// fully tombstoned containers. Mixed content never qualifies.</summary>
    private static bool ContainerBatchClean(int a, int al, List<string> sk, List<string> fl, List<string> pp)
        => a == 0 && al == 0 && sk.Count == 0 && fl.Count == 0 && pp.Count == 0;

    /// <summary>Would this id be archived if deleted? (same gates as Evaluate)</summary>
    private static bool InArchiveScope(StubService svc, HttpContext http, string itemId)
    {
        var auth = Authorize(http, svc, itemId);
        if (auth.Outcome == AuthOutcome.ProbeFailed) return true; // failed probe blocks the whole bulk (fail closed)
        if (auth.Outcome == AuthOutcome.Denied) return false;
        var item = auth.Item;
        if (StubService.IsContainerLike(item))
        {
            // Container: block InScope and Unresolved - only a confirmed
            // OutOfScope falls through (native bulk delete of a container is permanent).
            // An excluded path falls through exactly like a file (exclusions always win).
            var sc = svc.ResolveScope(item);
            if (sc == StubService.ScopeVerdict.Unresolved) return true; // fail closed
            if (sc == StubService.ScopeVerdict.OutOfScope) return false;
            return !svc.IsExcluded(item.Path ?? "");
        }
        if (svc.KindOf(item) == null) return false;
        var scope = svc.ResolveScope(item);
        if (scope == StubService.ScopeVerdict.Unresolved) return true; // unresolved blocks the bulk (fail closed)
        if (scope == StubService.ScopeVerdict.OutOfScope) return false;
        var p = item.Path;
        if (string.IsNullOrEmpty(p)) return false;
        // Uncertain storage blocks the whole bulk (fail closed),
        // exactly like a failed authorization probe.
        var fs = ArchiveFileProbe.Probe(p);
        if (fs == ArchiveFileState.Uncertain) return true;
        if (fs == ArchiveFileState.VerifiedMissing)
        {
            // Tombstoned (we purged it before): block the bulk - RunBulk removes the
            // leftover entry entry-only; a native bulk delete could sweep directories.
            var tEntry = svc.FindEntry(itemId);
            if (tEntry != null && string.Equals(tEntry.State, "deleted", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        return !svc.IsExcluded(p);
    }

    private static Verdict Evaluate(HttpContext http, StubService svc, string itemId)
    {
        var auth = Authorize(http, svc, itemId);
        http.RequestServices.GetRequiredService<ILogger<StubOnDeleteFilter>>()
            .LogDebug("Archive on Delete evaluate {ItemId}: auth={Outcome} reason={Reason}", itemId, auth.Outcome, auth.Reason ?? "-");
        if (auth.Outcome == AuthOutcome.ProbeFailed)
            return new Verdict(VerdictKind.Indeterminate, itemId: itemId,
                message: "Archive on Delete could not verify delete permissions for this item - delete aborted to protect the file. Check the server log.", status: 500);
        if (auth.Outcome == AuthOutcome.Denied)
        {
            // B2 defense: the claim set above is a SUPERSET of Jellyfin core's (v12.4
            // source-verified: InternalClaimTypes.UserId = "Jellyfin-UserId"). If core
            // ever renames it, the plugin stops resolving the user and falls through to
            // native - fail-safe, because core enforces its own auth. A WARNING makes
            // the drift visible in the server log instead of silent.
            if (auth.Reason != null && auth.Reason.StartsWith("no uid claim", StringComparison.Ordinal))
                http.RequestServices.GetRequiredService<ILogger<StubOnDeleteFilter>>()
                    .LogWarning("Archive on Delete: an authenticated delete request carried none of the user-id claims [{Claims}] - falling through to the native delete (possible Jellyfin claim drift)", string.Join(",", UserIdClaims));
            return new Verdict(VerdictKind.NotApplicable); // core 401/403/404 as without Archive on Delete
        }
        var item = auth.Item;

        var isContainer = StubService.IsContainerLike(item);
        var kind = svc.KindOf(item);
        // Kinds the plugin never archives (audio/books/photos/live tv/disabled kind) have no
        // stake in library coverage: native behavior even when scope is Unresolved - the same
        // order as the bulk gate (InArchiveScope checks the kind first). Containers keep the
        // fail-closed refusal below.
        if (!isContainer && kind == null) return new Verdict(VerdictKind.NotApplicable);

        // Scope: inside what the operator enabled for archiving?
        var scope = svc.ResolveScope(item);
        if (scope == StubService.ScopeVerdict.Unresolved)
            return new Verdict(VerdictKind.Indeterminate, item.Name, item.Path, itemId,
                "Archive on Delete cannot verify which libraries archiving covers (library configuration could not be resolved) - delete aborted to protect the file. Check the server log.", status: 500);
        var inScope = scope == StubService.ScopeVerdict.InScope;

        if (isContainer)
            // Excluded paths ride native delete exactly like files (exclusions always win):
            // the per-child skip inside the batch would otherwise refuse the WHOLE container
            // with "no episodes eligible" instead of the normal native delete.
            return inScope && !svc.IsExcluded(item.Path ?? "")
                ? new Verdict(VerdictKind.ArchiveContainer, item.Name, item.Path, itemId).WithItem(item) // Batch the eligible episodes
                : new Verdict(VerdictKind.NotApplicable); // outside scope/excluded -> native container delete stays normal

        if (!inScope) return new Verdict(VerdictKind.NotApplicable);      // library not archive-enabled -> normal delete

        var path = item.Path;
        if (string.IsNullOrEmpty(path))
            return new Verdict(VerdictKind.NotApplicable); // record-only delete, core handles
        // File.Exists==false is NOT proof the file is gone -
        // offline/inaccessible storage answers false too. Only a CONFIRMED absence may
        // fall through to the native delete; uncertainty fails closed (delete refused).
        var fs = ArchiveFileProbe.Probe(path);
        if (fs == ArchiveFileState.VerifiedMissing)
        {
            // Tombstoned retry (we purged this item before): NEVER hand it to the native
            // delete - its delete-path resolution could sweep the containing directory.
            // Remove the leftover entry entry-only instead; the tombstone stays for re-request.
            var tEntry = svc.FindEntry(itemId);
            if (tEntry != null && string.Equals(tEntry.State, "deleted", StringComparison.OrdinalIgnoreCase))
                return new Verdict(VerdictKind.EntryRemove, item.Name, path, itemId).WithItem(item);
            return new Verdict(VerdictKind.NotApplicable); // record-only delete (file genuinely absent, not ours), core handles
        }
        if (fs == ArchiveFileState.Uncertain)
            return new Verdict(VerdictKind.Indeterminate, item.Name, path, itemId,
                "Archive on Delete cannot verify the file at the recorded path (storage inaccessible or state uncertain) - delete aborted to protect it. Check the drive/network and retry.", status: 500);

        if (svc.IsExcluded(path))
            return new Verdict(VerdictKind.NotApplicable); // excluded = normal behavior

        var insp = StubFormat.Inspect(path);
        if (insp.IsConfirmedStub)
        {
            // Only a
            // VERIFIED archive is purged - the registry must vouch for THIS file as THIS item's
            // archive (stubbed state + recorded op-id matching the placeholder header). Restored
            // real media never reaches here (Inspect says NotStub -> the archive path re-archives
            // it); a foreign/corrupt placeholder, an orphan stub or an op-id mismatch REFUSES
            // (fail closed) - never purged. Purge itself re-verifies under the per-file lock.
            var entry = svc.FindEntry(itemId);
            var verified = entry != null && entry.State == "stubbed"
                && string.Equals(entry.Path, path, StubRegistry.PathCmp)
                && !( !string.IsNullOrEmpty(entry.OpId) && insp.Kind == StubFormat.Kind.Confirmed
                     && (string.IsNullOrEmpty(insp.OpId) || !string.Equals(entry.OpId, insp.OpId, StringComparison.Ordinal)) );
            if (!verified)
                return new Verdict(VerdictKind.Refused, item.Name, path, itemId,
                    "the file at this item's path is a placeholder, but Archive on Delete cannot verify it as this item's archive (no matching registry record or op-id mismatch) - delete refused, file kept.", 409);
            // A5: a stub younger than the gate is never purged - a delayed HTTP retry of
            // the FIRST delete must not destroy the placeholder it just caused.
            if (IsTooYoung(entry.StubbedAt))
                return new Verdict(VerdictKind.Refused, item.Name, path, itemId,
                    "this archive is younger than one minute - a placeholder this fresh is never purged (a delayed retry of the first delete must not destroy it). Wait a moment and delete again.", 409);
            return new Verdict(VerdictKind.Purge, item.Name, path, itemId).WithItem(item);
        }

        if (insp.Kind == StubFormat.Kind.Ambiguous)
            return new Verdict(VerdictKind.Indeterminate, item.Name, path, itemId,
                "Archive on Delete cannot verify this file (too small to identify safely) - delete aborted to protect it. Review the file manually.", 500);

        var cfg = svc.Cfg;
        if (cfg.RequireWatched && !svc.IsWatchedByAnyone(item))
            return new Verdict(VerdictKind.Refused, item.Name, path, itemId,
                "this title is not watched yet - archiving only applies to watched titles (unwatched files are never deleted by Archive on Delete).");

        if (svc.IsPlayingNow(item))
            return new Verdict(VerdictKind.Refused, item.Name, path, itemId,
                "this title appears to be playing - try again after playback stops.");

        return new Verdict(VerdictKind.Stub, item.Name, path, itemId).WithItem(item);
    }
}