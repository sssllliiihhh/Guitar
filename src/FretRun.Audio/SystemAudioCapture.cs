// SPDX-License-Identifier: GPL-3.0-or-later

using NAudio.Wave;

namespace FretRun.Audio;

public static class SystemAudioCapture
{
    public const int Seconds = 6;

    public static async Task<(float[] Samples, int SampleRate)> ListenAsync(CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();

        await using var recorder = new WasapiRecorderBuilder().WithLoopbackCapture().Build();
        var format = recorder.WaveFormat;
        int rate = format.SampleRate;
        var mono = new float[rate * Seconds];
        var right = new float[rate];
        int count = 0;

        // An idle render device may never send a packet, even a silent one.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(Seconds));
        try
        {
            await foreach (var packet in recorder.CaptureAsync(timeout.Token))
            {
                var data = packet.Data.Span;
                while (!data.IsEmpty && count < mono.Length)
                {
                    var output = mono.AsSpan(count, Math.Min(right.Length, mono.Length - count));
                    int frames = DecodeMono(data, format, output, right);
                    if (frames == 0) throw new NotSupportedException($"Формат звука Windows: {format}");
                    count += frames;
                    data = data[(frames * format.BlockAlign)..];
                }
                if (count == mono.Length) break;
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }

        token.ThrowIfCancellationRequested();
        return (mono, rate);
    }

    internal static int DecodeMono(ReadOnlySpan<byte> data, WaveFormat format, Span<float> output, Span<float> right)
    {
        int frames = WasapiBackend.DecodeSelectedChannel(data, format, 0, output);
        if (format.Channels > 1)
        {
            WasapiBackend.DecodeSelectedChannel(data, format, 1, right[..frames]);
            for (int i = 0; i < frames; i++)
                output[i] = (output[i] + right[i]) * .5f;
        }
        return frames;
    }
}
