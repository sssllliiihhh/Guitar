// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;
using NAudio.Wave;

namespace FretRun.Audio;

/// <summary>
/// Factory and device discovery across all supported audio backends.
/// </summary>
public static class AudioBackendFactory
{
    public static IAudioBackend Create(AudioBackendType type) => type switch
    {
        AudioBackendType.WasapiShared => new WasapiBackend(exclusive: false),
        AudioBackendType.WasapiExclusive => new WasapiBackend(exclusive: true),
        AudioBackendType.Asio => new AsioBackend(),
        AudioBackendType.PulseAudio => new PulseAudioBackend(),
        AudioBackendType.Alsa => new AlsaBackend(),
        AudioBackendType.File => new FileBackend([], 48000),
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    public static IReadOnlyList<AudioDeviceInfo> ListAllDevices()
    {
        var all = new List<AudioDeviceInfo>();
        if (OperatingSystem.IsWindows())
        {
            using var wasapi = new WasapiBackend(false);
            all.AddRange(wasapi.ListDevices());

            using var asio = new AsioBackend();
            all.AddRange(asio.ListDevices());
        }
        else if (OperatingSystem.IsLinux())
        {
            using var pulse = new PulseAudioBackend();
            all.AddRange(pulse.ListDevices());

            using var alsa = new AlsaBackend();
            all.AddRange(alsa.ListDevices());
        }

        return all;
    }
}

/// <summary>
/// Helper for reading and writing mono float32 WAV files (used by Probe record &amp; DspBench).
/// </summary>
public static class WavFileHelper
{
    public static void WriteMonoFloatWav(string path, ReadOnlySpan<float> samples, int sampleRate)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".");
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1));
        float[] chunk = new float[4096];
        int pos = 0;
        while (pos < samples.Length)
        {
            int count = Math.Min(chunk.Length, samples.Length - pos);
            samples.Slice(pos, count).CopyTo(chunk);
            writer.WriteSamples(chunk, 0, count);
            pos += count;
        }
    }

    public static (float[] Samples, int SampleRate) ReadMonoFloatWav(string path)
    {
        using var reader = new WaveFileReader(path);
        var sp = reader.ToSampleProvider();
        int sr = sp.WaveFormat.SampleRate;
        int ch = sp.WaveFormat.Channels;
        var list = new List<float>();
        float[] buf = new float[4096 * ch];
        int read;
        while ((read = sp.Read(buf.AsSpan())) > 0)
        {
            for (int i = 0; i < read; i += ch)
            {
                list.Add(buf[i]);
            }
        }

        return (list.ToArray(), sr);
    }
}

/// <summary>
/// Input/video latency calibration and hardware loopback round-trip delay estimator.
/// </summary>
public static class LatencyCalibrator
{
    /// <summary>
    /// Computes median input offset in milliseconds given expected metronome click timestamps
    /// and detected muted-strum onset timestamps.
    /// </summary>
    public static double ComputeMedianOffsetMs(ReadOnlySpan<double> clickTimesSec, ReadOnlySpan<double> detectedOnsetTimesSec)
    {
        var offsets = new List<double>();
        for (int i = 0; i < clickTimesSec.Length; i++)
        {
            double click = clickTimesSec[i];
            double bestErr = double.MaxValue;
            double signedErr = 0.0;

            for (int j = 0; j < detectedOnsetTimesSec.Length; j++)
            {
                double diff = detectedOnsetTimesSec[j] - click;
                if (Math.Abs(diff) < bestErr && Math.Abs(diff) <= 0.25)
                {
                    bestErr = Math.Abs(diff);
                    signedErr = diff;
                }
            }

            if (bestErr <= 0.25)
            {
                offsets.Add(signedErr * 1000.0);
            }
        }

        if (offsets.Count == 0)
        {
            return 0.0;
        }

        offsets.Sort();
        return offsets[offsets.Count / 2];
    }

    /// <summary>
    /// Estimates round-trip sample lag between an emitted loopback pulse (emittedAtSample)
    /// and the recorded mono input buffer using peak energy detection.
    /// </summary>
    public static (int LagSamples, double LagMs, float PeakAmplitude) MeasureLoopbackImpulse(
        ReadOnlySpan<float> recordedInput,
        int emittedAtSample,
        int sampleRate,
        int maxSearchMs = 200)
    {
        int start = Math.Clamp(emittedAtSample, 0, recordedInput.Length);
        int end = Math.Min(recordedInput.Length, start + (int)(sampleRate * (maxSearchMs / 1000.0)));

        int peakIdx = -1;
        float peakAmp = 0f;
        for (int i = start; i < end; i++)
        {
            float a = MathF.Abs(recordedInput[i]);
            if (a > peakAmp)
            {
                peakAmp = a;
                peakIdx = i;
            }
        }

        if (peakIdx < 0 || peakAmp < 0.03f)
        {
            return (-1, -1.0, peakAmp);
        }

        int lag = peakIdx - emittedAtSample;
        return (lag, (lag * 1000.0) / sampleRate, peakAmp);
    }
}
