using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.MediaEncoding.Keyframes;

namespace Jellyfin.Plugin.CastCodecBlock;

/// <summary>
/// Rewrites Jellyfin's ffmpeg command for remuxed HLS so that ffmpeg cuts at exactly the times in the playlist.
/// Jellyfin makes the playlist from the keyframes in the file's index, while ffmpeg's hls muxer cuts at the keyframes
/// it meets in the video, counted from where it started. When the index leaves keyframes out, or after a seek, the two
/// drift apart and subtitles run out of step. The segment muxer accepts a list of cut times instead.
/// Same approach as jellyfin/jellyfin#18383.
/// </summary>
public static partial class SegmentAligner
{
    // Linux allows 128 KiB per argument
    private const int MaxCutArgumentsLength = 120_000;

    // Jellyfin never seeks closer than this to the end of a file
    private const long SeekMarginFromEndTicks = 5 * TimeSpan.TicksPerSecond;

    /// <summary>
    /// Start of every playlist segment in ticks. Has to give the same result as DynamicHlsPlaylistGenerator:
    /// ComputeSegments followed by the summing in CreateMainPlaylist.
    /// </summary>
    public static long[] GetSegmentStarts(KeyframeData data, int segmentLengthSeconds)
    {
        var keyframes = data.KeyframeTicks;
        var total = keyframes.Count > 0 ? Math.Max(data.TotalDuration, keyframes[^1]) : data.TotalDuration;
        var step = TimeSpan.FromSeconds(segmentLengthSeconds).Ticks;
        var starts = new List<long>();
        long last = 0;
        long position = 0;
        var cut = step;

        void Add(long length)
        {
            starts.Add(position);
            position += Convert.ToInt64(TimeSpan.FromTicks(length).TotalSeconds * TimeSpan.TicksPerSecond);
        }

        foreach (var keyframe in keyframes)
        {
            if (keyframe >= cut)
            {
                Add(keyframe - last);
                last = keyframe;
                cut += step;
            }
        }

        if (total > last)
        {
            Add(total - last);
        }

        return [.. starts];
    }

    /// <summary>
    /// Returns the rewritten command, or null with a reason when Jellyfin's own command has to be kept.
    /// </summary>
    public static AlignedCommand? Rewrite(
        string command,
        long[] starts,
        long firstKeyframeTicks,
        long requestedTicks,
        long runTimeTicks,
        out string reason)
    {
        var muxer = HlsMuxer().Match(command);
        if (!muxer.Success)
        {
            reason = "the ffmpeg command has an unknown form";
            return null;
        }

        var requested = int.Parse(muxer.Groups["start"].Value, CultureInfo.InvariantCulture);

        // Another position means the client holds a playlist that was made from other keyframe data
        if (requested >= starts.Length || starts[requested] != requestedTicks)
        {
            reason = "the requested segment is not in the keyframe playlist";
            return null;
        }

        // The muxers write different init files, so one stream has to keep one muxer: judge by the longest list
        if (CutArguments(starts, 0, firstKeyframeTicks).Length > MaxCutArgumentsLength)
        {
            reason = "the list of cut times is too long";
            return null;
        }

        // A seek near the end is clamped, so start at the last segment that can still be reached
        var first = requested;
        var maxStart = runTimeTicks > 0 ? Math.Max(runTimeTicks - SeekMarginFromEndTicks, 0) : long.MaxValue;
        while (first > 0 && starts[first] > maxStart)
        {
            first--;
        }

        var head = command[..muxer.Index];
        var input = head.IndexOf(" -i ", StringComparison.Ordinal);
        var seeks = Seek().Matches(head);
        if (input < 0 || seeks.Count > 1 || (seeks.Count == 1 && seeks[0].Index > input) || (seeks.Count == 0 && first > 0))
        {
            reason = "the seek in the ffmpeg command has an unknown form";
            return null;
        }

        if (seeks.Count == 1)
        {
            // Jellyfin seeks half a second past the keyframe, which can land on a later one. Seek to the keyframe itself;
            // -copypriorss 0 drops the packets before it when ffmpeg lands earlier.
            var time = first > 0
                ? "-ss " + TimeSpan.FromTicks(starts[first]).ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture)
                : string.Empty;
            head = string.Concat(head.AsSpan(0, seeks[0].Index), time, head.AsSpan(seeks[0].Index + seeks[0].Length));
        }

        // Would start the converted audio before the video
        head = head.Replace("-noaccurate_seek", string.Empty, StringComparison.Ordinal);

        var target = muxer.Groups["target"].Value;
        var isMp4 = target.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);

        // Each segment has its own muxer that only sees these options, so avoid_negative_ts is repeated here.
        // The fMP4 init file is written before the first packet, so there is no edit list for the first frame's offset:
        // frag_discont and negative_cts_offsets put the segment on the keyframe's own time.
        var format = isMp4
            ? "-segment_format mp4 -segment_format_options movflags=+frag_custom+dash+frag_discont+skip_sidx+negative_cts_offsets:avoid_negative_ts=disabled"
                + $" -segment_header_filename \"{target.Replace("%d", "-1", StringComparison.Ordinal)}\""
            : "-segment_format mpegts -segment_format_options avoid_negative_ts=disabled";

        var rewritten = string.Create(
            CultureInfo.InvariantCulture,
            $"{head} -max_delay 5000000 {(first > 0 ? "-copypriorss 0 " : string.Empty)}-f segment {format} -segment_start_number {first} {CutArguments(starts, first, firstKeyframeTicks)} -y \"{target}\"");

        reason = string.Empty;
        return new AlignedCommand(rewritten, first, starts[first], target);
    }

    private static string CutArguments(long[] starts, int first, long firstKeyframeTicks)
    {
        // Relative to the first packet: the keyframe the run starts on. From segment 0 that is the first keyframe
        // of the file, which can be later than 0.
        var origin = first == 0 ? firstKeyframeTicks : starts[first];
        var times = starts
            .Skip(first + 1)
            .Select(t => TimeSpan.FromTicks(t - origin).TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture))
            .ToArray();

        // The list can't be empty; a day keeps the rest in one segment
        return times.Length == 0
            ? "-segment_time 86400"
            : "-segment_times " + string.Join(',', times) + " -segment_time_delta 0.001";
    }

    // The end of the command DynamicHlsController builds for a normal (VOD) stream
    [GeneratedRegex(
        """ -f hls -max_delay 5000000 -hls_time \d+ -hls_segment_type (?:mpegts|fmp4 -hls_fmp4_init_filename "[^"]+") -start_number (?<start>\d+) -hls_segment_filename "(?<target>[^"%]+%d\.(?:mp4|ts))" -hls_playlist_type vod -hls_list_size 0(?: -hls_segment_options \S+)? -y "[^"]+"\s*$""",
        RegexOptions.CultureInvariant)]
    private static partial Regex HlsMuxer();

    [GeneratedRegex(@"(?<=^|\s)-ss \d+:\d{2}:\d{2}(?:\.\d+)?(?=\s)", RegexOptions.CultureInvariant)]
    private static partial Regex Seek();
}

/// <summary>A rewritten ffmpeg command.</summary>
/// <param name="Arguments">The arguments for ffmpeg.</param>
/// <param name="FirstSegment">The first segment it writes.</param>
/// <param name="StartTicks">Where that segment starts.</param>
/// <param name="SegmentPattern">Path of the segments, with %d for the number.</param>
public sealed record AlignedCommand(string Arguments, int FirstSegment, long StartTicks, string SegmentPattern);
