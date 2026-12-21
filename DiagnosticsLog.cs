using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.ArchiveOnDelete;

/// <summary>Lightweight in-memory diagnostics ring buffer for support reports from
/// installations we cannot access. HARD PRIVACY CONTRACT - the buffer must never
/// contain: media titles, filenames, directory paths, usernames, user ids, permanent
/// item ids, credentials, tokens, provider URLs, raw HTTP responses, raw exception
/// messages or stack traces. Callers pass a predefined event CODE and a message built
/// ONLY from fixed template text and safe numeric values (counts, HTTP status codes,
/// ordinals). No telemetry, no external communication, no persistent files, no
/// database, no background timers, no new dependencies: a bounded list under one lock.
/// Retention: max 100 events, max 24 hours, cleared on restart. Repetitive events with
/// the same code AND message inside a 60 s window merge into one entry with a counter;
/// a different message under the same code stays a separate entry (no detail is lost).</summary>
public static class DiagnosticsLog
{
    public const int MaxEvents = 100;
    public const long MaxAgeTicks = 24L * 60 * 60 * TimeSpan.TicksPerSecond;
    private const long FloodWindowTicks = 60L * TimeSpan.TicksPerSecond;

    public sealed class Entry
    {
        public string Time { get; set; }      // UTC HH:mm:ss at record time
        public string Code { get; set; }      // predefined event code
        public string Message { get; set; }   // fixed template + safe numerics only
        public int Count { get; set; } = 1;   // merged duplicates (flood control)
        internal long TicksUtc;              // retention clock - never serialized
    }

    private static readonly object _lock = new();
    private static readonly List<Entry> _events = new();
    private static readonly Dictionary<string, Entry> _recent = new(); // code+message -> last entry (flood window)
    private static Func<DateTime> _utcNow = () => DateTime.UtcNow;

    /// <summary>Test seam: pin the clock (null restores the default).</summary>
    public static void SetClockForTests(Func<DateTime> clock) { lock (_lock) _utcNow = clock ?? (() => DateTime.UtcNow); }

    private static DateTime UtcNow => _utcNow();

    private static void Prune(DateTime now)
    {
        _events.RemoveAll(e => now.Ticks - e.TicksUtc > MaxAgeTicks);
        var keys = new List<string>();
        foreach (var kv in _recent) if (now.Ticks - kv.Value.TicksUtc > FloodWindowTicks) keys.Add(kv.Key);
        foreach (var k in keys) _recent.Remove(k);
    }

    public static void Record(string code, string message)
    {
        if (string.IsNullOrEmpty(code)) return;
        lock (_lock)
        {
            var now = UtcNow;
            Prune(now);
            // Flood control: identical code AND message inside the window merges into the
            // previous entry; a DIFFERENT failure under the same code stays a separate
            // entry (secondary finding S3 - collapsing them loses the later detail).
            var key = code + "\u001f" + (message ?? "");
            if (_recent.TryGetValue(key, out var last))
            {
                last.Count++;
                last.Time = now.ToString("HH:mm:ss");
                return;
            }
            _events.Add(new Entry { Time = now.ToString("HH:mm:ss"), Code = code, Message = message ?? "", TicksUtc = now.Ticks });
            _recent[key] = _events[_events.Count - 1];
            while (_events.Count > MaxEvents) _events.RemoveAt(0);
        }
    }

    /// <summary>Snapshot (oldest first) - a copy, safe to serialize.</summary>
    public static List<Entry> Snapshot()
    {
        lock (_lock)
        {
            Prune(UtcNow);
            var copy = new List<Entry>(_events.Count);
            foreach (var e in _events) copy.Add(new Entry { Time = e.Time, Code = e.Code, Message = e.Message, Count = e.Count });
            return copy;
        }
    }

    public static void Clear()
    {
        lock (_lock) { _events.Clear(); _recent.Clear(); }
    }
}
