// SPDX-License-Identifier: GPL-3.0-or-later

namespace FretRun.Core;

// These identifiers are persisted in SQLite. Append new models without renumbering.
public enum PedalModel
{
    Empty, Dynamics, Boost, Overdrive, Rat, Fuzz, OctaveFuzz,
    Chorus, Phaser, Tremolo, Flanger, Vibrato, AnalogDelay, DigitalDelay, Hall, Plate
}

/// <summary>One independent pedal. Parameters follow the left-to-right knob order.</summary>
public readonly record struct PedalSettings(
    PedalModel Model, bool Enabled, float First, float Second, float Third = 0, bool Compressor = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsDrive => Model is >= PedalModel.Boost and <= PedalModel.OctaveFuzz;
}
