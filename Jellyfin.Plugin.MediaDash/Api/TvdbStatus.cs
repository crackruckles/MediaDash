using System;

namespace Jellyfin.Plugin.MediaDash.Api;

/// <summary>Whether the server can reach TVDb, as shown on the Overview banner.</summary>
public sealed class TvdbStatus
{
    /// <summary>Gets or sets a value indicating whether TVDb answered the last test; null before the first test.</summary>
    public bool? Reachable { get; set; }

    /// <summary>Gets or sets when TVDb was last tested (UTC).</summary>
    public DateTime? CheckedAtUtc { get; set; }

    /// <summary>Gets or sets what went wrong on the last failed test.</summary>
    public string? Error { get; set; }

    /// <summary>Gets or sets the host that was tested.</summary>
    public string Host { get; set; } = string.Empty;
}
