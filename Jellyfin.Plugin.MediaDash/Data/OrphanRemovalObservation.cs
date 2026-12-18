using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Jellyfin.Plugin.MediaDash.Fixers;

namespace Jellyfin.Plugin.MediaDash.Data;

internal static class OrphanRemovalObservation
{
    private const string Property = "removalInventoryV1";
    private const long MaxBytes = 256L * 1024 * 1024;
    private const int MaxFiles = 4096;

    internal static void Attach(Issue issue, CancellationToken cancellationToken)
    {
        Attach(issue, Capture(issue.Path, cancellationToken));
    }

    internal static void Attach(Issue issue, string? observedDigest)
    {
        var details = JsonNode.Parse(issue.DetailsJson)!.AsObject();
        if (observedDigest is { } digest)
        {
            details[Property] = digest;
        }
        else
        {
            details["fixerAvailable"] = false;
            issue.SuggestedFix = "MediaDash could not verify these leftover files, so it will not remove them. Check the folder and scan again.";
        }

        issue.DetailsJson = details.ToJsonString();
    }

    internal static string? ReadDigest(string detailsJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(detailsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(Property, out var value)
                && value.ValueKind == JsonValueKind.String
                && value.GetString() is { Length: 64 } digest)
            {
                return digest;
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    internal static bool IsCurrent(Issue issue, CancellationToken cancellationToken)
        => ReadDigest(issue.DetailsJson) is { } expected
            && string.Equals(expected, Capture(issue.Path, cancellationToken), StringComparison.Ordinal);

    internal static string? Capture(string path, CancellationToken cancellationToken)
    {
        try
        {
            long totalBytes = 0;
            var files = 0;
            void CheckBudget(string filePath, long position, long length)
            {
                // The snapshot reports zero before opening each file, then positive byte progress.
                if (position == 0)
                {
                    if (++files > MaxFiles || length > MaxBytes - totalBytes)
                    {
                        throw new IOException("Orphan verification limit exceeded while inspecting " + Path.GetFileName(filePath) + ".");
                    }

                    totalBytes += length;
                }
            }

            var inventory = MediaMoveSnapshot.Capture(path, CheckBudget, cancellationToken).Export();
            return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(inventory)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }
}
