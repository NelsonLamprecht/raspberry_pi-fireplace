namespace Fireplace.Video;

/// <summary>
/// Crackling fire sound, synthesised in code (no audio files, nothing to license).
///
/// What a real fire sounds like, and how each part is made here:
///   * A warm, low ROAR (mostly 40 to 400 Hz) that swells and fades slowly. Made from low-pass filtered noise.
///     There is deliberately almost no noise above 1 kHz: hiss is what makes synthesised fire sound fake.
///   * Many tiny CLICKS (the "crackle"): short, sharp, tonal ticks between about 500 Hz and 3 kHz.
///     Each is a quickly dying sine wave (a "damped sine"), plus a small amount of low-passed noise.
///   * Occasional POPS: a low thump (70 to 200 Hz) with a short woody tone and a sharp snap on top.
///     These are the loudest and most noticeable events.
///   * Bursts of clicks that come in short runs, as pockets of sap or steam let go.
///
/// Event timing uses a Poisson process: the gap between events is exponentially distributed, which is how
/// random independent events (a twig popping) behave. See Exp().
///
/// Signal flow per output sample:
///   roar  +  sum of active voices  ->  tanh soft clip  ->  one-pole low-pass (rounds off any remaining edge)  ->  volume.
/// </summary>
internal sealed class FireAudio
{
    /// <summary>
    /// Output sample rate in Hz. 44100 is the CD rate; every HDMI sink accepts it (or 48000), and
    /// the player resamples if the hardware wants something else.
    /// </summary>
    public const int SampleRate = 44100;

    /// <summary>Fixed seed so every run sounds the same; change it for a different "fire".</summary>
    private readonly Random _rng = new(99);

    // ---- roar state ----
    // _brown: brown (red) noise integrator (falls 6 dB per octave: a rumble).
    // _low, _body, _flutter: one-pole low-pass filter memories (see Generate for their cutoffs).
    private float _brown, _low, _body, _flutter;

    /// <summary>Phase (radians) of the slow oscillators that make the roar swell and fade.</summary>
    private float _swellPhase;

    /// <summary>Memories of the final gentle low-pass, one per channel.</summary>
    private float _outL, _outR;

    /// <summary>
    /// One short sound event (a click or a pop): up to two damped sine waves plus a little low-passed noise,
    /// all fading with the same exponential envelope.
    /// </summary>
    private struct Voice
    {
        /// <summary>Current amplitude of the noise part; multiplied by Decay every sample, so it falls exponentially.</summary>
        public float Amp;

        /// <summary>Per-sample decay multiplier, just under 1.0 (see Spawn for how it is derived).</summary>
        public float Decay;

        /// <summary>One-pole low-pass coefficient for the noise part: bigger = brighter. Kept small so the noise stays dull.</summary>
        public float NoiseLp;

        /// <summary>Low-pass filter memory for the noise part.</summary>
        public float NoiseState;

        /// <summary>Stereo position 0 = left, 1 = right.</summary>
        public float Pan;

        /// <summary>Frequency of the main tone in Hz.</summary>
        public float Freq1;

        /// <summary>Phase of the main tone in radians.</summary>
        public float Phase1;

        /// <summary>Current amplitude of the main tone.</summary>
        public float Amp1;

        /// <summary>Frequency, phase and amplitude of the second tone (0 amplitude = unused).</summary>
        public float Freq2, Phase2, Amp2;

        public bool Active;
    }

    /// <summary>Voice pool. 64 is plenty: clicks last a few milliseconds. If the pool is full a new event is simply dropped.</summary>
    private readonly Voice[] _voices = new Voice[64];

    /// <summary>A click that is scheduled to start a little in the future (used to spread a burst of clicks out over time).</summary>
    private struct Scheduled
    {
        public double Time;
        public float Amp, Freq;
        public bool Used;
    }

    private readonly Scheduled[] _queue = new Scheduled[32];

    // Absolute times (seconds since start) of the next scheduled events.
    private double _nextClick, _nextPop, _nextBurst;

    /// <summary>Total samples generated so far; time in seconds = _sample / SampleRate.</summary>
    private long _sample;

    /// <summary>Master volume 0..1 applied after the soft clipper.</summary>
    public float Volume { get; set; } = 0.8f;

    public FireAudio()
    {
        // Start offsets: a click almost immediately (0.05 s) so the fire is audibly alive at once,
        // the first pop after 1.2 s and the first burst of clicks after 2 s.
        _nextClick = 0.05;
        _nextPop = 1.2;
        _nextBurst = 2.0;
    }

    /// <summary>
    /// Sample an exponentially distributed random gap with the given mean (seconds), using inverse-transform
    /// sampling: if U is uniform in [0,1) then -mean * ln(1 - U) is exponential with that mean.
    /// (1 - U is used instead of U so the logarithm never sees 0.) Exponential gaps = events occur "at random"
    /// with no memory, giving the irregular rhythm of real crackling instead of a metronome.
    /// </summary>
    private double Exp(double mean) => -mean * Math.Log(1.0 - _rng.NextDouble());

    private float Rand() => (float)_rng.NextDouble();

    /// <summary>Start a new voice in the first free pool slot.</summary>
    /// <param name="decayMs">
    /// Time constant of the envelope in milliseconds: the time for amplitude to fall to 1/e (about 37%).
    /// For a damped sine this sets how long the click "rings".
    /// </param>
    /// <param name="amp1">Amplitude of the main tone.</param>
    /// <param name="freq1">Frequency of the main tone in Hz.</param>
    /// <param name="amp2">Amplitude of the second tone (0 = none).</param>
    /// <param name="freq2">Frequency of the second tone in Hz.</param>
    /// <param name="noiseAmp">Amplitude of the low-passed noise that adds "grain" to the click.</param>
    /// <param name="noiseLp">Brightness of that noise (0.05 is dull, about 400 Hz; 0.25 is about 1.7 kHz).</param>
    private void Spawn(float decayMs, float amp1, float freq1, float amp2 = 0, float freq2 = 0, float noiseAmp = 0, float noiseLp = 0.1f)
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
                Amp = noiseAmp,
                // An envelope A[n] = A0 * d^n has time constant tau = -1 / ln(d) samples.
                // Solving for d with tau = decayMs * 0.001 * SampleRate gives d = exp(-1 / tau).
                Decay = MathF.Exp(-1f / (decayMs * 0.001f * SampleRate)),
                NoiseLp = noiseLp,
                Pan = Rand(),   // random left/right position per event
                Freq1 = freq1,
                Amp1 = amp1,
                Freq2 = freq2,
                Amp2 = amp2,
            };
            return;
        }
    }

    /// <summary>One small click: a sine at 500 to 3000 Hz that dies in 1.5 to 6 ms, with a touch of dull noise.</summary>
    private void Click(float amp, float freq)
    {
        float decayMs = 1.5f + (4.5f * Rand());
        Spawn(decayMs, amp, freq, 0, 0, amp * 0.25f, 0.12f);
    }

    /// <summary>
    /// A pop: a low thump, a woody mid tone, and a short bright snap. Louder (strength near 1) pops are deeper and longer.
    /// </summary>
    private void Pop(float strength)
    {
        // Thump: 70 to 200 Hz, rings for about 25 to 60 ms, with a woody tone at 250 to 650 Hz on top.
        Spawn(25f + (35f * Rand()), 0.85f * strength, 70f + (130f * Rand()), 0.45f * strength, 250f + (400f * Rand()), 0.15f * strength, 0.06f);
        // Snap: the sharp start of the pop, 1.2 to 2.8 kHz, gone in 2.5 ms.
        Spawn(2.5f, 0.6f * strength, 1200f + (1600f * Rand()), 0, 0, 0.2f * strength, 0.2f);
    }

    /// <summary>Schedule a click to start <paramref name="delaySeconds"/> from the time <paramref name="now"/>.</summary>
    private void ScheduleClick(double now, double delaySeconds, float amp, float freq)
    {
        for (int i = 0; i < _queue.Length; i++)
        {
            if (!_queue[i].Used)
            {
                _queue[i] = new Scheduled { Time = now + delaySeconds, Amp = amp, Freq = freq, Used = true };
                return;
            }
        }
    }

    /// <summary>A random click frequency, biased towards the lower, warmer end: 500 Hz + 2500 Hz * U^1.6.</summary>
    private float ClickFreq() => 500f + (2500f * MathF.Pow(Rand(), 1.6f));

    /// <summary>
    /// Fill an interleaved stereo float buffer (L, R, L, R, ...). stereo.Length is therefore twice the
    /// number of sample frames.
    /// </summary>
    public void Generate(Span<float> stereo)
    {
        for (int n = 0; n < stereo.Length / 2; n++)
        {
            double t = _sample / (double)SampleRate;   // current time in seconds
            _sample++;

            // ---- schedule events: when the clock passes an event's time, fire it and pick the next time ----
            if (t >= _nextClick)
            {
                // A single click. Amplitude 0.05 + 0.30 * U^2: squaring U skews towards quiet clicks with an occasional
                // louder one, which is how real crackle sounds. Range 0.05 .. 0.35.
                Click(0.05f + (0.30f * Rand() * Rand()), ClickFreq());
                _nextClick = t + Exp(0.11);   // mean 110 ms between clicks, i.e. about 9 per second
            }

            if (t >= _nextBurst)
            {
                // A short run of 3 to 8 clicks spread over 60 to 250 ms, as a pocket of sap or steam lets go.
                int k = 3 + _rng.Next(6);
                double span = 0.06 + (0.19 * _rng.NextDouble());
                for (int j = 0; j < k; j++)
                {
                    ScheduleClick(t, span * _rng.NextDouble(), 0.08f + (0.20f * Rand()), ClickFreq());
                }

                _nextBurst = t + 1.0 + Exp(2.5);   // at least 1 s apart, on average 3.5 s
            }

            if (t >= _nextPop)
            {
                Pop(0.45f + (0.55f * Rand()));   // strength 0.45 (soft) .. 1.0 (loud)
                _nextPop = t + 0.9 + Exp(2.6);   // at least 0.9 s apart, on average 3.5 s
            }

            // Start any scheduled clicks that are now due.
            for (int i = 0; i < _queue.Length; i++)
            {
                if (_queue[i].Used && t >= _queue[i].Time)
                {
                    Click(_queue[i].Amp, _queue[i].Freq);
                    _queue[i].Used = false;
                }
            }

            // ---- warm roar ----
            float white = (Rand() * 2f) - 1f;   // white noise in [-1, 1)

            // Brown noise: a leaky integrator of white noise. Each step adds 2% of the new sample and divides by
            // 1.02 (leak), so low frequencies accumulate and the spectrum falls ~6 dB per octave, like a rumble.
            _brown = (_brown + (0.02f * white)) / 1.02f;

            // One-pole low-pass: y += a * (x - y), with cutoff fc = a * SampleRate / (2 pi).
            //   _low    a = 0.012 -> about 85 Hz   (the deep body of the flames)
            //   _body   a = 0.045 -> about 315 Hz  (warmth)
            //   _flutter a = 0.0009 -> about 6 Hz  (slow random wobble, used below to make the warmth flicker)
            _low += 0.012f * (white - _low);
            _body += 0.045f * (white - _body);
            _flutter += 0.0009f * (white - _flutter);

            // Swell: two slow sines (0.13 Hz and 0.37 times that rate, offset by 1 rad) multiplied together never
            // quite repeat. Their product lies in -1..1; 0.75 + 0.25 * product keeps the roar between 50% and 100%.
            _swellPhase += 2f * MathF.PI * 0.13f / SampleRate;
            float swell = 0.75f + (0.25f * MathF.Sin(_swellPhase) * MathF.Sin((_swellPhase * 0.37f) + 1f));

            // The flutter filter output is small (its variance falls as its cutoff drops), so scale it up (x 30) and
            // keep it between 0 and 1: the "body" band then breathes in and out a few times a second.
            float breathe = Math.Clamp(0.5f + (30f * _flutter), 0f, 1f);

            // Mix weights were tuned by ear: mostly deep rumble, some body, no hiss. The overall level (0.33)
            // keeps the roar well below the clicks and pops so they stay the main feature (the quiet floor between pops is about 20 dB below a loud pop).
            float roar = ((_brown * 1.4f) + (_low * 0.7f) + (_body * 0.9f * breathe)) * swell * 0.33f;

            float l = roar;
            float r = roar;   // the roar is centred (identical in both channels)

            // ---- add every active voice ----
            for (int i = 0; i < _voices.Length; i++)
            {
                ref var v = ref _voices[i];
                if (!v.Active)
                {
                    continue;
                }

                float s = 0f;

                // Damped sine waves: phase advances by 2*pi*f/SampleRate radians per sample, amplitude decays.
                v.Phase1 += 2f * MathF.PI * v.Freq1 / SampleRate;
                s += MathF.Sin(v.Phase1) * v.Amp1;
                if (v.Amp2 > 0.0005f)
                {
                    v.Phase2 += 2f * MathF.PI * v.Freq2 / SampleRate;
                    s += MathF.Sin(v.Phase2) * v.Amp2;
                }

                // Dull noise for grain: white noise through a one-pole low-pass.
                if (v.Amp > 0.0005f)
                {
                    float w = (Rand() * 2f) - 1f;
                    v.NoiseState += v.NoiseLp * (w - v.NoiseState);
                    s += v.NoiseState * v.Amp * 2.5f;   // 2.5 = make-up gain: the low-pass removes most of the noise energy
                }

                v.Amp1 *= v.Decay;   // exponential envelope
                v.Amp2 *= v.Decay;
                v.Amp *= v.Decay;
                if (v.Amp1 < 0.0005f && v.Amp2 < 0.0005f && v.Amp < 0.0005f)
                {
                    v.Active = false;   // below about -66 dBFS it is inaudible: free the slot
                }

                // Pan with a floor so neither side ever goes silent: left gain falls 1 -> 0.3 and right gain
                // rises 0.3 -> 1 as Pan goes 0 -> 1.
                l += s * (1 - (v.Pan * 0.7f));
                r += s * (0.3f + (v.Pan * 0.7f));
            }

            // Soft clip with tanh: roughly linear for small values, smoothly saturating towards +-1 for large
            // ones, so a loud pop never hard-clips (harsh) the output. 1.0 keeps the quiet detail unchanged.
            l = MathF.Tanh(l);
            r = MathF.Tanh(r);

            // Final gentle low-pass at about 5 kHz (a = 1 - exp(-2 pi 5000 / 44100) = 0.51): the last safeguard
            // against any bright edge. Real fire has very little energy up there.
            _outL += 0.51f * (l - _outL);
            _outR += 0.51f * (r - _outR);

            stereo[2 * n] = _outL * Volume;
            stereo[2 * n + 1] = _outR * Volume;
        }
    }
}
