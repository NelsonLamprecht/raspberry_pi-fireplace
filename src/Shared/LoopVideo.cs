using System.Diagnostics;
using System.Globalization;

namespace Fireplace.Export;

/// <summary>
/// The "make it loop" half of every offline renderer (Blender, Unreal): turns a folder of PNG frames into an
/// H.264 clip whose end flows into its start, synthesises matching looping crackle audio, and muxes the two.
///
/// The renderer is asked for <c>N + F</c> frames, where N is the length of the finished clip and F the length of the
/// cross-fade. Frames 0 .. F-1 are "what happened just before the clip"; they are blended over the last F frames,
/// so that the final frame leads straight back into frame 0 of the clip (which is rendered frame F).
/// Linked into the FireplaceBlender and FireplaceUnreal projects (see their .csproj files).
/// </summary>
internal static class LoopVideo
{
    /// <summary>
    /// Encodes <paramref name="n"/> looping frames from <c>n + f</c> PNGs named <c>frame_0000.png</c> ... in
    /// <paramref name="frameDir"/>. <paramref name="startNumber"/> is the number of the first PNG (Blender writes
    /// frame_0001 first, the Unreal Movie Render Queue frame_0000).
    /// </summary>
    public static bool EncodeLoop(string ffmpeg, string frameDir, int startNumber, int fps, int n, int f,
                                  int width, int height, string preset, int crf, string outFile)
    {
        int m = n + f;   // frames the renderer produced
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
            $"[head][mix]concat=n=2:v=1:a=0,scale={width}:{height}:flags=lanczos,format=yuv420p[v]";

        var inv = CultureInfo.InvariantCulture;
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
        };
        foreach (string a in new[]
                 {
                     "-hide_banner", "-loglevel", "error", "-y",
                     "-framerate", fps.ToString(inv),
                     "-start_number", startNumber.ToString(inv),
                     "-i", Path.Combine(frameDir, "frame_%04d.png"),
                     "-filter_complex", filter, "-map", "[v]",
                     "-c:v", "libx264", "-preset", preset, "-crf", crf.ToString(inv),
                     // A key frame every 2 seconds: quick seeking, and the loop restart is cheap for the Pi's decoder.
                     "-g", (fps * 2).ToString(inv),
                     "-movflags", "+faststart", outFile,
                 })
        {
            psi.ArgumentList.Add(a);
        }

        return RunTool(psi, "ffmpeg (video)");
    }

    /// <summary>Copies the video stream and adds the WAV as AAC.</summary>
    public static bool Mux(string ffmpeg, string video, string wav, string outFile)
    {
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
        };
        foreach (string a in new[]
                 {
                     "-hide_banner", "-loglevel", "error", "-y", "-i", video, "-i", wav,
                     "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-shortest", "-movflags", "+faststart", outFile,
                 })
        {
            psi.ArgumentList.Add(a);
        }

        return RunTool(psi, "ffmpeg (mux)");
    }

    public static bool RunTool(ProcessStartInfo psi, string label)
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

    /// <summary>
    /// Writes <paramref name="seconds"/> of crackle that loops without a click. It generates an extra
    /// <paramref name="fadeSeconds"/> of audio "before the start" and blends it into the end of the clip with an
    /// equal-power cross-fade (gains cos and sin, so that cos^2 + sin^2 = 1 and the loudness stays constant).
    /// </summary>
    public static void WriteLoopingAudio(string path, double seconds, double fadeSeconds, float volume)
    {
        var audio = new FireAudio { Volume = volume };
        int rate = FireAudio.SampleRate;
        int total = (int)Math.Round(seconds * rate);
        int fade = (int)Math.Round(fadeSeconds * rate);

        // Warm-up (3 x 2 s) so the roar filters have settled; the next `fade` samples are the "before the start" material.
        var scratch = new float[2 * rate];
        for (int i = 0; i < 3; i++)
        {
            audio.Generate(scratch);
        }

        var pre = new float[fade * 2];
        audio.Generate(pre);

        using var wav = new WavWriter(path, rate, 2);
        // 4096 stereo frames per chunk: big enough to be quick, small enough to stay in the CPU cache.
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
            float gainTail = MathF.Cos(theta);
            float gainPre = MathF.Sin(theta);
            mixed[2 * s] = (tail[2 * s] * gainTail) + (pre[2 * s] * gainPre);
            mixed[(2 * s) + 1] = (tail[(2 * s) + 1] * gainTail) + (pre[(2 * s) + 1] * gainPre);
        }

        wav.WriteFloat(mixed);
    }
}
