using System.Collections.Concurrent;
using System.Text;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CastCodecBlock;

/// <summary>Applies <see cref="HdrMenu"/> and <see cref="SeparateAudio"/> to the HLS menu of the configured clients.</summary>
public sealed class HdrMenuFilter : IAsyncActionFilter
{
    // Asking again this soon means it didn't start: leave out the separate sound then, and after that give the full menu
    private static readonly TimeSpan _retryWindow = TimeSpan.FromSeconds(60);
    private static readonly ConcurrentDictionary<string, Served> _served = new();

    // Reasons that say nothing against copying the video
    private static readonly HashSet<string> _harmlessReasons = new(StringComparer.OrdinalIgnoreCase)
    {
        "ContainerNotSupported", "VideoCodecNotSupported", "AudioCodecNotSupported", "AudioChannelsNotSupported",
        "AudioProfileNotSupported", "AudioSampleRateNotSupported", "AudioBitDepthNotSupported", "AudioBitrateNotSupported",
        "SecondaryAudioNotSupported", "DirectPlayError"
    };

    private readonly ISessionManager _sessions;
    private readonly ILibraryManager _library;
    private readonly IKeyframeRepository _keyframes;
    private readonly IServerConfigurationManager _serverConfig;
    private readonly ILogger<HdrMenuFilter> _logger;

    public HdrMenuFilter(
        ISessionManager sessions,
        ILibraryManager library,
        IKeyframeRepository keyframes,
        IServerConfigurationManager serverConfig,
        ILogger<HdrMenuFilter> logger)
    {
        _sessions = sessions;
        _library = library;
        _keyframes = keyframes;
        _serverConfig = serverConfig;
        _logger = logger;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var executed = await next().ConfigureAwait(false);
        LogStart(context, executed);
        if (context.ActionDescriptor is not ControllerActionDescriptor { ActionName: "GetMasterHlsVideoPlaylist" }
            || executed.Result is not FileContentResult { FileContents.Length: > 0 } result)
        {
            return;
        }

        try
        {
            if (Shorten(context, result.FileContents) is { } menu)
            {
                executed.Result = new FileContentResult(Encoding.UTF8.GetBytes(menu), result.ContentType);
            }
        }
        catch (Exception ex)
        {
            // Never break playback because of this plugin.
            _logger.LogError(ex, "Cast Codec Block: could not change the menu, leaving it as it is");
        }
    }

    /// <summary>Shows what a TV fetches in the first seconds, to tell why a film doesn't start.</summary>
    private void LogStart(ActionExecutingContext context, ActionExecutedContext executed)
    {
        var request = context.HttpContext.Request;
        if (request.Path.Value is not { } path
            || !path.Contains("/hls1/", StringComparison.OrdinalIgnoreCase)
            || !_served.TryGetValue(request.Query["DeviceId"] + "/" + request.Query["MediaSourceId"], out var served)
            || DateTime.UtcNow - served.Time > TimeSpan.FromSeconds(20))
        {
            return;
        }

        _logger.LogInformation(
            "Cast Codec Block: {Seconds:F1}s after the HDR menu the TV fetched {Piece} ({Result})",
            (DateTime.UtcNow - served.Time).TotalSeconds,
            path[(path.LastIndexOf('/') + 1)..],
            executed.Exception?.GetType().Name ?? executed.Result?.GetType().Name);
    }

    private string? Shorten(ActionExecutingContext context, byte[] contents)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || !config.Enabled || !(config.PreferOriginalHdr || config.SeparateDolbyAudio))
        {
            return null;
        }

        var query = context.HttpContext.Request.Query;
        var original = Encoding.UTF8.GetString(contents);
        var hdr = config.PreferOriginalHdr ? HdrMenu.KeepOriginal(original, codec => query[codec + "-rangetype"]) : null;
        if (hdr is null && !config.SeparateDolbyAudio)
        {
            return null;
        }

        // A receiver sends the token of the phone, but its own device ID
        var deviceId = query["DeviceId"].ToString();
        var session = _sessions.Sessions
            .Where(s => string.Equals(s.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            .MaxBy(s => s.LastActivityDate);
        var client = session?.Client ?? context.HttpContext.User.FindFirst(DeviceProfileFilter.ClientClaim)?.Value;
        if (!DeviceProfileFilter.ClientMatches(config.ClientNames, client))
        {
            if (hdr is not null)
            {
                _logger.LogInformation("Cast Codec Block: HDR menu left as it is, client {Client} is not in the list", client);
            }

            return null;
        }

        var now = DateTime.UtcNow;
        foreach (var old in _served.Where(s => now - s.Value.Time > _retryWindow))
        {
            _served.TryRemove(old);
        }

        var key = deviceId + "/" + query["MediaSourceId"];
        _served.TryRemove(key, out var earlier);
        if (earlier is { SeparateSound: false })
        {
            _logger.LogInformation("Cast Codec Block: {Client} asked for the same film again within a minute, giving the full menu", client);
            return null;
        }

        string? sound = null;
        if (config.SeparateDolbyAudio)
        {
            var reason = "the last try with it didn't start";
            sound = earlier is null ? AddSound(query, session, hdr ?? original, hdr is not null, out reason) : null;
            if (sound is null)
            {
                _logger.LogInformation("Cast Codec Block: sound stays with the video: {Reason}", reason);
            }
        }

        if ((sound ?? hdr) is not { } menu)
        {
            return null;
        }

        _served[key] = new Served(now, sound is not null);
        if (sound is not null)
        {
            _logger.LogInformation("Cast Codec Block: offered the original Dolby sound to {Client}", client);
        }

        if (hdr is not null)
        {
            _logger.LogInformation("Cast Codec Block: only offered the original HDR video to {Client}, browser {Browser}", client, context.HttpContext.Request.Headers.UserAgent.ToString());
        }

        return menu;
    }

    /// <summary>
    /// Everything has to be right before the TV gets the menu: once it expects separate sound there is no way back.
    /// </summary>
    private string? AddSound(IQueryCollection query, SessionInfo? session, string menu, bool videoIsOriginal, out string reason)
    {
        var mediaSourceId = query["MediaSourceId"].ToString();
        var playSessionId = query["PlaySessionId"].ToString();
        if (!string.Equals(query["SegmentContainer"], "mp4", StringComparison.OrdinalIgnoreCase)
            || playSessionId.Length == 0
            || !Guid.TryParse(mediaSourceId, out var id)
            || _library.GetItemById(id) is not { } item)
        {
            reason = "this stream has another form";
            return null;
        }

        if (SeparateAudio.HasFailed(mediaSourceId))
        {
            reason = "it failed before with this file";
            return null;
        }

        var streams = item.GetMediaStreams();
        var track = int.TryParse(query["AudioStreamIndex"], out var index)
            ? streams.FirstOrDefault(s => s.Type == MediaStreamType.Audio && s.Index == index)
            : null;
        if (track is null || track.IsExternal || SeparateAudio.GetCodecName(track.Codec) is not { } name)
        {
            reason = $"the track is {track?.Codec ?? "unknown"}, not Dolby Digital (Plus)";
            return null;
        }

        // Announced for whole MP4 files: that says what the TV and what is connected to it can play
        if (session?.Capabilities?.DeviceProfile?.DirectPlayProfiles is not { } profiles
            || !profiles.Any(p => p.Type == DlnaProfileType.Video && Lists(p.Container, "mp4") && Lists(p.AudioCodec, track.Codec)))
        {
            reason = $"the TV doesn't say it can play {track.Codec}";
            return null;
        }

        if (!videoIsOriginal && !CopiesVideo(query, streams.FirstOrDefault(s => s.Type == MediaStreamType.Video)))
        {
            reason = "the video may be converted";
            return null;
        }

        if (Plugin.Instance?.Configuration.AlignSegments != true
            || AligningTranscodeManager.GetKeyframes(_keyframes, _serverConfig, item.Path, mediaSourceId) is null)
        {
            reason = "the segments can't be aligned, or there is no keyframe data for this file yet";
            return null;
        }

        if (SeparateAudio.AddToMenu(menu, name, track.Channels ?? 2, track.Language) is not { } result)
        {
            reason = "the menu has another form";
            return null;
        }

        SeparateAudio.Announce(playSessionId, mediaSourceId);
        reason = string.Empty;
        return result;
    }

    private static bool CopiesVideo(IQueryCollection query, MediaStream? video) =>
        video is not null
        && Lists(query["VideoCodec"], video.Codec)
        && !string.Equals(query["AllowVideoStreamCopy"], "false", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(query["SubtitleMethod"], "Encode", StringComparison.OrdinalIgnoreCase)
        && int.TryParse(query["VideoBitrate"], out var limit)
        && video.BitRate is { } bitrate
        && bitrate <= limit
        && query["TranscodeReasons"].ToString()
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .All(_harmlessReasons.Contains);

    private static bool Lists(string? list, string? value) =>
        (list ?? string.Empty).Split(',', StringSplitOptions.TrimEntries).Contains(value, StringComparer.OrdinalIgnoreCase);

    private sealed record Served(DateTime Time, bool SeparateSound);
}
