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
            // Blender names its first frame frame_0001.png.
            if (!LoopVideo.EncodeLoop(o.Ffmpeg, frameDir, 1, Fps, frames, fade, o.Width, o.Height, o.Preset, o.Crf, videoTmp))
            {
                return 1;
            }

            string wav = o.WavPath ?? Path.Combine(work, "audio.wav");
            Console.WriteLine("Synthesising looping crackle audio...");
            LoopVideo.WriteLoopingAudio(wav, frames / (double)Fps, fade / (double)Fps, o.Volume);

            Console.WriteLine("Combining picture and sound...");
            if (!LoopVideo.Mux(o.Ffmpeg, videoTmp, wav, o.Out))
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
