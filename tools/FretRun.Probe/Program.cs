// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using FretRun.Audio;
using FretRun.Core;
using FretRun.Dsp;

namespace FretRun.Probe;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return 0;
        }

        string cmd = args[0].ToLowerInvariant();
        var options = ParseArgs(args.Skip(1).ToArray());

        return cmd switch
        {
            "devices" => CmdDevices(),
            "tune" => CmdTune(options),
            "onsets" => CmdOnsets(options),
            "record" => CmdRecord(options),
            "latency" => CmdLatency(options),
            _ => UnknownCommand(cmd)
        };
    }

    private static int CmdDevices()
    {
        Console.WriteLine("=== FretRun Audio Devices ===");
        var devices = AudioBackendFactory.ListAllDevices();
        if (devices.Count == 0)
        {
            if (OperatingSystem.IsLinux())
            {
                Console.WriteLine("No active Linux PulseAudio/PipeWire or ALSA capture devices were found.");
                Console.WriteLine("Tip: connect your USB audio interface and ensure PipeWire/PulseAudio (libpulse0) or ALSA (libasound2) is available.");
            }
            else
            {
                Console.WriteLine("No active Windows audio capture or ASIO devices were found.");
                Console.WriteLine("Tip: connect your USB audio interface or check Windows privacy settings for microphone access.");
            }

            return 0;
        }

        for (int i = 0; i < devices.Count; i++)
        {
            var d = devices[i];
            string defMark = d.IsDefault ? " [DEFAULT]" : "";
            Console.WriteLine($"[{i}] ({d.Backend,-15}) {d.Name}{defMark}");
            Console.WriteLine($"    Id: {d.Id} | InCh: {d.MaxInputChannels} | DefaultSR: {d.DefaultSampleRate} Hz");
        }

        return 0;
    }

    private static int CmdTune(Dictionary<string, string> opt)
    {
        var cfg = BuildConfig(opt);
        int seconds = GetInt(opt, "seconds", 30);

        Console.WriteLine($"Starting live tuner ({cfg.Backend}, ch={cfg.InputChannel}, duration={seconds}s). Press Ctrl+C to stop.");

        try
        {
            using var backend = AudioBackendFactory.Create(cfg.Backend);
            var rb = new SpscRingBuffer(65536);
            var proc = new RingCaptureProcessor(rb);
            backend.Start(cfg, proc);

            var tuner = new TunerEngine(backend.SampleRate, 4096);
            float[] chunk = new float[512];
            var end = DateTime.UtcNow.AddSeconds(seconds);

            while (DateTime.UtcNow < end)
            {
                int read = rb.Read(chunk);
                if (read > 0)
                {
                    tuner.PushSamples(chunk.AsSpan(0, read));
                    var r = tuner.Analyze();
                    if (r.HasSignal)
                    {
                        string bar = RenderCentsBar(r.Cents);
                        Console.Write($"\r  {r.NoteName,-4} {r.Hz,7:F2} Hz  {r.Cents,+6:F1}c  {bar}  ({r.RmsDb,5:F1} dB)   ");
                    }
                    else
                    {
                        Console.Write($"\r  --    waiting for signal... ({r.RmsDb,5:F1} dB)                         ");
                    }
                }
                else
                {
                    Thread.Sleep(10);
                }
            }

            Console.WriteLine();
            backend.Stop();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to start audio device: {ex.Message}");
            return 1;
        }
    }

    private static int CmdOnsets(Dictionary<string, string> opt)
    {
        var cfg = BuildConfig(opt);
        int seconds = GetInt(opt, "seconds", 20);
        Console.WriteLine($"Listening for guitar onsets ({cfg.Backend}, ch={cfg.InputChannel}, {seconds}s)...");

        try
        {
            using var backend = AudioBackendFactory.Create(cfg.Backend);
            var rb = new SpscRingBuffer(65536);
            var proc = new RingCaptureProcessor(rb);
            backend.Start(cfg, proc);

            var pipeline = new GuitarDspPipeline(backend.SampleRate);
            float[] hop = new float[pipeline.HopSize];
            long samplePos = 0;
            var end = DateTime.UtcNow.AddSeconds(seconds);

            while (DateTime.UtcNow < end)
            {
                if (rb.AvailableRead >= hop.Length)
                {
                    rb.Read(hop);
                    pipeline.ProcessHop(hop, samplePos, out _, out _, out bool hasNote, out var note);
                    if (hasNote && note.PitchHz > 0f)
                    {
                        double cents = MusicTheory.CentsFromMidi(note.PitchHz, note.NearestMidi);
                        Console.WriteLine(
                            $"{note.OnsetTimeSec,8:F3}s  onset  {MusicTheory.MidiToNoteName(note.NearestMidi),-4} {cents,+5:F1}c  " +
                            $"({note.PitchHz,6:F1} Hz, conf={note.PitchConfidence:F2}, lat={note.ConfirmationLatencyMs:F1}ms)");
                    }

                    samplePos += hop.Length;
                }
                else
                {
                    Thread.Sleep(2);
                }
            }

            backend.Stop();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to start audio device: {ex.Message}");
            return 1;
        }
    }

    private static int CmdRecord(Dictionary<string, string> opt)
    {
        var cfg = BuildConfig(opt);
        int seconds = GetInt(opt, "seconds", 10);
        string outPath = opt.TryGetValue("out", out var p) ? p : "session_di.wav";

        Console.WriteLine($"Recording {seconds}s mono DI from {cfg.Backend} ch={cfg.InputChannel} -> {outPath}");
        try
        {
            using var backend = AudioBackendFactory.Create(cfg.Backend);
            var rb = new SpscRingBuffer(131072);
            var proc = new RingCaptureProcessor(rb);
            backend.Start(cfg, proc);

            int targetSamples = backend.SampleRate * seconds;
            var recorded = new List<float>(targetSamples);
            float[] chunk = new float[1024];
            var deadline = DateTime.UtcNow.AddSeconds(seconds + 2);

            while (recorded.Count < targetSamples && DateTime.UtcNow < deadline)
            {
                int read = rb.Read(chunk);
                if (read > 0)
                {
                    for (int i = 0; i < read && recorded.Count < targetSamples; i++)
                    {
                        recorded.Add(chunk[i]);
                    }
                }
                else
                {
                    Thread.Sleep(5);
                }
            }

            backend.Stop();
            WavFileHelper.WriteMonoFloatWav(outPath, recorded.ToArray(), backend.SampleRate);
            Console.WriteLine($"Saved {recorded.Count} samples ({recorded.Count / (double)backend.SampleRate:F2}s) at {backend.SampleRate} Hz.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Recording failed: {ex.Message}");
            return 1;
        }
    }

    private static int CmdLatency(Dictionary<string, string> opt)
    {
        var cfg = BuildConfig(opt);
        Console.WriteLine("Loopback latency test: connect audio interface Output -> Input with a patch cable.");
        try
        {
            using var backend = AudioBackendFactory.Create(cfg.Backend);
            int sr = cfg.SampleRate;
            int totalSamples = sr * 2;
            int pulseAt = sr / 2;
            var loopbackProc = new LoopbackPulseProcessor(totalSamples, pulseAt);
            backend.Start(cfg, loopbackProc);

            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (!loopbackProc.IsDone && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(20);
            }

            backend.Stop();
            var (lagSamples, lagMs, peak) = LatencyCalibrator.MeasureLoopbackImpulse(loopbackProc.Recorded, pulseAt, backend.SampleRate);
            if (lagSamples < 0)
            {
                Console.WriteLine($"No loopback pulse detected (peak={peak:F4}). Check cable and input gain.");
                return 1;
            }

            Console.WriteLine($"Measured round-trip latency: {lagMs:F2} ms ({lagSamples} samples @ {backend.SampleRate} Hz, peak={peak:F3})");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Latency test failed: {ex.Message}");
            return 1;
        }
    }

    private static string RenderCentsBar(float cents)
    {
        const int width = 21;
        int center = width / 2;
        int pos = Math.Clamp(center + (int)MathF.Round(cents / 5f), 0, width - 1);
        char[] chars = new char[width];
        for (int i = 0; i < width; i++)
        {
            chars[i] = i == center ? '|' : '-';
        }

        chars[pos] = MathF.Abs(cents) <= 3f ? '*' : '#';
        return "[" + new string(chars) + "]";
    }

    private static AudioConfig BuildConfig(Dictionary<string, string> opt)
    {
        var defaultBackend = AudioBackendDefaults.DefaultLiveBackend;
        var backend = opt.TryGetValue("backend", out var b) ? b.ToLowerInvariant() switch
        {
            "asio" => AudioBackendType.Asio,
            "wasapi-exclusive" or "exclusive" => AudioBackendType.WasapiExclusive,
            "wasapi" or "wasapi-shared" => AudioBackendType.WasapiShared,
            "pulse" or "pulseaudio" or "pipewire" => AudioBackendType.PulseAudio,
            "alsa" => AudioBackendType.Alsa,
            _ => defaultBackend
        } : defaultBackend;

        opt.TryGetValue("device", out string? deviceId);
        int channel = GetInt(opt, "channel", 0);
        int sr = GetInt(opt, "sr", 48000);
        int buf = GetInt(opt, "buffer", 128);
        return new AudioConfig(backend, deviceId, channel, sr, buf);
    }

    private static int GetInt(Dictionary<string, string> opt, string key, int def) =>
        opt.TryGetValue(key, out var v) && int.TryParse(v, CultureInfo.InvariantCulture, out int parsed) ? parsed : def;

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                string key = args[i][2..];
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    dict[key] = args[++i];
                }
                else
                {
                    dict[key] = "true";
                }
            }
        }

        return dict;
    }

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine($"Unknown command: '{cmd}'");
        PrintUsage();
        return 1;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            FretRun.Probe — Audio & DSP hardware diagnostic CLI

            Commands:
              devices                             List audio input devices (Windows: WASAPI/ASIO, Linux: PulseAudio/PipeWire/ALSA)
              tune     [--backend pulse|alsa|wasapi|asio] [--device ID] [--channel 0] [--seconds 30]
              onsets   [--backend pulse|alsa|wasapi|asio] [--device ID] [--channel 0] [--seconds 20]
              record   [--backend pulse|alsa|wasapi|asio] [--channel 0] [--seconds 10] [--out file.wav]
              latency  [--backend pulse|alsa|wasapi|asio] [--channel 0]
            """);
    }

    private sealed class RingCaptureProcessor(SpscRingBuffer ring) : IAudioProcessor
    {
        public void Process(ReadOnlySpan<float> input, Span<float> output, long samplePos)
        {
            ring.Write(input);
            output.Clear();
        }
    }

    private sealed class LoopbackPulseProcessor(int totalSamples, int pulseAtSample) : IAudioProcessor
    {
        public float[] Recorded { get; } = new float[totalSamples];
        private int _pos;
        public bool IsDone => Volatile.Read(ref _pos) >= totalSamples;

        public void Process(ReadOnlySpan<float> input, Span<float> output, long samplePos)
        {
            int cur = _pos;
            int frames = input.Length;
            for (int i = 0; i < frames; i++)
            {
                int idx = cur + i;
                if (idx < Recorded.Length)
                {
                    Recorded[idx] = input[i];
                }

                float pulse = (idx >= pulseAtSample && idx < pulseAtSample + 8) ? 0.8f : 0f;
                if (i * 2 + 1 < output.Length)
                {
                    output[i * 2] = pulse;
                    output[i * 2 + 1] = pulse;
                }
            }

            Volatile.Write(ref _pos, cur + frames);
        }
    }
}
