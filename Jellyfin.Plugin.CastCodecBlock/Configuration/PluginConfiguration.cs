using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.CastCodecBlock.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Comma separated client names to match (case insensitive, substring).
    /// The Jellyfin cast receiver identifies itself as "Chromecast".
    /// </summary>
    public string ClientNames { get; set; } = "Chromecast";

    /// <summary>
    /// Comma separated video codecs to remove from those clients' profiles.
    /// </summary>
    public string BlockedVideoCodecs { get; set; } = "hevc,h265";

    /// <summary>
    /// HLS segment length in seconds for those clients; 0 leaves the server default.
    /// Remuxed video can only be cut at keyframes. With the default of 6 seconds the playlist and
    /// ffmpeg pick different keyframes after a seek or resume (jellyfin/jellyfin#17966) and playback
    /// stalls. With 1 second both cut at practically every keyframe, so they stay in step.
    /// </summary>
    public int SegmentLengthSeconds { get; set; } = 1;

    /// <summary>
    /// Let those clients direct play MKV files with H.264 video and AAC audio. The Jellyfin cast receiver
    /// only announces MP4 and WebM, so MKV is remuxed to HLS. Chromium's Cast build holds just 30 MiB of
    /// H.264 for HLS, so large segments stall. Google does not list MKV as supported: off by default.
    /// </summary>
    public bool DirectPlayMkv { get; set; }

    public bool Enabled { get; set; } = true;
}
