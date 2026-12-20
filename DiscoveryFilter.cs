using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.ArchiveOnDelete;

/// <summary>
/// Discovery filtering (opt-out setting HideArchivedFromSuggestions, on by default).
/// Archived titles stay fully browsable - library browsing, item pages, search,
/// favorites and collections are NOT in the route list and are untouched - but they
/// stop being presented as immediately-available media in the native automatic rows:
///   GET /Items/Suggestions            (legacy /Users/{id}/Suggestions)
///   GET /Movies/Recommendations       (per-category Items lists)
///   GET /Items/Latest                 (legacy /Users/{id}/Items/Latest)
///   GET /UserItems/Resume             (legacy /Users/{id}/Items/Resume)
///   GET /Shows/NextUp                 (GLOBAL rows only - a series-scoped
///                                      request (?seriesId=...) is intentional in-series
///                                      browsing, never home-screen promotion, and is
///                                      exempt from filtering)
/// There is deliberately NO Similar endpoint in scope: Jellyfin has no server-side
/// /Items/{id}/Similar route (the similar-items manager only feeds movie
/// Recommendations), and Similar-style discovery stays visible by design.
///
/// Response-side only, GET-only, exact case-insensitive routes (trailing slash
/// tolerated, same convention as the delete filter). The archive registry is the
/// source of truth - never metadata tags: a leaf is hidden while its entry exists in
/// any non-restored state (verified restore makes it eligible again immediately), a
/// Series/Season row is hidden only when FULLY archived via the same derived
/// ContainerFullyArchived status the container indicators use (one source of truth
/// for both features). Uncertain/missing child states answer "not fully archived" -
/// never hide on doubt. An archived Next Up episode drops its row instead of being
/// replaced by a later episode; rows may come back shorter, never refilled.
///
/// Cost per request: one registry lookup per returned DTO; an episode query only for
/// Series/Season DTOs actually present; nothing at all while the setting is off.
/// Jellyfin's recommendation settings and user data are never modified; no scheduled
/// tasks, no watchers, no persistence of any kind.
/// </summary>
public class DiscoveryFilter : IAsyncActionFilter
{
    private static Regex Route(string pattern) =>
        new(@"^/" + pattern + @"/?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex[] SuggestionRoutes =
    {
        Route(@"Items/Suggestions"),
        Route(@"Users/[^/]+/Suggestions"),
        Route(@"Movies/Recommendations"),
        Route(@"Items/Latest"),
        Route(@"Users/[^/]+/Items/Latest"), // the legacy route jellyfin-web AND Moonfin actually call for their home rows
        Route(@"UserItems/Resume"),
        Route(@"Users/[^/]+/Items/Resume"),
        Route(@"Shows/NextUp"),
    };

    private static readonly Regex NextUpRoute = Route(@"Shows/NextUp");

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        if (!HttpMethods.IsGet(http.Request.Method)) { await next(); return; }
        if (!Plugin.Config.HideArchivedFromSuggestions) { await next(); return; }
        var path = http.Request.Path.Value ?? "";
        if (!SuggestionRoutes.Any(r => r.IsMatch(path))) { await next(); return; }
        // Series-scoped Next Up (?seriesId=...) is intentional in-series browsing
        // (the series page's own row), not automatic home-screen promotion - exempt.
        if (NextUpRoute.IsMatch(path) &&
            http.Request.Query["seriesId"].Any(v => !string.IsNullOrWhiteSpace(v))) { await next(); return; }
        // The action's result lives on the EXECUTED context (what next() returns),
        // not on the executing context - reading context.Result here would always be null.
        var executed = await next();
        try { FilterResult((executed?.Result) ?? context.Result, http.RequestServices.GetService<StubService>()); }
        catch { /* cosmetic: a filtering failure must never fail the request */ }
    }

    private static void FilterResult(IActionResult result, StubService svc)
    {
        if (svc == null) return;
        if (!(result is ObjectResult obj) || obj.Value == null) return;
        switch (obj.Value)
        {
            case QueryResult<BaseItemDto> qr when qr.Items != null:
                var keptQ = qr.Items.Where(i => !Hidden(i, svc)).ToList();
                if (keptQ.Count != qr.Items.Count) qr.Items = keptQ;
                break;
            case IList<BaseItemDto> direct:
                // Items/Latest answers a plain DTO array/list. Arrays implement IList<T>
                // but throw on RemoveAt - filter into a new list and reassign Value.
                var kept = direct.Where(i => !Hidden(i, svc)).ToList();
                if (kept.Count != direct.Count) obj.Value = kept;
                break;
            case IEnumerable<MediaBrowser.Model.Dto.RecommendationDto> recs:
                // Movies/Recommendations answers Ok(lazy Select(...)) of categories whose
                // Items are lazy DTO-service enumerations: MATERIALIZE before filtering -
                // serializing the original lazy sequence would re-enumerate and drop every
                // in-place change. The DTO type is public in MediaBrowser.Model.
                var cats = recs.ToList();
                var recChanged = false;
                foreach (var rec in cats)
                {
                    if (rec.Items is IReadOnlyCollection<BaseItemDto> catItems)
                    {
                        var keptCat = catItems.Where(i => !Hidden(i, svc)).ToList();
                        if (keptCat.Count != catItems.Count) { rec.Items = keptCat; recChanged = true; }
                    }
                }
                if (recChanged) obj.Value = cats;
                break;
        }
    }

    private static bool Hidden(BaseItemDto dto, StubService svc)
    {
        if (dto == null) return false;
        // Leaf titles: the registry is the source of truth. Every state except a
        // verified restore means "not immediately playable" (stubbing/stubbed/
        // awaiting-restoration/re-requested/missing/deleted); the moment restoration
        // is detected the title is eligible again.
        var ent = svc.FindEntry(dto.Id.ToString());
        if (ent != null && ent.State != "restored") return true;
        // Container rows (series/season): hidden only when FULLY archived - the exact
        // derived status the container indicators use.
        if (dto.Type == BaseItemKind.Series || dto.Type == BaseItemKind.Season)
            return svc.IsFullyArchivedContainer(dto.Id);
        return false;
    }
}
