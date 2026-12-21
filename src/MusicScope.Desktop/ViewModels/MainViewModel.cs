using System;
using System.Reflection;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicScope.Audio;
using MusicScope.Audio.Playback;
using MusicScope.Core;
using MusicScope.Core.Hardware;
using MusicScope.Network;
using MusicScope.Reporting;

namespace MusicScope.Desktop.ViewModels;

public partial class MainViewModel : ViewModelBase, IDisposable
{
    private readonly IAudioDecoder _decoder;
    private readonly AudioPlaybackController _playbackController;
    private readonly DawSocketServer _dawServer;
    private readonly object _playbackEngineLock = new();
    private AudioAnalysisEngine? _liveEngine;
    private AudioAnalysisEngine? _playbackEngine;
    private AudioFileInfo? _playbackInfo;
    private string _playbackTitle = string.Empty;
    private string _playbackFilePath = string.Empty;
    private System.Diagnostics.Stopwatch? _playbackUiStopwatch;
    private long _lastPlaybackUiUpdateMs;
    private CancellationTokenSource? _analysisCts;
    private bool _disposed;

    [ObservableProperty]
    private string _appVersion = GetAppVersion();

    [ObservableProperty]
    private string _trackTitle = "No Audio Loaded";

    [ObservableProperty]
    private string _filePath = string.Empty;

    [ObservableProperty]
    private string _formatDetails = "Select an audio file or connect DAW via TCP port 8989";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStopPlayback))]
    private bool _isAnalyzing;

    [ObservableProperty]
    private double _analysisProgress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlaying))]
    [NotifyPropertyChangedFor(nameof(IsPaused))]
    [NotifyPropertyChangedFor(nameof(IsPlaybackActive))]
    [NotifyPropertyChangedFor(nameof(CanStopPlayback))]
    [NotifyPropertyChangedFor(nameof(PlayPauseToolTip))]
    private AudioPlaybackState _playbackState = AudioPlaybackState.Stopped;

    public bool IsPlaying => PlaybackState == AudioPlaybackState.Playing;
    public bool IsPaused => PlaybackState == AudioPlaybackState.Paused;
    public bool IsPlaybackActive => PlaybackState != AudioPlaybackState.Stopped;
    public bool CanStopPlayback => IsPlaybackActive || IsAnalyzing;

    public string PlayPauseToolTip => PlaybackState switch
    {
        AudioPlaybackState.Playing => "Pause real-time playback",
        AudioPlaybackState.Paused => "Resume real-time playback",
        _ => "Play audio file with real-time measurements (PCM & DSD)"
    };

    [ObservableProperty]
    private double _playbackVolume = 1.0;

    partial void OnPlaybackVolumeChanged(double value)
    {
        _playbackController.Volume = (float)Math.Clamp(value, 0.0, 1.0);
    }

    [ObservableProperty]
    private string _playbackStatusText = string.Empty;

    [ObservableProperty]
    private double? _hoverFrequency;

    [ObservableProperty]
    private bool _isLogarithmic;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpectrumModeLabel))]
    private bool _isOverlappingSpectrum = true;

    public string SpectrumModeLabel => IsOverlappingSpectrum ? "FFT: Overlap 8K" : "FFT: Classic 2K";

    public SpectrumAnalysisMode SelectedAnalysisMode =>
        IsOverlappingSpectrum ? SpectrumAnalysisMode.Overlapping : SpectrumAnalysisMode.Original;

    // MusicScope Format Matrix
    [ObservableProperty]
    private string _formatName = "FLAC";

    [ObservableProperty]
    private int _bitDepth = 16;

    [ObservableProperty]
    private bool _isDsd;

    [ObservableProperty]
    private double _plr = 8.8;

    [ObservableProperty]
    private double _trackProgress = 0.0;

    [ObservableProperty]
    private double[] _peakHistory = InitializeHistory(-60.0);

    [ObservableProperty]
    private double[] _loudnessHistory = InitializeHistory(-60.0);

    private static double[] InitializeHistory(double defaultDb)
    {
        double[] arr = new double[512];
        Array.Fill(arr, defaultDb);
        return arr;
    }

    // Loudness metrics
    [ObservableProperty]
    private double _integratedLoudness = -70.0;

    [ObservableProperty]
    private double _momentaryCurrent = -60.0;

    [ObservableProperty]
    private double _momentaryMax = -70.0;

    [ObservableProperty]
    private double _shortTermCurrent = -60.0;

    [ObservableProperty]
    private double _shortTermMax = -70.0;

    [ObservableProperty]
    private double _loudnessRange = 0.0;

    [ObservableProperty]
    private int[]? _sModeHistogram;

    [ObservableProperty]
    private int _sModeMaxCount;

    [ObservableProperty]
    private double _lraLow = -70.0;

    [ObservableProperty]
    private double _lraHigh = -70.0;

    // Peak & RMS levels
    [ObservableProperty]
    private double _instantPeakLeft = -60.0;

    [ObservableProperty]
    private double _instantPeakRight = -60.0;

    [ObservableProperty]
    private double _instantRmsLeft = -60.0;

    [ObservableProperty]
    private double _instantRmsRight = -60.0;

    [ObservableProperty]
    private double _instantPlr = 0.0;

    [ObservableProperty]
    private double _samplePeakLeft = -100.0;

    [ObservableProperty]
    private double _samplePeakRight = -100.0;

    [ObservableProperty]
    private double _truePeakLeft = -100.0;

    [ObservableProperty]
    private double _truePeakRight = -100.0;

    [ObservableProperty]
    private double _rmsLeft = -100.0;

    [ObservableProperty]
    private double _rmsRight = -100.0;

    [ObservableProperty]
    private double _crestFactor = 0.0;

    [ObservableProperty]
    private double _dynamicRange = 0.0;

    // Stereo field
    [ObservableProperty]
    private double _phaseCorrelation = 1.0;

    [ObservableProperty]
    private double _midLevel = -100.0;

    [ObservableProperty]
    private double _sideLevel = -100.0;

    // Spectrum & Goniometer
    [ObservableProperty]
    private double[]? _spectrumMagnitudes;

    [ObservableProperty]
    private double[]? _instantSpectrumMagnitudes;

    [ObservableProperty]
    private MusicScope.Core.DSP.SpectrumFrame? _linearSpectrum;

    [ObservableProperty]
    private MusicScope.Core.DSP.SpectrumFrame? _logSpectrum;

    [ObservableProperty]
    private float[]? _goniometerPointsX;

    [ObservableProperty]
    private float[]? _goniometerPointsY;

    [ObservableProperty]
    private byte[]? _stereoDensityCloud;

    [ObservableProperty]
    private float[]? _spectrogramMax;

    [ObservableProperty]
    private float[]? _spectrogramAvg;

    [ObservableProperty]
    private float[]? _spectrogramMin;

    [ObservableProperty]
    private float[]? _spectrogramLogMax;

    [ObservableProperty]
    private float[]? _spectrogramLogAvg;

    [ObservableProperty]
    private float[]? _spectrogramLogMin;

    [ObservableProperty]
    private int[]? _spectrogramRowCount;

    [ObservableProperty]
    private double _sampleRate = 44100.0;

    [ObservableProperty]
    private double _containerSampleRate = 44100.0;

    // DAW Server
    [ObservableProperty]
    private bool _isDawServerRunning;

    [ObservableProperty]
    private string _dawStatusText = "DAW TCP Server: Stopped";

    // Hardware views
    [ObservableProperty]
    private double _thdPercent;

    [ObservableProperty]
    private double _thdAttenuationDb = -120.0;

    [ObservableProperty]
    private double _jitterPsRms;

    [ObservableProperty]
    private double _turntableRpm = 33.333;

    [ObservableProperty]
    private double _rpmDeviation;

    [ObservableProperty]
    private double _wowAndFlutter;

    public FullAnalysisReport? CurrentReport { get; private set; }

    public MainViewModel() : this(new UniversalAudioDecoder(), null)
    {
    }

    public MainViewModel(IAudioDecoder decoder, IAudioOutput? audioOutput = null)
    {
        _decoder = decoder ?? throw new ArgumentNullException(nameof(decoder));
        _playbackController = new AudioPlaybackController(_decoder, audioOutput);
        _playbackController.Volume = (float)_playbackVolume;
        _playbackController.StateChanged += HandlePlaybackStateChanged;
        _playbackController.SamplesPlayed += OnPlaybackSamplesPlayed;
        _playbackController.PlaybackFinished += OnPlaybackFinished;
        _playbackController.ErrorOccurred += OnPlaybackError;

        _dawServer = new DawSocketServer();

        _dawServer.ConnectionStateChanged += (s, connected) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                DawStatusText = connected
                    ? "DAW TCP Server: Connected (Streaming)"
                    : "DAW TCP Server: Waiting on Port 8989...";
            });
        };

        _dawServer.AudioDataReceived += (s, e) =>
        {
            var mode = SelectedAnalysisMode;
            if (_liveEngine == null || Math.Abs(SampleRate - e.SampleRate) > 1.0 || _liveEngine.AnalysisMode != mode)
            {
                SampleRate = e.SampleRate;
                _liveEngine = new AudioAnalysisEngine(e.SampleRate, 2, analysisMode: mode);
            }

            int floatCount = e.AudioBytes.Length / sizeof(float);
            float[] floats = new float[floatCount];
            Buffer.BlockCopy(e.AudioBytes.ToArray(), 0, floats, 0, e.AudioBytes.Length);

            _liveEngine.ProcessAudioBlock(floats);
            var snapshot = _liveEngine.GetRealtimeSnapshot();

            Dispatcher.UIThread.Post(() => UpdateFromSnapshot(snapshot));
        };
    }

    [RelayCommand]
    public async Task LoadFileAsync(string path)
    {
        if (!File.Exists(path))
            return;

        _analysisCts?.Cancel();
        await _playbackController.StopAsync();

        ResetMeasurementState(path);
        CurrentReport = null;
        PlaybackStatusText = string.Empty;

        // Clear stale summary/chart data from any previously loaded track
        IntegratedLoudness = -70.0;
        LoudnessRange = 0.0;
        SamplePeakLeft = -100.0;
        SamplePeakRight = -100.0;
        TruePeakLeft = -100.0;
        TruePeakRight = -100.0;
        RmsLeft = -100.0;
        RmsRight = -100.0;
        CrestFactor = 0.0;
        DynamicRange = 0.0;
        Plr = 0.0;
        PhaseCorrelation = 1.0;
        MidLevel = -100.0;
        SideLevel = -100.0;
        SpectrumMagnitudes = null;
        InstantSpectrumMagnitudes = null;
        LinearSpectrum = null;
        LogSpectrum = null;
        GoniometerPointsX = null;
        GoniometerPointsY = null;

        try
        {
            var info = await _decoder.ProbeAsync(path);
            ApplyAudioFileInfo(info);
        }
        catch (Exception ex)
        {
            FormatDetails = $"Error loading file: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task AnalyzeFileAsync(string path)
    {
        if (!File.Exists(path))
            return;

        await _playbackController.StopAsync();

        _analysisCts?.Cancel();
        _analysisCts = new CancellationTokenSource();
        var ct = _analysisCts.Token;

        IsAnalyzing = true;
        ResetMeasurementState(path);
        PlaybackStatusText = string.Empty;

        bool completed = false;
        try
        {
            var info = await _decoder.ProbeAsync(path, ct);
            ApplyAudioFileInfo(info);

            string trackTitle = TrackTitle;
            var engine = new AudioAnalysisEngine(info.SampleRate, info.ChannelCount, info.TotalFrames, SelectedAnalysisMode);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            long lastUiUpdateMs = 0;
            int uiUpdatePending = 0;

            var report = await Task.Run(async () =>
            {
                await _decoder.DecodeAsync(info, (chunk, channels, sRate, progress) =>
                {
                    engine.ProcessAudioBlock(chunk.Span);

                    long now = sw.ElapsedMilliseconds;
                    if (now - lastUiUpdateMs >= 25 && Interlocked.Exchange(ref uiUpdatePending, 1) == 0) // ~40 FPS real-time visual update
                    {
                        lastUiUpdateMs = now;
                        var snapshot = engine.GetRealtimeSnapshot(progress);
                        Dispatcher.UIThread.Post(() =>
                        {
                            try
                            {
                                if (!ct.IsCancellationRequested && IsAnalyzing)
                                    UpdateFromSnapshot(snapshot);
                            }
                            finally
                            {
                                Interlocked.Exchange(ref uiUpdatePending, 0);
                            }
                        });
                    }
                    return Task.CompletedTask;
                }, ct).ConfigureAwait(false);

                ct.ThrowIfCancellationRequested();
                return engine.GenerateReport(trackTitle, path, info.FormatName, info.Duration, info.BitDepth);
            }, ct);

            CurrentReport = report;
            completed = true;
            await Dispatcher.UIThread.InvokeAsync(() => UpdateFromReport(report, completed: true));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            FormatDetails = $"Error analyzing file: {ex.Message}";
        }
        finally
        {
            IsAnalyzing = false;
            if (completed)
            {
                AnalysisProgress = 100.0;
                TrackProgress = 1.0;
            }
        }
    }

    [RelayCommand]
    public async Task PlayFileAsync(string path)
    {
        if (!File.Exists(path))
            return;

        _analysisCts?.Cancel();
        await _playbackController.StopAsync();

        ResetMeasurementState(path);
        PlaybackStatusText = "Loading...";

        try
        {
            var info = await _decoder.ProbeAsync(path);
            ApplyAudioFileInfo(info);

            var engine = new AudioAnalysisEngine(info.SampleRate, info.ChannelCount, info.TotalFrames, SelectedAnalysisMode);
            lock (_playbackEngineLock)
            {
                _playbackEngine = engine;
                _playbackInfo = info;
                _playbackTitle = TrackTitle;
                _playbackFilePath = path;
                _playbackUiStopwatch = System.Diagnostics.Stopwatch.StartNew();
                _lastPlaybackUiUpdateMs = 0;
            }

            string totalStr = ReportExporter.FormatDuration(info.Duration);
            PlaybackStatusText = $"Playing 00:00 / {totalStr}";

            await _playbackController.StartAsync(info);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PlaybackStatusText = string.Empty;
            FormatDetails = $"Error playing file: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task TogglePlayPauseAsync()
    {
        if (_playbackController.State == AudioPlaybackState.Playing)
        {
            _playbackController.Pause();
            return;
        }

        if (_playbackController.State == AudioPlaybackState.Paused)
        {
            _playbackController.Resume();
            return;
        }

        if (!string.IsNullOrWhiteSpace(FilePath) && File.Exists(FilePath))
        {
            await PlayFileAsync(FilePath);
        }
    }

    [RelayCommand]
    public async Task StopPlaybackAsync()
    {
        if (_playbackController.State != AudioPlaybackState.Stopped)
        {
            await _playbackController.StopAsync();
            return;
        }

        if (IsAnalyzing)
        {
            _analysisCts?.Cancel();
        }
    }

    private void ResetMeasurementState(string path)
    {
        AnalysisProgress = 0.0;
        TrackProgress = 0.0;
        MomentaryCurrent = -60.0;
        MomentaryMax = -60.0;
        ShortTermCurrent = -60.0;
        ShortTermMax = -60.0;
        InstantPeakLeft = -60.0;
        InstantPeakRight = -60.0;
        InstantRmsLeft = -60.0;
        InstantRmsRight = -60.0;
        InstantPlr = 0.0;
        PeakHistory = InitializeHistory(-60.0);
        LoudnessHistory = InitializeHistory(-60.0);
        StereoDensityCloud = null;
        SpectrogramMax = null;
        SpectrogramAvg = null;
        SpectrogramMin = null;
        SpectrogramLogMax = null;
        SpectrogramLogAvg = null;
        SpectrogramLogMin = null;
        SpectrogramRowCount = null;
        SModeHistogram = null;
        SModeMaxCount = 0;
        LraLow = -70.0;
        LraHigh = -70.0;
        FilePath = path;
        TrackTitle = Path.GetFileNameWithoutExtension(path);
    }

    private void ApplyAudioFileInfo(AudioFileInfo info)
    {
        double displayRate = info.ContainerSampleRate > 0 ? info.ContainerSampleRate : info.SampleRate;
        string durationStr = ReportExporter.FormatDuration(info.Duration);
        FormatDetails = $"{info.FormatName} | {displayRate:0} Hz | {info.ChannelCount} Channels | {info.BitDepth}-bit | {durationStr}";
        SampleRate = info.SampleRate;
        ContainerSampleRate = displayRate;
        FormatName = info.FormatName;
        BitDepth = info.BitDepth;
        IsDsd = info.IsDsd ||
                info.FormatName.Contains("DSD", StringComparison.OrdinalIgnoreCase) ||
                info.FormatName.Contains("DSF", StringComparison.OrdinalIgnoreCase) ||
                info.FormatName.Contains("DFF", StringComparison.OrdinalIgnoreCase);
    }

    private void HandlePlaybackStateChanged(AudioPlaybackState state)
    {
        Dispatcher.UIThread.Post(() =>
        {
            PlaybackState = state;
            UpdatePlaybackStatusText(state, _playbackController.Position, _playbackController.Duration);
        });
    }

    private void OnPlaybackSamplesPlayed(PlaybackSamplesArgs args)
    {
        AudioRealtimeSnapshot? snapshot = null;
        TimeSpan duration;
        lock (_playbackEngineLock)
        {
            var engine = _playbackEngine;
            if (engine == null)
                return;

            engine.ProcessAudioBlock(args.InterleavedSamples.Span);
            duration = _playbackInfo?.Duration ?? TimeSpan.Zero;

            var sw = _playbackUiStopwatch;
            long now = sw?.ElapsedMilliseconds ?? 0;
            if (now - _lastPlaybackUiUpdateMs >= 25)
            {
                _lastPlaybackUiUpdateMs = now;
                snapshot = engine.GetRealtimeSnapshot(args.ProgressFraction);
            }
        }

        if (snapshot != null)
        {
            TimeSpan position = args.Position;
            Dispatcher.UIThread.Post(() =>
            {
                UpdateFromSnapshot(snapshot);
                if (PlaybackState != AudioPlaybackState.Stopped)
                {
                    UpdatePlaybackStatusText(PlaybackState, position, duration);
                }
            });
        }
    }

    private void OnPlaybackFinished(bool completedNormally)
    {
        AudioAnalysisEngine? engine;
        AudioFileInfo? info;
        string title;
        string path;
        lock (_playbackEngineLock)
        {
            engine = _playbackEngine;
            info = _playbackInfo;
            title = _playbackTitle;
            path = _playbackFilePath;
            _playbackEngine = null;
            _playbackInfo = null;
            _playbackUiStopwatch = null;
        }

        if (engine != null && info != null)
        {
            var report = engine.GenerateReport(title, path, info.FormatName, info.Duration, info.BitDepth);
            CurrentReport = report;
            Dispatcher.UIThread.Post(() =>
            {
                UpdateFromReport(report, completed: completedNormally);
                PlaybackStatusText = string.Empty;
            });
        }
        else
        {
            Dispatcher.UIThread.Post(() => PlaybackStatusText = string.Empty);
        }
    }

    private void OnPlaybackError(Exception ex)
    {
        Dispatcher.UIThread.Post(() =>
        {
            PlaybackStatusText = string.Empty;
            FormatDetails = $"Error playing file: {ex.Message}";
        });
    }

    private void UpdatePlaybackStatusText(AudioPlaybackState state, TimeSpan position, TimeSpan duration)
    {
        if (state == AudioPlaybackState.Stopped)
        {
            PlaybackStatusText = string.Empty;
            return;
        }

        string label = state == AudioPlaybackState.Paused ? "Paused" : "Playing";
        string posStr = ReportExporter.FormatDuration(position);
        string durStr = ReportExporter.FormatDuration(duration);
        PlaybackStatusText = duration > TimeSpan.Zero
            ? $"{label} {posStr} / {durStr}"
            : $"{label} {posStr}";
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _analysisCts?.Cancel();
        _playbackController.StateChanged -= HandlePlaybackStateChanged;
        _playbackController.SamplesPlayed -= OnPlaybackSamplesPlayed;
        _playbackController.PlaybackFinished -= OnPlaybackFinished;
        _playbackController.ErrorOccurred -= OnPlaybackError;
        _playbackController.Dispose();
        _ = _dawServer.StopAsync();
        _analysisCts?.Dispose();
    }

    private void UpdateFromSnapshot(AudioRealtimeSnapshot s)
    {
        AnalysisProgress = s.ProgressFraction * 100.0;
        TrackProgress = s.ProgressFraction;
        IntegratedLoudness = s.RunningIntegratedLufs;

        MomentaryCurrent = s.MomentaryLufs;
        if (s.MomentaryLufs > MomentaryMax)
            MomentaryMax = s.MomentaryLufs;

        ShortTermCurrent = s.ShortTermLufs;
        if (s.ShortTermLufs > ShortTermMax)
            ShortTermMax = s.ShortTermLufs;

        if (s.RunningLra > 0.0)
        {
            LoudnessRange = s.RunningLra;
        }

        if (s.SModeHistogram != null)
        {
            SModeHistogram = s.SModeHistogram;
            SModeMaxCount = s.SModeMaxCount;
            LraLow = s.SModeLraLow;
            LraHigh = s.SModeLraHigh;
        }

        SamplePeakLeft = s.CurrentPeakLeftDb;
        SamplePeakRight = s.CurrentPeakRightDb;
        InstantPeakLeft = s.CurrentPeakLeftDb;
        InstantPeakRight = s.CurrentPeakRightDb;
        TruePeakLeft = s.MaxTruePeakLeftDb;
        TruePeakRight = s.MaxTruePeakRightDb;
        RmsLeft = s.CurrentRmsLeftDb;
        RmsRight = s.CurrentRmsRightDb;
        InstantRmsLeft = s.CurrentRmsLeftDb;
        InstantRmsRight = s.CurrentRmsRightDb;
        InstantPlr = s.RunningPlrDb;
        MidLevel = s.MidLevelDb;
        SideLevel = s.SideLevelDb;

        if (s.RunningPlrDb > 0.0)
        {
            Plr = s.RunningPlrDb;
        }
        else
        {
            double currentMaxPeak = Math.Max(s.CurrentPeakLeftDb, s.CurrentPeakRightDb);
            if (currentMaxPeak > -60.0 && s.RunningIntegratedLufs > -60.0)
            {
                Plr = Math.Max(0.0, currentMaxPeak - s.RunningIntegratedLufs);
            }
        }
        if (s.RunningInstantCrestDb > 0.0)
        {
            CrestFactor = s.RunningInstantCrestDb;
        }
        else if (s.RunningCrestDb > 0.0)
        {
            CrestFactor = s.RunningCrestDb;
        }

        PhaseCorrelation = s.Correlation;
        MidLevel = s.MidLevelDb;
        SideLevel = s.SideLevelDb;

        SpectrumMagnitudes = s.CumulativePeakSpectrumDb ?? s.InstantSpectrumDb;
        InstantSpectrumMagnitudes = s.InstantSpectrumDb;
        LinearSpectrum = s.LinearSpectrum;
        LogSpectrum = s.LogSpectrum;
        GoniometerPointsX = s.GoniometerPointsX;
        GoniometerPointsY = s.GoniometerPointsY;

        if (s.SpectrogramMax != null)
        {
            SpectrogramMax = s.SpectrogramMax;
            SpectrogramAvg = s.SpectrogramAvg;
            SpectrogramMin = s.SpectrogramMin;
            SpectrogramLogMax = s.SpectrogramLogMax;
            SpectrogramLogAvg = s.SpectrogramLogAvg;
            SpectrogramLogMin = s.SpectrogramLogMin;
            SpectrogramRowCount = s.SpectrogramRowCount;
        }

        if (s.PeakHistory != null)
            PeakHistory = s.PeakHistory;
        if (s.LoudnessHistory != null)
            LoudnessHistory = s.LoudnessHistory;
    }

    [RelayCommand]
    public void ToggleDawServer()
    {
        if (IsDawServerRunning)
        {
            _ = _dawServer.StopAsync();
            IsDawServerRunning = false;
            DawStatusText = "DAW TCP Server: Stopped";
        }
        else
        {
            _dawServer.Start();
            IsDawServerRunning = true;
            DawStatusText = "DAW TCP Server: Waiting on Port 8989...";
        }
    }

    [RelayCommand]
    public async Task ExportReportAsync(string targetFilePath)
    {
        if (CurrentReport == null)
            return;

        string ext = Path.GetExtension(targetFilePath).ToLowerInvariant();
        if (ext == ".json")
        {
            await ReportExporter.ExportToJsonAsync(CurrentReport, targetFilePath);
        }
        else if (ext == ".csv")
        {
            await ReportExporter.ExportToCsvAsync([CurrentReport], targetFilePath);
        }
        else
        {
            await ReportExporter.ExportToTextReportAsync(CurrentReport, targetFilePath);
        }
    }

    private void UpdateFromReport(FullAnalysisReport r, bool completed = true)
    {
        IntegratedLoudness = r.Loudness.IntegratedLoudness;
        MomentaryCurrent = -60.0;
        MomentaryMax = r.Loudness.MomentaryMax;
        ShortTermCurrent = -60.0;
        ShortTermMax = r.Loudness.ShortTermMax;
        LoudnessRange = r.Loudness.LoudnessRange;
        LraLow = r.Loudness.LraLow;
        LraHigh = r.Loudness.LraHigh;
        SModeHistogram = r.Loudness.SModeHistogram;
        SModeMaxCount = r.Loudness.SModeMaxCount;

        SamplePeakLeft = r.Levels.SamplePeakLeftDb;
        SamplePeakRight = r.Levels.SamplePeakRightDb;
        TruePeakLeft = r.Levels.TruePeakLeftDb;
        TruePeakRight = r.Levels.TruePeakRightDb;
        RmsLeft = r.Levels.RmsLeftDb;
        RmsRight = r.Levels.RmsRightDb;
        CrestFactor = r.Levels.CrestFactorDb;
        DynamicRange = r.Levels.DynamicRangeDb;
        Plr = r.Loudness.PlrAvgDb > 0.0 ? r.Loudness.PlrAvgDb : Math.Max(0.0, Math.Max(r.Levels.TruePeakLeftDb, r.Levels.TruePeakRightDb) - r.Loudness.IntegratedLoudness);

        PhaseCorrelation = r.Stereo.Correlation;
        MidLevel = r.Stereo.MidLevelDb;
        SideLevel = r.Stereo.SideLevelDb;

        // Reset live instantaneous meters to -60 dB (idle/finished)
        InstantPeakLeft = -60.0;
        InstantPeakRight = -60.0;
        InstantRmsLeft = -60.0;
        InstantRmsRight = -60.0;
        InstantPlr = 0.0;

        SpectrumMagnitudes = r.SpectrumMagnitudesDb;
        LinearSpectrum = r.LinearSpectrum;
        LogSpectrum = r.LogSpectrum;
        InstantSpectrumMagnitudes = null;
        if (r.PeakHistory != null && r.PeakHistory.Length > 0)
            PeakHistory = r.PeakHistory;
        if (r.LoudnessHistory != null && r.LoudnessHistory.Length > 0)
            LoudnessHistory = r.LoudnessHistory;
        if (r.SpectrogramMax != null)
        {
            SpectrogramMax = r.SpectrogramMax;
            SpectrogramAvg = r.SpectrogramAvg;
            SpectrogramMin = r.SpectrogramMin;
            SpectrogramLogMax = r.SpectrogramLogMax;
            SpectrogramLogAvg = r.SpectrogramLogAvg;
            SpectrogramLogMin = r.SpectrogramLogMin;
            SpectrogramRowCount = r.SpectrogramRowCount;
        }
        StereoDensityCloud = r.Stereo.DensityCloud;
        GoniometerPointsX = null;
        GoniometerPointsY = null;
        if (completed)
        {
            TrackProgress = 1.0;
            AnalysisProgress = 100.0;
        }
    }

    [RelayCommand]
    private void OpenUrl(string? url)
    {
        if (string.IsNullOrEmpty(url)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private static string GetAppVersion()
    {
        var assembly = typeof(MainViewModel).Assembly;
        var infoVer = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            int plusIndex = infoVer.IndexOf('+');
            string ver = plusIndex > 0 ? infoVer[..plusIndex] : infoVer;
            if (!string.IsNullOrWhiteSpace(ver) && ver != "1.0.0")
            {
                return ver.StartsWith('v') ? ver : $"v{ver}";
            }
        }
        var v = assembly.GetName().Version;
        if (v != null && (v.Major > 1 || (v.Major == 1 && (v.Minor > 0 || v.Build > 0))))
        {
            return $"v{v.Major}.{v.Minor}.{v.Build}";
        }
        return "v1.6.0";
    }
}
