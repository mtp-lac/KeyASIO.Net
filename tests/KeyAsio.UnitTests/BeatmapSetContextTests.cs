using KeyAsio.Core.OsuAudio.Hitsounds;
using KeyAsio.Core.OsuAudio.Hitsounds.Playback;

namespace KeyAsio.UnitTests;

public sealed class BeatmapSetContextTests : IDisposable
{
    private readonly string _temporaryFolder = Directory.CreateTempSubdirectory().FullName;

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task IgnoreWaveFiles_UsesUnindexedSkinSamplesForCustomFilenamesAndIndexedHitsounds(int track)
    {
        var context = await CreateContextAsync(track);
        await context.InitializeAsync(ignoreWaveFiles: true);

        var events = await context.GetHitsoundNodesAsync(Assert.Single(context.OsuFiles));

        Assert.Empty(context.WaveFiles);
        Assert.Collection(events,
            sample => AssertSample(sample, 1000, "normal-hitnormal", ResourceOwner.UserSkin),
            sample => AssertSample(sample, 2000, "normal-hitwhistle", ResourceOwner.UserSkin),
            sample => AssertSample(sample, 2000, "normal-hitnormal", ResourceOwner.UserSkin));
    }

    [Fact]
    public async Task IgnoreWaveFiles_UsesMapDefaultSampleSetForExplicitBankOverrides()
    {
        await File.WriteAllTextAsync(Path.Combine(_temporaryFolder, "drum-test.osu"), """
            osu file format v14

            [General]
            AudioFilename: audio.mp3
            Mode: 0
            SampleSet: Soft

            [Metadata]
            Title: Test
            Artist: Test
            Creator: Test
            Version: Test

            [Difficulty]
            HPDrainRate:5
            CircleSize:4
            OverallDifficulty:5
            ApproachRate:5
            SliderMultiplier:1.4
            SliderTickRate:1

            [TimingPoints]
            0,500,4,2,2,100,1,0

            [HitObjects]
            256,192,1000,1,2,3:2:0:0:
            """, TestContext.Current.CancellationToken);

        var context = new BeatmapSetContext(_temporaryFolder);
        await context.InitializeAsync("drum-test.osu", ignoreWaveFiles: true);

        var samples = (await context.GetHitsoundNodesAsync(Assert.Single(context.OsuFiles)))
            .Cast<SampleEvent>().ToArray();

        Assert.Collection(samples,
            sample => AssertSample(sample, 1000, "soft-hitwhistle", ResourceOwner.UserSkin),
            sample => AssertSample(sample, 1000, "soft-hitnormal", ResourceOwner.UserSkin));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task IncludeWaveFiles_PreservesCustomFilenamesAndIndexedSampleResolution(int track)
    {
        var context = await CreateContextAsync(track);
        await context.InitializeAsync(ignoreWaveFiles: false);

        var events = await context.GetHitsoundNodesAsync(Assert.Single(context.OsuFiles));

        var owner = track == 0 ? ResourceOwner.UserSkin : ResourceOwner.Beatmap;
        var extension = track == 0 ? "" : ".wav";
        Assert.Contains("custom", context.WaveFiles);
        Assert.Collection(events,
            sample => AssertSample(sample, 1000, "custom.wav", ResourceOwner.Beatmap),
            sample => AssertSample(sample, 2000, "normal-hitwhistle2" + extension, owner),
            sample => AssertSample(sample, 2000, "normal-hitnormal2" + extension, owner));
    }

    [Fact]
    public async Task InitializeAsync_CanEnableAndDisableIgnoringWaveFilesOnTheSameContext()
    {
        var context = await CreateContextAsync(2);
        foreach (var ignoreWaveFiles in new[] { false, true, false })
        {
            await context.InitializeAsync(ignoreWaveFiles: ignoreWaveFiles);

            var events = await context.GetHitsoundNodesAsync(Assert.Single(context.OsuFiles));

            var customSample = Assert.Single(events, sample => sample.Offset == 1000);
            AssertSample(customSample, 1000,
                ignoreWaveFiles ? "normal-hitnormal" : "custom.wav",
                ignoreWaveFiles ? ResourceOwner.UserSkin : ResourceOwner.Beatmap);
        }
    }

    public void Dispose()
    {
        Directory.Delete(_temporaryFolder, recursive: true);
    }

    private async Task<BeatmapSetContext> CreateContextAsync(int track)
    {
        await File.WriteAllTextAsync(Path.Combine(_temporaryFolder, "test.osu"), $$"""
            osu file format v14

            [General]
            AudioFilename: audio.mp3
            Mode: 0
            SampleSet: Normal

            [Metadata]
            Title: Test
            Artist: Test
            Creator: Test
            Version: Test

            [Difficulty]
            HPDrainRate:5
            CircleSize:4
            OverallDifficulty:5
            ApproachRate:5
            SliderMultiplier:1.4
            SliderTickRate:1

            [TimingPoints]
            0,500,4,1,{{track}},100,1,0

            [HitObjects]
            256,192,1000,1,0,0:0:0:0:custom.wav
            256,192,2000,1,2,1:1:2:0:
            """);

        foreach (var filename in new[] { "custom.wav", "normal-hitnormal2.wav", "normal-hitwhistle2.wav" })
        {
            await File.WriteAllBytesAsync(Path.Combine(_temporaryFolder, filename), []);
        }

        return new BeatmapSetContext(_temporaryFolder);
    }

    private static void AssertSample(PlaybackEvent sample, double offset, string filename, ResourceOwner owner)
    {
        Assert.IsType<SampleEvent>(sample);
        Assert.Equal(offset, sample.Offset);
        Assert.Equal(filename, sample.Filename);
        Assert.Equal(owner, sample.ResourceOwner);
    }
}
