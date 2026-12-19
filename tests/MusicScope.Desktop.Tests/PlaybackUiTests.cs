using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MusicScope.Audio;
using MusicScope.Audio.Playback;
using MusicScope.Desktop.ViewModels;
using MusicScope.Desktop.Views;

namespace MusicScope.Desktop.Tests;

public class PlaybackUiTests
{
    private sealed class StubDecoder : IAudioDecoder
    {
        private readonly AudioFileInfo _info;
        private readonly float[] _samples;

        public int ProbeCallCount { get; private set; }
        public int DecodeCallCount { get; private set; }

        public StubDecoder(AudioFileInfo info, float[] samples)
        {
            _info = info;
            _samples = samples;
        }

        public Task<AudioFileInfo> ProbeAsync(string filePath, CancellationToken ct = default)
        {
            ProbeCallCount++;
            return Task.FromResult(_info);
        }

        public Task DecodeAsync(string filePath, AudioChunkDecodedHandler onChunkDecoded, CancellationToken ct = default) =>
            DecodeAsync(_info, onChunkDecoded, ct);

        public async Task DecodeAsync(AudioFileInfo probedInfo, AudioChunkDecodedHandler onChunkDecoded, CancellationToken ct = default)
        {
            DecodeCallCount++;
            const int chunk = 8192;
            for (int offset = 0; offset < _samples.Length; offset += chunk)
            {
                ct.ThrowIfCancellationRequested();
                int count = Math.Min(chunk, _samples.Length - offset);
                await onChunkDecoded(_samples.AsMemory(offset, count), probedInfo.ChannelCount, probedInfo.SampleRate, (double)(offset + count) / _samples.Length);
            }
        }
    }

    private sealed class StubAudioOutput : IAudioOutput
    {
        private AudioRenderCallback? _callback;
        private int _channels;
        public TaskCompletionSource StartedTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Start(int sampleRate, int channelCount, AudioRenderCallback onRender)
        {
            _channels = channelCount;
            _callback = onRender;
            StartedTcs.TrySetResult();
        }

        public void Drain(int frameCount)
        {
            var cb = _callback;
            if (cb == null) return;
            float[] buf = new float[frameCount * _channels];
            cb(buf.AsSpan(), frameCount, _channels);
        }

        public void Pause() { }
        public void Resume() { }
        public void Stop() => _callback = null;
        public void Dispose() => Stop();
    }

    [AvaloniaFact]
    public void MainWindow_PlaybackButtons_DisplayOriginalIconsAndInitialState()
    {
        using var vm = new MainViewModel();
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            var playBtn = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "PlayPauseBtn");
            var stopBtn = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "StopPlaybackBtn");
            var playIcon = playBtn.GetVisualDescendants().OfType<Image>().Single(i => i.Name == "PlayIcon");
            var pauseIcon = playBtn.GetVisualDescendants().OfType<Image>().Single(i => i.Name == "PauseIcon");
            var stopIcon = stopBtn.GetVisualDescendants().OfType<Image>().Single(i => i.Name == "StopPlaybackIcon");
            var slider = window.GetVisualDescendants().OfType<Slider>().Single(s => s.Name == "PlaybackVolumeSlider");

            Assert.Equal(new PixelSize(16, 16), Assert.IsAssignableFrom<Bitmap>(playIcon.Source).PixelSize);
            Assert.Equal(new PixelSize(16, 16), Assert.IsAssignableFrom<Bitmap>(pauseIcon.Source).PixelSize);
            Assert.Equal(new PixelSize(16, 16), Assert.IsAssignableFrom<Bitmap>(stopIcon.Source).PixelSize);

            Assert.True(playIcon.IsVisible);
            Assert.False(pauseIcon.IsVisible);
            Assert.False(stopBtn.IsEnabled);

            slider.Value = 0.5;
            Assert.Equal(0.5, vm.PlaybackVolume, precision: 3);

            vm.PlaybackState = AudioPlaybackState.Playing;
            Dispatcher.UIThread.RunJobs();
            Assert.False(playIcon.IsVisible);
            Assert.True(pauseIcon.IsVisible);
            Assert.True(stopBtn.IsEnabled);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task MainViewModel_LoadFileAsync_PopulatesMetadataWithoutStartingAnalysisOrPlayback()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"musicscope_load_{Guid.NewGuid():N}.flac");
        await File.WriteAllBytesAsync(tempFile, [0]);
        try
        {
            var info = new AudioFileInfo
            {
                FilePath = tempFile,
                FormatName = "FLAC",
                SampleRate = 96000,
                ChannelCount = 2,
                BitDepth = 24,
                Duration = TimeSpan.FromSeconds(123)
            };

            var decoder = new StubDecoder(info, new float[4096]);
            var output = new StubAudioOutput();
            using var vm = new MainViewModel(decoder, output);

            await vm.LoadFileAsync(tempFile);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(1, decoder.ProbeCallCount);
            Assert.Equal(0, decoder.DecodeCallCount);
            Assert.False(vm.IsAnalyzing);
            Assert.Equal(AudioPlaybackState.Stopped, vm.PlaybackState);
            Assert.Null(vm.CurrentReport);
            Assert.Equal(tempFile, vm.FilePath);
            Assert.Equal("FLAC", vm.FormatName);
            Assert.Equal(96000, vm.SampleRate);
            Assert.Equal(24, vm.BitDepth);
            Assert.Contains("96000 Hz", vm.FormatDetails);
            Assert.Equal(0.0, vm.TrackProgress);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [AvaloniaFact]
    public async Task MainViewModel_PlayFileAsync_Dsd_UpdatesMetersAndCompletesWithReport()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"musicscope_test_{Guid.NewGuid():N}.dsf");
        await File.WriteAllBytesAsync(tempFile, [0]);
        try
        {
            const int frames = 16384;
            float[] samples = new float[frames * 2];
            for (int f = 0; f < frames; f++)
            {
                float s = 0.5f * MathF.Sin(2f * MathF.PI * 1000f * f / 176400f);
                samples[f * 2] = s;
                samples[f * 2 + 1] = s;
            }

            var info = new AudioFileInfo
            {
                FilePath = tempFile,
                FormatName = "DSF",
                SampleRate = 176400,
                ContainerSampleRate = 2822400,
                ChannelCount = 2,
                BitDepth = 1,
                IsDsd = true,
                Duration = TimeSpan.FromSeconds((double)frames / 176400)
            };

            var decoder = new StubDecoder(info, samples);
            var output = new StubAudioOutput();
            using var vm = new MainViewModel(decoder, output);

            await vm.PlayFileAsync(tempFile);
            await output.StartedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.IsDsd);
            Assert.Equal("DSF", vm.FormatName);
            Assert.Equal(2822400, vm.ContainerSampleRate);
            Assert.True(vm.IsPlaying);

            output.Drain(8192);
            output.Drain(8192);
            output.Drain(1024);

            for (int i = 0; i < 100 && vm.CurrentReport == null; i++)
            {
                await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }

            Assert.NotNull(vm.CurrentReport);
            Assert.Equal(AudioPlaybackState.Stopped, vm.PlaybackState);
            Assert.Equal(-60.0, vm.InstantPeakLeft, precision: 2);
            Assert.True(vm.TruePeakLeft > -10.0);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }
}
