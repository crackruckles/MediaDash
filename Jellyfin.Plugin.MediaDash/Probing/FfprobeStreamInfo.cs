using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MediaDash.Probing;

/// <summary>
/// A single stream entry from ffprobe's <c>streams</c> array.
/// </summary>
public sealed class FfprobeStreamInfo
{
    /// <summary>
    /// Gets or sets the stream index within the file.
    /// </summary>
    [JsonPropertyName("index")]
    public int Index { get; set; }

    /// <summary>
    /// Gets or sets the stream kind: video, audio, subtitle, data or attachment.
    /// </summary>
    [JsonPropertyName("codec_type")]
    public string? CodecType { get; set; }

    /// <summary>
    /// Gets or sets the codec name (e.g. h264, hevc, aac, subrip).
    /// </summary>
    [JsonPropertyName("codec_name")]
    public string? CodecName { get; set; }

    /// <summary>
    /// Gets or sets the four-character codec tag string from the container's sample entry
    /// (e.g. "avc1" for H.264, "hev1" for HEVC, "encv" / "enca" for encrypted video / audio
    /// under ISO base media file format DRM). Used by <see cref="Scanners.PlayabilityScanner"/>
    /// to skip DRM-protected files rather than mis-flag them as unplayable.
    /// </summary>
    [JsonPropertyName("codec_tag_string")]
    public string? CodecTagString { get; set; }

    /// <summary>
    /// Gets or sets the video width in pixels.
    /// </summary>
    [JsonPropertyName("width")]
    public int? Width { get; set; }

    /// <summary>
    /// Gets or sets the video height in pixels.
    /// </summary>
    [JsonPropertyName("height")]
    public int? Height { get; set; }

    /// <summary>
    /// Gets or sets the stream bit rate in bits per second.
    /// </summary>
    [JsonPropertyName("bit_rate")]
    public string? BitRate { get; set; }

    /// <summary>
    /// Gets or sets the stream duration in seconds.
    /// </summary>
    [JsonPropertyName("duration")]
    public string? Duration { get; set; }

    /// <summary>Gets or sets the stream's starting presentation time in seconds.</summary>
    [JsonPropertyName("start_time")]
    public string? StartTime { get; set; }

    /// <summary>Gets or sets the audio channel count.</summary>
    [JsonPropertyName("channels")]
    public int? Channels { get; set; }

    /// <summary>Gets or sets the audio sample rate.</summary>
    [JsonPropertyName("sample_rate")]
    public string? SampleRate { get; set; }

    /// <summary>Gets or sets the audio channel layout.</summary>
    [JsonPropertyName("channel_layout")]
    public string? ChannelLayout { get; set; }

    /// <summary>
    /// Gets or sets the number of frames the container declares for this stream, when known.
    /// Populated free from the container header on MP4 and many MKVs. Absent on MPEG-TS, live streams
    /// and some remuxed MKVs. When present, it's a definitive invariant across <c>-c copy</c> remuxes
    /// (video wasn't re-encoded → same frames). Used by <see cref="Fixers.OutputVerifier"/> to rescue
    /// files whose container-level duration is unreliable.
    /// </summary>
    [JsonPropertyName("nb_frames")]
    public string? NbFrames { get; set; }

    /// <summary>
    /// Gets or sets the stream tags; the <c>language</c> tag carries the ISO 639-2 language code.
    /// </summary>
    [JsonPropertyName("tags")]
    public IReadOnlyDictionary<string, string>? Tags { get; set; }

    /// <summary>
    /// Gets or sets ffprobe's disposition map (default, forced, hearing_impaired, ...). Each value is 0 or 1.
    /// </summary>
    [JsonPropertyName("disposition")]
    public IReadOnlyDictionary<string, int>? Disposition { get; set; }

    /// <summary>
    /// Gets a value indicating whether the stream is flagged as hearing-impaired (SDH / CC) by the container.
    /// </summary>
    [JsonIgnore]
    public bool IsHearingImpaired => Disposition is not null && Disposition.TryGetValue("hearing_impaired", out var v) && v != 0;

    /// <summary>
    /// Gets a value indicating whether the stream is explicitly flagged as the item's original-language
    /// track (Matroska <c>FlagOriginal</c>). Only set when the muxing tool wrote the flag; many
    /// rip pipelines don't bother — treat <c>false</c> as "no signal", not "not original".
    /// </summary>
    [JsonIgnore]
    public bool IsOriginal => Disposition is not null && Disposition.TryGetValue("original", out var v) && v != 0;

    /// <summary>
    /// Gets a value indicating whether the stream is an attached picture (embedded cover art, thumbnail).
    /// yt-dlp <c>--embed-thumbnail</c> muxes an MJPEG stream with this disposition into the MKV alongside
    /// the real video — and that thumbnail can end up as stream 0. Consumers of "the video stream"
    /// (<see cref="Scanners.QualityScanner"/>, <see cref="Fixers.TranscodeFixer"/>) must exclude these so
    /// they don't try to re-encode a still frame as the movie (encoder-quirks audit Q14).
    /// </summary>
    [JsonIgnore]
    public bool IsAttachedPicture => Disposition is not null && Disposition.TryGetValue("attached_pic", out var v) && v != 0;

    /// <summary>Gets or sets the color primaries (e.g., "bt709" for SDR, "bt2020" for HDR).</summary>
    [JsonPropertyName("color_primaries")]
    public string? ColorPrimaries { get; set; }

    /// <summary>Gets or sets the color transfer characteristic (e.g., "bt709" for SDR, "smpte2084" for HDR10, "arib-std-b67" for HLG).</summary>
    [JsonPropertyName("color_transfer")]
    public string? ColorTransfer { get; set; }

    /// <summary>
    /// Gets the stream's ISO 639-2 language code, or null when untagged.
    /// </summary>
    [JsonIgnore]
    public string? Language => Tags is not null && Tags.TryGetValue("language", out var lang) ? lang : null;
}
