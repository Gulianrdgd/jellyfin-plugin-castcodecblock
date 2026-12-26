# Cast Codec Block

Jellyfin 12.4 plugin that removes selected video codecs (default `hevc,h265`) from the device profile of selected clients (default `Chromecast`). The server then can't direct play or stream-copy those codecs to that client and transcodes them to H.264 instead, at whatever bitrate you allow.

Why: some HEVC encodes turn into green smearing when cast, even on a Chromecast Ultra, while the same file plays fine in the app. Lowering the cast bitrate also forces a transcode, but caps quality for every file. This only affects the codecs and clients you list.

## How it works

An MVC action filter runs before API actions. When the request body carries a `DeviceProfile` (PlaybackInfo, OpenLiveStream) and the authenticated client name matches, it strips the blocked codecs from the direct play and transcoding profiles. Direct play profiles left with no codec are dropped, since an empty codec list means "any" in Jellyfin.

The Jellyfin cast receiver identifies itself as `Chromecast`.

By default the codec block covers everyone who casts. "Block codecs only for" limits it to a list of user names or device IDs. Every receiver reports the device name "Google Cast", so use the device ID to pick one Chromecast; the log shows it when someone casts. This setting only limits the codec block, not the options below.

It also sets the HLS segment length for those clients (default 1 second, 0 = server default). Remuxed video can only be cut at keyframes, and after a seek or resume Jellyfin's playlist and ffmpeg pick different ones ([jellyfin#17966](https://github.com/jellyfin/jellyfin/issues/17966)), which stalls playback. At 1 second they differ less, but some files still drift. Transcoded streams get 1-second segments too, which costs a little compression efficiency.

"Keep subtitles in step" (default on) fixes that drift. Jellyfin makes the playlist from the keyframes in the file's index; ffmpeg cuts at the keyframes it meets, counted from where it started. If the index leaves some out, or after a seek, the playlist no longer matches the segments and subtitles run early. The plugin wraps Jellyfin's transcode manager and has ffmpeg cut at the playlist's own times, the same approach as [jellyfin#18383](https://github.com/jellyfin/jellyfin/pull/18383). If the command or file is not what it expects, Jellyfin's own command is used. It applies to every client by default, because apps like Streamyfin cast under their own name; it can be limited to the client names above.

Optionally (off by default) it lets those clients direct play MKV files with H.264 and AAC. The cast receiver only announces MP4 and WebM, so MKV is normally remuxed to HLS, where a Chromecast holds at most 30 MiB of H.264 and stalls on large segments. Google does not list MKV as supported, so test it on your device.

**HDR films (`PreferOriginalHdr`, on by default).** For HDR video, Jellyfin's HLS menu lists the original and an SDR transcode with the same bandwidth, and some TVs pick the transcode. If a client in `ClientNames` announces support for the film's HDR type, the plugin only offers the original. It also removes the Dolby Vision label (`SUPPLEMENTAL-CODECS`) when the client didn't announce Dolby Vision, because Jellyfin then sends the video without it. If the client asks for the same film again within a minute, it gets the full menu (with separate Dolby sound on, the retry after that). Tested with one 4K HDR10+/Dolby Vision film on one Titan OS TV.

**Dolby sound (`SeparateDolbyAudio`, experimental, off by default).** Jellyfin puts sound and picture in the same fMP4 HLS segments, and the cast player refuses Dolby there, so cast clients get stereo AAC. With this on, the same ffmpeg command also copies the original Dolby Digital (Plus) track into its own segments, cut at the same times as the video. It is only used when the client announces that codec for MP4, the video isn't converted and Jellyfin has keyframe data for the file. If the client asks for the same film again within a minute, the sound stays with the video. Jellyfin's dashboard still shows AAC. Tried briefly on one Titan OS TV, which played it; surround output on a sound system isn't confirmed yet. DTS and TrueHD are still converted. This can go once Jellyfin does it itself, see jellyfin/jellyfin#18664.

## Install

Add this repository in Jellyfin under Dashboard → Plugins → Repositories:

```
https://raw.githubusercontent.com/Gulianrdgd/jellyfin-plugin-castcodecblock/main/manifest.json
```

Then install Cast Codec Block from the catalog and restart Jellyfin. Configure it under Dashboard → Plugins → Cast Codec Block.

Manual install: unzip a release into `<jellyfin config>/plugins/CastCodecBlock_1.0.0.0/` and restart.

When active, the log shows: `Cast Codec Block: removed hevc,h265 from device profile for client Chromecast`.

Make sure hardware encoding is enabled under Playback → Transcoding on low-power servers.

## Build

```
dotnet build Jellyfin.Plugin.CastCodecBlock -c Release
```

Bump `AssemblyVersion` in the csproj and push to `main`. When no release exists for that version yet, the workflow tags it (`v1.0.0.1` style), publishes the release and adds it to `manifest.json`.
