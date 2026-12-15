using System;
using System.IO;
using SkiaSharp;

namespace Jellyfin.Plugin.ArchiveOnDelete;

/// <summary>"ARCHIVED" picture badge: composites a centered badge over a darkened veil
/// on the item's Primary/Thumb images at archive time and stashes the originals so a
/// verified restore can put the untouched provider images back. Pure helpers + tiny file
/// protocol, so the regression harness can exercise it without a running Jellyfin.</summary>
public static class StubBadge
{
    public const string BadgeText = "ARCHIVED";

    public static string ImagesFolder(string dataFolder, string itemId) => Path.Combine(dataFolder, "images", itemId);

    public static string ManifestPath(string dataFolder, string itemId) => Path.Combine(ImagesFolder(dataFolder, itemId), "manifest.json");

    public static string OrigPath(string dataFolder, string itemId, string type) => Path.Combine(ImagesFolder(dataFolder, itemId), type + ".orig");

    public static string BadgePathFor(string dataFolder, string itemId, string type, bool jpeg) => Path.Combine(ImagesFolder(dataFolder, itemId), type + (jpeg ? ".badge.jpg" : ".badge.png"));

    /// <summary>True when a path points at one of our badge files (under {dataFolder}\images\*\*.badge.*).</summary>
    public static bool IsBadgePath(string dataFolder, string path)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(dataFolder)) return false;
        var root = Path.GetFullPath(ImagesFolder(dataFolder, string.Empty).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(path.Replace('/', Path.DirectorySeparatorChar));
        var cmp = StubRegistry.PathCmp;
        return full.StartsWith(root, cmp) && Path.GetFileName(full).Contains(".badge.", cmp);
    }

    /// <summary>Atomic file write: stage beside the target, then Move over it (same volume).
    /// A torn write can never leave a half-written file behind; a failed write leaves the
    /// previous content intact and removes the temp file. Used for the badge manifest (and
    /// any future small protocol file) so a crash mid-write is always recoverable.</summary>
    public static void WriteAtomic(string path, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
            throw;
        }
    }

    public static bool LooksJpeg(byte[] source) => source != null && source.Length > 3 && source[0] == 0xFF && source[1] == 0xD8 && source[2] == 0xFF;

    /// <summary>Dark veil over the WHOLE picture (alpha 0-255): darkens the background so
    /// the badge reads instantly and archived titles are recognisable at a glance.</summary>
    public const int VeilAlpha = 90;

    /// <summary>Fill alpha of the centered pill: dark enough for the white text to stay
    /// prominent and readable on any artwork.</summary>
    public const int PillAlpha = 210;

    /// <summary>Draw the ARCHIVED badge at the CENTER of an SKCanvas of w x h pixels: a
    /// dark veil over the whole picture, then the pill at the exact center - grid views
    /// crop edges, the center always survives, and the darkened surround gives archived
    /// titles immediate recognition.</summary>
    public static void Draw(SKCanvas canvas, int w, int h)
    {
        using (var veil = new SKPaint { Color = new SKColor(0, 0, 0, VeilAlpha), IsAntialias = true })
            canvas.DrawRect(0, 0, w, h, veil);
        var fontPx = Math.Max(11, (int)Math.Round(h * 0.085));
        using var typeface = SKTypeface.FromFamilyName(null, SKFontStyle.Bold);
        using var font = new SKFont(typeface, fontPx);
        var text = BadgeText;
        float textW = font.MeasureText(text);
        var padX = Math.Max(6, (int)Math.Round(h * 0.05));
        var pillH = fontPx + Math.Max(6, (int)Math.Round(h * 0.04));
        var pillW = (int)Math.Round(textW) + padX * 2;
        var cx = w / 2f;
        var cy = h / 2f;
        var rect = new SKRect(cx - pillW / 2f, cy - pillH / 2f, cx + pillW / 2f, cy + pillH / 2f);
        using (var fill = new SKPaint { Color = new SKColor(0, 0, 0, PillAlpha), IsAntialias = true })
            canvas.DrawRoundRect(rect, pillH * 0.5f, pillH * 0.5f, fill);
#pragma warning disable CS0618 // obsolete-in-this-SkiaSharp: TextSize/TextAlign members are the 2.x way
        using (var fg = new SKPaint { Color = SKColors.White, IsAntialias = true, TextSize = fontPx })
            canvas.DrawText(text, rect.MidX - textW / 2f, rect.MidY + fontPx * 0.35f, fg);
#pragma warning restore CS0618
    }

    /// <summary>Decode source, stamp the badge, re-encode into the source's container (jpeg stays jpeg q90, everything else png).</summary>
    public static byte[] Composite(byte[] source)
    {
        if (source == null || source.Length == 0) throw new InvalidDataException("empty image");
        using var bmp = SKBitmap.Decode(source);
        if (bmp == null) throw new InvalidDataException("image not decodable");
        if (bmp.Width <= 0 || bmp.Height <= 0) throw new InvalidDataException("image has no pixels");
        using (var canvas = new SKCanvas(bmp)) Draw(canvas, bmp.Width, bmp.Height);
        var jpeg = LooksJpeg(source);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(jpeg ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png, jpeg ? 90 : 100);
        var bytes = data.ToArray();
        if (bytes == null || bytes.Length == 0) throw new InvalidDataException("badge encode failed");
        return bytes;
    }
}

/// <summary>Manifest sidecar recording where each stashed original came from, so undo can
/// point the item's ImageInfos back at the untouched provider files and delete our copies.</summary>
public class StubBadgeManifestEntry
{
    public string Type { get; set; }
    public string OrigPath { get; set; }
    public string BadgePath { get; set; }
}
