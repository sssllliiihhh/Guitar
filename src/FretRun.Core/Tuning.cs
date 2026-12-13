// SPDX-License-Identifier: GPL-3.0-or-later

namespace FretRun.Core;

/// <summary>
/// Guitar tuning definition.
/// Convention: index 0 is the lowest-pitched string (e.g., 6th string E2 = MIDI 40),
/// index (Count - 1) is the highest-pitched string (e.g., 1st string E4 = MIDI 64).
/// </summary>
public sealed record Tuning(int[] OpenStringMidi, int Capo = 0, string Name = "E Standard")
{
    public int StringCount => OpenStringMidi.Length;

    /// <summary>
    /// Computes the sounding MIDI note for a given 0-based string index (0 = lowest) and fret.
    /// </summary>
    public int GetMidi(int stringIndex, int fret)
    {
        if ((uint)stringIndex >= (uint)OpenStringMidi.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(stringIndex), $"String index {stringIndex} out of range 0..{OpenStringMidi.Length - 1}.");
        }

        return OpenStringMidi[stringIndex] + Capo + fret;
    }

    /// <summary>
    /// Converts 0-based lowest-first string index to standard guitar string number (6 = lowest, 1 = highest).
    /// </summary>
    public int ToDisplayStringNumber(int stringIndex) => OpenStringMidi.Length - stringIndex;

    /// <summary>
    /// Converts standard 1-based guitar string number (1 = highest, 6 = lowest) to 0-based lowest-first index.
    /// </summary>
    public int FromDisplayStringNumber(int displayStringNumber) => OpenStringMidi.Length - displayStringNumber;

    public static Tuning EStandard { get; } = new([40, 45, 50, 55, 59, 64], 0, "E Standard");
    public static Tuning EbStandard { get; } = new([39, 44, 49, 54, 58, 63], 0, "Eb Standard (Half-Step Down)");
    public static Tuning DStandard { get; } = new([38, 43, 48, 53, 57, 62], 0, "D Standard");
    public static Tuning DropD { get; } = new([38, 45, 50, 55, 59, 64], 0, "Drop D");
    public static Tuning DropDb { get; } = new([37, 44, 49, 54, 58, 63], 0, "Drop Db / C#");
    public static Tuning DropC { get; } = new([36, 43, 48, 53, 57, 62], 0, "Drop C");
    public static Tuning OpenG { get; } = new([38, 43, 50, 55, 59, 62], 0, "Open G");
    public static Tuning Dadgad { get; } = new([38, 45, 50, 55, 57, 62], 0, "DADGAD");

    public static IReadOnlyList<Tuning> Presets { get; } =
    [
        EStandard,
        EbStandard,
        DStandard,
        DropD,
        DropDb,
        DropC,
        OpenG,
        Dadgad
    ];
}

/// <summary>
/// Pitch and note conversion helpers (A4 = 440 Hz, equal temperament).
/// </summary>
public static class MusicTheory
{
    private static readonly string[] NoteNames = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];

    public static double MidiToHz(double midi) => 440.0 * Math.Pow(2.0, (midi - 69.0) / 12.0);

    public static double HzToMidi(double hz) => hz > 0.0 ? 69.0 + 12.0 * Math.Log2(hz / 440.0) : 0.0;

    public static double CentsDifference(double actualHz, double targetHz)
    {
        if (actualHz <= 0.0 || targetHz <= 0.0)
        {
            return double.NaN;
        }

        return 1200.0 * Math.Log2(actualHz / targetHz);
    }

    public static double CentsFromMidi(double actualHz, int targetMidi) =>
        CentsDifference(actualHz, MidiToHz(targetMidi));

    public static string MidiToNoteName(int midi)
    {
        int noteIndex = ((midi % 12) + 12) % 12;
        int octave = (midi / 12) - 1;
        return $"{NoteNames[noteIndex]}{octave}";
    }

    public static string MidiToPitchClass(int midi)
    {
        int noteIndex = ((midi % 12) + 12) % 12;
        return NoteNames[noteIndex];
    }

    public static int ParseNoteName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Note name cannot be empty.", nameof(name));
        }

        string trimmed = name.Trim();
        int idx = 0;
        char letter = char.ToUpperInvariant(trimmed[idx++]);
        int semitone = letter switch
        {
            'C' => 0,
            'D' => 2,
            'E' => 4,
            'F' => 5,
            'G' => 7,
            'A' => 9,
            'B' => 11,
            _ => throw new FormatException($"Unknown note letter '{letter}' in '{name}'.")
        };

        if (idx < trimmed.Length && (trimmed[idx] == '#' || trimmed[idx] == 'b'))
        {
            semitone += trimmed[idx++] == '#' ? 1 : -1;
        }

        if (!int.TryParse(trimmed[idx..], out int octave))
        {
            throw new FormatException($"Invalid octave in note name '{name}'.");
        }

        return (octave + 1) * 12 + semitone;
    }
}
