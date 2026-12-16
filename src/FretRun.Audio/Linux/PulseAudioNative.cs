// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;
using FretRun.Core;

namespace FretRun.Audio.Linux;

/// <summary>
/// Minimal P/Invoke bindings to libpulse-simple.so.0 and libpulse.so.0.
/// Works seamlessly on both native PulseAudio and PipeWire (via pipewire-pulse).
/// </summary>
internal static class PulseAudioNative
{
    internal const string LibPulseSimple = "libpulse-simple.so.0";
    internal const string LibPulse = "libpulse.so.0";

    // pa_stream_direction_t (<pulse/def.h>)
    internal const int PaStreamNoDirection = 0;
    internal const int PaStreamPlayback = 1;
    internal const int PaStreamRecord = 2;

    // pa_sample_format_t (<pulse/sample.h>)
    internal const int PaSampleS16Le = 3;
    internal const int PaSampleFloat32Le = 5;

    // pa_context_state_t (<pulse/def.h>)
    internal const int PaContextReady = 4;
    internal const int PaContextFailed = 5;
    internal const int PaContextTerminated = 6;

    // pa_context_flags_t (<pulse/def.h>)
    internal const int PaContextNoFlags = 0;

    // pa_operation_state_t (<pulse/def.h>)
    internal const int PaOperationRunning = 0;

    [StructLayout(LayoutKind.Sequential)]
    internal struct PaSampleSpec
    {
        public int Format;
        public uint Rate;
        public byte Channels;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PaBufferAttr
    {
        public uint MaxLength;
        public uint TLength;
        public uint PreBuf;
        public uint MinReq;
        public uint FragSize;
    }

    // Prefix of struct pa_source_info (<pulse/introspect.h>).
    // Read-only prefix: PulseAudio preserves ABI backwards compatibility by only appending fields.
    [StructLayout(LayoutKind.Sequential)]
    internal struct PaSourceInfoPrefix
    {
        public IntPtr Name;
        public uint Index;
        public IntPtr Description;
        public PaSampleSpec SampleSpec;
    }

    // Prefix of struct pa_server_info (<pulse/introspect.h>).
    [StructLayout(LayoutKind.Sequential)]
    internal struct PaServerInfoPrefix
    {
        public IntPtr UserName;
        public IntPtr HostName;
        public IntPtr ServerVersion;
        public IntPtr ServerName;
        public PaSampleSpec SampleSpec;
        public IntPtr DefaultSinkName;
        public IntPtr DefaultSourceName;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void PaServerInfoCb(IntPtr context, IntPtr info, IntPtr userdata);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void PaSourceInfoCb(IntPtr context, IntPtr info, int eol, IntPtr userdata);

    // --- libpulse-simple.so.0 ---

    [DllImport(LibPulseSimple, EntryPoint = "pa_simple_new", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr SimpleNew(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? server,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int dir,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? dev,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string streamName,
        ref PaSampleSpec ss,
        IntPtr map,
        ref PaBufferAttr attr,
        out int error);

    [DllImport(LibPulseSimple, EntryPoint = "pa_simple_read", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int SimpleRead(IntPtr s, ref float data, nuint bytes, out int error);

    [DllImport(LibPulseSimple, EntryPoint = "pa_simple_write", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int SimpleWrite(IntPtr s, ref float data, nuint bytes, out int error);

    [DllImport(LibPulseSimple, EntryPoint = "pa_simple_flush", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int SimpleFlush(IntPtr s, out int error);

    [DllImport(LibPulseSimple, EntryPoint = "pa_simple_drain", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int SimpleDrain(IntPtr s, out int error);

    [DllImport(LibPulseSimple, EntryPoint = "pa_simple_get_latency", CallingConvention = CallingConvention.Cdecl)]
    internal static extern ulong SimpleGetLatency(IntPtr s, out int error);

    [DllImport(LibPulseSimple, EntryPoint = "pa_simple_free", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void SimpleFree(IntPtr s);

    // --- libpulse.so.0 ---

    [DllImport(LibPulse, EntryPoint = "pa_strerror", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr StrError(int error);

    [DllImport(LibPulse, EntryPoint = "pa_mainloop_new", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr MainloopNew();

    [DllImport(LibPulse, EntryPoint = "pa_mainloop_get_api", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr MainloopGetApi(IntPtr m);

    [DllImport(LibPulse, EntryPoint = "pa_mainloop_prepare", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int MainloopPrepare(IntPtr m, int timeoutUs);

    [DllImport(LibPulse, EntryPoint = "pa_mainloop_poll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int MainloopPoll(IntPtr m);

    [DllImport(LibPulse, EntryPoint = "pa_mainloop_dispatch", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int MainloopDispatch(IntPtr m);

    [DllImport(LibPulse, EntryPoint = "pa_mainloop_free", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void MainloopFree(IntPtr m);

    [DllImport(LibPulse, EntryPoint = "pa_context_new", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr ContextNew(IntPtr mainloopApi, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(LibPulse, EntryPoint = "pa_context_connect", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int ContextConnect(
        IntPtr c,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? server,
        int flags,
        IntPtr api);

    [DllImport(LibPulse, EntryPoint = "pa_context_disconnect", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ContextDisconnect(IntPtr c);

    [DllImport(LibPulse, EntryPoint = "pa_context_unref", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ContextUnref(IntPtr c);

    [DllImport(LibPulse, EntryPoint = "pa_context_get_state", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int ContextGetState(IntPtr c);

    [DllImport(LibPulse, EntryPoint = "pa_context_get_server_info", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr ContextGetServerInfo(IntPtr c, PaServerInfoCb cb, IntPtr userdata);

    [DllImport(LibPulse, EntryPoint = "pa_context_get_source_info_list", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr ContextGetSourceInfoList(IntPtr c, PaSourceInfoCb cb, IntPtr userdata);

    [DllImport(LibPulse, EntryPoint = "pa_operation_get_state", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int OperationGetState(IntPtr o);

    [DllImport(LibPulse, EntryPoint = "pa_operation_unref", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void OperationUnref(IntPtr o);

    internal static bool IsSimpleAvailable()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        if (NativeLibrary.TryLoad(LibPulseSimple, out IntPtr handle))
        {
            NativeLibrary.Free(handle);
            return true;
        }

        return false;
    }

    internal static bool IsPulseAvailable()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        if (NativeLibrary.TryLoad(LibPulse, out IntPtr handle))
        {
            NativeLibrary.Free(handle);
            return true;
        }

        return false;
    }

    internal static string GetErrorMessage(int error)
    {
        try
        {
            if (IsPulseAvailable())
            {
                IntPtr ptr = StrError(error);
                string? text = Marshal.PtrToStringUTF8(ptr);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }
        catch
        {
            // Fall back to numeric error code.
        }

        return $"PulseAudio error {error}";
    }

    internal static IReadOnlyList<AudioDeviceInfo> TryEnumerateSources()
    {
        if (!OperatingSystem.IsLinux() || !IsPulseAvailable())
        {
            return [];
        }

        IntPtr mainloop = IntPtr.Zero;
        IntPtr context = IntPtr.Zero;
        bool connected = false;

        try
        {
            mainloop = MainloopNew();
            if (mainloop == IntPtr.Zero)
            {
                return [];
            }

            IntPtr api = MainloopGetApi(mainloop);
            context = ContextNew(api, "FretRun");
            if (context == IntPtr.Zero)
            {
                return [];
            }

            if (ContextConnect(context, null, PaContextNoFlags, IntPtr.Zero) < 0)
            {
                return [];
            }

            connected = true;
            var deadline = Stopwatch.StartNew();
            const long timeoutMs = 1500;

            while (deadline.ElapsedMilliseconds < timeoutMs)
            {
                int state = ContextGetState(context);
                if (state == PaContextReady)
                {
                    break;
                }

                if (state is PaContextFailed or PaContextTerminated)
                {
                    return [];
                }

                IterateOnce(mainloop, 20_000);
            }

            if (ContextGetState(context) != PaContextReady)
            {
                return [];
            }

            string? defaultSourceName = null;
            int defaultSampleRate = 48000;
            bool serverDone = false;

            PaServerInfoCb serverCb = (_, infoPtr, _) =>
            {
                if (infoPtr != IntPtr.Zero)
                {
                    var info = Marshal.PtrToStructure<PaServerInfoPrefix>(infoPtr);
                    defaultSourceName = Marshal.PtrToStringUTF8(info.DefaultSourceName);
                    if (info.SampleSpec.Rate is >= 8000 and <= 384000)
                    {
                        defaultSampleRate = (int)info.SampleSpec.Rate;
                    }
                }

                serverDone = true;
            };

            IntPtr opServer = ContextGetServerInfo(context, serverCb, IntPtr.Zero);
            if (opServer != IntPtr.Zero)
            {
                try
                {
                    while (!serverDone && OperationGetState(opServer) == PaOperationRunning && deadline.ElapsedMilliseconds < timeoutMs)
                    {
                        IterateOnce(mainloop, 20_000);
                    }
                }
                finally
                {
                    OperationUnref(opServer);
                }
            }

            GC.KeepAlive(serverCb);

            var physical = new List<AudioDeviceInfo>();
            var monitors = new List<AudioDeviceInfo>();
            bool sourcesDone = false;

            PaSourceInfoCb sourceCb = (_, infoPtr, eol, _) =>
            {
                if (eol != 0 || infoPtr == IntPtr.Zero)
                {
                    sourcesDone = true;
                    return;
                }

                var info = Marshal.PtrToStructure<PaSourceInfoPrefix>(infoPtr);
                string? name = Marshal.PtrToStringUTF8(info.Name);
                if (string.IsNullOrWhiteSpace(name))
                {
                    return;
                }

                string desc = Marshal.PtrToStringUTF8(info.Description) ?? name;
                int channels = Math.Clamp((int)info.SampleSpec.Channels, 1, 16);
                int rate = info.SampleSpec.Rate is >= 8000 and <= 384000
                    ? (int)info.SampleSpec.Rate
                    : defaultSampleRate;
                bool isDefault = string.Equals(name, defaultSourceName, StringComparison.Ordinal);
                bool isMonitor = name.EndsWith(".monitor", StringComparison.OrdinalIgnoreCase);

                var entry = new AudioDeviceInfo(
                    name,
                    desc,
                    AudioBackendType.PulseAudio,
                    channels,
                    2,
                    rate,
                    isDefault);

                if (isMonitor)
                {
                    monitors.Add(entry);
                }
                else
                {
                    physical.Add(entry);
                }
            };

            IntPtr opSources = ContextGetSourceInfoList(context, sourceCb, IntPtr.Zero);
            if (opSources != IntPtr.Zero)
            {
                try
                {
                    while (!sourcesDone && OperationGetState(opSources) == PaOperationRunning && deadline.ElapsedMilliseconds < timeoutMs)
                    {
                        IterateOnce(mainloop, 20_000);
                    }
                }
                finally
                {
                    OperationUnref(opSources);
                }
            }

            GC.KeepAlive(sourceCb);

            if (physical.Count > 0)
            {
                // Put default input first for convenience.
                physical.Sort((a, b) => b.IsDefault.CompareTo(a.IsDefault));
                return physical;
            }

            // Server is reachable, but only monitor sources (or none) exist; still expose default capture device.
            var fallback = new List<AudioDeviceInfo>
            {
                new("default", "System Default (PulseAudio / PipeWire)", AudioBackendType.PulseAudio, 2, 2, defaultSampleRate, true)
            };
            fallback.AddRange(monitors);
            return fallback;
        }
        catch
        {
            return [];
        }
        finally
        {
            if (context != IntPtr.Zero)
            {
                if (connected)
                {
                    try { ContextDisconnect(context); } catch { }
                }

                try { ContextUnref(context); } catch { }
            }

            if (mainloop != IntPtr.Zero)
            {
                try { MainloopFree(mainloop); } catch { }
            }
        }
    }

    private static void IterateOnce(IntPtr mainloop, int timeoutUs)
    {
        if (MainloopPrepare(mainloop, timeoutUs) >= 0 && MainloopPoll(mainloop) >= 0)
        {
            MainloopDispatch(mainloop);
        }
    }
}
