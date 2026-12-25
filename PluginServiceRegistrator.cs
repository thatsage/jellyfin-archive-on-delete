using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.ArchiveOnDelete;

/// <summary>Instantiated parameterless by PluginManager; wires DI singletons.</summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        // The registry/journal folder is resolved LAZILY, at first use: PluginManager has
        // not constructed the plugin instance (Plugin.Instance) when registration runs, and
        // Jellyfin's persistent data directory is only reachable from the service provider.
        // Host startup (the warmup service below) resolves it immediately, so play-to-restore
        // and the delete filter are ready before any request - and the folder is Jellyfin's
        // writable, persistent data dir on EVERY platform (ProgramData on Windows, /config
        // in Docker, /var/lib/jellyfin on Linux), never the install directory.
        serviceCollection.AddSingleton<StubRegistry>(sp => new StubRegistry(ResolveDataFolder(sp.GetService<IApplicationPaths>())));
        serviceCollection.AddSingleton<StubService>();
        // Cold-start guarantee: DI constructs singletons LAZILY, so the PlaybackStart
        // subscription in StubService's ctor would otherwise only exist after the first
        // request that touches StubService (e.g. opening the dashboard). A no-op hosted
        // service forces construction at host startup - play-to-restore then works
        // immediately after a cold restart, with no dashboard visit first. It also pins
        // the registry folder resolution to startup.
        serviceCollection.AddSingleton<IHostedService>(sp => new StubServiceWarmup(sp.GetRequiredService<StubService>()));
        // Archive-on-delete: global MVC filter (runs after Jellyfin auth, sees the admin role claim).
        serviceCollection.Configure<MvcOptions>(o => o.Filters.Add(new StubOnDeleteFilter()));
        // Discovery filtering: response-side filter for the native suggestion rows
        // (GET-only, exact routes; archived titles stay browsable everywhere else).
        serviceCollection.Configure<MvcOptions>(o => o.Filters.Add(new DiscoveryFilter()));
    }

    /// <summary>Resolve the registry/journal folder. Preferred: the plugin's own data folder
    /// (Plugin.Instance, the same folder the ARCHIVED badge stashes live in, when the host
    /// has constructed the plugin by resolution time). Otherwise derived from Jellyfin's
    /// application paths ({PluginsPath}/{namespace}) - writable and persistent on Windows,
    /// Docker and Linux alike. Fallback (no host paths at all - the test harness): the
    /// older install-dir location.
    /// Safe one-time migration: older installs kept registry, journal and the badge
    /// image stash in {install-dir}\stubber-data or {install-dir}\archive-on-delete-data.
    /// Those files are COPIED into the target folder (all of them, recursively); the
    /// sources stay in place so a rollback keeps working. The migration is ATOMIC and
    /// RESTART-SAFE: every file lands under a ".migrating" temp name and is put into place
    /// with a single rename, so an interrupted pass can never leave a half-written
    /// registry/journal/artwork file behind, and a completion marker written last makes
    /// the whole pass idempotent - a restart mid-migration simply finishes it on next
    /// start. If the copy fails, a legacy folder that holds a registry is used directly -
    /// an existing archive is never lost from view.</summary>
    public const string MigrationMarker = ".aod-migrated";
    public static string ResolveDataFolder(IApplicationPaths paths)
    {
        var target = "";
        try
        {
            var fromInstance = Plugin.Instance?.DataFolderPath;
            if (!string.IsNullOrEmpty(fromInstance)) target = fromInstance;
        }
        catch { target = ""; }
        if (target.Length == 0)
        {
            try
            {
                var pluginsPath = paths?.PluginsPath;
                if (!string.IsNullOrEmpty(pluginsPath))
                    target = Path.Combine(pluginsPath, typeof(Plugin).Namespace ?? "Jellyfin.Plugin.ArchiveOnDelete");
            }
            catch { target = ""; }
        }
        if (target.Length == 0) target = Path.Combine(AppContext.BaseDirectory ?? "", "archive-on-delete-data");
        if (File.Exists(Path.Combine(target, MigrationMarker))) return target; // already migrated once - never re-run
        var baseDir = AppContext.BaseDirectory ?? "";
        // Whether the target ALREADY held data before this pass. Captured once: a legacy
        // folder migrated during this same pass must not make the second legacy folder
        // look stale - both are merged into the target, file by file.
        var targetHadRegistry = File.Exists(Path.Combine(target, "registry.json"));
        foreach (var legacyName in new[] { "stubber-data", "archive-on-delete-data" })
        {
            var legacy = Path.Combine(baseDir, legacyName);
            if (string.Equals(legacy, target, StubRegistry.PathCmp)) continue;
            if (!Directory.Exists(legacy)) continue;
            if (targetHadRegistry)
            {
                // The target holds the real data - it wins, the legacy folders are stale.
                // Record the pass as complete (best effort) so later starts do not rescan.
                WriteMigrationMarker(target);
                break;
            }
            try
            {
                Directory.CreateDirectory(target);
                // drop temp files orphaned by an interrupted earlier pass
                foreach (var t in Directory.GetFiles(target, "*.migrating", SearchOption.AllDirectories))
                    try { File.Delete(t); } catch { }
                foreach (var f in Directory.GetFiles(legacy, "*", SearchOption.AllDirectories))
                {
                    var dest = Path.Combine(target, f.Substring(legacy.Length).TrimStart(Path.DirectorySeparatorChar, '/'));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest) ?? target);
                    if (File.Exists(dest)) continue; // populated target wins, per file
                    var tmp = dest + ".migrating";
                    File.Copy(f, tmp, true);    // full content under a temp name...
                    File.Move(tmp, dest, true); //... then ONE rename lands it atomically
                }
                WriteMigrationMarker(target); // marker last: it exists only when EVERYTHING landed
            }
            catch
            {
                if (File.Exists(Path.Combine(legacy, "registry.json"))) return legacy; // copy failed: stay on the legacy folder, never blind
            }
        }
        return target;
    }

    private static void WriteMigrationMarker(string target)
    {
        try
        {
            var marker = Path.Combine(target, MigrationMarker);
            var markerTmp = marker + ".migrating";
            File.WriteAllBytes(markerTmp, Array.Empty<byte>());
            File.Move(markerTmp, marker, true);
        }
        catch { /* best effort: a missing marker only means the (no-op) pass is rescanned next start */ }
    }

    private sealed class StubServiceWarmup : IHostedService
    {
        public StubServiceWarmup(StubService service) { Service = service; }
        public StubService Service { get; }
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
