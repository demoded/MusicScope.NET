using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MusicScope.Audio;
using MusicScope.Audio.Playback;

namespace MusicScope.Core.Tests;

public class AudioPlaybackTests
{
    private sealed class FakeAudioDecoder : IAudioDecoder
    {
        private readonly AudioFileInfo _info;
        private readonly float[] _samples;
        private readonly int _chunkFrames;

        public FakeAudioDecoder(AudioFileInfo info, float[] samples, int chunkFrames = 2048)
        {
            _info = info;
            _samples = samples;
            _chunkFrames = chunkFrames;
        }

        public Task<AudioFileInfo> ProbeAsync(string filePath, CancellationToken ct = default) =>
            Task.FromResult(_info);

        public async Task DecodeAsync(string filePath, AudioChunkDecodedHandler onChunkDecoded, CancellationToken ct = default)
        {
            await DecodeAsync(_info, onChunkDecoded, ct);
        }

        public async Task DecodeAsync(AudioFileInfo probedInfo, AudioChunkDecodedHandler onChunkDecoded, CancellationToken ct = default)
        {
            int step = _chunkFrames * probedInfo.ChannelCount;
            for (int offset = 0; offset < _samples.Length; offset += step)
            {
                ct.ThrowIfCancellationRequested();
                int count = Math.Min(step, _samples.Length - offset);
                double progress = (double)(offset + count) / _samples.Length;
                await onChunkDecoded(_samples.AsMemory(offset, count), probedInfo.ChannelCount, probedInfo.SampleRate, progress);
            }
        }
    }

    private sealed class PullAudioOutput : IAudioOutput
    {
        private AudioRenderCallback? _callback;
        private int _channels;
        private readonly object _sync = new();

        public List<float> RenderedSamples { get; } = [];
        public bool IsStarted { get; private set; }
        public bool IsPaused { get; private set; }
        public bool IsStopped { get; private set; }
        public int SampleRate { get; private set; }
        public TaskCompletionSource StartedTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Start(int sampleRate, int channelCount, AudioRenderCallback onRender)
        {
            lock (_sync)
            {
                SampleRate = sampleRate;
                _channels = channelCount;
                _callback = onRender;
                IsStarted = true;
                IsPaused = false;
                IsStopped = false;
            }
            StartedTcs.TrySetResult();
        }

        public void PullFrames(int frameCount)
        {
            AudioRenderCallback? cb;
            int ch;
            lock (_sync)
            {
                if (!IsStarted || IsPaused || IsStopped || _callback == null)
                    return;
                cb = _callback;
                ch = _channels;
            }

            float[] buf = new float[frameCount * ch];
            cb(buf.AsSpan(), frameCount, ch);
            lock (_sync)
            {
                RenderedSamples.AddRange(buf);
            }
        }

        public void Pause()
        {
            lock (_sync) IsPaused = true;
        }

        public void Resume()
        {
            lock (_sync) IsPaused = false;
        }

        public void Stop()
        {
            lock (_sync)
            {
                IsStopped = true;
                IsStarted = false;
                _callback = null;
            }
        }

        public void Dispose() => Stop();
    }

    [Fact]
    public void AudioRingBuffer_Wraparound_PreservesExactFrameOrder()
    {
        var rb = new AudioRingBuffer(capacityFrames: 8, channelCount: 2);
        float[] first = [1, -1, 2, -2, 3, -3, 4, -4, 5, -5, 6, -6];
        Assert.Equal(6, rb.WriteFrames(first));
        Assert.Equal(6, rb.AvailableFrames);
        Assert.Equal(2, rb.FreeFrames);

        float[] out1 = new float[8]; // 4 frames
        Assert.Equal(4, rb.ReadFrames(out1));
        Assert.Equal([1f, -1f, 2f, -2f, 3f, -3f, 4f, -4f], out1);
        Assert.Equal(2, rb.AvailableFrames);

        // Wrap around write
        float[] second = [7, -7, 8, -8, 9, -9, 10, -10, 11, -11, 12, -12];
        Assert.Equal(6, rb.WriteFrames(second));
        Assert.Equal(8, rb.AvailableFrames);
        Assert.Equal(0, rb.FreeFrames);

        float[] out2 = new float[16]; // 8 frames
        Assert.Equal(8, rb.ReadFrames(out2));
        Assert.Equal([5f, -5f, 6f, -6f, 7f, -7f, 8f, -8f, 9f, -9f, 10f, -10f, 11f, -11f, 12f, -12f], out2);
        Assert.Equal(0, rb.AvailableFrames);
    }

    [Fact]
    public async Task PlaybackController_Pcm_VolumeAffectsOutputOnly_NotAnalyzedSamples()
    {
        const int frames = 8192;
        const int channels = 2;
        float[] source = new float[frames * channels];
        for (int i = 0; i < source.Length; i++)
        {
            source[i] = 0.5f;
        }

        var info = new AudioFileInfo
        {
            FilePath = "test.wav",
            FormatName = "WAV",
            SampleRate = 44100,
            ChannelCount = channels,
            BitDepth = 24,
            IsDsd = false,
            Duration = TimeSpan.FromSeconds((double)frames / 44100)
        };

        var output = new PullAudioOutput();
        var decoder = new FakeAudioDecoder(info, source);
        using var controller = new AudioPlaybackController(decoder, output)
        {
            Volume = 0.25f
        };

        var analyzedSamples = new List<float>();
        var finishedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.SamplesPlayed += args =>
        {
            lock (analyzedSamples) analyzedSamples.AddRange(args.InterleavedSamples.Span.ToArray());
        };
        controller.PlaybackFinished += completed => finishedTcs.TrySetResult(completed);

        await controller.StartAsync(info);
        await output.StartedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Pull all frames + one trailing pull to signal EOF
        output.PullFrames(4096);
        output.PullFrames(4096);
        output.PullFrames(1024);

        bool completedNormally = await finishedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(completedNormally);

        // Speaker output is attenuated by volume (0.5 * 0.25 = 0.125)
        Assert.Equal(0.125f, output.RenderedSamples[0], precision: 5);
        Assert.Equal(0.125f, output.RenderedSamples[frames * channels - 1], precision: 5);

        // Analysis samples remain completely unattenuated (0.5)
        lock (analyzedSamples)
        {
            Assert.Equal(source.Length, analyzedSamples.Count);
            Assert.Equal(0.5f, analyzedSamples[0], precision: 5);
            Assert.Equal(0.5f, analyzedSamples[^1], precision: 5);
        }
    }

    [Fact]
    public async Task PlaybackController_Dsd_AppliesHeadroomAndClampToOutputOnly()
    {
        const int frames = 16384;
        const int channels = 2;
        float[] source = new float[frames * channels];
        for (int i = 0; i < source.Length; i += 2)
        {
            source[i] = 1.6f;   // Hot DSD peak that would exceed 0 dBFS after -3 dB headroom -> clamp to +1.0
            source[i + 1] = 0.8f; // 0.8 * 0.707945784 = 0.5663566
        }

        var info = new AudioFileInfo
        {
            FilePath = "test.dsf",
            FormatName = "DSF",
            SampleRate = 176400,
            ContainerSampleRate = 2822400,
            ChannelCount = channels,
            BitDepth = 1,
            IsDsd = true,
            Duration = TimeSpan.FromSeconds((double)frames / 176400)
        };

        var output = new PullAudioOutput();
        var decoder = new FakeAudioDecoder(info, source, chunkFrames: 4096);
        using var controller = new AudioPlaybackController(decoder, output)
        {
            Volume = 1.0f
        };

        var analyzedSamples = new List<float>();
        var finishedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.SamplesPlayed += args =>
        {
            lock (analyzedSamples) analyzedSamples.AddRange(args.InterleavedSamples.Span.ToArray());
        };
        controller.PlaybackFinished += completed => finishedTcs.TrySetResult(completed);

        await controller.StartAsync(info);
        await output.StartedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        output.PullFrames(8192);
        output.PullFrames(8192);
        output.PullFrames(1024);

        bool completedNormally = await finishedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(completedNormally);

        Assert.Equal(176400, output.SampleRate);
        Assert.Equal(1.0f, output.RenderedSamples[0], precision: 5);
        Assert.Equal(0.8f * AudioPlaybackController.DsdPlaybackHeadroom, output.RenderedSamples[1], precision: 5);

        lock (analyzedSamples)
        {
            Assert.Equal(source.Length, analyzedSamples.Count);
            Assert.Equal(1.6f, analyzedSamples[0], precision: 5);
            Assert.Equal(0.8f, analyzedSamples[1], precision: 5);
        }
    }

    [Fact]
    public async Task PlaybackController_PauseResumeAndStop_WorkDeterministically()
    {
        const int frames = 32768;
        float[] source = Enumerable.Range(0, frames * 2).Select(i => (i % 100) / 100f).ToArray();
        var info = new AudioFileInfo
        {
            FilePath = "long.wav",
            FormatName = "WAV",
            SampleRate = 48000,
            ChannelCount = 2,
            BitDepth = 24,
            Duration = TimeSpan.FromSeconds((double)frames / 48000)
        };

        var output = new PullAudioOutput();
        var decoder = new FakeAudioDecoder(info, source, chunkFrames: 4096);
        using var controller = new AudioPlaybackController(decoder, output);

        int finishCount = 0;
        bool lastCompletedFlag = true;
        var stateHistory = new List<AudioPlaybackState>();
        controller.StateChanged += s => { lock (stateHistory) stateHistory.Add(s); };
        controller.PlaybackFinished += completed =>
        {
            Interlocked.Increment(ref finishCount);
            lastCompletedFlag = completed;
        };

        await controller.StartAsync(info);
        await output.StartedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        output.PullFrames(1024);
        controller.Pause();
        Assert.Equal(AudioPlaybackState.Paused, controller.State);
        Assert.True(output.IsPaused);

        int countWhenPaused = output.RenderedSamples.Count;
        output.PullFrames(1024); // ignored while paused
        Assert.Equal(countWhenPaused, output.RenderedSamples.Count);

        controller.Resume();
        Assert.Equal(AudioPlaybackState.Playing, controller.State);
        Assert.False(output.IsPaused);

        output.PullFrames(1024);
        Assert.True(output.RenderedSamples.Count > countWhenPaused);

        await controller.StopAsync();
        await controller.StopAsync(); // idempotent

        Assert.Equal(AudioPlaybackState.Stopped, controller.State);
        Assert.Equal(1, finishCount);
        Assert.False(lastCompletedFlag);
        Assert.True(output.IsStopped);

        lock (stateHistory)
        {
            Assert.Contains(AudioPlaybackState.Playing, stateHistory);
            Assert.Contains(AudioPlaybackState.Paused, stateHistory);
            Assert.Equal(AudioPlaybackState.Stopped, stateHistory[^1]);
        }
    }

    [Fact]
    public async Task PlaybackController_RealPcmWavFile_PlaysThroughUniversalDecoder()
    {
        string wavPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "test_sine.wav"));
        if (!File.Exists(wavPath))
        {
            return;
        }

        var decoder = new UniversalAudioDecoder();
        var info = await decoder.ProbeAsync(wavPath);
        var output = new PullAudioOutput();
        using var controller = new AudioPlaybackController(decoder, output);

        long playedSamples = 0;
        var finishedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.SamplesPlayed += args => Interlocked.Add(ref playedSamples, args.InterleavedSamples.Length);
        controller.PlaybackFinished += completed => finishedTcs.TrySetResult(completed);

        await controller.StartAsync(info);
        await output.StartedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        for (int i = 0; i < 200 && !finishedTcs.Task.IsCompleted; i++)
        {
            output.PullFrames(4096);
            await Task.Delay(5);
        }

        bool completed = await finishedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(completed);
        Assert.True(Interlocked.Read(ref playedSamples) > 0);
        Assert.Contains(output.RenderedSamples, s => MathF.Abs(s) > 0.01f);
    }
}
