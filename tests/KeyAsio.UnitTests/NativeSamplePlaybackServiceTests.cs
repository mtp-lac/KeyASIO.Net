using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Audio.Caching;
using KeyAsio.Core.Audio.SampleProviders;
using KeyAsio.Core.OsuAudio.Hitsounds;
using KeyAsio.Sync;
using KeyAsio.Sync.Abstractions;
using KeyAsio.Sync.Models;
using KeyAsio.Sync.Services;
using KeyAsio.Sync.Sources;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NAudio.Wave;
using OverlayAPI.LazerProtocol;

namespace KeyAsio.UnitTests;

public sealed class NativeSamplePlaybackServiceTests
{
    [Fact]
    public async Task ReplacingCatalogDuringResolutionDropsTheOldSample()
    {
        using var fixture = new PlaybackFixture();
        fixture.DuringLookup("normal-hitnormal", () =>
        {
            fixture.ReplaceCatalog();
            fixture.PublishMarker();
        });

        fixture.Publish("normal-hitnormal");
        await fixture.WaitForMarkerAsync();

        Assert.Empty(fixture.PlayedSamples);
    }

    [Fact]
    public async Task ClearingAndRestoringCatalogDuringResolutionDropsTheOldSample()
    {
        using var fixture = new PlaybackFixture();
        fixture.DuringLookup("normal-hitnormal", () =>
        {
            fixture.Context.BeatmapResourceCatalog = null;
            fixture.Context.BeatmapResourceCatalog = fixture.Catalog.Object;
            fixture.PublishMarker();
        });

        fixture.Publish("normal-hitnormal");
        await fixture.WaitForMarkerAsync();

        Assert.Empty(fixture.PlayedSamples);
    }

    [Fact]
    public async Task ResettingResolverDuringResolutionDropsTheOldSample()
    {
        using var fixture = new PlaybackFixture();
        fixture.DuringLookup("normal-hitnormal", () =>
        {
            fixture.RefreshAudioContext();
            fixture.PublishMarker();
        });

        fixture.Publish("normal-hitnormal");
        await fixture.WaitForMarkerAsync();

        Assert.Empty(fixture.PlayedSamples);
    }

    [Fact]
    public async Task ResolverResetDropsAlreadyQueuedSamples()
    {
        using var fixture = new PlaybackFixture();
        var resolving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.DuringLookup("normal-hitnormal", () =>
        {
            resolving.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        });

        fixture.Publish("normal-hitnormal");
        try
        {
            await resolving.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            fixture.Publish("normal-slidertick");
            fixture.RefreshAudioContext();
            fixture.PublishMarker();
        }
        finally
        {
            release.Set();
        }
        await fixture.WaitForMarkerAsync();

        Assert.Empty(fixture.PlayedSamples);
    }

    [Fact]
    public async Task RequestsWaitForTheResolverToMatchTheCurrentCatalog()
    {
        using var fixture = new PlaybackFixture();
        fixture.DuringLookup("normal-hitnormal", () =>
        {
            fixture.ReplaceCatalog(updateResolver: false);
            fixture.Publish("normal-slidertick");
            fixture.RefreshAudioContext();
            fixture.PublishMarker();
        });

        fixture.Publish("normal-hitnormal");
        await fixture.WaitForMarkerAsync();

        Assert.Empty(fixture.PlayedSamples);
    }

    [Fact]
    public async Task ReassigningTheSameCatalogKeepsTheCurrentSample()
    {
        using var fixture = new PlaybackFixture();
        fixture.DuringLookup("normal-hitnormal", () =>
        {
            fixture.Context.BeatmapResourceCatalog = fixture.Catalog.Object;
            fixture.PublishMarker();
        });

        fixture.Publish("normal-hitnormal");
        await fixture.WaitForMarkerAsync();

        Assert.Single(fixture.PlayedSamples);
    }

    [Fact]
    public async Task NewSamplesPlayAfterTheCatalogIsReplaced()
    {
        using var fixture = new PlaybackFixture();
        fixture.DuringLookup("normal-hitnormal", () =>
        {
            fixture.ReplaceCatalog();
            fixture.Publish("normal-hitnormal");
            fixture.PublishMarker();
        });

        fixture.Publish("normal-hitnormal");
        await fixture.WaitForMarkerAsync();

        Assert.Single(fixture.PlayedSamples);
    }

    [Fact]
    public async Task DisabledSliderTicksAreDroppedWithoutMutingNormalHits()
    {
        using var fixture = new PlaybackFixture();
        fixture.Settings.Sync.Filters.DisableSliderTicksAndSlides = true;

        fixture.Publish("normal-slidertick", "normal-hitnormal");
        fixture.PublishMarker();
        await fixture.WaitForMarkerAsync();

        Assert.Single(fixture.PlayedSamples);
    }

    [Theory]
    [InlineData("Gameplay/normal-slidertick2", true, true, 0)]
    [InlineData("Gameplay\\SOFT-SLIDERTICK12.wav", true, true, 0)]
    [InlineData("Gameplay/slidertick", true, true, 0)]
    [InlineData("Gameplay/normal-sliderslide", true, true, 0)]
    [InlineData("Gameplay/drum-sliderwhistle", true, true, 0)]
    [InlineData("Gameplay/normal-hitnormal", true, true, 1)]
    [InlineData("custom-slidertick-song.wav", true, true, 1)]
    [InlineData("Gameplay/normal-slidertick", false, true, 1)]
    [InlineData("Gameplay/normal-slidertick", true, false, 1)]
    public async Task SliderFilteringRespectsSampleKindAndSettings(
        string name, bool isHitsound, bool disabled, int expectedSamples)
    {
        using var fixture = new PlaybackFixture();
        fixture.Settings.Sync.Filters.DisableSliderTicksAndSlides = disabled;
        fixture.PublishSamples(new LazerSampleDescriptor
        {
            LookupNames = [name], IsHitsound = isHitsound, UseBeatmapSamples = true, Volume = 100
        });
        fixture.PublishMarker();
        await fixture.WaitForMarkerAsync();

        Assert.Equal(expectedSamples, fixture.PlayedSamples.Count);
    }

    [Theory]
    [InlineData("Gameplay/normal-hitnormal", 1)]
    [InlineData("Gameplay/normal-slidertick", 0)]
    public async Task GameplayNamesIdentifyTheSampleDespiteACustomFilename(string gameplayName, int expectedSamples)
    {
        using var fixture = new PlaybackFixture();
        fixture.Settings.Sync.Filters.DisableSliderTicksAndSlides = true;
        fixture.PublishSamples(new LazerSampleDescriptor
        {
            LookupNames = ["normal-slidertick.wav", gameplayName],
            IsHitsound = true, UseBeatmapSamples = true, Volume = 100
        });
        fixture.PublishMarker();
        await fixture.WaitForMarkerAsync();

        Assert.Equal(expectedSamples, fixture.PlayedSamples.Count);
    }

    [Fact]
    public async Task DisablingTicksDuringResolutionDropsThePendingTick()
    {
        using var fixture = new PlaybackFixture();
        fixture.DuringLookup("normal-slidertick", () =>
        {
            fixture.Settings.Sync.Filters.DisableSliderTicksAndSlides = true;
            fixture.PublishMarker();
        });

        fixture.Publish("normal-slidertick");
        await fixture.WaitForMarkerAsync();

        Assert.Empty(fixture.PlayedSamples);
    }

    [Theory]
    [InlineData(249, 1)]
    [InlineData(250, 0)]
    public async Task SamplesRespectTheFreshnessDeadline(int elapsedMilliseconds, int expectedSamples)
    {
        using var fixture = new PlaybackFixture();
        fixture.DuringLookup("normal-hitnormal", () =>
        {
            fixture.Clock.Advance(elapsedMilliseconds);
            fixture.PublishMarker();
        });

        fixture.Publish("normal-hitnormal");
        await fixture.WaitForMarkerAsync();

        Assert.Equal(expectedSamples, fixture.PlayedSamples.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MutedSkinWhistlesDoNotReachTheMixerWhenMapHitsoundsAreDisabled(bool zeroByteFile)
    {
        using var fixture = new PlaybackFixture();
        fixture.MuteSkinWhistle(zeroByteFile);
        fixture.Settings.Sync.Filters.DisableBeatmapHitsounds = true;

        fixture.Publish("Gameplay/normal-hitwhistle");
        fixture.PublishMarker();
        await fixture.WaitForMarkerAsync();

        Assert.Empty(fixture.PlayedSamples);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        public void Advance(int milliseconds) => Interlocked.Add(ref _timestamp, milliseconds);
    }

    private sealed class PlaybackFixture : IDisposable
    {
        private static readonly MethodInfo s_onSamples = typeof(NativeSamplePlaybackService)
            .GetMethod("OnSamples", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("KeyAsioNativeTests_");
        private readonly AudioCacheManager _cache = new(NullLogger<AudioCacheManager>.Instance);
        private readonly LazerIpcBridge _bridge = new(NullLogger<LazerIpcBridge>.Instance);
        private readonly TaskCompletionSource _markerPlayed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly NativeSamplePlaybackService _native;
        private readonly Guid _session = Guid.NewGuid();
        private readonly BeatmapResource _marker;
        private long _sequence;

        public AppSettings Settings { get; } = new();
        public ManualClock Clock { get; } = new();
        public SyncSessionContext Context { get; }
        public GameplayAudioService Audio { get; }
        public Mock<IBeatmapResourceCatalog> Catalog { get; private set; } = new();
        private Mock<ISkinResourceProvider> SkinResources { get; } = new();
        public BeatmapResource Sample { get; }
        public ConcurrentQueue<float> PlayedSamples { get; } = new();

        public PlaybackFixture()
        {
            Sample = new BeatmapResource("sample.wav", Path.Combine(_folder.FullName, "sample.wav"));
            _marker = new BeatmapResource("marker.wav", Path.Combine(_folder.FullName, "marker.wav"));
            File.WriteAllBytes(Sample.Path, CreatePcmWave(1000));
            File.WriteAllBytes(_marker.Path, CreatePcmWave(0));
            Settings.Sync.EnableSync = true;
            Context = new SyncSessionContext(Settings, Clock)
            {
                ClientType = GameClientType.Lazer, ProcessId = 42,
                Beatmap = new BeatmapIdentifier("{lazer}", "map.osu"),
                BeatmapResourceCatalog = Catalog.Object,
                OsuStatus = OsuMemoryStatus.Playing, BaseMemoryTime = 1000, IsStarted = true
            };
            var format = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
            var mixer = new Mock<IMixingSampleProvider>();
            mixer.SetupGet(m => m.WaveFormat).Returns(format);
            mixer.Setup(m => m.AddMixerInput(It.IsAny<ISampleProvider>())).Callback<ISampleProvider>(provider =>
            {
                var samples = new float[2];
                Assert.Equal(2, provider.Read(samples));
                if (samples[0] == 0) _markerPlayed.TrySetResult();
                else PlayedSamples.Enqueue(samples[0]);
            });
            var engine = new Mock<IPlaybackEngine>();
            engine.SetupGet(e => e.CurrentDevice).Returns(Mock.Of<IWavePlayer>());
            engine.SetupGet(e => e.EngineWaveFormat).Returns(format);
            engine.SetupGet(e => e.EffectMixer).Returns(mixer.Object);
            Audio = new GameplayAudioService(NullLogger<GameplayAudioService>.Instance, Context, Settings,
                engine.Object, _cache,
                Mock.Of<IPlaybackRuntimeState>(s => s.SelectedSkinFolder == _folder.FullName),
                SkinResources.Object);
            ConfigureCatalog();
            Audio.SetContext(_folder.FullName, null, Catalog.Object);
            _native = new NativeSamplePlaybackService(_bridge, Context, Audio,
                new SfxPlaybackService(NullLogger<SfxPlaybackService>.Instance, engine.Object, Settings),
                engine.Object, Settings, NullLogger<NativeSamplePlaybackService>.Instance, Clock);
        }

        public void ReplaceCatalog(bool updateResolver = true)
        {
            Catalog = new Mock<IBeatmapResourceCatalog>();
            ConfigureCatalog();
            Context.BeatmapResourceCatalog = Catalog.Object;
            if (updateResolver) RefreshAudioContext();
        }

        public void RefreshAudioContext() => Audio.SetContext(_folder.FullName, null, Catalog.Object);

        public void MuteSkinWhistle(bool zeroByteFile)
        {
            File.WriteAllBytes(Path.Combine(_folder.FullName, "normal-hitwhistle.wav"),
                zeroByteFile ? [] : CreatePcmWave(0, empty: true));
            var builtin = CreatePcmWave(1000);
            SkinResources.Setup(p => p.TryGetLazerResource(It.IsAny<string>(), "normal-hitwhistle", out builtin))
                .Returns(true);
        }

        public void DuringLookup(string name, Action callback)
        {
            var resource = Sample;
            Catalog.Setup(c => c.TryResolveAudio(name, out resource)).Callback(callback).Returns(true);
        }

        private void ConfigureCatalog()
        {
            var sample = Sample;
            Catalog.SetupGet(c => c.CacheKey).Returns("same-map");
            Catalog.Setup(c => c.TryResolveAudio(It.IsAny<string>(), out sample)).Returns(true);
            var marker = _marker;
            Catalog.Setup(c => c.TryResolveAudio("marker", out marker)).Returns(true);
        }

        // Invoke the actual pipe callback without reserving the game's named pipe.
        public void Publish(params string[] names) => PublishSamples(names.Select(name => new LazerSampleDescriptor
        {
            LookupNames = [name], Volume = 100, IsHitsound = true, UseBeatmapSamples = true
        }).ToArray());

        public void PublishSamples(params LazerSampleDescriptor[] samples) => s_onSamples.Invoke(_native, [new LazerSampleFrame
        {
            ProcessId = Context.ProcessId, SessionId = _session, Sequence = Interlocked.Increment(ref _sequence),
            PlayTime = 1000, BeatmapFilename = "map.osu", Active = true,
            Samples = samples
        }]);

        public void PublishMarker() => Publish("marker");

        public Task WaitForMarkerAsync() => _markerPlayed.Task.WaitAsync(TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken);

        public void Dispose()
        {
            _native.Dispose();
            Audio.Dispose();
            _bridge.Dispose();
            _cache.ClearAll();
            _folder.Delete(recursive: true);
        }

        private static byte[] CreatePcmWave(short value, bool empty = false)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
            writer.Write("RIFF"u8);
            writer.Write(empty ? 36 : 40);
            writer.Write("WAVE"u8);
            writer.Write("fmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)2);
            writer.Write(44100);
            writer.Write(44100 * 4);
            writer.Write((short)4);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(empty ? 0 : 4);
            if (!empty)
            {
                writer.Write(value);
                writer.Write(value);
            }
            return stream.ToArray();
        }
    }
}
