// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;

namespace FretRun.App.ViewModels;

// Six positions from the thickest string to the thinnest. '-' = muted, '0' = open.
public sealed record ExerciseCard(string Name, string Caption, string Frets, string Fingers)
{
    public int[] Midi { get; } = Frets.Select((f, i) => f == '-' ? -1 : Tuning.EStandard.GetMidi(i, f - '0'))
        .Where(m => m >= 0).ToArray();

    public string Instruction => Midi.Length == 1 ? "Извлеките одну ноту."
        : $"Сыграйте с {6 - Frets.IndexOfAnyInRange('0', '9')}-й по {6 - Frets.LastIndexOfAnyInRange('0', '9')}-ю струну.";

    public ChartEvent Strum(double duration)
    {
        var notes = Frets.Select((f, i) => (Fret: f - '0', Index: i)).Where(s => s.Fret >= 0)
            .Select(s => new ChartNote(0, duration, s.Index, s.Fret, Tuning.EStandard.GetMidi(s.Index, s.Fret), [])).ToArray();
        return new ChartEvent(0, 0, duration, notes, Name, 0, 0);
    }

    public Song Example()
    {
        var strum = Strum(1.4);
        var notes = strum.Notes;
        var events = new List<ChartEvent>();
        double start = 0;
        if (notes.Length > 1)
        {
            foreach (var note in notes)
            {
                events.Add(new(events.Count, start, .32, [note with { TimeSec = start, DurationSec = .32 }], null, 0, events.Count));
                start += .32;
            }
            start += .2;
        }
        events.Add(strum with { Index = events.Count, TimeSec = start, MeasureIndex = 1,
            Notes = notes.Select(n => n with { TimeSec = start }).ToArray() });
        return new Song { Title = Name, Tuning = Tuning.EStandard, Events = events,
            DurationSec = start + 1.4, TempoMap = [], Sections = [] };
    }

    public static ExerciseCard Note(int index, int fret)
    {
        var positions = "------".ToCharArray();
        positions[index] = (char)('0' + fret);
        string name = MusicTheory.MidiToNoteName(Tuning.EStandard.GetMidi(index, fret));
        string where = fret == 0 ? "открытая" : $"{fret}-й лад";
        return new(name, $"{6 - index}-я струна, {where}", new string(positions), new string(positions));
    }
}

public sealed record ExerciseSet(string Title, string Description, ExerciseCard[] Cards, bool CanShuffle = false, bool IsSprint = false)
{
    public static IReadOnlyList<ExerciseSet> All { get; } = Build();

    private static ExerciseSet[] Build()
    {
        var em = new ExerciseCard("Em", "Ми минор", "022000", "023000");
        var am = new ExerciseCard("Am", "Ля минор", "-02210", "-02310");
        var c = new ExerciseCard("C", "До мажор", "-32010", "-32010");
        var g = new ExerciseCard("G", "Соль мажор", "320003", "210003");
        var d = new ExerciseCard("D", "Ре мажор", "--0232", "--0132");
        var e = new ExerciseCard("E", "Ми мажор", "022100", "023100");
        var a = new ExerciseCard("A", "Ля мажор", "-02220", "-01230");
        var dm = new ExerciseCard("Dm", "Ре минор", "--0231", "--0231");

        var e5 = new ExerciseCard("E5", "Квинта от ми", "022---", "012---");
        var g5 = new ExerciseCard("G5", "Квинта от соль", "355---", "134---");
        var a5 = new ExerciseCard("A5", "Квинта от ля", "-022--", "-012--");
        var c5 = new ExerciseCard("C5", "Квинта от до", "-355--", "-134--");

        ExerciseCard[] scale = [ExerciseCard.Note(0, 0), ExerciseCard.Note(0, 2), ExerciseCard.Note(0, 3),
            ExerciseCard.Note(1, 0), ExerciseCard.Note(1, 2), ExerciseCard.Note(1, 3),
            ExerciseCard.Note(2, 0), ExerciseCard.Note(2, 2)];
        ExerciseCard[] open = [em, am, c, g, d, e, a, dm];
        return [
            new("Открытые аккорды", "Восемь основных форм", open, CanShuffle: true),
            new("Аккорды на скорость", "60 секунд по памяти", open, IsSprint: true),
            new("Смена аккордов", "Два круга без спешки", [g, d, em, c, g, d, em, c]),
            new("Квинты", "Рифф на трёх струнах", [e5, g5, a5, c5, a5, g5, e5]),
            new("Открытые струны", "От толстой к тонкой и назад",
                new[] { 0, 1, 2, 3, 4, 5, 4, 3, 2, 1, 0 }.Select(i => ExerciseCard.Note(i, 0)).ToArray()),
            new("Гамма ми минор", "Одна октава вверх и вниз", [.. scale, .. scale.Reverse().Skip(1)])
        ];
    }
}
