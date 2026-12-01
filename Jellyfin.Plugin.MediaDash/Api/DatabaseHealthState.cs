namespace Jellyfin.Plugin.MediaDash.Api;

/// <summary>Outcome of the startup database integrity check.</summary>
public enum DatabaseHealthState
{
    /// <summary>The database passed the check (or there was none yet).</summary>
    Healthy = 0,

    /// <summary>Damage was found and repaired without losing saved records.</summary>
    Repaired = 1,

    /// <summary>Damage was repaired, but some saved records could not be recovered.</summary>
    RepairedWithDataLoss = 2,

    /// <summary>The database could not be repaired; MediaDash started a new, empty one and kept the old file.</summary>
    Reset = 3,

    /// <summary>The database is damaged and MediaDash could not repair or replace it.</summary>
    Unrepairable = 4,

    /// <summary>The database can't be opened or written (permissions, read-only, full disk); MediaDash runs on a temporary one.</summary>
    Unusable = 5
}
