// SPDX-License-Identifier: GPL-3.0-or-later

namespace FretRun.Dsp;

/// <summary>
/// Allocation-free in-place radix-2 Cooley-Tukey FFT with precomputed twiddle factors and Hann window.
/// </summary>
public sealed class Radix2Fft
{
    private readonly int _size;
    private readonly int _bits;
    private readonly int[] _bitReverse;
    private readonly float[] _cosTable;
    private readonly float[] _sinTable;
    private readonly float[] _hannWindow;

    public Radix2Fft(int size)
    {
        if (size < 2 || (size & (size - 1)) != 0)
        {
            throw new ArgumentException("FFT size must be a power of 2 >= 2.", nameof(size));
        }

        _size = size;
        _bits = (int)Math.Log2(size);
        _bitReverse = new int[size];
        _cosTable = new float[size / 2];
        _sinTable = new float[size / 2];
        _hannWindow = new float[size];

        for (int i = 0; i < size; i++)
        {
            int rev = 0;
            int x = i;
            for (int b = 0; b < _bits; b++)
            {
                rev = (rev << 1) | (x & 1);
                x >>= 1;
            }

            _bitReverse[i] = rev;
            _hannWindow[i] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / (size - 1)));
        }

        for (int i = 0; i < size / 2; i++)
        {
            double angle = -2.0 * Math.PI * i / size;
            _cosTable[i] = (float)Math.Cos(angle);
            _sinTable[i] = (float)Math.Sin(angle);
        }
    }

    public int Size => _size;

    public void ApplyHannWindow(ReadOnlySpan<float> input, Span<float> realOut, Span<float> imagOut)
    {
        int copyLen = Math.Min(input.Length, _size);
        for (int i = 0; i < copyLen; i++)
        {
            realOut[i] = input[i] * _hannWindow[i];
            imagOut[i] = 0f;
        }

        for (int i = copyLen; i < _size; i++)
        {
            realOut[i] = 0f;
            imagOut[i] = 0f;
        }
    }

    /// <summary>
    /// Applies a Hann window of length input.Length and zero-pads the rest up to FFT size.
    /// Ideal for high-resolution spectral peak picking (e.g., 4096 samples zero-padded to 8192).
    /// </summary>
    public void ApplyWindowAndZeroPad(ReadOnlySpan<float> input, Span<float> realOut, Span<float> imagOut)
    {
        int n = Math.Min(input.Length, _size);
        float denom = Math.Max(1, n - 1);
        for (int i = 0; i < n; i++)
        {
            float w = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / denom));
            realOut[i] = input[i] * w;
            imagOut[i] = 0f;
        }

        for (int i = n; i < _size; i++)
        {
            realOut[i] = 0f;
            imagOut[i] = 0f;
        }
    }

    public void Forward(Span<float> real, Span<float> imag)
    {
        // Bit-reversal permutation
        for (int i = 0; i < _size; i++)
        {
            int j = _bitReverse[i];
            if (j > i)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imag[i], imag[j]) = (imag[j], imag[i]);
            }
        }

        // Iterative butterfly stages
        for (int len = 2; len <= _size; len <<= 1)
        {
            int half = len >> 1;
            int step = _size / len;
            for (int start = 0; start < _size; start += len)
            {
                int tableIdx = 0;
                for (int k = 0; k < half; k++)
                {
                    float cos = _cosTable[tableIdx];
                    float sin = _sinTable[tableIdx];
                    tableIdx += step;

                    int i1 = start + k;
                    int i2 = i1 + half;

                    float r2 = real[i2];
                    float im2 = imag[i2];

                    float tr = r2 * cos - im2 * sin;
                    float ti = r2 * sin + im2 * cos;

                    real[i2] = real[i1] - tr;
                    imag[i2] = imag[i1] - ti;
                    real[i1] += tr;
                    imag[i1] += ti;
                }
            }
        }
    }

    public void ComputeMagnitude(ReadOnlySpan<float> real, ReadOnlySpan<float> imag, Span<float> magnitudes)
    {
        int bins = Math.Min(magnitudes.Length, (_size / 2) + 1);
        for (int i = 0; i < bins; i++)
        {
            float r = real[i];
            float im = imag[i];
            magnitudes[i] = MathF.Sqrt(r * r + im * im);
        }
    }
}
