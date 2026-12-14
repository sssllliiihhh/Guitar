# SPDX-License-Identifier: GPL-3.0-or-later
"""Build the embedded DI bank. Run with Python + NumPy and pass the extracted
FreePats EGuitarFSBS-direct SFZ+WAV-20220911 directory as the only argument.
Source: https://freepats.zenvoid.org/ElectricGuitar/clean-electric-guitar.html#FSBS_Direct
"""
import struct
import sys
import wave
from pathlib import Path

import numpy as np


def convert(path):
    note = path.stem.split("_")[0]
    pitch = "C C# D D# E F F# G G# A A# B".split().index(note[:-1])
    midi = 12 * (int(note[-1]) + 1) + pitch
    soft = "_soft_" in path.name
    with wave.open(str(path), "rb") as source:
        assert source.getparams()[:3] == (1, 3, 48000)
        raw = np.frombuffer(source.readframes(48000 * 5), dtype=np.uint8)
    b = raw.reshape(-1, 3).astype(np.int32)
    x = ((b[:, 2] << 24) + (b[:, 1] << 16) + (b[:, 0] << 8)) / 2**31
    x -= x.mean()

    # Retain 3 ms of pick contact before the first strong millisecond.
    energy = np.mean(x[:4800].reshape(-1, 48) ** 2, axis=1)
    start = max(0, int(np.argmax(energy > .01 * np.max(abs(x[:24000])) ** 2)) - 3) * 48
    x = x[start:start + 48000 * 4]
    # Anti-alias before decimation to 24 kHz. Leave headroom for pitch shifts.
    kernel = .4 * np.sinc(.4 * np.arange(-48, 49)) * np.kaiser(97, 9)
    y = np.convolve(x, kernel / kernel.sum(), "same")[::2]
    y[:24] *= np.linspace(0, 1, 24)
    y[-4800:] *= np.linspace(1, 0, 4800) ** 2
    # Balance the sustained level without flattening the individual transients.
    gain = min(.94 / abs(y).max(), .21 / np.std(y[960:7200]))
    samples = np.rint(y * gain * 32767).astype("<i2")
    return struct.pack("<BBI", midi, soft, len(samples)) + samples.tobytes()


if __name__ == "__main__":
    files = sorted((Path(sys.argv[1]) / "samples/bridge").glob("*.wav"))
    assert len(files) == 122
    bank = Path(__file__).resolve().parents[1] / "src/FretRun.Synth/Assets/Bridge.pcm"
    bank.parent.mkdir(exist_ok=True)
    # The last hard E4 take has a double attack with a subharmonic at the onset.
    bank.write_bytes(b"".join(convert(f) for f in files if f.stem != "E4_s6_04"))
