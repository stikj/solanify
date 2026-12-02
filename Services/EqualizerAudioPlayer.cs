using System;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Dsp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace SpotLite.Services;

/// <summary>
/// Ultra-lightweight NAudio playback engine with:
/// - Exact MP4/M4A/MP3 seeking &amp; duration via MediaFoundationReader
/// - Real-time 5-band BiQuad Equalizer (60Hz, 230Hz, 910Hz, 3.6kHz, 12kHz)
/// - Live playback speed / varispeed (0.85x, 1.0x, 1.15x, 1.25x)
/// - Sample-accurate Gapless handoff &amp; Dual-Deck Crossfade
/// </summary>
public sealed class EqualizerAudioPlayer : IDisposable
{
    private static readonly float[] BandFreqs = { 60f, 230f, 910f, 3600f, 12000f };
    private static readonly float[] BandQs = { 0.8f, 1.0f, 1.0f, 1.0f, 0.8f };

    private readonly object _lock = new();
    private readonly object _readerIoLock = new();
    private WaveOutEvent? _output;
    private MediaFoundationReader? _reader;
    private EqSpeedSampleProvider? _dspProvider;

    private long _playSessionId;
    private long _seekSeq;
    private TimeSpan _cachedDuration = TimeSpan.Zero;
    private float _volume = 0.80f;
    private double _speed = 1.0;
    private double _crossfadeSeconds = 3.0;
    private readonly float[] _gainsDb = new float[5];
    private bool _manualStop;
    private bool _isPlaying;

    public event EventHandler? PlaybackEnded;
    public event EventHandler<string>? PlaybackFailed;
    public event EventHandler<string>? GaplessSwitched;

    public float Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0f, 1f);
            lock (_lock)
            {
                if (_dspProvider != null) _dspProvider.Volume = _volume;
            }
        }
    }

    public double SpeedRatio
    {
        get => _speed;
        set
        {
            _speed = Math.Clamp(value, 0.5, 2.0);
            lock (_lock)
            {
                if (_dspProvider != null) _dspProvider.Speed = _speed;
            }
        }
    }

    public double CrossfadeSeconds
    {
        get => _crossfadeSeconds;
        set
        {
            _crossfadeSeconds = Math.Clamp(value, 0.0, 6.0);
            lock (_lock)
            {
                if (_dspProvider != null) _dspProvider.CrossfadeSeconds = _crossfadeSeconds;
            }
        }
    }

    public bool IsPlaying => _isPlaying;

    public float LiveLevel => _isPlaying ? (_dspProvider?.LiveLevel ?? 0f) : 0f;

    public TimeSpan Duration
    {
        get
        {
            var cached = _cachedDuration;
            if (cached > TimeSpan.Zero) return cached;
            lock (_lock)
            {
                try { return _reader?.TotalTime ?? TimeSpan.Zero; }
                catch { return TimeSpan.Zero; }
            }
        }
    }

    public TimeSpan Position
    {
        get
        {
            var dsp = _dspProvider;
            if (dsp != null)
            {
                var pos = dsp.CurrentPosition;
                var dur = _cachedDuration;
                if (dur > TimeSpan.Zero && pos > dur) return dur;
                return pos < TimeSpan.Zero ? TimeSpan.Zero : pos;
            }
            return TimeSpan.Zero;
        }
        set
        {
            SeekInternal(value);
        }
    }

    public Task SeekAsync(TimeSpan target)
    {
        long mySeq = Interlocked.Increment(ref _seekSeq);
        var dsp = _dspProvider;
        var dur = _cachedDuration;
        var maxSeek = dur > TimeSpan.FromSeconds(1) ? dur - TimeSpan.FromMilliseconds(250) : dur;
        var clamped = target < TimeSpan.Zero ? TimeSpan.Zero
            : (maxSeek > TimeSpan.Zero && target > maxSeek ? maxSeek : target);
        dsp?.SetPositionSeconds(clamped.TotalSeconds);
        return Task.Run(() => SeekInternal(clamped, mySeq));
    }

    private void SeekInternal(TimeSpan value, long mySeq = -1)
    {
        if (mySeq >= 0 && Interlocked.Read(ref _seekSeq) != mySeq) return;

        MediaFoundationReader? reader;
        EqSpeedSampleProvider? dsp;
        lock (_lock)
        {
            reader = _reader;
            dsp = _dspProvider;
        }
        if (reader == null) return;

        lock (_readerIoLock)
        {
            if (mySeq >= 0 && Interlocked.Read(ref _seekSeq) != mySeq) return;
            try
            {
                dsp?.AbortCrossfade();
                var total = reader.TotalTime;
                var maxSeek = total > TimeSpan.FromSeconds(1) ? total - TimeSpan.FromMilliseconds(250) : total;
                var clamped = value < TimeSpan.Zero ? TimeSpan.Zero
                    : (maxSeek > TimeSpan.Zero && value > maxSeek ? maxSeek : value);
                reader.CurrentTime = clamped;
                dsp?.SetPositionSeconds(clamped.TotalSeconds);
                dsp?.TriggerShortFade();
            }
            catch (Exception ex)
            {
                AppLogger.Log("AudioPlayer.Seek", ex);
            }
        }
    }

    public void SetEqBands(float[] gainsDb)
    {
        if (gainsDb == null || gainsDb.Length != 5) return;
        lock (_lock)
        {
            Array.Copy(gainsDb, _gainsDb, 5);
            _dspProvider?.UpdateFilters(_gainsDb);
        }
    }

    public static float[] GetPresetBands(string preset) => preset switch
    {
        "BassBoost" => new float[] { 6.5f, 3.5f, 0f, 0.5f, 1.0f },
        "SubBass" => new float[] { 9.0f, 4.0f, -1.0f, 0f, 0.5f },
        "Vocal" => new float[] { -2.0f, 0f, 4.5f, 3.5f, 1.0f },
        "Crisp" => new float[] { 2.0f, 0f, 1.0f, 4.0f, 6.0f },
        "Night" => new float[] { -4.0f, -1.5f, 2.0f, 1.0f, -2.0f },
        _ => new float[] { 0f, 0f, 0f, 0f, 0f }
    };

    private const int CanonicalSampleRate = 44100;
    private const int CanonicalChannels = 2;

    private static bool TryCreateCanonicalSampleProvider(
        MediaFoundationReader reader,
        out ISampleProvider canonical)
    {
        canonical = null!;
        try
        {
            ISampleProvider sp = reader.ToSampleProvider();
            if (sp.WaveFormat.Channels == 1)
                sp = new MonoToStereoSampleProvider(sp);
            else if (sp.WaveFormat.Channels != CanonicalChannels)
                return false;

            if (sp.WaveFormat.SampleRate != CanonicalSampleRate)
                sp = new WdlResamplingSampleProvider(sp, CanonicalSampleRate);

            // Guard against silent 0-byte Windows MF streams (e.g. unpatched DASH)
            float[] probe = new float[128];
            int probed = sp.Read(probe, 0, probe.Length);
            if (probed <= 0) return false;

            canonical = sp;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool OpenAndPlay(Uri source, TimeSpan? startPosition = null, CancellationToken ct = default, TimeSpan? fallbackDuration = null)
    {
        long mySession = Interlocked.Increment(ref _playSessionId);
        StopAndDisposeStreamsInternal(bumpSession: false);
        if (ct.IsCancellationRequested || Interlocked.Read(ref _playSessionId) != mySession)
            return false;

        MediaFoundationReader? reader = null;
        WaveOutEvent? output = null;
        try
        {
            string uriOrPath = source.IsFile ? source.LocalPath : source.AbsoluteUri;
            reader = new MediaFoundationReader(uriOrPath);
            if (ct.IsCancellationRequested || Interlocked.Read(ref _playSessionId) != mySession)
            {
                try { reader.Dispose(); } catch { }
                return false;
            }

            TimeSpan totalDur = TimeSpan.Zero;
            try { totalDur = reader.TotalTime; } catch { }
            if (totalDur <= TimeSpan.FromSeconds(0.5) && fallbackDuration.HasValue && fallbackDuration.Value > TimeSpan.FromSeconds(0.5))
                totalDur = fallbackDuration.Value;

            if (startPosition.HasValue && startPosition.Value > TimeSpan.Zero && totalDur > TimeSpan.Zero)
            {
                try
                {
                    var clamped = startPosition.Value < totalDur - TimeSpan.FromSeconds(1)
                        ? startPosition.Value
                        : TimeSpan.Zero;
                    if (clamped > TimeSpan.Zero) reader.CurrentTime = clamped;
                }
                catch { }
            }

            if (!TryCreateCanonicalSampleProvider(reader, out var canonicalSp))
            {
                try { reader.Dispose(); } catch { }
                return false;
            }

            var initialDeck = new DeckState(reader, canonicalSp, "", totalDur);
            var dsp = new EqSpeedSampleProvider(initialDeck, BandFreqs, BandQs, _readerIoLock, OnGaplessDeckPromoted)
            {
                Volume = _volume,
                Speed = _speed,
                CrossfadeSeconds = _crossfadeSeconds
            };
            if (startPosition.HasValue && startPosition.Value > TimeSpan.Zero)
                dsp.SetPositionSeconds(startPosition.Value.TotalSeconds);
            dsp.UpdateFilters(_gainsDb);

            output = new WaveOutEvent { DesiredLatency = 75 };
            output.Init(dsp);
            output.PlaybackStopped += OnOutputStopped;

            WaveOutEvent? staleOut = null;
            MediaFoundationReader? staleReader = null;
            EqSpeedSampleProvider? staleDsp = null;
            bool aborted = false;

            lock (_lock)
            {
                if (ct.IsCancellationRequested || Interlocked.Read(ref _playSessionId) != mySession)
                {
                    aborted = true;
                }
                else
                {
                    staleOut = _output;
                    staleReader = _reader;
                    staleDsp = _dspProvider;
                    _reader = reader;
                    _dspProvider = dsp;
                    _output = output;
                    _cachedDuration = totalDur;
                    _manualStop = false;
                    _isPlaying = true;
                }
            }

            if (staleOut != null)
            {
                try
                {
                    staleOut.PlaybackStopped -= OnOutputStopped;
                    staleOut.Stop();
                    staleOut.Dispose();
                }
                catch { }
            }
            try { staleDsp?.DisposeAuxReaders(staleReader); } catch { }
            try { staleReader?.Dispose(); } catch { }

            if (aborted)
            {
                try
                {
                    output.PlaybackStopped -= OnOutputStopped;
                    output.Dispose();
                }
                catch { }
                try { reader.Dispose(); } catch { }
                return false;
            }

            output.Play();
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Log("AudioPlayer.OpenAndPlay", ex);
            try
            {
                if (output != null)
                {
                    output.PlaybackStopped -= OnOutputStopped;
                    output.Dispose();
                }
            }
            catch { }
            try { reader?.Dispose(); } catch { }
            if (Interlocked.Read(ref _playSessionId) == mySession)
                StopAndDisposeStreamsInternal(bumpSession: false);
            return false;
        }
    }

    private void OnGaplessDeckPromoted(DeckState newDeck)
    {
        lock (_lock)
        {
            _reader = newDeck.Reader;
            _cachedDuration = newDeck.Duration;
        }
        Task.Run(() => GaplessSwitched?.Invoke(this, newDeck.TrackKey));
    }

    public bool QueueGaplessNext(Uri nextSource, string trackKey, TimeSpan? fallbackDuration = null)
    {
        MediaFoundationReader? nextReader = null;
        try
        {
            string uriOrPath = nextSource.IsFile ? nextSource.LocalPath : nextSource.AbsoluteUri;
            nextReader = new MediaFoundationReader(uriOrPath);
            TimeSpan totalDur = TimeSpan.Zero;
            try { totalDur = nextReader.TotalTime; } catch { }
            if (totalDur <= TimeSpan.FromSeconds(0.5) && fallbackDuration.HasValue && fallbackDuration.Value > TimeSpan.FromSeconds(0.5))
                totalDur = fallbackDuration.Value;

            if (!TryCreateCanonicalSampleProvider(nextReader, out var nextCanonicalSp))
            {
                nextReader.Dispose();
                return false;
            }

            var nextDeck = new DeckState(nextReader, nextCanonicalSp, trackKey, totalDur);
            lock (_lock)
            {
                if (_output == null || _dspProvider == null || _output.PlaybackState != PlaybackState.Playing)
                {
                    nextReader.Dispose();
                    return false;
                }
                _dspProvider.SetGaplessNext(nextDeck);
                return true;
            }
        }
        catch
        {
            try { nextReader?.Dispose(); } catch { }
            return false;
        }
    }

    public void ClearQueuedGapless()
    {
        lock (_lock) { _dspProvider?.ClearGaplessNext(); }
    }

    public bool TryResume()
    {
        lock (_lock)
        {
            if (_output == null || _reader == null) return false;
            if (_output.PlaybackState == PlaybackState.Stopped) return false;
            try
            {
                _manualStop = false;
                _output.Play();
                _isPlaying = true;
                return true;
            }
            catch
            {
                _isPlaying = false;
                return false;
            }
        }
    }

    public void Pause()
    {
        lock (_lock)
        {
            if (_output == null) return;
            _manualStop = true;
            try { _output.Pause(); } catch { }
            _isPlaying = false;
        }
    }

    public void Stop() => StopAndDisposeStreams();

    private void OnOutputStopped(object? sender, StoppedEventArgs e)
    {
        bool raiseEnd = false;
        string? errMsg = null;
        lock (_lock)
        {
            if (sender == _output)
            {
                _isPlaying = false;
                if (!_manualStop)
                {
                    if (e.Exception != null)
                    {
                        // HTTP audio streams often drop/EOF slightly early at the end of a song.
                        // If we reached near the end, treat as a clean track completion so playlists auto-skip!
                        var dur = _cachedDuration;
                        var pos = _dspProvider?.CurrentPosition ?? TimeSpan.Zero;
                        bool nearEnd = dur > TimeSpan.FromSeconds(5) &&
                            (pos >= dur - TimeSpan.FromSeconds(8) || (pos.TotalSeconds / dur.TotalSeconds) >= 0.90);
                        if (nearEnd) raiseEnd = true;
                        else errMsg = e.Exception.Message;
                    }
                    else
                    {
                        raiseEnd = true;
                    }
                }
            }
        }
        if (errMsg != null) PlaybackFailed?.Invoke(this, errMsg);
        else if (raiseEnd) PlaybackEnded?.Invoke(this, EventArgs.Empty);
    }

    private void StopAndDisposeStreams() => StopAndDisposeStreamsInternal(bumpSession: true);

    private void StopAndDisposeStreamsInternal(bool bumpSession)
    {
        if (bumpSession)
            Interlocked.Increment(ref _playSessionId);

        WaveOutEvent? outCopy;
        MediaFoundationReader? readerCopy;
        EqSpeedSampleProvider? dspCopy;
        lock (_lock)
        {
            _manualStop = true;
            _isPlaying = false;
            outCopy = _output;
            readerCopy = _reader;
            dspCopy = _dspProvider;
            _output = null;
            _reader = null;
            _dspProvider = null;
            _cachedDuration = TimeSpan.Zero;
        }
        try
        {
            if (outCopy != null)
            {
                outCopy.PlaybackStopped -= OnOutputStopped;
                outCopy.Stop();
                outCopy.Dispose();
            }
        }
        catch { }
        try { dspCopy?.DisposeAuxReaders(readerCopy); } catch { }
        try { readerCopy?.Dispose(); } catch { }
    }

    public void Dispose() => StopAndDisposeStreams();

    private sealed record DeckState(MediaFoundationReader Reader, ISampleProvider Source, string TrackKey, TimeSpan Duration);

    private sealed class EqSpeedSampleProvider : ISampleProvider
    {
        private DeckState _activeDeck;
        private DeckState? _queuedDeck;
        private DeckState? _fadingOutDeck;

        private readonly int _channels = CanonicalChannels;
        private readonly int _sampleRate = CanonicalSampleRate;
        private readonly WaveFormat _waveFormat = WaveFormat.CreateIeeeFloatWaveFormat(CanonicalSampleRate, CanonicalChannels);
        private readonly float[] _freqs;
        private readonly float[] _qs;
        private readonly BiQuadFilter[,] _filters;
        private readonly object _filterLock = new();
        private readonly object _deckLock = new();
        private readonly object _ioLock;
        private readonly Action<DeckState> _onGaplessPromoted;

        private float[] _srcBuf = new float[4096];
        private float[] _xfadeBuf = new float[4096];
        private double _fracPos;
        private readonly int _fadeSamplesTotal;
        private int _fadeSamplesDone;
        private long _xfadeTotal;
        private long _xfadeDone;
        private long _positionTicks;
        private volatile float _liveLevel;

        public float Volume { get; set; } = 0.80f;
        public double Speed { get; set; } = 1.0;
        public double CrossfadeSeconds { get; set; } = 3.0;
        public WaveFormat WaveFormat => _waveFormat;
        public TimeSpan CurrentPosition => TimeSpan.FromTicks(Interlocked.Read(ref _positionTicks));
        public float LiveLevel => _liveLevel;

        public void SetPositionSeconds(double seconds)
        {
            long ticks = TimeSpan.FromSeconds(Math.Max(0, seconds)).Ticks;
            Interlocked.Exchange(ref _positionTicks, ticks);
        }

        public void TriggerShortFade()
        {
            int shortSamples = Math.Max(1, (int)(_sampleRate * _channels * 0.012));
            _fadeSamplesDone = Math.Max(0, _fadeSamplesTotal - shortSamples);
        }

        public EqSpeedSampleProvider(
            DeckState initialDeck,
            float[] freqs,
            float[] qs,
            object ioLock,
            Action<DeckState> onGaplessPromoted)
        {
            _activeDeck = initialDeck;
            _ioLock = ioLock;
            _onGaplessPromoted = onGaplessPromoted;
            _fadeSamplesTotal = Math.Max(1, (int)(_sampleRate * _channels * 0.14));
            _freqs = freqs;
            _qs = qs;
            _filters = new BiQuadFilter[_channels, freqs.Length];
            UpdateFilters(new float[freqs.Length]);
        }

        public void SetGaplessNext(DeckState nextDeck)
        {
            DeckState? oldQueued;
            lock (_deckLock)
            {
                oldQueued = _queuedDeck;
                _queuedDeck = nextDeck;
            }
            if (oldQueued != null && !ReferenceEquals(oldQueued.Reader, nextDeck.Reader))
                Task.Run(() => { try { oldQueued.Reader.Dispose(); } catch { } });
        }

        public void ClearGaplessNext()
        {
            DeckState? oldQueued;
            lock (_deckLock)
            {
                oldQueued = _queuedDeck;
                _queuedDeck = null;
            }
            if (oldQueued != null)
                Task.Run(() => { try { oldQueued.Reader.Dispose(); } catch { } });
        }

        public void AbortCrossfade()
        {
            DeckState? fading;
            lock (_deckLock)
            {
                fading = _fadingOutDeck;
                _fadingOutDeck = null;
            }
            if (fading != null)
                Task.Run(() => { try { fading.Reader.Dispose(); } catch { } });
        }

        public void DisposeAuxReaders(MediaFoundationReader? alreadyDisposing)
        {
            DeckState? q, f, a;
            lock (_deckLock)
            {
                q = _queuedDeck; _queuedDeck = null;
                f = _fadingOutDeck; _fadingOutDeck = null;
                a = _activeDeck;
            }
            if (q != null && !ReferenceEquals(q.Reader, alreadyDisposing)) { try { q.Reader.Dispose(); } catch { } }
            if (f != null && !ReferenceEquals(f.Reader, alreadyDisposing)) { try { f.Reader.Dispose(); } catch { } }
            if (a != null && !ReferenceEquals(a.Reader, alreadyDisposing)) { try { a.Reader.Dispose(); } catch { } }
        }

        public void UpdateFilters(float[] gainsDb)
        {
            lock (_filterLock)
            {
                for (int ch = 0; ch < _channels; ch++)
                {
                    for (int b = 0; b < _freqs.Length; b++)
                    {
                        float gain = Math.Clamp(gainsDb[b], -12f, 12f);
                        _filters[ch, b] = BiQuadFilter.PeakingEQ(_sampleRate, _freqs[b], _qs[b], gain);
                    }
                }
            }
        }

        private int ReadSourceWithGapless(float[] dst, int offset, int count, out int newTrackSamples)
        {
            DeckState curActive;
            DeckState? curFading = null;
            DeckState? xfadePromoted = null;

            double xfadeSec = CrossfadeSeconds;
            lock (_deckLock)
            {
                if (_queuedDeck != null && _fadingOutDeck == null && xfadeSec >= 0.25 &&
                    _activeDeck.Duration.TotalSeconds > xfadeSec + 4.0)
                {
                    double posSec = Interlocked.Read(ref _positionTicks) / (double)TimeSpan.TicksPerSecond;
                    double remSec = _activeDeck.Duration.TotalSeconds - posSec;
                    if (remSec <= xfadeSec)
                    {
                        _fadingOutDeck = _activeDeck;
                        _activeDeck = _queuedDeck;
                        _queuedDeck = null;
                        xfadePromoted = _activeDeck;
                        _xfadeTotal = Math.Max(1, (long)(xfadeSec * _sampleRate * _channels));
                        _xfadeDone = 0;
                        _fadeSamplesDone = _fadeSamplesTotal;
                        Interlocked.Exchange(ref _positionTicks, 0);
                    }
                }
                curActive = _activeDeck;
                curFading = _fadingOutDeck;
            }

            if (xfadePromoted != null)
            {
                var captured = xfadePromoted;
                Task.Run(() => _onGaplessPromoted(captured));
            }

            int n;
            lock (_ioLock)
            {
                try { n = curActive.Source.Read(dst, offset, count); }
                catch (Exception ex)
                {
                    AppLogger.Log("AudioPlayer.Read", ex);
                    n = 0;
                }
            }

            if (curFading != null)
            {
                if (n > 0)
                {
                    if (_xfadeBuf.Length < n) _xfadeBuf = new float[n];
                    int oldN = 0;
                    lock (_ioLock)
                    {
                        try { oldN = curFading.Source.Read(_xfadeBuf, 0, n); }
                        catch { oldN = 0; }
                    }

                    long totalX = Math.Max(1, _xfadeTotal);
                    for (int i = 0; i < n; i++)
                    {
                        float t = Math.Clamp(_xfadeDone / (float)totalX, 0f, 1f);
                        float oldGain = MathF.Cos(t * (MathF.PI * 0.5f));
                        float newGain = MathF.Sin(t * (MathF.PI * 0.5f));
                        float oldSample = i < oldN ? _xfadeBuf[i] : 0f;
                        dst[offset + i] = oldSample * oldGain + dst[offset + i] * newGain;
                        _xfadeDone++;
                    }

                    if (_xfadeDone >= totalX || oldN < n)
                    {
                        DeckState? finishedFading;
                        lock (_deckLock)
                        {
                            finishedFading = _fadingOutDeck;
                            if (ReferenceEquals(finishedFading, curFading))
                                _fadingOutDeck = null;
                            else
                                finishedFading = null;
                        }
                        if (finishedFading != null)
                            Task.Run(() => { try { finishedFading.Reader.Dispose(); } catch { } });
                    }
                }
                newTrackSamples = n;
                return n;
            }

            newTrackSamples = n;
            if (n < count)
            {
                DeckState? oldDeck = null;
                DeckState? promotedDeck = null;

                lock (_deckLock)
                {
                    if (_queuedDeck != null && ReferenceEquals(curActive, _activeDeck))
                    {
                        oldDeck = _activeDeck;
                        _activeDeck = _queuedDeck;
                        _queuedDeck = null;
                        promotedDeck = _activeDeck;
                        _fadeSamplesDone = _fadeSamplesTotal;
                        Interlocked.Exchange(ref _positionTicks, 0);
                    }
                }

                if (promotedDeck != null)
                {
                    if (oldDeck != null) Task.Run(() => { try { oldDeck.Reader.Dispose(); } catch { } });
                    var captured = promotedDeck;
                    Task.Run(() => _onGaplessPromoted(captured));

                    int rem = count - n;
                    int read2 = 0;
                    if (rem > 0)
                    {
                        lock (_ioLock)
                        {
                            try { read2 = promotedDeck.Source.Read(dst, offset + n, rem); }
                            catch { read2 = 0; }
                        }
                    }
                    n += read2;
                    newTrackSamples = read2;
                }
            }
            return n;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int outSamples;
            int posAdvanceSamples;
            double spd = Speed;

            if (Math.Abs(spd - 1.0) < 0.005)
            {
                outSamples = ReadSourceWithGapless(buffer, offset, count, out posAdvanceSamples);
            }
            else
            {
                int framesNeeded = count / _channels;
                int srcFramesNeeded = (int)Math.Ceiling(framesNeeded * spd) + 2;
                int srcSamplesNeeded = srcFramesNeeded * _channels;
                if (_srcBuf.Length < srcSamplesNeeded) _srcBuf = new float[srcSamplesNeeded];

                int read = ReadSourceWithGapless(_srcBuf, 0, srcSamplesNeeded, out int rawNewSamples);
                int readFrames = read / _channels;
                if (readFrames <= 1) return 0;

                int producedFrames = 0;
                double pos = _fracPos;
                while (producedFrames < framesNeeded)
                {
                    int idx0 = (int)pos;
                    if (idx0 + 1 >= readFrames) break;
                    float frac = (float)(pos - idx0);
                    int outBase = offset + producedFrames * _channels;
                    int s0Base = idx0 * _channels;
                    int s1Base = (idx0 + 1) * _channels;

                    for (int ch = 0; ch < _channels; ch++)
                    {
                        float a = _srcBuf[s0Base + ch];
                        float b = _srcBuf[s1Base + ch];
                        buffer[outBase + ch] = a + (b - a) * frac;
                    }
                    producedFrames++;
                    pos += spd;
                }
                _fracPos = pos - (int)pos;
                outSamples = producedFrames * _channels;
                posAdvanceSamples = read > 0 && rawNewSamples < read
                    ? (int)(outSamples * (rawNewSamples / (double)read))
                    : outSamples;
            }

            if (posAdvanceSamples > 0)
            {
                double sourceFrames = (posAdvanceSamples / (double)_channels) * spd;
                long deltaTicks = (long)((sourceFrames / _sampleRate) * TimeSpan.TicksPerSecond);
                Interlocked.Add(ref _positionTicks, deltaTicks);
            }

            float vol = Volume;
            double sumSq = 0;
            lock (_filterLock)
            {
                for (int i = 0; i < outSamples; i++)
                {
                    int ch = i % _channels;
                    float sample = buffer[offset + i];
                    for (int b = 0; b < _freqs.Length; b++)
                        sample = _filters[ch, b].Transform(sample);

                    sample *= vol;
                    if (_fadeSamplesDone < _fadeSamplesTotal)
                    {
                        float fade = (float)_fadeSamplesDone / _fadeSamplesTotal;
                        sample *= fade;
                        _fadeSamplesDone++;
                    }
                    if (sample > 0.99f) sample = 0.99f;
                    else if (sample < -0.99f) sample = -0.99f;
                    buffer[offset + i] = sample;
                    sumSq += sample * sample;
                }
            }
            if (outSamples > 0)
            {
                float rms = (float)Math.Sqrt(sumSq / outSamples);
                float norm = Math.Clamp(rms * 3.2f, 0f, 1f);
                _liveLevel = _liveLevel * 0.65f + norm * 0.35f;
            }
            return outSamples;
        }
    }
}
