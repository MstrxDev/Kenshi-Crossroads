// Kenshi: Crossroads (release preparation, Package R). GPL-3.0-or-later.
// A whole-file replacement of MeitouClient v0.24.0's src/Meitou.Game/Rendering/Sky/HighClouds.cs (tools/meitou-pin.json "replacements";
// tools/play.ps1 compiles it in the upstream file's place). Upstream's file draws the altocumulus with a cloud pattern adapted from "2D Clouds"
// by drift (Shadertoy), whose terms rest only on a statement of the author's permission. Kenshi: Crossroads ships none of that pattern: the
// altocumulus pattern below (its noise, its hash, its octave sums, its constants and how they make the cover, the outline and the shading) is
// Crossroads' own, written for this file. Everything else is Meitou's, kept as upstream wrote it: the public settings, the curved cloud shell,
// the wind frame, the weather patches and amount curve (with Crossroads' noise under them), the day and night lighting, the haze and the
// cirrus wisps (with Crossroads' hash for their cells). docs/release/v0.1.0-alpha.1.md, "Licensing corrections".
using System.Numerics;

namespace Meitou.Game.Rendering.Sky;

/// <summary>
/// The <c>highclouds</c> switch (docs/render-clouds.md "High clouds"): altocumulus 10 km up and cirrus 26 km up, drawn over the sky, stars
/// and planets and under the game's clouds; its sliders and its GLSL.
/// </summary>
public static class HighClouds
{
    /// <summary>
    /// Whether the switch is on.
    /// </summary>
    public static bool Enabled { get; set; }

    /// <summary>
    /// The altocumulus amount's default.
    /// </summary>
    public const float DefaultAmount = 50;

    /// <summary>
    /// The altocumulus cover: 0 clear, 100 overcast.
    /// </summary>
    public static float Amount { get; set; } = DefaultAmount;

    /// <summary>
    /// The altocumulus density's default.
    /// </summary>
    public const float DefaultDensity = 100;

    /// <summary>
    /// The altocumulus opacity: 0 invisible, 100 full.
    /// </summary>
    public static float Density { get; set; } = DefaultDensity;

    /// <summary>
    /// The cirrus amount's default.
    /// </summary>
    public const float DefaultCirrusAmount = 50;

    /// <summary>
    /// The cirrus cover: 0 none, 100 the most.
    /// </summary>
    public static float CirrusAmount { get; set; } = DefaultCirrusAmount;

    /// <summary>
    /// The cirrus density's default.
    /// </summary>
    public const float DefaultCirrusDensity = 50;

    /// <summary>
    /// The cirrus opacity: 0 invisible, 100 full.
    /// </summary>
    public static float CirrusDensity { get; set; } = DefaultCirrusDensity;

    /// <summary>
    /// <c>uHighClouds</c>: the densities and amounts as 0..1, zero while off.
    /// </summary>
    public static Vector4 Uniform => Enabled ? new Vector4(Density, Amount, CirrusDensity, CirrusAmount) / 100 : Vector4.Zero;

    /// <summary>
    /// The clock's speed relative to the frame clock.
    /// </summary>
    public const double Pace = 0.1;

    /// <summary>
    /// The clock's restart period in seconds (<c>HC_PERIOD</c>).
    /// </summary>
    public const double Period = 3600;

    /// <summary>
    /// The GLSL: <c>highClouds(dir, col, skyBehind, key, keyDir, ambient)</c> returns <c>col</c> with the clouds over it.
    /// </summary>
    public const string Functions = """
        // x, y: altocumulus density and amount; z, w: cirrus density and amount (0..1; density 0 is not drawn).
        uniform vec4 uHighClouds;

        // The clock in seconds, modulo HC_PERIOD.
        uniform float uHighCloudSeconds;

        // Two wisp shapes in R and G.
        uniform sampler2D uHighCirrus;

        // 10 km up on a 6371 km Earth; 1 pattern unit = 8 km, stretched along the wind; 150 km haze; 1 km fake thickness.
        const float HC_HEIGHT = 10.0, HC_EARTH_R = 6371.0, HC_UNIT = 8.0, HC_ALONG = 0.6, HC_WIND_ANGLE = 0.245;
        const float HC_COVER0 = -0.15, HC_HAZE_KM = 150.0, HC_THICK_KM = 1.0;

        // Lighting: opacity gain, edge light, silver lining, sunset glow, night core and night gain.
        const float HC_DENSITY = 1.5, HC_FORM = 0.1, HC_SILVER = 0.12, HC_GLOW_GAIN = 0.35, HC_NIGHT_CORE = 0.65, HC_NIGHT_GAIN = 1.2;
        const vec3 HC_LUMA = vec3(0.2126, 0.7152, 0.0722);

        // Cirrus: 26 km up in 21 x 7 km cells, 60 % filled at amount 0.5, drifting at half the altocumulus speed.
        const float HC_CIRRUS_HEIGHT = 26.0, HC_CIRRUS_CELL = 7.0, HC_CIRRUS_STRETCH = 3.0, HC_CIRRUS_COVER = 0.6, HC_CIRRUS_WIND_ANGLE = 0.32;
        const float HC_CIRRUS_OPACITY = 0.19, HC_CIRRUS_WIND = 0.5, HC_CIRRUS_HAZE_KM = 250.0, HC_CIRRUS_GLOW_HEIGHT = 22.8;

        // The clock restarts every HC_PERIOD seconds to keep float precision, crossfading over the last HC_FADE.
        const float HC_PERIOD = 3600.0, HC_FADE = 120.0;

        // Kenshi: Crossroads' altocumulus pattern. Scales are in pattern units (the wind-stretched frame, HC_UNIT km each).
        //   HC_SHAPE_SCALE: the base shape's frequency; HC_DRIFT: the layer's travel per clock second; HC_MORPH: how fast the shapes change.
        //   HC_TURN: each octave x HC_LACUNARITY, turned by 0.5 rad. HC_WARP: how far the base shape is pushed by its warp field.
        //   HC_PUFF: the cloudlets' weight against the base shape; HC_SHAPE_GAIN: the density's spread against the cover; HC_DENSITY_BIAS: its
        //   offset; HC_RAMP: the density from clear to solid; HC_ERODE: how much a dip of the detail eats thin edges.
        //   HC_LIGHT_*: a cloud surface's light and its detail's share; HC_SHADOW and HC_SHADOW_REACH: the darkening by cloud towards the sun.
        //   HC_SKYFILL: the share of the sky behind that fills a cloud's colour. HC_NOISE_GAIN: the noise's spread.
        // Calibrated (scratch CPU port, docs/release/v0.1.0-alpha.1.md) to upstream's look: about a quarter of the sky covered at amount 0.5,
        // the same soft margins, surface light and cloudlet scale, the slider's meaning unchanged.
        const float HC_SHAPE_SCALE = 1.3, HC_MORPH = 0.02, HC_LACUNARITY = 2.03, HC_WARP_SCALE = 0.31, HC_WARP = 0.5;
        const float HC_PUFF = 1.2, HC_PUFF_SCALE = 2.2, HC_PUFF_GAIN = 0.45, HC_DETAIL_SCALE = 3.0, HC_NOISE_GAIN = 1.745;
        const float HC_SHAPE_GAIN = 1.5, HC_DENSITY_BIAS = 0.36, HC_RAMP = 1.85, HC_ERODE = 0.4;
        const float HC_LIGHT_BASE = 0.6, HC_LIGHT_DETAIL = 0.16, HC_SHADOW = 0.16, HC_SHADOW_REACH = 0.25, HC_SKYFILL = 0.45;
        const vec2 HC_DRIFT = vec2(-0.0187, -0.0264);
        const mat2 HC_TURN = mat2(1.7815, 0.9732, -0.9732, 1.7815);

        // An integer hash of two values (pcg2d: Jarzynski and Olano, "Hash Functions for GPU Rendering", JCGT 2020).
        uvec2 hcPcg2(uvec2 v)
        {
            v = v * 1664525u + 1013904223u;
            v.x += v.y * 1664525u;
            v.y += v.x * 1664525u;
            v = v ^ (v >> 16u);
            v.x += v.y * 1664525u;
            v.y += v.x * 1664525u;
            v = v ^ (v >> 16u);
            return v;
        }

        // The lattice point's gradient, each component in -1..1.
        vec2 hcGradient(vec2 cell)
        {
            return vec2(hcPcg2(uvec2(ivec2(cell)))) * (2.0 / 4294967295.0) - 1.0;
        }

        // Gradient noise on the square lattice (Perlin's construction, quintic fade), scaled by HC_NOISE_GAIN.
        float hcNoise(vec2 p)
        {
            vec2 i = floor(p), f = p - i;
            vec2 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
            float n00 = dot(hcGradient(i), f);
            float n10 = dot(hcGradient(i + vec2(1.0, 0.0)), f - vec2(1.0, 0.0));
            float n01 = dot(hcGradient(i + vec2(0.0, 1.0)), f - vec2(0.0, 1.0));
            float n11 = dot(hcGradient(i + vec2(1.0, 1.0)), f - vec2(1.0, 1.0));
            return HC_NOISE_GAIN * mix(mix(n00, n10, u.x), mix(n01, n11, u.x), u.y);
        }

        // An octave sum: the first octave at weight 1, each next one HC_TURN from the last and gain times as strong. An octave whose features
        // are finer than the pixel footprint fp fades out. morph moves each octave its own way (the octaves are turned), so the shapes change
        // as well as travel.
        float hcOctaves(vec2 uv, float morph, float gain, float fp, int count)
        {
            float sum = 0.0, w = 1.0;
            for (int i = 0; i < count; i++)
            {
                sum += w * hcNoise(uv + morph * vec2(1.0, -0.6)) * (1.0 - smoothstep(0.35, 0.85, fp));
                uv = HC_TURN * uv + vec2(4.7, 1.9);
                w *= gain;
                fp *= HC_LACUNARITY;
            }
            return sum;
        }

        // The base shape at p: an octave sum read through a warp of two coarse ones; warped is where it was read (the finer layers use it).
        float hcBase(vec2 p, float morph, float fp, int count, out vec2 warped)
        {
            vec2 q = p * HC_WARP_SCALE;
            vec2 w = vec2(hcOctaves(q + vec2(3.1, 7.7), morph * 0.5, 0.5, fp * HC_WARP_SCALE, 3),
                          hcOctaves(q + vec2(8.3, 2.9), morph * 0.5, 0.5, fp * HC_WARP_SCALE, 3));
            warped = p + HC_WARP * w;
            return hcOctaves(warped, morph, 0.5, fp, count);
        }

        // The cloudlets at a warped point: a finer octave sum that breaks the base shape into the small puffs of an altocumulus field.
        float hcPuffs(vec2 warped, float morph, float fp, int count)
        {
            return hcOctaves(warped * HC_PUFF_SCALE + vec2(1.7, 4.4), morph * 1.6, HC_PUFF_GAIN, fp * HC_PUFF_SCALE, count);
        }

        // The outline the eye reads at a warped point (the base shape's two largest octaves and the cloudlets' largest), with the density's
        // bias, for the shading and the fake thickness.
        float hcCoarse(vec2 warped, float morph)
        {
            return HC_SHAPE_GAIN * (hcOctaves(warped, morph, 0.5, 0.0, 2) + HC_PUFF * hcPuffs(warped, morph, 0.0, 1)) + HC_DENSITY_BIAS;
        }

        // Henyey-Greenstein without the 1/(4 pi).
        float hcPhase(float g, float cosTheta)
        {
            return (1.0 - g * g) / pow(max(1.0 + g * g - 2.0 * g * cosTheta, 1e-4), 1.5);
        }

        // v in a frame turned by angle.
        vec2 hcRotate(vec2 v, float angle)
        {
            float cs = cos(angle), sn = sin(angle);
            return vec2(cs * v.x + sn * v.y, -sn * v.x + cs * v.y);
        }

        // v in the wind's frame, stretched along it.
        vec2 hcWind(vec2 v)
        {
            return hcRotate(v, HC_WIND_ANGLE) * vec2(HC_ALONG, 1.0);
        }

        // The distance (km) along a ray to a shell h km up on a curved Earth.
        float hcShellDist(float y, float h)
        {
            float b = HC_EARTH_R * max(y, 0.0);
            return h * (2.0 * HC_EARTH_R + h) / (sqrt(b * b + h * (2.0 * HC_EARTH_R + h)) + b);
        }

        // Sunlight at the cloud's height: reddened after sunset, so high clouds stay lit after the ground is dark.
        vec3 hcHeightSun(vec3 dir, float dist, vec3 key, float lit)
        {
            vec3 p = vec3(0.0, HC_EARTH_R, 0.0) + dir * dist;
            vec3 s = normalize(uAtmoSun.xyz + vec3(0.0, 1e-6, 0.0));
            float b = dot(p, s);
            float lowest = (b > 0.0 ? length(p) : sqrt(max(dot(p, p) - b * b, 0.0))) - HC_EARTH_R;
            vec3 through = exp(-vec3(5.8e-3, 13.5e-3, 33.1e-3) * 565.0 * exp(-max(lowest, 0.0) / 8.0)) * smoothstep(-1.0, 1.5, lowest);
            vec3 glow = dot(uAtmoSunLight, HC_LUMA) * through * HC_GLOW_GAIN * smoothstep(0.1, 0.0, s.y);
            return max(key * lit, glow);
        }

        // The cover offset: the amount's curve plus slow 10-25 km weather patches.
        float hcCover(vec2 pw, float seconds, float amount)
        {
            float w = 0.6 * hcNoise(pw / 3.0 + vec2(7.3, 2.1) + vec2(0.004, 0.001) * seconds)
                + 0.4 * hcNoise(pw / 1.3 + vec2(1.7, 9.4) - vec2(0.002, 0.005) * seconds);
            float weather = smoothstep(0.0, 1.0, 0.5 + 2.6 * w);
            float vary = 1.0 - smoothstep(0.6, 1.0, amount);
            float curve = (amount - 0.5) * 1.2 + 1.6 * smoothstep(0.5, 1.0, amount) - 0.8 * smoothstep(0.5, 0.0, amount);
            return HC_COVER0 + curve + (weather - 0.5) * 1.6 * vary;
        }

        // The opacity: density plus cover ramped over HC_RAMP, the thin margins eaten where the detail dips; nothing at amount 0, a closed sheet
        // towards 1.
        float hcOpacity(float density, float detail, float cover, float amount)
        {
            float a = smoothstep(0.0, HC_RAMP, density + HC_DENSITY_BIAS + cover);
            a *= 1.0 - (1.0 - a) * HC_ERODE * (1.0 - smoothstep(-0.4, 0.5, detail));
            a *= smoothstep(0.0, 0.25, amount);
            return max(a, smoothstep(0.75, 1.0, amount) * (0.92 + 0.08 * smoothstep(-0.3, 0.6, detail)));
        }

        // The outline's opacity at a warped point.
        float hcOutline(vec2 warped, float morph, float cover)
        {
            return smoothstep(0.0, HC_RAMP, hcCoarse(warped, morph) + cover);
        }

        // The fake thickness towards the horizon: lights top edges and shades bases.
        float hcThickness(vec3 dir, vec2 warped, float dist, float morph, float cover, float coreA, float detail, inout float a)
        {
            vec2 shift = hcWind(dir.xz) * (HC_SHAPE_SCALE / HC_UNIT);
            float topA = hcOutline(warped + shift * (hcShellDist(dir.y, HC_HEIGHT + HC_THICK_KM) - dist), morph, cover);
            float baseA = hcOutline(warped + shift * (hcShellDist(dir.y, HC_HEIGHT - HC_THICK_KM) - dist), morph, cover);
            float lowView = smoothstep(0.5, 0.15, dir.y);
            a += (1.0 - a) * 0.45 * lowView * max(topA - coreA, 0.0) * smoothstep(-0.3, 0.4, detail);
            return 1.0 + lowView * (0.15 * max(topA - baseA, 0.0) - 0.25 * max(baseA - topA, 0.0));
        }

        // A cloud surface's light: brighter where the detail bulges, darker where more cloud lies towards the sun (the outline's rise along
        // the sun's direction on the layer: a cheap self-shadow).
        float hcSurfaceLight(float detail, float here, float sunward)
        {
            return clamp(HC_LIGHT_BASE + HC_LIGHT_DETAIL * detail - HC_SHADOW * max(sunward - here, 0.0), 0.0, 1.0);
        }

        // The key light, or the sun's when the cloud pass has none; returns its direction.
        vec3 hcKey(inout vec3 key, vec3 keyDir)
        {
            if (dot(key, key) < 1e-8)
            {
                key = uAtmoSunLight;
                keyDir = uAtmoSun.xyz;
            }
            return normalize(keyDir + vec3(0.0, 1e-6, 0.0));
        }

        // The ambient, half of it the open sky behind.
        vec3 hcAmbient(vec3 ambient, vec3 skyBehind)
        {
            vec3 behind = skyBehind / sqrt(SKYX_EXPOSURE);
            return dot(ambient, ambient) > 1e-10 ? mix(ambient, behind, 0.5) : behind;
        }

        // The night sky behind a cloud, a little greyer.
        vec3 hcGreySky(vec3 skyBehind)
        {
            return mix(vec3(dot(skyBehind, HC_LUMA)), skyBehind, 0.6);
        }

        // 0 by day, 1 at night.
        float hcNightFade()
        {
            return smoothstep(-0.02, -0.14, uAtmoSun.y);
        }

        // The day colour: phase-lit key, rims, silver lining and ambient, the surface light occ, fading into the sky with distance.
        vec3 hcDay(vec3 dir, float dist, vec3 skyBehind, vec3 key, vec3 l, float lit, vec3 ambient, float th, float occ, float thShade, float haze)
        {
            float exposure = sqrt(SKYX_EXPOSURE);
            vec3 amb = hcAmbient(ambient, skyBehind);
            float cosSun = dot(dir, l);
            float rim = 0.245 * HC_FORM * (1.0 - th) * (hcPhase(0.8, cosSun) - 1.0);
            float edgeBand = smoothstep(0.02, 0.2, th) * (1.0 - smoothstep(0.25, 0.6, th));
            float silver = HC_SILVER * edgeBand * hcPhase(0.9, cosSun);
            vec3 direct = hcHeightSun(dir, dist, key, lit) * (0.9 * (1.0 - 0.3 * HC_FORM * th * th) + max(rim, 0.0) + silver);
            vec3 light = (direct + amb * (1.0 - 0.15 * HC_FORM * th)) * exposure;

            vec3 hueSource = dot(ambient, ambient) > 1e-10 ? ambient : skyBehind;
            vec3 skyHue = max(mix(vec3(1.0), hueSource / max(dot(hueSource, HC_LUMA), 1e-5), 1.3), 0.0);
            vec3 shade = mix(vec3(1.0), skyHue, clamp(1.0 - occ, 0.0, 1.0));
            vec3 cloud = HC_SKYFILL * skyBehind + light * vec3(1.1, 1.1, 0.9) * occ * thShade * shade;
            return mix(skyBehind, cloud, mix(0.45, 1.0, haze));
        }

        // The night colour: about the open sky's brightness, darker cores, plus the planet's light.
        vec3 hcNight(vec3 skyBehind, vec3 key, float lit, float th, float haze)
        {
            vec3 greySky = hcGreySky(skyBehind);
            vec3 nightKey = key * lit * 0.45 * sqrt(SKYX_EXPOSURE) * (1.0 - 0.4 * th);
            vec3 cloud = (greySky * mix(1.0, HC_NIGHT_CORE, smoothstep(0.1, 0.9, th)) + nightKey) * HC_NIGHT_GAIN;
            return mix(skyBehind * 0.8, cloud, mix(0.6, 1.0, haze));
        }

        // The altocumulus at the clock's time over col.
        vec3 hcLayer(vec3 dir, vec3 col, vec3 skyBehind, vec3 key, vec3 keyDir, vec3 ambient, float seconds)
        {
            if (uHighClouds.x <= 0.0) return col;

            skyBehind = min(skyBehind, col);

            float dist = hcShellDist(dir.y, HC_HEIGHT);
            vec2 pw = dir.xz * (dist / HC_UNIT);
            vec2 p = hcWind(pw) * HC_SHAPE_SCALE - seconds * HC_DRIFT;
            float morph = seconds * HC_MORPH;
            float fp = max(length(fwidth(p)), 1e-5);
            vec2 warped;
            float density = HC_SHAPE_GAIN * (hcBase(p, morph, fp, 6, warped) + HC_PUFF * hcPuffs(warped, morph, fp, 4));
            float detail = hcOctaves(warped * HC_DETAIL_SCALE + vec2(9.1, 0.3), morph * 2.4, 0.5, fp * HC_DETAIL_SCALE, 4);

            float amount = clamp(uHighClouds.y, 0.0, 1.0);
            float cover = hcCover(pw, seconds, amount);
            float a = hcOpacity(density, detail, cover, amount);
            float th = clamp(a, 0.0, 1.0);
            float here = hcCoarse(warped, morph);
            float thShade = hcThickness(dir, warped, dist, morph, cover, smoothstep(0.0, HC_RAMP, here + cover), detail, a);

            vec3 l = hcKey(key, keyDir);
            vec2 toSun = hcWind(l.xz);
            toSun *= HC_SHADOW_REACH / max(length(toSun), 1e-4);
            float occ = hcSurfaceLight(detail, here, hcCoarse(warped + toSun, morph));

            // Far clouds fade into the haze by day; at night thin parts fill in to hide the stars.
            float haze = exp(-dist / HC_HAZE_KM);
            float hazeFade = mix(0.25, 1.0, haze);
            float night = hcNightFade();
            a = clamp(a * HC_DENSITY, 0.0, 1.0) * smoothstep(0.0, 0.04, dir.y) * hazeFade;
            a = mix(a, smoothstep(0.0, 0.45, a / hazeFade), night) * uHighClouds.x;

            float lit = smoothstep(-0.06, -0.005, l.y);
            vec3 cloud = mix(hcDay(dir, dist, skyBehind, key, l, lit, ambient, th, occ, thShade, haze), hcNight(skyBehind, key, lit, th, haze), night);

            // Stars and planets are dimmed by half under the cloud.
            return mix(skyBehind + (col - skyBehind) * (1.0 - 0.5 * a), cloud, a);
        }

        // Four values in 0..1 for a cell (two rounds of hcPcg2).
        vec4 hcHash4(vec2 c)
        {
            uvec2 a = hcPcg2(uvec2(ivec2(c)) + uvec2(0x68E31DA4u, 0xB5297A4Du));
            uvec2 b = hcPcg2(a ^ uvec2(0x1B56C4E9u, 0x2B1F3C5Au));
            return vec4(vec2(a), vec2(b)) * (1.0 / 4294967295.0);
        }

        // One cell's wisp at g (cells), placed, sized and timed by the cell's hash; 0 for an empty cell.
        float hcWisp(vec2 cell, vec2 g, vec2 gx, vec2 gy, float seconds, float cover)
        {
            vec4 h = hcHash4(cell);
            if (h.x > cover) return 0.0;

            float life = 0.5 + 0.5 * sin(seconds * 0.006 * (0.6 + h.w) + h.z * 6.2832);
            float fade = smoothstep(0.15, 0.75, life);
            if (fade <= 0.0) return 0.0;

            float size = 0.6 + 0.4 * h.w;
            float tilt = (h.y - 0.5) * 0.5;
            mat2 m = mat2(cos(tilt), sin(tilt), -sin(tilt), cos(tilt)) / size;
            vec2 l = m * (g - (cell + 0.5 + (h.yz - 0.5) * 0.8));
            if (max(abs(l.x), abs(l.y)) >= 1.0) return 0.0;

            vec4 t = textureGrad(uHighCirrus, l * 0.5 + 0.5, m * gx * 0.5, m * gy * 0.5);
            float v = h.z < 0.5 ? t.r : t.g;
            return v * fade * (0.6 + 0.6 * h.x / cover) * smoothstep(1.0, 0.55, length(l));
        }

        // The cirrus opacity at pw (km): the wisps of the 3 x 3 cells around it.
        float hcCirrusDensity(vec2 pw, float seconds, vec2 dpx, vec2 dpy)
        {
            // Drift with the altocumulus (its features travel HC_DRIFT / HC_SHAPE_SCALE per second in the wind frame), scaled by height and
            // HC_CIRRUS_WIND.
            vec2 drift = hcRotate((HC_DRIFT / HC_SHAPE_SCALE) * vec2(1.0 / HC_ALONG, 1.0), -HC_WIND_ANGLE);
            pw -= seconds * drift * HC_UNIT * (HC_CIRRUS_HEIGHT / HC_HEIGHT) * HC_CIRRUS_WIND;

            vec2 cellSize = HC_CIRRUS_CELL * vec2(HC_CIRRUS_STRETCH, 1.0);
            vec2 g = hcRotate(pw, HC_CIRRUS_WIND_ANGLE) / cellSize;
            vec2 gx = hcRotate(dpx, HC_CIRRUS_WIND_ANGLE) / cellSize;
            vec2 gy = hcRotate(dpy, HC_CIRRUS_WIND_ANGLE) / cellSize;
            vec2 c0 = floor(g);
            // The share of cells with a wisp: 0, HC_CIRRUS_COVER at 0.5, all at 1.
            float amount = clamp(uHighClouds.w, 0.0, 1.0);
            float cover = amount < 0.5 ? 2.0 * amount * HC_CIRRUS_COVER : mix(HC_CIRRUS_COVER, 1.0, 2.0 * amount - 1.0);
            float a = 0.0;
            for (int j = -1; j <= 1; j++)
                for (int i = -1; i <= 1; i++)
                    a = 1.0 - (1.0 - a) * (1.0 - hcWisp(c0 + vec2(i, j), g, gx, gy, seconds, cover));
            return a;
        }

        // The cirrus colour and opacity over skyBehind.
        vec4 hcCirrus(vec3 dir, vec3 skyBehind, vec3 key, vec3 keyDir, vec3 ambient, float seconds)
        {
            if (uHighClouds.z <= 0.0) return vec4(0.0);

            float dist = hcShellDist(dir.y, HC_CIRRUS_HEIGHT);
            vec2 pw = dir.xz * dist;
            float a = hcCirrusDensity(pw, seconds, dFdx(pw), dFdy(pw));
            a = clamp(a * HC_CIRRUS_OPACITY, 0.0, 1.0) * smoothstep(0.0, 0.05, dir.y) * mix(0.2, 1.0, exp(-dist / HC_CIRRUS_HAZE_KM)) * uHighClouds.z;
            if (a <= 0.0) return vec4(0.0);

            vec3 l = hcKey(key, keyDir);
            float lit = smoothstep(-0.07, -0.01, l.y);
            float exposure = sqrt(SKYX_EXPOSURE);
            vec3 sun = hcHeightSun(dir, hcShellDist(dir.y, HC_CIRRUS_GLOW_HEIGHT), key, lit);
            vec3 day = 0.4 * skyBehind + (sun * 0.85 + hcAmbient(ambient, skyBehind)) * exposure;
            vec3 greySky = hcGreySky(skyBehind);
            vec3 night = (greySky * 0.95 + key * lit * 0.3 * exposure) * HC_NIGHT_GAIN;
            return vec4(mix(day, night, hcNightFade()), a);
        }

        // The cirrus, then the altocumulus over it (lit from the sky without the cirrus).
        vec3 hcSky(vec3 dir, vec3 col, vec3 skyBehind, vec3 key, vec3 keyDir, vec3 ambient, float seconds)
        {
            vec4 cirrus = hcCirrus(dir, min(skyBehind, col), key, keyDir, ambient, seconds);
            return hcLayer(dir, mix(col, cirrus.rgb, cirrus.a), skyBehind, key, keyDir, ambient, seconds);
        }

        vec3 highClouds(vec3 dir, vec3 col, vec3 skyBehind, vec3 key, vec3 keyDir, vec3 ambient)
        {
            if ((uHighClouds.x <= 0.0 && uHighClouds.z <= 0.0) || dir.y <= 0.0) return col;

            float s = uHighCloudSeconds;
            vec3 sky = hcSky(dir, col, skyBehind, key, keyDir, ambient, s);
            if (s <= HC_PERIOD - HC_FADE) return sky;

            vec3 restarted = hcSky(dir, col, skyBehind, key, keyDir, ambient, s - HC_PERIOD);
            return mix(sky, restarted, smoothstep(HC_PERIOD - HC_FADE, HC_PERIOD, s));
        }

        """;
}
