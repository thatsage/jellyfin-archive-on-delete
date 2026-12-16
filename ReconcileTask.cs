using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ArchiveOnDelete;

/// <summary>Converges registry vs filesystem on a schedule so a manually restored file
/// (dropped back at the recorded path) clears its archive indicators without a restart.
/// Never archives anything - auto-stubbing stays a separate, opt-in task.</summary>
public class ReconcileTask : IScheduledTask
{
    private readonly StubService _svc;
    private readonly ILogger<ReconcileTask> _log;

    public ReconcileTask(StubService svc, ILogger<ReconcileTask> log) { _svc = svc; _log = log; }

    public string Name => "Archive on Delete: reconcile archive registry";
    public string Key => "ArchiveOnDeleteReconcile";
    public string Description => "Rechecks archived titles against the filesystem so manually restored files clear their archive indicators (badge, tag, suffix, notice) without a restart. Never archives anything.";
    public string Category => "Archive on Delete";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new List<TaskTriggerInfo>
    {
        new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromMinutes(30).Ticks }
    };

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        // Reconcile is idempotent and lock-guarded per file (busy paths defer); a failure
        // here must never take the task down - the next pass retries.
        try { _svc.Reconcile(); } catch (Exception ex) { _log.LogWarning(ex, "Archive on Delete: scheduled reconciliation failed"); }
        progress?.Report(100);
        return Task.CompletedTask;
    }
}
