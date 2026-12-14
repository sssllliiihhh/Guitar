// SPDX-License-Identifier: GPL-3.0-or-later

namespace FretRun.Core;

public enum PedalType
{
    None = 0,
    CleanBoost,
    TubeScreamer,
    RatDistortion,
    BigMuffFuzz
}

public enum AmpModel
{
    CleanTwin = 0,
    AcousticPreamp,
    BluesTweed,
    BritishCrunch,
    ModernHighGain
}

public enum CabinetModel
{
    Bypass = 0,
    Cab1x12Combo,
    Cab2x12Open,
    Cab4x12Vintage30,
    Cab4x12Modern,
    DirectAcoustic
}

public enum ModulationType
{
    None = 0,
    Chorus,
    Phaser
}

/// <summary>
/// Complete guitar signal-chain preset: Noise Gate -> Compressor -> Drive Pedal ->
/// Amp Head (Gain + 3-Band EQ + Presence) -> Cabinet Speaker Sim -> Modulation -> Delay -> Reverb.
/// </summary>
public sealed record GuitarTonePreset(
    string Id,
    string Name,
    string Category,
    string Description,
    // Gate & Compressor
    bool GateEnabled = true,
    float GateThresholdDb = -52f,
    bool CompEnabled = false,
    float CompAmount = 0.35f,
    // Drive Pedal
    PedalType Pedal = PedalType.None,
    float PedalDrive = 0.45f,
    float PedalTone = 0.55f,
    float PedalLevel = 0.70f,
    // Amp Head
    AmpModel Amp = AmpModel.CleanTwin,
    float AmpGain = 0.25f,
    float Bass = 0.50f,
    float Mid = 0.50f,
    float Treble = 0.55f,
    float Presence = 0.50f,
    // Cabinet
    CabinetModel Cabinet = CabinetModel.Cab1x12Combo,
    string? CustomIrPath = null,
    // Modulation
    ModulationType Modulation = ModulationType.None,
    float ModRateHz = 1.2f,
    float ModDepth = 0.35f,
    float ModMix = 0.25f,
    // Delay
    bool DelayEnabled = false,
    float DelayTimeMs = 340f,
    float DelayFeedback = 0.30f,
    float DelayMix = 0.20f,
    // Reverb
    bool ReverbEnabled = true,
    float ReverbRoomSize = 0.45f,
    float ReverbMix = 0.18f,
    // Master Output
    float OutputGain = 0.85f,
    // Absent on factory and older SQLite presets. When present, this is the
    // complete routing and replaces the legacy fixed pedal parameters above.
    System.Collections.Immutable.ImmutableArray<PedalSettings>? Pedalboard = null)
{
    public const int SlotCount = 5;
    public const int BeforeAmp = 2;

    public System.Collections.Immutable.ImmutableArray<PedalSettings> GetPedalboard()
    {
        if (Pedalboard is { Length: SlotCount } custom) return custom;
        return
        [
            new(PedalModel.Dynamics, GateEnabled, GateThresholdDb, CompAmount, Compressor: CompEnabled),
            new(Pedal switch
            {
                PedalType.CleanBoost => PedalModel.Boost,
                PedalType.RatDistortion => PedalModel.Rat,
                PedalType.BigMuffFuzz => PedalModel.Fuzz,
                _ => PedalModel.Overdrive
            }, Pedal != PedalType.None, PedalDrive, PedalTone, PedalLevel),
            new(Modulation == ModulationType.Phaser ? PedalModel.Phaser : PedalModel.Chorus,
                Modulation != ModulationType.None, ModRateHz, ModDepth, ModMix),
            new(PedalModel.AnalogDelay, DelayEnabled, DelayTimeMs, DelayFeedback, DelayMix),
            new(PedalModel.Hall, ReverbEnabled, ReverbRoomSize, ReverbMix)
        ];
    }
}

/// <summary>
/// Curated factory guitar tone presets modeled after iconic studio rigs.
/// </summary>
public static class TonePresetLibrary
{
    public static GuitarTonePreset CleanSparkle { get; } = new(
        Id: "clean-sparkle",
        Name: "Clean Sparkle (Twin 1x12)",
        Category: "Clean",
        Description: "Чистый искристый звук классического американского комбо с лёгким компрессором и пружинным ревербом.",
        GateEnabled: true, GateThresholdDb: -58f,
        CompEnabled: true, CompAmount: 0.32f,
        Pedal: PedalType.None,
        Amp: AmpModel.CleanTwin, AmpGain: 0.22f, Bass: 0.52f, Mid: 0.48f, Treble: 0.62f, Presence: 0.55f,
        Cabinet: CabinetModel.Cab1x12Combo,
        Modulation: ModulationType.Chorus, ModRateHz: 0.85f, ModDepth: 0.22f, ModMix: 0.16f,
        DelayEnabled: false,
        ReverbEnabled: true, ReverbRoomSize: 0.48f, ReverbMix: 0.22f,
        OutputGain: 0.88f);

    public static GuitarTonePreset AcousticWarmth { get; } = new(
        Id: "acoustic-warmth",
        Name: "Acoustic Warmth (Strum)",
        Category: "Acoustic",
        Description: "Тёплый объёмный пресет для аккордового боя: мягкая компрессия, акустический преамп и комнатный реверб.",
        GateEnabled: true, GateThresholdDb: -60f,
        CompEnabled: true, CompAmount: 0.40f,
        Pedal: PedalType.CleanBoost, PedalDrive: 0.15f, PedalTone: 0.60f, PedalLevel: 0.72f,
        Amp: AmpModel.AcousticPreamp, AmpGain: 0.18f, Bass: 0.48f, Mid: 0.46f, Treble: 0.64f, Presence: 0.58f,
        Cabinet: CabinetModel.DirectAcoustic,
        Modulation: ModulationType.None,
        DelayEnabled: false,
        ReverbEnabled: true, ReverbRoomSize: 0.52f, ReverbMix: 0.24f,
        OutputGain: 0.90f);

    public static GuitarTonePreset BluesCrunch { get; } = new(
        Id: "blues-crunch",
        Name: "Blues Crunch (Tweed + TS)",
        Category: "Blues / Overdrive",
        Description: "Тёплый ламповый кранч с педалью Tube Screamer, кабинетом 2x12 и коротким слэпбэк-дилеем.",
        GateEnabled: true, GateThresholdDb: -54f,
        CompEnabled: false,
        Pedal: PedalType.TubeScreamer, PedalDrive: 0.42f, PedalTone: 0.58f, PedalLevel: 0.78f,
        Amp: AmpModel.BluesTweed, AmpGain: 0.48f, Bass: 0.52f, Mid: 0.64f, Treble: 0.58f, Presence: 0.54f,
        Cabinet: CabinetModel.Cab2x12Open,
        Modulation: ModulationType.None,
        DelayEnabled: true, DelayTimeMs: 145f, DelayFeedback: 0.18f, DelayMix: 0.14f,
        ReverbEnabled: true, ReverbRoomSize: 0.42f, ReverbMix: 0.18f,
        OutputGain: 0.85f);

    public static GuitarTonePreset BritishRock { get; } = new(
        Id: "british-rock",
        Name: "British Rock 80s (JCM + 4x12 V30)",
        Category: "Rock",
        Description: "Классический хард-рок стек: подгруженный британский усилитель, кабинет 4x12 Vintage 30 и стерео-дилей.",
        GateEnabled: true, GateThresholdDb: -50f,
        CompEnabled: false,
        Pedal: PedalType.TubeScreamer, PedalDrive: 0.52f, PedalTone: 0.62f, PedalLevel: 0.80f,
        Amp: AmpModel.BritishCrunch, AmpGain: 0.68f, Bass: 0.56f, Mid: 0.62f, Treble: 0.64f, Presence: 0.60f,
        Cabinet: CabinetModel.Cab4x12Vintage30,
        Modulation: ModulationType.None,
        DelayEnabled: true, DelayTimeMs: 320f, DelayFeedback: 0.25f, DelayMix: 0.15f,
        ReverbEnabled: true, ReverbRoomSize: 0.40f, ReverbMix: 0.14f,
        OutputGain: 0.82f);

    public static GuitarTonePreset ModernMetal { get; } = new(
        Id: "modern-metal",
        Name: "Modern Metal (Drop-D High Gain)",
        Category: "Metal",
        Description: "Плотный хай-гейн для риффов и Drop-строев: жёсткий гейт, грелка Tube Screamer, 4x12 Modern.",
        GateEnabled: true, GateThresholdDb: -42f,
        CompEnabled: false,
        Pedal: PedalType.TubeScreamer, PedalDrive: 0.30f, PedalTone: 0.72f, PedalLevel: 0.88f,
        Amp: AmpModel.ModernHighGain, AmpGain: 0.84f, Bass: 0.58f, Mid: 0.42f, Treble: 0.68f, Presence: 0.66f,
        Cabinet: CabinetModel.Cab4x12Modern,
        Modulation: ModulationType.None,
        DelayEnabled: false,
        ReverbEnabled: true, ReverbRoomSize: 0.28f, ReverbMix: 0.08f,
        OutputGain: 0.80f);

    public static GuitarTonePreset ClassicFuzzLead { get; } = new(
        Id: "classic-fuzz-lead",
        Name: "Classic Fuzz Lead (Muff + 4x12)",
        Category: "Fuzz / Lead",
        Description: "Жирный певучий сустейн для соло: фузз-педаль Big Muff, 4x12 V30 и аналоговый дилей.",
        GateEnabled: true, GateThresholdDb: -46f,
        CompEnabled: false,
        Pedal: PedalType.BigMuffFuzz, PedalDrive: 0.78f, PedalTone: 0.54f, PedalLevel: 0.76f,
        Amp: AmpModel.BritishCrunch, AmpGain: 0.52f, Bass: 0.56f, Mid: 0.55f, Treble: 0.58f, Presence: 0.52f,
        Cabinet: CabinetModel.Cab4x12Vintage30,
        Modulation: ModulationType.Phaser, ModRateHz: 0.65f, ModDepth: 0.35f, ModMix: 0.22f,
        DelayEnabled: true, DelayTimeMs: 390f, DelayFeedback: 0.36f, DelayMix: 0.24f,
        ReverbEnabled: true, ReverbRoomSize: 0.55f, ReverbMix: 0.22f,
        OutputGain: 0.80f);

    public static GuitarTonePreset AmbientClean { get; } = new(
        Id: "ambient-clean",
        Name: "Ambient Chorus & Shimmer",
        Category: "Clean / Ambient",
        Description: "Широкий стерео-хорус, пинг-понг дилей и глубокий холл для баллад и арпеджио.",
        GateEnabled: true, GateThresholdDb: -58f,
        CompEnabled: true, CompAmount: 0.45f,
        Pedal: PedalType.None,
        Amp: AmpModel.CleanTwin, AmpGain: 0.20f, Bass: 0.48f, Mid: 0.50f, Treble: 0.65f, Presence: 0.58f,
        Cabinet: CabinetModel.Cab2x12Open,
        Modulation: ModulationType.Chorus, ModRateHz: 1.1f, ModDepth: 0.52f, ModMix: 0.42f,
        DelayEnabled: true, DelayTimeMs: 420f, DelayFeedback: 0.44f, DelayMix: 0.32f,
        ReverbEnabled: true, ReverbRoomSize: 0.78f, ReverbMix: 0.36f,
        OutputGain: 0.84f);

    public static GuitarTonePreset GrungeCleanChorus { get; } = new(
        Id: "grunge-clean-chorus",
        Name: "90s Grunge Clean (Lush Chorus)",
        Category: "Grunge",
        Description: "Чистый гранж-звук 90-х с глубоким аналоговым хорусом в духе Small Clone и тёплым комбо 2x12.",
        GateEnabled: true, GateThresholdDb: -58f,
        CompEnabled: true, CompAmount: 0.25f,
        Pedal: PedalType.None,
        Amp: AmpModel.CleanTwin, AmpGain: 0.28f, Bass: 0.54f, Mid: 0.52f, Treble: 0.62f, Presence: 0.54f,
        Cabinet: CabinetModel.Cab2x12Open,
        Modulation: ModulationType.Chorus, ModRateHz: 1.45f, ModDepth: 0.62f, ModMix: 0.48f,
        DelayEnabled: false,
        ReverbEnabled: true, ReverbRoomSize: 0.42f, ReverbMix: 0.16f,
        OutputGain: 0.88f);

    public static GuitarTonePreset GrungeDistortion { get; } = new(
        Id: "grunge-distortion",
        Name: "90s Grunge Distortion (DS/Rat + 4x12)",
        Category: "Grunge",
        Description: "Сырой пробивной гранж-перегруз 90-х: жёсткая педаль дисторшна в чистый/кранч стек и 4x12 Vintage 30.",
        GateEnabled: true, GateThresholdDb: -48f,
        CompEnabled: false,
        Pedal: PedalType.RatDistortion, PedalDrive: 0.72f, PedalTone: 0.60f, PedalLevel: 0.84f,
        Amp: AmpModel.BritishCrunch, AmpGain: 0.44f, Bass: 0.58f, Mid: 0.56f, Treble: 0.64f, Presence: 0.58f,
        Cabinet: CabinetModel.Cab4x12Vintage30,
        Modulation: ModulationType.Chorus, ModRateHz: 1.2f, ModDepth: 0.25f, ModMix: 0.12f,
        DelayEnabled: false,
        ReverbEnabled: true, ReverbRoomSize: 0.34f, ReverbMix: 0.10f,
        OutputGain: 0.82f);

    public static IReadOnlyList<GuitarTonePreset> All { get; } =
    [
        CleanSparkle,
        AcousticWarmth,
        BluesCrunch,
        BritishRock,
        ModernMetal,
        ClassicFuzzLead,
        AmbientClean,
        GrungeCleanChorus,
        GrungeDistortion
    ];

    public static GuitarTonePreset FindById(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            for (int i = 0; i < All.Count; i++)
            {
                if (string.Equals(All[i].Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    return All[i];
                }
            }
        }

        return CleanSparkle;
    }

    /// <summary>
    /// Automatically chooses the most authentic guitar tone preset for a song based on
    /// MIDI General MIDI program number (from Guitar Pro / AlphaTab), track name, title, tuning, and techniques.
    /// </summary>
    public static GuitarTonePreset MatchForSong(Song song, int? midiProgram = null)
    {
        string text = $"{song.Title} {song.Artist} {song.TrackName}".ToLowerInvariant();
        bool isDropOrLowTuning = song.Tuning.OpenStringMidi.Length > 0 && song.Tuning.OpenStringMidi[0] <= 38;

        // 1. Authoritative electric MIDI Programs from Guitar Pro / AlphaTab track playback info:
        //    26 = Jazz Electric, 27 = Clean Electric, 28 = Muted Electric,
        //    29 = Overdriven Guitar, 30 = Distortion Guitar, 31 = Harmonics
        //    (Note: AlphaTab defaults untyped alphaTex tracks to program 25 = Acoustic Steel,
        //    so 24/25 is checked AFTER Drop-tuning / genre heuristics unless clearly acoustic.)
        bool isGrunge = text.Contains("nirvana") || text.Contains("grunge") || text.Contains("seattle");

        if (midiProgram.HasValue)
        {
            switch (midiProgram.Value)
            {
                case 26 or 27 or 28:
                    if (isGrunge) return GrungeCleanChorus;
                    return text.Contains("ambient") || text.Contains("ballad") || text.Contains("arpeggio")
                        ? AmbientClean
                        : CleanSparkle;
                case 29:
                    if (isGrunge) return GrungeDistortion;
                    return text.Contains("blues") ? BluesCrunch : BritishRock;
                case 30 or 31:
                    if (isGrunge) return GrungeDistortion;
                    return isDropOrLowTuning || text.Contains("metal") || text.Contains("drop") || text.Contains("heavy")
                        ? ModernMetal
                        : BritishRock;
            }
        }

        // 2. Heuristic match by title / track name / tuning / chart characteristics
        if (isGrunge)
        {
            return text.Contains("unplugged") || text.Contains("acoustic")
                ? AcousticWarmth
                : (text.Contains("clean") || text.Contains("chorus") ? GrungeCleanChorus : GrungeDistortion);
        }
        if (isDropOrLowTuning || text.Contains("metal") || text.Contains("drop d") || text.Contains("power riff"))
        {
            return ModernMetal;
        }

        if (text.Contains("fuzz") || text.Contains("psychedelic") || text.Contains("solo"))
        {
            return ClassicFuzzLead;
        }

        if (text.Contains("blues") || text.Contains("pentatonic") || text.Contains("techniques"))
        {
            return BluesCrunch;
        }

        if (text.Contains("rock") || text.Contains("punk") || text.Contains("overdrive") || text.Contains("dist"))
        {
            return BritishRock;
        }

        if (text.Contains("campfire") || text.Contains("acoustic") || text.Contains("strum") || text.Contains("chord"))
        {
            return AcousticWarmth;
        }

        if (text.Contains("ambient") || text.Contains("arpeggio") || text.Contains("capo"))
        {
            return AmbientClean;
        }

        if (midiProgram is 24 or 25 && !string.Equals(song.SourceFormat, "alphaTex", StringComparison.OrdinalIgnoreCase))
        {
            return AcousticWarmth;
        }

        return CleanSparkle;
    }
}
