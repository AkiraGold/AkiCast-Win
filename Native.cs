using System.Runtime.InteropServices;
using System.Text;

namespace AkiCastWin;

/// <summary>P/Invoke bindings for akicast.dll. Layouts mirror include/akicast.h.</summary>
internal static class Lib
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void DiscoverFn(IntPtr device, IntPtr user);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void EventFn(IntPtr ctx, int eventCode, int code, [MarshalAs(UnmanagedType.LPStr)] string message, IntPtr user);

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct Config
    {
        public uint SampleRate;
        public ushort Channels;
        public ushort Pad0;
        public IntPtr User;
        public EventFn? OnEvent;
        public uint ConnectTimeoutMs;
        public uint Pad1;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct NativeDevice
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] Id;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)] public byte[] Name;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)] public byte[] Host;
        public ushort Port;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)] public byte[] Model;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct Stats
    {
        public ulong FramesAccepted;
        public ulong FramesDropped;
        public ulong Underruns;
        public uint QueuedFrames;
        public uint QueueCapacityFrames;
    }

    private const string Dll = "akicast.dll";

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void akicast_config_init(out Config cfg);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr akicast_create(ref Config cfg);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void akicast_destroy(IntPtr ctx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    internal static extern int akicast_connect(IntPtr ctx, string host, ushort port);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void akicast_disconnect(IntPtr ctx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int akicast_push_pcm(IntPtr ctx, short[] samples, UIntPtr frames);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr akicast_resampler_create(uint inputSampleRate);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void akicast_resampler_destroy(IntPtr resampler);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int akicast_resampler_process_f32(IntPtr resampler,
        [In] float[] interleaved, UIntPtr frames, out IntPtr output, out UIntPtr outputFrames);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int akicast_get_stats(IntPtr ctx, out Stats stats);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void akicast_set_volume(IntPtr ctx, int volume);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int akicast_get_volume(IntPtr ctx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void akicast_set_latency_ms(IntPtr ctx, uint latencyMs);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void akicast_set_latency_auto(IntPtr ctx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint akicast_get_latency_ms(IntPtr ctx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int akicast_is_connected(IntPtr ctx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int akicast_discover(uint timeoutMs, DiscoverFn onDevice, IntPtr user);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr akicast_version();

    internal static string Version => Marshal.PtrToStringUTF8(akicast_version()) ?? "";

    internal static string Utf8(byte[]? bytes) =>
        bytes is null ? "" : Encoding.UTF8.GetString(bytes).TrimEnd('\0');
}
