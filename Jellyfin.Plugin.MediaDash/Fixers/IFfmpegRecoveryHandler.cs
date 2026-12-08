using System.IO;

namespace Jellyfin.Plugin.MediaDash.Fixers;

// The recovery runner supplies a read-only source stream and owns the distinct work copy.
internal interface IFfmpegRecoveryHandler
{
    string Name { get; }

    bool MatchesFailure(string inputPath, string error);

    IFfmpegRecoveryPlan? Diagnose(Stream source);
}
