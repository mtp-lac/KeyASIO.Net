using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Audio.Caching;
using KeyAsio.Core.OsuAudio.Hitsounds.Playback;
using KeyAsio.Sync;
using KeyAsio.Sync.Abstractions;
using KeyAsio.Sync.Models;
using KeyAsio.Sync.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NAudio.Wave;
using OverlayAPI.LazerProtocol;

namespace KeyAsio.UnitTests;

public sealed class GameplaySessionManagerTests : IDisposable
{
    private readonly string _temporaryFolder = Directory.CreateTempSubdirectory().FullName;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangingBeatmapHitsoundFilter_ReloadsCurrentBeatmapEvents(bool initiallyDisabled)
    {
        await File.WriteAllTextAsync(Path.Combine(_temporaryFolder, "test.osu"), """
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
            256,192,1000,1,0,3:0:0:0:
            """, TestContext.Current.CancellationToken);
        var settings = new AppSettings();
        settings.Sync.Filters.DisableBeatmapHitsounds = initiallyDisabled;
        var context = new SyncSessionContext(settings)
        {
            Beatmap = new(_temporaryFolder, "test.osu"),
            OsuStatus = OsuMemoryStatus.Playing
        };
        var skinFolder = Directory.CreateDirectory(Path.Combine(_temporaryFolder, "skin")).FullName;
        var skinPath = Path.Combine(skinFolder, "soft-hitnormal.wav");
        var format = new WaveFormat(44100, 16, 2);
        using (var writer = new WaveFileWriter(Path.Combine(_temporaryFolder, "drum-hitnormal2.wav"), format))
            writer.Write([0xE8, 0x03, 0x18, 0xFC], 0, 4);
        using (var writer = new WaveFileWriter(skinPath, format))
            writer.Write([0xE8, 0x03, 0x18, 0xFC], 0, 4);
        var engine = new Mock<IPlaybackEngine>();
        engine.SetupGet(x => x.CurrentDevice).Returns(Mock.Of<IWavePlayer>());
        engine.SetupGet(x => x.SourceWaveFormat).Returns(format);
        engine.SetupGet(x => x.EngineWaveFormat).Returns(format);
        var playbackEngine = engine.Object;
        var cache = new AudioCacheManager(NullLogger<AudioCacheManager>.Instance);
        using var audio = new GameplayAudioService(
            NullLogger<GameplayAudioService>.Instance,
            context,
            settings,
            playbackEngine,
            cache,
            new TestPlaybackRuntimeState(skinFolder),
            Mock.Of<ISkinResourceProvider>());
        var loader = new BeatmapHitsoundLoader(NullLogger<BeatmapHitsoundLoader>.Instance, settings, audio);
        using var manager = new GameplaySessionManager(
            NullLogger<GameplaySessionManager>.Instance,
            settings,
            audio,
            playbackEngine,
            context,
            loader,
            new SfxPlaybackService(NullLogger<SfxPlaybackService>.Instance, playbackEngine, settings));
        var sequencer = new TestHitsoundSequencer();
        manager.InitializeProviders(sequencer, sequencer, sequencer, sequencer);

        await manager.StartAsync(context.Beatmap.FilenameFull, context.Beatmap.Filename);

        AssertSample(Assert.Single(manager.KeyList),
            initiallyDisabled ? "soft-hitnormal" : "drum-hitnormal2.wav",
            initiallyDisabled ? ResourceOwner.UserSkin : ResourceOwner.Beatmap);

        settings.Sync.Filters.DisableBeatmapHitsounds = true;
        await WaitUntilAsync(() => context.IsStarted);

        AssertSample(Assert.Single(manager.KeyList), "soft-hitnormal", ResourceOwner.UserSkin);
        var nativeAudio = await audio.ResolveNativeSampleAsync(new LazerSampleDescriptor
        {
            LookupNames = ["drum-hitnormal2", "drum-hitnormal"],
            Volume = 100, IsHitsound = true, UseBeatmapSamples = true
        });
        Assert.NotNull(nativeAudio);
        Assert.True(cache.TryGet(skinPath, out var expectedAudio, "internal"));
        Assert.Same(expectedAudio, nativeAudio);
        Assert.True(context.IsStarted);

        settings.Sync.Filters.DisableBeatmapHitsounds = false;
        await WaitUntilAsync(() => context.IsStarted);
        var restored = Assert.Single(manager.KeyList);
        AssertSample(restored, "drum-hitnormal2.wav", ResourceOwner.Beatmap);
        await WaitUntilAsync(() => audio.TryGetAudioByNode(restored, out _));
        manager.Stop();
        audio.ClearCaches();
    }

    public void Dispose()
    {
        Directory.Delete(_temporaryFolder, recursive: true);
    }

    private static void AssertSample(SampleEvent sample, string filename, ResourceOwner resourceOwner)
    {
        Assert.Equal(filename, sample.Filename);
        Assert.Equal(resourceOwner, sample.ResourceOwner);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(10, cancellation.Token);
    }

    private sealed class TestPlaybackRuntimeState(string skinFolder) : IPlaybackRuntimeState
    {
        public bool AutoMode => false;
        public string SelectedSkinFolder => skinFolder;
        public event Action? SelectedSkinChanged
        {
            add { }
            remove { }
        }
    }

    private sealed class TestHitsoundSequencer : IHitsoundSequencer
    {
        public void ProcessAutoPlay(List<PlaybackInfo> buffer, bool processHitQueueAsAuto) { }
        public void ProcessInteraction(List<PlaybackInfo> buffer, int keyIndex, int keyTotal) { }
        public void SeekTo(int playTime) { }

        public void FillAudioList(IReadOnlyList<PlaybackEvent> nodeList, List<SampleEvent> keyList,
            List<PlaybackEvent> playbackList)
        {
            foreach (var sample in nodeList.OfType<SampleEvent>())
                keyList.Add(sample);
        }
    }
}
