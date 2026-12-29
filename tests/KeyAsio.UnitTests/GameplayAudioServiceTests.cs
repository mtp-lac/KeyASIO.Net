using System.Text;
using KeyAsio.Configuration;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Audio.Caching;
using KeyAsio.Core.Audio.SampleProviders;
using KeyAsio.Core.OsuAudio.Hitsounds;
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

public sealed class GameplayAudioServiceTests : IDisposable
{
    private readonly string _temporaryFolder = Directory.CreateTempSubdirectory().FullName;

    [Theory]
    [InlineData("drum-hitnormal", "normal-hitnormal")]
    [InlineData("drum-hitnormal2", "normal-hitnormal")]
    [InlineData("drum-hitnormal2.ogg", "normal-hitnormal")]
    [InlineData("Gameplay/drum-hitnormal", "normal-hitnormal")]
    [InlineData("Gameplay/Argon/drum-hitnormal2", "normal-hitnormal")]
    [InlineData("Gameplay\\DRUM-HITWHISTLE3.wav", "normal-hitwhistle")]
    [InlineData("drum-hitclap4", "normal-hitclap")]
    [InlineData("drum-hitfinish5", "normal-hitfinish")]
    [InlineData("drum-slidertick2", "normal-slidertick")]
    [InlineData("drum-sliderslide2", "normal-sliderslide")]
    [InlineData("drum-sliderwhistle2", "normal-sliderwhistle")]
    [InlineData("taiko-drum-hitnormal2", "taiko-normal-hitnormal")]
    public async Task DisabledBeatmapHitsoundsUseTheDefaultSkinBank(string lookupName, string expectedName)
    {
        var skinFolder = Directory.CreateDirectory(Path.Combine(_temporaryFolder, "skin")).FullName;
        var skinPath = Path.Combine(skinFolder, expectedName + ".wav");
        await File.WriteAllBytesAsync(skinPath, CreatePcmWave(), TestContext.Current.CancellationToken);
        var skinCatalog = (IBeatmapResourceCatalog)BeatmapResourceCatalog.FromDirectory(skinFolder);
        var resources = new Mock<ISkinResourceProvider>();
        resources.Setup(p => p.TryGetSkinCatalog(It.IsAny<string>(), out skinCatalog)).Returns(true);
        var settings = new AppSettings();
        settings.Sync.Filters.DisableBeatmapHitsounds = true;
        var cache = new AudioCacheManager(NullLogger<AudioCacheManager>.Instance);
        using var service = CreateNativeService(settings, "{lazer-user:test}", resources.Object, cache);
        service.SetContext(_temporaryFolder, null, BeatmapResourceCatalog.FromMappings([]));

        var audio = await service.ResolveNativeSampleAsync(new LazerSampleDescriptor
        {
            LookupNames = [lookupName], Volume = 100, IsHitsound = true, UseBeatmapSamples = true
        });

        Assert.NotNull(audio);
        Assert.True(cache.TryGet(skinPath, out var expectedAudio, "internal"));
        Assert.Same(expectedAudio, audio);
        cache.ClearAll();
    }

    [Theory]
    [InlineData(false, true, true, "drum-hitnormal2")]
    [InlineData(true, false, true, "drum-hitnormal2")]
    [InlineData(true, true, false, "drum-hitnormal2")]
    [InlineData(true, true, true, "custom-drum")]
    public async Task BeatmapHitsoundFilterPreservesUnrelatedNativeRequests(
        bool disabled, bool useBeatmapSamples, bool isHitsound, string lookupName)
    {
        var skinPath = Path.Combine(_temporaryFolder, lookupName + ".wav");
        await File.WriteAllBytesAsync(skinPath, CreatePcmWave(), TestContext.Current.CancellationToken);
        var settings = new AppSettings();
        settings.Sync.Filters.DisableBeatmapHitsounds = disabled;
        var cache = new AudioCacheManager(NullLogger<AudioCacheManager>.Instance);
        using var service = CreateNativeService(settings, _temporaryFolder, new TestSkinResourceProvider(), cache);
        service.SetContext(null, null);

        var audio = await service.ResolveNativeSampleAsync(new LazerSampleDescriptor
        {
            LookupNames = [lookupName], Volume = 100,
            IsHitsound = isHitsound, UseBeatmapSamples = useBeatmapSamples
        });

        Assert.NotNull(audio);
        Assert.True(cache.TryGet(skinPath, out var expectedAudio, "internal"));
        Assert.Same(expectedAudio, audio);
        cache.ClearAll();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisablingBeatmapHitsoundsReplacesCachedMapAudio(bool initiallyDisabled)
    {
        const string name = "normal-hitwhistle";
        var beatmapFolder = Directory.CreateDirectory(Path.Combine(_temporaryFolder, "beatmap")).FullName;
        var skinFolder = Directory.CreateDirectory(Path.Combine(_temporaryFolder, "skin")).FullName;
        var beatmapPath = Path.Combine(beatmapFolder, name + ".wav");
        var skinPath = Path.Combine(skinFolder, name + ".wav");
        await File.WriteAllBytesAsync(beatmapPath, CreatePcmWave(), TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(skinPath, CreatePcmWave(), TestContext.Current.CancellationToken);
        var settings = new AppSettings();
        settings.Sync.Filters.DisableBeatmapHitsounds = initiallyDisabled;
        var cache = new AudioCacheManager(NullLogger<AudioCacheManager>.Instance);
        using var service = CreateNativeService(settings, skinFolder, new TestSkinResourceProvider(), cache);
        service.SetContext(beatmapFolder, null, BeatmapResourceCatalog.FromDirectory(beatmapFolder));
        var format = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
        await service.AddSkinCacheAsync(name, beatmapFolder, skinFolder, format);

        settings.Sync.Filters.DisableBeatmapHitsounds = true;
        var audio = await service.AddSkinCacheAsync(name, beatmapFolder, skinFolder, format);

        Assert.NotNull(audio);
        Assert.True(cache.TryGet(skinPath, out var expectedAudio, "internal"));
        Assert.Same(expectedAudio, audio);
        cache.ClearAll();
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task DisablingMapHitsoundsPreservesTheSkinsSilentWhistle(
        bool useCatalog, bool zeroByteFile, bool useLazerBuiltin)
    {
        var resources = new TestSkinResourceProvider();
        var skinFolder = CreateWhistleSkin(resources, useCatalog,
            zeroByteFile ? [] : CreatePcmWave(silent: true));
        resources.SetBuiltinResource("normal-hitwhistle", CreatePcmWave(), useLazerBuiltin);
        var customPath = Path.Combine(_temporaryFolder, "custom.wav");
        await File.WriteAllBytesAsync(customPath, CreatePcmWave(), TestContext.Current.CancellationToken);
        var settings = new AppSettings();
        var cache = new AudioCacheManager(NullLogger<AudioCacheManager>.Instance);
        using var service = CreateNativeService(settings, skinFolder, resources, cache);
        service.SetContext(_temporaryFolder, null,
            BeatmapResourceCatalog.FromMappings([new BeatmapResource("custom.wav", customPath)]));
        var sample = new LazerSampleDescriptor
        {
            LookupNames = ["custom.wav", "Gameplay/normal-hitwhistle"],
            Volume = 100, IsHitsound = true, UseBeatmapSamples = true
        };
        Assert.NotNull(await service.ResolveNativeSampleAsync(sample));
        Assert.True(cache.TryGet(customPath, out _));

        settings.Sync.Filters.DisableBeatmapHitsounds = true;

        Assert.Null(await service.ResolveNativeSampleAsync(sample));
        Assert.Null(await service.ResolveNativeSampleAsync(sample));
        Assert.Equal(0, resources.WhistleLookupCount);
        cache.ClearAll();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DisabledMapHitsoundsStillPlayAnAudibleSkinWhistle(bool useCatalog, bool useLazerBuiltin)
    {
        var resources = new TestSkinResourceProvider();
        var skinFolder = CreateWhistleSkin(resources, useCatalog, CreatePcmWave());
        resources.SetBuiltinResource("normal-hitwhistle", CreatePcmWave(), useLazerBuiltin);
        var settings = new AppSettings();
        settings.Sync.Filters.DisableBeatmapHitsounds = true;
        var cache = new AudioCacheManager(NullLogger<AudioCacheManager>.Instance);
        using var service = CreateNativeService(settings, skinFolder, resources, cache);

        var audio = await service.ResolveNativeSampleAsync(CreateWhistleDescriptor());

        Assert.NotNull(audio);
        Assert.True(audio.Length > 0);
        Assert.Equal(0, resources.LazerLookupCount);
        Assert.Equal(0, resources.StableLookupCount);
        cache.ClearAll();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task MissingOrCorruptSkinWhistlesKeepUsingTheBuiltinAcrossNativeCacheResets(
        bool useCatalog, bool corruptFile)
    {
        var resources = new TestSkinResourceProvider();
        var skinFolder = CreateWhistleSkin(resources, useCatalog, "not a wave file"u8.ToArray());
        if (!corruptFile) File.Delete(Path.Combine(_temporaryFolder, "skin", "normal-hitwhistle.wav"));
        resources.SetBuiltinResource("normal-hitwhistle", CreatePcmWave(), useLazer: true);
        var settings = new AppSettings();
        settings.Sync.Filters.DisableBeatmapHitsounds = true;
        var cache = new AudioCacheManager(NullLogger<AudioCacheManager>.Instance);
        using var service = CreateNativeService(settings, skinFolder, resources, cache);
        for (var i = 0; i < 2; i++)
        {
            service.SetContext(null, null);
            var audio = await service.ResolveNativeSampleAsync(CreateWhistleDescriptor());
            Assert.NotNull(audio);
            Assert.True(audio.Length > 0);
        }
        cache.ClearAll();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEmptyBeatmapWhistleDoesNotFallThroughToAnAudibleSkin(bool zeroByteFile)
    {
        var resources = new TestSkinResourceProvider();
        var skinFolder = CreateWhistleSkin(resources, useCatalog: true, CreatePcmWave());
        var mapPath = Path.Combine(_temporaryFolder, "normal-hitwhistle.wav");
        await File.WriteAllBytesAsync(mapPath, zeroByteFile ? [] : CreatePcmWave(silent: true),
            TestContext.Current.CancellationToken);
        var cache = new AudioCacheManager(NullLogger<AudioCacheManager>.Instance);
        using var service = CreateNativeService(new AppSettings(), skinFolder, resources, cache);
        service.SetContext(_temporaryFolder, null,
            BeatmapResourceCatalog.FromMappings([new BeatmapResource("normal-hitwhistle.wav", mapPath)]));

        Assert.Null(await service.ResolveNativeSampleAsync(CreateWhistleDescriptor()));
        Assert.False(cache.TryGet(Path.Combine(_temporaryFolder, "skin", "normal-hitwhistle.wav"), out _, "internal"));
        cache.ClearAll();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SilentBuiltinWhistlesStopTheNextLookupAlias(bool useLazer, bool zeroByteResource)
    {
        var resources = new TestSkinResourceProvider();
        resources.SetBuiltinResource("soft-hitwhistle",
            zeroByteResource ? [] : CreatePcmWave(silent: true), useLazer);
        resources.SetBuiltinResource("normal-hitwhistle", CreatePcmWave(), useLazer);
        var cache = new AudioCacheManager(NullLogger<AudioCacheManager>.Instance);
        using var service = CreateNativeService(new AppSettings(), "{lazer-classic}", resources, cache);

        Assert.Null(await service.ResolveNativeSampleAsync(new LazerSampleDescriptor
        {
            LookupNames = ["Gameplay/soft-hitwhistle", "Gameplay/normal-hitwhistle"],
            Volume = 100, IsHitsound = true, UseBeatmapSamples = true
        }));
        cache.ClearAll();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorruptBuiltinWhistlesKeepUsingTheNextLookupAlias(bool useLazer)
    {
        var resources = new TestSkinResourceProvider();
        resources.SetBuiltinResource("soft-hitwhistle", "not a wave file"u8.ToArray(), useLazer);
        resources.SetBuiltinResource("normal-hitwhistle", CreatePcmWave(), useLazer);
        var cache = new AudioCacheManager(NullLogger<AudioCacheManager>.Instance);
        using var service = CreateNativeService(new AppSettings(), "{lazer-classic}", resources, cache);
        for (var i = 0; i < 2; i++)
        {
            service.SetContext(null, null);
            var audio = await service.ResolveNativeSampleAsync(new LazerSampleDescriptor
            {
                LookupNames = ["Gameplay/soft-hitwhistle", "Gameplay/normal-hitwhistle"],
                Volume = 100, IsHitsound = true, UseBeatmapSamples = true
            });
            Assert.NotNull(audio);
            Assert.True(audio.Length > 0);
        }
        cache.ClearAll();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PrecachedWhistlesDistinguishIntentionalSilenceFromDecodeFailures(bool useCatalog, bool silent)
    {
        var resources = new TestSkinResourceProvider();
        var skinFolder = CreateWhistleSkin(resources, useCatalog,
            silent ? CreatePcmWave(silent: true) : "not a wave file"u8.ToArray());
        resources.SetBuiltinResource("normal-hitwhistle", CreatePcmWave(), useLazer: true);
        var settings = new AppSettings();
        settings.Sync.Filters.DisableBeatmapHitsounds = true;
        var cache = new AudioCacheManager(NullLogger<AudioCacheManager>.Instance);
        using var service = CreateNativeService(settings, skinFolder, resources, cache);
        var node = PlaybackEvent.Create(Guid.NewGuid(), 0, 1, 0, "normal-hitwhistle",
            ResourceOwner.UserSkin, SampleLayer.Primary);
        await service.AddHitsoundCacheAsync(node, _temporaryFolder, skinFolder,
            WaveFormat.CreateIeeeFloatWaveFormat(44100, 2));
        Assert.True(service.TryGetAudioByNode(node, out var cached));
        Assert.Equal(0, cached.Length);
        Assert.Equal(0, resources.WhistleLookupCount);

        for (var i = 0; i < 2; i++)
        {
            service.SetContext(null, null);
            var audio = await service.ResolveNativeSampleAsync(CreateWhistleDescriptor());
            if (silent) Assert.Null(audio);
            else Assert.True(Assert.IsType<CachedAudio>(audio).Length > 0);
        }
        cache.ClearAll();
    }

    private string CreateWhistleSkin(TestSkinResourceProvider resources, bool useCatalog, byte[] audio)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_temporaryFolder, "skin")).FullName;
        File.WriteAllBytes(Path.Combine(folder, "normal-hitwhistle.wav"), audio);
        if (!useCatalog) return folder;
        resources.SkinCatalog = BeatmapResourceCatalog.FromDirectory(folder);
        return "{lazer-user:test}";
    }

    private static LazerSampleDescriptor CreateWhistleDescriptor() => new()
    {
        LookupNames = ["normal-hitwhistle"], Volume = 100, IsHitsound = true, UseBeatmapSamples = true
    };

    private static GameplayAudioService CreateNativeService(AppSettings settings, string skinFolder,
        ISkinResourceProvider resources, AudioCacheManager cache)
    {
        var engine = new Mock<IPlaybackEngine>();
        engine.SetupGet(e => e.CurrentDevice).Returns(Mock.Of<IWavePlayer>());
        engine.SetupGet(e => e.EngineWaveFormat).Returns(WaveFormat.CreateIeeeFloatWaveFormat(44100, 2));
        return new GameplayAudioService(NullLogger<GameplayAudioService>.Instance,
            new SyncSessionContext(settings) { IsStarted = true }, settings, engine.Object, cache,
            new TestPlaybackRuntimeState(skinFolder), resources);
    }

    [Fact]
    public async Task NativeHitsoundsPlayAtTheEngineMixRate()
    {
        const string filename = "hit.wav";
        await File.WriteAllBytesAsync(Path.Combine(_temporaryFolder, filename), CreatePcmWave(48000),
            TestContext.Current.CancellationToken);
        var settings = new AppSettings();
        var engine = new Mock<IPlaybackEngine>();
        using var mixer = new QueueMixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2));
        engine.SetupGet(e => e.CurrentDevice).Returns(Mock.Of<IWavePlayer>());
        engine.SetupGet(e => e.SourceWaveFormat).Returns(new WaveFormat(44100, 2));
        engine.SetupGet(e => e.EngineWaveFormat).Returns(mixer.WaveFormat);
        engine.SetupGet(e => e.EffectMixer).Returns(mixer);
        using var service = new GameplayAudioService(NullLogger<GameplayAudioService>.Instance,
            new SyncSessionContext(settings) { IsStarted = true }, settings, engine.Object,
            new AudioCacheManager(NullLogger<AudioCacheManager>.Instance),
            new TestPlaybackRuntimeState(_temporaryFolder), new TestSkinResourceProvider());
        service.SetContext(_temporaryFolder, audioFilename: null);

        var audio = await service.ResolveNativeSampleAsync(new LazerSampleDescriptor
        {
            LookupNames = [filename],
            Volume = 100,
            IsHitsound = true
        });

        Assert.NotNull(audio);
        Assert.Equal(mixer.WaveFormat.SampleRate, audio.WaveFormat.SampleRate);
        var playback = new SfxPlaybackService(NullLogger<SfxPlaybackService>.Instance, engine.Object, settings);
        playback.PlayEffectsAudio(audio, 1, 0);
        var samples = new float[4];
        Assert.Equal(2, mixer.Read(samples));
        Assert.NotEqual(0f, samples[0]);
        service.ClearCaches();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrecachedHitsoundsPlayAtTheEngineMixRate(bool loop)
    {
        const string filename = "hit.wav";
        await File.WriteAllBytesAsync(Path.Combine(_temporaryFolder, filename), CreatePcmWave(48000),
            TestContext.Current.CancellationToken);
        var settings = new AppSettings();
        var engine = new Mock<IPlaybackEngine>();
        using var mixer = new QueueMixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2));
        engine.SetupGet(e => e.CurrentDevice).Returns(Mock.Of<IWavePlayer>());
        engine.SetupGet(e => e.SourceWaveFormat).Returns(new WaveFormat(44100, 2));
        engine.SetupGet(e => e.EngineWaveFormat).Returns(mixer.WaveFormat);
        engine.SetupGet(e => e.EffectMixer).Returns(mixer);
        using var service = new GameplayAudioService(NullLogger<GameplayAudioService>.Instance,
            new SyncSessionContext(settings) { IsStarted = true }, settings, engine.Object,
            new AudioCacheManager(NullLogger<AudioCacheManager>.Instance),
            new TestPlaybackRuntimeState(_temporaryFolder), new TestSkinResourceProvider());
        service.SetContext(_temporaryFolder, audioFilename: null);
        PlaybackEvent node = loop
            ? PlaybackEvent.CreateLoopSignal(0, 1, 0, filename, ResourceOwner.Beatmap, LoopChannel.Normal)
            : PlaybackEvent.Create(Guid.NewGuid(), 0, 1, 0, filename, ResourceOwner.Beatmap, SampleLayer.Primary);

        service.PrecacheHitsoundsRangeInBackground(0, 1, [node]);
        await WaitUntilAsync(() => service.TryGetAudioByNode(node, out _));
        Assert.True(service.TryGetAudioByNode(node, out var audio));
        Assert.Equal(mixer.WaveFormat.SampleRate, audio.WaveFormat.SampleRate);

        var playback = new SfxPlaybackService(NullLogger<SfxPlaybackService>.Instance, engine.Object, settings);
        playback.DispatchPlayback(new PlaybackInfo(audio, node));
        var samples = new float[4];
        Assert.Equal(loop ? 4 : 2, mixer.Read(samples));
        Assert.NotEqual(0f, samples[0]);
        if (loop) Assert.Equal(samples[0], samples[2]);
        playback.ClearAllLoops();
        service.ClearCaches();
    }

    [Fact]
    public async Task ClearingCachesDuringLookupPreventsPublishingTheOldDeviceSound()
    {
        const string filename = "hit.wav";
        var resource = new BeatmapResource(filename, Path.Combine(_temporaryFolder, filename));
        await File.WriteAllBytesAsync(resource.Path, CreatePcmWave(), TestContext.Current.CancellationToken);
        var settings = new AppSettings();
        using var service = new GameplayAudioService(NullLogger<GameplayAudioService>.Instance,
            new SyncSessionContext(settings) { IsStarted = true }, settings, Mock.Of<IPlaybackEngine>(),
            new AudioCacheManager(NullLogger<AudioCacheManager>.Instance),
            new TestPlaybackRuntimeState(_temporaryFolder), new TestSkinResourceProvider());
        var catalog = new Mock<IBeatmapResourceCatalog>();
        catalog.Setup(c => c.TryResolve(filename, out resource)).Callback(service.ClearCaches).Returns(true);
        service.SetContext(_temporaryFolder, null, catalog.Object);
        var node = PlaybackEvent.Create(Guid.NewGuid(), 0, 1, 0, filename, ResourceOwner.Beatmap, SampleLayer.Primary);

        await service.AddHitsoundCacheAsync(node, _temporaryFolder, _temporaryFolder, new WaveFormat(44100, 2));

        catalog.Verify(c => c.TryResolve(filename, out resource), Times.Once);
        Assert.False(service.TryGetAudioByNode(node, out _));
        Assert.False(service.TryGetCachedAudio(filename, out _));
        service.ClearCaches();
    }

    [Fact]
    public async Task MissingComboBreak_IsRetriedWhenDefaultResourcesBecomeAvailable()
    {
        var beatmapFolder = Directory.CreateDirectory(Path.Combine(_temporaryFolder, "beatmap")).FullName;
        var skinFolder = Directory.CreateDirectory(Path.Combine(_temporaryFolder, "skin-without-combobreak")).FullName;
        var runtimeState = new TestPlaybackRuntimeState(skinFolder);
        var skinResources = new TestSkinResourceProvider();
        var playbackDevice = new Mock<IWavePlayer>();
        var playbackEngine = new Mock<IPlaybackEngine>();
        playbackEngine.SetupGet(x => x.CurrentDevice).Returns(playbackDevice.Object);
        playbackEngine.SetupGet(x => x.EngineWaveFormat).Returns(new WaveFormat(44100, 16, 2));

        using var service = new GameplayAudioService(
            NullLogger<GameplayAudioService>.Instance,
            new SyncSessionContext(new AppSettings()),
            new AppSettings(),
            playbackEngine.Object,
            new AudioCacheManager(NullLogger<AudioCacheManager>.Instance),
            runtimeState,
            skinResources);
        service.SetContext(beatmapFolder, audioFilename: null);

        service.PrecacheMusicAndSkinInBackground();

        await WaitUntilAsync(() => skinResources.StableLookupCount > 0);
        Assert.False(service.TryGetCachedAudio("combobreak", out _));

        skinResources.SetStableResource("combobreak", CreatePcmWave());

        CachedAudio? cachedAudio = null;
        await WaitUntilAsync(() =>
        {
            if (!service.TryGetCachedAudio("combobreak", out var candidate) || candidate is not { Length: > 0 })
            {
                return false;
            }

            cachedAudio = candidate;
            return true;
        });

        Assert.NotNull(cachedAudio);
        Assert.True(cachedAudio.Length > 0);
    }

    public void Dispose()
    {
        Directory.Delete(_temporaryFolder, recursive: true);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, cancellation.Token);
        }
    }

    private static byte[] CreatePcmWave(int sampleRate = 44100, bool silent = false)
    {
        byte[] pcmData = silent ? [] : [0xE8, 0x03, 0x18, 0xFC];
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("RIFF"u8);
            writer.Write(36 + pcmData.Length);
            writer.Write("WAVE"u8);
            writer.Write("fmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)2);
            writer.Write(sampleRate);
            writer.Write(sampleRate * 2 * sizeof(short));
            writer.Write((short)(2 * sizeof(short)));
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(pcmData.Length);
            writer.Write(pcmData);
        }

        return stream.ToArray();
    }

    private sealed class TestPlaybackRuntimeState(string selectedSkinFolder) : IPlaybackRuntimeState
    {
        public bool AutoMode => false;

        public string SelectedSkinFolder { get; } = selectedSkinFolder;

        public event Action? SelectedSkinChanged
        {
            add { }
            remove { }
        }
    }

    private sealed class TestSkinResourceProvider : ISkinResourceProvider
    {
        private readonly Dictionary<string, byte[]> _stableResources = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, byte[]> _lazerResources = new(StringComparer.OrdinalIgnoreCase);
        private int _stableLookupCount;
        private int _lazerLookupCount;
        private int _whistleLookupCount;

        public int StableLookupCount => Volatile.Read(ref _stableLookupCount);
        public int LazerLookupCount => Volatile.Read(ref _lazerLookupCount);
        public int WhistleLookupCount => Volatile.Read(ref _whistleLookupCount);
        public IBeatmapResourceCatalog? SkinCatalog { get; set; }

        public event Action? ResourcesChanged;

        public bool TryGetSkinCatalog(string skinFolder, out IBeatmapResourceCatalog catalog)
        {
            catalog = SkinCatalog!;
            return catalog != null;
        }

        public bool TryGetLazerResource(string skinFolder, string key, out byte[] data)
        {
            if (key.EndsWith("hitwhistle", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref _whistleLookupCount);
            Interlocked.Increment(ref _lazerLookupCount);
            return _lazerResources.TryGetValue(key, out data!);
        }

        public bool TryGetStableResource(string key, out byte[] data)
        {
            if (key.EndsWith("hitwhistle", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref _whistleLookupCount);
            var found = _stableResources.TryGetValue(key, out data!);
            Interlocked.Increment(ref _stableLookupCount);
            return found;
        }

        public void SetStableResource(string key, byte[] data)
        {
            SetBuiltinResource(key, data, useLazer: false);
        }

        public void SetBuiltinResource(string key, byte[] data, bool useLazer)
        {
            var resources = useLazer ? _lazerResources : _stableResources;
            resources[key] = data;
            ResourcesChanged?.Invoke();
        }
    }
}
