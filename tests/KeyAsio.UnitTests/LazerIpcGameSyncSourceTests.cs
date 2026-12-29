using System.Reflection;
using KeyAsio.Sync.Sources;
using Microsoft.Extensions.Logging.Abstractions;
using OverlayAPI.LazerProtocol;

namespace KeyAsio.UnitTests;

public sealed class LazerIpcGameSyncSourceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyOrUnusableFileMappingsClearThePreviousCatalog(bool unusableMappings)
    {
        using var bridge = new LazerIpcBridge(NullLogger<LazerIpcBridge>.Instance);
        var source = new LazerIpcGameSyncSource(bridge);
        Apply(source, MappedBeatmap());
        Assert.NotNull(source.CurrentSnapshot.BeatmapResourceCatalog);

        Apply(source, new LazerDeltaFrame
        {
            Fields = [LazerDeltaField.ForFiles(unusableMappings
                ? [new LazerFile { Name = string.Empty, Path = string.Empty }]
                : [])]
        });

        Assert.Null(source.CurrentSnapshot.BeatmapResourceCatalog);
        Assert.Null(source.CurrentSnapshot.Beatmap.Filename);
    }

    [Fact]
    public void TimingOnlyDeltaKeepsTheCurrentCatalog()
    {
        using var bridge = new LazerIpcBridge(NullLogger<LazerIpcBridge>.Instance);
        var source = new LazerIpcGameSyncSource(bridge);
        Apply(source, MappedBeatmap());
        var catalog = source.CurrentSnapshot.BeatmapResourceCatalog;

        Apply(source, new LazerDeltaFrame { Fields = [LazerDeltaField.ForInt(LazerFieldKind.PlayTime, 1000)] });

        Assert.NotNull(catalog);
        Assert.Same(catalog, source.CurrentSnapshot.BeatmapResourceCatalog);
        Assert.Equal("map.osu", source.CurrentSnapshot.Beatmap.Filename);
    }

    private static LazerDeltaFrame MappedBeatmap() => new()
    {
        Fields =
        [
            LazerDeltaField.ForString(LazerFieldKind.BeatmapFilename, "map.osu"),
            LazerDeltaField.ForFiles([new LazerFile { Name = "map.osu", Path = Path.GetFullPath("map.osu") }])
        ]
    };

    // Apply real deltas without opening the installed game's named pipes.
    private static void Apply(LazerIpcGameSyncSource source, LazerDeltaFrame frame) =>
        typeof(LazerIpcGameSyncSource).GetMethod("ApplyFrameLocked", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(source, [frame]);
}
