namespace Fireplace;

/// <summary>
/// Renders a wood-burning fireplace entirely procedurally: a brick surround, wooden mantel,
/// stone hearth, a stack of logs with glowing embers, a heat-field flame simulation, rising
/// sparks, and flickering firelight on everything. Output is a small ARGB frame that the GPU
/// scales up to the screen, which keeps the CPU cost low on a Raspberry Pi 4.
/// </summary>
internal sealed class FireRenderer
{
    public readonly int W, H;
    public readonly uint[] Pixels;

    // Static scene, precomputed once.
    private readonly float[] _albR, _albG, _albB;   // surface colour
    private readonly float[] _light;                // how strongly the fire lights this pixel
    private readonly float[] _fireVis;              // how visible flames are here (0 outside the firebox)
    private readonly float[] _ember;                // glowing ember mask on logs and coals
    private readonly float[] _pulseA, _pulseB;      // noise used to make embers breathe

    // Flame simulation.
    private readonly float[] _heat, _glow, _tmp;
    private readonly float[] _cool;
    private readonly int _coolH;
    private readonly int[] _sourceY;
    private readonly float[] _sourceStrength;
    private readonly int _ox0, _ox1, _oy0, _oy1;
    private readonly float _cx, _cy;

    private readonly float[] _lutR = new float[256], _lutG = new float[256], _lutB = new float[256];

    private readonly Random _rng = new(1234);
    private int _scroll;
    private int _tick;
    private float _flicker = 1f, _heatAvg = 0.2f;

    private struct Spark { public float X, Y, Vx, Vy, Life, MaxLife; }
    private readonly List<Spark> _sparks = new();
    private int _pendingBurst;

    public float Brightness { get; set; } = 1f;

    private readonly record struct Log(float X0, float Y0, float X1, float Y1, float R, int Seed);

    public FireRenderer(int width, int height)
    {
        W = width; H = height;
        int n = W * H;
        Pixels = new uint[n];
        _albR = new float[n]; _albG = new float[n]; _albB = new float[n];
        _light = new float[n]; _fireVis = new float[n]; _ember = new float[n];
        _pulseA = new float[n]; _pulseB = new float[n];
        _heat = new float[n]; _glow = new float[n]; _tmp = new float[n];
        _sourceY = new int[W];
        _sourceStrength = new float[W];

        _ox0 = (int)(W * 0.15f); _ox1 = (int)(W * 0.85f);
        _oy0 = (int)(H * 0.17f); _oy1 = (int)(H * 0.86f);
        _cx = (_ox0 + _ox1) * 0.5f;
        _cy = _oy0 + (_oy1 - _oy0) * 0.62f;

        _coolH = H * 3;
        _cool = new float[W * _coolH];

        BuildPalette();
        BuildScene();
        BuildCoolingMap();
    }

    /// <summary>Called by the audio side when a loud pop happens, so sparks fly with the sound.</summary>
    public void Pop(float strength) => Interlocked.Add(ref _pendingBurst, 4 + (int)(strength * 14));

    // ------------------------------------------------------------------ scene

    private void BuildPalette()
    {
        // heat -> flame colour (premultiplied, additive)
        (float h, float r, float g, float b)[] stops =
        {
            (0.00f, 0.00f, 0.00f, 0.00f),
            (0.10f, 0.10f, 0.01f, 0.00f),
            (0.25f, 0.55f, 0.08f, 0.01f),
            (0.42f, 0.95f, 0.28f, 0.03f),
            (0.60f, 1.00f, 0.52f, 0.10f),
            (0.78f, 1.00f, 0.75f, 0.30f),
            (1.00f, 1.00f, 0.95f, 0.75f),
        };
        for (int i = 0; i < 256; i++)
        {
            float h = i / 255f;
            int s = 0;
            while (s < stops.Length - 2 && h > stops[s + 1].h) s++;
            var a = stops[s]; var b = stops[s + 1];
            float t = Math.Clamp((h - a.h) / (b.h - a.h), 0, 1);
            _lutR[i] = a.r + (b.r - a.r) * t;
            _lutG[i] = a.g + (b.g - a.g) * t;
            _lutB[i] = a.b + (b.b - a.b) * t;
        }
    }

    private void BuildScene()
    {
        float ow = _ox1 - _ox0, oh = _oy1 - _oy0;
        Log[] logs =
        {
            // front-left, front-right, then the top log resting behind them
            new(_ox0 + ow * 0.10f, _oy0 + oh * 0.86f, _ox0 + ow * 0.58f, _oy0 + oh * 0.80f, oh * 0.075f, 11),
            new(_ox0 + ow * 0.44f, _oy0 + oh * 0.80f, _ox0 + ow * 0.91f, _oy0 + oh * 0.87f, oh * 0.072f, 23),
            new(_ox0 + ow * 0.22f, _oy0 + oh * 0.69f, _ox0 + ow * 0.79f, _oy0 + oh * 0.66f, oh * 0.066f, 37),
        };

        int mantelBottom = (int)(H * 0.11f);
        int lintelTop = _oy0 - Math.Max(2, H / 60);
        int coalTop = _oy0 + (int)(oh * 0.85f);
        int grateY = _oy0 + (int)(oh * 0.93f);

        for (int y = 0; y < H; y++)
        for (int x = 0; x < W; x++)
        {
            int i = y * W + x;
            float r, g, b, light, vis = 0, ember = 0;
            float dx = (x - _cx) / H, dy = (y - _cy) / H;
            float dist = MathF.Sqrt(dx * dx + dy * dy);

            bool inOpening = x >= _ox0 && x < _ox1 && y >= _oy0 && y < _oy1;

            if (y < mantelBottom)
            {
                // wooden mantel beam with grain
                float grain = Noise.Fbm(x * 0.02f, y * 0.35f, 5);
                float stripe = 0.5f + 0.5f * MathF.Sin(x * 0.04f + grain * 14f);
                float k = 0.7f + 0.3f * stripe + 0.15f * Noise.Rand(x, y, 9);
                r = 0.32f * k; g = 0.18f * k; b = 0.09f * k;
                if (y >= mantelBottom - 2) { r *= 0.4f; g *= 0.4f; b *= 0.4f; }
                if (y < 2) { r *= 1.3f; g *= 1.3f; b *= 1.3f; }
                light = 0.7f * MathF.Exp(-dist * 2.6f);
            }
            else if (y >= _oy1)
            {
                // stone hearth slab
                int slab = (x + (y / 25) * 37) / Math.Max(8, W / 6);
                bool seam = (x + (y / 25) * 37) % Math.Max(8, W / 6) == 0 || y == _oy1;
                float k = 0.8f + 0.25f * Noise.Fbm(x * 0.08f, y * 0.08f, 71) + 0.12f * Noise.Rand(slab, 0, 3);
                r = 0.40f * k; g = 0.37f * k; b = 0.34f * k;
                if (seam) { r *= 0.5f; g *= 0.5f; b *= 0.5f; }
                if (y < _oy1 + 2) { r *= 0.6f; g *= 0.6f; b *= 0.6f; }
                light = 1.1f * MathF.Exp(-dist * 2.4f);
            }
            else if (!inOpening)
            {
                if (y >= lintelTop && y < _oy0 && x >= _ox0 - 3 && x < _ox1 + 3)
                {
                    // iron lintel above the opening
                    float k = 0.8f + 0.4f * Noise.Rand(x, y, 2);
                    r = 0.09f * k; g = 0.08f * k; b = 0.08f * k;
                    light = 0.5f;
                }
                else
                {
                    Brick(x, y, 18, 7, 0, out r, out g, out b);
                    light = 0.85f * MathF.Exp(-dist * 2.9f);
                    // soot and shadow hugging the opening edges
                    float edge = MathF.Min(MathF.Min(MathF.Abs(x - _ox0), MathF.Abs(x - _ox1)), MathF.Abs(y - _oy0));
                    if (y < _oy1 && x > _ox0 - 8 && x < _ox1 + 8)
                    {
                        float s = Noise.SmoothStep(0, 7, edge);
                        r *= 0.5f + 0.5f * s; g *= 0.5f + 0.5f * s; b *= 0.5f + 0.5f * s;
                    }
                }
            }
            else
            {
                // firebox interior: sooty firebrick back wall
                Brick(x, y, 22, 8, 100, out r, out g, out b);
                float fy = (y - _oy0) / oh;
                float soot = 0.25f + 0.55f * Noise.SmoothStep(0.0f, 0.9f, fy);
                soot *= 0.75f + 0.5f * Noise.Fbm(x * 0.05f, y * 0.03f, 44);
                r *= soot; g *= soot; b *= soot;
                // darker toward the side walls to give depth
                float fx = (x - _ox0) / ow;
                float side = Noise.SmoothStep(0, 0.12f, fx) * Noise.SmoothStep(0, 0.12f, 1 - fx);
                float top = Noise.SmoothStep(0, 0.10f, fy);
                float depth = 0.35f + 0.65f * side * top;
                r *= depth; g *= depth; b *= depth;
                light = 1.25f * MathF.Exp(-dist * 2.2f);
                vis = 1;

                // bed of coals under the logs
                if (y >= coalTop && fx > 0.06f && fx < 0.94f)
                {
                    float c = Noise.Fbm(x * 0.25f, y * 0.35f, 88);
                    float lump = Noise.SmoothStep(0.35f, 0.75f, c);
                    r = 0.10f * lump + 0.03f; g = 0.07f * lump + 0.02f; b = 0.05f * lump + 0.02f;
                    float centre = MathF.Sin(MathF.PI * Math.Clamp((fx - 0.06f) / 0.88f, 0, 1));
                    ember = (0.25f + 0.75f * Noise.SmoothStep(0.45f, 0.8f, c)) * (0.35f + 0.65f * centre);
                    light = 0.4f;
                }

                // grate
                bool bar = MathF.Abs(y - grateY) <= 1 && fx > 0.08f && fx < 0.92f;
                bool leg = y > grateY && (MathF.Abs(fx - 0.2f) < 0.012f || MathF.Abs(fx - 0.8f) < 0.012f);
                if (bar || leg)
                {
                    r = 0.05f; g = 0.045f; b = 0.045f;
                    light = 0.35f; ember *= 0.15f; vis = 0.5f;
                }

                // logs (first hit wins, so the list order is front to back)
                foreach (var log in logs)
                {
                    if (ShadeLog(log, x, y, out var lr, out var lg, out var lb, out var ll, out var le))
                    {
                        r = lr; g = lg; b = lb; light = ll; ember = le; vis = 0.3f;
                        break;
                    }
                }
            }

            _albR[i] = r; _albG[i] = g; _albB[i] = b;
            _light[i] = light;
            _fireVis[i] = vis;
            _ember[i] = ember;
            _pulseA[i] = Noise.Value(x * 0.09f, y * 0.12f, 501);
            _pulseB[i] = Noise.Value(x * 0.05f, y * 0.20f, 777);
        }

        // Flame sources: just below the top edge of the log stack, so flames rise from behind the logs.
        for (int x = 0; x < W; x++)
        {
            _sourceY[x] = -1;
            if (x < _ox0 + 2 || x >= _ox1 - 2) continue;
            float fx = (x - _ox0) / ow;
            int top = -1;
            for (int y = _oy0; y < _oy1; y++)
            {
                if (_fireVis[y * W + x] == 0.3f) { top = y; break; }
            }
            if (top >= 0)
            {
                _sourceY[x] = top + 3;
                _sourceStrength[x] = 0.55f + 0.45f * MathF.Sin(MathF.PI * fx);
            }
            else if (fx > 0.06f && fx < 0.94f)
            {
                _sourceY[x] = coalTop + 1;
                _sourceStrength[x] = 0.35f;
            }
        }
    }

    private static void Brick(int x, int y, int bw, int bh, int seed, out float r, out float g, out float b)
    {
        int row = y / bh;
        int off = (row & 1) * (bw / 2);
        int col = (x + off) / bw;
        bool mortar = (x + off) % bw == 0 || y % bh == 0;
        if (mortar)
        {
            float m = 0.28f + 0.06f * Noise.Rand(x, y, seed + 1);
            r = m; g = m * 0.95f; b = m * 0.88f;
            return;
        }
        float tone = 0.7f + 0.5f * Noise.Rand(col, row, seed + 2);
        float hue = Noise.Rand(col, row, seed + 3);
        float detail = 0.85f + 0.3f * Noise.Fbm(x * 0.3f, y * 0.3f, seed + 4, 3);
        r = (0.45f + 0.08f * hue) * tone * detail;
        g = (0.20f + 0.04f * hue) * tone * detail;
        b = (0.13f + 0.02f * hue) * tone * detail;
    }

    private static bool ShadeLog(Log L, int px, int py, out float r, out float g, out float b, out float light, out float ember)
    {
        r = g = b = light = ember = 0;
        float ax = L.X1 - L.X0, ay = L.Y1 - L.Y0;
        float len = MathF.Sqrt(ax * ax + ay * ay);
        float ux = ax / len, uy = ay / len;
        float qx = px - L.X0, qy = py - L.Y0;
        float along = qx * ux + qy * uy;               // distance along the log
        float perp = -qx * uy + qy * ux;               // signed distance across (positive = below)
        float t = along / len;

        if (t >= 0 && t <= 1)
        {
            if (MathF.Abs(perp) > L.R) return false;
            float v = perp / L.R;                      // -1 top .. 1 bottom
            float cyl = MathF.Sqrt(MathF.Max(0, 1 - v * v));
            float bark = 0.55f + 0.9f * Noise.Fbm(along * 0.12f, v * 3.5f, L.Seed, 4);
            float ridges = 0.85f + 0.15f * MathF.Sin(v * 9f + Noise.Value(along * 0.2f, 0, L.Seed) * 4f);
            float shade = (0.35f + 0.65f * cyl) * bark * ridges;
            float charred = 0.55f + 0.45f * Noise.SmoothStep(0.2f, -0.6f, v); // underside more charred
            r = 0.20f * shade * charred; g = 0.12f * shade * charred; b = 0.07f * shade * charred;

            // top rim catches light from the flames behind
            light = 0.25f + 1.1f * Noise.SmoothStep(-0.55f, -0.95f, v);

            float n = Noise.Fbm(along * 0.09f, v * 2.2f, L.Seed + 7, 4);
            float crack = 1 - Noise.SmoothStep(0.0f, 0.045f, MathF.Abs(n - 0.5f));
            float lower = Noise.SmoothStep(-0.3f, 0.95f, v);
            float endFade = Noise.SmoothStep(0, 0.12f, t) * Noise.SmoothStep(0, 0.12f, 1 - t);
            ember = (crack * (0.2f + 0.8f * lower) + 0.55f * Noise.SmoothStep(0.6f, 1.0f, v)) * (0.3f + 0.7f * endFade);
            return true;
        }

        // round cut end with growth rings
        float ex = t < 0 ? L.X0 : L.X1, ey = t < 0 ? L.Y0 : L.Y1;
        float d = MathF.Sqrt((px - ex) * (px - ex) + (py - ey) * (py - ey));
        if (d > L.R) return false;
        float rings = 0.8f + 0.2f * MathF.Sin(d * 1.6f + Noise.Value(px * 0.3f, py * 0.3f, L.Seed) * 2f);
        float edge = d > L.R * 0.85f ? 0.45f : 1f;    // bark ring around the cut
        r = 0.42f * rings * edge; g = 0.28f * rings * edge; b = 0.16f * rings * edge;
        light = 0.45f;
        ember = 0.15f * Noise.SmoothStep(0.5f, 1f, d / L.R);
        return true;
    }

    private void BuildCoolingMap()
    {
        // Smooth noise scrolled upward each frame: where it is high the flame dies, which
        // carves the heat field into licking tongues.
        for (int y = 0; y < _coolH; y++)
        for (int x = 0; x < W; x++)
        {
            float n = Noise.Fbm(x * 0.10f, y * 0.07f, 909, 3);
            float m = Noise.Value(x * 0.035f, y * 0.025f, 919);
            float c = 0.004f + 0.030f * MathF.Pow(n, 2.2f) * (0.6f + 0.8f * m);
            _cool[y * W + x] = c;
        }
        // make the vertical wrap seamless by blending the last rows into the first ones
        int blend = H / 2;
        for (int k = 0; k < blend; k++)
        {
            float t = k / (float)blend;
            int yDst = _coolH - blend + k;
            for (int x = 0; x < W; x++)
                _cool[yDst * W + x] = _cool[yDst * W + x] * (1 - t) + _cool[k * W + x] * t;
        }
    }

    // ------------------------------------------------------------------ simulation

    /// <summary>Advance the flames by one fixed step (the app runs 30 steps per second).</summary>
    public void Step(float time)
    {
        _tick++;
        _scroll = (_scroll + 2) % _coolH;

        float sumSrc = 0; int nSrc = 0;
        for (int x = 0; x < W; x++)
        {
            int sy = _sourceY[x];
            if (sy < 0) continue;
            float col = 0.45f + 0.55f * Noise.Value(x * 0.06f, time * 0.9f, 313);
            float gust = 0.8f + 0.2f * Noise.Value(time * 0.35f, 0, 41);
            float s = _sourceStrength[x] * col * gust;
            for (int k = 0; k < 3; k++)
            {
                int y = sy + k;
                if (y >= H) break;
                float v = s * (0.75f + 0.25f * (float)_rng.NextDouble());
                _heat[y * W + x] = v;
                sumSrc += v; nSrc++;
            }
        }
        // occasional flare-ups
        if (_rng.NextDouble() < 0.25)
        {
            int x0 = _ox0 + _rng.Next(Math.Max(1, _ox1 - _ox0));
            int w = 2 + _rng.Next(5);
            for (int x = x0; x < Math.Min(_ox1, x0 + w); x++)
                if (_sourceY[x] >= 0) _heat[_sourceY[x] * W + x] = 1f;
        }

        // propagate heat upward with a little sideways drift
        for (int y = _oy0; y < _oy1 - 2; y++)
        {
            int drift = (int)MathF.Round((Noise.Value(y * 0.04f, time * 0.6f, 55) - 0.5f) * 2.2f);
            int cy = (y + _scroll) % _coolH;
            int row = y * W, below = (y + 1) * W, below2 = (y + 2) * W, coolRow = cy * W;
            for (int x = _ox0 + 2; x < _ox1 - 2; x++)
            {
                if (y >= _sourceY[x] && _sourceY[x] >= 0) continue;
                int xs = Math.Clamp(x + drift, _ox0 + 1, _ox1 - 2);
                float h = (_heat[below + xs - 1] + _heat[below + xs] + _heat[below + xs + 1] + _heat[below2 + x]) * 0.25f;
                h -= _cool[coolRow + x];
                _heat[row + x] = h > 0 ? h : 0;
            }
        }

        // soft glow: blurred heat (two box passes)
        BoxBlurH(_heat, _tmp, 6);
        BoxBlurV(_tmp, _glow, 6);

        // firelight flicker follows how much fire there is right now
        float avg = nSrc > 0 ? sumSrc / nSrc : 0;
        _heatAvg += (avg - _heatAvg) * 0.02f;
        float target = 0.80f + 0.55f * (avg / MathF.Max(0.05f, _heatAvg) - 1f) + 0.08f * ((float)_rng.NextDouble() - 0.5f);
        _flicker += (Math.Clamp(target, 0.55f, 1.25f) - _flicker) * 0.35f;

        StepSparks(1f / 30f);
    }

    private void BoxBlurH(float[] src, float[] dst, int r)
    {
        float inv = 1f / (2 * r + 1);
        for (int y = _oy0; y < _oy1; y++)
        {
            int row = y * W;
            float acc = 0;
            for (int x = _ox0 - r; x <= _ox0 + r; x++) acc += src[row + Math.Clamp(x, _ox0, _ox1 - 1)];
            for (int x = _ox0; x < _ox1; x++)
            {
                dst[row + x] = acc * inv;
                acc += src[row + Math.Min(x + r + 1, _ox1 - 1)] - src[row + Math.Max(x - r, _ox0)];
            }
        }
    }

    private void BoxBlurV(float[] src, float[] dst, int r)
    {
        float inv = 1f / (2 * r + 1);
        for (int x = _ox0; x < _ox1; x++)
        {
            float acc = 0;
            for (int y = _oy0 - r; y <= _oy0 + r; y++) acc += src[Math.Clamp(y, _oy0, _oy1 - 1) * W + x];
            for (int y = _oy0; y < _oy1; y++)
            {
                dst[y * W + x] = acc * inv;
                acc += src[Math.Min(y + r + 1, _oy1 - 1) * W + x] - src[Math.Max(y - r, _oy0) * W + x];
            }
        }
    }

    private void StepSparks(float dt)
    {
        int burst = Interlocked.Exchange(ref _pendingBurst, 0);
        int spawn = burst + (_rng.NextDouble() < 0.12 ? 1 : 0);
        int burstX = _ox0 + (int)((_ox1 - _ox0) * (0.25 + 0.5 * _rng.NextDouble()));
        for (int k = 0; k < spawn && _sparks.Count < 300; k++)
        {
            int x = burst > 0 ? Math.Clamp(burstX + _rng.Next(-12, 13), _ox0 + 4, _ox1 - 5)
                              : _ox0 + 4 + _rng.Next(_ox1 - _ox0 - 8);
            if (_sourceY[x] < 0) continue;
            float life = 0.8f + 1.8f * (float)_rng.NextDouble();
            _sparks.Add(new Spark
            {
                X = x, Y = _sourceY[x] - 2,
                Vx = ((float)_rng.NextDouble() - 0.5f) * (burst > 0 ? 70 : 20),
                Vy = -(35 + 70 * (float)_rng.NextDouble()) * (burst > 0 ? 1.4f : 1f) * H / 270f,
                Life = life, MaxLife = life,
            });
        }
        for (int i = _sparks.Count - 1; i >= 0; i--)
        {
            var s = _sparks[i];
            s.Life -= dt;
            s.Vx += ((float)_rng.NextDouble() - 0.5f) * 60f * dt;
            s.Vx *= 1 - 1.5f * dt;
            s.Vy *= 1 - 0.6f * dt;
            s.Vy -= 8f * dt;
            s.X += s.Vx * dt; s.Y += s.Vy * dt;
            if (s.Life <= 0 || s.Y < _oy0 - 4 || s.X < _ox0 || s.X >= _ox1) _sparks.RemoveAt(i);
            else _sparks[i] = s;
        }
    }

    // ------------------------------------------------------------------ compose

    /// <summary>Compose the frame. Rows are split across cores; the Pi 4 has four.</summary>
    public void Render(float time)
    {
        int sa = (int)(time * 2.5f) % W, sb = (int)(time * 1.7f) % W;
        float flick = _flicker * Brightness;
        const float ambient = 0.035f;

        Parallel.For(0, H, y =>
        {
            int row = y * W;
            int rowA = row, rowB = row;
            for (int x = 0; x < W; x++)
            {
                int i = row + x;
                float lit = ambient + flick * _light[i];
                float r = _albR[i] * lit, g = _albG[i] * lit, b = _albB[i] * lit;

                float e = _ember[i];
                if (e > 0)
                {
                    float p = _pulseA[rowA + (x + sa) % W] * _pulseB[rowB + (x + W - sb) % W];
                    float k = e * (0.25f + 1.6f * p) * (0.75f + 0.25f * _flicker) * Brightness;
                    r += 1.00f * k; g += 0.30f * k; b += 0.04f * k;
                }

                float vis = _fireVis[i];
                if (vis > 0)
                {
                    float h = _heat[i];
                    int li = (int)(Math.Clamp(h * 1.15f, 0f, 1f) * 255f);
                    float f = vis * Brightness;
                    float gl = _glow[i] * 0.45f * Brightness;
                    r += _lutR[li] * f + gl * 0.9f;
                    g += _lutG[li] * f + gl * 0.32f;
                    b += _lutB[li] * f + gl * 0.06f;
                }

                Pixels[i] = Pack(r, g, b);
            }
        });

        foreach (var s in _sparks)
        {
            int x = (int)s.X, y = (int)s.Y;
            if (x < 1 || y < 1 || x >= W - 1 || y >= H - 1) continue;
            float a = s.Life / s.MaxLife * Brightness;
            AddPixel(x, y, 1.0f * a, 0.65f * a, 0.25f * a);
            float h = 0.35f * a;
            AddPixel(x + 1, y, h, h * 0.4f, 0); AddPixel(x - 1, y, h, h * 0.4f, 0);
            AddPixel(x, y + 1, h, h * 0.4f, 0); AddPixel(x, y - 1, h, h * 0.4f, 0);
        }
    }

    private void AddPixel(int x, int y, float r, float g, float b)
    {
        uint p = Pixels[y * W + x];
        float pr = ((p >> 16) & 0xFF) / 255f, pg = ((p >> 8) & 0xFF) / 255f, pb = (p & 0xFF) / 255f;
        Pixels[y * W + x] = PackRaw(pr + r, pg + g, pb + b);
    }

    private static uint Pack(float r, float g, float b)
    {
        // gentle filmic shoulder so bright flame cores roll off instead of clipping
        r = 1 - MathF.Exp(-1.6f * r);
        g = 1 - MathF.Exp(-1.6f * g);
        b = 1 - MathF.Exp(-1.6f * b);
        return PackRaw(r, g, b);
    }

    private static uint PackRaw(float r, float g, float b)
    {
        uint R = (uint)(Math.Clamp(r, 0f, 1f) * 255f + 0.5f);
        uint G = (uint)(Math.Clamp(g, 0f, 1f) * 255f + 0.5f);
        uint B = (uint)(Math.Clamp(b, 0f, 1f) * 255f + 0.5f);
        return 0xFF000000u | (R << 16) | (G << 8) | B;
    }
}
