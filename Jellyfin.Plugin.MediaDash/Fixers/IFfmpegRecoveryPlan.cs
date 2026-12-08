using System.IO;

namespace Jellyfin.Plugin.MediaDash.Fixers;

internal interface IFfmpegRecoveryPlan
{
    string Finding { get; }

    // Re-validate the owned copy before applying the repair.
    bool TryApply(Stream copy);
}
