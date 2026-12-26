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
    /// Comma separated user names or device IDs the codec block applies to (case insensitive, whole value).
    /// Empty means everyone. Every cast receiver reports the device name "Google Cast", so the name can't
    /// tell them apart. Only limits the codec block; the other options apply to all matching clients.
    /// </summary>
    public string BlockOnlyFor { get; set; } = string.Empty;

    /// <summary>
    /// HLS segment length in seconds for those clients; 0 leaves the server default.
    /// Remuxed video can only be cut at keyframes. With the default of 6 seconds the playlist and
    /// ffmpeg pick different keyframes after a seek or resume (jellyfin/jellyfin#17966) and playback
    /// stalls. With 1 second they differ less, but not for every file: AlignSegments is the real fix.
    /// </summary>
    public int SegmentLengthSeconds { get; set; } = 1;

    /// <summary>
    /// Let those clients direct play MKV files with H.264 video and AAC audio. The Jellyfin cast receiver
    /// only announces MP4 and WebM, so MKV is remuxed to HLS. Chromium's Cast build holds just 30 MiB of
    /// H.264 for HLS, so large segments stall. Google does not list MKV as supported: off by default.
    /// </summary>
    public bool DirectPlayMkv { get; set; }

    /// <summary>
    /// Make ffmpeg cut remuxed video at exactly the times in the playlist, so subtitles stay in step.
    /// </summary>
    public bool AlignSegments { get; set; } = true;

    /// <summary>
    /// Do that for every client instead of only the ones in ClientNames. The drift isn't specific to one client, and
    /// some apps (Streamyfin) cast under their own name.
    /// </summary>
    public bool AlignForAllClients { get; set; } = true;

    /// <summary>
    /// When a client in ClientNames says it can play HDR, don't offer it the SDR transcode next to the original.
    /// Meant as a bridge until the cast receiver prefers HDR by itself.
    /// </summary>
    public bool PreferOriginalHdr { get; set; } = true;

    /// <summary>
    /// Send Dolby Digital (Plus) sound unconverted in its own segments to clients in ClientNames that announce it.
    /// Off by default: only tried briefly on one TV. Needs AlignSegments.
    /// </summary>
    public bool SeparateDolbyAudio { get; set; }

    public bool Enabled { get; set; } = true;
}
