using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using ClipCutter.Core.Services;

namespace ClipCutter.Media;

internal enum MpvFormat
{
    None = 0,
    String = 1,
    OsdString = 2,
    Flag = 3,
    Int64 = 4,
    Double = 5
}

internal enum MpvEventId
{
    None = 0,
    Shutdown = 1,
    LogMessage = 2,
    GetPropertyReply = 3,
    SetPropertyReply = 4,
    CommandReply = 5,
    StartFile = 6,
    EndFile = 7,
    FileLoaded = 8,
    Idle = 11,
    Tick = 14,
    ClientMessage = 16,
    VideoReconfig = 17,
    AudioReconfig = 18,
    Seek = 20,
    PlaybackRestart = 21,
    PropertyChange = 22
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEvent
{
    public MpvEventId EventId;
    public int Error;
    public ulong ReplyUserdata;
    public nint Data;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEventProperty
{
    public nint Name;
    public MpvFormat Format;
    public nint Data;
}

internal enum MpvEndFileReason
{
    Eof = 0,
    Stop = 2,
    Quit = 3,
    Error = 4,
    Redirect = 5
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEventEndFile
{
    public int Reason;
    public int Error;
    public long PlaylistEntryId;
    public long PlaylistInsertId;
    public int PlaylistInsertNumEntries;
}

internal static unsafe partial class LibMpvNative
{
    private const string LibraryName = "libmpv-2";

    static LibMpvNative()
    {
        NativeLibrary.SetDllImportResolver(typeof(LibMpvNative).Assembly, ResolveLibrary);
    }

    private static int _vulkanChecked;

    private static void EnsureVulkanLoaderAvailable()
    {
        if (Interlocked.Exchange(ref _vulkanChecked, 1) != 0)
            return;

        // 1. Prefer the OS/GPU-driver Vulkan Loader (C:\Windows\System32\vulkan-1.dll) so modern drivers stay untouched.
        if (NativeLibrary.TryLoad("vulkan-1.dll", out _))
            return;

        // 2. On PCs without Vulkan drivers (VMs, RDP, old Intel GPUs), preload our bundled Apache-2.0 fallback vulkan-1.dll
        // so libmpv-2.dll's static import resolves cleanly and playback works via D3D11/OpenGL.
        var fallback = FfmpegLocator.LocateFallbackVulkanLoader();
        if (!string.IsNullOrWhiteSpace(fallback) && File.Exists(fallback))
        {
            if (NativeLibrary.TryLoad(fallback, out _))
            {
                AppLogger.Info("LibMpv", $"System vulkan-1.dll not found; preloaded fallback Vulkan loader from '{fallback}'.");
            }
            else
            {
                AppLogger.Warn("LibMpv", $"Failed to load fallback vulkan-1.dll from '{fallback}'.");
            }
        }
        else
        {
            AppLogger.Warn("LibMpv", "System vulkan-1.dll not found and no fallback vulkan-1.dll is available; libmpv-2.dll may fail to load.");
        }
    }

    private static nint ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LibraryName, StringComparison.OrdinalIgnoreCase))
            return nint.Zero;

        EnsureVulkanLoaderAvailable();

        var located = FfmpegLocator.Locate().LibMpvPath;
        if (!string.IsNullOrWhiteSpace(located) && File.Exists(located))
        {
            if (NativeLibrary.TryLoad(located, out var handle))
                return handle;
        }

        if (NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var defaultHandle))
            return defaultHandle;

        return nint.Zero;
    }

    [LibraryImport(LibraryName, EntryPoint = "mpv_create")]
    internal static partial nint Create();

    [LibraryImport(LibraryName, EntryPoint = "mpv_initialize")]
    internal static partial int Initialize(nint ctx);

    [LibraryImport(LibraryName, EntryPoint = "mpv_terminate_destroy")]
    internal static partial void TerminateDestroy(nint ctx);

    [LibraryImport(LibraryName, EntryPoint = "mpv_set_option_string", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int SetOptionString(nint ctx, string name, string data);

    [LibraryImport(LibraryName, EntryPoint = "mpv_set_property_string", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int SetPropertyString(nint ctx, string name, string data);

    [LibraryImport(LibraryName, EntryPoint = "mpv_set_property", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int SetProperty(nint ctx, string name, MpvFormat format, void* data);

    [LibraryImport(LibraryName, EntryPoint = "mpv_get_property", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int GetProperty(nint ctx, string name, MpvFormat format, void* data);

    [LibraryImport(LibraryName, EntryPoint = "mpv_get_property_string", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint GetPropertyString(nint ctx, string name);

    [LibraryImport(LibraryName, EntryPoint = "mpv_free")]
    internal static partial void Free(nint data);

    [LibraryImport(LibraryName, EntryPoint = "mpv_command")]
    internal static partial int Command(nint ctx, nint* args);

    [LibraryImport(LibraryName, EntryPoint = "mpv_command_async")]
    internal static partial int CommandAsync(nint ctx, ulong replyUserdata, nint* args);

    [LibraryImport(LibraryName, EntryPoint = "mpv_observe_property", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int ObserveProperty(nint ctx, ulong replyUserdata, string name, MpvFormat format);

    [LibraryImport(LibraryName, EntryPoint = "mpv_wait_event")]
    internal static partial MpvEvent* WaitEvent(nint ctx, double timeout);

    [LibraryImport(LibraryName, EntryPoint = "mpv_wakeup")]
    internal static partial void Wakeup(nint ctx);

    [LibraryImport(LibraryName, EntryPoint = "mpv_error_string")]
    internal static partial nint ErrorString(int error);

    internal static string GetErrorText(int error)
    {
        var ptr = ErrorString(error);
        return ptr == nint.Zero ? $"mpv error {error}" : Marshal.PtrToStringUTF8(ptr) ?? $"mpv error {error}";
    }

    internal static int CommandStrings(nint ctx, bool async, params string[] args)
    {
        var ptrs = new nint[args.Length + 1];
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                var bytes = Encoding.UTF8.GetBytes(args[i]);
                var mem = Marshal.AllocHGlobal(bytes.Length + 1);
                Marshal.Copy(bytes, 0, mem, bytes.Length);
                Marshal.WriteByte(mem, bytes.Length, 0);
                ptrs[i] = mem;
            }
            ptrs[args.Length] = nint.Zero;

            fixed (nint* p = ptrs)
            {
                return async ? CommandAsync(ctx, 0, p) : Command(ctx, p);
            }
        }
        finally
        {
            for (var i = 0; i < args.Length; i++)
            {
                if (ptrs[i] != nint.Zero)
                    Marshal.FreeHGlobal(ptrs[i]);
            }
        }
    }
}
