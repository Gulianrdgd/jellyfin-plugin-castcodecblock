using System.Globalization;
using Jellyfin.MediaEncoding.Keyframes;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.Streaming;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CastCodecBlock;

/// <summary>
/// Sits in front of Jellyfin's own transcode manager and passes everything on. Only the ffmpeg command of remuxed HLS
/// streams changes, see <see cref="SegmentAligner"/>. If anything is unexpected, Jellyfin's own command is used.
/// </summary>
public sealed class AligningTranscodeManager : ITranscodeManager
{
    private static readonly Version _minFfmpeg = new(6, 0);

    private readonly ITranscodeManager _inner;
    private readonly IKeyframeRepository _keyframes;
    private readonly IServerConfigurationManager _serverConfig;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly IHttpContextAccessor _http;
    private readonly ISessionManager _sessions;
    private readonly ILogger<AligningTranscodeManager> _logger;

    public AligningTranscodeManager(
        ITranscodeManager inner,
        IKeyframeRepository keyframes,
        IServerConfigurationManager serverConfig,
        IMediaEncoder mediaEncoder,
        IHttpContextAccessor http,
        ISessionManager sessions,
        ILogger<AligningTranscodeManager> logger)
    {
        _inner = inner;
        _keyframes = keyframes;
        _serverConfig = serverConfig;
        _mediaEncoder = mediaEncoder;
        _http = http;
        _sessions = sessions;
        _logger = logger;
    }

    public Task<TranscodingJob> StartFfMpeg(
        StreamState state,
        string outputPath,
        string commandLineArguments,
        Guid userId,
        TranscodingJobType transcodingJobType,
        CancellationTokenSource cancellationTokenSource,
        string? workingDirectory = null)
    {
        var sound = transcodingJobType == TranscodingJobType.Hls ? SeparateAudio.Find(state.Request.PlaySessionId) : null;
        var soundIsSeparate = false;
        try
        {
            commandLineArguments = Align(state, commandLineArguments, transcodingJobType, sound, out soundIsSeparate);
        }
        catch (Exception ex)
        {
            // Never break playback because of this plugin.
            _logger.LogError(ex, "Cast Codec Block: could not align the segments, using Jellyfin's own command");
        }

        if (sound is not null && !soundIsSeparate)
        {
            // The TV was promised separate sound, so this playback will fail. The next one gets the usual menu.
            SeparateAudio.MarkFailed(sound.MediaSourceId);
            _logger.LogWarning("Cast Codec Block: could not separate the sound, not trying this file again until a restart");
        }

        return _inner.StartFfMpeg(
            state,
            outputPath,
            commandLineArguments,
            userId,
            transcodingJobType,
            cancellationTokenSource,
            workingDirectory);
    }

    public TranscodingJob? GetTranscodingJob(string playSessionId) => _inner.GetTranscodingJob(playSessionId);

    public TranscodingJob? GetTranscodingJob(string path, TranscodingJobType type) => _inner.GetTranscodingJob(path, type);

    public void PingTranscodingJob(string playSessionId, bool? isUserPaused) => _inner.PingTranscodingJob(playSessionId, isUserPaused);

    public Task KillTranscodingJobs(string deviceId, string? playSessionId, Func<string, bool> deleteFiles)
        => _inner.KillTranscodingJobs(deviceId, playSessionId, deleteFiles);

    public void ReportTranscodingProgress(
        TranscodingJob job,
        StreamState state,
        TimeSpan? transcodingPosition,
        float? framerate,
        double? percentComplete,
        long? bytesTranscoded,
        int? bitRate)
        => _inner.ReportTranscodingProgress(job, state, transcodingPosition, framerate, percentComplete, bytesTranscoded, bitRate);

    public TranscodingJob? OnTranscodeBeginRequest(string path, TranscodingJobType type) => _inner.OnTranscodeBeginRequest(path, type);

    public void OnTranscodeEndRequest(TranscodingJob job) => _inner.OnTranscodeEndRequest(job);

    public ValueTask<IDisposable> LockAsync(string outputPath, CancellationToken cancellationToken)
        => _inner.LockAsync(outputPath, cancellationToken);

    /// <summary>Whether Jellyfin has the keyframes of a file. Without these the playlist is an even grid that has nothing to do with them.</summary>
    internal static KeyframeData? GetKeyframes(IKeyframeRepository keyframes, IServerConfigurationManager serverConfig, string? path, string? mediaSourceId)
    {
        var extension = Path.GetExtension(path)?.TrimStart('.');
        return !string.IsNullOrEmpty(extension)
            && serverConfig.GetEncodingOptions().AllowOnDemandMetadataBasedKeyframeExtractionForExtensions
                .Any(e => string.Equals(e.TrimStart('.'), extension, StringComparison.OrdinalIgnoreCase))
            && Guid.TryParse(mediaSourceId, out var id)
            && keyframes.GetKeyframeData(id).FirstOrDefault() is { KeyframeTicks.Count: > 0 } data
                ? data
                : null;
    }

    private string Align(StreamState state, string command, TranscodingJobType type, SeparateAudioStream? sound, out bool soundIsSeparate)
    {
        soundIsSeparate = false;
        var config = Plugin.Instance?.Configuration;
        if (config is null
            || !config.Enabled
            || !config.AlignSegments
            || type != TranscodingJobType.Hls
            || !state.IsOutputVideo
            || !EncodingHelper.IsCopyCodec(state.OutputVideoCodec)
            || _mediaEncoder.EncoderVersion < _minFfmpeg)
        {
            return command;
        }

        var client = GetClient(state);
        if (!config.AlignForAllClients && !DeviceProfileFilter.ClientMatches(config.ClientNames, client))
        {
            return Keep(command, $"client {client ?? "unknown"} is not in the list");
        }

        // The mp4 muxer needs a packet to describe these, but the segment muxer writes the init file before the first one
        if (string.Equals(state.Request.SegmentContainer, "mp4", StringComparison.OrdinalIgnoreCase)
            && EncodingHelper.IsCopyCodec(state.OutputAudioCodec)
            && state.AudioStream?.Codec?.ToLowerInvariant() is "ac3" or "eac3" or "truehd")
        {
            return Keep(command, "copied Dolby audio can't be used with this");
        }

        if (GetKeyframes(_keyframes, _serverConfig, state.MediaPath, state.Request.MediaSourceId) is not { } data)
        {
            return Keep(command, "there is no keyframe data for this file");
        }

        var result = SegmentAligner.Rewrite(
            command,
            SegmentAligner.GetSegmentStarts(data, state.SegmentLength),
            data.KeyframeTicks[0],
            state.Request.CurrentRuntimeTicks,
            state.RunTimeTicks ?? 0,
            out var reason);
        if (result is null)
        {
            return Keep(command, reason);
        }

        if (sound is not null && SeparateAudio.GetCodecName(state.AudioStream?.Codec) is not null && SeparateAudio.Split(result) is { } split)
        {
            result = split;
            var pattern = SeparateAudio.GetPattern(result.SegmentPattern);
            DeleteSegmentsFrom(pattern, result.FirstSegment);
            sound.SetOutput(pattern, result.FirstSegment);
            soundIsSeparate = true;
        }

        DeleteSegmentsFrom(result.SegmentPattern, result.FirstSegment);
        state.Request.StartTimeTicks = result.StartTicks;
        _logger.LogInformation(
            "Cast Codec Block: segments cut at the playlist's own times, from segment {Segment} at {Start} for client {Client}, sound {Sound}",
            result.FirstSegment,
            TimeSpan.FromTicks(result.StartTicks),
            client,
            soundIsSeparate ? "separate and original" : "with the video");
        return result.Arguments;
    }

    /// <summary>
    /// A cast receiver fetches segments with only the token of the phone that started the cast, so the request itself
    /// counts as the phone. The device ID in the URL is the receiver's own: find its session first.
    /// </summary>
    private string? GetClient(StreamState state)
    {
        var deviceId = state.Request.DeviceId;
        var session = string.IsNullOrEmpty(deviceId)
            ? null
            : _sessions.Sessions
                .Where(s => string.Equals(s.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                .MaxBy(s => s.LastActivityDate);
        return session?.Client ?? _http.HttpContext?.User.FindFirst(DeviceProfileFilter.ClientClaim)?.Value;
    }

    private string Keep(string command, string reason)
    {
        _logger.LogInformation("Cast Codec Block: segments not aligned: {Reason}", reason);
        return command;
    }

    /// <summary>
    /// Jellyfin sends segment N as soon as N + 1 exists. A segment left by an earlier run would make an unfinished one
    /// look ready.
    /// </summary>
    private static void DeleteSegmentsFrom(string pattern, int first)
    {
        var folder = Path.GetDirectoryName(pattern);
        var extension = Path.GetExtension(pattern);
        var prefix = Path.GetFileNameWithoutExtension(pattern).Replace("%d", string.Empty, StringComparison.Ordinal);
        if (string.IsNullOrEmpty(folder) || prefix.Length == 0 || !Directory.Exists(folder))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(folder, prefix + "*" + extension))
        {
            // NumberStyles.None leaves out the init file, "<prefix>-1"
            var number = Path.GetFileNameWithoutExtension(file).AsSpan(prefix.Length);
            if (int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index >= first)
            {
                File.Delete(file);
            }
        }
    }
}
