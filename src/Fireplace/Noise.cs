namespace Fireplace;

/// <summary>
/// Small deterministic value-noise helpers used to generate every texture procedurally
/// (brick colour variation, wood grain, soot, coals, flame cooling, ember pulsing).
///
/// "Deterministic" matters: the same (x, y, seed) always returns the same number, so the
/// scene looks identical on every boot and the static background can be baked once at start-up.
/// </summary>
internal static class Noise
{
    /// <summary>
    /// Integer hash of a 2D lattice point plus a seed. The three large odd multipliers are
    /// well-known hashing primes (374761393, 668265263 from xxHash/"Wang"-style mixers, and
    /// 1442695041, the additive constant of Knuth's MMIX LCG). Multiplying coordinates by big odd
    /// numbers scatters neighbouring cells to unrelated values; the xor-shift + multiply by
    /// 1274126177 afterwards ("avalanche" step) makes every input bit affect every output bit.
    /// Overflow is intentional, hence unchecked.
    /// </summary>
    private static uint Hash(int x, int y, int seed)
    {
        unchecked
        {
            uint h = (uint)(x * 374761393 + y * 668265263 + seed * 1442695041);
            h = (h ^ (h >> 13)) * 1274126177u;
            return h ^ (h >> 16);
        }
    }

    /// <summary>
    /// Pseudo-random float in [0, 1) for a lattice point. We keep the low 24 bits (0xFFFFFF) and divide
    /// by 2^24 (0x1000000): a float has a 24-bit mantissa, so this is exactly representable and never reaches 1.0.
    /// </summary>
    public static float Rand(int x, int y, int seed) => (Hash(x, y, seed) & 0xFFFFFF) / (float)0x1000000;

    /// <summary>Cubic Hermite "smoothstep" curve 3t^2 - 2t^3: eases 0..1 with zero slope at both ends so noise cells blend without visible grid creases.</summary>
    private static float Smooth(float t) => t * t * (3f - 2f * t);

    /// <summary>
    /// 2D value noise: random values at integer lattice points, smoothly interpolated between them.
    /// Small input steps (e.g. x*0.02) give long, slow features; big steps give fine, busy detail.
    /// Returns roughly [0, 1].
    /// </summary>
    public static float Value(float x, float y, int seed)
    {
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);   // lattice cell containing the point
        float fx = Smooth(x - x0), fy = Smooth(y - y0);           // eased position inside the cell
        float a = Rand(x0, y0, seed), b = Rand(x0 + 1, y0, seed);         // top-left, top-right corners
        float c = Rand(x0, y0 + 1, seed), d = Rand(x0 + 1, y0 + 1, seed); // bottom-left, bottom-right
        // bilinear interpolation written in expanded form: a + (b-a)fx + (c-a)fy + (a-b-c+d)fx*fy
        return a + (b - a) * fx + (c - a) * fy + (a - b - c + d) * fx * fy;
    }

    /// <summary>
    /// Fractal Brownian motion: sum several octaves of value noise, each with doubled frequency and
    /// halved amplitude, which gives natural-looking detail at several scales (rough bark, cloudy soot).
    /// </summary>
    /// <param name="octaves">How many layers to add. More = finer detail but proportionally more CPU (only used at start-up).</param>
    public static float Fbm(float x, float y, int seed, int octaves = 4)
    {
        float sum = 0, amp = 0.5f, norm = 0;
        for (int i = 0; i < octaves; i++)
        {
            sum += Value(x, y, seed + i * 31) * amp;  // +31 per octave: a small prime offset so layers use different random values
            norm += amp;                              // running total of amplitudes, used to normalise back to 0..1
            x *= 2.03f;
            y *= 2.03f;                   // "lacunarity": ~2 doubles frequency; 2.03 (not exactly 2) avoids layers lining up on the same lattice points
            amp *= 0.5f;                              // "gain": each octave contributes half as much as the previous
        }
        return sum / norm;
    }

    /// <summary>GLSL-style smoothstep: 0 below e0, 1 above e1, smooth S-curve in between. If e0 &gt; e1 the ramp is reversed (1 below e0... falling to 0), which the scene code uses to build "fade out" masks.</summary>
    public static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
