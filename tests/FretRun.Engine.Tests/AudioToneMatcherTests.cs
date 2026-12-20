// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Audio;
using FretRun.Core;
using NAudio.Wave;
using Xunit;

namespace FretRun.Engine.Tests;

public class AudioToneMatcherTests
{
    [Theory]
    [InlineData(0, AmpModel.CleanTwin, CabinetModel.Cab1x12Combo)]
    [InlineData(6, AmpModel.BluesTweed, CabinetModel.Cab2x12Open)]
    [InlineData(12, AmpModel.BritishCrunch, CabinetModel.Cab4x12Vintage30)]
    public void MatchesDemoRig(int offset, AmpModel amp, CabinetModel cabinet)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "../../../../../docs/electric-guitar.wav");
        using var reader = new WaveFileReader(path);
        var format = reader.WaveFormat;
        reader.Position = offset * format.AverageBytesPerSecond;
        var data = new byte[5 * format.AverageBytesPerSecond];
        reader.ReadExactly(data);
        var mono = new float[5 * format.SampleRate];
        Assert.Equal(mono.Length, SystemAudioCapture.DecodeMono(data, format, mono, new float[mono.Length]));
        var result = AudioToneMatcher.Match(mono, format.SampleRate);
        Assert.NotNull(result);
        var matches = result.ClosestPresets;
        Assert.Equal(3, matches.Distinct().Count());
        Assert.Equal(amp, matches[0].Amp);
        Assert.Equal(cabinet, matches[0].Cabinet);
        var adjusted = result.Adjusted;
        Assert.Equal(matches[0].Id, adjusted.Id);
        Assert.Equal(matches[0].OutputGain, adjusted.OutputGain);
        Assert.NotEqual(matches[0], adjusted);
        Assert.NotEqual(matches[0].GetPedalboard().ToArray(), adjusted.GetPedalboard().ToArray());
        if (offset == 0)
        {
            var quieter = AudioToneMatcher.Match(mono.Select(x => x * .1f).ToArray(), format.SampleRate);
            Assert.Equal(adjusted, quieter?.Adjusted);
        }
    }

    [Fact]
    public void IgnoresSilenceAndBriefNotifications()
    {
        var samples = new float[44100 * 6];
        Assert.Null(AudioToneMatcher.Match(samples, 44100));
        for (int i = 0; i < 22050; i++)
            samples[i] = .1f * MathF.Sin(i * .1f);
        Assert.Null(AudioToneMatcher.Match(samples, 44100));
    }

    [Fact]
    public void MixesBothFloatChannelsWithinDestinationBounds()
    {
        float[] stereo = [0, .5f, .75f, -.25f, 1, 1];
        var data = System.Runtime.InteropServices.MemoryMarshal.AsBytes(stereo.AsSpan());
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        float[] mono = new float[2];
        Assert.Equal(2, SystemAudioCapture.DecodeMono(data, format, mono, new float[2]));
        Assert.Equal(new[] { .25f, .25f }, mono);
    }
}
