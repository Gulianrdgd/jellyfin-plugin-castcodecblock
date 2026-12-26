using System.Globalization;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CastCodecBlock;

/// <summary>
/// Answers the requests for separate sound segments. They use Jellyfin's own segment address with a mark in the query,
/// so its access check has been done at this point.
/// </summary>
public sealed class SeparateAudioFilter(ITranscodeManager transcodes, ILogger<SeparateAudioFilter> logger) : IAsyncActionFilter
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(25);

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var query = context.HttpContext.Request.Query;
        if (context.ActionDescriptor is not ControllerActionDescriptor { ActionName: "GetHlsVideoSegment" }
            || !query.ContainsKey(SeparateAudio.Marker))
        {
            await next().ConfigureAwait(false);
            return;
        }

        // Never pass these on: Jellyfin would answer with video
        context.Result = new NotFoundResult();
        var playSessionId = query["PlaySessionId"].ToString();
        if (SeparateAudio.Find(playSessionId) is not { } stream
            || !context.ActionArguments.TryGetValue("segmentId", out var value)
            || value is not int segment)
        {
            return;
        }

        var aborted = context.HttpContext.RequestAborted;
        try
        {
            var bytes = await stream.ReadAsync(
                segment,
                () => transcodes.GetTranscodingJob(playSessionId) is { HasExited: true },
                _timeout,
                aborted).ConfigureAwait(false);
            if (bytes is null)
            {
                logger.LogWarning("Cast Codec Block: sound segment {Segment} did not come in time", segment);
                return;
            }

            if (segment <= 0)
            {
                logger.LogInformation(
                    "Cast Codec Block: the TV fetched the original sound, {Part}",
                    segment < 0 ? "header" : "segment " + segment.ToString(CultureInfo.InvariantCulture));
            }

            context.Result = new FileContentResult(bytes, "audio/mp4");
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested)
        {
            // The TV hung up, for example after a seek
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Cast Codec Block: could not send sound segment {Segment}", segment);
        }
    }
}
