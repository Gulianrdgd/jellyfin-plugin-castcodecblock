using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.CastCodecBlock;

/// <summary>
/// For HDR video Jellyfin's HLS menu lists the original and an SDR transcode with the same bandwidth. Google's cast
/// player takes the SDR one if the TV's browser doesn't report an HDR screen, even when the TV says it can play HDR.
/// </summary>
public static partial class HdrMenu
{
    /// <summary>
    /// Leaves out the transcodes if the client announced support for the range of the original.
    /// </summary>
    /// <param name="menu">The master playlist.</param>
    /// <param name="supportedRanges">Gives the announced ranges for a codec (hevc, av1), e.g. "SDR,HDR10".</param>
    /// <returns>The shorter menu, or null if it should stay as it is.</returns>
    public static string? KeepOriginal(string menu, Func<string, string?> supportedRanges)
    {
        var lines = menu.ReplaceLineEndings("\n").Split('\n');
        var kept = new List<string>();
        var originals = 0;
        var dropped = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal) || i + 1 >= lines.Length)
            {
                kept.Add(lines[i]);
                continue;
            }

            var info = lines[i];
            var url = lines[++i];
            if (url.Contains("AllowVideoStreamCopy=false", StringComparison.OrdinalIgnoreCase))
            {
                dropped++;
                continue;
            }

            var ranges = AnnouncedRanges(info, supportedRanges);
            if (!IsSupportedHdr(info, ranges))
            {
                return null;
            }

            // Jellyfin always advertises Dolby Vision, but only labels the video as such for clients that announced it.
            // A TV that supports it anyway then picks it, and its browser rejects the video: the types don't match.
            if (!ranges.Any(r => r.StartsWith("DOVI", StringComparison.OrdinalIgnoreCase)))
            {
                info = DolbyVisionRegex().Replace(info, string.Empty);
            }

            originals++;
            kept.Add(info);
            kept.Add(url);
        }

        return originals > 0 && dropped > 0 ? string.Join('\n', kept) : null;
    }

    private static string[] AnnouncedRanges(string info, Func<string, string?> supportedRanges)
    {
        var codec = CodecRegex().Match(info).Groups[1].Value switch
        {
            "hvc1" or "hev1" or "dvh1" or "dvhe" => "hevc",
            "av01" or "dav1" => "av1",
            _ => null
        };
        return codec is null
            ? []
            : (supportedRanges(codec) ?? string.Empty).Split([',', '|'], StringSplitOptions.TrimEntries);
    }

    private static bool IsSupportedHdr(string info, string[] ranges)
    {
        var needed = info.Contains("VIDEO-RANGE=PQ", StringComparison.Ordinal) ? "HDR10"
            : info.Contains("VIDEO-RANGE=HLG", StringComparison.Ordinal) ? "HLG"
            : null;
        return needed is not null && ranges.Contains(needed, StringComparer.OrdinalIgnoreCase);
    }

    [GeneratedRegex("CODECS=\"(\\w{4})")]
    private static partial Regex CodecRegex();

    [GeneratedRegex(",SUPPLEMENTAL-CODECS=\"(dvh1|dav1)[^\"]*\"")]
    private static partial Regex DolbyVisionRegex();
}
