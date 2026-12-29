using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using KeyAsio.Common;
using KeyAsio.Configuration;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Audio.Caching;
using KeyAsio.Core.OsuAudio.Hitsounds;
using KeyAsio.Core.OsuAudio.Hitsounds.Playback;
using KeyAsio.Core.OsuAudio.Utils;
using KeyAsio.Sync.Abstractions;
using Microsoft.Extensions.Logging;
using NAudio.Wave;
using OverlayAPI.LazerProtocol;

namespace KeyAsio.Sync.Services;

public class GameplayAudioService : IGameplayAudioCache, IDisposable
{
    private const string BeatmapCacheIdentifier = "default";
    private const string UserCacheIdentifier = "internal";

    private static readonly string[] s_skinAudioFiles = ["combobreak"];

    private OsuAudioFileCache _osuAudioFileCache = new();
    private volatile AudioMappings _mappings = new();

    private sealed class AudioMappings
    {
        public readonly ConcurrentDictionary<PlaybackEvent, CachedAudio> ByNode = new();
        public readonly ConcurrentDictionary<string, CachedAudio> ByFilename = new();
    }

    private readonly ILogger<GameplayAudioService> _logger;
    private readonly SyncSessionContext _syncSessionContext;
    private readonly AppSettings _appSettings;
    private readonly IPlaybackEngine _playbackEngine;
    private readonly AudioCacheManager _audioCacheManager;
    private readonly IPlaybackRuntimeState _runtimeState;
    private readonly ISkinResourceProvider _skinResources;
    private string? _beatmapFolder;
    private string _beatmapSampleSet = "normal";
    private string? _musicPath;
    private int _musicCacheRequested;
    private IBeatmapResourceCatalog? _beatmapResourceCatalog;
    private readonly Dictionary<(long Revision, IBeatmapResourceCatalog? Beatmap, IBeatmapResourceCatalog? Skin,
        string SkinFolder, string Descriptor), Lazy<Task<CachedAudio?>>> _nativeSampleCache = new();
    private long _nativeSampleRevision;

    private readonly AsyncSequentialWorker _cachingWorker;
    private readonly AsyncSequentialWorker _skinCachingWorker;

    public GameplayAudioService(ILogger<GameplayAudioService> logger,
        SyncSessionContext syncSessionContext,
        AppSettings appSettings,
        IPlaybackEngine playbackEngine,
        AudioCacheManager audioCacheManager,
        IPlaybackRuntimeState runtimeState,
        ISkinResourceProvider skinResources)
    {
        _logger = logger;
        _syncSessionContext = syncSessionContext;
        _appSettings = appSettings;
        _playbackEngine = playbackEngine;
        _audioCacheManager = audioCacheManager;
        _runtimeState = runtimeState;
        _skinResources = skinResources;

        _cachingWorker = new AsyncSequentialWorker(_logger, "GameplayAudioServiceWorker");
        _skinCachingWorker = new AsyncSequentialWorker(_logger, "GameplaySkinAudioServiceWorker");
        _runtimeState.SelectedSkinChanged += OnSelectedSkinChanged;
        _skinResources.ResourcesChanged += OnSkinResourcesChanged;
        _appSettings.Sync.Filters.PropertyChanged += OnFiltersChanged;
    }

    private void OnFiltersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AppSettingsSyncFilters.DisableBeatmapHitsounds)) return;

        _logger.LogInformation("Beatmap hitsound setting changed, clearing gameplay audio caches.");
        ClearCaches();
        PrecacheSkinInBackground(invalidateExisting: true);
    }

    private void OnSelectedSkinChanged()
    {
        _logger.LogInformation("Skin changed, clearing gameplay audio service caches.");
        ClearCaches();
        PrecacheSkinInBackground(invalidateExisting: true);
    }

    private void OnSkinResourcesChanged()
    {
        _logger.LogInformation("Skin resources changed, refreshing gameplay skin audio cache.");
        ClearNativeSampleCache();
        PrecacheSkinInBackground(invalidateExisting: true);
    }

    public void SetContext(string? beatmapFolder, string? audioFilename,
        IBeatmapResourceCatalog? beatmapResourceCatalog = null, string? beatmapSampleSet = null)
    {
        lock (_nativeSampleCache)
        {
            _beatmapFolder = beatmapFolder;
            _beatmapSampleSet = beatmapSampleSet?.ToLowerInvariant() switch
            {
                "soft" => "soft",
                "drum" => "drum",
                _ => "normal"
            };
            _musicPath = ResolveMusicPath(beatmapFolder, audioFilename, beatmapResourceCatalog);
            Volatile.Write(ref _musicCacheRequested, 0);
            _beatmapResourceCatalog = beatmapResourceCatalog;
            ClearNativeSampleCache();
        }
    }

    public void ClearCaches()
    {
        lock (_nativeSampleCache)
        {
            _osuAudioFileCache = new OsuAudioFileCache();
            _audioCacheManager.ClearAll();
            Volatile.Write(ref _musicCacheRequested, 0);
            // A worker may still be decoding for the previous device. Its results stay in its own maps.
            _mappings = new AudioMappings();
            ClearNativeSampleCache();
        }
    }

    private void ClearNativeSampleCache()
    {
        lock (_nativeSampleCache)
        {
            _nativeSampleRevision++;
            _nativeSampleCache.Clear();
        }
    }

    internal (IBeatmapResourceCatalog? Catalog, long Revision) NativeSampleContext
    {
        get
        {
            lock (_nativeSampleCache)
                return (_beatmapResourceCatalog, _nativeSampleRevision);
        }
    }

    public Task<CachedAudio?> ResolveNativeSampleAsync(LazerSampleDescriptor sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        if (_playbackEngine.CurrentDevice == null) return Task.FromResult<CachedAudio?>(null);

        // Snapshot logical names, never retain the per-event descriptor or playback nodes.
        Lazy<Task<CachedAudio?>> pending;
        lock (_nativeSampleCache)
        {
            var beatmap = _beatmapResourceCatalog;
            var skinFolder = _runtimeState.SelectedSkinFolder;
            _skinResources.TryGetSkinCatalog(skinFolder, out var skin);
            var useBeatmap = sample.UseBeatmapSamples && !_appSettings.Sync.Filters.DisableBeatmapHitsounds;
            var sampleSet = sample.IsHitsound && sample.UseBeatmapSamples && !useBeatmap ? _beatmapSampleSet : null;
            var names = GetNativeLookupNames(sample.LookupNames, sampleSet).ToArray();
            if (names.Length == 0) return Task.FromResult<CachedAudio?>(null);
            var format = _playbackEngine.EngineWaveFormat;
            var descriptor = $"{sample.Volume}:{sample.IsHitsound}:{useBeatmap}:{format}:" + string.Join('\0', names);
            var key = (_nativeSampleRevision, beatmap, skin, skinFolder, descriptor);
            if (!_nativeSampleCache.TryGetValue(key, out pending!))
            {
                // Bounded to the current context; Lazy also coalesces simultaneous requests.
                if (_nativeSampleCache.Count >= 256) _nativeSampleCache.Clear();
                pending = new Lazy<Task<CachedAudio?>>(() => ResolveNativeSampleCoreAsync(
                    names, useBeatmap ? beatmap : null, skin, skinFolder, format));
                _nativeSampleCache.Add(key, pending);
            }
        }

        // Context may change while loading; the caller must session-check before playing.
        return pending.Value;
    }

    private static IEnumerable<string> GetNativeLookupNames(IEnumerable<string>? lookupNames, string? sampleSet = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var supplied in lookupNames ?? [])
        {
            if (string.IsNullOrWhiteSpace(supplied)) continue;
            var name = supplied.Replace('\\', '/');
            if (Path.IsPathRooted(name) || name.StartsWith('/') || name.Any(char.IsControl) ||
                name.IndexOfAny([':', '*', '?', '"', '<', '>', '|']) >= 0 ||
                name.Split('/').Any(segment => segment is ".." or "." or "" ||
                    segment.EndsWith('.') || segment.EndsWith(' '))) continue;
            if (sampleSet != null) name = ReplaceNativeSampleSet(name, sampleSet);
            if (seen.Add(name)) yield return name;
            if (name.StartsWith("Gameplay/", StringComparison.OrdinalIgnoreCase))
            {
                var legacyName = name[(name.LastIndexOf('/') + 1)..];
                if (seen.Add(legacyName)) yield return legacyName;
            }
        }
    }

    private static string ReplaceNativeSampleSet(string name, string sampleSet)
    {
        var leafStart = name.LastIndexOf('/') + 1;
        var filename = Path.GetFileNameWithoutExtension(name[leafStart..]);
        var taikoPrefix = filename.StartsWith("taiko-", StringComparison.OrdinalIgnoreCase) ? "taiko-" : "";
        var bankStart = taikoPrefix.Length;
        var separator = filename.IndexOf('-', bankStart);
        if (separator < 0) return name;
        var bank = filename[bankStart..separator];
        if (!bank.Equals("normal", StringComparison.OrdinalIgnoreCase) &&
            !bank.Equals("soft", StringComparison.OrdinalIgnoreCase) &&
            !bank.Equals("drum", StringComparison.OrdinalIgnoreCase)) return name;

        var sound = filename[(separator + 1)..].TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9')
            .ToLowerInvariant();
        if (sound is not ("hitnormal" or "hitwhistle" or "hitfinish" or "hitclap" or
            "slidertick" or "sliderslide" or "sliderwhistle")) return name;

        // Match filtered timeline events: map bank overrides and indices must not select skin sounds.
        return name[..leafStart] + taikoPrefix + sampleSet + "-" + sound;
    }

    private async Task<CachedAudio?> ResolveNativeSampleCoreAsync(string[] names,
        IBeatmapResourceCatalog? beatmap, IBeatmapResourceCatalog? skin, string skinFolder, WaveFormat format)
    {
        // Finish each resource layer before advancing to the next layer.
        foreach (var name in names)
        {
            if (beatmap?.TryResolveAudio(name, out var resource) == true && File.Exists(resource.Path))
            {
                var (resolved, audio) = await TryLoadNativeAudioFileAsync(resource.Path, BeatmapCacheIdentifier, format);
                if (resolved) return audio;
            }
        }

        foreach (var name in names)
        {
            if (skin?.TryResolveAudio(name, out var resource) == true && File.Exists(resource.Path))
            {
                var (resolved, audio) = await TryLoadNativeAudioFileAsync(resource.Path, UserCacheIdentifier, format);
                if (resolved) return audio;
            }

            // Virtual skin keys are not directories. Only safe names reach local file lookup.
            if (!Path.IsPathRooted(skinFolder)) continue;
            var filenames = Path.HasExtension(name) ? new[] { name } :
                OsuAudioFileCache.SupportExtensionsInPriorityOrder.Select(extension => name + extension);
            foreach (var filename in filenames)
            {
                var path = Path.Combine(skinFolder, filename);
                if (!File.Exists(path)) continue;
                var (resolved, audio) = await TryLoadNativeAudioFileAsync(path, UserCacheIdentifier, format);
                if (resolved) return audio;
            }
        }

        var lazerSkinFolder = skinFolder.StartsWith("{lazer-", StringComparison.OrdinalIgnoreCase)
            ? skinFolder
            : "{lazer-classic}";
        foreach (var name in names)
        {
            if (_skinResources.TryGetLazerResource(lazerSkinFolder, name, out var lazerBytes))
            {
                using var stream = new MemoryStream(lazerBytes);
                var (resolved, audio) = await TryLoadNativeAudioAsync(
                    $"lazer://{lazerSkinFolder}/{name}", stream, UserCacheIdentifier, format);
                if (resolved) return audio;
            }

            if (_skinResources.TryGetStableResource(name, out var stableBytes))
            {
                using var stream = new MemoryStream(stableBytes);
                var (resolved, audio) = await TryLoadNativeAudioAsync(
                    $"internal://{name}", stream, UserCacheIdentifier, format);
                if (resolved) return audio;
            }
        }

        return null;
    }

    private async Task<(bool Resolved, CachedAudio? Audio)> TryLoadNativeAudioFileAsync(
        string path, string category, WaveFormat format)
    {
        await using var stream = File.OpenRead(path);
        return await TryLoadNativeAudioAsync(path, stream, category, format);
    }

    private async Task<(bool Resolved, CachedAudio? Audio)> TryLoadNativeAudioAsync(
        string key, Stream stream, string category, WaveFormat format)
    {
        // Empty files are intentional skin mutes. A resolved mute must stop all fallback.
        if (stream.Length == 0) return (true, null);

        // Do not cache a failed decode as silence: later requests must still try fallback sounds.
        var result = await _audioCacheManager.TryGetOrCreateAsync(key, stream, format, category);
        if (result is { Status: CacheGetStatus.Hit, CachedAudio.Length: 0 })
        {
            // Timeline precaching can leave an empty placeholder after a decode failure.
            // Resolve the source under a separate alias; decoded PCM remains shared by content.
            stream.Position = 0;
            result = await _audioCacheManager.TryGetOrCreateAsync($"native://{key}", stream, format, category);
        }

        if (result.Status == CacheGetStatus.Failed)
        {
            _logger.LogWarning("Failed to decode native sample: {Key}", key);
            return (false, null);
        }

        return result.CachedAudio is { IsDisposingOrDisposed: false } audio
            ? (true, audio.Length > 0 ? audio : null)
            : (false, null);
    }

    public bool TryGetAudioByNode(PlaybackEvent node, [NotNullWhen(true)] out CachedAudio? cachedAudio)
    {
        return _mappings.ByNode.TryGetValue(node, out cachedAudio);
    }

    public bool TryGetCachedAudio(string filenameWithoutExt, out CachedAudio? cachedAudio)
    {
        return _mappings.ByFilename.TryGetValue(filenameWithoutExt, out cachedAudio);
    }

    internal static string? ResolveMusicPath(string? folder, string? filename, IBeatmapResourceCatalog? catalog)
    {
        if (string.IsNullOrWhiteSpace(filename)) return null;
        if (catalog?.TryResolveAudio(filename, out var mapped) == true) return mapped.Path;
        return string.IsNullOrWhiteSpace(folder) ? null : Path.Combine(folder, filename);
    }

    internal CachedAudio? GetCachedMusic()
    {
        if (_musicPath is not { } path) return null;
        if (_audioCacheManager.TryGet(path, _playbackEngine.EngineWaveFormat, out var cached)) return cached;

        // A device or skin change invalidates cached PCM while the session can still be active.
        PrecacheMusicInBackground();
        return null;
    }

    public void PrecacheMusicAndSkinInBackground()
    {
        if (_beatmapFolder == null)
        {
            _logger.LogWarning("Beatmap folder is null, stop adding cache.");
            return;
        }

        if (_playbackEngine.CurrentDevice == null)
        {
            _logger.LogWarning("AudioEngine is null, stop adding cache.");
            return;
        }

        PrecacheSkinInBackground(invalidateExisting: false);
        if (_appSettings.Sync.EnableMixSync) PrecacheMusicInBackground();
    }

    private void PrecacheMusicInBackground()
    {
        if (_musicPath is not { } musicPath || _playbackEngine.CurrentDevice == null ||
            Interlocked.Exchange(ref _musicCacheRequested, 1) != 0) return;

        var waveFormat = _playbackEngine.EngineWaveFormat;
        _cachingWorker.Enqueue(async token =>
        {
            if (token.IsCancellationRequested) return;
            var (_, status) = await _audioCacheManager.GetOrCreateOrEmptyFromFileAsync(musicPath, waveFormat);
            if (status == CacheGetStatus.Failed)
                _logger.LogWarning("Caching music failed for {Path}", musicPath);
            else
                _logger.LogDebug("Music cache {Status} for {Path}", status, musicPath);
        });
    }

    private void PrecacheSkinInBackground(bool invalidateExisting)
    {
        if (_beatmapFolder == null || _playbackEngine.CurrentDevice == null)
        {
            return;
        }

        var folder = _beatmapFolder;
        var skinFolder = _runtimeState.SelectedSkinFolder;
        var mappings = _mappings;
        var waveFormat = _playbackEngine.EngineWaveFormat;

        _skinCachingWorker.Enqueue(async token =>
        {
            try
            {
                foreach (var skinAudioFile in s_skinAudioFiles)
                {
                    if (token.IsCancellationRequested || mappings != _mappings) break;

                    if (invalidateExisting)
                    {
                        mappings.ByFilename.TryRemove(skinAudioFile, out _);
                    }

                    await AddSkinCacheAsync(mappings, skinAudioFile, folder, skinFolder, waveFormat);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An error occurred during skin caching.");
            }
        });
    }

    public void PrecacheHitsoundsRangeInBackground(
        int startTime,
        int endTime,
        IEnumerable<PlaybackEvent> playableNodes,
        [CallerArgumentExpression("playableNodes")]
        string? expression = null)
    {
        if (_beatmapFolder == null)
        {
            _logger.LogWarning("Beatmap folder is null, stop adding cache.");
            return;
        }

        if (_playbackEngine.CurrentDevice == null)
        {
            _logger.LogWarning("AudioEngine is null, stop adding cache.");
            return;
        }

        if (playableNodes is System.Collections.IList { Count: 0 })
        {
            _logger.LogWarning($"{expression} has no hitsounds, stop adding cache.");
            return;
        }

        var folder = _beatmapFolder;
        var mappings = _mappings;
        var waveFormat = _playbackEngine.EngineWaveFormat;
        var skinFolder = _runtimeState.SelectedSkinFolder;

        _cachingWorker.Enqueue(async token =>
        {
            using var _ = DebugUtils.CreateTimer($"CacheAudio {startTime}~{endTime}", _logger);
            var nodesToCache = playableNodes.Where(k => k.Offset >= startTime && k.Offset < endTime).ToList();

            try
            {
                foreach (var node in nodesToCache)
                {
                    if (token.IsCancellationRequested || mappings != _mappings) break;
                    await AddHitsoundCacheAsync(mappings, node, folder, skinFolder, waveFormat);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An error occurred during hitsound caching.");
            }
        });
    }

    public Task<CachedAudio?> AddSkinCacheAsync(string filenameWithoutExt, string beatmapFolder,
        string skinFolder, WaveFormat waveFormat) =>
        AddSkinCacheAsync(_mappings, filenameWithoutExt, beatmapFolder, skinFolder, waveFormat);

    private async Task<CachedAudio?> AddSkinCacheAsync(
        AudioMappings mappings,
        string filenameWithoutExt,
        string beatmapFolder,
        string skinFolder,
        WaveFormat waveFormat)
    {
        if (mappings.ByFilename.TryGetValue(filenameWithoutExt, out var value)) return value;

        string category;
        var filename = _osuAudioFileCache.GetFileUntilFind(beatmapFolder, filenameWithoutExt, out var resourceOwner);

        CachedAudio? result;
        var useBeatmap = !_appSettings.Sync.Filters.DisableBeatmapHitsounds;
        if (useBeatmap && TryResolveBeatmapAudioPath(beatmapFolder, filenameWithoutExt, out var beatmapPath))
        {
            category = BeatmapCacheIdentifier;
            result = await LoadAndCacheAudioAsync(beatmapPath, category, waveFormat);
        }
        else if (!useBeatmap || resourceOwner == ResourceOwner.UserSkin)
        {
            category = UserCacheIdentifier;
            result = await ResolveAndLoadSkinAudioAsync(
                filenameWithoutExt,
                skinFolder,
                category,
                waveFormat,
                createEmptyWhenMissing: false);
        }
        else
        {
            category = BeatmapCacheIdentifier;
            var path = ResolveBeatmapFilePath(beatmapFolder, filename);
            result = await LoadAndCacheAudioAsync(path, category, waveFormat);
        }

        if (result != null)
        {
            mappings.ByFilename.TryAdd(filenameWithoutExt, result);
        }

        return result;
    }

    public Task AddHitsoundCacheAsync(PlaybackEvent playbackEvent, string beatmapFolder, string skinFolder,
        WaveFormat waveFormat) =>
        AddHitsoundCacheAsync(_mappings, playbackEvent, beatmapFolder, skinFolder, waveFormat);

    private async Task AddHitsoundCacheAsync(
        AudioMappings mappings,
        PlaybackEvent playbackEvent,
        string beatmapFolder,
        string skinFolder,
        WaveFormat waveFormat)
    {
        if (!_syncSessionContext.IsStarted)
        {
            _logger.LogWarning("Isn't started, stop adding cache.");
            return;
        }

        if (playbackEvent.Filename == null)
        {
            if (playbackEvent is SampleEvent)
            {
                _logger.LogWarning("Filename is null, add null cache.");
            }

            var cacheResult = await _audioCacheManager.GetOrCreateEmptyAsync("null", waveFormat);
            mappings.ByNode.TryAdd(playbackEvent, cacheResult.CachedAudio!);
            return;
        }

        string category;
        CachedAudio result;

        if (playbackEvent.ResourceOwner == ResourceOwner.UserSkin)
        {
            category = UserCacheIdentifier;
            result = (await ResolveAndLoadSkinAudioAsync(
                playbackEvent.Filename,
                skinFolder,
                category,
                waveFormat,
                createEmptyWhenMissing: true))!;
        }
        else
        {
            category = BeatmapCacheIdentifier;
            var path = ResolveBeatmapFilePath(beatmapFolder, playbackEvent.Filename);
            result = await LoadAndCacheAudioAsync(path, category, waveFormat);
        }

        mappings.ByNode.TryAdd(playbackEvent, result);
        mappings.ByFilename.TryAdd(playbackEvent.Filename, result);
    }

    private string ResolveBeatmapFilePath(string beatmapFolder, string filename)
    {
        if (_beatmapResourceCatalog?.TryResolve(filename, out var mappedFile) == true)
        {
            return mappedFile.Path;
        }

        return Path.Combine(beatmapFolder, filename);
    }

    private bool TryResolveBeatmapAudioPath(string beatmapFolder, string filenameWithoutExt, out string path)
    {
        if (_beatmapResourceCatalog?.TryResolveAudio(filenameWithoutExt, out var mappedFile) == true)
        {
            path = mappedFile.Path;
            return true;
        }

        var filename = _osuAudioFileCache.GetFileUntilFind(beatmapFolder, filenameWithoutExt, out var resourceOwner);
        if (resourceOwner == ResourceOwner.Beatmap)
        {
            path = ResolveBeatmapFilePath(beatmapFolder, filename);
            return true;
        }

        path = string.Empty;
        return false;
    }

    private async Task<CachedAudio?> ResolveAndLoadSkinAudioAsync(
        string filenameKey,
        string skinFolder,
        string category,
        WaveFormat waveFormat,
        bool createEmptyWhenMissing)
    {
        var filename = _osuAudioFileCache.GetFileUntilFind(skinFolder, filenameKey, out var resourceOwner);
        if (resourceOwner == ResourceOwner.Beatmap) // Here means file exists in skin folder
        {
            var path = Path.Combine(skinFolder, filename);
            return await LoadAndCacheAudioAsync(path, category, waveFormat);
        }

        if (skinFolder == "{internal}")
        {
            var dynamicKey = $"internal://dynamic/{filenameKey}";
            return _audioCacheManager.CreateDynamic(dynamicKey, waveFormat);
        }

        // Lazer user skins: resolve via the skin's resource catalog (file-to-path mappings
        // received from the lazer IPC). The skinFolder is a virtual key, not a real directory.
        if (_skinResources.TryGetSkinCatalog(skinFolder, out var skinCatalog) &&
            skinCatalog.TryResolveAudio(filenameKey, out var skinResource))
        {
            return await LoadAndCacheAudioAsync(skinResource.Path, category, waveFormat);
        }

        // Lazer built-in skins: use per-skin extracted resources with classic → triangles fallback.
        // For custom lazer skins that didn't have the sample, fall back to classic sounds.
        var lazerSkinFolder = skinFolder.StartsWith("{lazer-", StringComparison.OrdinalIgnoreCase)
            ? skinFolder
            : "{lazer-classic}";
        if (_skinResources.TryGetLazerResource(lazerSkinFolder, filenameKey, out var lazerBytes))
        {
            var key = $"lazer://{lazerSkinFolder}/{filenameKey}";
            using var stream = new MemoryStream(lazerBytes);
            return await LoadAndCacheAudioFromStreamAsync(key, stream, category, waveFormat);
        }

        // Stable fallback (osu!gameplay.dll resources)
        if (_skinResources.TryGetStableResource(filenameKey, out var bytes))
        {
            var key = $"internal://{filenameKey}";
            using var stream = new MemoryStream(bytes);
            return await LoadAndCacheAudioFromStreamAsync(key, stream, category, waveFormat);
        }

        _logger.LogWarning("Skin audio not found in skin or resources: {FilenameKey}", filenameKey);
        if (!createEmptyWhenMissing)
        {
            return null;
        }

        var empty = await _audioCacheManager.GetOrCreateEmptyAsync(filenameKey, waveFormat, category);
        return empty.CachedAudio!;
    }

    private async Task<CachedAudio> LoadAndCacheAudioFromStreamAsync(string key, Stream stream, string category,
        WaveFormat waveFormat)
    {
        var (result, status) = await _audioCacheManager.GetOrCreateOrEmptyAsync(key, stream, waveFormat, category);
        if (status == CacheGetStatus.Failed)
        {
            _logger.LogWarning("Caching effect failed: {Key}", key);
        }
        else if (status == CacheGetStatus.Hit)
        {
            _logger.LogTrace("Got effect cache: {Key}", key);
        }
        else if (status == CacheGetStatus.Created)
        {
            _logger.LogDebug("Cached effect: {Key}", key);
        }

        return result!;
    }

    private async Task<CachedAudio> LoadAndCacheAudioAsync(string path, string category, WaveFormat waveFormat)
    {
        var (result, status) = await _audioCacheManager.GetOrCreateOrEmptyFromFileAsync(path, waveFormat, category);
        if (status == CacheGetStatus.Failed)
        {
            var file = (File.Exists(path) ? path : "FileNotFound");
            _logger.LogWarning("Caching effect failed: {File}", file);
        }
        else if (status == CacheGetStatus.Hit)
        {
            _logger.LogTrace("Got effect cache: {Path}", path);
        }
        else if (status == CacheGetStatus.Created)
        {
            _logger.LogDebug("Cached effect: {Path}", path);
        }

        return result!;
    }

    public void Dispose()
    {
        ClearNativeSampleCache();
        _runtimeState.SelectedSkinChanged -= OnSelectedSkinChanged;
        _skinResources.ResourcesChanged -= OnSkinResourcesChanged;
        _appSettings.Sync.Filters.PropertyChanged -= OnFiltersChanged;
        _cachingWorker.Dispose();
        _skinCachingWorker.Dispose();
    }
}
