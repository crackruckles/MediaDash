using System;
using System.IO;
using System.Linq;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

public class RecycleBinAutoAdoptBehaviorTests
{
    [Fact]
    public void PurgeObsolete_SweepsStaleLegacyBatchNeedsReviewRows()
    {
        // Users upgrading from a prior build have the diagnostic persisted in their SQLite
        // table. Startup must remove those so the Errors tab isn't polluted with rows that no
        // longer describe reality.
        // 02-C: the actual sweep implementation moved to DiagnosticService.PurgeObsolete; the
        // static Diagnostics.PurgeObsolete facade forwards to it. Grep the service source.
        var src = File.ReadAllText(RepoFile("Jellyfin.Plugin.MediaDash", "Api", "DiagnosticService.cs"));
        var start = src.IndexOf("public void PurgeObsolete", StringComparison.Ordinal);
        Assert.True(start > 0);
        var body = ExtractMethodBody(src, start);
        Assert.Contains("RecycleBin.LegacyBatchNeedsReview", body);
    }

    private static string ExtractMethodBody(string src, int startIndex)
    {
        var braceStart = src.IndexOf('{', startIndex);
        var depth = 0;
        for (var i = braceStart; i < src.Length; i++)
        {
            if (src[i] == '{')
            {
                depth++;
            }
            else if (src[i] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return src.Substring(braceStart, i - braceStart + 1);
                }
            }
        }

        return src.Substring(braceStart);
    }

    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Jellyfin.Plugin.MediaDash.sln")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return Path.Combine(new[] { dir!.FullName }.Concat(parts).ToArray());
    }
}
