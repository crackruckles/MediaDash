using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Configuration;
using Jellyfin.Plugin.MediaDash.Data;
using Jellyfin.Plugin.MediaDash.Scanners;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

[Collection("Diagnostics")]
public sealed class TranscodeLogScannerTests
{
    [Theory]
    [InlineData(FixMode.ManualApprove, "Failed to initialize VA-API for the hardware decoder.")]
    [InlineData(FixMode.Automatic, "[vc1 @ 0x123] Failed setup for format vaapi: hwaccel initialisation returned error.")]
    [InlineData(FixMode.Automatic, "[AVHWDeviceContext @ 0x123] Cannot load libcuda.so.1")]
    [InlineData(FixMode.Automatic, "[AVHWDeviceContext @ 0x123] Cannot load libcuda.so.1", 12000)]
    public async Task HardwareSetupFailureIsDiagnosticAndNeverAFixCandidate(FixMode mode, string hardwareError, int padding = 0)
    {
        var root = Directory.CreateTempSubdirectory("md-hardware-logs-");
        var previous = Plugin.Instance;
        try
        {
            var config = new PluginConfiguration { HeavyTranscodeFixMode = mode, FailedTranscodeFixMode = mode };
            var plugin = (Plugin)RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
            typeof(Plugin).BaseType!.GetField("_configuration", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(plugin, config);
            typeof(Plugin).GetProperty("Instance")!.SetValue(null, plugin);
            var paths = DispatchProxy.Create<IApplicationPaths, OriginalLanguageFlowTests.CallProxy>();
            ((OriginalLanguageFlowTests.CallProxy)(object)paths).Call = (method, _) => method.Name == "get_LogDirectoryPath" ? root.FullName : null;
            var library = DispatchProxy.Create<ILibraryManager, OriginalLanguageFlowTests.CallProxy>();
            ((OriginalLanguageFlowTests.CallProxy)(object)library).Call = (_, _) => null;
            var db = new MediaDashDb(Path.Combine(root.FullName, "test.db"));
            var scanner = new TranscodeLogScanner(paths, library, NullLogger<TranscodeLogScanner>.Instance, db.History);
            var media = Path.Combine(root.FullName, "fixture.mkv");
            File.WriteAllText(media, "owned payload");
            void WriteLog(string name, string log) => File.WriteAllText(Path.Combine(root.FullName, $"FFmpeg.Transcode-{name}.log"),
                JsonSerializer.Serialize(new { Path = media }) + "\n\n" + log);
            Task<System.Collections.Generic.IReadOnlyList<Issue>> Scan() => scanner.ScanAsync([], new Progress<double>(), CancellationToken.None);

            WriteLog("hardware", hardwareError + "\n" + new string(' ', padding) + "\nNo frames encoded.\nConversion failed!");
            Assert.Empty(await Scan());
            Assert.Contains(Api.Diagnostics.RecentAll(), entry => entry.Source == "TranscodeLogScanner.HardwareSetup"
                && entry.Message.Contains(media, StringComparison.Ordinal));
            Assert.Equal("owned payload", File.ReadAllText(media));

            WriteLog("software", "[h264 @ decoder] Error while decoding stream #0:0: Invalid data found when processing input\nConversion failed!");
            var issue = Assert.Single(await Scan());
            Assert.Equal(IssueType.FailedTranscode, issue.Type);
            using var details = JsonDocument.Parse(issue.DetailsJson);
            Assert.Equal(TranscodeLogScanner.ClassificationVersion, details.RootElement.GetProperty("classificationVersion").GetInt32());
            Assert.Equal(1, details.RootElement.GetProperty("sessions").GetInt32());
            Assert.Equal(1, details.RootElement.GetProperty("failures").GetInt32());
        }
        finally
        {
            typeof(Plugin).GetProperty("Instance")!.SetValue(null, previous);
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(IssueType.HeavyTranscode, "{}")]
    [InlineData(IssueType.FailedTranscode, "{\"sessions\":1,\"failures\":1}")]
    [InlineData(IssueType.FailedTranscode, "{\"classificationVersion\":\"1\"}")]
    [InlineData(IssueType.FailedTranscode, "{\"classificationVersion\":1}")]
    public async Task OlderLogApprovalsCannotStartATranscode(IssueType type, string details)
    {
        var fixer = new Jellyfin.Plugin.MediaDash.Fixers.TranscodeFixer(
            null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);
        var result = await fixer.FixAsync(new Issue { Type = type, DetailsJson = details }, null, CancellationToken.None);
        Assert.Equal(Jellyfin.Plugin.MediaDash.Fixers.FixReason.ConsentChanged, result.Reason);
        Assert.Contains("Rescan", result.Message);
    }

    [Theory]
    [InlineData(IssueType.Duplicate, "{}")]
    [InlineData(IssueType.FailedTranscode, "{\"classificationVersion\":1}")]
    [InlineData(IssueType.HeavyTranscode, "[]")]
    public void RestartUnqueuesLegacyApprovalAndLetsRescanReplaceIt(IssueType type, string legacyDetails)
    {
        var root = Directory.CreateTempSubdirectory("md-legacy-approval-");
        try
        {
            var path = Path.Combine(root.FullName, "test.db");
            var db = new MediaDashDb(path);
            var item = new Issue { Type = type, Path = Path.Combine(root.FullName, "film.mkv"), DetailsJson = legacyDetails };
            db.ReplaceDetectedIssues(type, [item]);
            var prior = Assert.Single(db.GetIssues(type));
            db.BulkUpdateOpenIssueStatus([prior.Id], IssueStatus.Queued);
            Assert.Equal(IssueStatus.Queued, db.GetIssueStatus(prior.Id));

            db = new MediaDashDb(path);
            var unqueued = Assert.Single(db.GetIssues(type));
            Assert.Equal(IssueStatus.Detected, unqueued.Status);
            Assert.True(unqueued.RequiresRescan);
            Assert.Empty(db.Issues.QueueDetectedIssues(type, requireConsent: true));

            item.DetailsJson = "{\"freshScan\":true}";
            db.ReplaceDetectedIssues(type, [item]);
            var refreshed = Assert.Single(db.GetIssues(type));
            Assert.Equal(IssueStatus.Detected, refreshed.Status);
            Assert.False(refreshed.RequiresRescan);
            Assert.Equal(item.DetailsJson, refreshed.DetailsJson);

            if (type != IssueType.Duplicate)
            {
                item.DetailsJson = JsonSerializer.Serialize(new { classificationVersion = TranscodeLogScanner.ClassificationVersion });
                db.ReplaceDetectedIssues(type, [item]);
                var current = Assert.Single(db.GetIssues(type));
                db.BulkUpdateOpenIssueStatus([current.Id], IssueStatus.Queued);
                db = new MediaDashDb(path);
                Assert.Equal(IssueStatus.Queued, db.GetIssueStatus(current.Id));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SuccessfulEncodeClearsOlderSessionsAndNewSessionsCanStillReport()
    {
        var root = Directory.CreateTempSubdirectory("md-transcode-logs-");
        var previous = Plugin.Instance;
        try
        {
            var config = new PluginConfiguration();
            var plugin = (Plugin)RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
            typeof(Plugin).BaseType!.GetField("_configuration", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(plugin, config);
            typeof(Plugin).GetProperty("Instance")!.SetValue(null, plugin);
            var paths = DispatchProxy.Create<IApplicationPaths, OriginalLanguageFlowTests.CallProxy>();
            ((OriginalLanguageFlowTests.CallProxy)(object)paths).Call = (method, _) => method.Name == "get_LogDirectoryPath" ? root.FullName : null;
            var library = DispatchProxy.Create<ILibraryManager, OriginalLanguageFlowTests.CallProxy>();
            ((OriginalLanguageFlowTests.CallProxy)(object)library).Call = (_, _) => null;
            var db = new MediaDashDb(Path.Combine(root.FullName, "test.db"));
            var scanner = new TranscodeLogScanner(paths, library, NullLogger<TranscodeLogScanner>.Instance, db.History);
            var media = Path.Combine(root.FullName, "fixture.mkv");
            File.WriteAllText(media, "owned fixture");
            var fixedAt = DateTime.UtcNow.AddMinutes(-5);

            void WriteLog(string name, DateTime timestamp, bool failed)
            {
                var path = Path.Combine(root.FullName, $"FFmpeg.Transcode-{name}.log");
                File.WriteAllText(path, JsonSerializer.Serialize(new { Path = media }) + "\n\n"
                    + (failed ? "Conversion failed!" : "muxing overhead: 1.2%"));
                File.SetLastWriteTimeUtc(path, timestamp);
            }

            Task<System.Collections.Generic.IReadOnlyList<Issue>> Scan() => scanner.ScanAsync([], new Progress<double>(), CancellationToken.None);
            WriteLog("old", fixedAt.AddMinutes(-1), failed: true);
            Assert.Equal(IssueType.FailedTranscode, Assert.Single(await Scan()).Type);
            db.History.AddHistory(new HistoryEntry
            {
                Path = media, Type = IssueType.FailedTranscode, FixedAtUtc = fixedAt, Success = true, Action = "re-encoded"
            });
            Assert.Empty(await Scan());

            WriteLog("new", fixedAt.AddMinutes(1), failed: false);
            var finding = Assert.Single(await Scan());
            Assert.Equal(IssueType.HeavyTranscode, finding.Type);
            using var details = JsonDocument.Parse(finding.DetailsJson);
            Assert.Equal(1, details.RootElement.GetProperty("sessions").GetInt32());

            db.MarkRestored(Assert.Single(db.History.GetHistory()).Id);
            Assert.Equal(IssueType.FailedTranscode, Assert.Single(await Scan()).Type);
        }
        finally
        {
            typeof(Plugin).GetProperty("Instance")!.SetValue(null, previous);
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }
}
