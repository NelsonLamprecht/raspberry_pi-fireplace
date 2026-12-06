using System.Diagnostics;
using System.Globalization;
using Fireplace.Export;

namespace Fireplace.Blender;

/// <summary>
/// Makes a looping fireplace video from a Blender fluid simulation.
///
///   1. Runs Blender in the background with blender/fireplace_scene.py. It bakes the fire and renders PNG frames.
///      We ask for <c>seconds + fade</c> seconds of frames: the extra part is used to blend the end into the start.
///   2. Runs ffmpeg to cross-fade the last frames with the first ones and encode H.264.
///   3. Synthesises the crackle sound with the same code as the Pi app, looped the same way (equal-power cross-fade).
///   4. Joins picture and sound into the final MP4.
/// </summary>
internal static class Program
{
    private const int Fps = 30;

    private static int Main(string[] args)
    {
        Opt o;
        try
        {
            o = Opt.Parse(args);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.Message);
            return 2;
        }

        if (o.Help)
        {
            Opt.PrintHelp();
            return 0;
        }

        int frames = (int)Math.Round(o.Seconds * Fps);     // frames in the finished clip (N)
        int fade = (int)Math.Round(o.FadeSeconds * Fps);   // frames cross-faded at the loop seam (F)
        if (fade < 1 || fade * 2 > frames)
        {
            Console.Error.WriteLine("--fade must be at least one frame and at most half of --seconds.");
            return 2;
        }

        string work = o.WorkDir ?? Path.Combine(Path.GetTempPath(), "fireplace-blender-" + Environment.ProcessId);
        string frameDir = Path.Combine(work, "frames");
        Directory.CreateDirectory(frameDir);

        try
        {
            if (!o.SkipRender)
            {
                // Blender renders N + F frames: the first F of them are the "what came just before" material.
                int rendered = frames + fade;
                if (!RunBlender(o, frameDir, rendered))
                {
                    return 1;
                }
            }

            string videoTmp = Path.Combine(work, "video.mp4");
            Console.WriteLine("Encoding video with a seamless loop...");
            if (!EncodeVideo(o, frameDir, frames, fade, videoTmp))
            {
                return 1;
            }

            string wav = o.WavPath ?? Path.Combine(work, "audio.wav");
            Console.WriteLine("Synthesising looping crackle audio...");
            WriteLoopingAudio(wav, frames / (double)Fps, fade / (double)Fps, o.Volume);

            Console.WriteLine("Combining picture and sound...");
            if (!Mux(o, videoTmp, wav))
            {
                return 1;
            }

            Console.WriteLine($"Done: {Path.GetFullPath(o.Out)}  ({o.Seconds:F0} s, loops seamlessly)");
            return 0;
        }
        finally
        {
            if (o.WorkDir == null && !o.KeepFrames)
            {
                try
                {
                    Directory.Delete(work, true);
                }
                catch
                {
                    // temp clean-up is best effort
                }
            }
        }
    }

    // ---------------------------------------------------------------------------------------- Blender

    private static bool RunBlender(Opt o, string frameDir, int frames)
    {
        string? blender = FindBlender(o.Blender);
        if (blender == null)
        {
            Console.Error.WriteLine("Could not find Blender. Install it from https://www.blender.org/download/ and either add it to PATH,\n" +
                                    "set the BLENDER environment variable, or pass --blender \"C:\\Program Files\\Blender Foundation\\Blender 4.2\\blender.exe\".");
            return false;
        }

        string? script = FindScript(o.Script);
        if (script == null)
        {
            Console.Error.WriteLine("Could not find blender/fireplace_scene.py (pass --script PATH).");
            return false;
        }

        var psi = new ProcessStartInfo(blender)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
        };

        // Everything before "--" is for Blender itself; everything after is read by our script.
        psi.ArgumentList.Add("-b");                    // background: no window
        psi.ArgumentList.Add("-P");                    // run this Python script
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("--");
        void Arg(string name, string value)
        {
            psi.ArgumentList.Add(name);
            psi.ArgumentList.Add(value);
        }

        Arg("--out", frameDir);
        Arg("--frames", frames.ToString(CultureInfo.InvariantCulture));
        Arg("--warmup", o.WarmupSeconds.ToString(CultureInfo.InvariantCulture));
        Arg("--fps", Fps.ToString(CultureInfo.InvariantCulture));
        Arg("--res", $"{o.Width}x{o.Height}");
        Arg("--samples", o.Samples.ToString(CultureInfo.InvariantCulture));
        Arg("--sim-res", o.SimRes.ToString(CultureInfo.InvariantCulture));
        if (o.BlendFile != null)
        {
            Arg("--blend", Path.GetFullPath(o.BlendFile));
        }

        if (o.Gpu)
        {
            psi.ArgumentList.Add("--gpu");
        }

        if (o.NoFire)
        {
            psi.ArgumentList.Add("--no-fire");
        }

        Console.WriteLine($"Starting Blender ({blender}). Baking the fire first, then rendering {frames} frames...");
        using var p = Process.Start(psi)!;
        string? line;
        while ((line = p.StandardOutput.ReadLine()) != null)
        {
            // Blender is chatty; show only our own progress lines and anything that looks like a problem.
            if (line.StartsWith("RENDERED") || line.StartsWith("Baking") || line.StartsWith("note:") ||
                line.Contains("Error", StringComparison.OrdinalIgnoreCase) || line.Contains("Traceback"))
            {
                Console.WriteLine("  " + line);
            }
        }

        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            Console.Error.WriteLine($"Blender exited with code {p.ExitCode}.");
            return false;
        }

        int made = Directory.GetFiles(frameDir, "frame_*.png").Length;
        if (made < frames)
        {
            Console.Error.WriteLine($"Blender produced {made} of {frames} frames; see its messages above.");
            return false;
        }

        return true;
    }

    private static string? FindBlender(string? given)
    {
        if (given != null)
        {
            return File.Exists(given) ? given : null;
        }

        string? env = Environment.GetEnvironmentVariable("BLENDER");
        if (!string.IsNullOrEmpty(env) && File.Exists(env))
        {
            return env;
        }

        // On PATH?
        string exe = OperatingSystem.IsWindows() ? "blender.exe" : "blender";
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (dir.Length > 0 && File.Exists(Path.Combine(dir, exe)))
            {
                return Path.Combine(dir, exe);
            }
        }

        // Default install folders: newest version first.
        var roots = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        }

        foreach (string root in roots)
        {
            string foundation = Path.Combine(root, "Blender Foundation");
            if (Directory.Exists(foundation))
            {
                foreach (string d in Directory.GetDirectories(foundation, "Blender *").OrderByDescending(x => x))
                {
                    string candidate = Path.Combine(d, "blender.exe");
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
        }

        if (OperatingSystem.IsMacOS() && File.Exists("/Applications/Blender.app/Contents/MacOS/Blender"))
        {
            return "/Applications/Blender.app/Contents/MacOS/Blender";
        }

        return null;
    }

    private static string? FindScript(string? given)
    {
        if (given != null)
        {
            return File.Exists(given) ? Path.GetFullPath(given) : null;
        }

        // Next to the program (copied at build time), or in the repository when run from the source tree.
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string candidate = Path.Combine(dir, "blender", "fireplace_scene.py");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
        }

        return null;
    }

    // ---------------------------------------------------------------------------------------- ffmpeg

    private static bool EncodeVideo(Opt o, string frameDir, int n, int f, string outFile)
    {
        int m = n + f;   // frames Blender rendered
        // Frames 0 .. F-1 are the "before the clip" part, F .. N-1 the body, N .. M-1 the tail.
        // The tail is blended (weight of the pre-roll rising from 0 to 1) with the pre-roll, and put at the end.
        // Result: N frames whose last frame leads naturally into the first one.
        string filter =
            $"[0:v]format=gbrp,split=3[a][b][c];" +
            $"[a]trim=start_frame={f}:end_frame={n},setpts=PTS-STARTPTS[head];" +
            $"[b]trim=start_frame={n}:end_frame={m},setpts=PTS-STARTPTS[tail];" +
            $"[c]trim=start_frame=0:end_frame={f},setpts=PTS-STARTPTS[pre];" +
            // N below is ffmpeg's own frame counter (0, 1, 2 ...), so the weight N/F goes from 0 to just under 1.
            $"[tail][pre]blend=all_expr='A*(1-N/{f})+B*(N/{f})'[mix];" +
            $"[head][mix]concat=n=2:v=1:a=0,scale={o.Width}:{o.Height}:flags=lanczos,format=yuv420p[v]";

        var psi = new ProcessStartInfo(o.Ffmpeg) { UseShellExecute = false, RedirectStandardError = true };
        foreach (string a in new[] { "-hide_banner", "-loglevel", "error", "-y", "-framerate", Fps.ToString(), "-i", Path.Combine(frameDir, "frame_%04d.png"),
                                     "-filter_complex", filter, "-map", "[v]", "-c:v", "libx264", "-preset", o.Preset, "-crf", o.Crf.ToString(),
                                     "-g", (Fps * 2).ToString(), "-movflags", "+faststart", outFile })
        {
            psi.ArgumentList.Add(a);
        }

        return RunTool(psi, "ffmpeg (video)");
    }

    private static bool Mux(Opt o, string video, string wav)
    {
        var psi = new ProcessStartInfo(o.Ffmpeg) { UseShellExecute = false, RedirectStandardError = true };
        foreach (string a in new[] { "-hide_banner", "-loglevel", "error", "-y", "-i", video, "-i", wav, "-c:v", "copy", "-c:a", "aac",
                                     "-b:a", "192k", "-shortest", "-movflags", "+faststart", o.Out })
        {
            psi.ArgumentList.Add(a);
        }

        return RunTool(psi, "ffmpeg (mux)");
    }

    private static bool RunTool(ProcessStartInfo psi, string label)
    {
        try
        {
            using var p = Process.Start(psi)!;
            string err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0)
            {
                Console.Error.WriteLine($"{label} failed:\n{err}");
                return false;
            }

            return true;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Could not start '{psi.FileName}': {e.Message}\nInstall ffmpeg (https://ffmpeg.org/download.html) or pass --ffmpeg PATH.");
            return false;
        }
    }

    // ---------------------------------------------------------------------------------------- audio

    /// <summary>
    /// Writes <paramref name="seconds"/> of crackle that loops without a click. It generates an extra
    /// <paramref name="fadeSeconds"/> of audio "before the start" and blends it into the end of the clip with an
    /// equal-power cross-fade (gains cos and sin, so that cos^2 + sin^2 = 1 and the loudness stays constant).
    /// </summary>
    private static void WriteLoopingAudio(string path, double seconds, double fadeSeconds, float volume)
    {
        var audio = new FireAudio { Volume = volume };
        int rate = FireAudio.SampleRate;
        int total = (int)Math.Round(seconds * rate);
        int fade = (int)Math.Round(fadeSeconds * rate);

        // Warm-up so the roar filters have settled; the last `fade` samples of it are the "before the start" material.
        var scratch = new float[2 * rate];
        for (int i = 0; i < 3; i++)
        {
            audio.Generate(scratch);
        }

        var pre = new float[fade * 2];
        audio.Generate(pre);

        using var wav = new WavWriter(path, rate, 2);
        var chunk = new float[2 * 4096];
        int body = total - fade;
        for (int done = 0; done < body; done += 4096)
        {
            int n = Math.Min(4096, body - done);
            var span = chunk.AsSpan(0, n * 2);
            audio.Generate(span);
            wav.WriteFloat(span);
        }

        var tail = new float[fade * 2];
        audio.Generate(tail);
        var mixed = new float[fade * 2];
        for (int s = 0; s < fade; s++)
        {
            float theta = s / (float)fade * (MathF.PI / 2);   // 0 .. just under 90 degrees across the fade
            float gainTail = MathF.Cos(theta), gainPre = MathF.Sin(theta);
            mixed[2 * s] = (tail[2 * s] * gainTail) + (pre[2 * s] * gainPre);
            mixed[2 * s + 1] = (tail[2 * s + 1] * gainTail) + (pre[2 * s + 1] * gainPre);
        }

        wav.WriteFloat(mixed);
    }
}

internal sealed class Opt
{
    public bool Help, SkipRender, KeepFrames, Gpu, NoFire;
    public double Seconds = 60, FadeSeconds = 3, WarmupSeconds = 4;
    public int Width = 1920, Height = 1080, Samples = 64, SimRes = 128, Crf = 18;
    public float Volume = 0.9f;
    public string Out = "fireplace-blender.mp4", Ffmpeg = "ffmpeg", Preset = "slow";
    public string? Blender, Script, WorkDir, WavPath, BlendFile;

    public static void PrintHelp() => Console.WriteLine("""
        FireplaceBlender - render a Blender fire simulation into a seamlessly looping MP4 with crackle sound

          --seconds N        clip length (default 60)
          --out FILE.mp4     output file (default fireplace-blender.mp4)
          --size WxH         video size (default 1920x1080)
          --samples N        Cycles samples per pixel: 32 draft, 64 good, 256 very clean (default 64)
          --sim-res N        fire simulation resolution: 64 quick, 128 good, 256+ detailed (default 128)
          --fade N           loop cross-fade in seconds (default 3)
          --warmup N         seconds simulated before the first frame (default 4)
          --gpu              render on the GPU if Blender finds one (much faster)
          --no-fire          render only the room and logs, for a quick lighting preview
          --blend FILE.blend also save the scene so you can open and tweak it in Blender
          --blender PATH     blender executable (default: BLENDER env var, PATH, or the usual install folders)
          --script PATH      blender/fireplace_scene.py (default: found automatically)
          --ffmpeg PATH      ffmpeg executable (default: ffmpeg from PATH)
          --work DIR         keep frames and temp files here
          --skip-render      re-encode the frames already in --work (no Blender run)
          --keep-frames      keep the temp folder
          --crf N            H.264 quality, lower = better and bigger (default 18)
          --preset NAME      x264 preset (default slow)
          --volume 0..1      sound level (default 0.9)
          --wav FILE.wav     also keep the sound as a WAV
        """);

    public static Opt Parse(string[] a)
    {
        var o = new Opt();
        var inv = CultureInfo.InvariantCulture;
        for (int i = 0; i < a.Length; i++)
        {
            string s = a[i];
            string Next() => i + 1 < a.Length ? a[++i] : throw new ArgumentException($"{s} needs a value");
            switch (s)
            {
                case "-h":
                case "--help":
                    o.Help = true;
                    break;
                case "--seconds":
                    o.Seconds = double.Parse(Next(), inv);
                    break;
                case "--fade":
                    o.FadeSeconds = double.Parse(Next(), inv);
                    break;
                case "--warmup":
                    o.WarmupSeconds = double.Parse(Next(), inv);
                    break;
                case "--out":
                    o.Out = Next();
                    break;
                case "--size":
                    var p = Next().ToLowerInvariant().Split('x');
                    o.Width = int.Parse(p[0]);
                    o.Height = int.Parse(p[1]);
                    break;
                case "--samples":
                    o.Samples = int.Parse(Next());
                    break;
                case "--sim-res":
                    o.SimRes = int.Parse(Next());
                    break;
                case "--gpu":
                    o.Gpu = true;
                    break;
                case "--no-fire":
                    o.NoFire = true;
                    break;
                case "--blend":
                    o.BlendFile = Next();
                    break;
                case "--blender":
                    o.Blender = Next();
                    break;
                case "--script":
                    o.Script = Next();
                    break;
                case "--ffmpeg":
                    o.Ffmpeg = Next();
                    break;
                case "--work":
                    o.WorkDir = Next();
                    break;
                case "--skip-render":
                    o.SkipRender = true;
                    break;
                case "--keep-frames":
                    o.KeepFrames = true;
                    break;
                case "--crf":
                    o.Crf = int.Parse(Next());
                    break;
                case "--preset":
                    o.Preset = Next();
                    break;
                case "--volume":
                    o.Volume = Math.Clamp(float.Parse(Next(), inv), 0f, 1f);
                    break;
                case "--wav":
                    o.WavPath = Next();
                    break;
                default:
                    throw new ArgumentException($"Unknown option {s} (try --help)");
            }
        }

        return o;
    }
}
