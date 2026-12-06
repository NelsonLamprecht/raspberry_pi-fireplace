using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Fireplace;

namespace Fireplace.Export;

/// <summary>
/// Offline exporter: runs the same flame simulation and audio synthesiser as the Pi app, but frame by frame
/// (not in real time), and produces a SEAMLESSLY LOOPING MP4 with sound.
///
/// Pipeline
///   1. Simulate a warm-up so the fire is already burning in the first frame.
///   2. For every video frame: generate exactly one frame's worth of audio (44100 / 30 = 1470 samples),
///      step the simulation, render, and stream the picture to ffmpeg (video-only, scaled up to the output size).
///      Because audio and picture are produced in lock-step, sparks fly exactly when a pop is heard.
///   3. Make it loop: the last F seconds are cross-faded with the F seconds that came just BEFORE the clip started
///      (the end of the warm-up). Then the last output frame flows naturally into the first one.
///   4. ffmpeg combines the picture and the WAV into the final MP4 (H.264 + AAC).
/// </summary>
internal static class Program
{
    private const int Fps = 30;                                   // the simulation was tuned for 30 steps per second
    private const int SamplesPerFrame = FireAudio.SampleRate / Fps; // 44100 / 30 = 1470, an exact integer, so audio never drifts from video

    private static int Main(string[] args)
    {
        Opt o;
        try
        {
            o = Opt.Parse(args);
        }
        catch (Exception e) { Console.Error.WriteLine(e.Message); return 2; }
        if (o.Help)
        {
            Opt.PrintHelp();
            return 0;
        }

        int frames = (int)Math.Round(o.Seconds * Fps);
        int fade = (int)Math.Round(o.FadeSeconds * Fps);       // cross-fade length in frames
        int warm = (int)Math.Round(o.WarmupSeconds * Fps);
        if (fade < 1 || fade * 2 > frames)
        {
            Console.Error.WriteLine("--fade must be at least 1 frame and at most half of --seconds.");
            return 2;
        }
        FadeStep = 1f / fade;                                   // per-frame increase of the cross-fade weight (see BlendAudio)
        if (warm < fade)
        {
            warm = fade;                           // need at least `fade` frames of "before the start"
        }

        string work = Path.Combine(Path.GetTempPath(), "fireplace-export-" + Environment.ProcessId);
        Directory.CreateDirectory(work);
        string videoTmp = Path.Combine(work, "video.mp4");
        string wavPath = o.WavPath ?? Path.Combine(work, "audio.wav");

        try
        {
            var fire = new FireRenderer(o.RenderW, o.RenderH);
            var audio = new FireAudio { Volume = o.Volume };
            audio.Popped += fire.Pop;

            int w = fire.W, h = fire.H, px = w * h;

            // Ring of the last `fade` warm-up frames/audio: the material that plays "just before frame 0".
            var preVideo = new uint[fade][];
            var preAudio = new float[fade][];
            // The last `fade` frames/audio of the clip must wait in memory until the end, to be blended with the pre-roll.
            var tailVideo = new uint[fade][];
            var tailAudio = new float[fade][];
            for (int i = 0; i < fade; i++)
            {
                preVideo[i] = new uint[px];
                tailVideo[i] = new uint[px];
                preAudio[i] = new float[SamplesPerFrame * 2];
                tailAudio[i] = new float[SamplesPerFrame * 2];
            }

            using var wav = new WavWriter(wavPath, FireAudio.SampleRate, 2);
            var ff = StartVideoEncoder(o, w, h, videoTmp);
            var stdin = ff.StandardInput.BaseStream;
            var abuf = new float[SamplesPerFrame * 2];            // interleaved stereo L,R
            var bytes = new byte[px * 4];

            var sw = Stopwatch.StartNew();
            int total = warm + frames;
            for (int n = 0; n < total; n++)
            {
                audio.Generate(abuf);                              // may raise Popped -> fire.Pop
                float t = n / (float)Fps;
                fire.Step(t);
                fire.Render(t);

                if (n < warm)
                {
                    // Keep only the last `fade` warm-up frames, in a ring indexed by (n - (warm - fade)).
                    int k = n - (warm - fade);
                    if (k >= 0)
                    {
                        Array.Copy(fire.Pixels, preVideo[k], px);
                        Array.Copy(abuf, preAudio[k], abuf.Length);
                    }
                }
                else
                {
                    int i = n - warm;                              // output frame index 0..frames-1
                    int firstTail = frames - fade;
                    if (i < firstTail)
                    {
                        // Normal frame: send as-is.
                        MemoryMarshal.AsBytes(fire.Pixels.AsSpan()).CopyTo(bytes);
                        stdin.Write(bytes, 0, bytes.Length);
                        wav.WriteFloat(abuf);
                    }
                    else
                    {
                        // Frames of the loop's tail are held back to be blended once the clip is complete.
                        int k = i - firstTail;
                        Array.Copy(fire.Pixels, tailVideo[k], px);
                        Array.Copy(abuf, tailAudio[k], abuf.Length);
                    }
                }

                if (n % 30 == 0 || n == total - 1)
                {
                    double fps = (n + 1) / Math.Max(0.001, sw.Elapsed.TotalSeconds);
                    Console.Write($"\rSimulating {n + 1}/{total} frames ({fps:F0} fps, {(total - n - 1) / Math.Max(1, fps):F0}s left)   ");
                }
            }
            Console.WriteLine();

            // ---- loop seam: blend tail (weight falls 1 -> 0) with the pre-roll (weight rises 0 -> 1).
            // At j = 0 the output equals the real continuation of the previous frame; as j reaches fade the output
            // approaches the frame that played right before frame 0, so frame (frames-1) leads naturally into frame 0.
            for (int j = 0; j < fade; j++)
            {
                float wgt = j / (float)fade;                       // 0 .. just under 1
                BlendVideo(tailVideo[j], preVideo[j], wgt, bytes);
                stdin.Write(bytes, 0, bytes.Length);
                BlendAudio(tailAudio[j], preAudio[j], wgt, abuf);
                wav.WriteFloat(abuf);
            }
            stdin.Close();
            ff.WaitForExit();
            if (ff.ExitCode != 0)
            {
                Console.Error.WriteLine("ffmpeg (video) failed:\n" + ff.StandardError.ReadToEnd());
                return 1;
            }
            wav.Dispose();

            Console.WriteLine("Combining picture and sound...");
            if (!Mux(o, videoTmp, wavPath))
            {
                return 1;
            }

            Console.WriteLine($"Done: {Path.GetFullPath(o.Out)}  ({o.Seconds:F0} s, loops seamlessly)");
            return 0;
        }
        finally
        {
            try
            {
                Directory.Delete(work, true);
            }
            catch { /* temp clean-up is best effort */ }
        }
    }

    /// <summary>Linear cross-fade of two ARGB frames per byte. weight 0 = all <paramref name="a"/>, 1 = all <paramref name="b"/>. Output is raw BGRA bytes.</summary>
    private static void BlendVideo(uint[] a, uint[] b, float weight, byte[] outBytes)
    {
        int wb = (int)(weight * 256f + 0.5f);              // weight in 0..256 fixed point so the maths stays in integers
        var ab = MemoryMarshal.AsBytes(a.AsSpan());
        var bb = MemoryMarshal.AsBytes(b.AsSpan());
        for (int i = 0; i < outBytes.Length; i++)
        {
            outBytes[i] = (byte)((ab[i] * (256 - wb) + bb[i] * wb) >> 8);   // divide by 256
        }
    }

    /// <summary>
    /// Equal-power cross-fade: gains cos(theta) and sin(theta) with theta from 0 to pi/2 across the whole fade.
    /// The two sounds are uncorrelated noise, so their POWER (not amplitude) should stay constant: cos^2 + sin^2 = 1.
    /// (A plain linear fade would dip about 3 dB in the middle.) The per-sample gain moves smoothly inside each frame.
    /// </summary>
    private static void BlendAudio(float[] a, float[] b, float weightStart, float[] outBuf)
    {
        int frameSamples = a.Length / 2;
        // weight at the end of this frame is weightStart + 1 / fade, but only the start weight is known here, so
        // the caller's weights are per-frame; interpolate inside the frame using the same step as frames.
        float step = FadeStep;
        for (int s = 0; s < frameSamples; s++)
        {
            float wt = weightStart + step * (s / (float)frameSamples);
            float theta = wt * (MathF.PI / 2);
            float ga = MathF.Cos(theta), gb = MathF.Sin(theta);
            outBuf[2 * s] = a[2 * s] * ga + b[2 * s] * gb;
            outBuf[2 * s + 1] = a[2 * s + 1] * ga + b[2 * s + 1] * gb;
        }
    }
    /// <summary>Weight increase per frame during the cross-fade (1 / fade frames); set once at start-up.</summary>
    private static float FadeStep;

    private static Process StartVideoEncoder(Opt o, int w, int h, string outFile)
    {
        // Input: raw BGRA frames on stdin (the byte order of our 0xAARRGGBB words on little-endian CPUs).
        // Filter: upscale to the output size with Lanczos (sharp, clean) and add very light film grain (noise=alls=3)
        //         so the gradients do not band after compression.
        // Codec : H.264, CRF 18 = visually near-lossless (lower number = bigger and better; 23 is the default),
        //         yuv420p + faststart so every TV and the Pi's hardware decoder can play it.
        string args = $"-hide_banner -loglevel error -y -f rawvideo -pix_fmt bgra -s {w}x{h} -r {Fps} -i - " +
                      $"-vf scale={o.OutW}:{o.OutH}:flags=lanczos,noise=alls=3:allf=t " +
                      $"-c:v libx264 -preset {o.Preset} -crf {o.Crf} -pix_fmt yuv420p -g {Fps * 2} -movflags +faststart \"{outFile}\"";
        var psi = new ProcessStartInfo(o.Ffmpeg, args)
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        try
        {
            return Process.Start(psi)!;
        }
        catch (Exception e)
        {
            throw new InvalidOperationException($"Could not start '{o.Ffmpeg}': {e.Message}\nInstall ffmpeg (https://ffmpeg.org/download.html) and make sure it is on PATH, or pass --ffmpeg PATH.");
        }
    }

    private static bool Mux(Opt o, string video, string wav)
    {
        // Copy the video untouched, encode the sound as AAC 192 kb/s stereo (transparent for this material).
        string args = $"-hide_banner -loglevel error -y -i \"{video}\" -i \"{wav}\" -c:v copy -c:a aac -b:a 192k -shortest -movflags +faststart \"{o.Out}\"";
        var p = Process.Start(new ProcessStartInfo(o.Ffmpeg, args) { RedirectStandardError = true, UseShellExecute = false })!;
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            Console.Error.WriteLine("ffmpeg (mux) failed:\n" + err);
            return false;
        }
        return true;
    }
}

/// <summary>Writes a 16-bit PCM WAV file incrementally (the header sizes are patched on close).</summary>
internal sealed class WavWriter : IDisposable
{
    private readonly FileStream _fs;
    private readonly int _rate, _channels;
    private long _dataBytes;
    private bool _closed;

    public WavWriter(string path, int rate, int channels)
    {
        _fs = File.Create(path);
        _rate = rate;
        _channels = channels;
        _fs.Write(new byte[44]);   // placeholder for the 44-byte RIFF/WAVE header
    }

    /// <summary>Convert float samples (-1..1) to signed 16-bit (x 32767), clamping, little-endian.</summary>
    public void WriteFloat(ReadOnlySpan<float> samples)
    {
        var buf = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            short s = (short)Math.Clamp(samples[i] * 32767f, -32768f, 32767f);
            buf[2 * i] = (byte)s;
            buf[2 * i + 1] = (byte)(s >> 8);
        }
        _fs.Write(buf);
        _dataBytes += buf.Length;
    }

    public void Dispose()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        using var bw = new BinaryWriter(_fs, System.Text.Encoding.ASCII, leaveOpen: false);
        bw.Seek(0, SeekOrigin.Begin);
        bw.Write("RIFF"u8);
        bw.Write((int)(36 + _dataBytes));
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);                  // fmt chunk is 16 bytes for plain PCM
        bw.Write((short)1);                                // format 1 = PCM
        bw.Write((short)_channels);
        bw.Write(_rate);
        bw.Write(_rate * _channels * 2);                   // bytes per second
        bw.Write((short)(_channels * 2));                  // bytes per sample frame
        bw.Write((short)16);                               // bits per sample
        bw.Write("data"u8);
        bw.Write((int)_dataBytes);
    }
}

internal sealed class Opt
{
    public bool Help;
    public double Seconds = 60, FadeSeconds = 3, WarmupSeconds = 8;
    public int RenderW = 480, RenderH = 270, OutW = 1920, OutH = 1080, Crf = 18;
    public float Volume = 0.9f;
    public string Out = "fireplace.mp4", Ffmpeg = "ffmpeg", Preset = "slow";
    public string? WavPath;

    public static void PrintHelp() => Console.WriteLine("""
        FireplaceExport - render the procedural fire to a seamlessly looping MP4 (picture + sound)

          --seconds N        clip length (default 60). Longer = less obvious repetition
          --out FILE.mp4     output file (default fireplace.mp4)
          --size WxH         output video size (default 1920x1080)
          --render WxH       simulation resolution (default 480x270; the look is tuned for this)
          --fade N           loop cross-fade length in seconds (default 3)
          --warmup N         seconds of fire simulated before the clip starts (default 8)
          --volume 0..1      audio level (default 0.9)
          --crf N            H.264 quality, lower = better and bigger (default 18)
          --preset NAME      x264 preset: ultrafast ... slow ... veryslow (default slow)
          --wav FILE.wav     also keep the audio as a separate WAV
          --ffmpeg PATH      ffmpeg executable (default: ffmpeg from PATH)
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
                    (o.OutW, o.OutH) = Dim(Next());
                    break;
                case "--render":
                    (o.RenderW, o.RenderH) = Dim(Next());
                    break;
                case "--volume":
                    o.Volume = Math.Clamp(float.Parse(Next(), inv), 0f, 1f);
                    break;
                case "--crf":
                    o.Crf = int.Parse(Next(), inv);
                    break;
                case "--preset":
                    o.Preset = Next();
                    break;
                case "--wav":
                    o.WavPath = Next();
                    break;
                case "--ffmpeg":
                    o.Ffmpeg = Next();
                    break;
                default:
                    throw new ArgumentException($"Unknown option {s} (try --help)");
            }
        }
        return o;
    }

    private static (int, int) Dim(string v)
    {
        var p = v.ToLowerInvariant().Split('x');
        return (int.Parse(p[0]), int.Parse(p[1]));
    }
}
