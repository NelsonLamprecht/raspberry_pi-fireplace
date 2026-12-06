using System.Reflection;
using System.Runtime.InteropServices;

namespace Fireplace;

/// <summary>
/// Minimal hand-written bindings for the parts of SDL2 we use. On the Pi, SDL2 comes
/// from the OS package (libsdl2-2.0-0) and drives the screen directly through DRM/KMS,
/// so no desktop or X server is needed.
///
/// Why hand-written instead of a NuGet wrapper: we use only ~25 functions, and this keeps
/// the published binary free of extra dependencies. [LibraryImport] is the source-generated
/// P/Invoke mechanism: the marshalling code is generated at compile time, so it is trim-safe
/// and has no runtime reflection cost.
///
/// All numeric constants below are copied from the SDL2 C headers (SDL.h, SDL_video.h,
/// SDL_render.h, SDL_pixels.h, SDL_audio.h, SDL_events.h, SDL_keycode.h). They are part of
/// SDL's stable ABI and will not change within SDL 2.x.
/// </summary>
internal static unsafe partial class Sdl
{
    /// <summary>Logical library name used by every [LibraryImport]; the resolver below maps it to the real file.</summary>
    private const string Lib = "SDL2";

    // ---- SDL_Init flags (SDL.h). Combine with bitwise OR. ----
    /// <summary>SDL_INIT_AUDIO: start the audio subsystem.</summary>
    public const uint INIT_AUDIO = 0x00000010;
    /// <summary>SDL_INIT_VIDEO: start the video subsystem (implies the events subsystem).</summary>
    public const uint INIT_VIDEO = 0x00000020;
    /// <summary>SDL_INIT_EVENTS: start the event queue (keyboard, quit requests).</summary>
    public const uint INIT_EVENTS = 0x00004000;

    // ---- SDL_WindowFlags (SDL_video.h) ----
    /// <summary>
    /// SDL_WINDOW_FULLSCREEN_DESKTOP (= SDL_WINDOW_FULLSCREEN 0x1 | 0x1000). Fullscreen at the display's
    /// current mode instead of switching resolution, so the TV is never put through a mode change.
    /// </summary>
    public const uint WINDOW_FULLSCREEN_DESKTOP = 0x00001001;
    /// <summary>SDL_WINDOW_SHOWN: the window is visible.</summary>
    public const uint WINDOW_SHOWN = 0x00000004;
    /// <summary>SDL_WINDOW_RESIZABLE: user may resize (only used in --windowed mode).</summary>
    public const uint WINDOW_RESIZABLE = 0x00000020;
    /// <summary>SDL_WINDOWPOS_CENTERED (0x2FFF0000 | display 0): let SDL centre the window on the primary display.</summary>
    public const int WINDOWPOS_CENTERED = 0x2FFF0000;

    // ---- SDL_RendererFlags (SDL_render.h) ----
    /// <summary>SDL_RENDERER_ACCELERATED: use the GPU (OpenGL ES on the Pi). If unavailable we fall back to software.</summary>
    public const uint RENDERER_ACCELERATED = 0x2;
    /// <summary>SDL_RENDERER_PRESENTVSYNC: RenderPresent waits for the display's vertical blank, giving tear-free output and capping the frame rate at the refresh rate.</summary>
    public const uint RENDERER_PRESENTVSYNC = 0x4;

    // ---- Pixel / texture constants (SDL_pixels.h, SDL_render.h) ----
    /// <summary>
    /// SDL_PIXELFORMAT_ARGB8888: one 32-bit word per pixel, 0xAARRGGBB. This is what FireRenderer.Pack produces.
    /// The value is SDL_DEFINE_PIXELFORMAT(PACKED32, ARGB, 8888, 32 bits, 4 bytes) = 0x16362004.
    /// </summary>
    public const uint PIXELFORMAT_ARGB8888 = 0x16362004;
    /// <summary>SDL_TEXTUREACCESS_STREAMING: the texture is updated often from CPU memory (we upload a new frame every frame).</summary>
    public const int TEXTUREACCESS_STREAMING = 1;

    // ---- Audio / events ----
    /// <summary>AUDIO_F32SYS: 32-bit float samples in the machine's native byte order (little-endian on ARM/x86). 0x8120 = float | 32 bits | LSB.</summary>
    public const ushort AUDIO_F32SYS = 0x8120;
    /// <summary>SDL_QUIT event type: the window was closed or SIGTERM was delivered.</summary>
    public const uint EVENT_QUIT = 0x100;
    /// <summary>SDL_KEYDOWN event type: a keyboard key was pressed.</summary>
    public const uint EVENT_KEYDOWN = 0x300;
    /// <summary>SDLK_ESCAPE: keycode for the Escape key (ASCII 27).</summary>
    public const int KEY_ESCAPE = 27;
    /// <summary>SDLK_q: keycode for the Q key (SDL keycodes for letters are their lowercase ASCII value).</summary>
    public const int KEY_Q = 'q';

    /// <summary>
    /// Mirror of SDL_AudioSpec. Field order and types must match the C struct exactly
    /// because the struct is passed to SDL by pointer. Total size 32 bytes on 64-bit.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct AudioSpec
    {
        /// <summary>Sample rate in Hz (frames per second).</summary>
        public int freq;
        /// <summary>Sample format, e.g. AUDIO_F32SYS.</summary>
        public ushort format;
        /// <summary>Number of channels: 2 = stereo.</summary>
        public byte channels;
        /// <summary>Output only: the value that represents silence (0 for float).</summary>
        public byte silence;
        /// <summary>Buffer size in sample frames; must be a power of two. Smaller = lower latency, higher risk of underruns.</summary>
        public ushort samples;
        /// <summary>Unused padding the C struct contains.</summary>
        public ushort padding;
        /// <summary>Output only: buffer size in bytes.</summary>
        public uint size;
        /// <summary>Audio callback pointer. We leave it NULL because we use SDL_QueueAudio (push model) instead of a callback.</summary>
        public IntPtr callback;
        /// <summary>User data for the callback (unused).</summary>
        public IntPtr userdata;
    }

    /// <summary>
    /// SDL_Event is a 56-byte C union (SDL_EVENT_PADDING). We only need the event type and, for key events,
    /// the key symbol, so we declare just those two fields at their known offsets and reserve the full size
    /// so SDL never writes past our buffer.
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 56)]
    public struct Event
    {
        /// <summary>Offset 0 in every event variant: the event type (EVENT_QUIT, EVENT_KEYDOWN, ...).</summary>
        [FieldOffset(0)] public uint type;
        /// <summary>
        /// For SDL_KeyboardEvent: layout is type(4) timestamp(4) windowID(4) state(1) repeat(1) pad(2) then
        /// SDL_Keysym { scancode(4) sym(4) ... }. So scancode is at offset 16 and the keycode "sym" is at offset 20.
        /// </summary>
        [FieldOffset(20)] public int keySym;
    }

    static Sdl()
    {
        // The unversioned libSDL2.so only exists with the -dev package; the runtime
        // package (libsdl2-2.0-0) ships libSDL2-2.0.so.0, so look for that first.
        // The last two names let the same code run on Windows and macOS when developing.
        NativeLibrary.SetDllImportResolver(typeof(Sdl).Assembly, (name, asm, path) =>
        {
            if (name != Lib)
            {
                return IntPtr.Zero; // not ours: use the default resolution
            }

            foreach (var candidate in new[] { "libSDL2-2.0.so.0", "libSDL2-2.0.so", "libSDL2.so", "SDL2.dll", "libSDL2.dylib" })
            {
                if (NativeLibrary.TryLoad(candidate, asm, path, out var h))
                {
                    return h;
                }
            }

            return IntPtr.Zero; // nothing found: the first SDL call will throw DllNotFoundException
        });
    }

    /// <summary>Does nothing by itself; calling it forces the static constructor above to install the library resolver before the first SDL call.</summary>
    public static void EnsureLoaded()
    { /* triggers static ctor */
    }

    // ---- Core ----
    /// <summary>SDL_Init: start subsystems. Returns 0 on success, negative on failure.</summary>
    [LibraryImport(Lib, EntryPoint = "SDL_Init")] public static partial int Init(uint flags);
    /// <summary>SDL_Quit: shut everything down and restore the console.</summary>
    [LibraryImport(Lib, EntryPoint = "SDL_Quit")] public static partial void Quit();
    [LibraryImport(Lib, EntryPoint = "SDL_GetError")] private static partial IntPtr GetErrorPtr();
    /// <summary>The last SDL error message (SDL owns the string, so we copy it).</summary>
    public static string GetError() => Marshal.PtrToStringUTF8(GetErrorPtr()) ?? "";

    /// <summary>SDL_SetHint: tweak SDL behaviour by name, e.g. "SDL_RENDER_VSYNC" = "1". Must be set before the object it affects is created.</summary>
    [LibraryImport(Lib, EntryPoint = "SDL_SetHint", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int SetHint(string name, string value);

    [LibraryImport(Lib, EntryPoint = "SDL_GetCurrentVideoDriver")] private static partial IntPtr GetCurrentVideoDriverPtr();
    /// <summary>Name of the active video backend, e.g. "KMSDRM" on the Pi, "x11" on a desktop; "?" if unknown.</summary>
    public static string CurrentVideoDriver() => Marshal.PtrToStringUTF8(GetCurrentVideoDriverPtr()) ?? "?";
    [LibraryImport(Lib, EntryPoint = "SDL_GetCurrentAudioDriver")] private static partial IntPtr GetCurrentAudioDriverPtr();
    /// <summary>Name of the active audio backend, e.g. "alsa"; "?" if unknown.</summary>
    public static string CurrentAudioDriver() => Marshal.PtrToStringUTF8(GetCurrentAudioDriverPtr()) ?? "?";

    // ---- Window / renderer ----
    /// <summary>SDL_CreateWindow. In fullscreen-desktop mode the width/height are ignored and the display's own size is used.</summary>
    [LibraryImport(Lib, EntryPoint = "SDL_CreateWindow", StringMarshalling = StringMarshalling.Utf8)]
    public static partial IntPtr CreateWindow(string title, int x, int y, int w, int h, uint flags);
    [LibraryImport(Lib, EntryPoint = "SDL_DestroyWindow")] public static partial void DestroyWindow(IntPtr window);

    /// <summary>SDL_CreateRenderer. index -1 means "first driver that supports the requested flags".</summary>
    [LibraryImport(Lib, EntryPoint = "SDL_CreateRenderer")] public static partial IntPtr CreateRenderer(IntPtr window, int index, uint flags);
    [LibraryImport(Lib, EntryPoint = "SDL_DestroyRenderer")] public static partial void DestroyRenderer(IntPtr renderer);
    /// <summary>The real pixel size of the output (differs from the window size on high-DPI displays).</summary>
    [LibraryImport(Lib, EntryPoint = "SDL_GetRendererOutputSize")] public static partial int GetRendererOutputSize(IntPtr renderer, out int w, out int h);
    [LibraryImport(Lib, EntryPoint = "SDL_RenderClear")] public static partial int RenderClear(IntPtr renderer);
    /// <summary>SDL_RenderCopy: draw a texture. Passing NULL (IntPtr.Zero) for both rectangles means "whole texture to the whole screen", which is how the small frame gets stretched to fill the TV.</summary>
    [LibraryImport(Lib, EntryPoint = "SDL_RenderCopy")] public static partial int RenderCopy(IntPtr renderer, IntPtr texture, IntPtr src, IntPtr dst);
    [LibraryImport(Lib, EntryPoint = "SDL_RenderPresent")] public static partial void RenderPresent(IntPtr renderer);

    [LibraryImport(Lib, EntryPoint = "SDL_CreateTexture")] public static partial IntPtr CreateTexture(IntPtr renderer, uint format, int access, int w, int h);
    [LibraryImport(Lib, EntryPoint = "SDL_DestroyTexture")] public static partial void DestroyTexture(IntPtr texture);
    /// <summary>SDL_UpdateTexture: copy CPU pixels into the texture. pitch is the byte length of one row (width * 4 for ARGB8888). A NULL rect updates the whole texture.</summary>
    [LibraryImport(Lib, EntryPoint = "SDL_UpdateTexture")] public static partial int UpdateTexture(IntPtr texture, IntPtr rect, void* pixels, int pitch);

    // ---- Input / timing ----
    /// <summary>SDL_PollEvent: non-blocking; returns 1 and fills the event if one is waiting, otherwise 0.</summary>
    [LibraryImport(Lib, EntryPoint = "SDL_PollEvent")] public static partial int PollEvent(out Event e);
    /// <summary>SDL_ShowCursor: 0 hides the mouse pointer, 1 shows it, -1 queries.</summary>
    [LibraryImport(Lib, EntryPoint = "SDL_ShowCursor")] public static partial int ShowCursor(int toggle);
    /// <summary>Milliseconds since SDL started, as a 64-bit value that does not wrap (the 32-bit one wraps after ~49 days, which matters for an always-on appliance).</summary>
    [LibraryImport(Lib, EntryPoint = "SDL_GetTicks64")] public static partial ulong GetTicks64();
    [LibraryImport(Lib, EntryPoint = "SDL_Delay")] public static partial void Delay(uint ms);

    // ---- Audio (push model) ----
    /// <summary>SDL_OpenAudioDevice. device=null picks the system default (set to the HDMI card by /etc/asound.conf). allowedChanges=0 asks SDL to convert to exactly what we requested if the hardware differs. Returns a device id (&gt;0) or 0 on failure. The device starts paused.</summary>
    [LibraryImport(Lib, EntryPoint = "SDL_OpenAudioDevice", StringMarshalling = StringMarshalling.Utf8)]
    public static partial uint OpenAudioDevice(string? device, int isCapture, in AudioSpec desired, out AudioSpec obtained, int allowedChanges);
    [LibraryImport(Lib, EntryPoint = "SDL_CloseAudioDevice")] public static partial void CloseAudioDevice(uint dev);
    /// <summary>SDL_PauseAudioDevice: pause=0 starts playback, 1 stops it.</summary>
    [LibraryImport(Lib, EntryPoint = "SDL_PauseAudioDevice")] public static partial void PauseAudioDevice(uint dev, int pause);
    /// <summary>SDL_QueueAudio: append len BYTES of samples to the device's internal queue.</summary>
    [LibraryImport(Lib, EntryPoint = "SDL_QueueAudio")] public static partial int QueueAudio(uint dev, void* data, uint len);
    /// <summary>SDL_GetQueuedAudioSize: bytes still waiting to be played. We use this to keep the queue topped up.</summary>
    [LibraryImport(Lib, EntryPoint = "SDL_GetQueuedAudioSize")] public static partial uint GetQueuedAudioSize(uint dev);
}
