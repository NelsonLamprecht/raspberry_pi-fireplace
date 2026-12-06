namespace Fireplace.Video;

/// <summary>Synthesises crackling fire sound that repeats without a click.</summary>
internal static class LoopingAudio
{
    /// <summary>
    /// Writes <paramref name="seconds"/> of crackle as a WAV file that loops seamlessly. It generates an extra
    /// <paramref name="fadeSeconds"/> of audio "before the start" and blends it into the end of the clip with an
    /// equal-power cross-fade: gains cos(theta) and sin(theta), with theta going from 0 to 90 degrees, so that
    /// cos^2 + sin^2 = 1 and the loudness stays constant (the two sounds are unrelated noise, so their POWER adds).
    /// A plain linear fade would sag by about 3 dB in the middle.
    /// </summary>
    public static void Write(string path, double seconds, double fadeSeconds, float volume)
    {
        var audio = new Fireplace.FireAudio { Volume = volume };
        int rate = Fireplace.FireAudio.SampleRate;
        int total = (int)Math.Round(seconds * rate);
        int fade = (int)Math.Round(fadeSeconds * rate);

        // Run the synthesiser for 3 seconds first so its filters and the first crackles have settled.
        var scratch = new float[2 * rate];
        for (int i = 0; i < 3; i++)
        {
            audio.Generate(scratch);
        }

        // The material that "came just before the start" of the clip.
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

        // The last `fade` samples: fade the natural continuation out while fading the pre-roll in.
        var tail = new float[fade * 2];
        audio.Generate(tail);
        var mixed = new float[fade * 2];
        for (int s = 0; s < fade; s++)
        {
            float theta = s / (float)fade * (MathF.PI / 2);
            float gainTail = MathF.Cos(theta);
            float gainPre = MathF.Sin(theta);
            mixed[2 * s] = (tail[2 * s] * gainTail) + (pre[2 * s] * gainPre);
            mixed[2 * s + 1] = (tail[2 * s + 1] * gainTail) + (pre[2 * s + 1] * gainPre);
        }

        wav.WriteFloat(mixed);
    }
}
