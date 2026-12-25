using System;
using System.IO;
using System.Text;

namespace Jellyfin.Plugin.ArchiveOnDelete;

/// <summary>
/// The on-disk stub format. Versioned, with a mandatory magic signature that is
/// independent of the configurable marker template. A file is only ever classified
/// as a confirmed stub by its signature (or by a matching registry entry) - never
/// by size alone.
/// </summary>
public static class StubFormat
{
    public const int CurrentVersion = 1;
    public const string MagicPrefix = "JELLYFIN-STUBBER v1 ";
    public const string LegacyMagic = "STUBBED-BY-JELLYFIN-STUBBER"; // legacy default template marker
    public const int ProbeBytes = 8192; // bounded read for inspection

    public enum Kind { NotStub, Confirmed, Legacy, Ambiguous }

    public sealed class Inspection
    {
        public Kind Kind;
        public string OpId;
        public Inspection(Kind kind, string opId = null) { Kind = kind; OpId = opId; }
        public bool IsConfirmedStub => Kind == Kind.Confirmed || Kind == Kind.Legacy;
    }

    /// <summary>Inspect at most ProbeBytes of a file. Never throws; unreadable OR ABSENT
    /// => Ambiguous. A missing file is never "NotStub": NotStub means "definitely real"
    /// (IsDefinitelyReal), and a file that is not there cannot prove that. Callers that
    /// probe existence first never see the difference; every other caller fails closed.</summary>
    public static Inspection Inspect(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return new Inspection(Kind.Ambiguous);
            var len = (int)Math.Min(ProbeBytes, fi.Length);
            var head = new byte[len];
            using (var fs = fi.OpenRead()) fs.ReadExactly(head, 0, len);
            var firstLine = Encoding.UTF8.GetString(head).Split('\n')[0].TrimEnd('\r');
            if (firstLine.StartsWith(MagicPrefix, StringComparison.Ordinal))
            {
                var opId = firstLine.Substring(MagicPrefix.Length).Trim();
                return new Inspection(Kind.Confirmed, opId.Length > 0 ? opId : null);
            }
            if (firstLine.StartsWith(LegacyMagic, StringComparison.Ordinal))
                return new Inspection(Kind.Legacy);
            // Small file without any signature: ambiguous. NOT a stub by size alone -
            // could be a legitimate short video. Requires manual review, never auto-delete.
            if (fi.Length <= 64 * 1024) return new Inspection(Kind.Ambiguous);
            return new Inspection(Kind.NotStub);
        }
        catch { return new Inspection(Kind.Ambiguous); }
    }

    /// <summary>Stub bytes: mandatory magic header (with operation id) + the marker body,
    /// padded to at least minSize bytes (Cfg.StubSizeBytes) so the stub stays recognizable
    /// as garbage data. Padding is TRAILING - identity is head-bytes + size and the magic
    /// header always sits at the head, so inspection is unaffected.</summary>
    public static byte[] Build(string opId, string markerBody, int minSize = 0)
    {
        var header = MagicPrefix + (opId ?? Guid.NewGuid().ToString("N")) + "\n";
        var bytes = Encoding.UTF8.GetBytes(header + (markerBody ?? ""));
        if (minSize <= bytes.Length) return bytes;
        var padded = new byte[minSize];
        Array.Copy(bytes, padded, bytes.Length);
        for (var i = bytes.Length; i < minSize; i++) padded[i] = (byte)'\n';
        return padded;
    }
}