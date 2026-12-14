// SPDX-License-Identifier: GPL-3.0-or-later

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FretRun.Core;

namespace FretRun.App.ViewModels;

public sealed record DialSpec(string Label, float Min, float Max, float Default, string Format = "10");

public sealed record PedalOption(PedalModel Model, string Name, string Print, string Subtitle, uint Paint, params DialSpec[] Dials)
{
    private static readonly DialSpec[] Drive =
        [new("DRIVE", 0, 1, .45f), new("TONE", 0, 1, .55f), new("LEVEL", .1f, 1.4f, .7f)];
    private static readonly DialSpec[] Delay =
        [new("TIME", 80, 750, 320, "ms"), new("FDBK", 0, .75f, .3f, "P0"), new("MIX", 0, .6f, .23f, "P0")];
    private static readonly DialSpec[] Reverb = [new("ROOM", .1f, .95f, .45f), new("MIX", 0, .7f, .2f, "P0")];
    private static DialSpec[] Mod(float rate, float depth, float mix) =>
        [new("RATE", .1f, 10, rate, "Hz"), new("DEPTH", 0, 1, depth), new("MIX", 0, 1, mix, "P0")];

    public static IReadOnlyList<PedalOption> Catalog { get; } =
    [
        new(PedalModel.Dynamics, "Gate + Comp", "DYNAMICS", "Динамика", 0xFF54606B,
            new("THRESH", -70, -25, -52, "dB"), new("COMP", 0, 1, .35f, "P0")),
        new(PedalModel.Boost, "Clean Boost", "Boost", "CLEAN", 0xFF996631, Drive),
        new(PedalModel.Overdrive, "TS-808", "Overdrive", "TS  •  808", 0xFF168045, Drive),
        new(PedalModel.Rat, "Rat Distortion", "RAT", "DISTORTION", 0xFF29292D, Drive),
        new(PedalModel.Fuzz, "Big Fuzz", "Big Fuzz", "SUSTAIN", 0xFF9B2934, Drive),
        new(PedalModel.OctaveFuzz, "Octave Fuzz", "Octave", "UP  •  FUZZ", 0xFFA33870, Drive),
        new(PedalModel.Chorus, "Chorus", "CHORUS", "STEREO", 0xFF5140A0, Mod(1.2f, .35f, .25f)),
        new(PedalModel.Phaser, "Phaser", "PHASER", "PHASE SHIFT", 0xFF813874, Mod(.7f, .65f, .44f)),
        new(PedalModel.Flanger, "Flanger", "FLANGER", "JET SWEEP", 0xFF2854A7, Mod(.45f, .8f, .45f)),
        new(PedalModel.Tremolo, "Tremolo", "TREMOLO", "PULSE", 0xFF784733, Mod(4.5f, .7f, .85f)),
        new(PedalModel.Vibrato, "Vibrato", "VIBRATO", "PITCH", 0xFF417E62, Mod(5, .35f, 1)),
        new(PedalModel.AnalogDelay, "Analog Delay", "DELAY", "ANALOG", 0xFFCE5721, Delay),
        new(PedalModel.DigitalDelay, "Digital Delay", "ECHO", "DIGITAL", 0xFF215F8D, Delay),
        new(PedalModel.Hall, "Hall Reverb", "Reverb", "HALL", 0xFF147482, Reverb),
        new(PedalModel.Plate, "Plate Reverb", "Plate", "REVERB", 0xFF654B91, Reverb),
        new(PedalModel.Empty, "Убрать педаль", "", "", 0)
    ];

    public static PedalOption Find(PedalModel model) => Catalog.FirstOrDefault(p => p.Model == model) ?? Catalog[^1];
}

public sealed partial class PedalDial(DialSpec spec, float initial, Action changed) : ObservableObject
{
    public DialSpec Spec => spec;
    [ObservableProperty] private float _value = initial;
    partial void OnValueChanged(float value) => changed();
}

public sealed partial class PedalSlot : ObservableObject
{
    private readonly Action _changed;
    public PedalOption Option { get; }
    public PedalDial[] Dials { get; }
    public bool IsDual => Option.Model == PedalModel.Dynamics;
    public bool Occupied => Option.Model != PedalModel.Empty;
    public string ChainLabel => Occupied ? Option.Name : "Пусто";
    public bool IsActive => Enabled || Compressor;
    public int SwitchOffset => IsDual ? 14 : 54;
    public int DialSpacing => Dials.Length == 2 ? 28 : 0;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsActive))] private bool _enabled;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsActive))] private bool _compressor;

    public PedalSlot(PedalOption option, Action changed, PedalSettings? saved = null)
    {
        _changed = changed;
        Option = option;
        _enabled = Occupied && (saved?.Enabled ?? true);
        _compressor = IsDual && (saved?.Compressor ?? false);
        float[]? values = saved is { } s ? [s.First, s.Second, s.Third] : null;
        Dials = option.Dials.Select((dial, index) =>
            new PedalDial(dial, values?[index] ?? dial.Default, changed)).ToArray();
    }

    public PedalSettings Settings => new(Option.Model, Enabled,
        Dials.ElementAtOrDefault(0)?.Value ?? 0, Dials.ElementAtOrDefault(1)?.Value ?? 0,
        Dials.ElementAtOrDefault(2)?.Value ?? 0, Compressor);

    partial void OnEnabledChanged(bool value) => _changed();
    partial void OnCompressorChanged(bool value) => _changed();

    [RelayCommand]
    public void Toggle() => Enabled = !Enabled;
    [RelayCommand]
    public void ToggleCompressor() => Compressor = !Compressor;
}
