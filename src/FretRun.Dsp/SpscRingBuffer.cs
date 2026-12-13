// SPDX-License-Identifier: GPL-3.0-or-later

namespace FretRun.Dsp;

/// <summary>
/// Lock-free Single-Producer Single-Consumer (SPSC) ring buffer for real-time audio transfer
/// between the audio callback thread (producer) and the DSP thread (consumer).
/// Zero allocations after construction.
/// </summary>
public sealed class SpscRingBuffer
{
    private readonly float[] _buffer;
    private readonly int _mask;
    private int _writeIndex;
    private int _readIndex;

    public SpscRingBuffer(int minCapacity)
    {
        int cap = 1;
        while (cap < Math.Max(256, minCapacity))
        {
            cap <<= 1;
        }

        _buffer = new float[cap];
        _mask = cap - 1;
    }

    public int Capacity => _buffer.Length - 1;

    public int AvailableRead
    {
        get
        {
            int w = Volatile.Read(ref _writeIndex);
            int r = Volatile.Read(ref _readIndex);
            return (w - r) & _mask;
        }
    }

    public int AvailableWrite => Capacity - AvailableRead;

    /// <summary>
    /// Called strictly by the producer (audio thread). Returns the number of samples written.
    /// </summary>
    public int Write(ReadOnlySpan<float> data)
    {
        int w = Volatile.Read(ref _writeIndex);
        int r = Volatile.Read(ref _readIndex);
        int free = ((r - w - 1) & _mask);
        int toWrite = Math.Min(data.Length, free);

        if (toWrite <= 0)
        {
            return 0;
        }

        int firstPart = Math.Min(toWrite, _buffer.Length - w);
        data[..firstPart].CopyTo(_buffer.AsSpan(w, firstPart));

        int remaining = toWrite - firstPart;
        if (remaining > 0)
        {
            data.Slice(firstPart, remaining).CopyTo(_buffer.AsSpan(0, remaining));
        }

        Volatile.Write(ref _writeIndex, (w + toWrite) & _mask);
        return toWrite;
    }

    /// <summary>
    /// Called strictly by the consumer (DSP thread). Returns the number of samples read.
    /// </summary>
    public int Read(Span<float> destination)
    {
        int w = Volatile.Read(ref _writeIndex);
        int r = Volatile.Read(ref _readIndex);
        int avail = (w - r) & _mask;
        int toRead = Math.Min(destination.Length, avail);

        if (toRead <= 0)
        {
            return 0;
        }

        int firstPart = Math.Min(toRead, _buffer.Length - r);
        _buffer.AsSpan(r, firstPart).CopyTo(destination[..firstPart]);

        int remaining = toRead - firstPart;
        if (remaining > 0)
        {
            _buffer.AsSpan(0, remaining).CopyTo(destination.Slice(firstPart, remaining));
        }

        Volatile.Write(ref _readIndex, (r + toRead) & _mask);
        return toRead;
    }

    public void Clear()
    {
        int w = Volatile.Read(ref _writeIndex);
        Volatile.Write(ref _readIndex, w);
    }
}
