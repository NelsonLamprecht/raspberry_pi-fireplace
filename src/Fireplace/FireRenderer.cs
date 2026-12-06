namespace Fireplace;

/// <summary>
/// Renders a wood-burning fireplace entirely procedurally: a brick surround, wooden mantel,
/// stone hearth, a stack of logs with glowing embers, a heat-field flame simulation, rising
/// sparks, and flickering firelight on everything. Output is a small ARGB frame that the GPU
/// scales up to the screen, which keeps the CPU cost low on a Raspberry Pi 4.
///
/// Overview of the technique
///   1. BuildScene (once): every static surface is baked into per-pixel arrays: albedo colour (_albR/G/B),
///      how strongly firelight reaches it (_light), where flames are visible (_fireVis) and where things glow (_ember).
///   2. Step (30x per second): a classic "fire effect" cellular simulation. Heat is injected along the top of the
///      logs, then each cell becomes the average of the cells below it minus a cooling amount taken from a scrolling
///      noise map. Hot columns reach high; cooled ones die early, making licking tongues.
///   3. Render (every display frame): colour = albedo x (ambient + flicker x light) + embers + flame colour looked up
///      from the heat value + soft glow, tone-mapped to 8 bits.
///
/// Coordinates: (0,0) is the top-left of the frame, x grows right, y grows DOWN. Arrays are row-major: index = y * W + x.
/// Colours are floats where 0 = black and 1 = full brightness (they may exceed 1 before tone mapping).
/// </summary>
internal sealed class FireRenderer
{
    public readonly int W, H;
    /// <summary>The finished frame in ARGB8888 (0xAARRGGBB), uploaded to the GPU every frame.</summary>
    public readonly uint[] Pixels;

    // ---- Static scene, precomputed once (see BuildScene) ----
    private readonly float[] _albR, _albG, _albB;   // surface colour (albedo) under neutral light
    private readonly float[] _light;                // how strongly the fire lights this pixel (0 = unlit, ~1.25 = right next to the fire)
    private readonly float[] _fireVis;              // how visible flames are here: 0 outside the firebox, 1 on the back wall, 0.3 on logs, 0.5 on grate
    private readonly float[] _ember;                // glowing ember mask on logs and coals (0..1)
    private readonly float[] _pulseA, _pulseB;      // two noise fields scrolled against each other so embers "breathe"

    // ---- Flame simulation state ----
    /// <summary>_heat: the heat field (0..1). _glow: a blurred copy used for soft light bloom. _tmp: scratch buffer for the two-pass blur.</summary>
    private readonly float[] _heat, _glow, _tmp;
    /// <summary>Cooling map: a tall tile of smooth noise (3 screens high so the scroll does not visibly repeat), W wide. Each entry is how much heat is lost at that spot.</summary>
    private readonly float[] _cool;
    private readonly int _coolH;
    /// <summary>For each column x: the row where fuel burns (top edge of the logs, or the coals), or -1 where there is no fire (outside the firebox).</summary>
    private readonly int[] _sourceY;
    /// <summary>For each column: relative fuel strength 0..1 (strongest in the middle, so flames are tallest in the centre).</summary>
    private readonly float[] _sourceStrength;
    /// <summary>Firebox opening in pixels: x from _ox0 to _ox1, y from _oy0 to _oy1.</summary>
    private readonly int _ox0, _ox1, _oy0, _oy1;
    /// <summary>Centre of the fire; light falls off with distance from here.</summary>
    private readonly float _cx, _cy;

    /// <summary>Flame colour lookup tables indexed by heat 0..255 (built in BuildPalette): avoids per-pixel interpolation.</summary>
    private readonly float[] _lutR = new float[256], _lutG = new float[256], _lutB = new float[256];

    /// <summary>Fixed seed (1234) = identical flame behaviour on every run, which makes screenshots reproducible.</summary>
    private readonly Random _rng = new(1234);
    /// <summary>How many rows the cooling map has scrolled; wraps at _coolH.</summary>
    private int _scroll;
    private int _tick;
    /// <summary>_flicker: current firelight brightness multiplier (~0.55..1.25). _heatAvg: slow average fuel level, used to detect surges.</summary>
    private float _flicker = 1f, _heatAvg = 0.2f;

    /// <summary>A flying ember. Position (X,Y) in pixels, velocity (Vx,Vy) in pixels per second, remaining life in seconds.</summary>
    private struct Spark
    {
        public float X, Y, Vx, Vy, Life, MaxLife;
    }
    private readonly List<Spark> _sparks = new();
    /// <summary>Sparks requested by audio pops; written from Pop() with Interlocked and consumed in StepSparks.</summary>
    private int _pendingBurst;

    /// <summary>Global brightness multiplier (1 = normal). Public so a future dimmer/night mode can lower it.</summary>
    public float Brightness { get; set; } = 1f;

    /// <summary>A log is a capsule from (X0,Y0) to (X1,Y1) with radius R pixels. Seed varies its bark texture.</summary>
    private readonly record struct Log(float X0, float Y0, float X1, float Y1, float R, int Seed);

    public FireRenderer(int width, int height)
    {
        W = width;
        H = height;
        int n = W * H;
        Pixels = new uint[n];
        _albR = new float[n];
        _albG = new float[n];
        _albB = new float[n];
        _light = new float[n];
        _fireVis = new float[n];
        _ember = new float[n];
        _pulseA = new float[n];
        _pulseB = new float[n];
        _heat = new float[n];
        _glow = new float[n];
        _tmp = new float[n];
        _sourceY = new int[W];
        _sourceStrength = new float[W];

        // Firebox opening as fractions of the frame: x from 15% to 85% of the width, y from 17% to 86% of the height.
        // (Mantel occupies the top ~11%, the hearth slab the bottom ~14%.)
        _ox0 = (int)(W * 0.15f);
        _ox1 = (int)(W * 0.85f);
        _oy0 = (int)(H * 0.17f);
        _oy1 = (int)(H * 0.86f);
        _cx = (_ox0 + _ox1) * 0.5f;
        // The glow centre sits 62% of the way down the opening, near where the logs burn.
        _cy = _oy0 + (_oy1 - _oy0) * 0.62f;

        _coolH = H * 3;   // cooling map is 3 frames tall so it scrolls ~3 screens before repeating
        _cool = new float[W * _coolH];

        BuildPalette();
        BuildScene();
        BuildCoolingMap();
    }

    /// <summary>Called by the audio side when a loud pop happens, so sparks fly with the sound. strength is 0.4..1.0, giving 4+5 = 9 to 4+14 = 18 sparks.</summary>
    public void Pop(float strength) => Interlocked.Add(ref _pendingBurst, 4 + (int)(strength * 14));

    // ------------------------------------------------------------------ scene

    private void BuildPalette()
    {
        // Black-body-like flame ramp, "heat -> colour" (additive light, so black = transparent).
        // Each stop is (heat 0..1, red, green, blue). Reading from cold to hot:
        //   0.00 black -> 0.10 barely-there dark red -> 0.25 deep red -> 0.42 orange-red ->
        //   0.60 orange -> 0.78 yellow -> 1.00 pale yellow-white core.
        // Real flames follow this order because hotter soot glows from red to white.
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
            // Find the pair of stops surrounding h, then linearly interpolate between them.
            int s = 0;
            while (s < stops.Length - 2 && h > stops[s + 1].h)
            {
                s++;
            }

            var a = stops[s];
            var b = stops[s + 1];
            float t = Math.Clamp((h - a.h) / (b.h - a.h), 0, 1);
            _lutR[i] = a.r + (b.r - a.r) * t;
            _lutG[i] = a.g + (b.g - a.g) * t;
            _lutB[i] = a.b + (b.b - a.b) * t;
        }
    }

    private void BuildScene()
    {
        float ow = _ox1 - _ox0, oh = _oy1 - _oy0;   // opening width and height in pixels
        // Three logs as capsules, given as fractions (0..1) of the opening: x from left, y from top.
        // The two front logs overlap slightly, the third rests on top and slightly behind. Radius is ~7% of the
        // opening height. Seeds (11, 23, 37) are arbitrary primes so each log has its own grain.
        Log[] logs =
        {
            // front-left, front-right, then the top log resting behind them
            new(_ox0 + ow * 0.10f, _oy0 + oh * 0.86f, _ox0 + ow * 0.58f, _oy0 + oh * 0.80f, oh * 0.075f, 11),
            new(_ox0 + ow * 0.44f, _oy0 + oh * 0.80f, _ox0 + ow * 0.91f, _oy0 + oh * 0.87f, oh * 0.072f, 23),
            new(_ox0 + ow * 0.22f, _oy0 + oh * 0.69f, _ox0 + ow * 0.79f, _oy0 + oh * 0.66f, oh * 0.066f, 37),
        };

        int mantelBottom = (int)(H * 0.11f);                 // wooden beam occupies the top 11% of the frame
        int lintelTop = _oy0 - Math.Max(2, H / 60);          // iron bar just above the opening, ~1.7% of H tall (minimum 2 px)
        int coalTop = _oy0 + (int)(oh * 0.85f);              // coal bed starts 85% of the way down the opening
        int grateY = _oy0 + (int)(oh * 0.93f);               // iron grate bar sits at 93%

        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                int i = y * W + x;
                float r, g, b, light, vis = 0, ember = 0;
                // Offset from the fire centre, normalised by the frame HEIGHT (not width) so falloff is round, not oval.
                float dx = (x - _cx) / H, dy = (y - _cy) / H;
                float dist = MathF.Sqrt(dx * dx + dy * dy);

                bool inOpening = x >= _ox0 && x < _ox1 && y >= _oy0 && y < _oy1;

                if (y < mantelBottom)
                {
                    // Wooden mantel beam with grain. Grain = sine stripes along x whose phase is bent by smooth noise
                    // (x*0.04 gives ~157 px stripe period; noise*14 rad warps them). Noise is stretched along y
                    // (0.35) and compressed along x (0.02) so the grain runs horizontally.
                    float grain = Noise.Fbm(x * 0.02f, y * 0.35f, 5);
                    float stripe = 0.5f + 0.5f * MathF.Sin(x * 0.04f + grain * 14f);
                    // 0.7 + 0.3*stripe: 70..100% brightness; + up to 15% per-pixel random speckle.
                    float k = 0.7f + 0.3f * stripe + 0.15f * Noise.Rand(x, y, 9);
                    // Warm brown (r:g:b = 0.32 : 0.18 : 0.09, about #52 2E 17).
                    r = 0.32f * k;
                    g = 0.18f * k;
                    b = 0.09f * k;
                    if (y >= mantelBottom - 2)
                    {
                        r *= 0.4f;
                        g *= 0.4f;
                        b *= 0.4f;
                    }   // 2 px dark shadow line under the beam
                    if (y < 2)
                    {
                        r *= 1.3f;
                        g *= 1.3f;
                        b *= 1.3f;
                    }                    // 2 px highlight on the top edge
                                         // Light falls off exponentially with distance: 0.7 * e^(-2.6 d). At d = 0.4 (about one third of a
                                         // screen) this is ~25% of the peak.
                    light = 0.7f * MathF.Exp(-dist * 2.6f);
                }
                else if (y >= _oy1)
                {
                    // Stone hearth slab: slabs ~W/6 pixels wide (minimum 8), in rows 25 px tall, each row shifted by 37 px
                    // (an arbitrary offset) so seams do not line up.
                    int slab = (x + (y / 25) * 37) / Math.Max(8, W / 6);
                    bool seam = (x + (y / 25) * 37) % Math.Max(8, W / 6) == 0 || y == _oy1;
                    // Stone tone: 0.8 base + up to 0.25 mottling + up to 0.12 per-slab variation.
                    float k = 0.8f + 0.25f * Noise.Fbm(x * 0.08f, y * 0.08f, 71) + 0.12f * Noise.Rand(slab, 0, 3);
                    r = 0.40f * k;
                    g = 0.37f * k;
                    b = 0.34f * k;     // warm grey
                    if (seam)
                    {
                        r *= 0.5f;
                        g *= 0.5f;
                        b *= 0.5f;
                    }  // seams are half as bright
                    if (y < _oy1 + 2)
                    {
                        r *= 0.6f;
                        g *= 0.6f;
                        b *= 0.6f;
                    }   // 2 px shadow right under the opening
                        // Hearth is closest to the fire, so it gets a stronger (1.1) and slightly wider (decay 2.4) glow.
                    light = 1.1f * MathF.Exp(-dist * 2.4f);
                }
                else if (!inOpening)
                {
                    if (y >= lintelTop && y < _oy0 && x >= _ox0 - 3 && x < _ox1 + 3)
                    {
                        // Iron lintel above the opening: very dark grey, random 0.8..1.2 speckle, extends 3 px past each side.
                        float k = 0.8f + 0.4f * Noise.Rand(x, y, 2);
                        r = 0.09f * k;
                        g = 0.08f * k;
                        b = 0.08f * k;
                        light = 0.5f;
                    }
                    else
                    {
                        // Brick surround: 18 x 7 px bricks.
                        Brick(x, y, 18, 7, 0, out r, out g, out b);
                        light = 0.85f * MathF.Exp(-dist * 2.9f);   // bricks are rougher, so a faster falloff (2.9)
                                                                   // Soot and shadow hugging the opening edges: darken within 7 px of the opening, down to 50%.
                        float edge = MathF.Min(MathF.Min(MathF.Abs(x - _ox0), MathF.Abs(x - _ox1)), MathF.Abs(y - _oy0));
                        if (y < _oy1 && x > _ox0 - 8 && x < _ox1 + 8)
                        {
                            float s = Noise.SmoothStep(0, 7, edge);
                            r *= 0.5f + 0.5f * s;
                            g *= 0.5f + 0.5f * s;
                            b *= 0.5f + 0.5f * s;
                        }
                    }
                }
                else
                {
                    // Firebox interior: sooty firebrick back wall (22 x 8 px bricks, different random seed 100).
                    Brick(x, y, 22, 8, 100, out r, out g, out b);
                    float fy = (y - _oy0) / oh;   // 0 at the top of the opening, 1 at the bottom
                                                  // Soot: 25% brightness at the top, rising to 80% (0.25 + 0.55) at the bottom, because the lower
                                                  // wall is nearer the flames and cleaner. Cloudy noise modulates it (0.75..1.25).
                    float soot = 0.25f + 0.55f * Noise.SmoothStep(0.0f, 0.9f, fy);
                    soot *= 0.75f + 0.5f * Noise.Fbm(x * 0.05f, y * 0.03f, 44);
                    r *= soot;
                    g *= soot;
                    b *= soot;
                    // Darker toward the side walls and ceiling to give depth: fade over the outer 12% on the sides, 10% on top.
                    float fx = (x - _ox0) / ow;
                    float side = Noise.SmoothStep(0, 0.12f, fx) * Noise.SmoothStep(0, 0.12f, 1 - fx);
                    float top = Noise.SmoothStep(0, 0.10f, fy);
                    float depth = 0.35f + 0.65f * side * top;   // never darker than 35%
                    r *= depth;
                    g *= depth;
                    b *= depth;
                    light = 1.25f * MathF.Exp(-dist * 2.2f);    // brightest area in the scene, slowest falloff
                    vis = 1;                                    // flames are fully visible against the back wall

                    // Bed of coals under the logs (bottom 15% of the opening, inset 6% from each side).
                    if (y >= coalTop && fx > 0.06f && fx < 0.94f)
                    {
                        float c = Noise.Fbm(x * 0.25f, y * 0.35f, 88);
                        float lump = Noise.SmoothStep(0.35f, 0.75f, c);   // lumps where noise is high
                        r = 0.10f * lump + 0.03f;
                        g = 0.07f * lump + 0.02f;
                        b = 0.05f * lump + 0.02f;   // near-black charcoal
                                                    // sin(pi * u) with u = 0..1 across the bed: 0 at both ends, 1 in the middle, so coals glow most centrally.
                        float centre = MathF.Sin(MathF.PI * Math.Clamp((fx - 0.06f) / 0.88f, 0, 1));
                        ember = (0.25f + 0.75f * Noise.SmoothStep(0.45f, 0.8f, c)) * (0.35f + 0.65f * centre);
                        light = 0.4f;
                    }

                    // Grate: a 3 px tall bar (|y - grateY| <= 1) and two legs 2.4% of the opening wide (|fx - 0.2| < 0.012), at 20% and 80%.
                    bool bar = MathF.Abs(y - grateY) <= 1 && fx > 0.08f && fx < 0.92f;
                    bool leg = y > grateY && (MathF.Abs(fx - 0.2f) < 0.012f || MathF.Abs(fx - 0.8f) < 0.012f);
                    if (bar || leg)
                    {
                        r = 0.05f;
                        g = 0.045f;
                        b = 0.045f;       // near-black iron
                        light = 0.35f;
                        ember *= 0.15f;
                        vis = 0.5f;   // flames are half hidden behind the iron
                    }

                    // Logs (first hit wins, so the list order is front to back).
                    foreach (var log in logs)
                    {
                        if (ShadeLog(log, x, y, out var lr, out var lg, out var lb, out var ll, out var le))
                        {
                            r = lr;
                            g = lg;
                            b = lb;
                            light = ll;
                            ember = le;
                            // 0.3 = flames show only faintly in front of logs. NOTE: this exact value is also used below
                            // (== 0.3f) to find where each column's logs begin, so change both together.
                            vis = 0.3f;
                            break;
                        }
                    }
                }

                _albR[i] = r;
                _albG[i] = g;
                _albB[i] = b;
                _light[i] = light;
                _fireVis[i] = vis;
                _ember[i] = ember;
                // Two noise fields at different scales/seeds (501, 777); the ember glow is the product of one field and a
                // scrolled copy of the other, which makes bright patches drift and fade (see Render).
                _pulseA[i] = Noise.Value(x * 0.09f, y * 0.12f, 501);
                _pulseB[i] = Noise.Value(x * 0.05f, y * 0.20f, 777);
            }
        }

        // Flame sources: just below the top edge of the log stack, so flames rise from behind the logs.
        for (int x = 0; x < W; x++)
        {
            _sourceY[x] = -1;                                     // -1 = no fire in this column
            if (x < _ox0 + 2 || x >= _ox1 - 2)
            {
                continue;          // keep a 2 px margin inside the walls
            }

            float fx = (x - _ox0) / ow;
            int top = -1;
            for (int y = _oy0; y < _oy1; y++)
            {
                // Find the first (highest) pixel that belongs to a log, identified by its fireVis marker of 0.3.
                if (_fireVis[y * W + x] == 0.3f)
                {
                    top = y;
                    break;
                }
            }
            if (top >= 0)
            {
                _sourceY[x] = top + 3;   // start 3 px below the log's top edge so fire appears to rise from behind it
                // sin(pi * fx): 0 at the left wall, 1 in the middle, 0 at the right wall; 0.55..1.0 here so even
                // the edges still burn (a bit weaker).
                _sourceStrength[x] = 0.55f + 0.45f * MathF.Sin(MathF.PI * fx);
            }
            else if (fx > 0.06f && fx < 0.94f)
            {
                // No log in this column: the coal bed itself burns weakly (0.35).
                _sourceY[x] = coalTop + 1;
                _sourceStrength[x] = 0.35f;
            }
        }
    }

    /// <summary>
    /// Colour of a running-bond brick wall at pixel (x, y). bw x bh = brick size in pixels (including one mortar line).
    /// Every other row is shifted by half a brick, as in real brickwork. seed picks a different random pattern.
    /// </summary>
    private static void Brick(int x, int y, int bw, int bh, int seed, out float r, out float g, out float b)
    {
        int row = y / bh;
        int off = (row & 1) * (bw / 2);          // odd rows shifted by half a brick
        int col = (x + off) / bw;                // which brick in the row
        bool mortar = (x + off) % bw == 0 || y % bh == 0;   // the first pixel row/column of each brick is the mortar line
        if (mortar)
        {
            // Mortar: light grey-beige (m, 0.95m, 0.88m) with a little random variation (0.28..0.34).
            float m = 0.28f + 0.06f * Noise.Rand(x, y, seed + 1);
            r = m;
            g = m * 0.95f;
            b = m * 0.88f;
            return;
        }
        float tone = 0.7f + 0.5f * Noise.Rand(col, row, seed + 2);   // each brick 0.7..1.2 brighter/darker
        float hue = Noise.Rand(col, row, seed + 3);                   // each brick slightly different redness
        float detail = 0.85f + 0.3f * Noise.Fbm(x * 0.3f, y * 0.3f, seed + 4, 3);   // fine surface texture 0.85..1.15
        // Terracotta red-brown: r:g:b = 0.45 : 0.20 : 0.13 plus small hue shifts.
        r = (0.45f + 0.08f * hue) * tone * detail;
        g = (0.20f + 0.04f * hue) * tone * detail;
        b = (0.13f + 0.02f * hue) * tone * detail;
    }

    /// <summary>
    /// Shades pixel (px, py) if it lies on the given log; returns false if the pixel is not part of this log.
    ///
    /// Geometry: the log's axis runs from (X0,Y0) to (X1,Y1). For any pixel we compute, in the log's own
    /// coordinate frame (a rotation by the axis angle):
    ///   along = distance along the axis from the start,  perp = signed distance across it.
    /// With unit axis vector u = (ux, uy) and q = pixel - start:
    ///   along = q . u            (dot product)
    ///   perp  = -qx*uy + qy*ux   (2D cross product; positive means below the axis on screen)
    /// The pixel is on the log body if 0 &lt;= along/len &lt;= 1 and |perp| &lt;= R. Past the ends a circle of radius R
    /// forms the cut face.
    /// </summary>
    private static bool ShadeLog(Log L, int px, int py, out float r, out float g, out float b, out float light, out float ember)
    {
        r = g = b = light = ember = 0;
        float ax = L.X1 - L.X0, ay = L.Y1 - L.Y0;
        float len = MathF.Sqrt(ax * ax + ay * ay);
        float ux = ax / len, uy = ay / len;
        float qx = px - L.X0, qy = py - L.Y0;
        float along = qx * ux + qy * uy;               // distance along the log
        float perp = -qx * uy + qy * ux;               // signed distance across (positive = below)
        float t = along / len;                         // 0 at start, 1 at end

        if (t >= 0 && t <= 1)
        {
            if (MathF.Abs(perp) > L.R)
            {
                return false;
            }

            float v = perp / L.R;                      // -1 top .. 1 bottom
            // Cylinder shading: for a round log, surface height at offset v is sqrt(1 - v^2) (a circle), which is also
            // how much the surface faces the viewer. 1 in the middle, 0 at the edges.
            float cyl = MathF.Sqrt(MathF.Max(0, 1 - v * v));
            // Bark: noise stretched along the log (0.12 along, 3.5 across) -> long grooves; 0.55..1.45 brightness.
            float bark = 0.55f + 0.9f * Noise.Fbm(along * 0.12f, v * 3.5f, L.Seed, 4);
            // Ridges: sine across the log (9 rad per unit of v, about 1.4 ridges over the radius) wobbled by noise,
            // 85..100% brightness.
            float ridges = 0.85f + 0.15f * MathF.Sin(v * 9f + Noise.Value(along * 0.2f, 0, L.Seed) * 4f);
            // 35% minimum brightness at the silhouette edges, up to 100% facing the viewer.
            float shade = (0.35f + 0.65f * cyl) * bark * ridges;
            // Underside more charred: ramp from 100% (v <= -0.6) down to 55% (v >= 0.2). Reversed-edge SmoothStep.
            float charred = 0.55f + 0.45f * Noise.SmoothStep(0.2f, -0.6f, v);
            // Dark brown (0.20, 0.12, 0.07), noticeably darker than the mantel because logs are charred.
            r = 0.20f * shade * charred;
            g = 0.12f * shade * charred;
            b = 0.07f * shade * charred;

            // The top rim catches light from the flames behind: from 0.25 base up to 1.35 at v <= -0.95.
            light = 0.25f + 1.1f * Noise.SmoothStep(-0.55f, -0.95f, v);

            // Glowing cracks: an iso-line of a noise field. 1 - SmoothStep(0, 0.045, |n - 0.5|) is 1 exactly where
            // the noise equals 0.5 and falls to 0 within +-0.045, producing thin connected lines like charred fissures.
            float n = Noise.Fbm(along * 0.09f, v * 2.2f, L.Seed + 7, 4);
            float crack = 1 - Noise.SmoothStep(0.0f, 0.045f, MathF.Abs(n - 0.5f));
            float lower = Noise.SmoothStep(-0.3f, 0.95f, v);                       // cracks glow more on the underside
            float endFade = Noise.SmoothStep(0, 0.12f, t) * Noise.SmoothStep(0, 0.12f, 1 - t);   // fade over the last 12% at each end
            // Cracks (20..100% by position) plus a steady glow on the very bottom edge (v from 0.6 to 1.0).
            ember = (crack * (0.2f + 0.8f * lower) + 0.55f * Noise.SmoothStep(0.6f, 1.0f, v)) * (0.3f + 0.7f * endFade);
            return true;
        }

        // Round cut end with growth rings: distance from the end centre decides if we are inside the circle.
        float ex = t < 0 ? L.X0 : L.X1, ey = t < 0 ? L.Y0 : L.Y1;
        float d = MathF.Sqrt((px - ex) * (px - ex) + (py - ey) * (py - ey));
        if (d > L.R)
        {
            return false;
        }
        // Concentric rings: sin(1.6 d) has a period of 2 pi / 1.6 ~ 3.9 px; noise wobbles them so they are not perfect.
        float rings = 0.8f + 0.2f * MathF.Sin(d * 1.6f + Noise.Value(px * 0.3f, py * 0.3f, L.Seed) * 2f);
        float edge = d > L.R * 0.85f ? 0.45f : 1f;    // the outer 15% is dark bark
        r = 0.42f * rings * edge;
        g = 0.28f * rings * edge;
        b = 0.16f * rings * edge;   // pale wood
        light = 0.45f;
        ember = 0.15f * Noise.SmoothStep(0.5f, 1f, d / L.R);   // faint glow creeping in from the rim
        return true;
    }

    private void BuildCoolingMap()
    {
        // Smooth noise scrolled upward each frame: where it is high the flame dies, which
        // carves the heat field into licking tongues.
        for (int y = 0; y < _coolH; y++)
        {
            for (int x = 0; x < W; x++)
            {
                // n: medium-scale detail (frequency 0.10 across, 0.07 down = elongated vertically so tongues are tall).
                float n = Noise.Fbm(x * 0.10f, y * 0.07f, 909, 3);
                // m: large-scale variation so some regions of the fire are calmer/wilder than others.
                float m = Noise.Value(x * 0.035f, y * 0.025f, 919);
                // Cooling per row: always at least 0.004 (so heat always decays), up to 0.034 where noise is high.
                // n^2.2 sharpens contrast: mostly small values with occasional strong cold spots that cut flames.
                float c = 0.004f + 0.030f * MathF.Pow(n, 2.2f) * (0.6f + 0.8f * m);
                _cool[y * W + x] = c;
            }
        }
        // Make the vertical wrap seamless: the last H/2 rows are cross-faded into the first H/2 rows, so when the
        // scroll wraps from the bottom to the top there is no visible jump.
        int blend = H / 2;
        for (int k = 0; k < blend; k++)
        {
            float t = k / (float)blend;
            int yDst = _coolH - blend + k;
            for (int x = 0; x < W; x++)
            {
                _cool[yDst * W + x] = _cool[yDst * W + x] * (1 - t) + _cool[k * W + x] * t;
            }
        }
    }

    // ------------------------------------------------------------------ simulation

    /// <summary>Advance the flames by one fixed step (the app runs 30 steps per second). time is the simulated time in seconds.</summary>
    public void Step(float time)
    {
        _tick++;
        // Scroll the cooling map by 2 rows per step = 60 rows/s. Moving the noise upward makes the cold spots
        // travel up with the flames, which is what makes them look like they are being carried by the air.
        _scroll = (_scroll + 2) % _coolH;

        float sumSrc = 0;
        int nSrc = 0;
        for (int x = 0; x < W; x++)
        {
            int sy = _sourceY[x];
            if (sy < 0)
            {
                continue;
            }
            // Per-column fuel flicker: 45..100% (0.45 + 0.55*noise), noise moving in time at 0.9 units/s so
            // neighbouring columns vary smoothly, plus a slow overall gust 80..100% (frequency 0.35/s).
            float col = 0.45f + 0.55f * Noise.Value(x * 0.06f, time * 0.9f, 313);
            float gust = 0.8f + 0.2f * Noise.Value(time * 0.35f, 0, 41);
            float s = _sourceStrength[x] * col * gust;
            for (int k = 0; k < 3; k++)   // inject heat into 3 rows so the source is thick enough not to be blurred away
            {
                int y = sy + k;
                if (y >= H)
                {
                    break;
                }

                float v = s * (0.75f + 0.25f * (float)_rng.NextDouble());   // +-25% random sparkle per cell
                _heat[y * W + x] = v;
                sumSrc += v;
                nSrc++;
            }
        }
        // Occasional flare-ups: 25% chance per step (about 7 per second), 2..6 columns wide, set to full heat.
        if (_rng.NextDouble() < 0.25)
        {
            int x0 = _ox0 + _rng.Next(Math.Max(1, _ox1 - _ox0));
            int w = 2 + _rng.Next(5);
            for (int x = x0; x < Math.Min(_ox1, x0 + w); x++)
            {
                if (_sourceY[x] >= 0)
                {
                    _heat[_sourceY[x] * W + x] = 1f;
                }
            }
        }

        // Propagate heat upward with a little sideways drift. Rows are processed top to bottom, so each row reads
        // the rows below it as they were before this step (they have not been overwritten yet).
        for (int y = _oy0; y < _oy1 - 2; y++)
        {
            // Wind: a horizontal shift of -1..+1 pixel (noise 0..1 minus 0.5, times 2.2, rounded), changing slowly with
            // height (0.04 per row) and time (0.6 per second), so the whole flame sways.
            int drift = (int)MathF.Round((Noise.Value(y * 0.04f, time * 0.6f, 55) - 0.5f) * 2.2f);
            int cy = (y + _scroll) % _coolH;          // matching row in the scrolling cooling map
            int row = y * W, below = (y + 1) * W, below2 = (y + 2) * W, coolRow = cy * W;
            for (int x = _ox0 + 2; x < _ox1 - 2; x++)
            {
                if (y >= _sourceY[x] && _sourceY[x] >= 0)
                {
                    continue;   // do not overwrite the fuel rows themselves
                }

                int xs = Math.Clamp(x + drift, _ox0 + 1, _ox1 - 2);
                // The core of the "doom fire" algorithm: each cell is the average of 4 samples from below: the 3 cells
                // under it (left, centre, right, shifted by wind) and the one 2 rows down. Averaging blurs sideways
                // (flame tongues widen as they rise); the 2-rows-down tap makes heat travel ~1.5 rows per step.
                float h = (_heat[below + xs - 1] + _heat[below + xs] + _heat[below + xs + 1] + _heat[below2 + x]) * 0.25f;
                h -= _cool[coolRow + x];     // cooling (0.004 .. 0.034 per row)
                _heat[row + x] = h > 0 ? h : 0;
            }
        }

        // Soft glow: blurred heat (two box passes, radius 6 px horizontally then vertically = a 13x13 box blur).
        BoxBlurH(_heat, _tmp, 6);
        BoxBlurV(_tmp, _glow, 6);

        // Firelight flicker follows how much fire there is right now.
        // _heatAvg is a slow moving average (2% per step, i.e. a time constant of ~50 steps ~ 1.7 s) of the fuel level.
        float avg = nSrc > 0 ? sumSrc / nSrc : 0;
        _heatAvg += (avg - _heatAvg) * 0.02f;
        // Target brightness = 0.80 + 0.55 x (relative surge - 1) + a little random jitter (+-0.04).
        // When current fuel equals its average, light is 0.80; a 20% surge raises it by 0.11.
        float target = 0.80f + 0.55f * (avg / MathF.Max(0.05f, _heatAvg) - 1f) + 0.08f * ((float)_rng.NextDouble() - 0.5f);
        // Smooth toward the target (35% per step) and keep within a believable 0.55..1.25.
        _flicker += (Math.Clamp(target, 0.55f, 1.25f) - _flicker) * 0.35f;

        StepSparks(1f / 30f);   // dt = one simulation step
    }

    /// <summary>
    /// Horizontal box blur of radius r over the firebox rows only, computed with a sliding window (running sum):
    /// each step adds the entering sample and subtracts the leaving one, so the cost is O(1) per pixel regardless of r.
    /// Edges are clamped (the edge pixel is repeated).
    /// </summary>
    private void BoxBlurH(float[] src, float[] dst, int r)
    {
        float inv = 1f / (2 * r + 1);   // window is 2r + 1 samples wide
        for (int y = _oy0; y < _oy1; y++)
        {
            int row = y * W;
            float acc = 0;
            for (int x = _ox0 - r; x <= _ox0 + r; x++)
            {
                acc += src[row + Math.Clamp(x, _ox0, _ox1 - 1)];   // prime the window
            }

            for (int x = _ox0; x < _ox1; x++)
            {
                dst[row + x] = acc * inv;
                acc += src[row + Math.Min(x + r + 1, _ox1 - 1)] - src[row + Math.Max(x - r, _ox0)];   // slide by one pixel
            }
        }
    }

    /// <summary>Vertical version of the sliding-window box blur (same idea, walking down each column).</summary>
    private void BoxBlurV(float[] src, float[] dst, int r)
    {
        float inv = 1f / (2 * r + 1);
        for (int x = _ox0; x < _ox1; x++)
        {
            float acc = 0;
            for (int y = _oy0 - r; y <= _oy0 + r; y++)
            {
                acc += src[Math.Clamp(y, _oy0, _oy1 - 1) * W + x];
            }

            for (int y = _oy0; y < _oy1; y++)
            {
                dst[y * W + x] = acc * inv;
                acc += src[Math.Min(y + r + 1, _oy1 - 1) * W + x] - src[Math.Max(y - r, _oy0) * W + x];
            }
        }
    }

    /// <summary>Spawn, move and expire sparks. dt is in seconds (1/30). Physics is simple Euler integration.</summary>
    private void StepSparks(float dt)
    {
        int burst = Interlocked.Exchange(ref _pendingBurst, 0);                     // take (and reset) the sparks requested by pops
        int spawn = burst + (_rng.NextDouble() < 0.12 ? 1 : 0);                      // plus a 12% chance per step (~3.6/s) of one idle spark
        // Pops spawn their sparks around one point somewhere in the middle half of the opening (25%..75%).
        int burstX = _ox0 + (int)((_ox1 - _ox0) * (0.25 + 0.5 * _rng.NextDouble()));
        for (int k = 0; k < spawn && _sparks.Count < 300; k++)   // cap at 300 sparks so a flood of pops cannot slow the Pi down
        {
            int x = burst > 0 ? Math.Clamp(burstX + _rng.Next(-12, 13), _ox0 + 4, _ox1 - 5)   // within +-12 px of the burst point
                              : _ox0 + 4 + _rng.Next(_ox1 - _ox0 - 8);                          // anywhere in the opening
            if (_sourceY[x] < 0)
            {
                continue;
            }

            float life = 0.8f + 1.8f * (float)_rng.NextDouble();   // lives 0.8 .. 2.6 s
            _sparks.Add(new Spark
            {
                X = x,
                Y = _sourceY[x] - 2,
                // Sideways speed +-10 px/s for idle sparks, +-35 px/s for burst sparks.
                Vx = ((float)_rng.NextDouble() - 0.5f) * (burst > 0 ? 70 : 20),
                // Upward speed 35..105 px/s (negative = up) for a 270 px tall frame; scaled by H/270 so the same
                // fraction of the screen is travelled at any render resolution. Burst sparks are 1.4x faster.
                Vy = -(35 + 70 * (float)_rng.NextDouble()) * (burst > 0 ? 1.4f : 1f) * H / 270f,
                Life = life,
                MaxLife = life,
            });
        }
        for (int i = _sparks.Count - 1; i >= 0; i--)   // iterate backwards so RemoveAt does not skip items
        {
            var s = _sparks[i];
            s.Life -= dt;
            // Turbulence: random horizontal acceleration of +-30 px/s^2 (0.5 * 60); drag removes 1.5/s of Vx and 0.6/s of
            // Vy (velocity *= 1 - k*dt); a constant 8 px/s^2 upward acceleration models buoyancy of hot air.
            s.Vx += ((float)_rng.NextDouble() - 0.5f) * 60f * dt;
            s.Vx *= 1 - 1.5f * dt;
            s.Vy *= 1 - 0.6f * dt;
            s.Vy -= 8f * dt;
            s.X += s.Vx * dt;
            s.Y += s.Vy * dt;
            // Remove when dead, when it leaves the top of the opening (4 px margin) or hits a side wall.
            if (s.Life <= 0 || s.Y < _oy0 - 4 || s.X < _ox0 || s.X >= _ox1)
            {
                _sparks.RemoveAt(i);
            }
            else
            {
                _sparks[i] = s;
            }
        }
    }

    // ------------------------------------------------------------------ compose

    /// <summary>Compose the frame. Rows are split across cores; the Pi 4 has four. time is the simulated time in seconds.</summary>
    public void Render(float time)
    {
        // Ember breathing: the pulse fields are sampled at offsets that move at 2.5 and 1.7 pixels per second in
        // opposite directions, so bright and dark patches slide past each other and glow unevenly.
        int sa = (int)(time * 2.5f) % W, sb = (int)(time * 1.7f) % W;
        float flick = _flicker * Brightness;
        const float ambient = 0.035f;   // room light: 3.5% so the scene is faintly visible even when the fire dips

        Parallel.For(0, H, y =>
        {
            int row = y * W;
            int rowA = row, rowB = row;
            for (int x = 0; x < W; x++)
            {
                int i = row + x;
                // Diffuse lighting: colour = albedo x (ambient + flicker x per-pixel light).
                float lit = ambient + flick * _light[i];
                float r = _albR[i] * lit, g = _albG[i] * lit, b = _albB[i] * lit;

                float e = _ember[i];
                if (e > 0)
                {
                    // Pulse = product of two shifted noise samples (0..1 each), so it is usually mid/low with
                    // occasional bright peaks. Brightness = ember mask x (0.25 + 1.6 pulse): between 25% and 185%.
                    float p = _pulseA[rowA + (x + sa) % W] * _pulseB[rowB + (x + W - sb) % W];
                    float k = e * (0.25f + 1.6f * p) * (0.75f + 0.25f * _flicker) * Brightness;
                    // Ember colour: orange-red (1.0, 0.30, 0.04), ADDED as emitted light.
                    r += 1.00f * k;
                    g += 0.30f * k;
                    b += 0.04f * k;
                }

                float vis = _fireVis[i];
                if (vis > 0)
                {
                    float h = _heat[i];
                    // Look up the flame colour. The 1.15 gain brightens the palette so moderately hot cells reach
                    // the yellow end; clamp to the 0..255 table range.
                    int li = (int)(Math.Clamp(h * 1.15f, 0f, 1f) * 255f);
                    float f = vis * Brightness;
                    // Blurred-heat glow added in an orange tint (0.9 : 0.32 : 0.06), weighted 0.45.
                    float gl = _glow[i] * 0.45f * Brightness;
                    r += _lutR[li] * f + gl * 0.9f;
                    g += _lutG[li] * f + gl * 0.32f;
                    b += _lutB[li] * f + gl * 0.06f;
                }

                Pixels[i] = Pack(r, g, b);
            }
        });

        // Sparks drawn after the parallel pass: a bright centre pixel plus a dimmer 4-neighbour cross, fading with remaining life.
        foreach (var s in _sparks)
        {
            int x = (int)s.X, y = (int)s.Y;
            if (x < 1 || y < 1 || x >= W - 1 || y >= H - 1)
            {
                continue;
            }

            float a = s.Life / s.MaxLife * Brightness;   // 1 when new, 0 when expired
            AddPixel(x, y, 1.0f * a, 0.65f * a, 0.25f * a);   // golden-yellow core
            float h = 0.35f * a;                              // the halo is 35% of the core
            AddPixel(x + 1, y, h, h * 0.4f, 0);
            AddPixel(x - 1, y, h, h * 0.4f, 0);
            AddPixel(x, y + 1, h, h * 0.4f, 0);
            AddPixel(x, y - 1, h, h * 0.4f, 0);
        }
    }

    /// <summary>Additively blend a colour (0..1 per channel) onto an already tone-mapped pixel and clamp.</summary>
    private void AddPixel(int x, int y, float r, float g, float b)
    {
        uint p = Pixels[y * W + x];
        // Unpack 0xAARRGGBB into floats 0..1 (divide by 255).
        float pr = ((p >> 16) & 0xFF) / 255f, pg = ((p >> 8) & 0xFF) / 255f, pb = (p & 0xFF) / 255f;
        Pixels[y * W + x] = PackRaw(pr + r, pg + g, pb + b);
    }

    /// <summary>
    /// Tone map linear light to display range with an exponential "filmic" shoulder: out = 1 - e^(-k x), k = 1.6.
    /// It is nearly linear for dark values (slope k) and approaches 1 smoothly for bright ones, so bright flame cores
    /// roll off to white instead of clipping flat. x = 0 -> 0, x = 1 -> 0.80, x = 2 -> 0.96.
    /// </summary>
    private static uint Pack(float r, float g, float b)
    {
        r = 1 - MathF.Exp(-1.6f * r);
        g = 1 - MathF.Exp(-1.6f * g);
        b = 1 - MathF.Exp(-1.6f * b);
        return PackRaw(r, g, b);
    }

    /// <summary>
    /// Convert 0..1 floats to a packed 0xAARRGGBB word: clamp, scale by 255, add 0.5 to round to nearest, then
    /// shift each channel to its place (red 16, green 8, blue 0). 0xFF000000 sets alpha to fully opaque.
    /// </summary>
    private static uint PackRaw(float r, float g, float b)
    {
        uint R = (uint)(Math.Clamp(r, 0f, 1f) * 255f + 0.5f);
        uint G = (uint)(Math.Clamp(g, 0f, 1f) * 255f + 0.5f);
        uint B = (uint)(Math.Clamp(b, 0f, 1f) * 255f + 0.5f);
        return 0xFF000000u | (R << 16) | (G << 8) | B;
    }
}
