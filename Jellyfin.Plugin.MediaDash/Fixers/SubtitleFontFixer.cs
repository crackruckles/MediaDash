using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Data;
using Jellyfin.Plugin.MediaDash.Scanners;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaDash.Fixers;

/// <summary>
/// Rewrites an .ass sidecar to drop unused embedded fonts. Two modes, driven by config:
/// (a) plain unused-font strip — keeps blocks whose filename maps to any style/override reference;
/// (b) force-font mode — rewrites every Style Fontname and <c>{\fn}</c> override to a single family and
/// removes the entire <c>[Fonts]</c> section.
/// </summary>
public sealed class SubtitleFontFixer : IFixer
{
    // Marker filename suffix matches the executor's orphan-sweep pattern so a crashed rewrite doesn't
    // strand rubbish next to the original subtitle.
    private const string TmpMarker = ".mediadash.tmp";

    private readonly LibraryGuard _libraryGuard;
    private readonly RecycleBin _recycleBin;
    private readonly ILogger<SubtitleFontFixer> _logger;

    /// <summary>Initializes a new instance of the <see cref="SubtitleFontFixer"/> class.</summary>
    /// <param name="libraryGuard">Confirms the sidecar path sits inside a real library before touching it.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="recycleBin">Recovery storage for the original subtitle.</param>
    public SubtitleFontFixer(LibraryGuard libraryGuard, ILogger<SubtitleFontFixer> logger, RecycleBin recycleBin)
    {
        _libraryGuard = libraryGuard;
        _recycleBin = recycleBin;
        _logger = logger;
    }

    /// <inheritdoc />
    public bool CanFix(IssueType type) => type == IssueType.SubtitleFonts;

    /// <inheritdoc />
    public Task<FixResult> FixAsync(Issue issue, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (!issue.Path.EndsWith(".ass", StringComparison.OrdinalIgnoreCase)
            && !issue.Path.EndsWith(".ssa", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(FixResult.Refused(FixReason.UnsupportedFormat, "Refused: not an .ass/.ssa file — " + issue.Path));
        }

        if (!_libraryGuard.IsInsideLibrary(issue.Path))
        {
            return Task.FromResult(FixResult.Refused(FixReason.OutsideLibrary, "Refused: subtitle sits outside your library folders — " + issue.Path));
        }

        if (!File.Exists(issue.Path))
        {
            return Task.FromResult(FixResult.Fail(FixReason.SourceMissing, "The subtitle file no longer exists: " + issue.Path));
        }

        var config = Plugin.Instance!.Configuration;
        var forceFont = config.SubtitleForceFont?.Trim() ?? string.Empty;

        AssSubtitleFile ass;
        try
        {
            ass = AssSubtitleFile.Parse(issue.Path);
        }
        catch (NotSupportedException ex)
        {
            return Task.FromResult(FixResult.Refused(FixReason.UnsupportedFormat, "Can't optimise this subtitle — it uses a feature MediaDash doesn't support.", ex.Message));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(FixResult.Fail(FixReason.AccessDenied, "Couldn't read " + Path.GetFileName(issue.Path) + " — check that Jellyfin can read it.", ex.Message));
        }

        var embedded = ass.EmbeddedFonts();
        if (embedded.Count == 0)
        {
            return Task.FromResult(FixResult.NoChange(FixReason.NothingToRemove, "Nothing to remove any more — this subtitle has no embedded fonts."));
        }

        if (!MatchesApprovedFont(issue.DetailsJson, forceFont))
        {
            var finding = SubtitleFontScanner.BuildFinding(issue.ItemId, issue.Path, forceFont);
            var refresh = FixResult.RefreshedFinding(finding);
            refresh.Message = finding is null
                ? "Subtitle font settings changed since approval; this file no longer needs the action."
                : "Subtitle font settings changed since approval. Nothing was changed; review the new finding.";
            return Task.FromResult(refresh);
        }

        long before;
        try
        {
            before = new FileInfo(issue.Path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(FixResult.Fail(FixReason.AccessDenied, "Couldn't read file size for " + Path.GetFileName(issue.Path) + " — check that Jellyfin can read it.", ex.Message));
        }

        // Compute which fonts to keep based on current config, not what the scanner saw — the setting
        // may have changed between scan and fix.
        HashSet<string> keep;
        var keptCount = 0;
        var droppedCount = 0;
        if (!string.IsNullOrEmpty(forceFont))
        {
            keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // strip everything
            droppedCount = embedded.Count;
        }
        else
        {
            var removable = ass.RemovableFontNames();
            keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in embedded)
            {
                if (!removable.Contains(f.Filename))
                {
                    keep.Add(f.Filename);
                    keptCount++;
                }
                else
                {
                    droppedCount++;
                }
            }
        }

        if (droppedCount == 0)
        {
            return Task.FromResult(FixResult.NoChange(FixReason.NothingToRemove, "Nothing to remove any more — any remaining fonts are referenced or could not be verified as unused."));
        }

        if (config.DryRun)
        {
            return Task.FromResult(FixResult.DryRun(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "rewrite {0} to drop {1} of {2} embedded font(s){3}",
                    Path.GetFileName(issue.Path),
                    droppedCount,
                    embedded.Count,
                    string.IsNullOrEmpty(forceFont) ? string.Empty : " and force font \"" + forceFont + "\""),
                bytesFreed: embedded
                    .Where(e => !keep.Contains(e.Filename))
                    .Sum(e => e.BytesEstimate)));
        }

        if (!string.IsNullOrEmpty(forceFont))
        {
            ass.ForceFontname(forceFont);
            ass.ClearAllFonts();
        }
        else
        {
            ass.StripFontsExcept(keep);
        }

        var tmp = issue.Path + TmpMarker;
        string? recyclePath = null;
        try
        {
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }

            ass.Save(tmp);
            if (config.GetDisposal(IssueType.SubtitleFonts) == Configuration.DisposalMethod.RecycleBin)
            {
                recyclePath = _recycleBin.MoveToBin(issue.Path);
            }

            File.Move(tmp, issue.Path, overwrite: recyclePath is null);
        }
        catch (RecycleRenameNeedsReviewException ex)
        {
            return Task.FromResult(FixResult.Refused(FixReason.RecoveryRequired, ex.Message));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (recyclePath is not null)
            {
                try
                {
                    _recycleBin.Restore(recyclePath, issue.Path);
                }
                catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException)
                {
                    var failed = FixResult.Fail(FixReason.RecoveryRequired, "The subtitle rewrite failed; recover the original from " + recyclePath, restoreError.Message);
                    failed.RecyclePath = recyclePath;
                    return Task.FromResult(failed);
                }
            }

            TryDelete(tmp);
            return Task.FromResult(FixResult.Fail(FixReason.AccessDenied, "Couldn't write " + Path.GetFileName(issue.Path) + " — check that Jellyfin has write access to the containing folder.", ex.Message));
        }

        long after;
        try
        {
            after = new FileInfo(issue.Path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            after = before; // best-effort — assume no gain rather than lie about bytes freed
            _logger.LogWarning(ex, "SubtitleFontFixer: couldn't stat {Path} after rewrite", issue.Path);
        }

        var freed = Math.Max(0, before - after);
        var msg = string.Format(
            CultureInfo.InvariantCulture,
            "Rewrote {0}: dropped {1} of {2} embedded font(s){3}, reclaimed {4} bytes.",
            Path.GetFileName(issue.Path),
            droppedCount,
            embedded.Count,
            string.IsNullOrEmpty(forceFont) ? string.Empty : " and forced font \"" + forceFont + "\"",
            freed);

        return Task.FromResult(new FixResult { Success = true, Outcome = FixOutcome.Applied, Message = msg, BytesFreed = freed, RecyclePath = recyclePath });
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup — orphan sweep on the next FixTask cycle picks up strays.
        }
    }

    internal static bool MatchesApprovedFont(string? details, string forceFont)
    {
        try
        {
            using var document = JsonDocument.Parse(details ?? "{}");
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (root.TryGetProperty("forceFont", out var configured))
            {
                return configured.ValueKind == JsonValueKind.String
                    && string.Equals(configured.GetString(), forceFont, StringComparison.Ordinal);
            }

            // A legacy plain unused-font approval is still compatible with plain mode.
            return forceFont.Length == 0
                && root.TryGetProperty("forceFontActive", out var legacy)
                && legacy.ValueKind == JsonValueKind.False;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
