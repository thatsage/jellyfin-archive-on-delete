using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;

namespace Jellyfin.Plugin.ArchiveOnDelete;

/// <summary>Minimal Seerr (formerly Jellyseerr) REST client for the optional Seerr
/// integration. Uses Seerr's own supported API with a user-supplied API key -
/// no credentials are ever read from other plugins' files. Seerr's approval rules and
/// the key owner's permissions apply untouched; the plugin only reads availability and
/// posts requests. Pure decision helpers are static so the regression harness can test
/// them without a network.</summary>
public class SeerrClient
{
    /// <summary>Seerr MediaStatus (server/constants/media.ts, v3.5.2):
    /// UNKNOWN=1, PENDING=2, PROCESSING=3, PARTIALLY_AVAILABLE=4, AVAILABLE=5,
    /// BLOCKLISTED=6, DELETED=7. Requestable = anything Seerr can still act on.</summary>
    public const int MediaUnknown = 1, MediaPending = 2, MediaProcessing = 3,
        MediaPartiallyAvailable = 4, MediaAvailable = 5, MediaBlocklisted = 6, MediaDeleted = 7;

    // A6: never follow redirects - a 3xx would otherwise carry the request (and any
    // header) to an address the admin never typed, and the destination's body would be
    // treated as Seerr's.
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };

    /// <summary>Test seam: swap the HTTP transport (null = the real client).</summary>
    public Func<HttpRequestMessage, HttpResponseMessage> Sender;
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage m)
        => Sender != null ? Sender(m) : await Http.SendAsync(m).ConfigureAwait(false);

    public string BaseUrl { get; }
    public string ApiKey { get; }

    public SeerrClient(string baseUrl, string apiKey)
    {
        BaseUrl = (baseUrl ?? "").Trim().TrimEnd('/');
        ApiKey = apiKey ?? "";
    }

    public static string StatusName(int status) => status switch
    {
        MediaUnknown => "unknown",
        MediaPending => "pending",
        MediaProcessing => "processing",
        MediaPartiallyAvailable => "partially available",
        MediaAvailable => "available",
        MediaBlocklisted => "blocklisted",
        MediaDeleted => "deleted",
        _ => "status " + status
    };

    /// <summary>True when Seerr could still act on a request for this media. Seerr 3.x
    /// truth (server/entity/MediaRequest.ts v3.5.2): only BLOCKLISTED refuses (403);
    /// UNKNOWN and DELETED titles are re-armed to PENDING by the request itself;
    /// AVAILABLE titles accept re-requests. Fail-closed on missing/out-of-range status.</summary>
    public static bool IsRequestable(int? status) => status is >= MediaUnknown and <= MediaAvailable or MediaDeleted;

    /// <summary>True when at least one existing request is still live (pending or
    /// approved) - used to never double-request through Seerr.</summary>
    public static bool HasLiveRequest(IEnumerable<JObject> requests) =>
        (requests ?? Enumerable.Empty<JObject>()).Any(r =>
        {
            var s = (int?)r["status"];
            return s == null || s == 1 || s == 2; // unknown-to-us statuses count as live (fail closed)
        });

    /// <summary>Normalize a Jellyfin item id for comparison with Seerr's
    /// mediaInfo.jellyfinMediaId (Seerr stores it without dashes).</summary>
    public static string NormJellyfinId(string id) => (id ?? "").Replace("-", "").Trim().ToLowerInvariant();

    /// <summary>Parse an optional seasons array (objects with seasonNumber + optional
    /// status, or bare numbers). Pure - testable. Missing/garbage = empty list.</summary>
    public static List<SeerrSeason> ParseSeasons(JArray arr)
    {
        var list = new List<SeerrSeason>();
        if (arr == null) return list;
        foreach (var t in arr)
        {
            try
            {
                if (t.Type == JTokenType.Integer) { list.Add(new SeerrSeason { Number = (int)t }); continue; }
                if (t is JObject so)
                {
                    var n = (int?)so["seasonNumber"];
                    if (n != null) list.Add(new SeerrSeason { Number = n.Value, Status = (int?)so["status"] });
                }
            }
            catch { /* one malformed season never sinks the lookup */ }
        }
        return list;
    }

    /// <summary>True when a live request (pending/approved, or status unknown - fail
    /// closed) already covers the given season: a request WITHOUT a seasons list is a
    /// whole-series request and covers every season; otherwise the season must be
    /// listed. Used for SEASON-LEVEL dedupe - a season request is never
    /// duplicated, and a live whole-series request is never re-sent per season.</summary>
    public static bool HasLiveRequestForSeason(IEnumerable<JObject> requests, int season) =>
        (requests ?? Enumerable.Empty<JObject>()).Any(r =>
        {
            var s = (int?)r["status"];
            if (s != null && s != 1 && s != 2) return false; // declined/finished: not live
            var seasons = r["seasons"] as JArray;
            if (seasons == null || seasons.Count == 0) return true; // whole-series request covers it
            // Seerr may list request seasons as objects
            // ({seasonNumber}) or bare numbers - match BOTH shapes (ParseSeasons) so an
            // object-form live request can never slip past dedupe. A non-empty but
            // unreadable list is treated as covering (fail closed: never duplicate a
            // request we cannot read).
            var nums = ParseSeasons(seasons);
            if (nums.Count == 0) return true;
            return nums.Any(x => x.Number == season);
        });

    /// <summary>A6: True for a usable Seerr URL: absolute http/https with NO embedded
    /// credentials (userinfo). A config value or Moonfin hint that is not absolute,
    /// speaks another scheme, or carries user:pass@host is never sent anywhere - it is
    /// treated as unset so the next source (or the disabled state) takes over.</summary>
    public static bool IsUsableSeerrUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u)) return false;
        if (!string.Equals(u.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(u.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        return string.IsNullOrEmpty(u.UserInfo);
    }

    /// <summary>Resolve which Seerr URL to use: explicit config wins; otherwise a
    /// Moonfin/Moonbase hint (read in-memory only, never persisted, never credentials);
    /// otherwise null (caller may probe the Seerr default port). Both sources are
    /// validated (A6: IsUsableSeerrUrl) - an unusable value is treated as unset.
    /// Pure - testable.</summary>
    public static string ResolveSeerrUrl(string cfgUrl, string moonfinHintUrl, bool moonfinSeerrEnabled)
    {
        var cfg = (cfgUrl ?? "").Trim();
        if (IsUsableSeerrUrl(cfg)) return cfg;
        if (moonfinSeerrEnabled)
        {
            var hint = (moonfinHintUrl ?? "").Trim();
            if (IsUsableSeerrUrl(hint)) return hint;
        }
        return null;
    }

    /// <summary>Read Moonfin/Moonbase's Seerr URL as a runtime hint ONLY (no secrets are
    /// in that file; the value is never written into our configuration). Any failure
    /// yields (null, false) - detection is strictly best effort.</summary>
    public static (string Url, bool Enabled) ReadMoonfinSeerrHint(IEnumerable<string> candidatePaths)
    {
        foreach (var p in candidatePaths)
        {
            try
            {
                if (string.IsNullOrEmpty(p) || !System.IO.File.Exists(p)) continue;
                var doc = XDocument.Load(p);
                var url = doc.Root?.Element("SeerrUrl")?.Value;
                var enabledRaw = doc.Root?.Element("SeerrEnabled")?.Value;
                if (string.IsNullOrWhiteSpace(url)) continue;
                var enabled = bool.TryParse(enabledRaw, out var e) && e;
                return (url.Trim(), enabled);
            }
            catch { /* hint is best effort */ }
        }
        return (null, false);
    }

    private HttpRequestMessage Req(HttpMethod method, string path)
    {
        var m = new HttpRequestMessage(method, BaseUrl + "/api/v1" + path);
        if (ApiKey.Length > 0) m.Headers.TryAddWithoutValidation("X-Api-Key", ApiKey);
        return m;
    }

    /// <summary>Anonymous liveness probe. Returns (reachable, version-or-error).</summary>
    public async Task<(bool ok, string version)> ProbeAsync()
    {
        try
        {
            using var resp = await SendAsync(Req(HttpMethod.Get, "/status")).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (false, "HTTP " + (int)resp.StatusCode);
            var j = JObject.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
            return (true, (string)j["version"] ?? "?");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public class SeerrMedia
    {
        public int? Status;
        public int? Status4k;
        public string JellyfinMediaId;
        public int? ExternalServiceId;
        public List<JObject> Requests = new();
        public string Title;
        /// <summary>Per-season breakdown when Seerr lists it (TV): empty = Seerr gave
        /// none, callers fall back to series-level verification.</summary>
        public List<SeerrSeason> Seasons = new();
    }

    /// <summary>One season of a Seerr TV title: its number and - when Seerr states it -
    /// its own requestable status (used for season-level dedupe).</summary>
    public class SeerrSeason { public int Number; public int? Status; }

    /// <summary>GET media by TMDB id (movie or series - Seerr 3.x matches both by TMDB;
    /// the TV response may also carry a per-season breakdown). (null, err) when
    /// Seerr does not know the title or the API key is rejected.</summary>
    public async Task<(SeerrMedia media, string err)> GetMediaAsync(string kind, string id)
    {
        try
        {
            using var resp = await SendAsync(Req(HttpMethod.Get, "/" + kind + "/" + Uri.EscapeDataString(id))).ConfigureAwait(false);
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized) return (null, "Seerr rejected the API key (401)");
            if (!resp.IsSuccessStatusCode) return (null, "Seerr does not know this " + kind + " (HTTP " + (int)resp.StatusCode + ")");
            var j = JObject.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
            var mi = j["mediaInfo"];
            // TV details may carry the status/seasons at the TOP level instead of a mediaInfo
            // block: accept either shape, refuse only when Seerr said nothing usable.
            if (mi == null && (int?)j["mediaStatus"] == null && (int?)j["status"] == null && j["seasons"] == null)
                return (null, "Seerr has no media info for this " + kind);
            var m = new SeerrMedia
            {
                Status = (int?)mi?["status"] ?? (int?)j["mediaStatus"] ?? (int?)j["status"],
                Status4k = (int?)mi?["status4k"],
                JellyfinMediaId = (string)mi?["jellyfinMediaId"] ?? (string)j["jellyfinMediaId"],
                ExternalServiceId = (int?)mi?["externalServiceId"],
                Title = (string)j["title"] ?? (string)j["name"],
                Requests = ((mi?["requests"] ?? j["requests"]) as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>(),
                Seasons = ParseSeasons((mi?["seasons"] ?? j["seasons"]) as JArray)
            };
            return (m, null);
        }
        catch (Exception ex) { return (null, "Seerr lookup failed: " + ex.Message); }
    }

    /// <summary>The unified Seerr 3.x request payload (POST /api/v1/request). mediaId is the
    /// TMDB id - numeric when it parses, string otherwise. Pure and testable.</summary>
    public static string BuildRequestPayload(string tmdbId)
    {
        var o = new JObject { ["mediaType"] = "movie", ["is4k"] = false };
        o["mediaId"] = int.TryParse(tmdbId, out var n) ? n : (JToken)tmdbId;
        return o.ToString(Newtonsoft.Json.Formatting.None);
    }

    /// <summary>The SEASON-level TV payload: requests ONE specific season of the
    /// series - never the whole series just for one episode. Pure and testable.</summary>
    public static string BuildRequestPayloadTv(string tmdbId, int season)
    {
        var o = new JObject { ["mediaType"] = "tv", ["is4k"] = false };
        o["mediaId"] = int.TryParse(tmdbId, out var n) ? n : (JToken)tmdbId;
        o["seasons"] = new JArray(season);
        return o.ToString(Newtonsoft.Json.Formatting.None);
    }

    private async Task<HttpResponseMessage> SendRequestAsync(string path, string payload)
    {
        var m = Req(HttpMethod.Post, path);
        m.Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        return await SendAsync(m).ConfigureAwait(false);
    }

    private static async Task<(bool ok, string msg)> ClassifyRequestResponseAsync(HttpResponseMessage resp)
    {
        var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (resp.IsSuccessStatusCode) return (true, "accepted (Seerr approval rules apply)");
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized) return (false, "Seerr rejected the API key (401)");
        // Seerr answers duplicates/errors with 4xx + a message field; 403 carries the
        // permissions/quota/blocklist meaning per the Seerr API contract.
        string detail = null;
        try { detail = (string)JObject.Parse(body)["message"]; } catch { /* not json */ }
        var hint = resp.StatusCode == System.Net.HttpStatusCode.Forbidden ? " (permissions/quota/blocklist)" : "";
        return (false, "Seerr request refused (HTTP " + (int)resp.StatusCode + ")" + hint + (detail != null ? ": " + detail : ""));
    }

    /// <summary>POST a movie request. Seerr 3.x serves requests through the unified
    /// /api/v1/request route (mediaId = TMDB id); older Jellyseerr/Overseerr lineages only
    /// expose /movie/{tmdb}/request - the modern route is tried first and the legacy route
    /// is the 404 fallback (the extra payload fields are tolerated there). Seerr applies the
    /// key owner's permissions and the instance's approval rules - nothing is auto-approved
    /// here. (ok, msg).</summary>
    public async Task<(bool ok, string msg)> RequestMovieAsync(string tmdbId)
    {
        try
        {
            var payload = BuildRequestPayload(tmdbId);
            using var resp = await SendRequestAsync("/request", payload).ConfigureAwait(false);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                using var legacy = await SendRequestAsync("/movie/" + Uri.EscapeDataString(tmdbId) + "/request", payload).ConfigureAwait(false);
                return await ClassifyRequestResponseAsync(legacy).ConfigureAwait(false);
            }
            return await ClassifyRequestResponseAsync(resp).ConfigureAwait(false);
        }
        catch (Exception ex) { return (false, "Seerr request failed: " + ex.Message); }
    }

    /// <summary>POST a SEASON request for a TV title (TV + anime alike - Seerr and
    /// Sonarr both treat anime as TV). Same unified-route-first/legacy-404-fallback shape
    /// as movies; Seerr re-acquires the whole requested season (Seerr/Sonarr fetch every
    /// episode of it) - callers must say so. Seerr's permissions/approval rules apply.</summary>
    public async Task<(bool ok, string msg)> RequestTvSeasonAsync(string tmdbId, int season)
    {
        try
        {
            var payload = BuildRequestPayloadTv(tmdbId, season);
            using var resp = await SendRequestAsync("/request", payload).ConfigureAwait(false);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                using var legacy = await SendRequestAsync("/tv/" + Uri.EscapeDataString(tmdbId) + "/request", payload).ConfigureAwait(false);
                return await ClassifyRequestResponseAsync(legacy).ConfigureAwait(false);
            }
            return await ClassifyRequestResponseAsync(resp).ConfigureAwait(false);
        }
        catch (Exception ex) { return (false, "Seerr request failed: " + ex.Message); }
    }
}
