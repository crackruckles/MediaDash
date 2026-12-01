using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Api;
using Jellyfin.Plugin.MediaDash.Configuration;
using Jellyfin.Plugin.MediaDash.ScheduledTasks;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

// Performance data that can't be read must never break or stall the Overview, and must say why.
[Collection("Diagnostics")]
public sealed class SystemStatsResilienceTests : IDisposable
{
    private readonly Plugin? _previous = Plugin.Instance;

    public void Dispose()
    {
        SystemStats.SamplerOverride = null;
        // Let any reading still in flight finish so the next test starts clean.
        SystemStats.Sample(TimeSpan.FromSeconds(5));
        typeof(Plugin).GetProperty("Instance")!.SetValue(null, _previous);
    }

    [Fact]
    public void FailingCountersReturnAMarkedPartialReading()
    {
        SystemStats.SamplerOverride = () => throw new InvalidOperationException("Category does not exist.");

        var stats = SystemStats.Sample(TimeSpan.FromSeconds(5));

        Assert.False(stats.SystemStatsAvailable);
        Assert.Equal("failed", stats.SystemStatsError);
        Assert.True(stats.CpuCoreCount > 0);
        Assert.False(string.IsNullOrWhiteSpace(stats.Platform));
        Assert.NotEqual("Unknown", stats.Platform);
    }

    [Fact]
    public void HungCountersTimeOutWithoutStackingThreads()
    {
        using var release = new ManualResetEventSlim(false);
        var calls = 0;
        SystemStats.SamplerOverride = () =>
        {
            Interlocked.Increment(ref calls);
            release.Wait(TimeSpan.FromSeconds(30));
            return new SystemStats { SystemStatsAvailable = true, SystemCpuPercent = 12, Platform = "Windows" };
        };

        Diagnostics.Clear();
        var first = SystemStats.Sample(TimeSpan.FromSeconds(1));

        // A later poll joins the overdue reading and answers at once instead of waiting another full timeout.
        var watch = Stopwatch.StartNew();
        var second = SystemStats.Sample(TimeSpan.FromSeconds(1));
        watch.Stop();

        Assert.Equal("timeout", first.SystemStatsError);
        Assert.Equal("timeout", second.SystemStatsError);
        Assert.False(first.SystemStatsAvailable);
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(500), watch.Elapsed.ToString());
        Assert.Equal(1, Volatile.Read(ref calls));

        // A reading that is only briefly late is not reported as an error.
        Assert.DoesNotContain(Diagnostics.Recent(), e => e.Source == "SystemStats.Timeout");

        // Once the counters answer again, the next refresh gets a normal reading.
        release.Set();
        var recovered = SystemStats.Sample(TimeSpan.FromSeconds(5));
        Assert.Null(recovered.SystemStatsError);
        Assert.True(recovered.SystemStatsAvailable);
    }

    [Fact]
    public void PartialReadingKeepsTheLastKnownGpus()
    {
        SystemStats.SamplerOverride = () => new SystemStats { Gpus = [new GpuInfo { Name = "Test GPU", Source = "test", Percent = 5 }], Platform = "Linux" };
        SystemStats.Sample(TimeSpan.FromSeconds(5));
        SystemStats.SamplerOverride = () => throw new UnauthorizedAccessException("/proc/stat");

        var stats = SystemStats.Sample(TimeSpan.FromSeconds(5));

        Assert.Equal("failed", stats.SystemStatsError);
        Assert.Equal("Test GPU", Assert.Single(stats.Gpus).Name);
    }

    [Fact]
    public void DiagnosticsRunReportsMissingResourceReadingsOnce()
    {
        var plugin = (Plugin)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
        typeof(Plugin).BaseType!.GetField("_configuration", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(plugin, new PluginConfiguration { DiagnosticsEnabled = true });
        typeof(Plugin).GetProperty("Instance")!.SetValue(null, plugin);
        var logger = new ListLogger();
        using var run = new RunDiagnostics(logger, "scan", "TestScanner", TimeProvider.System, null, () => throw new InvalidOperationException("counter broken"));

        run.Tick();
        run.Tick();
        run.Finish("Completed", 1, 0, null, null);

        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("could not read resource usage", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, e => e.Message.Contains("\"ResourceSampleFailures\":2", StringComparison.Ordinal));
    }

    [Fact]
    public void DiagnosticsRunReportsAStuckResourceReading()
    {
        var plugin = (Plugin)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
        typeof(Plugin).BaseType!.GetField("_configuration", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(plugin, new PluginConfiguration { DiagnosticsEnabled = true });
        typeof(Plugin).GetProperty("Instance")!.SetValue(null, plugin);
        var logger = new ListLogger();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var run = new RunDiagnostics(logger, "fix", "TestFixer", TimeProvider.System, null, () =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return new SystemStats();
        });

        var stuck = Task.Run(run.Tick);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        run.Tick();
        run.Tick();
        release.Set();
        Assert.True(stuck.Wait(TimeSpan.FromSeconds(5)));
        run.Finish("Completed", 1, 0, null, null);

        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("has not finished", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, e => e.Message.Contains("\"ResourceSampleFailures\":2", StringComparison.Ordinal));
    }

    [Fact]
    public void ShortRunEndingDuringAStuckReadingCountsIt()
    {
        var plugin = (Plugin)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
        typeof(Plugin).BaseType!.GetField("_configuration", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(plugin, new PluginConfiguration { DiagnosticsEnabled = true });
        typeof(Plugin).GetProperty("Instance")!.SetValue(null, plugin);
        var logger = new ListLogger();
        var time = new ManualTime();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var run = new RunDiagnostics(logger, "scan", "ShortScanner", time, null, () =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return new SystemStats();
        });

        var stuck = Task.Run(run.Tick);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        time.Advance(TimeSpan.FromSeconds(4));
        run.Finish("Completed", 1, 0, null, null);
        release.Set();
        Assert.True(stuck.Wait(TimeSpan.FromSeconds(5)));

        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("still unfinished", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, e => e.Message.Contains("\"ResourceSampleFailures\":1", StringComparison.Ordinal));
    }

    [Fact]
    public void ReadingBehindAStuckOneGivesUpInsteadOfParkingAThread()
    {
        var gate = typeof(SystemStats).GetField("SampleLock", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            lock (gate)
            {
                held.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }
        });
        holder.Start();
        Assert.True(held.Wait(TimeSpan.FromSeconds(5)));

        var watch = Stopwatch.StartNew();
        var error = Record.Exception(() => SystemStats.SampleCore(includeDisk: false));
        watch.Stop();
        release.Set();
        holder.Join();

        Assert.IsType<TimeoutException>(error);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _now = 1;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _now);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _now, by.Ticks);
    }

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
