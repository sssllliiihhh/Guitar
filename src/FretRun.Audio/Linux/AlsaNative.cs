// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FretRun.Core;

namespace FretRun.Audio.Linux;

internal readonly record struct AlsaPcmConfig(
    int Format,
    int Channels,
    int SampleRate,
    int PeriodFrames,
    int BufferFrames);

/// <summary>
/// Minimal P/Invoke bindings to libasound.so.2 (ALSA PCM &amp; device enumeration).
/// </summary>
internal static class AlsaNative
{
    internal const string LibAsound = "libasound.so.2";

    // snd_pcm_stream_t (<alsa/pcm.h>)
    internal const int StreamPlayback = 0;
    internal const int StreamCapture = 1;

    // snd_pcm_access_t (<alsa/pcm.h>)
    internal const int AccessRwInterleaved = 3;

    // Common negative errno values returned by snd_pcm_readi / snd_pcm_writei
    internal const int ErrAgain = -11;
    internal const int ErrPipe = -32;
    internal const int ErrStrPipe = -86;

    [DllImport(LibAsound, EntryPoint = "snd_pcm_open", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int PcmOpen(
        out IntPtr pcm,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int stream,
        int mode);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_close", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int PcmClose(IntPtr pcm);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_prepare", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int PcmPrepare(IntPtr pcm);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_start", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int PcmStart(IntPtr pcm);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_drop", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int PcmDrop(IntPtr pcm);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_drain", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int PcmDrain(IntPtr pcm);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_recover", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int PcmRecover(IntPtr pcm, int err, int silent);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_wait", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int PcmWait(IntPtr pcm, int timeoutMs);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_readi", CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint PcmReadI(IntPtr pcm, ref byte buffer, nuint sizeFrames);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_writei", CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint PcmWriteI(IntPtr pcm, ref byte buffer, nuint sizeFrames);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_hw_params_malloc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int HwParamsMalloc(out IntPtr ptr);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_hw_params_free", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void HwParamsFree(IntPtr ptr);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_hw_params_any", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int HwParamsAny(IntPtr pcm, IntPtr paramsPtr);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_hw_params_set_access", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int HwParamsSetAccess(IntPtr pcm, IntPtr paramsPtr, int access);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_hw_params_set_format", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int HwParamsSetFormat(IntPtr pcm, IntPtr paramsPtr, int format);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_hw_params_get_channels_min", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int HwParamsGetChannelsMin(IntPtr paramsPtr, out uint val);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_hw_params_get_channels_max", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int HwParamsGetChannelsMax(IntPtr paramsPtr, out uint val);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_hw_params_set_channels_near", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int HwParamsSetChannelsNear(IntPtr pcm, IntPtr paramsPtr, ref uint val);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_hw_params_set_rate_near", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int HwParamsSetRateNear(IntPtr pcm, IntPtr paramsPtr, ref uint val, ref int dir);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_hw_params_set_period_size_near", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int HwParamsSetPeriodSizeNear(IntPtr pcm, IntPtr paramsPtr, ref nuint val, ref int dir);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_hw_params_set_buffer_size_near", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int HwParamsSetBufferSizeNear(IntPtr pcm, IntPtr paramsPtr, ref nuint val);

    [DllImport(LibAsound, EntryPoint = "snd_pcm_hw_params", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int HwParams(IntPtr pcm, IntPtr paramsPtr);

    [DllImport(LibAsound, EntryPoint = "snd_device_name_hint", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int DeviceNameHint(int card, [MarshalAs(UnmanagedType.LPUTF8Str)] string iface, out IntPtr hints);

    [DllImport(LibAsound, EntryPoint = "snd_device_name_get_hint", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr DeviceNameGetHint(IntPtr hint, [MarshalAs(UnmanagedType.LPUTF8Str)] string id);

    [DllImport(LibAsound, EntryPoint = "snd_device_name_free_hint", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int DeviceNameFreeHint(IntPtr hints);

    [DllImport(LibAsound, EntryPoint = "snd_strerror", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr StrError(int errnum);

    internal static bool IsAvailable()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        if (NativeLibrary.TryLoad(LibAsound, out IntPtr handle))
        {
            NativeLibrary.Free(handle);
            return true;
        }

        return false;
    }

    internal static string GetErrorMessage(int err)
    {
        try
        {
            IntPtr ptr = StrError(err);
            string? text = Marshal.PtrToStringUTF8(ptr);
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }
        catch
        {
        }

        return $"ALSA error {err}";
    }

    internal static AlsaPcmConfig ConfigurePcm(
        IntPtr handle,
        int requestedSampleRate,
        int desiredChannels,
        int requestedPeriodFrames,
        int periodCount = 3)
    {
        int err = HwParamsMalloc(out IntPtr hwParams);
        if (err < 0 || hwParams == IntPtr.Zero)
        {
            throw new InvalidOperationException($"ALSA snd_pcm_hw_params_malloc failed: {GetErrorMessage(err)}");
        }

        try
        {
            err = HwParamsAny(handle, hwParams);
            if (err < 0)
            {
                throw new InvalidOperationException($"ALSA snd_pcm_hw_params_any failed: {GetErrorMessage(err)}");
            }

            err = HwParamsSetAccess(handle, hwParams, AccessRwInterleaved);
            if (err < 0)
            {
                throw new InvalidOperationException($"ALSA interleaved access unsupported: {GetErrorMessage(err)}");
            }

            int chosenFormat = -1;
            foreach (int fmt in AlsaPcmFormatHelper.PreferredFormats)
            {
                if (HwParamsSetFormat(handle, hwParams, fmt) == 0)
                {
                    chosenFormat = fmt;
                    break;
                }
            }

            if (chosenFormat < 0)
            {
                throw new InvalidOperationException("ALSA device does not support FLOAT_LE, S32_LE, S24_3LE, S24_LE, or S16_LE.");
            }

            uint minCh = 1;
            uint maxCh = 8;
            if (HwParamsGetChannelsMin(hwParams, out uint qMin) == 0 && qMin > 0)
            {
                minCh = qMin;
            }

            if (HwParamsGetChannelsMax(hwParams, out uint qMax) == 0 && qMax >= minCh)
            {
                maxCh = Math.Min(qMax, 32u);
            }

            uint channels = (uint)Math.Clamp(desiredChannels, (int)minCh, (int)maxCh);
            err = HwParamsSetChannelsNear(handle, hwParams, ref channels);
            if (err < 0 || channels == 0)
            {
                throw new InvalidOperationException($"ALSA channel configuration failed: {GetErrorMessage(err)}");
            }

            uint rate = (uint)(requestedSampleRate > 0 ? requestedSampleRate : 48000);
            int dir = 0;
            err = HwParamsSetRateNear(handle, hwParams, ref rate, ref dir);
            if (err < 0 || rate == 0)
            {
                throw new InvalidOperationException($"ALSA sample rate configuration failed: {GetErrorMessage(err)}");
            }

            nuint periodFrames = (nuint)Math.Clamp(requestedPeriodFrames, 64, 2048);
            dir = 0;
            if (HwParamsSetPeriodSizeNear(handle, hwParams, ref periodFrames, ref dir) < 0 || periodFrames == 0)
            {
                periodFrames = 256;
            }

            nuint bufferFrames = periodFrames * (nuint)Math.Clamp(periodCount, 2, 4);
            if (HwParamsSetBufferSizeNear(handle, hwParams, ref bufferFrames) < 0 || bufferFrames < periodFrames)
            {
                bufferFrames = periodFrames * 2;
            }

            err = HwParams(handle, hwParams);
            if (err < 0)
            {
                throw new InvalidOperationException($"ALSA snd_pcm_hw_params failed: {GetErrorMessage(err)}");
            }

            err = PcmPrepare(handle);
            if (err < 0)
            {
                throw new InvalidOperationException($"ALSA snd_pcm_prepare failed: {GetErrorMessage(err)}");
            }

            return new AlsaPcmConfig(
                chosenFormat,
                (int)channels,
                (int)rate,
                (int)Math.Clamp(periodFrames, 32, 8192),
                (int)Math.Clamp(bufferFrames, 64, 32768));
        }
        finally
        {
            HwParamsFree(hwParams);
        }
    }

    internal static IReadOnlyList<AudioDeviceInfo> TryEnumerateCaptureDevices()
    {
        if (!OperatingSystem.IsLinux() || !IsAvailable())
        {
            return [];
        }

        var devices = new List<AudioDeviceInfo>();
        IntPtr hints = IntPtr.Zero;

        try
        {
            if (DeviceNameHint(-1, "pcm", out hints) < 0 || hints == IntPtr.Zero)
            {
                return [];
            }

            int offset = 0;
            while (true)
            {
                IntPtr hint = Marshal.ReadIntPtr(hints, offset * IntPtr.Size);
                if (hint == IntPtr.Zero)
                {
                    break;
                }

                offset++;
                string? name = ReadAndFreeHint(hint, "NAME");
                string? desc = ReadAndFreeHint(hint, "DESC");
                string? ioid = ReadAndFreeHint(hint, "IOID");

                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                // Keep bidirectional (IOID == null) and capture-only (IOID == "Input") PCMs.
                if (!string.IsNullOrEmpty(ioid) && !string.Equals(ioid, "Input", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!IsUsefulCapturePcmName(name))
                {
                    continue;
                }

                string label = FormatDeviceLabel(name, desc);
                bool isDefault = string.Equals(name, "default", StringComparison.Ordinal);

                devices.Add(new AudioDeviceInfo(
                    name,
                    label,
                    AudioBackendType.Alsa,
                    2,
                    2,
                    48000,
                    isDefault));
            }

            // Sort: default -> pipewire/pulse -> plughw/sysdefault -> hw -> others
            devices.Sort((a, b) => GetSortPriority(a.Id).CompareTo(GetSortPriority(b.Id)));
            return devices;
        }
        catch
        {
            return [];
        }
        finally
        {
            if (hints != IntPtr.Zero)
            {
                try { DeviceNameFreeHint(hints); } catch { }
            }
        }
    }

    internal static bool IsUsefulCapturePcmName(string name)
    {
        if (name is "null" or "discard")
        {
            return false;
        }

        // Hide output-centric surround/spdif/resampler plugin aliases from capture dropdown.
        if (name.StartsWith("surround", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("hdmi", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("iec958", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("spdif", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("dmix", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("dsnoop", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("front", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("rear", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("center_lfe", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("side", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("usbstream", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("upmix", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("vdownmix", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("speex", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("samplerate", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("lavrate", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    internal static string FormatDeviceLabel(string name, string? desc)
    {
        if (string.IsNullOrWhiteSpace(desc))
        {
            return $"ALSA: {name}";
        }

        string singleLine = desc.Replace("\r\n", " — ").Replace("\n", " — ").Trim();
        return $"{singleLine} [{name}]";
    }

    private static int GetSortPriority(string name)
    {
        if (name == "default") return 0;
        if (name == "pipewire") return 1;
        if (name == "pulse") return 2;
        if (name.StartsWith("plughw:", StringComparison.Ordinal)) return 3;
        if (name.StartsWith("sysdefault:", StringComparison.Ordinal)) return 4;
        if (name.StartsWith("hw:", StringComparison.Ordinal)) return 5;
        return 6;
    }

    private static string? ReadAndFreeHint(IntPtr hint, string id)
    {
        IntPtr ptr = DeviceNameGetHint(hint, id);
        if (ptr == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUTF8(ptr);
        }
        finally
        {
            // On Linux, Marshal.FreeHGlobal delegates directly to the process C runtime free().
            Marshal.FreeHGlobal(ptr);
        }
    }
}
