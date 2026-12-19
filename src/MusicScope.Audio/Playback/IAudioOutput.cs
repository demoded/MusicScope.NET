using System;

namespace MusicScope.Audio.Playback;

/// <summary>
/// Callback invoked on the audio output thread to fill <paramref name="outputBuffer"/>
/// with <paramref name="frameCount"/> interleaved 32-bit float frames.
/// </summary>
public delegate void AudioRenderCallback(Span<float> outputBuffer, int frameCount, int channelCount);

/// <summary>
/// Cross-platform real-time audio output abstraction.
/// </summary>
public interface IAudioOutput : IDisposable
{
    /// <summary>
    /// Opens and starts audio playback for the specified stream format.
    /// </summary>
    void Start(int sampleRate, int channelCount, AudioRenderCallback onRender);

    /// <summary>
    /// Pauses audio playback without closing the device.
    /// </summary>
    void Pause();

    /// <summary>
    /// Resumes paused audio playback.
    /// </summary>
    void Resume();

    /// <summary>
    /// Stops audio playback and releases the audio device.
    /// </summary>
    void Stop();
}
