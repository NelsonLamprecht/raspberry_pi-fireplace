namespace Fireplace;

/// <summary>
/// Procedural fire soundscape, synthesised live (no audio files, nothing to license):
/// a soft low roar, a bed of tiny crackles, and occasional loud pops with a short
/// resonant "wood" tone. Pops are reported so the visuals can throw sparks in sync.
///
/// Signal flow per output sample:
///   roar (filtered noise x slow swell)  +  sum of active "voices" (each a decaying burst of
///   band-limited noise, optionally with a sine tone)  ->  tanh soft clip  ->  volume  ->  L/R.
///
/// Event timing uses a Poisson process: the gap between events is exponentially distributed,
/// which is how random independent events (a twig popping) really behave. See Exp().
/// </summary>
internal sealed class FireAudio
{
    /// <summary>
    /// Output sample rate in Hz. 44100 is the CD rate; every HDMI sink accepts it (or 48000), and
    /// SDL resamples if the hardware wants something else.
    /// </summary>
    public const int SampleRate = 44100;

    /// <summary>Fixed seed so every boot sounds the same; change it for a different "fire".</summary>
    private readonly Random _rng = new(99);

    // ---- roar state ----
    // _brown: brown (red) noise integrator; _lp1/_lp2: one-pole low-pass filter memories.
    private float _lp1, _lp2, _brown;
    /// <summary>Phase (radians) of the slow oscillator that makes the roar swell and fade.</summary>
    private float _swellPhase;

    /// <summary>
    /// One short sound event (a crackle or a pop). It is white noise passed through a high-pass and a
    /// low-pass (a crude band-pass), multiplied by an exponentially decaying amplitude envelope.
    /// </summary>
    private struct Voice
    {
        /// <summary>Current amplitude; multiplied by Decay every sample, so it falls exponentially.</summary>
        public float Amp;
        /// <summary>Per-sample decay multiplier, just under 1.0 (see Spawn for how it is derived).</summary>
        public float Decay;
        /// <summary>High-pass coefficient: bigger = lower cutoff (more bass kept).</summary>
        public float Hp;
        /// <summary>High-pass filter memory (tracks the low-frequency part so it can be subtracted).</summary>
        public float HpState;
        /// <summary>Low-pass coefficient: bigger = higher cutoff (brighter, sharper click).</summary>
        public float Lp;
        /// <summary>Low-pass filter memory.</summary>
        public float LpState;
        /// <summary>Stereo position 0 = left, 1 = right.</summary>
        public float Pan;
        /// <summary>Frequency of the optional resonant tone in Hz (the "thock" of wood), 0 = none.</summary>
        public float ToneFreq;
        /// <summary>Phase of that tone in radians.</summary>
        public float TonePhase;
        /// <summary>Amplitude of the tone; decays at the same rate as Amp.</summary>
        public float ToneAmp;
        public bool Active;
    }

    /// <summary>Voice pool. 48 is more than enough: typical crackles last only a few ms, so only a handful overlap. If the pool is full a new event is simply dropped.</summary>
    private readonly Voice[] _voices = new Voice[48];

    // Absolute times (seconds since start) of the next scheduled events.
    private double _nextCrackle, _nextPop, _nextCluster;
    /// <summary>Total samples generated so far; time in seconds = _sample / SampleRate.</summary>
    private long _sample;

    /// <summary>Master volume 0..1 applied after the soft clipper.</summary>
    public float Volume { get; set; } = 0.8f;
    /// <summary>Raised on each loud pop with its strength (0.4..1.0). Note: raised on the thread that calls Generate.</summary>
    public event Action<float>? Popped;

    public FireAudio()
    {
        // Start offsets: a crackle almost immediately (0.05 s) so the fire is audibly alive at once,
        // the first pop after 1.5 s and the first crackle burst after 3 s.
        _nextCrackle = 0.05;
        _nextPop = 1.5;
        _nextCluster = 3;
    }

    /// <summary>
    /// Sample an exponentially distributed random gap with the given mean (seconds), using inverse-transform
    /// sampling: if U is uniform in [0,1) then -mean * ln(1 - U) is exponential with that mean.
    /// (1 - U is used instead of U so the logarithm never sees 0.) Exponential gaps = events occur "at random"
    /// with no memory, giving the irregular rhythm of real crackling instead of a metronome.
    /// </summary>
    private double Exp(double mean) => -mean * Math.Log(1.0 - _rng.NextDouble());

    /// <summary>Start a new voice in the first free pool slot.</summary>
    /// <param name="amp">Starting amplitude (1.0 would be full scale before mixing).</param>
    /// <param name="decayMs">Time constant of the envelope in milliseconds: the time for amplitude to fall to 1/e (about 37%).</param>
    /// <param name="hp">High-pass coefficient 0..1 (see Voice.Hp).</param>
    /// <param name="lp">Low-pass coefficient 0..1 (see Voice.Lp).</param>
    /// <param name="tone">Optional sine tone frequency in Hz.</param>
    /// <param name="toneAmp">Optional sine tone amplitude.</param>
    private void Spawn(float amp, float decayMs, float hp, float lp, float tone = 0, float toneAmp = 0)
    {
        for (int i = 0; i < _voices.Length; i++)
        {
            if (_voices[i].Active)
            {
                continue;
            }

            _voices[i] = new Voice
            {
                Active = true,
                Amp = amp,
                // An envelope A[n] = A0 * d^n has time constant tau = -1 / ln(d) samples.
                // Solving for d with tau = decayMs * 0.001 * SampleRate gives d = exp(-1 / tau).
                Decay = MathF.Exp(-1f / (decayMs * 0.001f * SampleRate)),
                Hp = hp,
                Lp = lp,
                Pan = (float)_rng.NextDouble(),   // random left/right position per event
                ToneFreq = tone,
                ToneAmp = toneAmp,
            };
            return;
        }
    }

    /// <summary>
    /// Fill an interleaved stereo float buffer (L, R, L, R, ...). stereo.Length is therefore twice the
    /// number of sample frames. Runs on the main thread in small chunks, ahead of playback.
    /// </summary>
    public void Generate(Span<float> stereo)
    {
        for (int n = 0; n < stereo.Length / 2; n++)
        {
            double t = _sample / (double)SampleRate;   // current time in seconds
            _sample++;

            // ---- schedule events: when the clock passes an event's time, fire it and pick the next time ----
            if (t >= _nextCrackle)
            {
                // Sharp tiny ticks: most of the "crackle" texture.
                // Amplitude: 0.10 + 0.28 * U^2. Squaring U skews towards small values, so most ticks are quiet
                // and a few are loud (natural distribution). Range 0.10 .. 0.38.
                // Decay: 1.2 .. 6.2 ms (very short = a click). High-pass 0.55..0.85 and low-pass 0.5..0.95
                // keep the energy in the bright upper mid/treble range.
                Spawn(0.10f + 0.28f * (float)Math.Pow(_rng.NextDouble(), 2), 1.2f + 5f * (float)_rng.NextDouble(),
                      0.55f + 0.3f * (float)_rng.NextDouble(), 0.5f + 0.45f * (float)_rng.NextDouble());
                _nextCrackle = t + Exp(0.045);   // mean 45 ms between ticks, i.e. ~22 ticks per second
            }
            if (t >= _nextCluster)
            {
                // A burst of rapid crackles as a pocket of sap or a split goes off: 4..13 voices at once.
                int k = 4 + _rng.Next(10);
                for (int j = 0; j < k; j++)
                {
                    Spawn(0.08f + 0.22f * (float)_rng.NextDouble(), 1f + 3f * (float)_rng.NextDouble(), 0.6f, 0.8f);
                }

                _nextCluster = t + 1.5 + Exp(3.0);   // at least 1.5 s apart, on average 4.5 s
            }
            if (t >= _nextPop)
            {
                float strength = 0.4f + 0.6f * (float)_rng.NextDouble();   // 0.4 (soft) .. 1.0 (loud)
                // Body of the pop: lower-pitched (hp 0.25 keeps bass), 14..39 ms long, plus a 120..500 Hz
                // sine "thock" like a knot in wood bursting.
                Spawn(0.55f * strength, 14f + 25f * (float)_rng.NextDouble(), 0.25f, 0.55f,
                      120f + 380f * (float)_rng.NextDouble(), 0.5f * strength);
                // Sharp initial snap on top of the body: 2.5 ms, bright.
                Spawn(0.5f * strength, 2.5f, 0.7f, 0.9f);
                Popped?.Invoke(strength);          // lets the renderer throw sparks at the same moment
                _nextPop = t + 1.2 + Exp(4.5);     // at least 1.2 s apart, on average 5.7 s
            }

            // ---- low roar with slow swells ----
            float white = (float)(_rng.NextDouble() * 2 - 1);      // white noise in [-1, 1)
            // Brown noise: a leaky integrator of white noise. Each step adds 2% of the new sample and divides by
            // 1.02 (leak), so low frequencies accumulate and the spectrum falls ~6 dB per octave, like a rumble.
            _brown = (_brown + 0.02f * white) / 1.02f;
            // One-pole low-pass: y += a * (x - y). Cutoff fc = a * SampleRate / (2 pi).
            // a = 0.12  -> ~840 Hz  (airy hiss);   a = 0.012 -> ~84 Hz (deep body of the flame).
            _lp1 += 0.12f * (white - _lp1);
            _lp2 += 0.012f * (white - _lp2);
            // Swell: a 0.13 Hz sine (one cycle every ~7.7 s) multiplied by a second, slower, incommensurate
            // sine (0.37 times that rate, offset by 1 rad) so the pattern never exactly repeats.
            _swellPhase += 2f * MathF.PI * 0.13f / SampleRate;
            // The product of two sines lies in -1..1; 0.75 + 0.25*product keeps loudness between 50% and 100%.
            float swell = 0.75f + 0.25f * MathF.Sin(_swellPhase) * MathF.Sin(_swellPhase * 0.37f + 1f);
            // Mix weights (2.2 brown, 0.10 hiss, 0.55 body) were tuned by ear; 0.55 is the overall roar level,
            // kept low so crackles stay in front.
            float roar = (_brown * 2.2f + _lp1 * 0.10f + _lp2 * 0.55f) * swell * 0.55f;

            float l = roar, r = roar;   // the roar is centred (identical in both channels)

            // ---- add every active voice ----
            for (int i = 0; i < _voices.Length; i++)
            {
                ref var v = ref _voices[i];
                if (!v.Active)
                {
                    continue;
                }

                float w = (float)(_rng.NextDouble() * 2 - 1);
                // High-pass = signal minus its own low-pass. HpState follows w with rate (1 - Hp), so a
                // larger Hp means a slower follower, i.e. a lower cutoff.
                v.HpState += (1 - v.Hp) * (w - v.HpState);
                float hp = w - v.HpState;
                // Low-pass (one-pole, same formula as above) trims the hiss; larger Lp = brighter.
                v.LpState += v.Lp * (hp - v.LpState);
                float s = v.LpState * 2.2f;   // 2.2 = make-up gain: the two filters remove a lot of level
                if (v.ToneAmp > 0)
                {
                    // Sine oscillator: phase advances by 2*pi*f/SampleRate radians per sample.
                    v.TonePhase += 2f * MathF.PI * v.ToneFreq / SampleRate;
                    s += MathF.Sin(v.TonePhase) * v.ToneAmp;
                }
                s *= v.Amp;
                v.Amp *= v.Decay;       // exponential envelope
                v.ToneAmp *= v.Decay;
                if (v.Amp < 0.0005f)
                {
                    v.Active = false;   // below ~ -66 dBFS it is inaudible: free the slot
                }
                // Pan with a floor so neither side ever goes silent: left gain falls 1 -> 0.3 and right
                // gain rises 0.3 -> 1 as Pan goes 0 -> 1.
                l += s * (1 - v.Pan * 0.7f);
                r += s * (0.3f + v.Pan * 0.7f);
            }

            // Soft clip with tanh: roughly linear for small values, smoothly saturating towards +-1 for large
            // ones, so a loud pop never hard-clips (harsh) the HDMI output. 0.9 pre-gain sets the knee.
            stereo[2 * n] = MathF.Tanh(l * 0.9f) * Volume;
            stereo[2 * n + 1] = MathF.Tanh(r * 0.9f) * Volume;
        }
    }
}
