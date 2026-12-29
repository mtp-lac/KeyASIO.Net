using System.Threading.Channels;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Core.Audio;
using KeyAsio.Core.OsuAudio.Hitsounds;
using KeyAsio.Sync.Models;
using KeyAsio.Sync.Sources;
using Microsoft.Extensions.Logging;
using OverlayAPI.LazerProtocol;

namespace KeyAsio.Sync.Services;

public sealed class NativeSamplePlaybackService : IDisposable
{
    private readonly LazerIpcBridge _bridge;
    private readonly SyncSessionContext _context;
    private readonly GameplayAudioService _audio;
    private readonly SfxPlaybackService _playback;
    private readonly IPlaybackEngine _engine;
    private readonly AppSettings _settings;
    private readonly ILogger<NativeSamplePlaybackService> _logger;
    private readonly TimeProvider _clock;
    private readonly Channel<PendingSamples> _queue = Channel.CreateBounded<PendingSamples>(256);
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly Task _worker;
    private Guid _session;
    private long _sequence = -1;
    private long _generation;
    private int _processId;
    private bool _connected;
    private bool _active;
    private string _beatmap = string.Empty;

    public NativeSamplePlaybackService(LazerIpcBridge bridge, SyncSessionContext context,
        GameplayAudioService audio, SfxPlaybackService playback, IPlaybackEngine engine,
        AppSettings settings, ILogger<NativeSamplePlaybackService> logger, TimeProvider? clock = null)
    {
        _bridge = bridge;
        _context = context;
        _audio = audio;
        _playback = playback;
        _engine = engine;
        _settings = settings;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _bridge.SamplesReceived += OnSamples;
        _bridge.ChannelConnectionChanged += OnConnectionChanged;
        _worker = Task.Run(ProcessAsync);
    }

    // Once a producer is recognised, a lost sample pipe stays silent instead of falling back
    // to speculative hitsounds for the same lazer process.
    public bool IsEnabled
    {
        get
        {
            lock (_gate)
                return _context.ClientType == GameClientType.Lazer &&
                       _processId > 0 && _context.ProcessId == _processId;
        }
    }

    private void OnConnectionChanged(LazerIpcChannel channel, bool oldValue, bool newValue)
    {
        if (channel != LazerIpcChannel.Samples || newValue) return;
        lock (_gate)
        {
            _connected = false;
            _active = false;
            _generation++;
        }
    }

    private void OnSamples(LazerSampleFrame frame)
    {
        lock (_gate)
        {
            if (frame.Version != LazerSampleProtocol.Version ||
                _context.ClientType != GameClientType.Lazer || _context.ProcessId != frame.ProcessId)
                return;
            if (_processId == frame.ProcessId && frame.Sequence <= _sequence) return;
            if (_session != frame.SessionId || _processId != frame.ProcessId)
            {
                _generation++;
                _session = frame.SessionId;
                _logger.LogInformation("Native lazer sample session {Session} (PID {ProcessId}).",
                    frame.SessionId, frame.ProcessId);
            }

            _sequence = frame.Sequence;
            if (_active != frame.Active || _beatmap != frame.BeatmapFilename)
                _generation++;
            _processId = frame.ProcessId;
            _connected = true;
            _active = frame.Active;
            _beatmap = frame.BeatmapFilename;

            if (!frame.Active || frame.Samples.Length == 0 || !CanPlay()) return;
            var catalogRevision = _context.BeatmapResourceCatalogRevision;
            var catalog = _context.BeatmapResourceCatalog;
            var audioContext = _audio.NativeSampleContext;
            if (catalog == null || !ReferenceEquals(catalog, audioContext.Catalog)) return;
            if (!_queue.Writer.TryWrite(new PendingSamples(frame, _generation, catalog, catalogRevision,
                    audioContext.Revision, _clock.GetTimestamp())))
            {
                // Invalidate queued and in-flight loads; do not play a delayed burst after overflow.
                _generation++;
                _logger.LogWarning("Native sample queue overflow; dropping pending sounds.");
            }
        }
    }

    private bool CanPlay()
        => _connected && _active && _settings.Sync.EnableSync && _context.IsStarted &&
           _engine.CurrentDevice != null && _context.ClientType == GameClientType.Lazer &&
           _context.ProcessId == _processId && _context.OsuStatus == OsuMemoryStatus.Playing &&
           string.Equals(_context.Beatmap.Filename, _beatmap, StringComparison.OrdinalIgnoreCase);

    private async Task ProcessAsync()
    {
        try
        {
            await foreach (var pending in _queue.Reader.ReadAllAsync(_cts.Token))
            {
                try
                {
                    foreach (var sample in pending.Frame.Samples)
                    {
                        lock (_gate)
                        {
                            if (!IsCurrent(pending)) break;
                        }
                        if (ShouldSuppressSample(sample)) continue;

                        var audio = await _audio.ResolveNativeSampleAsync(sample);
                        lock (_gate)
                        {
                            if (!IsCurrent(pending)) break;
                            // Settings can change while an uncached sample is loading.
                            if (audio != null && !ShouldSuppressSample(sample))
                                _playback.PlayEffectsAudio(audio, sample.Volume / 100f, 0);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to resolve native lazer samples.");
                }
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
        }
    }

    private bool IsCurrent(PendingSamples pending)
    {
        var audioContext = _audio.NativeSampleContext;
        return pending.Generation == _generation && CanPlay() &&
               pending.CatalogRevision == _context.BeatmapResourceCatalogRevision &&
               ReferenceEquals(pending.Catalog, _context.BeatmapResourceCatalog) &&
               ReferenceEquals(pending.Catalog, audioContext.Catalog) &&
               pending.AudioRevision == audioContext.Revision &&
               _clock.GetElapsedTime(pending.ReceivedAt).TotalMilliseconds < 250 &&
               Math.Abs(_context.PlayTime - pending.Frame.PlayTime) < 1000;
    }

    private bool ShouldSuppressSample(LazerSampleDescriptor sample)
    {
        if (!_settings.Sync.Filters.DisableSliderTicksAndSlides || !sample.IsHitsound) return false;

        var names = sample.LookupNames;
        // FileHitSampleInfo can prepend an arbitrary filename to the semantic Gameplay names.
        var hasGameplayNames = names.Any(name => name.StartsWith("Gameplay/", StringComparison.OrdinalIgnoreCase) ||
                                                name.StartsWith("Gameplay\\", StringComparison.OrdinalIgnoreCase));
        foreach (var supplied in names)
        {
            var name = supplied.Replace('\\', '/');
            if (hasGameplayNames && !name.StartsWith("Gameplay/", StringComparison.OrdinalIgnoreCase)) continue;
            var filename = Path.GetFileNameWithoutExtension(name);
            var kind = filename.AsSpan(filename.LastIndexOf('-') + 1);
            while (!kind.IsEmpty && char.IsAsciiDigit(kind[^1])) kind = kind[..^1];
            if (kind.Equals("slidertick", StringComparison.OrdinalIgnoreCase) ||
                kind.Equals("sliderslide", StringComparison.OrdinalIgnoreCase) ||
                kind.Equals("sliderwhistle", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public void Dispose()
    {
        _bridge.SamplesReceived -= OnSamples;
        _bridge.ChannelConnectionChanged -= OnConnectionChanged;
        lock (_gate)
        {
            _connected = false;
            _generation++;
        }
        _queue.Writer.TryComplete();
        _cts.Cancel();
        _worker.GetAwaiter().GetResult();
        _cts.Dispose();
    }

    private sealed record PendingSamples(LazerSampleFrame Frame, long Generation,
        IBeatmapResourceCatalog Catalog, long CatalogRevision, long AudioRevision, long ReceivedAt);
}
