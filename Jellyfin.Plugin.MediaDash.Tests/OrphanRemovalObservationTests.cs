using System;
using System.IO;
using System.Threading;
using Jellyfin.Plugin.MediaDash.Data;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

public class OrphanRemovalObservationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InventoryMatchesOnlyTheObservedContents(bool directory)
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var nested = Directory.CreateDirectory(Path.Combine(root, "nested")).FullName;
            var file = Path.Combine(nested, "fixture.srt");
            File.WriteAllText(file, "old subtitle");
            var item = new Issue { Path = directory ? root : file };
            Assert.False(OrphanRemovalObservation.IsCurrent(item, CancellationToken.None));

            OrphanRemovalObservation.Attach(item, CancellationToken.None);
            Assert.False(item.IsReportOnly);
            Assert.True(OrphanRemovalObservation.IsCurrent(item, CancellationToken.None));

            var modified = File.GetLastWriteTimeUtc(file);
            File.WriteAllText(file, "new subtitle");
            File.SetLastWriteTimeUtc(file, modified);
            Assert.False(OrphanRemovalObservation.IsCurrent(item, CancellationToken.None));
            Assert.Equal("new subtitle", File.ReadAllText(file));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
