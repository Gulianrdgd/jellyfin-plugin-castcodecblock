using System.Collections.Concurrent;
using System.Text;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CastCodecBlock;

/// <summary>Applies <see cref="HdrMenu"/> to the HLS menu of the configured clients.</summary>
public sealed class HdrMenuFilter : IAsyncActionFilter
{
    // Asking again this soon means the original didn't start: give the full menu then
    private static readonly TimeSpan _retryWindow = TimeSpan.FromSeconds(60);
    private static readonly ConcurrentDictionary<string, DateTime> _served = new();

    private readonly ISessionManager _sessions;
    private readonly ILogger<HdrMenuFilter> _logger;

    public HdrMenuFilter(ISessionManager sessions, ILogger<HdrMenuFilter> logger)
    {
        _sessions = sessions;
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
            _logger.LogError(ex, "Cast Codec Block: could not check the HDR menu, leaving it as it is");
        }
    }

    /// <summary>Shows what a TV fetches in the first seconds, to tell why a film doesn't start.</summary>
    private void LogStart(ActionExecutingContext context, ActionExecutedContext executed)
    {
        var request = context.HttpContext.Request;
        if (request.Path.Value is not { } path
            || !path.Contains("/hls1/", StringComparison.OrdinalIgnoreCase)
            || !_served.TryGetValue(request.Query["DeviceId"] + "/" + request.Query["MediaSourceId"], out var since)
            || DateTime.UtcNow - since > TimeSpan.FromSeconds(20))
        {
            return;
        }

        _logger.LogInformation(
            "Cast Codec Block: {Seconds:F1}s after the HDR menu the TV fetched {Piece} ({Result})",
            (DateTime.UtcNow - since).TotalSeconds,
            path[(path.LastIndexOf('/') + 1)..],
            executed.Exception?.GetType().Name ?? executed.Result?.GetType().Name);
    }

    private string? Shorten(ActionExecutingContext context, byte[] contents)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || !config.Enabled || !config.PreferOriginalHdr)
        {
            return null;
        }

        var query = context.HttpContext.Request.Query;
        var menu = HdrMenu.KeepOriginal(Encoding.UTF8.GetString(contents), codec => query[codec + "-rangetype"]);
        if (menu is null)
        {
            return null;
        }

        // A receiver sends the token of the phone, but its own device ID
        var deviceId = query["DeviceId"].ToString();
        var client = _sessions.Sessions
            .Where(s => string.Equals(s.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            .MaxBy(s => s.LastActivityDate)?.Client
            ?? context.HttpContext.User.FindFirst(DeviceProfileFilter.ClientClaim)?.Value;
        if (!DeviceProfileFilter.ClientMatches(config.ClientNames, client))
        {
            _logger.LogInformation("Cast Codec Block: HDR menu left as it is, client {Client} is not in the list", client);
            return null;
        }

        var now = DateTime.UtcNow;
        foreach (var old in _served.Where(s => now - s.Value > _retryWindow))
        {
            _served.TryRemove(old);
        }

        var key = deviceId + "/" + query["MediaSourceId"];
        if (_served.TryRemove(key, out _))
        {
            _logger.LogInformation("Cast Codec Block: {Client} asked for the same film again within a minute, giving the full HDR menu", client);
            return null;
        }

        _served[key] = now;
        _logger.LogInformation("Cast Codec Block: only offered the original HDR video to {Client}, browser {Browser}", client, context.HttpContext.Request.Headers.UserAgent.ToString());
        return menu;
    }
}
