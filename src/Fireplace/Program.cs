using System.Runtime.InteropServices;

namespace Fireplace;

internal static unsafe class Program
{
    private static int Main(string[] args)
    {
        var o = Options.Parse(args);
        if (o.Help) { Options.PrintHelp(); return 0; }

        Sdl.EnsureLoaded();
        if (o.VideoDriver is { } vd) Environment.SetEnvironmentVariable("SDL_VIDEODRIVER", vd);
        if (o.AudioDriver is { } ad) Environment.SetEnvironmentVariable("SDL_AUDIODRIVER", ad);
        Sdl.SetHint("SDL_RENDER_VSYNC", "1");
        Sdl.SetHint("SDL_RENDER_SCALE_QUALITY", "linear");

        // Audio is best effort: a missing sound device must never stop the picture.
        bool wantAudio = !o.NoAudio;
        uint initFlags = Sdl.INIT_VIDEO | Sdl.INIT_EVENTS | (wantAudio ? Sdl.INIT_AUDIO : 0);
        if (Sdl.Init(initFlags) != 0)
        {
            Console.Error.WriteLine($"SDL_Init failed: {Sdl.GetError()}");
            if (wantAudio && Sdl.Init(Sdl.INIT_VIDEO | Sdl.INIT_EVENTS) == 0)
            {
                Console.Error.WriteLine("Continuing without audio.");
                wantAudio = false;
            }
            else return 1;
        }

        uint winFlags = Sdl.WINDOW_SHOWN | (o.Windowed ? Sdl.WINDOW_RESIZABLE : Sdl.WINDOW_FULLSCREEN_DESKTOP);
        IntPtr window = Sdl.CreateWindow("Fireplace", Sdl.WINDOWPOS_CENTERED, Sdl.WINDOWPOS_CENTERED,
                                         o.WindowW, o.WindowH, winFlags);
        if (window == IntPtr.Zero) { Console.Error.WriteLine($"CreateWindow failed: {Sdl.GetError()}"); return 1; }

        IntPtr renderer = Sdl.CreateRenderer(window, -1, Sdl.RENDERER_ACCELERATED | Sdl.RENDERER_PRESENTVSYNC);
        if (renderer == IntPtr.Zero)
        {
            Console.Error.WriteLine($"Accelerated renderer unavailable ({Sdl.GetError()}); using software.");
            renderer = Sdl.CreateRenderer(window, -1, 0);
            if (renderer == IntPtr.Zero) { Console.Error.WriteLine($"CreateRenderer failed: {Sdl.GetError()}"); return 1; }
        }
        Sdl.ShowCursor(0);
        Sdl.GetRendererOutputSize(renderer, out int outW, out int outH);
        Console.WriteLine($"Video: {Sdl.CurrentVideoDriver()} {outW}x{outH}; internal {o.RenderW}x{o.RenderH}");

        var fire = new FireRenderer(o.RenderW, o.RenderH);
        IntPtr tex = Sdl.CreateTexture(renderer, Sdl.PIXELFORMAT_ARGB8888, Sdl.TEXTUREACCESS_STREAMING, fire.W, fire.H);

        // ---- audio
        uint audioDev = 0;
        FireAudio? audio = null;
        if (wantAudio)
        {
            audio = new FireAudio { Volume = o.Volume };
            audio.Popped += fire.Pop;
            var want = new Sdl.AudioSpec { freq = FireAudio.SampleRate, format = Sdl.AUDIO_F32SYS, channels = 2, samples = 1024 };
            audioDev = Sdl.OpenAudioDevice(o.AudioDevice, 0, want, out var got, 0);
            if (audioDev == 0)
            {
                Console.Error.WriteLine($"Audio open failed: {Sdl.GetError()} (continuing silent)");
                audio = null;
            }
            else
            {
                Console.WriteLine($"Audio: {Sdl.CurrentAudioDriver()} {got.freq} Hz, {got.channels} ch");
                Sdl.PauseAudioDevice(audioDev, 0);
            }
        }

        // ---- main loop: simulation at a fixed 30 Hz, presentation at display refresh
        const double StepDt = 1.0 / 30.0;
        var audioBuf = new float[2 * 1024];
        double sim = 0, prev = Sdl.GetTicks64() / 1000.0, start = prev, acc = 0;
        int frames = 0; double fpsT = prev;
        bool quit = false;

        while (!quit)
        {
            while (Sdl.PollEvent(out var e) != 0)
            {
                if (e.type == Sdl.EVENT_QUIT) quit = true;
                else if (e.type == Sdl.EVENT_KEYDOWN && (e.keySym == Sdl.KEY_ESCAPE || e.keySym == Sdl.KEY_Q)) quit = true;
            }
            if (PosixSignals.Stop) quit = true;

            double now = Sdl.GetTicks64() / 1000.0;
            acc = Math.Min(acc + (now - prev), 0.25);
            prev = now;
            while (acc >= StepDt) { fire.Step((float)sim); sim += StepDt; acc -= StepDt; }

            // keep ~150 ms of audio queued
            if (audio != null)
            {
                uint target = (uint)(FireAudio.SampleRate * 2 * sizeof(float) * 0.15);
                int guard = 0;
                while (Sdl.GetQueuedAudioSize(audioDev) < target && guard++ < 16)
                {
                    audio.Generate(audioBuf);
                    fixed (float* p = audioBuf) Sdl.QueueAudio(audioDev, p, (uint)(audioBuf.Length * sizeof(float)));
                }
            }

            fire.Render((float)sim);
            fixed (uint* px = fire.Pixels) Sdl.UpdateTexture(tex, IntPtr.Zero, px, fire.W * 4);
            Sdl.RenderClear(renderer);
            Sdl.RenderCopy(renderer, tex, IntPtr.Zero, IntPtr.Zero);
            Sdl.RenderPresent(renderer);

            if (o.ScreenshotPath != null && now - start >= o.ScreenshotAfter)
            {
                WritePpm(o.ScreenshotPath, fire);
                break;
            }
            if (o.ExitAfter > 0 && now - start >= o.ExitAfter) break;

            frames++;
            if (o.ShowFps && now - fpsT >= 2)
            {
                Console.WriteLine($"{frames / (now - fpsT):F1} fps");
                frames = 0; fpsT = now;
            }
        }

        if (audioDev != 0) Sdl.CloseAudioDevice(audioDev);
        Sdl.DestroyTexture(tex);
        Sdl.DestroyRenderer(renderer);
        Sdl.DestroyWindow(window);
        Sdl.Quit();
        return 0;
    }

    private static void WritePpm(string path, FireRenderer f)
    {
        using var fs = File.Create(path);
        fs.Write(System.Text.Encoding.ASCII.GetBytes($"P6\n{f.W} {f.H}\n255\n"));
        var row = new byte[f.W * 3];
        for (int y = 0; y < f.H; y++)
        {
            for (int x = 0; x < f.W; x++)
            {
                uint p = f.Pixels[y * f.W + x];
                row[x * 3] = (byte)(p >> 16); row[x * 3 + 1] = (byte)(p >> 8); row[x * 3 + 2] = (byte)p;
            }
            fs.Write(row);
        }
    }
}

/// <summary>Turns SIGTERM/SIGINT (systemctl stop, Ctrl+C) into a clean shutdown so the console is restored.</summary>
internal static class PosixSignals
{
    public static volatile bool Stop;
    static PosixSignals()
    {
        PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; Stop = true; });
        PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; Stop = true; });
    }
}

internal sealed class Options
{
    public bool Help, Windowed, NoAudio, ShowFps;
    public int WindowW = 1280, WindowH = 720;
    public int RenderW = 480, RenderH = 270;
    public float Volume = 0.8f;
    public string? VideoDriver, AudioDriver, AudioDevice, ScreenshotPath;
    public double ScreenshotAfter = 3, ExitAfter;

    public static void PrintHelp() => Console.WriteLine("""
        Fireplace - procedural wood fireplace with crackling audio

          --windowed              run in a window instead of full screen
          --size WxH              window size when --windowed (default 1280x720)
          --render WxH            internal render resolution (default 480x270; try 640x360)
          --volume 0..1           output volume (default 0.8; or env FIREPLACE_VOLUME)
          --no-audio              picture only
          --audio-device NAME     SDL audio device name (see docs; default = system default)
          --video-driver NAME     force SDL video driver (e.g. kmsdrm, x11)
          --audio-driver NAME     force SDL audio driver (e.g. alsa, pulseaudio)
          --fps                   print frames per second
          --exit-after SECONDS    quit after N seconds (testing)
          --screenshot FILE.ppm   save a frame after --screenshot-after seconds (default 3) and exit
          Esc or Q quits.
        """);

    public static Options Parse(string[] a)
    {
        var o = new Options();
        if (float.TryParse(Environment.GetEnvironmentVariable("FIREPLACE_VOLUME"),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ev))
            o.Volume = ev;
        for (int i = 0; i < a.Length; i++)
        {
            string s = a[i];
            string Next() => i + 1 < a.Length ? a[++i] : throw new ArgumentException($"{s} needs a value");
            switch (s)
            {
                case "-h": case "--help": o.Help = true; break;
                case "--windowed": o.Windowed = true; break;
                case "--no-audio": o.NoAudio = true; break;
                case "--fps": o.ShowFps = true; break;
                case "--size": (o.WindowW, o.WindowH) = Dim(Next()); break;
                case "--render": (o.RenderW, o.RenderH) = Dim(Next()); break;
                case "--volume": o.Volume = float.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--audio-device": o.AudioDevice = Next(); break;
                case "--video-driver": o.VideoDriver = Next(); break;
                case "--audio-driver": o.AudioDriver = Next(); break;
                case "--exit-after": o.ExitAfter = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                case "--screenshot": o.ScreenshotPath = Next(); break;
                case "--screenshot-after": o.ScreenshotAfter = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                default: Console.Error.WriteLine($"Ignoring unknown option {s}"); break;
            }
        }
        o.Volume = Math.Clamp(o.Volume, 0f, 1f);
        return o;
    }

    private static (int, int) Dim(string v)
    {
        var p = v.ToLowerInvariant().Split('x');
        return (int.Parse(p[0]), int.Parse(p[1]));
    }
}
