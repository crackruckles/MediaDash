using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.MediaDash.Api;

/// <summary>
/// Result of the database integrity check MediaDash runs every time Jellyfin starts. Sent to the
/// dashboard only when the user needs to know (see <see cref="NeedsAttention"/>); the page then
/// shows it in a popup until the user acknowledges it.
/// </summary>
public sealed class DatabaseHealth
{
    /// <summary>Gets or sets the outcome.</summary>
    public DatabaseHealthState State { get; set; }

    /// <summary>Gets or sets a plain-language explanation for the popup.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>Gets or sets where a copy of the damaged database was kept, when one was made.</summary>
    public string? BackupPath { get; set; }

    /// <summary>Gets or sets the tables whose saved records could not be recovered, in full or in part.</summary>
    public IReadOnlyList<string> LostTables { get; set; } = [];

    /// <summary>Gets or sets when the check ran (UTC).</summary>
    public DateTime CheckedAtUtc { get; set; }

    /// <summary>Gets a value indicating whether the user should be told in a popup.</summary>
    public bool NeedsAttention => State is DatabaseHealthState.RepairedWithDataLoss or DatabaseHealthState.Reset or DatabaseHealthState.Unrepairable or DatabaseHealthState.Unusable;
}
