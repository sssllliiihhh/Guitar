// SPDX-License-Identifier: GPL-3.0-or-later

namespace FretRun.TestKit;

/// <summary>
/// Original and public-domain alphaTex test fixtures (CC BY-SA 4.0).
/// Zero copyrighted transcriptions.
/// </summary>
public static class AlphaTexFixtures
{
    public const string OpenStringsWarmup = """
        \title "Open Strings Warmup"
        \artist "FretRun Exercises"
        \tempo 100
        .
        :4 0.6 0.5 0.4 0.3 | 0.2 0.1 0.2 0.3 | 0.4 0.5 0.6 r
        """;

    public const string OdeToJoy = """
        \title "Ode to Joy (Public Domain)"
        \artist "Ludwig van Beethoven"
        \tempo 112
        .
        :4 0.1 0.1 1.1 3.1 | 3.1 1.1 0.1 3.2 | 1.2 1.2 3.2 0.1 | 0.1 3.2 3.2 r |
        0.1 0.1 1.1 3.1 | 3.1 1.1 0.1 3.2 | 1.2 1.2 3.2 0.1 | 3.2 1.2 1.2 r
        """;

    public const string PentatonicRun = """
        \title "A Minor Pentatonic Scale"
        \artist "FretRun Exercises"
        \tempo 108
        .
        :4 5.6 8.6 5.5 7.5 | 5.4 7.4 5.3 7.3 | 5.2 8.2 5.1 8.1 | 5.1 8.2 7.3 5.4
        """;

    public const string BasicChordsProgression = """
        \title "Campfire Chords (Em - C - G - D)"
        \artist "FretRun Exercises"
        \tempo 92
        .
        :2 (0.6 2.5 2.4 0.3 0.2 0.1) (0.6 2.5 2.4 0.3 0.2 0.1) |
        (3.5 2.4 0.3 1.2 0.1) (3.5 2.4 0.3 1.2 0.1) |
        (3.6 2.5 0.4 0.3 0.2 3.1) (3.6 2.5 0.4 0.3 0.2 3.1) |
        (0.4 2.3 3.2 2.1) (0.4 2.3 3.2 2.1)
        """;

    public const string PowerChordsRiff = """
        \title "Drop D Power Riff"
        \artist "FretRun Exercises"
        \tempo 116
        \tuning E4 B3 G3 D3 A2 D2
        .
        :4 (0.6 0.5) (0.6 0.5) (3.6 3.5) (5.6 5.5) |
        (0.6 0.5) (0.6 0.5) (6.6 6.5) (5.6 5.5) |
        (0.6 0.5) (0.6 0.5) (3.6 3.5) (5.6 5.5) |
        (3.6 3.5) (0.6 0.5) (0.6 0.5) r
        """;

    public const string TempoChangeEtude = """
        \title "Tempo Shift Etude"
        \artist "FretRun Exercises"
        \tempo 100
        .
        :4 0.6 2.6 3.6 5.6 | \tempo 140 5.5 7.5 8.5 10.5 | \ts 3 4 5.4 7.4 9.4
        """;

    public const string CapoStudy = """
        \title "Capo 2 Arpeggio"
        \artist "FretRun Exercises"
        \tempo 96
        \capo 2
        .
        :4 0.6 2.5 2.4 0.3 | 0.2 0.1 0.2 0.3
        """;

    public const string TechniquesShowcase = """
        \title "Techniques Showcase"
        \artist "FretRun Exercises"
        \tempo 90
        .
        :2 5.3{b (0 4)} 7.3{v} | 5.4{sl} 7.4 7.3{h} 9.3
        """;
}
