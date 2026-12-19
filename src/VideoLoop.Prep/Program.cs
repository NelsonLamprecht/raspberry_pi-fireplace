using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace VideoLoop.Prep;

/// <summary>
/// Prepares a video for the Raspberry Pi:
///
///   1. ffprobe reads the clip: length, frame rate, size, and whether it has sound.
///   2. ffmpeg makes it loop without a visible jump. The clip is "cross-dissolved" onto itself: its last F frames
///      are blended into its first F frames, and the result is the clip without those first F frames.
///      When the player jumps from the last frame back to the first, the picture continues smoothly.
///   3. The picture is scaled and cropped to 1920x1080 and encoded as H.264 High profile level 4.2, which the
///      Pi 4 can play (hardware-decoded when the player manages it, otherwise by its four CPU cores). The frame
///      rate is kept up to 60 fps at 1080p or smaller (up to 30 fps above that); see FrameRate.
///   4. Sound: the clip's own sound is looped the same way, or, if it is silent (or you ask for it), crackling
///      sound is synthesised and looped without a click.
/// </summary>
internal static class Program
{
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

        if (o.SoundPreview != null)
        {
            // Audio only, in seconds: handy for tuning how the crackle sounds without waiting for a video encode.
            LoopingAudio.Write(o.SoundPreview, o.PreviewSeconds, Math.Min(o.FadeSeconds, o.PreviewSeconds / 3), o.Volume);
            Console.WriteLine($"Wrote {Path.GetFullPath(o.SoundPreview)} ({o.PreviewSeconds:F0} s, loops seamlessly)");
            return 0;
        }

        if (o.Help || o.Input == null)
        {
            Opt.PrintHelp();
            return o.Help ? 0 : 2;
        }

        // ---------------------------------------------------------------- 1. look at the clip
        Probe probe;
        try
        {
            probe = Probe.Read(o);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }

        // Keep the source frame rate, capped at 60 fps for 1080p or smaller and 30 fps above that, unless the user
        // asked for a rate with --fps (see FrameRate for the reasoning). Every frame count below (the loop length,
        // the cross-fade, the keyframe interval and so the progress total) is derived from this one rate.
        (double fps, string fpsExpr) = FrameRate.Choose(probe.Fps, probe.FpsText, o.Width, o.Height, o.Fps);
        int n = (int)Math.Floor(probe.Duration * fps) - 2;   // frames we can rely on (-2: avoid a short last frame)
        int f = (int)Math.Round(o.FadeSeconds * fps);        // frames in the cross-dissolve
        if (f < 1 || n < f * 3)
        {
            Console.Error.WriteLine($"The clip is too short ({probe.Duration:F1} s) for a {o.FadeSeconds:F1} s cross-fade. Use a longer clip or a smaller --fade.");
            return 1;
        }

        int outFrames = n - f;                               // frames in the finished loop
        double outSeconds = outFrames / fps;
        string audioMode = o.AudioFile != null ? "file" : (o.Audio == "auto" ? (probe.HasAudio ? "keep" : "synth") : o.Audio);
        if (audioMode == "keep" && !probe.HasAudio)
        {
            Console.Error.WriteLine("The clip has no sound, so --audio keep is not possible; using synthesised crackle instead.");
            audioMode = "synth";
        }

        Console.WriteLine($"Clip: {probe.Width}x{probe.Height}, {probe.Fps:F2} fps, {probe.Duration:F1} s, sound: {(probe.HasAudio ? "yes" : "no")}");
        Console.WriteLine($"Making: {o.Width}x{o.Height}, {fps:F2} fps, {outSeconds:F1} s loop, sound: {audioMode}");

        string work = Path.Combine(Path.GetTempPath(), "videoloop-prep-" + Environment.ProcessId);
        Directory.CreateDirectory(work);
        try
        {
            // ------------------------------------------------------------ 2-3. picture
            // Frames 0..F-1 are the start (the "pre" part), F..N-F-1 the body, N-F..N-1 the end (the "tail").
            // Output = body, then the tail blended with the pre part. In the blend, ffmpeg's N is its own frame counter
            // (0, 1, 2 ...), so the weight of the start rises from 0 to just under 1 and the last frame leads into frame F.
            string video =
                $"[0:v]fps={fpsExpr},scale={o.Width}:{o.Height}:force_original_aspect_ratio=increase:flags=lanczos,crop={o.Width}:{o.Height},setsar=1,format=gbrp,split=3[a][b][c];" +
                $"[a]trim=start_frame={f}:end_frame={n - f},setpts=PTS-STARTPTS[head];" +
                $"[b]trim=start_frame={n - f}:end_frame={n},setpts=PTS-STARTPTS[tail];" +
                $"[c]trim=start_frame=0:end_frame={f},setpts=PTS-STARTPTS[pre];" +
                $"[tail][pre]blend=all_expr='A*(1-N/{f})+B*(N/{f})'[mix];" +
                $"[head][mix]concat=n=2:v=1:a=0,format=yuv420p[v]";

            var filters = new List<string> { video };
            var inputs = new List<string> { "-i", o.Input };
            string audioMap = "";

            if (audioMode == "keep")
            {
                // The clip's own sound, looped the same way (see AudioLoopFilter).
                filters.Add(AudioLoopFilter("[0:a]", f / fps, (n - f) / fps, n / fps, "1"));
                audioMap = "[aout]";
            }
            else if (audioMode == "file")
            {
                // A real recording supplied by the user. It must be long enough to cut the loop out of it:
                // the finished loop length plus the cross-fade.
                double need = outSeconds + (f / fps);
                double have = Probe.AudioDuration(o, o.AudioFile!);
                if (have < need)
                {
                    Console.Error.WriteLine($"The sound file is {have:F1} s long but {need:F1} s are needed (the loop length plus the cross-fade). Use a longer recording or a shorter clip.");
                    return 1;
                }

                inputs.Add("-i");
                inputs.Add(o.AudioFile!);
                filters.Add(AudioLoopFilter("[1:a]", f / fps, outSeconds, need, Num(o.Volume)));
                audioMap = "[aout]";
            }
            else if (audioMode == "synth")
            {
                string wav = Path.Combine(work, "crackle.wav");
                Console.WriteLine("Synthesising looping crackle sound...");
                LoopingAudio.Write(wav, outSeconds, Math.Min(o.FadeSeconds, outSeconds / 3), o.Volume);
                inputs.Add("-i");
                inputs.Add(wav);
                audioMap = "1:a";
            }

            // "-progress pipe:1" makes ffmpeg write a machine-readable progress report (key=value lines) to its
            // stdout (pipe:1 = file descriptor 1), which FfmpegProgress turns into the progress line. "-nostats"
            // turns off the human-readable status line ffmpeg would otherwise keep rewriting on stderr; it is not
            // needed any more, and stderr then holds only real errors (thanks to "-loglevel error") for the
            // failure message below.
            var args2 = new List<string> { "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1", "-y" };
            args2.AddRange(inputs);
            args2.Add("-filter_complex");
            args2.Add(string.Join(";", filters));
            args2.AddRange(new[] { "-map", "[v]" });
            if (audioMap.Length > 0)
            {
                args2.AddRange(new[] { "-map", audioMap, "-c:a", "aac", "-b:a", "192k", "-ar", "48000", "-ac", "2" });
            }
            else
            {
                args2.Add("-an");
            }

            // H.264 High profile, level 4.2, 4:2:0, and a keyframe every 2 seconds. "faststart" puts the index at the
            // front so playback begins at once.
            //
            // Level 4.2 is the H.264 level that covers 1920x1080 at 60 fps: it allows 522,240 macroblocks (16x16
            // pixel blocks) per second, and 1080p60 needs 8,160 x 60 = 489,600. Level 4.1 (used before) stops at
            // 245,760, which is only 1080p30. Level 4.2 is also the highest level the Pi 4's H.264 hardware decoder
            // is rated for, and its frame-size and bitrate limits are the same as 4.1's, so 30 fps output stays
            // just as playable. Level 4.2 allows up to 62.5 Mbit/s for High profile; the default --maxrate of
            // 10 Mbit/s (with a 20 Mbit buffer) is far below that, so nothing else has to change for 60 fps to stay
            // decodable. At the same CRF, doubling the frame rate costs much less than twice the bits, because
            // neighbouring frames are more alike; raise --maxrate (for example 16M) if fast flames look blocky.
            args2.AddRange(new[]
            {
                "-c:v", "libx264", "-profile:v", "high", "-level", "4.2", "-preset", o.Preset, "-crf", o.Crf.ToString(CultureInfo.InvariantCulture),
                "-maxrate", o.MaxRate, "-bufsize", "20M", "-g", ((int)Math.Round(fps * 2)).ToString(CultureInfo.InvariantCulture),
                "-movflags", "+faststart", "-shortest", o.Out,
            });

            Console.WriteLine("Encoding (this can take a few minutes)...");

            // Everything is encoded in a single ffmpeg run (picture and sound together), so there is one
            // progress line. 100 % is the length of the finished loop, because ffmpeg reports output time.
            var progress = new FfmpegProgress(outSeconds);
            var display = new EncodeProgressDisplay(progress, Console.Out, interactive: !Console.IsOutputRedirected);
            bool encoded = Run(o.Ffmpeg, args2, out string err, line =>
            {
                if (progress.Feed(line))
                {
                    display.Update();
                }
            });
            display.Finish(encoded);
            if (!encoded)
            {
                Console.Error.WriteLine("ffmpeg failed:\n" + err);
                return 1;
            }

            long size = new FileInfo(o.Out).Length;
            Console.WriteLine($"Done: {Path.GetFullPath(o.Out)}  ({size / 1048576.0:F0} MB, {outSeconds:F1} s, loops seamlessly)");
            return 0;
        }
        finally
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

    private static string Num(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>
    /// ffmpeg filter pieces that turn a piece of sound into a seamless loop of <paramref name="tnf"/> seconds.
    /// The input must be at least <paramref name="tn"/> seconds long. Three parts are cut from it:
    ///   head = [tf, tnf)       played as it is
    ///   tail = [tnf, tn)       fades OUT while
    ///   pre  = [0, tf)         fades IN, over the same tf seconds
    /// and the output is head followed by that mix. At the loop point the sound continues from where the
    /// recording was just before its first second, so there is no click. afade with curve "qsin" (a quarter sine)
    /// on both parts gives an equal-power cross-fade: the two gains are sin and cos, so the loudness stays steady.
    /// </summary>
    private static string AudioLoopFilter(string input, double tf, double tnf, double tn, string gain)
    {
        return
            $"{input}aresample=48000,volume={gain},asplit=3[x][y][z];" +
            $"[x]atrim=start={Num(tf)}:end={Num(tnf)},asetpts=PTS-STARTPTS[ahead];" +
            $"[y]atrim=start={Num(tnf)}:end={Num(tn)},asetpts=PTS-STARTPTS,afade=t=out:st=0:d={Num(tf)}:curve=qsin[atail];" +
            $"[z]atrim=start=0:end={Num(tf)},asetpts=PTS-STARTPTS,afade=t=in:st=0:d={Num(tf)}:curve=qsin[apre];" +
            "[atail][apre]amix=inputs=2:normalize=0:duration=longest[amixed];" +
            "[ahead][amixed]concat=n=2:v=0:a=1[aout]";
    }

    /// <summary>
    /// Run a program, wait for it and collect what it printed on stderr. Returns true if it exited with code 0.
    /// If <paramref name="onStdoutLine"/> is given, the program's stdout is read line by line while it runs and
    /// every line is passed to it (used for ffmpeg's "-progress pipe:1" report); otherwise stdout is left alone.
    /// </summary>
    internal static bool Run(string exe, IEnumerable<string> args, out string stderr, Action<string>? onStdoutLine = null)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = onStdoutLine != null };
        foreach (string a in args)
        {
            psi.ArgumentList.Add(a);
        }

        try
        {
            using var p = Process.Start(psi)!;

            // stderr is drained in the background while stdout is read here. Both are pipes with a small buffer
            // (a few KB to 64 KB depending on the OS); if one of them were left unread while the other is being
            // waited on, ffmpeg would block on a full pipe and the two programs would wait for each other forever.
            Task<string> stderrTask = p.StandardError.ReadToEndAsync();
            if (onStdoutLine != null)
            {
                string? line;
                while ((line = p.StandardOutput.ReadLine()) != null)
                {
                    onStdoutLine(line);
                }
            }

            p.WaitForExit();
            stderr = stderrTask.Result;
            return p.ExitCode == 0;
        }
        catch (Exception e)
        {
            stderr = $"Could not start '{exe}': {e.Message}\nInstall ffmpeg (https://ffmpeg.org/download.html) so that both ffmpeg and ffprobe are on PATH, or pass --ffmpeg / --ffprobe.";
            return false;
        }
    }
}

/// <summary>What ffprobe says about the input clip.</summary>
internal sealed class Probe
{
    public double Duration;
    public double Fps;
    public string FpsText = "30";
    public int Width, Height;
    public bool HasAudio;

    /// <summary>Length in seconds of any sound (or video) file, from ffprobe.</summary>
    public static double AudioDuration(Opt o, string path)
    {
        var psi = new ProcessStartInfo(o.Ffprobe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=nw=1:nk=1", path })
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        var stderrTask = p.StandardError.ReadToEndAsync();
        string text = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        if (p.ExitCode != 0 || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
        {
            throw new InvalidOperationException($"ffprobe could not read the sound file '{path}':\n{stderrTask.Result}");
        }

        return seconds;
    }

    public static Probe Read(Opt o)
    {
        var psi = new ProcessStartInfo(o.Ffprobe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in new[] { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", o.Input! })
        {
            psi.ArgumentList.Add(a);
        }

        string json, err;
        try
        {
            using var p = Process.Start(psi)!;
            var stderrTask = p.StandardError.ReadToEndAsync();
            json = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            err = stderrTask.Result;
            if (p.ExitCode != 0)
            {
                throw new InvalidOperationException($"ffprobe could not read '{o.Input}':\n{err}");
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException($"Could not start '{o.Ffprobe}'. Install ffmpeg (https://ffmpeg.org/download.html) so that ffprobe is on PATH, or pass --ffprobe.");
        }

        using var doc = JsonDocument.Parse(json);
        var probe = new Probe();
        bool haveVideo = false;
        foreach (var s in doc.RootElement.GetProperty("streams").EnumerateArray())
        {
            string type = s.GetProperty("codec_type").GetString() ?? "";
            if (type == "audio")
            {
                probe.HasAudio = true;
            }
            else if (type == "video" && !haveVideo)
            {
                haveVideo = true;
                probe.Width = s.GetProperty("width").GetInt32();
                probe.Height = s.GetProperty("height").GetInt32();
                // avg_frame_rate is a fraction such as "30000/1001"; r_frame_rate is the fallback.
                string rate = s.TryGetProperty("avg_frame_rate", out var avg) && avg.GetString() is { } a && a != "0/0"
                    ? a
                    : s.GetProperty("r_frame_rate").GetString() ?? "30/1";
                var parts = rate.Split('/');
                double num = double.Parse(parts[0], CultureInfo.InvariantCulture);
                double den = parts.Length > 1 ? double.Parse(parts[1], CultureInfo.InvariantCulture) : 1;
                probe.Fps = num / den;
                probe.FpsText = rate;
            }
        }

        if (!haveVideo)
        {
            throw new InvalidOperationException("The input has no video stream.");
        }

        probe.Duration = double.Parse(doc.RootElement.GetProperty("format").GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);
        return probe;
    }
}

internal sealed class Opt
{
    public bool Help;
    public string? Input;
    public string Out = "loop.mp4", Ffmpeg = "ffmpeg", Ffprobe = "ffprobe", Preset = "slow", Audio = "auto", MaxRate = "10M";
    public int Width = 1920, Height = 1080, Crf = 18;
    public double FadeSeconds = 2;
    public double? Fps;
    public float Volume = 0.8f;
    public string? SoundPreview, AudioFile;
    public double PreviewSeconds = 20;

    public static void PrintHelp() => Console.WriteLine("""
        VideoLoopPrep - turn a video into a seamless, Pi-friendly 1080p H.264 loop with crackling sound

          --input FILE|URL     the clip to prepare (required). A file you downloaded, or a direct video URL
          --out FILE.mp4       result (default loop.mp4)
          --fade N             seconds of cross-dissolve at the loop point (default 2)
          --audio MODE         auto (default): keep the clip's sound if it has any, otherwise synthesise crackle
                               keep: use the clip's own sound   synth: synthesised crackle   none: silent
          --audio-file FILE    use a real fire recording (WAV, MP3, FLAC ...) instead; it must be at least as long as the loop
                               plus the fade. Overrides --audio
          --volume 0..1        level of the synthesised crackle, or of --audio-file (default 0.8)
          --sound-preview F.wav  only write the synthesised crackle as a WAV file (20 s, or --preview-seconds N), to listen to it
          --size WxH           output size (default 1920x1080; the picture is scaled and cropped to fill it)
          --fps N              output frame rate. Default: the clip's own rate, at most 60 fps for 1080p or smaller
                               (portrait 1080x1920 too) and at most 30 fps for bigger sizes
          --crf N              H.264 quality, lower = better and bigger (default 18)
          --maxrate RATE       peak bitrate (default 10M)
          --preset NAME        x264 preset: veryfast ... slow ... veryslow (default slow)
          --ffmpeg PATH        ffmpeg executable (default: from PATH)
          --ffprobe PATH       ffprobe executable (default: from PATH)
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
                case "--input":
                case "-i":
                    o.Input = Next();
                    break;
                case "--out":
                    o.Out = Next();
                    break;
                case "--fade":
                    o.FadeSeconds = double.Parse(Next(), inv);
                    break;
                case "--audio":
                    o.Audio = Next().ToLowerInvariant();
                    if (o.Audio is not ("auto" or "keep" or "synth" or "none"))
                    {
                        throw new ArgumentException("--audio must be auto, keep, synth or none.");
                    }

                    break;
                case "--audio-file":
                    o.AudioFile = Next();
                    break;
                case "--sound-preview":
                    o.SoundPreview = Next();
                    break;
                case "--preview-seconds":
                    o.PreviewSeconds = double.Parse(Next(), inv);
                    break;
                case "--volume":
                    o.Volume = Math.Clamp(float.Parse(Next(), inv), 0f, 1f);
                    break;
                case "--size":
                    var p = Next().ToLowerInvariant().Split('x');
                    o.Width = int.Parse(p[0], inv);
                    o.Height = int.Parse(p[1], inv);
                    break;
                case "--fps":
                    o.Fps = double.Parse(Next(), inv);
                    if (o.Fps <= 0)
                    {
                        throw new ArgumentException("--fps must be a positive number, such as 30 or 60.");
                    }

                    break;
                case "--crf":
                    o.Crf = int.Parse(Next(), inv);
                    break;
                case "--maxrate":
                    o.MaxRate = Next();
                    break;
                case "--preset":
                    o.Preset = Next();
                    break;
                case "--ffmpeg":
                    o.Ffmpeg = Next();
                    break;
                case "--ffprobe":
                    o.Ffprobe = Next();
                    break;
                default:
                    // a bare argument is taken as the input file, so "VideoLoopPrep clip.mp4" works
                    if (!s.StartsWith('-') && o.Input == null)
                    {
                        o.Input = s;
                        break;
                    }

                    throw new ArgumentException($"Unknown option {s} (try --help)");
            }
        }

        return o;
    }
}
