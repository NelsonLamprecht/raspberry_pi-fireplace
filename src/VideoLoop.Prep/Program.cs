using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace VideoLoop.Prep;

/// <summary>
/// Prepares a video for the Raspberry Pi:
///
///   1. ffprobe reads the clip: length, frame rate, size, codec, video bitrate, and whether it has sound. With
///      --start and --length only part of the clip is used (see ClipSpan), and ffmpeg reads only that part.
///   2. ffmpeg makes it loop without a visible jump. The clip is "cross-dissolved" onto itself: its last F frames
///      are blended into its first F frames, and the result is the clip without those first F frames.
///      When the player jumps from the last frame back to the first, the picture continues smoothly.
///   3. The picture is scaled and cropped to 1920x1080 and encoded as H.264 High profile level 4.2 (the default),
///      which the Pi 4 can play (hardware-decoded when the player manages it, otherwise by its four CPU cores), or
///      with --codec hevc as HEVC Main profile level 4.1, which both the Pi 4 and the Pi 5 decode in hardware and
///      which gives a smaller file at the same quality. The frame rate is kept up to 60 fps at 1080p or smaller (up
///      to 30 fps above that); see FrameRate. The peak bitrate follows the source's own bitrate, at most 10 Mbit/s,
///      so the result is not bigger than the clip it came from; see Bitrate.
///   4. Sound: the clip's own sound, if it has any, is looped with the same cross-fade so the loop point has no
///      click. A silent clip stays silent, and --audio none drops the sound on purpose.
/// </summary>
internal static class Program
{
    /// <summary>
    /// AAC at 192 kbit/s for the stereo sound: well above the point (about 128 kbit/s for stereo AAC) where most
    /// listeners stop hearing a difference, and still tiny next to the video's several Mbit/s.
    /// </summary>
    internal const string AudioBitrate = "192k";

    /// <summary>
    /// 48 kHz sample rate: what HDMI audio and TVs run at natively, so the Pi sends it without resampling. The audio
    /// loop filter (AudioLoopFilter) resamples to the same rate first, so the cross-fade is cut at exact samples.
    /// </summary>
    internal const int AudioSampleRate = 48000;

    /// <summary>
    /// Containers in the MP4 family, the only ones the "-movflags +faststart" muxer option applies to (it moves
    /// the index, the "moov" atom, to the front so playback can start before the whole file is read). Matroska
    /// (.mkv, the default) keeps its index in a different way and ignores the option.
    /// </summary>
    internal static readonly string[] Mp4FamilyExtensions = [".mp4", ".m4v", ".mov"];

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
        int f = (int)Math.Round(o.FadeSeconds * fps);        // frames in the cross-dissolve

        // The part of the source to use (--start, --length; see ClipSpan for the maths). n is the number of frames
        // the loop is made from: the whole rest of the clip after --start (less 2 spare frames, to avoid a short
        // last frame), or with --length exactly the loop length plus the f frames the cross-fade uses up.
        ClipSpan span;
        try
        {
            span = ClipSpan.Choose(probe.Duration, o.StartSeconds, o.LengthSeconds, fps, f);
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }

        int n = span.Frames;
        double spanSeconds = n / (double)fps;                 // seconds of source the loop is made from
        if (f < 1 || n < f * 3)
        {
            Console.Error.WriteLine($"The clip is too short ({spanSeconds:F1} s used) for a {o.FadeSeconds:F1} s cross-fade. Use a longer clip, an earlier --start or a smaller --fade.");
            return 1;
        }

        int outFrames = n - f;                               // frames in the finished loop
        double outSeconds = outFrames / fps;

        // The only sound the tool ever writes is the clip's own. It is kept ("keep") when the clip has a sound track
        // and the user did not ask for --audio none; otherwise the output has no sound track at all ("none"). A clip
        // without sound is not an error: it simply produces a silent loop.
        string audioMode = o.Audio == "keep" && probe.HasAudio ? "keep" : "none";

        // Peak bitrate: the user's --maxrate, or the clip's own video bitrate (scaled down for a smaller output),
        // between 1 and 10 Mbit/s (see Bitrate for the reasoning).
        (long peak, string peakReason) = Bitrate.Choose(
            probe.VideoBitrate, probe.Width, probe.Height, probe.Fps, o.Width, o.Height, fps, o.MaxRateGiven ? o.MaxRate : null);
        string sourceRate = probe.VideoBitrate is long vb ? ", " + Bitrate.ToDisplay(vb) : "";
        string outCodec = o.Codec == "hevc" ? "HEVC" : "H.264";

        Console.WriteLine($"Clip: {probe.Width}x{probe.Height}, {probe.Fps:F2} fps, {probe.Duration:F1} s, {probe.VideoCodec}{sourceRate}, sound: {(probe.HasAudio ? "yes" : "no")}");
        bool withHours = ClipSpan.HasHours(span.Start, probe.Duration);
        Console.WriteLine($"Using: {TimeText.Format(span.Start, withHours)} to {TimeText.Format(span.Start + spanSeconds, withHours)} of {TimeText.Format(probe.Duration, withHours)}");
        if (span.Shortened)
        {
            // --length asked for more than there is: the loop needs the length plus the cross-fade, and the clip
            // (after --start) has less. The whole rest is used instead, so the loop is shorter than asked.
            Console.Error.WriteLine(
                $"Warning: a {o.LengthSeconds:F1} s loop needs {o.LengthSeconds + o.FadeSeconds:F1} s of clip (the loop plus the {o.FadeSeconds:F1} s cross-fade), " +
                $"but only {probe.Duration - span.Start:F1} s are left after --start. Using all of it: the loop will be {outSeconds:F1} s.");
        }

        Console.WriteLine($"Making: {o.Width}x{o.Height}, {fps:F2} fps, {outSeconds:F1} s loop, {outCodec} CRF {o.EffectiveCrf}, sound: {audioMode}");
        string peakHint = peakReason == "from --maxrate" ? "" : "; --maxrate to change";
        Console.WriteLine($"Peak bitrate: {Bitrate.ToDisplay(peak)} ({peakReason}{peakHint})");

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
        // --start and --length become INPUT options (placed before -i), so ffmpeg seeks straight to the start (a fast
        // seek to the keyframe before it, then it decodes and drops the few frames up to the exact time) and stops
        // reading after the span, instead of decoding a long clip from the beginning. The timestamps of what is read
        // then start at 0, so the trim and atrim filters below count from --start without any change.
        var inputs = new List<string>();
        if (span.Start > 0)
        {
            inputs.AddRange(new[] { "-ss", Num(span.Start) });
        }

        if (span.ReadSeconds is double readSeconds)
        {
            inputs.AddRange(new[] { "-t", Num(readSeconds) });
        }

        inputs.AddRange(new[] { "-i", o.Input });
        string audioMap = "";

        if (audioMode == "keep")
        {
            // The clip's own sound, looped the same way (see AudioLoopFilter).
            filters.Add(AudioLoopFilter("[0:a]", f / fps, (n - f) / fps, n / fps));
            audioMap = "[aout]";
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
            // "-ac 2": stereo, which every TV takes over HDMI. See AudioBitrate and AudioSampleRate for the numbers.
            args2.AddRange(new[]
            {
                "-map", audioMap, "-c:a", "aac", "-b:a", AudioBitrate,
                "-ar", AudioSampleRate.ToString(CultureInfo.InvariantCulture), "-ac", "2",
            });
        }
        else
        {
            args2.Add("-an");
        }

        // Codec-specific settings. Both use 4:2:0 (yuv420p, the only chroma format the Pi's decoders take) and the
        // same preset; the shared rate and keyframe settings follow below.
        if (o.Codec == "hevc")
        {
            // HEVC (H.265) Main profile, level 4.1. Level 4.1 covers 1920x1080 at 60 fps (it allows 133,693,440
            // luma samples per second; 1080p60 needs 124,416,000) and up to 20 Mbit/s in the Main tier, twice the
            // highest automatic peak. The Pi 4's and Pi 5's HEVC hardware decoders handle up to level 5.1 (4K60),
            // so 1080p is well inside what they can do.
            //
            // "-tag:v hvc1" stores the codec in the MP4 as "hvc1" instead of ffmpeg's default "hev1"; Apple players
            // and some TVs and browsers only recognise HEVC in MP4 with that tag, and mpv plays both. ffmpeg maps
            // -maxrate and -bufsize onto x265's VBV (vbv-maxrate / vbv-bufsize), so the peak cap works as for
            // H.264. "log-level=error" keeps x265's own banner and statistics off stderr, so stderr holds only real
            // errors, as with "-loglevel error" above.
            args2.AddRange(new[]
            {
                "-c:v", "libx265", "-tag:v", "hvc1", "-profile:v", "main", "-level", "4.1", "-pix_fmt", "yuv420p",
                "-x265-params", "log-level=error",
            });
        }
        else
        {
            // H.264 High profile, level 4.2.
            //
            // Level 4.2 is the H.264 level that covers 1920x1080 at 60 fps: it allows 522,240 macroblocks (16x16
            // pixel blocks) per second, and 1080p60 needs 8,160 x 60 = 489,600. Level 4.1 (used before) stops at
            // 245,760, which is only 1080p30. Level 4.2 is also the highest level the Pi 4's H.264 hardware decoder
            // is rated for, and its frame-size and bitrate limits are the same as 4.1's, so 30 fps output stays
            // just as playable. Level 4.2 allows up to 62.5 Mbit/s for High profile; the highest automatic peak of
            // 10 Mbit/s is far below that, so nothing else has to change for 60 fps to stay decodable. At the same
            // CRF, doubling the frame rate costs much less than twice the bits, because neighbouring frames are
            // more alike; raise --maxrate (for example 16M) if fast flames look blocky.
            args2.AddRange(new[]
            {
                "-c:v", "libx264", "-profile:v", "high", "-level", "4.2",
            });
        }

        // Shared settings: quality (CRF), peak bitrate and a keyframe every 2 seconds.
        //
        // -bufsize is the size of the decoder's buffer (the VBV) that the peak is measured against. Twice the peak
        // means the buffer holds about two seconds' worth of data at the peak rate: short bursts, such as the
        // cross-dissolve at the loop point or a keyframe, may briefly go above the peak, while the average over any
        // couple of seconds stays at or below it. A smaller buffer would force the encoder to starve those frames;
        // a much bigger one would make the peak almost meaningless.
        args2.AddRange(new[]
        {
            "-preset", o.Preset, "-crf", o.EffectiveCrf.ToString(CultureInfo.InvariantCulture),
            "-maxrate", Bitrate.ToFfmpeg(peak), "-bufsize", Bitrate.ToFfmpeg(peak * 2),
            "-g", ((int)Math.Round(fps * 2)).ToString(CultureInfo.InvariantCulture),
        });

        // Repeatable output: the same source and options give the same bytes on another run (with the same ffmpeg
        // build). "bitexact" stops ffmpeg writing its own version string into the file and the streams (the
        // "encoder" tags), which would otherwise change the file whenever ffmpeg is updated, and makes the encoders
        // avoid non-deterministic shortcuts. -fflags applies to the container, -flags:v and -flags:a to the video and
        // sound encoders; the latter only when there is a sound track for it to apply to.
        args2.AddRange(new[] { "-fflags", "+bitexact", "-flags:v", "+bitexact" });
        if (audioMap.Length > 0)
        {
            args2.AddRange(new[] { "-flags:a", "+bitexact" });
        }

        // "faststart" moves the MP4 index to the front so playback begins at once; only MP4-family files have one
        // to move (see Mp4FamilyExtensions), so it is only asked for there.
        if (UsesFaststart(o.Out))
        {
            args2.AddRange(new[] { "-movflags", "+faststart" });
        }

        args2.AddRange(new[] { "-shortest", o.Out });

        // ffmpeg does not create folders: with "--out out/loop.mkv" on a fresh clone (out/ is not in git) it would
        // fail with "No such file or directory" after the probe, so the output's folder is made here first. ffmpeg
        // writes only this one file (for an MP4 with +faststart it rewrites that same file in a second pass), so no
        // other folder is needed.
        try
        {
            EnsureOutputFolder(o.Out);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Could not create the folder for '{o.Out}': {e.Message}");
            return 1;
        }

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

        // The record of how this file was made, next to it as <out>.json (see PrepRecord). The video is already
        // finished, so a failure here is only a warning.
        try
        {
            var chosen = new PrepRecord.Chosen(fps, fpsExpr, o.EffectiveCrf, peak, peakReason, audioMode, span.Start, outSeconds, outFrames, f);
            string recordPath = PrepRecord.Write(o, chosen, args2, PrepRecord.FfmpegVersion(o.Ffmpeg));
            Console.WriteLine($"Record: {Path.GetFullPath(recordPath)}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Warning: the video is fine, but its record ({o.Out}.json) could not be written: {e.Message}");
        }

        return 0;
    }

    /// <summary>True when <paramref name="outPath"/> is an MP4-family file, for which "+faststart" is used.</summary>
    internal static bool UsesFaststart(string outPath)
    {
        return Mp4FamilyExtensions.Contains(Path.GetExtension(outPath), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Create the folder that <paramref name="outPath"/> goes into, if it does not exist yet. Returns the full path
    /// of that folder, or null when there is none to make (a bare file name in the current folder, or a drive root).
    /// </summary>
    internal static string? EnsureOutputFolder(string outPath)
    {
        string? folder = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (string.IsNullOrEmpty(folder))
        {
            return null;
        }

        Directory.CreateDirectory(folder);
        return folder;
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
    private static string AudioLoopFilter(string input, double tf, double tnf, double tn)
    {
        return
            $"{input}aresample={AudioSampleRate},asplit=3[x][y][z];" +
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

    /// <summary>The source's video codec as ffprobe names it, such as "h264", "hevc" or "vp9".</summary>
    public string VideoCodec = "unknown";

    /// <summary>
    /// The source's video bitrate in bits/s, or null if ffprobe cannot tell. Used to keep the output from getting
    /// more bits than the source had (see Bitrate).
    /// </summary>
    public long? VideoBitrate;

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

        // Sum of the audio streams' bitrates, for the fallback below. It stays "known" only while every audio stream
        // reports its rate; one stream without a rate makes the sum useless.
        long audioBitrate = 0;
        bool audioBitrateKnown = true;
        foreach (var s in doc.RootElement.GetProperty("streams").EnumerateArray())
        {
            string type = s.GetProperty("codec_type").GetString() ?? "";
            if (type == "audio")
            {
                probe.HasAudio = true;
                if (ReadBitrate(s) is long rateOfAudio)
                {
                    audioBitrate += rateOfAudio;
                }
                else
                {
                    audioBitrateKnown = false;
                }
            }
            else if (type == "video" && !haveVideo)
            {
                haveVideo = true;
                probe.VideoCodec = s.TryGetProperty("codec_name", out var codec) && codec.GetString() is { Length: > 0 } c ? c : "unknown";

                // MP4 and MOV files store the video stream's bitrate; MKV and WebM usually do not (see the fallback).
                probe.VideoBitrate = ReadBitrate(s);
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

        JsonElement format = doc.RootElement.GetProperty("format");
        probe.Duration = double.Parse(format.GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);

        // Fallback when the video stream has no bitrate of its own: the whole file's bitrate minus the sound. The
        // container overhead (a fraction of a percent for MP4/MKV) is counted as video, which does not matter here.
        if (probe.VideoBitrate == null && audioBitrateKnown && ReadBitrate(format) is long total && total > audioBitrate)
        {
            probe.VideoBitrate = total - audioBitrate;
        }

        return probe;
    }

    /// <summary>
    /// ffprobe's "bit_rate" of a stream or of the format, in bits/s, or null if it is missing or not a number.
    /// ffprobe writes it as a JSON string, such as "3000000".
    /// </summary>
    private static long? ReadBitrate(JsonElement e)
    {
        if (e.TryGetProperty("bit_rate", out var rate) && rate.ValueKind == JsonValueKind.String
            && long.TryParse(rate.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long bps) && bps > 0)
        {
            return bps;
        }

        return null;
    }
}

internal sealed class Opt
{
    public bool Help;
    public string? Input;
    public string Out = "video.mkv", Ffmpeg = "ffmpeg", Ffprobe = "ffprobe", Preset = "slow", Audio = "keep", Codec = "h264";
    public int Width = 1920, Height = 1080;
    public double FadeSeconds = 2;
    public double? Fps;

    /// <summary>
    /// The user's <c>--length</c>: seconds the finished loop should last, or null to use the whole clip (after
    /// <see cref="StartSeconds"/>). The tool reads this plus <see cref="FadeSeconds"/> of the clip (see ClipSpan).
    /// </summary>
    public double? LengthSeconds;

    /// <summary>The user's <c>--start</c>: seconds to skip at the start of the clip (default 0).</summary>
    public double StartSeconds;

    /// <summary>The user's <c>--crf</c>, or null to use the codec's default (see <see cref="EffectiveCrf"/>).</summary>
    public int? Crf;

    /// <summary>
    /// The peak bitrate in bits/s from <c>--maxrate</c>. Only meaningful when <see cref="MaxRateGiven"/> is true;
    /// otherwise the peak is chosen from the source (see Bitrate).
    /// </summary>
    public long MaxRate = Bitrate.DefaultPeak;

    /// <summary>True if the user passed <c>--maxrate</c>, so it is used as it is instead of the automatic peak.</summary>
    public bool MaxRateGiven;

    /// <summary>
    /// Default CRF for H.264 (libx264): 18, visually close to the source for most material.
    /// </summary>
    public const int DefaultCrfH264 = 18;

    /// <summary>
    /// Default CRF for HEVC (libx265): 22. x265's CRF numbers run about 4 to 6 higher than x264's for the same look
    /// (x265 CRF 28 is commonly compared to x264 CRF 23), so 22 is roughly what 18 is for H.264, at a noticeably
    /// smaller file.
    /// </summary>
    public const int DefaultCrfHevc = 22;

    /// <summary>The CRF to encode with: the user's <c>--crf</c>, or the default for the chosen codec.</summary>
    public int EffectiveCrf => Crf ?? (Codec == "hevc" ? DefaultCrfHevc : DefaultCrfH264);

    public static void PrintHelp() => Console.WriteLine("""
        VideoLoopPrep - turn a video into a seamless, Pi-friendly 1080p H.264 or HEVC loop

          --input FILE|URL     the clip to prepare (required). A file you downloaded, or a direct video URL
          --out FILE.mkv       result (default video.mkv). A record of how it was made goes next to it as FILE.mkv.json
          --fade N             seconds of cross-dissolve at the loop point (default 2)
          --length TIME        length of the finished loop, such as 600, 90.5, 10m, 1m30s, 1h, 10:00 or 1:00:00.
                               Reads TIME plus the --fade seconds of the clip. Default: the whole clip
          --start TIME         where in the clip to begin, in the same forms (default 0, the beginning)
          --audio MODE         keep (default): keep the clip's own sound, looped with the same cross-fade
                               (a clip without sound gives a silent loop)   none: drop the sound
          --size WxH           output size, two even numbers (default 1920x1080; the picture is scaled and cropped to fill it)
          --fps N              output frame rate. Default: the clip's own rate, at most 60 fps for 1080p or smaller
                               (portrait 1080x1920 too) and at most 30 fps for bigger sizes
          --codec NAME         h264 (default): plays everywhere   hevc: H.265, a smaller file at the same quality
                               (hardware-decoded on the Pi 4 and Pi 5; slower to encode)
          --crf N              quality, lower = better and bigger (default 18 for h264, 22 for hevc)
          --maxrate RATE       peak bitrate, such as 8M or 8000k. Default: the clip's own bitrate (scaled down
                               when the output is smaller), at most 10M and at least 1M
          --preset NAME        encoder preset: veryfast ... slow ... veryslow (default slow)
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
                case "--length":
                    o.LengthSeconds = ParseTime(s, Next());
                    if (o.LengthSeconds <= 0)
                    {
                        throw new ArgumentException("--length must be more than 0, such as 10m or 600.");
                    }

                    break;
                case "--start":
                    o.StartSeconds = ParseTime(s, Next());
                    break;
                case "--audio":
                    o.Audio = Next().ToLowerInvariant();
                    // Only two modes remain: keep the clip's own sound, or drop it. "auto" is still accepted as
                    // an alias of "keep" so older command lines keep working (it used to mean "keep if present").
                    if (o.Audio == "auto")
                    {
                        o.Audio = "keep";
                    }

                    if (o.Audio is not ("keep" or "none"))
                    {
                        throw new ArgumentException("--audio must be keep or none.");
                    }

                    break;
                case "--size":
                    (o.Width, o.Height) = ParseSize(Next());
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
                    o.MaxRate = Bitrate.Parse(Next());
                    o.MaxRateGiven = true;
                    break;
                case "--codec":
                    o.Codec = Next().ToLowerInvariant();
                    // "h265" and "x265"/"x264" are accepted as aliases, since people use the names interchangeably.
                    o.Codec = o.Codec switch
                    {
                        "h265" or "x265" => "hevc",
                        "x264" or "avc" => "h264",
                        _ => o.Codec,
                    };

                    if (o.Codec is not ("h264" or "hevc"))
                    {
                        throw new ArgumentException("--codec must be h264 or hevc.");
                    }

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

    /// <summary>
    /// Reads "--size WIDTHxHEIGHT", such as 1920x1080 or 1080x1920. Both numbers must be positive and even: the
    /// output is 4:2:0 (yuv420p), which stores colour at half the width and half the height, so the encoders
    /// refuse odd sizes, and saying so here is clearer than ffmpeg's error after the probe.
    /// </summary>
    internal static (int Width, int Height) ParseSize(string text)
    {
        const string Example = "--size must be WIDTHxHEIGHT with two even numbers, such as 1920x1080";
        var parts = text.Trim().ToLowerInvariant().Split('x');
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int width)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int height))
        {
            throw new ArgumentException($"{Example} (got '{text}').");
        }

        if (width <= 0 || height <= 0 || width % 2 != 0 || height % 2 != 0)
        {
            throw new ArgumentException($"{Example} (got '{text}': both must be more than 0 and even).");
        }

        return (width, height);
    }

    /// <summary>Reads a time for <paramref name="option"/>, putting the option name in front of any error.</summary>
    private static double ParseTime(string option, string text)
    {
        try
        {
            return TimeText.Parse(text);
        }
        catch (ArgumentException e)
        {
            throw new ArgumentException($"{option}: {e.Message}");
        }
    }
}
