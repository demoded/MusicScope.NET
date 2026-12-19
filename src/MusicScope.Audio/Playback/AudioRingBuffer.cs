using System;
using System.Threading;

namespace MusicScope.Audio.Playback;

/// <summary>
/// Thread-safe, allocation-free single-producer single-consumer (SPSC) ring buffer for interleaved float audio frames.
/// Uses acquire/release memory ordering so it is safe on both x64 and ARM64 architectures.
/// </summary>
public sealed class AudioRingBuffer
{
    private readonly float[] _buffer;
    private readonly int _capacityFrames;
    private readonly int _channelCount;

    // Frame indices in [0, _capacityFrames). One slot is kept empty to distinguish full from empty.
    private int _readFrame;
    private int _writeFrame;
    private int _isCompleted;

    public int CapacityFrames => _capacityFrames - 1;
    public int ChannelCount => _channelCount;

    public bool IsCompleted => Volatile.Read(ref _isCompleted) != 0;

    public int AvailableFrames
    {
        get
        {
            int write = Volatile.Read(ref _writeFrame);
            int read = Volatile.Read(ref _readFrame);
            int diff = write - read;
            return diff >= 0 ? diff : diff + _capacityFrames;
        }
    }

    public int FreeFrames => CapacityFrames - AvailableFrames;

    public AudioRingBuffer(int capacityFrames, int channelCount)
    {
        if (capacityFrames <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacityFrames), "Capacity must be positive.");
        if (channelCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(channelCount), "Channel count must be positive.");

        _channelCount = channelCount;
        _capacityFrames = capacityFrames + 1;
        _buffer = new float[_capacityFrames * channelCount];
    }

    /// <summary>
    /// Writes as many complete interleaved frames as fit without blocking.
    /// Returns the number of frames written.
    /// </summary>
    public int WriteFrames(ReadOnlySpan<float> interleavedSamples)
    {
        int inputFrames = interleavedSamples.Length / _channelCount;
        if (inputFrames <= 0)
            return 0;

        int write = _writeFrame;
        int read = Volatile.Read(ref _readFrame);

        int free = read - write - 1;
        if (free < 0) free += _capacityFrames;

        int framesToWrite = Math.Min(inputFrames, free);
        if (framesToWrite <= 0)
            return 0;

        int firstPartFrames = Math.Min(framesToWrite, _capacityFrames - write);
        int secondPartFrames = framesToWrite - firstPartFrames;

        int firstSamples = firstPartFrames * _channelCount;
        interleavedSamples.Slice(0, firstSamples).CopyTo(_buffer.AsSpan(write * _channelCount, firstSamples));

        if (secondPartFrames > 0)
        {
            int secondSamples = secondPartFrames * _channelCount;
            interleavedSamples.Slice(firstSamples, secondSamples).CopyTo(_buffer.AsSpan(0, secondSamples));
        }

        int nextWrite = write + framesToWrite;
        if (nextWrite >= _capacityFrames) nextWrite -= _capacityFrames;

        Volatile.Write(ref _writeFrame, nextWrite);
        return framesToWrite;
    }

    /// <summary>
    /// Reads up to <paramref name="destination"/>.Length / ChannelCount complete interleaved frames without blocking.
    /// Returns the number of frames read.
    /// </summary>
    public int ReadFrames(Span<float> destination)
    {
        int requestedFrames = destination.Length / _channelCount;
        if (requestedFrames <= 0)
            return 0;

        int read = _readFrame;
        int write = Volatile.Read(ref _writeFrame);

        int available = write - read;
        if (available < 0) available += _capacityFrames;

        int framesToRead = Math.Min(requestedFrames, available);
        if (framesToRead <= 0)
            return 0;

        int firstPartFrames = Math.Min(framesToRead, _capacityFrames - read);
        int secondPartFrames = framesToRead - firstPartFrames;

        int firstSamples = firstPartFrames * _channelCount;
        _buffer.AsSpan(read * _channelCount, firstSamples).CopyTo(destination.Slice(0, firstSamples));

        if (secondPartFrames > 0)
        {
            int secondSamples = secondPartFrames * _channelCount;
            _buffer.AsSpan(0, secondSamples).CopyTo(destination.Slice(firstSamples, secondSamples));
        }

        int nextRead = read + framesToRead;
        if (nextRead >= _capacityFrames) nextRead -= _capacityFrames;

        Volatile.Write(ref _readFrame, nextRead);
        return framesToRead;
    }

    /// <summary>
    /// Marks that no more frames will be written by the producer.
    /// </summary>
    public void CompleteWriting()
    {
        Volatile.Write(ref _isCompleted, 1);
    }

    /// <summary>
    /// Clears all buffered frames and resets completion state. Call only when producer and consumer are stopped.
    /// </summary>
    public void Reset()
    {
        Volatile.Write(ref _readFrame, 0);
        Volatile.Write(ref _writeFrame, 0);
        Volatile.Write(ref _isCompleted, 0);
    }
}
