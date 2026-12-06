using System.Reflection;
using System.Runtime.InteropServices;

namespace Fireplace;

/// <summary>
/// Minimal hand-written bindings for the parts of SDL2 we use. On the Pi, SDL2 comes
/// from the OS package (libsdl2-2.0-0) and drives the screen directly through DRM/KMS,
/// so no desktop or X server is needed.
/// </summary>
internal static unsafe partial class Sdl
{
    private const string Lib = "SDL2";

    public const uint INIT_AUDIO = 0x00000010;
    public const uint INIT_VIDEO = 0x00000020;
    public const uint INIT_EVENTS = 0x00004000;

    public const uint WINDOW_FULLSCREEN_DESKTOP = 0x00001001;
    public const uint WINDOW_SHOWN = 0x00000004;
    public const uint WINDOW_RESIZABLE = 0x00000020;
    public const int WINDOWPOS_CENTERED = 0x2FFF0000;

    public const uint RENDERER_ACCELERATED = 0x2;
    public const uint RENDERER_PRESENTVSYNC = 0x4;

    public const uint PIXELFORMAT_ARGB8888 = 0x16362004;
    public const int TEXTUREACCESS_STREAMING = 1;

    public const ushort AUDIO_F32SYS = 0x8120; // little-endian float32
    public const uint EVENT_QUIT = 0x100;
    public const uint EVENT_KEYDOWN = 0x300;
    public const int KEY_ESCAPE = 27;
    public const int KEY_Q = 'q';

    [StructLayout(LayoutKind.Sequential)]
    public struct AudioSpec
    {
        public int freq;
        public ushort format;
        public byte channels;
        public byte silence;
        public ushort samples;
        public ushort padding;
        public uint size;
        public IntPtr callback;
        public IntPtr userdata;
    }

    /// <summary>SDL_Event is a 56-byte union; we only read the type and key symbol.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 56)]
    public struct Event
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(20)] public int keySym;
    }

    static Sdl()
    {
        // The unversioned libSDL2.so only exists with the -dev package; the runtime
        // package ships libSDL2-2.0.so.0, so look for that first.
        NativeLibrary.SetDllImportResolver(typeof(Sdl).Assembly, (name, asm, path) =>
        {
            if (name != Lib) return IntPtr.Zero;
            foreach (var candidate in new[] { "libSDL2-2.0.so.0", "libSDL2-2.0.so", "libSDL2.so", "SDL2.dll", "libSDL2.dylib" })
                if (NativeLibrary.TryLoad(candidate, asm, path, out var h)) return h;
            return IntPtr.Zero;
        });
    }

    public static void EnsureLoaded() { /* triggers static ctor */ }

    [LibraryImport(Lib, EntryPoint = "SDL_Init")] public static partial int Init(uint flags);
    [LibraryImport(Lib, EntryPoint = "SDL_Quit")] public static partial void Quit();
    [LibraryImport(Lib, EntryPoint = "SDL_GetError")] private static partial IntPtr GetErrorPtr();
    public static string GetError() => Marshal.PtrToStringUTF8(GetErrorPtr()) ?? "";

    [LibraryImport(Lib, EntryPoint = "SDL_SetHint", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int SetHint(string name, string value);

    [LibraryImport(Lib, EntryPoint = "SDL_GetCurrentVideoDriver")] private static partial IntPtr GetCurrentVideoDriverPtr();
    public static string CurrentVideoDriver() => Marshal.PtrToStringUTF8(GetCurrentVideoDriverPtr()) ?? "?";
    [LibraryImport(Lib, EntryPoint = "SDL_GetCurrentAudioDriver")] private static partial IntPtr GetCurrentAudioDriverPtr();
    public static string CurrentAudioDriver() => Marshal.PtrToStringUTF8(GetCurrentAudioDriverPtr()) ?? "?";

    [LibraryImport(Lib, EntryPoint = "SDL_CreateWindow", StringMarshalling = StringMarshalling.Utf8)]
    public static partial IntPtr CreateWindow(string title, int x, int y, int w, int h, uint flags);
    [LibraryImport(Lib, EntryPoint = "SDL_DestroyWindow")] public static partial void DestroyWindow(IntPtr window);

    [LibraryImport(Lib, EntryPoint = "SDL_CreateRenderer")] public static partial IntPtr CreateRenderer(IntPtr window, int index, uint flags);
    [LibraryImport(Lib, EntryPoint = "SDL_DestroyRenderer")] public static partial void DestroyRenderer(IntPtr renderer);
    [LibraryImport(Lib, EntryPoint = "SDL_GetRendererOutputSize")] public static partial int GetRendererOutputSize(IntPtr renderer, out int w, out int h);
    [LibraryImport(Lib, EntryPoint = "SDL_RenderClear")] public static partial int RenderClear(IntPtr renderer);
    [LibraryImport(Lib, EntryPoint = "SDL_RenderCopy")] public static partial int RenderCopy(IntPtr renderer, IntPtr texture, IntPtr src, IntPtr dst);
    [LibraryImport(Lib, EntryPoint = "SDL_RenderPresent")] public static partial void RenderPresent(IntPtr renderer);

    [LibraryImport(Lib, EntryPoint = "SDL_CreateTexture")] public static partial IntPtr CreateTexture(IntPtr renderer, uint format, int access, int w, int h);
    [LibraryImport(Lib, EntryPoint = "SDL_DestroyTexture")] public static partial void DestroyTexture(IntPtr texture);
    [LibraryImport(Lib, EntryPoint = "SDL_UpdateTexture")] public static partial int UpdateTexture(IntPtr texture, IntPtr rect, void* pixels, int pitch);

    [LibraryImport(Lib, EntryPoint = "SDL_PollEvent")] public static partial int PollEvent(out Event e);
    [LibraryImport(Lib, EntryPoint = "SDL_ShowCursor")] public static partial int ShowCursor(int toggle);
    [LibraryImport(Lib, EntryPoint = "SDL_GetTicks64")] public static partial ulong GetTicks64();
    [LibraryImport(Lib, EntryPoint = "SDL_Delay")] public static partial void Delay(uint ms);

    [LibraryImport(Lib, EntryPoint = "SDL_OpenAudioDevice", StringMarshalling = StringMarshalling.Utf8)]
    public static partial uint OpenAudioDevice(string? device, int isCapture, in AudioSpec desired, out AudioSpec obtained, int allowedChanges);
    [LibraryImport(Lib, EntryPoint = "SDL_CloseAudioDevice")] public static partial void CloseAudioDevice(uint dev);
    [LibraryImport(Lib, EntryPoint = "SDL_PauseAudioDevice")] public static partial void PauseAudioDevice(uint dev, int pause);
    [LibraryImport(Lib, EntryPoint = "SDL_QueueAudio")] public static partial int QueueAudio(uint dev, void* data, uint len);
    [LibraryImport(Lib, EntryPoint = "SDL_GetQueuedAudioSize")] public static partial uint GetQueuedAudioSize(uint dev);
}
