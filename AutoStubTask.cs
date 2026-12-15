using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ArchiveOnDelete;

/// <summary>Auto-stub watched titles (movies/episodes/videos per config) whose last playback is older than the configured age.</summary>
public class AutoStubTask : IScheduledTask
{
    private readonly StubService _svc;
    private readonly ILogger<AutoStubTask> _log;

    public AutoStubTask(StubService svc, ILogger<AutoStubTask> log) { _svc = svc; _log = log; }

    public string Name => "Archive on Delete: auto-stub old watched titles";
    public string Key => "ArchiveOnDeleteAutoStubOldWatched";
    public string Description => "Replaces the files of titles watched more than AutoStubDaysOld days ago with tiny stub files. The Jellyfin item and watched state survive.";
    public string Category => "Archive on Delete";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new List<TaskTriggerInfo>();

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        // converge file/registry state before acting (also clears restoration markers
        // without a restart); the task is the scheduled hook when the user enables one
        try { _svc.Reconcile(); } catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: pre-run reconciliation failed"); }
        return _svc.AutoStubAsync(progress, cancellationToken);
    }
}
