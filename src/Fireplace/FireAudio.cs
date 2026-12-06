namespace Fireplace;

/// <summary>
/// Procedural fire soundscape, synthesised live (no audio files, nothing to license):
/// a soft low roar, a bed of tiny crackles, and occasional loud pops with a short
/// resonant "wood" tone. Pops are reported so the visuals can throw sparks in sync.
/// </summary>
internal sealed class FireAudio
{
    public const int SampleRate = 44100;
    private readonly Random _rng = new(99);

    // roar: brown-ish noise through two one-pole low-pass filters, with slow swell
    private float _lp1, _lp2, _brown;
    private float _swellPhase;

    // voices for crackles/pops
    private struct Voice
    {
        public float Amp, Decay, Hp, HpState, Lp, LpState, Pan;
        public float ToneFreq, TonePhase, ToneAmp;
        public bool Active;
    }
    private readonly Voice[] _voices = new Voice[48];

    private double _nextCrackle, _nextPop, _nextCluster;
    private long _sample;
    public float Volume { get; set; } = 0.8f;
    public event Action<float>? Popped;

    public FireAudio()
    {
        _nextCrackle = 0.05; _nextPop = 1.5; _nextCluster = 3;
    }

    private double Exp(double mean) => -mean * Math.Log(1.0 - _rng.NextDouble());

    private void Spawn(float amp, float decayMs, float hp, float lp, float tone = 0, float toneAmp = 0)
    {
        for (int i = 0; i < _voices.Length; i++)
        {
            if (_voices[i].Active) continue;
            _voices[i] = new Voice
            {
                Active = true, Amp = amp,
                Decay = MathF.Exp(-1f / (decayMs * 0.001f * SampleRate)),
                Hp = hp, Lp = lp,
                Pan = (float)_rng.NextDouble(),
                ToneFreq = tone, ToneAmp = toneAmp,
            };
            return;
        }
    }

    /// <summary>Fill an interleaved stereo float buffer.</summary>
    public void Generate(Span<float> stereo)
    {
        for (int n = 0; n < stereo.Length / 2; n++)
        {
            double t = _sample / (double)SampleRate;
            _sample++;

            // schedule events
            if (t >= _nextCrackle)
            {
                // sharp tiny ticks, most of the "crackle" texture
                Spawn(0.10f + 0.28f * (float)Math.Pow(_rng.NextDouble(), 2), 1.2f + 5f * (float)_rng.NextDouble(),
                      0.55f + 0.3f * (float)_rng.NextDouble(), 0.5f + 0.45f * (float)_rng.NextDouble());
                _nextCrackle = t + Exp(0.045);
            }
            if (t >= _nextCluster)
            {
                // a burst of rapid crackles as a pocket of sap or a split goes off
                int k = 4 + _rng.Next(10);
                for (int j = 0; j < k; j++)
                    Spawn(0.08f + 0.22f * (float)_rng.NextDouble(), 1f + 3f * (float)_rng.NextDouble(), 0.6f, 0.8f);
                _nextCluster = t + 1.5 + Exp(3.0);
            }
            if (t >= _nextPop)
            {
                float strength = 0.4f + 0.6f * (float)_rng.NextDouble();
                Spawn(0.55f * strength, 14f + 25f * (float)_rng.NextDouble(), 0.25f, 0.55f,
                      120f + 380f * (float)_rng.NextDouble(), 0.5f * strength);
                Spawn(0.5f * strength, 2.5f, 0.7f, 0.9f);
                Popped?.Invoke(strength);
                _nextPop = t + 1.2 + Exp(4.5);
            }

            // low roar with slow swells
            float white = (float)(_rng.NextDouble() * 2 - 1);
            _brown = (_brown + 0.02f * white) / 1.02f;
            _lp1 += 0.12f * (white - _lp1);
            _lp2 += 0.012f * (white - _lp2);
            _swellPhase += 2f * MathF.PI * 0.13f / SampleRate;
            float swell = 0.75f + 0.25f * MathF.Sin(_swellPhase) * MathF.Sin(_swellPhase * 0.37f + 1f);
            float roar = (_brown * 2.2f + _lp1 * 0.10f + _lp2 * 0.55f) * swell * 0.55f;

            float l = roar, r = roar;

            for (int i = 0; i < _voices.Length; i++)
            {
                ref var v = ref _voices[i];
                if (!v.Active) continue;
                float w = (float)(_rng.NextDouble() * 2 - 1);
                // crude band shaping: high-pass then low-pass one-poles
                v.HpState += (1 - v.Hp) * (w - v.HpState);
                float hp = w - v.HpState;
                v.LpState += v.Lp * (hp - v.LpState);
                float s = v.LpState * 2.2f;
                if (v.ToneAmp > 0)
                {
                    v.TonePhase += 2f * MathF.PI * v.ToneFreq / SampleRate;
                    s += MathF.Sin(v.TonePhase) * v.ToneAmp;
                }
                s *= v.Amp;
                v.Amp *= v.Decay;
                v.ToneAmp *= v.Decay;
                if (v.Amp < 0.0005f) v.Active = false;
                l += s * (1 - v.Pan * 0.7f);
                r += s * (0.3f + v.Pan * 0.7f);
            }

            // soft clip so loud pops never harshly distort the HDMI output
            stereo[2 * n] = MathF.Tanh(l * 0.9f) * Volume;
            stereo[2 * n + 1] = MathF.Tanh(r * 0.9f) * Volume;
        }
    }
}
