using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Configuration;
using Jellyfin.Plugin.MediaDash.Data;
using Jellyfin.Plugin.MediaDash.Probing;
using Jellyfin.Plugin.MediaDash.Scanners;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

[Collection("Diagnostics")]
public sealed class PlayabilityFalsePositiveTests : IDisposable
{
    private readonly Plugin? _previous = Plugin.Instance;
    private readonly string _path = Path.Combine(Path.GetTempPath(), "md-playability-" + Guid.NewGuid().ToString("N") + ".mkv");

    public PlayabilityFalsePositiveTests()
    {
        File.WriteAllBytes(_path, new byte[] { 1, 2, 3 });
        var plugin = (Plugin)RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
        typeof(Plugin).BaseType!.GetField("_configuration", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(plugin, new PluginConfiguration { ThoroughPlayabilityCheck = false });
        typeof(Plugin).GetProperty("Instance")!.SetValue(null, plugin);
    }

    [Fact]
    public async Task HealthyPhotoDoesNotNeedAVideoDuration()
        => Assert.Null(await Evaluate(new Photo(), new FfprobeData { Streams = new[] { new FfprobeStreamInfo { CodecType = "video", CodecName = "mjpeg" } } }));

    [Fact]
    public async Task PictureScanDoesNotDependOnFfprobeBeingAvailable()
    {
        var path = Path.ChangeExtension(_path, ".jpg");
        File.WriteAllBytes(path, [0xFF, 0xD8, 0xFF, 0x00]);
        try
        {
            var scanner = new PlayabilityScanner(null!, null!, null!, NullLogger<PlayabilityScanner>.Instance);
            var issues = await scanner.ScanAsync([new Photo { Path = path }], new Progress<double>(), CancellationToken.None);
            Assert.Contains("picture-corrupt", Assert.Single(issues).DetailsJson);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(".mp3")]
    [InlineData(".flac")]
    [InlineData(".m4b")]
    [InlineData(".opus")]
    [InlineData(".wav")]
    public async Task AudioExtensionDoesNotRequireVideoWhenJellyfinMisclassifiesTheItem(string extension)
    {
        var audioPath = Path.ChangeExtension(_path, extension);
        File.Move(_path, audioPath);
        try
        {
            // A decode must be attempted; the deliberately unconfigured encoder throws.
            var scanner = new PlayabilityScanner(new FfprobeService(DispatchProxy.Create<IMediaEncoder, IdleCheckTests.ProxyHandler>(),
                new MediaDashDb(_path + ".db").Probes, NullLogger<FfprobeService>.Instance), null!, null!, NullLogger<PlayabilityScanner>.Instance);
            var method = typeof(PlayabilityScanner).GetMethod("EvaluateAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            await Assert.ThrowsAsync<InvalidOperationException>(() => (Task<Issue?>)method.Invoke(scanner,
                [new Video(), audioPath, new FfprobeData { Streams = [new FfprobeStreamInfo { CodecType = "audio" }] }, CancellationToken.None])!);
        }
        finally { File.Move(audioPath, _path); }
    }

    [Fact]
    public async Task PictureExtensionUsesImageValidationEvenForVideoItemAndFailedFfprobe()
    {
        var photoPath = Path.ChangeExtension(_path, ".png");
        File.Move(_path, photoPath);
        try
        {
            var scanner = new PlayabilityScanner(null!, null!, null!, NullLogger<PlayabilityScanner>.Instance);
            var result = await (Task<Issue?>)typeof(PlayabilityScanner).GetMethod("EvaluateAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(scanner, [new Video(), photoPath, new FfprobeData { Error = new FfprobeError { Message = "Unsupported codec" } }, CancellationToken.None])!;
            Assert.Null(result); // Unknown image bytes are unverifiable, not proven broken.
        }
        finally { File.Move(photoPath, _path); }
    }

    [Theory]
    [InlineData("N/A")]
    [InlineData("0")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public async Task UnknownDurationStillRequiresADecodeToReportCorruption(string duration)
        => await Assert.ThrowsAsync<InvalidOperationException>(() => Evaluate(new Video(), new FfprobeData { Format = new FfprobeFormat { Duration = duration }, Streams = new[] { new FfprobeStreamInfo { CodecType = "video" } } }));

    [Fact]
    public async Task UnknownContainerDurationStillRequiresAnAudioDecode()
        => await Assert.ThrowsAsync<InvalidOperationException>(() => Evaluate(new Audio(), new FfprobeData { Format = new FfprobeFormat { Duration = "N/A" }, Streams = new[] { new FfprobeStreamInfo { CodecType = "audio", Duration = "120" } } }));

    [Fact]
    public async Task MissingAsfPacketDataWithoutDurationIsReportedWithoutOfferingRepair()
    {
        var path = Path.ChangeExtension(_path, ".wmv");
        var bytes = AsfPacketExtentTests.Build(590);
        File.WriteAllBytes(path, bytes);
        try
        {
            var probe = new FfprobeData
            {
                Format = new FfprobeFormat { FormatName = "asf" },
                Streams = new[] { new FfprobeStreamInfo { CodecType = "video", CodecName = "wmv2" } }
            };
            var result = await Evaluate(new Video { Path = path }, probe, path);
            Assert.NotNull(result);
            Assert.True(result.IsReportOnly);
            Assert.Contains("asf-packets-missing", result.DetailsJson, StringComparison.Ordinal);
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("Permission denied")]
    [InlineData("Input/output error")]
    [InlineData("Resource temporarily unavailable")]
    public async Task StorageReadFailureDoesNotFlagMediaAsCorrupt(string message)
        => Assert.Null(await Evaluate(new Video(), new FfprobeData { Error = new FfprobeError { Message = message } }));

    private async Task<Issue?> Evaluate(BaseItem item, FfprobeData probe, string? path = null)
    {
        var db = new MediaDashDb(_path + ".db");
        if (item is Photo)
        {
            var info = new FileInfo(_path);
            db.Probes.StoreDecode(_path, info.Length, info.LastWriteTimeUtc.Ticks, string.Empty);
        }

        var encoder = DispatchProxy.Create<IMediaEncoder, IdleCheckTests.ProxyHandler>();
        var ffprobe = new FfprobeService(encoder, db.Probes, NullLogger<FfprobeService>.Instance);
        var scanner = new PlayabilityScanner(ffprobe, new BookProbeService(db.Probes), new ComicProbeService(db.Probes), NullLogger<PlayabilityScanner>.Instance);
        return await (Task<Issue?>)typeof(PlayabilityScanner).GetMethod("EvaluateAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(scanner, new object[] { item, path ?? _path, probe, CancellationToken.None })!;
    }

    [Theory]
    [InlineData(".epub")]
    [InlineData(".cbz")]
    public async Task UnsupportedDocumentRepairIsReportedWithoutOfferingApproval(string extension)
    {
        var directory = _path + "-documents";
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "broken" + extension);
            File.WriteAllBytes(path, [1, 2, 3]);
            var db = new MediaDashDb(Path.Combine(directory, "probe.db"));
            var scanner = new PlayabilityScanner(null!, new BookProbeService(db.Probes), new ComicProbeService(db.Probes),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PlayabilityScanner>.Instance);
            var result = await (Task<Issue?>)typeof(PlayabilityScanner).GetMethod("EvaluateAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(scanner, [new Video { Path = path }, path, null, CancellationToken.None])!;
            Assert.NotNull(result);
            using var details = System.Text.Json.JsonDocument.Parse(result.DetailsJson);
            Assert.True(details.RootElement.TryGetProperty("fixerAvailable", out var available));
            Assert.False(available.GetBoolean());
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    public void Dispose()
    {
        typeof(Plugin).GetProperty("Instance")!.SetValue(null, _previous);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_path + ".db");
        File.Delete(_path);
    }
}
