using System;
using System.IO;

namespace Jellyfin.Plugin.ArchiveOnDelete;

/// <summary>Filesystem state as the delete filter and reconciliation must see it.</summary>
public enum ArchiveFileState { Exists, VerifiedMissing, Uncertain }

/// <summary>Three-state filesystem probe.
/// File.Exists alone cannot tell "genuinely absent" from "inaccessible right now"
/// (offline volume, unmapped drive, permission blip, AV lock, device-not-ready):
/// only a CONFIRMED absence may authorize the native-delete fall-through; every
/// other non-exists answer FAILS CLOSED.</summary>
public static class ArchiveFileProbe
{
    /// <summary>Test seam: swap the probe (null = the real one).</summary>
    public static Func<string, ArchiveFileState> TestSeam;

    public static ArchiveFileState Probe(string path)
    {
        var seam = TestSeam;
        if (seam != null) return seam(path);
        return ProbeReal(path);
    }

    /// <summary>Real probe: GetAttributes succeeding on a FILE means Exists. A DIRECTORY
    /// at a media path is Uncertain, never VerifiedMissing: the native delete resolves
    /// delete paths that can include containing directories, so treating "the path is a
    /// folder" as confirmed absence could green-light a recursive sweep.
    /// FileNotFoundException is a confirmed absence. DirectoryNotFoundException is NOT
    /// proof of absence: an unmapped/offline drive (or an unreachable UNC root) answers
    /// it for EVERY path beneath - the miss is confirmed only when some ancestor of the
    /// path actually resolves (the tree then lives on reachable storage). EVERYTHING
    /// else (access denied, device not ready, IO blips, path too long) is Uncertain -
    /// never a green light.</summary>
    public static ArchiveFileState ProbeReal(string path)
    {
        try
        {
            var attr = File.GetAttributes(path);
            return (attr & FileAttributes.Directory) != 0 ? ArchiveFileState.Uncertain : ArchiveFileState.Exists;
        }
        catch (FileNotFoundException) { return ArchiveFileState.VerifiedMissing; }
        catch (DirectoryNotFoundException)
        {
            // An unanswered ROOT is indistinguishable from a genuinely deleted folder
            // unless a parent provably resolves.
            return AncestorResolves(path) ? ArchiveFileState.VerifiedMissing : ArchiveFileState.Uncertain;
        }
        catch { return ArchiveFileState.Uncertain; }
    }

    /// <summary>Walk up from the path: the first ancestor that answers at all confirms
    /// the tree sits on reachable storage (absence confirmed). Reaching the root without
    /// a hit = the root itself is unreachable (unmapped drive, offline share) -> false.
    /// Any other error (denied, not-ready,...) is also unconfirmed -> false.</summary>
    private static bool AncestorResolves(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(path ?? "");
            while (!string.IsNullOrEmpty(dir))
            {
                try { File.GetAttributes(dir); return true; }
                catch (FileNotFoundException) { dir = Path.GetDirectoryName(dir); continue; }
                catch (DirectoryNotFoundException) { dir = Path.GetDirectoryName(dir); continue; }
                catch { return false; }
            }
            return false;
        }
        catch { return false; }
    }
}
