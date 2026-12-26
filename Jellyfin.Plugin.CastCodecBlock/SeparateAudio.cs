using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.CastCodecBlock;

/// <summary>
/// Sends Dolby sound next to the video instead of inside it. Jellyfin puts both in the same HLS segments, and Google's
/// cast player refuses Dolby there, so the receiver only asks for AAC. This adds a second output to the same ffmpeg
/// command: the original sound, cut at the same times as the video.
/// Can go once jellyfin/jellyfin#18664 or something like it is in Jellyfin.
/// </summary>
public static partial class SeparateAudio
{
    /// <summary>In the URL of the audio playlist. Jellyfin copies the query to the segments.</summary>
    public const string Marker = "CastCodecBlockAudio";

    /// <summary>Not .mp4: Jellyfin counts those to see how far ffmpeg is. It does delete these with the rest.</summary>
    public const string Extension = ".m4s";

    private static readonly ConcurrentDictionary<string, SeparateAudioStream> _streams = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> _failed = new(StringComparer.OrdinalIgnoreCase);

    public static void Announce(string playSessionId, string mediaSourceId)
    {
        foreach (var old in _streams.Where(s => DateTime.UtcNow - s.Value.Created > TimeSpan.FromDays(1)))
        {
            _streams.TryRemove(old);
        }

        _streams[playSessionId] = new SeparateAudioStream(mediaSourceId);
    }

    public static SeparateAudioStream? Find(string? playSessionId) =>
        !string.IsNullOrEmpty(playSessionId) && _streams.TryGetValue(playSessionId, out var stream) ? stream : null;

    /// <summary>Don't try this file again until Jellyfin restarts.</summary>
    public static void MarkFailed(string mediaSourceId) => _failed[mediaSourceId] = true;

    public static bool HasFailed(string mediaSourceId) => _failed.ContainsKey(mediaSourceId);

    /// <summary>The name of a codec in an HLS menu, or null if it isn't Dolby sound that fits here.</summary>
    public static string? GetCodecName(string? codec) => codec?.ToLowerInvariant() switch
    {
        "eac3" => "ec-3",
        "ac3" => "ac-3",
        _ => null
    };

    /// <summary>Adds the separate sound to a menu with one video, or returns null if the menu has another form.</summary>
    public static string? AddToMenu(string menu, string codecName, int channels, string? language)
    {
        var lines = menu.ReplaceLineEndings("\n").Split('\n').ToList();
        var index = lines.FindIndex(l => l.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal));
        if (index < 0
            || index + 1 >= lines.Count
            || lines.FindIndex(index + 1, l => l.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)) >= 0
            || lines.Exists(l => l.StartsWith("#EXT-X-MEDIA:TYPE=AUDIO", StringComparison.Ordinal))
            || !lines[index + 1].Contains(".m3u8?", StringComparison.Ordinal)
            || lines[index + 1].Contains('"', StringComparison.Ordinal))
        {
            return null;
        }

        var codecs = AacInCodecs().Match(lines[index]);
        if (!codecs.Success)
        {
            return null;
        }

        var name = codecs.Groups["aac"];
        lines[index] = string.Concat(lines[index].AsSpan(0, name.Index), codecName, lines[index].AsSpan(name.Index + name.Length))
            + ",AUDIO=\"original\"";
        var spoken = language is not null && LanguageCode().IsMatch(language) ? $"LANGUAGE=\"{language}\"," : string.Empty;
        lines.Insert(index, string.Create(
            CultureInfo.InvariantCulture,
            $"#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"original\",NAME=\"Original\",{spoken}DEFAULT=YES,AUTOSELECT=YES,CHANNELS=\"{channels}\",URI=\"{lines[index + 1]}&{Marker}=1\""));
        return string.Join('\n', lines);
    }

    /// <summary>
    /// Takes the sound out of the video output of an aligned command and adds an output that copies the original.
    /// Returns null if the command has another form.
    /// </summary>
    public static AlignedCommand? Split(AlignedCommand command)
    {
        var arguments = command.Arguments;
        var maps = Maps().Matches(arguments);
        var sound = SoundOptions().Matches(arguments);
        var cuts = Cuts().Match(arguments);
        if (maps.Count != 1
            || sound.Count != 1
            || !cuts.Success
            || sound[0].Index < maps[0].Index
            || cuts.Index < sound[0].Index
            || !command.SegmentPattern.EndsWith("%d.mp4", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var target = GetPattern(command.SegmentPattern);
        var output = " -map_metadata -1 -map_chapters -1 -map 0:" + maps[0].Groups["audio"].Value
            + " -codec:a:0 copy -avoid_negative_ts disabled -max_muxing_queue_size 2048 -max_delay 5000000"
            + (command.FirstSegment > 0 ? " -copypriorss 0" : string.Empty)

            // Dolby sound is only described once a packet was seen, hence delay_moov. That needs a header in every
            // segment; it is always the same and taken off again in SeparateAudioStream.
            + " -f segment -segment_format mp4"
            + " -segment_format_options movflags=+frag_custom+dash+frag_discont+delay_moov+skip_sidx:avoid_negative_ts=disabled:use_editlist=0"
            + cuts.Groups["cuts"].Value + " -y \"" + target + "\"";

        // From back to front, so the positions stay right
        arguments = string.Concat(arguments.AsSpan(0, sound[0].Index), " -an", arguments.AsSpan(sound[0].Index + sound[0].Length));
        var audioMap = maps[0].Groups["map"];
        arguments = string.Concat(arguments.AsSpan(0, audioMap.Index), arguments.AsSpan(audioMap.Index + audioMap.Length));
        return command with { Arguments = arguments + output };
    }

    /// <summary>Path of the sound segments that belong to video segments.</summary>
    public static string GetPattern(string videoPattern) => Path.ChangeExtension(videoPattern, Extension);

    /// <summary>Splits a segment into its header (ftyp, moov) and its media (moof, mdat). Null if it isn't complete.</summary>
    public static (byte[] Header, byte[] Media)? SplitSegment(byte[] segment)
    {
        using var header = new MemoryStream();
        using var media = new MemoryStream();
        var position = 0;
        while (position < segment.Length)
        {
            if (segment.Length - position < 8)
            {
                return null;
            }

            var size = BinaryPrimitives.ReadUInt32BigEndian(segment.AsSpan(position));
            if (size < 8 || size > segment.Length - position)
            {
                return null;
            }

            var box = segment.AsSpan(position, (int)size);
            var type = box.Slice(4, 4);
            if (type.SequenceEqual("ftyp"u8) || type.SequenceEqual("moov"u8))
            {
                header.Write(box);
            }
            else if (type.SequenceEqual("moof"u8) || type.SequenceEqual("mdat"u8))
            {
                media.Write(box);
            }

            position += (int)size;
        }

        return header.Length > 0 && media.Length > 0 ? (header.ToArray(), media.ToArray()) : null;
    }

    [GeneratedRegex("CODECS=\"[^\",]+,(?<aac>mp4a\\.40\\.\\d+)\"")]
    private static partial Regex AacInCodecs();

    [GeneratedRegex("^[A-Za-z]{2,3}$")]
    private static partial Regex LanguageCode();

    // The parts of the command that EncodingHelper and DynamicHlsController build
    [GeneratedRegex(@"(?<= -map 0:\d+)(?<map> -map 0:(?<audio>\d+))(?= )", RegexOptions.CultureInvariant)]
    private static partial Regex Maps();

    [GeneratedRegex(@" -codec:a:0 .*?(?= -copyts )", RegexOptions.CultureInvariant)]
    private static partial Regex SoundOptions();

    [GeneratedRegex(@"(?<cuts> -segment_start_number \d+ (?:-segment_times [\d.,]+ -segment_time_delta [\d.]+|-segment_time \d+)) -y ""[^""]+""$", RegexOptions.CultureInvariant)]
    private static partial Regex Cuts();
}

/// <summary>The separate sound of one playback.</summary>
public sealed class SeparateAudioStream(string mediaSourceId)
{
    private volatile Output? _output;
    private volatile byte[]? _header;

    public string MediaSourceId { get; } = mediaSourceId;

    public DateTime Created { get; } = DateTime.UtcNow;

    public void SetOutput(string pattern, int firstSegment) => _output = new Output(pattern, firstSegment);

    /// <summary>
    /// Waits until ffmpeg has finished a segment and returns it. -1 is the header.
    /// </summary>
    /// <param name="index">Number of the segment.</param>
    /// <param name="hasFinished">Whether ffmpeg has written everything.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="cancellationToken">Stops the waiting.</param>
    /// <returns>The segment, or null if it didn't come.</returns>
    public async Task<byte[]?> ReadAsync(int index, Func<bool> hasFinished, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (index < -1)
        {
            return null;
        }

        var end = DateTime.UtcNow + timeout;
        while (true)
        {
            if (index == -1 && _header is { } known)
            {
                return known;
            }

            // Read again every round: a seek starts ffmpeg at another segment
            if (_output is { } output)
            {
                var wanted = index == -1 ? output.FirstSegment : index;

                // First ask whether ffmpeg is done, then look: the other way round could miss the last segment
                var finished = hasFinished();
                if (File.Exists(output.GetPath(wanted)) && (finished || File.Exists(output.GetPath(wanted + 1))))
                {
                    try
                    {
                        var bytes = await File.ReadAllBytesAsync(output.GetPath(wanted), cancellationToken).ConfigureAwait(false);
                        if (SeparateAudio.SplitSegment(bytes) is { } parts)
                        {
                            _header = parts.Header;
                            return index == -1 ? parts.Header : parts.Media;
                        }
                    }
                    catch (IOException)
                    {
                        // Just removed by a seek
                    }
                }
            }

            if (DateTime.UtcNow >= end)
            {
                return null;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed record Output(string Pattern, int FirstSegment)
    {
        public string GetPath(int index) =>
            Pattern.Replace("%d", index.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }
}
