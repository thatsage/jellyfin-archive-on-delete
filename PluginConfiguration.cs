using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.ArchiveOnDelete;

/// <summary>Plugin configuration (Dashboard > Plugins > Archive on Delete).</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Size of the replacement stub file in bytes.</summary>
    public int StubSizeBytes { get; set; } = 3000;

    /// <summary>Optional watched-only safety net (OFF on fresh installs - when on, only
    /// titles at least one user has watched/played are archived; when off, watched AND unwatched
    /// alike. A stored value (true or false) survives upgrades; only fresh configs get the new
    /// default. The same eligibility rules apply to single, season/series and bulk archival.</summary>
    public bool RequireWatched { get; set; } = false;

    /// <summary>Allow archiving TV episodes (per-episode watched policy). Off by default: enable deliberately per library style.</summary>
    public bool StubEpisodes { get; set; } = false;

    /// <summary>Allow archiving generic videos (music videos, home videos, personal collections). Off by default: conservative for irreplaceable content.</summary>
    public bool StubOtherVideo { get; set; } = false;
    /// <summary>Auto-stub watched videos whose last playback is older than N days. 0 = disabled.</summary>
    public int AutoStubDaysOld { get; set; } = 0;

    /// <summary>Comma-separated path prefixes to never touch (e.g. "/media/movies/kids" or "D:\Movies\Kids" - whatever convention your library uses).</summary>
    public string ExcludedPaths { get; set; } = "";

    /// <summary>Archive-on-delete: when a user with delete permission deletes a title (watched or unwatched unless the optional watched-only gate is on), replace its file with a stub instead of deleting the item. A second delete of a VERIFIED archive purges the stub (tombstoned - re-requestable; real media is never purged); the admin purge API remains. Season/series/bulk batches decide the mode before any file is touched: all regular -> archive; mixed -> archive regular, keep stubs; all archived -> purge eligible stubs. Beware: identical delayed DELETE retries cannot reliably be distinguished from intentional second deletions (a retried first delete purges the fresh stub).</summary>
    public bool StubOnDelete { get; set; } = true;

    /// <summary>Library-coverage mode switch. true (default since): EVERY library is in
    /// scope regardless of name or media type - any video kind (movie/episode/video) is
    /// archivable, libraries created later are included automatically, and individual libraries
    /// can be excluded via ExcludedLibraryIds (dashboard picker). false = legacy:
    /// the per-kind toggles gate everything. A stored value (true or false) survives upgrades;
    /// only configs saved before this element existed pick up the new default.</summary>
    public bool UseLibrarySelection { get; set; } = true;

    /// <summary>Comma-separated Jellyfin library ids covered by archiving (explicit allow-list).
    /// Empty (the fresh default) = every library is covered and new ones join automatically.
    /// A non-empty saved list is kept as-is on upgrade - it does NOT auto-include new libraries.
    /// Any video kind is archivable inside the covered libraries.</summary>
    public string EnabledLibraryIds { get; set; } = "";

    /// <summary>Comma-separated Jellyfin library ids EXCLUDED from archiving (dashboard picker).
    /// Empty = nothing excluded. Applies while UseLibrarySelection is on. Delete inside an
    /// excluded library performs a normal Jellyfin delete - no stub, no watch history.</summary>
    public string ExcludedLibraryIds { get; set; } = "";

    // --- optional Radarr integration ---
    public string RadarrUrl { get; set; } = "";
    public string RadarrApiKey { get; set; } = "";
    // --- optional Sonarr integration (episode level) ---
    /// <summary>Sonarr base URL, e.g. http://127.0.0.1:8989. Empty = no episode provider.</summary>
    public string SonarrUrl { get; set; } = "";
    /// <summary>Sonarr API key.</summary>
    public string SonarrApiKey { get; set; } = "";

    // --- optional Seerr integration (Request portal in front of Radarr/Sonarr ---
    /// <summary>Enable Seerr as an OPTIONAL restoration path (off by default) - movies, TV
    /// shows and anime alike. Direct Radarr/Sonarr stay the preferred path whenever they are
    /// configured and matched: Seerr requests a movie title-level, and an episode's SPECIFIC
    /// season (never the whole series for one episode - but Seerr then re-acquires the ENTIRE
    /// season, not the single episode). Season-level dedupe; an unverifiable season leaves the
    /// placeholder untouched. Seerr never double-requests.</summary>
    public bool SeerrEnabled { get; set; } = false;
    /// <summary>Seerr base URL, e.g. http://127.0.0.1:5055. Empty = auto-detect: a Moonfin/Moonbase
    /// hint (read at runtime only, never copied into this config), then the Seerr default port.</summary>
    public string SeerrUrl { get; set; } = "";
    /// <summary>Seerr API key (Seerr profile page). Requests run as that user - Seerr's permissions
    /// and approval rules apply untouched. Never read from any other plugin's files.</summary>
    public string SeerrApiKey { get; set; } = "";

    /// <summary>Unmonitor the movie in Radarr / the episode in Sonarr when stubbing (prevents "missing, re-grab me").</summary>
    public bool UnmonitorOnStub { get; set; } = true;
    /// <summary>Mark the movie/episode monitored again when unstubbing (back at the requested position). Acquisition itself stays with the provider.</summary>
    public bool RemonitorOnUnstub { get; set; } = true;

    /// <summary>On "Request again" for a deleted title, also press the provider's search button (targeted: MoviesSearch/EpisodeSearch with the recorded ids) after re-marking it monitored. On by default; off = marking only. A stored explicit false survives upgrades.</summary>
    public bool TriggerSearchOnReacquire { get; set; } = true;

    /// <summary>On unarchive, also press the provider's targeted search (MoviesSearch/EpisodeSearch
    /// with the recorded ids) after re-marking monitored. On by default; off = re-mark
    /// only. Failed provider sides are retryable: run Unarchive again while the title awaits
    /// restoration. A stored explicit false survives upgrades.</summary>
    public bool TriggerSearchOnUnstub { get; set; } = true;

    /// <summary>Play-to-restore (ON by default since): when a user presses Play on an ARCHIVED title,
    /// queue its restoration in the background via the server's PlaybackStart event - the verified
    /// stub is removed and the provider re-marked (+ targeted search when configured), reusing the
    /// normal unarchive workflow. The play itself still fails on the stub until the real file lands
    /// (minutes, not instant). Only verified archives with a live-verified Radarr/Sonarr match are
    /// touched; duplicate play attempts never double-request; unmanaged videos (no provider match)
    /// and normal playback are untouched. A stored explicit false survives upgrades.</summary>
    public bool RestoreOnPlayback { get; set; } = true;

    /// <summary>Stamp a visible "ARCHIVED" badge onto the item's Primary/Thumb pictures at archive time; originals are stashed in the plugin data folder and put back untouched on verified restore.</summary>
    public bool BadgeEnabled { get; set; } = true;

    public string MarkerTemplate { get; set; } =
        "ARCHIVED-BY-JELLYFIN-ARCHIVE-ON-DELETE\n" +
        "Title: {title}\n" +
        "Original file: {original}\n" +
        "Original size (bytes): {originalSize}\n" +
        "Watched by: {watchedBy}\n" +
        "Archived at: {date}\n" +
        "This is a placeholder. Delete this stub and restore the real file (Radarr re-grab) to make it playable again - the watched history stays with the item.";
}
