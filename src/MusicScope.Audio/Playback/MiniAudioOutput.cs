using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Hexa.NET.MiniAudio;

namespace MusicScope.Audio.Playback;

/// <summary>
/// Cross-platform real-time audio output backed by miniaudio (WASAPI, CoreAudio, PulseAudio/ALSA/JACK).
/// Supports arbitrary PCM sample rates including DSD-decimated 176.4 kHz and 352.8 kHz streams
/// via miniaudio's built-in sample rate conversion when required by hardware.
/// </summary>
public sealed unsafe class MiniAudioOutput : IAudioOutput
{
    private readonly object _sync = new();
    private MaDevice* _device;
    private GCHandle _selfHandle;
    private AudioRenderCallback? _onRender;
    private int _channelCount;
    private bool _isInitialized;
    private bool _isRunning;
    private bool _disposed;

    public void Start(int sampleRate, int channelCount, AudioRenderCallback onRender)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channelCount);
        ArgumentNullException.ThrowIfNull(onRender);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopCore();

            _onRender = onRender;
            _channelCount = channelCount;
            _selfHandle = GCHandle.Alloc(this);

            MaDeviceConfig config = MiniAudio.DeviceConfigInit(MaDeviceType.Playback);
            config.Playback.Format = MaFormat.F32;
            config.Playback.Channels = (uint)channelCount;
            config.SampleRate = (uint)sampleRate;
            config.DataCallback = (delegate* unmanaged[Cdecl]<MaDevice*, void*, void*, uint, void>)&OnDeviceData;
            config.PUserData = GCHandle.ToIntPtr(_selfHandle).ToPointer();

            _device = (MaDevice*)NativeMemory.AllocZeroed((nuint)sizeof(MaDevice));

            MaResult initResult = MiniAudio.DeviceInit((MaContextPtr)null, &config, _device);
            if (initResult != MaResult.Success)
            {
                NativeMemory.Free(_device);
                _device = null;
                if (_selfHandle.IsAllocated) _selfHandle.Free();
                _onRender = null;
                throw new InvalidOperationException($"Failed to initialize audio playback device: {initResult}");
            }

            _isInitialized = true;

            MaResult startResult = MiniAudio.DeviceStart(_device);
            if (startResult != MaResult.Success)
            {
                StopCore();
                throw new InvalidOperationException($"Failed to start audio playback device: {startResult}");
            }

            _isRunning = true;
        }
    }

    public void Pause()
    {
        lock (_sync)
        {
            if (!_isInitialized || !_isRunning || _device == null)
                return;

            MiniAudio.DeviceStop(_device);
            _isRunning = false;
        }
    }

    public void Resume()
    {
        lock (_sync)
        {
            if (!_isInitialized || _isRunning || _device == null)
                return;

            MaResult result = MiniAudio.DeviceStart(_device);
            if (result != MaResult.Success)
                throw new InvalidOperationException($"Failed to resume audio playback device: {result}");

            _isRunning = true;
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            StopCore();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            _disposed = true;
            StopCore();
        }
    }

    private void StopCore()
    {
        if (_device != null)
        {
            if (_isInitialized)
            {
                if (_isRunning)
                {
                    MiniAudio.DeviceStop(_device);
                    _isRunning = false;
                }

                MiniAudio.DeviceUninit(_device);
                _isInitialized = false;
            }

            NativeMemory.Free(_device);
            _device = null;
        }

        if (_selfHandle.IsAllocated)
        {
            _selfHandle.Free();
        }

        _onRender = null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDeviceData(MaDevice* pDevice, void* pOutput, void* pInput, uint frameCount)
    {
        if (pDevice == null || pOutput == null || frameCount == 0 || pDevice->PUserData == null)
            return;

        GCHandle handle = GCHandle.FromIntPtr((IntPtr)pDevice->PUserData);
        if (handle.Target is not MiniAudioOutput self)
            return;

        int channels = self._channelCount;
        int sampleCount = checked((int)frameCount * channels);
        var outputSpan = new Span<float>(pOutput, sampleCount);

        var callback = self._onRender;
        if (callback != null)
        {
            try
            {
                callback(outputSpan, (int)frameCount, channels);
            }
            catch
            {
                outputSpan.Clear();
            }
        }
        else
        {
            outputSpan.Clear();
        }
    }
}
