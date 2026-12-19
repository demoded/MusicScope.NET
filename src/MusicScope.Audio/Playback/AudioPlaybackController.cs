using System;
using System.Threading;
using System.Threading.Tasks;

namespace MusicScope.Audio.Playback;

public enum AudioPlaybackState
{
    Stopped,
    Playing,
    Paused
}

public readonly record struct PlaybackSamplesArgs(
    ReadOnlyMemory<float> InterleavedSamples,
    int ChannelCount,
    double SampleRate,
    double ProgressFraction,
    TimeSpan Position);

/// <summary>
/// Coordinates streaming audio decoding (PCM via FFmpeg or DSD via native FIR decimation),
/// real-time cross-platform playback, and audio-clock-synchronized analysis delivery.
/// Volume and DSD headroom attenuation are applied only to audio sent to speakers, never to
/// the samples delivered to the measurement engine.
/// </summary>
public sealed class AudioPlaybackController : IDisposable
{
    /// <summary>
    /// Original XiVero MusicScope DSD playback headroom: 10^(-0.15) ≈ -3.0 dB.
    /// Prevents clipping on hot SACD/DSD recordings during DAC output while keeping
    /// all measured values at true Scarlet Book level.
    /// </summary>
    public const float DsdPlaybackHeadroom = 0.707945784f; // MathF.Pow(10f, -0.15f)

    private readonly IAudioDecoder _decoder;
    private readonly IAudioOutput _output;
    private readonly object _stateLock = new();

    private CancellationTokenSource? _sessionCts;
    private Task? _decoderTask;
    private Task? _analysisTask;
    private AudioRingBuffer? _playbackBuffer;
    private AudioRingBuffer? _analysisBuffer;
    private AudioFileInfo? _currentInfo;

    private float _volume = 1.0f;
    private bool _isDsd;
    private int _sampleRate;
    private int _channelCount;
    private long _totalFrames;
    private long _analyzedFrames;
    private int _allFramesSubmitted;
    private int _outputStarted;
    private int _finishSignaled;
    private AudioPlaybackState _state = AudioPlaybackState.Stopped;
    private bool _disposed;

    public AudioPlaybackState State
    {
        get
        {
            lock (_stateLock) return _state;
        }
    }

    public float Volume
    {
        get => Volatile.Read(ref _volume);
        set => Volatile.Write(ref _volume, Math.Clamp(value, 0.0f, 1.0f));
    }

    public TimeSpan Position
    {
        get
        {
            int sr = Volatile.Read(ref _sampleRate);
            long frames = Interlocked.Read(ref _analyzedFrames);
            return sr > 0 ? TimeSpan.FromSeconds((double)frames / sr) : TimeSpan.Zero;
        }
    }

    public TimeSpan Duration => _currentInfo?.Duration ?? TimeSpan.Zero;

    public event Action<AudioPlaybackState>? StateChanged;
    public event Action<PlaybackSamplesArgs>? SamplesPlayed;
    /// <summary>
    /// Fired once when playback ends. Argument is <c>true</c> if the entire track played to completion,
    /// or <c>false</c> if stopped early by the user.
    /// </summary>
    public event Action<bool>? PlaybackFinished;
    public event Action<Exception>? ErrorOccurred;

    public AudioPlaybackController(IAudioDecoder decoder, IAudioOutput? output = null)
    {
        _decoder = decoder ?? throw new ArgumentNullException(nameof(decoder));
        _output = output ?? new MiniAudioOutput();
    }

    public async Task StartAsync(AudioFileInfo info, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(info);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await StopAsync().ConfigureAwait(false);

        int sampleRate = (int)Math.Round(info.SampleRate);
        int channelCount = Math.Max(1, info.ChannelCount);
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(info), "Audio file sample rate must be positive.");

        // 0.5 s bounded buffer keeps memory modest even at 352.8 kHz DSD output rates
        int capacityFrames = Math.Max(16384, sampleRate / 2);
        var playbackBuffer = new AudioRingBuffer(capacityFrames, channelCount);
        var analysisBuffer = new AudioRingBuffer(capacityFrames, channelCount);

        var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = sessionCts.Token;

        lock (_stateLock)
        {
            _currentInfo = info;
            _sessionCts = sessionCts;
            _playbackBuffer = playbackBuffer;
            _analysisBuffer = analysisBuffer;
            _isDsd = info.IsDsd;
            _sampleRate = sampleRate;
            _channelCount = channelCount;
            _totalFrames = info.TotalFrames;
            Interlocked.Exchange(ref _analyzedFrames, 0);
            Volatile.Write(ref _allFramesSubmitted, 0);
            Volatile.Write(ref _outputStarted, 0);
            Volatile.Write(ref _finishSignaled, 0);
            _state = AudioPlaybackState.Playing;
        }

        StateChanged?.Invoke(AudioPlaybackState.Playing);

        int prebufferFrames = Math.Min(capacityFrames / 2, Math.Max(4096, sampleRate / 10));

        _decoderTask = Task.Run(async () =>
        {
            try
            {
                await _decoder.DecodeAsync(info, async (chunk, _, _, _) =>
                {
                    int offset = 0;
                    int total = chunk.Length;
                    while (offset < total)
                    {
                        token.ThrowIfCancellationRequested();

                        int writtenFrames = playbackBuffer.WriteFrames(chunk.Span.Slice(offset));
                        if (writtenFrames > 0)
                        {
                            offset += writtenFrames * channelCount;

                            if (Volatile.Read(ref _outputStarted) == 0 &&
                                playbackBuffer.AvailableFrames >= prebufferFrames)
                            {
                                TryStartOutput(sessionCts, sampleRate, channelCount, playbackBuffer, analysisBuffer);
                            }
                        }
                        else
                        {
                            await Task.Delay(5, token).ConfigureAwait(false);
                        }
                    }
                }, token).ConfigureAwait(false);

                playbackBuffer.CompleteWriting();

                if (!token.IsCancellationRequested && Volatile.Read(ref _outputStarted) == 0)
                {
                    if (playbackBuffer.AvailableFrames > 0)
                    {
                        TryStartOutput(sessionCts, sampleRate, channelCount, playbackBuffer, analysisBuffer);
                    }
                    else
                    {
                        Volatile.Write(ref _allFramesSubmitted, 1);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                playbackBuffer.CompleteWriting();
            }
            catch (Exception ex)
            {
                playbackBuffer.CompleteWriting();
                Volatile.Write(ref _allFramesSubmitted, 1);
                ErrorOccurred?.Invoke(ex);
                FinishOnce(completedNormally: false, sessionCts);
            }
        }, CancellationToken.None);

        _analysisTask = Task.Run(async () =>
        {
            int readFramesCap = Math.Max(2048, sampleRate / 25); // ~40 ms chunks
            float[] readBuffer = new float[readFramesCap * channelCount];

            try
            {
                while (!token.IsCancellationRequested)
                {
                    int framesRead = analysisBuffer.ReadFrames(readBuffer.AsSpan());
                    if (framesRead > 0)
                    {
                        DeliverAnalyzedSamples(readBuffer, framesRead, channelCount, sampleRate);
                        continue;
                    }

                    if (Volatile.Read(ref _allFramesSubmitted) != 0 && analysisBuffer.AvailableFrames == 0)
                    {
                        // Small settle delay lets the audio backend finish outputting its final period.
                        await Task.Delay(40, CancellationToken.None).ConfigureAwait(false);
                        int trailing = analysisBuffer.ReadFrames(readBuffer.AsSpan());
                        if (trailing > 0)
                        {
                            DeliverAnalyzedSamples(readBuffer, trailing, channelCount, sampleRate);
                        }
                        FinishOnce(completedNormally: true, sessionCts);
                        return;
                    }

                    await Task.Delay(12, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke(ex);
                FinishOnce(completedNormally: false, sessionCts);
            }
        }, CancellationToken.None);
    }

    public void Pause()
    {
        lock (_stateLock)
        {
            if (_state != AudioPlaybackState.Playing)
                return;

            _output.Pause();
            _state = AudioPlaybackState.Paused;
        }

        StateChanged?.Invoke(AudioPlaybackState.Paused);
    }

    public void Resume()
    {
        lock (_stateLock)
        {
            if (_state != AudioPlaybackState.Paused)
                return;

            if (Volatile.Read(ref _outputStarted) != 0)
            {
                _output.Resume();
            }

            _state = AudioPlaybackState.Playing;
        }

        StateChanged?.Invoke(AudioPlaybackState.Playing);
    }

    public void TogglePause()
    {
        AudioPlaybackState current = State;
        if (current == AudioPlaybackState.Playing)
            Pause();
        else if (current == AudioPlaybackState.Paused)
            Resume();
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task? decoderTask;
        Task? analysisTask;
        bool wasActive;

        lock (_stateLock)
        {
            cts = _sessionCts;
            decoderTask = _decoderTask;
            analysisTask = _analysisTask;
            wasActive = _state != AudioPlaybackState.Stopped;

            _sessionCts = null;
            _decoderTask = null;
            _analysisTask = null;
            _state = AudioPlaybackState.Stopped;
            Volatile.Write(ref _outputStarted, 0);
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }

        try { _output.Stop(); } catch { }

        if (decoderTask != null)
        {
            try { await decoderTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }

        if (analysisTask != null)
        {
            try { await analysisTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }

        if (cts != null)
        {
            cts.Dispose();
        }

        if (wasActive && Interlocked.CompareExchange(ref _finishSignaled, 1, 0) == 0)
        {
            StateChanged?.Invoke(AudioPlaybackState.Stopped);
            PlaybackFinished?.Invoke(false);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        try { StopAsync().GetAwaiter().GetResult(); } catch { }
        try { _output.Dispose(); } catch { }
    }

    private void TryStartOutput(
        CancellationTokenSource sessionCts,
        int sampleRate,
        int channelCount,
        AudioRingBuffer playbackBuffer,
        AudioRingBuffer analysisBuffer)
    {
        if (sessionCts.IsCancellationRequested)
            return;

        if (Interlocked.CompareExchange(ref _outputStarted, 1, 0) != 0)
            return;

        bool isDsd = _isDsd;
        _output.Start(sampleRate, channelCount, (outputSpan, frameCount, ch) =>
        {
            int framesRead = playbackBuffer.ReadFrames(outputSpan);
            int samplesRead = framesRead * ch;

            if (samplesRead > 0)
            {
                // Push unattenuated samples for exact volume-independent analysis
                analysisBuffer.WriteFrames(outputSpan.Slice(0, samplesRead));

                // Apply playback gain (+ XiVero -3 dB DSD headroom) only to speaker output
                float gain = Volatile.Read(ref _volume) * (isDsd ? DsdPlaybackHeadroom : 1.0f);
                if (isDsd)
                {
                    for (int i = 0; i < samplesRead; i++)
                    {
                        float s = outputSpan[i] * gain;
                        outputSpan[i] = Math.Clamp(s, -1.0f, 1.0f);
                    }
                }
                else if (MathF.Abs(gain - 1.0f) > 1e-5f)
                {
                    for (int i = 0; i < samplesRead; i++)
                    {
                        outputSpan[i] *= gain;
                    }
                }
            }

            if (framesRead < frameCount)
            {
                outputSpan.Slice(samplesRead).Clear();

                if (playbackBuffer.IsCompleted && playbackBuffer.AvailableFrames == 0)
                {
                    Volatile.Write(ref _allFramesSubmitted, 1);
                }
            }
        });

        lock (_stateLock)
        {
            if (_state == AudioPlaybackState.Paused && _sessionCts == sessionCts)
            {
                _output.Pause();
            }
        }
    }

    private void DeliverAnalyzedSamples(float[] readBuffer, int framesRead, int channelCount, int sampleRate)
    {
        long totalAnalyzed = Interlocked.Add(ref _analyzedFrames, framesRead);
        long totalFrames = _totalFrames;
        double progress = totalFrames > 0
            ? Math.Min(1.0, (double)totalAnalyzed / totalFrames)
            : 0.0;
        TimeSpan position = sampleRate > 0 ? TimeSpan.FromSeconds((double)totalAnalyzed / sampleRate) : TimeSpan.Zero;

        int sampleCount = framesRead * channelCount;
        SamplesPlayed?.Invoke(new PlaybackSamplesArgs(
            readBuffer.AsMemory(0, sampleCount),
            channelCount,
            sampleRate,
            progress,
            position));
    }

    private void FinishOnce(bool completedNormally, CancellationTokenSource sessionCts)
    {
        if (Interlocked.CompareExchange(ref _finishSignaled, 1, 0) != 0)
            return;

        bool isCurrent;
        lock (_stateLock)
        {
            isCurrent = _sessionCts == sessionCts;
            if (isCurrent)
            {
                _state = AudioPlaybackState.Stopped;
                Volatile.Write(ref _outputStarted, 0);
            }
        }

        if (!isCurrent)
            return;

        try { _output.Stop(); } catch { }

        StateChanged?.Invoke(AudioPlaybackState.Stopped);
        PlaybackFinished?.Invoke(completedNormally);
    }
}
