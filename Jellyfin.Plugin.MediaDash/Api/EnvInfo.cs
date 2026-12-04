using System.Collections.Generic;
using Jellyfin.Plugin.MediaDash.Probing;

namespace Jellyfin.Plugin.MediaDash.Api;

/// <summary>
/// Snapshot of environment info used by the Errors tab's "Report an issue" button and by the wizard's
/// missing-subtitle step to warn when no subtitle provider is installed.
/// </summary>
public sealed class EnvInfo
{
    /// <summary>Gets or sets the MediaDash plugin version.</summary>
    public string PluginVersion { get; set; } = string.Empty;

    /// <summary>Gets or sets the Jellyfin server version, when detectable.</summary>
    public string JellyfinVersion { get; set; } = string.Empty;

    /// <summary>Gets or sets a human-readable OS description (Windows/Linux/macOS build).</summary>
    public string Os { get; set; } = string.Empty;

    /// <summary>Gets or sets the .NET runtime description.</summary>
    public string Framework { get; set; } = string.Empty;

    /// <summary>Gets or sets verified tool versions and permitted behavior inside this server.</summary>
    public MediaToolCapabilities? MediaTools { get; set; }

    /// <summary>Gets or sets the names of subtitle providers currently registered in Jellyfin. Empty when none are installed.</summary>
    public IReadOnlyList<string> SubtitleProviders { get; set; } = [];
}
