using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.MediaDash.Probing;

namespace Jellyfin.Plugin.MediaDash.Fixers;

internal static class AacTrackRepair
{
    internal const string Reason = "aac-track-damage";

    internal static bool Supports(string path, FfprobeData probe)
        => string.Equals(Path.GetExtension(path), ".mp4", StringComparison.OrdinalIgnoreCase)
            && probe.Error is null
            && probe.Format?.FormatName?.Split(',').Contains("mp4", StringComparer.OrdinalIgnoreCase) == true
            && probe.Streams is { Count: >= 3 } streams
            && streams.Any(s => s.CodecType == "video" && !s.IsAttachedPicture)
            && streams.Count(s => s.CodecType == "audio") >= 2
            && streams.Any(IsAac)
            && streams.Select(s => s.Index).Distinct().Count() == streams.Count
            && !streams.Any(s => s.CodecTagString is "enca" or "encv");

    internal static bool IsAac(FfprobeStreamInfo stream)
        => stream.CodecType == "audio" && stream.CodecName == "aac";

    internal static string? ReadSourceIdentity(string path)
    {
        try
        {
            if (!PhysicalFileIdentity.TryRead(path, out var id) || id.IsReparsePoint || id.FileId == 0 || id.LinkCount != 1)
            {
                return null;
            }

            var info = new FileInfo(path);
            var stamp = string.Create(CultureInfo.InvariantCulture, $"{id.Volume}:{id.FileId}:{info.Length}:{info.LastWriteTimeUtc.Ticks}:{info.CreationTimeUtc.Ticks}");
            return PhysicalFileIdentity.TryRead(path, out var current) && current.Equals(id) ? stamp : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string[] EncodeArguments(string source, string output, int streamIndex)
    {
        var index = streamIndex.ToString(CultureInfo.InvariantCulture);
        return ["-err_detect", "ignore_err", "-i", source, "-map", "0",
            "-map_metadata", "0", "-map_chapters", "0", "-c", "copy",
            "-c:" + index, "aac", "-b:" + index, "192k", "-f", "mp4", output];
    }

    internal static bool InventoryMatches(FfprobeData original, FfprobeData repaired)
    {
        if (original.Streams is not { } source || repaired.Streams is not { } output
            || source.Count != output.Count || !CloseDuration(original.Format?.Duration, repaired.Format?.Duration))
        {
            return false;
        }

        return source.Zip(output).All(pair =>
        {
            var (a, b) = pair;
            return a.CodecType == b.CodecType && a.CodecName == b.CodecName
                && a.Language == b.Language && a.Channels == b.Channels && a.SampleRate == b.SampleRate
                && a.ChannelLayout == b.ChannelLayout
                && Tag(a, "title") == Tag(b, "title") && Tag(a, "handler_name") == Tag(b, "handler_name")
                && EnabledDispositions(a).SetEquals(EnabledDispositions(b))
                && (a.CodecType != "audio" || CloseDuration(a.Duration, b.Duration));
        });
    }

    private static string? Tag(FfprobeStreamInfo stream, string key)
        => stream.Tags is { } tags && tags.TryGetValue(key, out var value) ? value : null;

    private static HashSet<string> EnabledDispositions(FfprobeStreamInfo stream)
        => stream.Disposition?.Where(p => p.Value != 0).Select(p => p.Key).ToHashSet(StringComparer.Ordinal)
            ?? new HashSet<string>(StringComparer.Ordinal);

    private static bool CloseDuration(string? original, string? repaired)
        => double.TryParse(original, NumberStyles.Float, CultureInfo.InvariantCulture, out var a)
            && double.TryParse(repaired, NumberStyles.Float, CultureInfo.InvariantCulture, out var b)
            && a > 0 && b > 0 && Math.Abs(a - b) <= 0.125;
}
