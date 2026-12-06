using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Fireplace.Export;

namespace Fireplace.Unreal;

/// <summary>
/// Makes a looping fireplace video with Unreal Engine 5 (Niagara Fluids fire, Lumen lighting, Movie Render Queue).
///
///   1. Finds (or creates) the small Unreal project in unreal/FireplaceUE.
///   2. Starts the Unreal Editor with unreal/fireplace_unreal.py. The script builds the scene (or keeps the one you
///      edited, with --keep-scene) and renders <c>seconds + fade</c> seconds of PNG frames through the Movie Render
///      Queue. The extra part is used to blend the end of the clip into its start.
///   3. Runs ffmpeg to cross-fade the last frames with the first ones and encode H.264 (shared with FireplaceBlender).
///   4. Synthesises the crackle sound with the same code as the Pi app, looped the same way, and muxes it in.
///
/// Settings travel to the Python script as a JSON file (path in FIREPLACE_UE_SETTINGS), and the script answers with a
/// result JSON file, because Unreal's own exit code does not tell whether a Python script inside it succeeded.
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

        if (o.SkipRender && o.WorkDir == null)
        {
            Console.Error.WriteLine("--skip-render needs --work DIR (the folder that already holds the frames).");
            return 2;
        }

        string work = Path.GetFullPath(o.WorkDir ?? Path.Combine(Path.GetTempPath(), "fireplace-unreal-" + Environment.ProcessId));
        string frameDir = Path.Combine(work, "frames");
        Directory.CreateDirectory(frameDir);
        bool succeeded = false;   // on failure the temp folder is kept, so the Unreal log can be read

        try
        {
            if (!o.SkipRender)
            {
                // Unreal renders N + F frames: the first F of them are the "what came just before" material.
                int rendered = frames + fade;
                if (!RunUnreal(o, work, frameDir, rendered))
                {
                    return 1;
                }

                if (o.BuildOnly)
                {
                    succeeded = true;
                    Console.WriteLine("Scene built and saved. Open unreal/FireplaceUE/FireplaceUE.uproject to look at it, then run again with --keep-scene.");
                    return 0;
                }
            }

            string videoTmp = Path.Combine(work, "video.mp4");
            Console.WriteLine("Encoding video with a seamless loop...");
            // The Movie Render Queue numbers frames from the sequence start, which the script sets to 0.
            if (!LoopVideo.EncodeLoop(o.Ffmpeg, frameDir, 0, Fps, frames, fade, o.Width, o.Height, o.Preset, o.Crf, videoTmp))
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
            succeeded = true;
            return 0;
        }
        finally
        {
            if (o.WorkDir == null && !o.KeepFrames && succeeded)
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

    // ---------------------------------------------------------------------------------------- Unreal

    private static bool RunUnreal(Opt o, string work, string frameDir, int frames)
    {
        string? editor = FindUnreal(o.Unreal);
        if (editor == null)
        {
            Console.Error.WriteLine("Could not find Unreal Engine (looked in the Epic Games Launcher's install list, Program Files and\n" +
                                    "<your user folder>\\Epic Games). Install Unreal Engine 5.5 or newer from the launcher, or\n" +
                                    "set the UNREAL_EDITOR environment variable or pass\n" +
                                    "  --unreal \"C:\\Program Files\\Epic Games\\UE_5.8\\Engine\\Binaries\\Win64\\UnrealEditor-Cmd.exe\"");
            return false;
        }

        string? script = FindInTree(o.Script, Path.Combine("unreal", "fireplace_unreal.py"));
        if (script == null)
        {
            Console.Error.WriteLine("Could not find unreal/fireplace_unreal.py (pass --script PATH).");
            return false;
        }

        string? project = FindOrCreateProject(o.Project);
        if (project == null)
        {
            return false;
        }

        // Settings for the Python script. Names match DEFAULTS in fireplace_unreal.py.
        string resultPath = Path.Combine(work, "unreal-result.json");
        File.Delete(resultPath);
        var settings = new Dictionary<string, object>
        {
            ["out_dir"] = frameDir,
            ["result"] = resultPath,
            ["frames"] = frames,
            ["fps"] = Fps,
            ["width"] = o.Width,
            ["height"] = o.Height,
            ["warmup"] = o.WarmupSeconds,
            ["spatial_samples"] = o.Spatial,
            ["temporal_samples"] = o.Temporal,
            ["exposure"] = o.Exposure,
            ["fire_system"] = o.FireSystem ?? "",
            ["fire_scale"] = o.FireScale,
            ["fire_offset"] = o.FireOffset,
            ["seed"] = o.Seed,
            ["keep_scene"] = o.KeepScene,
            ["build_only"] = o.BuildOnly,
            ["no_fire"] = o.NoFire,
        };
        string settingsPath = Path.Combine(work, "unreal-settings.json");
        File.WriteAllText(settingsPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));

        // Unreal reads its command line as ONE string with its own quoting rules, so it is built by hand here
        // rather than with ArgumentList (which would quote "-Key=value" pairs as a whole, confusing Unreal).
        //   -ExecutePythonScript  run our script once the editor has started
        //   -unattended           never wait for a click on a dialog (errors go to the log instead)
        //   -nosplash -nopause    no splash screen, and do not wait for a key press when finished
        //   -stdout -FullStdOutLogOutput   copy the whole log to standard output, which we read below
        var psi = new ProcessStartInfo(editor)
        {
            Arguments = $"\"{project}\" -ExecutePythonScript=\"{script}\" -unattended -nosplash -nopause -NoSound -log -stdout -FullStdOutLogOutput",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["FIREPLACE_UE_SETTINGS"] = settingsPath;

        string logPath = Path.Combine(work, "unreal.log");
        Console.WriteLine($"Starting Unreal ({editor}).");
        Console.WriteLine("The first run compiles thousands of shaders and can take 20+ minutes before any frame appears.");
        Console.WriteLine($"Full log: {logPath}");

        // The last 40 log lines are shown if anything goes wrong; 40 is enough for a Python traceback.
        var recent = new Queue<string>();
        using var logFile = new StreamWriter(logPath) { AutoFlush = true };
        var gate = new object();
        void OnLine(string? line)
        {
            if (line == null)
            {
                return;
            }

            lock (gate)
            {
                logFile.WriteLine(line);
                recent.Enqueue(line);
                if (recent.Count > 40)
                {
                    recent.Dequeue();
                }

                // Show only our own progress lines and anything that looks like a real problem.
                int mark = line.IndexOf("FIREPLACE:", StringComparison.Ordinal);
                if (mark >= 0)
                {
                    Console.WriteLine("  " + line[(mark + "FIREPLACE:".Length)..].Trim());
                }
                else if (line.Contains("LogPython: Error", StringComparison.Ordinal) ||
                         line.Contains("Fatal error", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("  " + line);
                }
            }
        }

        Process p;
        try
        {
            p = Process.Start(psi)!;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Could not start '{editor}': {e.Message}");
            return false;
        }

        using (p)
        {
            p.OutputDataReceived += (_, e) => OnLine(e.Data);
            p.ErrorDataReceived += (_, e) => OnLine(e.Data);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            // Report progress by counting finished PNGs every 15 seconds; rendering a frame can take seconds.
            int last = -1;
            while (!p.WaitForExit(15_000))
            {
                int made = CountFrames(frameDir);
                if (made != last && made > 0)
                {
                    Console.WriteLine($"  frames: {made} / {frames}");
                    last = made;
                }
            }

            p.WaitForExit();   // flushes the asynchronous output readers
            if (!File.Exists(resultPath))
            {
                Console.Error.WriteLine($"Unreal exited (code {p.ExitCode}) without finishing the script. Last log lines:");
                lock (gate)
                {
                    foreach (string l in recent)
                    {
                        Console.Error.WriteLine("  " + l);
                    }
                }

                return false;
            }
        }

        using var result = JsonDocument.Parse(File.ReadAllText(resultPath));
        bool ok = result.RootElement.GetProperty("ok").GetBoolean();
        string message = result.RootElement.GetProperty("message").GetString() ?? "";
        if (!ok)
        {
            Console.Error.WriteLine($"Unreal reported a problem: {message}\nSee {logPath}.");
            return false;
        }

        if (o.BuildOnly)
        {
            return true;
        }

        int count = CountFrames(frameDir);
        if (count < frames)
        {
            Console.Error.WriteLine($"Unreal produced {count} of {frames} frames; see {logPath}.");
            return false;
        }

        return true;
    }

    private static int CountFrames(string frameDir)
    {
        return Directory.Exists(frameDir) ? Directory.GetFiles(frameDir, "frame_*.png").Length : 0;
    }

    private static string? FindUnreal(string? given)
    {
        if (given != null)
        {
            return File.Exists(given) ? Path.GetFullPath(given) : null;
        }

        string? env = Environment.GetEnvironmentVariable("UNREAL_EDITOR");
        if (!string.IsNullOrEmpty(env) && File.Exists(env))
        {
            return env;
        }

        // On PATH?
        string exe = OperatingSystem.IsWindows() ? "UnrealEditor-Cmd.exe" : "UnrealEditor-Cmd";
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (dir.Length > 0 && File.Exists(Path.Combine(dir, exe)))
            {
                return Path.Combine(dir, exe);
            }
        }

        if (OperatingSystem.IsWindows())
        {
            // Every engine the Epic Games Launcher knows about, wherever it was installed, plus the usual folders
            // in case the launcher's list is missing. The newest version wins.
            var installs = new List<string>();
            installs.AddRange(LauncherInstalls());
            var roots = new List<string>
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Epic Games"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Epic Games"),
            };
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType == DriveType.Fixed)
                {
                    roots.Add(Path.Combine(drive.RootDirectory.FullName, "Epic Games"));
                    roots.Add(Path.Combine(drive.RootDirectory.FullName, "Program Files", "Epic Games"));
                }
            }

            foreach (string root in roots)
            {
                if (Directory.Exists(root))
                {
                    installs.AddRange(Directory.GetDirectories(root, "UE_*"));
                }
            }

            // Compare folder names as version numbers so that UE_5.10 would beat UE_5.9 (plain text would not).
            var newestFirst = installs
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(d => (Dir: d, Ver: EngineVersion(d)))
                .OrderByDescending(x => x.Ver);
            foreach (var install in newestFirst)
            {
                string candidate = Path.Combine(install.Dir, "Engine", "Binaries", "Win64", exe);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Reads the Epic Games Launcher's own list of installed apps (a JSON file in ProgramData) and returns the folders of
    /// the Unreal Engine installs ("AppName": "UE_5.8", "InstallLocation": "...").
    /// </summary>
    private static IEnumerable<string> LauncherInstalls()
    {
        string dat = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                                  "Epic", "UnrealEngineLauncher", "LauncherInstalled.dat");
        var found = new List<string>();
        try
        {
            if (File.Exists(dat))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(dat));
                foreach (var item in doc.RootElement.GetProperty("InstallationList").EnumerateArray())
                {
                    string app = item.TryGetProperty("AppName", out var a) ? a.GetString() ?? "" : "";
                    string where = item.TryGetProperty("InstallLocation", out var l) ? l.GetString() ?? "" : "";
                    if (app.StartsWith("UE_", StringComparison.OrdinalIgnoreCase) && where.Length > 0)
                    {
                        found.Add(where);
                    }
                }
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"note: could not read {dat}: {e.Message}");
        }

        return found;
    }

    /// <summary>"...\UE_5.8" -> 5.8; anything else -> 0.0, so it sorts last.</summary>
    private static Version EngineVersion(string dir)
    {
        string name = Path.GetFileName(dir.TrimEnd('\\', '/'));
        return name.StartsWith("UE_", StringComparison.OrdinalIgnoreCase) && Version.TryParse(name[3..], out var v) ? v : new Version(0, 0);
    }

    /// <summary>
    /// Returns <paramref name="given"/>, or looks for <paramref name="relative"/> next to the program (copied there at
    /// build time) and in each parent folder (finds the repository copy when run from the source tree).
    /// </summary>
    private static string? FindInTree(string? given, string relative)
    {
        if (given != null)
        {
            return File.Exists(given) ? Path.GetFullPath(given) : null;
        }

        // 8 levels is enough to climb from src/Fireplace.Unreal/bin/Release/net11.0/<rid>/ to the repository root.
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string candidate = Path.Combine(dir, relative);
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }

            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
        }

        return null;
    }

    /// <summary>
    /// The Unreal project is used in place in the repository when the program runs from the source tree, so the
    /// scene you tweak in the editor lives next to the code. Otherwise (a published copy of the program) the
    /// template that ships with the program is copied once to %LOCALAPPDATA%\FireplaceUE and used from there.
    /// </summary>
    private static string? FindOrCreateProject(string? given)
    {
        if (given != null)
        {
            if (!File.Exists(given))
            {
                Console.Error.WriteLine($"No Unreal project at {given}.");
                return null;
            }

            return Path.GetFullPath(given);
        }

        string relative = Path.Combine("unreal", "FireplaceUE", "FireplaceUE.uproject");
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string candidate = Path.Combine(dir, relative);
            // Skip the template copy in the program's own folder: bin\ is wiped by "dotnet clean", the scene must not be.
            if (File.Exists(candidate) && !candidate.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetFullPath(candidate);
            }

            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
        }

        string template = Path.Combine(AppContext.BaseDirectory, "unreal", "FireplaceUE");
        string target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FireplaceUE");
        string uproject = Path.Combine(target, "FireplaceUE.uproject");
        if (!File.Exists(uproject))
        {
            if (!Directory.Exists(template))
            {
                Console.Error.WriteLine("Could not find the Unreal project (pass --project PATH\\FireplaceUE.uproject).");
                return null;
            }

            foreach (string file in Directory.GetFiles(template, "*", SearchOption.AllDirectories))
            {
                string dest = Path.Combine(target, Path.GetRelativePath(template, file));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest);
            }

            Console.WriteLine($"Created the Unreal project in {target}");
        }

        return uproject;
    }
}

internal sealed class Opt
{
    public bool Help, SkipRender, KeepFrames, KeepScene, BuildOnly, NoFire;
    public double Seconds = 60, FadeSeconds = 3, WarmupSeconds = 4, Exposure = 5, FireScale = 1;
    public double[] FireOffset = [0, 0, 0];
    public int Width = 1920, Height = 1080, Spatial = 1, Temporal = 8, Seed = 7, Crf = 18;
    public float Volume = 0.9f;
    public string Out = "fireplace-unreal.mp4", Ffmpeg = "ffmpeg", Preset = "slow";
    public string? Unreal, Project, Script, WorkDir, WavPath, FireSystem;

    public static void PrintHelp() => Console.WriteLine("""
        FireplaceUnreal - render an Unreal Engine 5 fireplace (Niagara Fluids fire, Lumen) into a seamlessly looping MP4

          --seconds N         clip length (default 60)
          --out FILE.mp4      output file (default fireplace-unreal.mp4)
          --size WxH          video size (default 1920x1080)
          --temporal N        sub-frames per frame, blended for real motion blur: 1 fast, 8 good, 16+ silky (default 8)
          --spatial N         extra anti-aliasing samples per sub-frame (default 1)
          --exposure EV       fixed exposure in EV100: lower = brighter (default 5)
          --fade N            loop cross-fade in seconds (default 3)
          --warmup N          seconds the fire burns before the first frame (default 4)
          --fire-scale N      size of the Niagara fire (default 1)
          --fire-offset X,Y,Z move the fire, in cm: X away from the camera, Y right, Z up (default 0,0,0)
          --fire-system PATH  use another Niagara system, e.g. /Game/MyFire/NS_Fire.NS_Fire (default: Niagara Fluids fire template)
          --no-fire           leave the fire out, for a quick lighting preview
          --build-only        build and save the scene without rendering (then open it in the editor)
          --keep-scene        render the saved scene as it is, keeping your editor changes
          --seed N            light flicker pattern (default 7)
          --unreal PATH       UnrealEditor-Cmd.exe (default: UNREAL_EDITOR env var, PATH, or the newest Epic Games install)
          --project PATH      FireplaceUE.uproject (default: unreal/FireplaceUE in the repository)
          --script PATH       unreal/fireplace_unreal.py (default: found automatically)
          --ffmpeg PATH       ffmpeg executable (default: ffmpeg from PATH)
          --work DIR          keep frames, settings and the Unreal log here
          --skip-render       re-encode the frames already in --work (no Unreal run)
          --keep-frames       keep the temp folder
          --crf N             H.264 quality, lower = better and bigger (default 18)
          --preset NAME       x264 preset (default slow)
          --volume 0..1       sound level (default 0.9)
          --wav FILE.wav      also keep the sound as a WAV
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
                    o.Width = int.Parse(p[0], inv);
                    o.Height = int.Parse(p[1], inv);
                    break;
                case "--temporal":
                    o.Temporal = Math.Max(1, int.Parse(Next(), inv));
                    break;
                case "--spatial":
                    o.Spatial = Math.Max(1, int.Parse(Next(), inv));
                    break;
                case "--exposure":
                    o.Exposure = double.Parse(Next(), inv);
                    break;
                case "--fire-scale":
                    o.FireScale = double.Parse(Next(), inv);
                    break;
                case "--fire-offset":
                    var f = Next().Split(',');
                    if (f.Length != 3)
                    {
                        throw new ArgumentException("--fire-offset needs X,Y,Z");
                    }

                    o.FireOffset = [double.Parse(f[0], inv), double.Parse(f[1], inv), double.Parse(f[2], inv)];
                    break;
                case "--fire-system":
                    o.FireSystem = Next();
                    break;
                case "--no-fire":
                    o.NoFire = true;
                    break;
                case "--build-only":
                    o.BuildOnly = true;
                    break;
                case "--keep-scene":
                    o.KeepScene = true;
                    break;
                case "--seed":
                    o.Seed = int.Parse(Next(), inv);
                    break;
                case "--unreal":
                    o.Unreal = Next();
                    break;
                case "--project":
                    o.Project = Next();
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
                    o.Crf = int.Parse(Next(), inv);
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
