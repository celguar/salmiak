using System;

namespace Salmiak.Rendering;

// The client's sky tracks: the keyed curves the sky pass reads to colour the dome, fade the stars
// and place the sun disc and the two moons. Every one is a list of keys over a fraction of the day
// (0 at midnight, 1 at the next midnight), evaluated by the client's track rule, which benilla's
// lighting RE settles at 0x6cf6c0: clamp the phase to [0, 1] (a NaN reads as 1), take the first
// key whose time the phase has reached and the key before it - cyclically, the last key when the
// phase is past every time or the first key is the match - and lerp the two values across the gap
// by how far into it the phase sits, a key pair closer than 0.001 of a day reading as a flat step.
//
// The times and values are the client's own, read off the static track builders in
// benilla-re\systems\lighting\celestial.md and sky.md: the clock times there are written as
// fractions of the 24-hour day here, and the angles as radians.
public static class SkyTracks
{
    public readonly record struct Key(float Time, float Value);

    public static float Eval(Key[] keys, float phase)
    {
        if (float.IsNaN(phase)) phase = 1f;
        phase = Math.Clamp(phase, 0f, 1f);
        int n = keys.Length;
        int i = 0;
        while (i < n && phase > keys[i].Time) i++;
        int j;
        if (i >= n) { i = 0; j = n - 1; }
        else j = i == 0 ? n - 1 : i - 1;
        float d = keys[i].Time - keys[j].Time;
        if (d < 0f) d += 1f;
        if (MathF.Abs(d) < 0.001f) return keys[j].Value;
        float e = phase - keys[j].Time;
        if (e < 0f) e += 1f;
        return keys[j].Value + (keys[i].Value - keys[j].Value) * (e / d);
    }

    // The dawn and dusk glow, 03:00 to 07:00 and 20:30 to 23:59 (0xce9b2c). It scales how far the
    // dome's ring colours are moved toward the glow colour the light table carries, so the sky
    // warms at the two ends of the day and is untouched through the middle.
    public static readonly Key[] Glow =
    {
        new(0.125f, 0f), new(0.2708333f, 1f), new(0.2916667f, 0f),
        new(0.8541667f, 0f), new(0.8958333f, 1f), new(0.9993056f, 0f),
    };

    // The warp that varies the dome around its rim (0xce9af8): read at the camera's heading less
    // the column's own angle around the dome, which is why the client's dome keeps its warm side
    // relative to the view rather than to the world. Positive w pulls a ring toward the glow,
    // negative w pushes it away toward the apex's colour.
    public static readonly Key[] Warp =
    {
        new(0.125f, 1f), new(0.375f, 0f), new(0.5f, -0.5f),
        new(0.625f, -0.7f), new(0.75f, -0.5f), new(0.875f, 0f),
    };

    // The stars' visibility (0xce9a98): full at 03:00, gone by 04:30, back from 22:30 to midnight.
    // The client turns this into its alpha byte as trunc(track·254 + 1) and draws only above 1.
    public static readonly Key[] Stars =
    {
        new(0.125f, 1f), new(0.1875f, 0f), new(0.9375f, 0f), new(1f, 1f),
    };

    // The sun disc's own tracks. Its azimuth never moves (45° at every key, 0xce8d4c); the polar
    // angle sinks to 100° at 05:30 and 21:30 and climbs to 5° across noon (0xce8d64), and the
    // size doubles at the two ends of the day (0xce8cac) - the low sun the client paints wide.
    public const float SunDiscAzimuth = 0.7853982f; // 45°

    public static readonly Key[] SunDiscPolar =
    {
        new(0.2291667f, 1.7453293f), new(0.4965278f, 0.0872665f), new(0.5f, 0.0872665f),
        new(0.5034722f, 0.0872665f), new(0.8958333f, 1.7453293f),
    };

    public static readonly Key[] SunDiscSize =
    {
        new(0.25f, 2f), new(0.28125f, 1f), new(0.84375f, 1f), new(0.875f, 2f),
    };

    // The white moon's tracks (0xce8d0c, 0xce8d24): azimuth never moves either, the polar angle
    // rides high across the night and sinks to 100° at 04:00 and 22:00, and the size track the
    // two moons share (0xce8c8c) swells them through the middle of the night.
    public const float MoonAzimuth = 0.7853982f; // 45°

    public static readonly Key[] MoonPolar =
    {
        new(0f, 0.6108652f), new(0.0034722f, 0.6108652f), new(0.1666667f, 1.7453293f),
        new(0.9166667f, 1.7453293f), new(0.9965278f, 0.6108652f),
    };

    public static readonly Key[] MoonSize =
    {
        new(0.0416667f, 1f), new(0.1666667f, 1.5f), new(0.9166667f, 1.5f), new(0.9993056f, 1f),
    };

    // The second moon's azimuth (0xce8ccc), read at its own phase: the client runs it on a 1.7-day
    // cycle of the day count and the time of day, ((day + time) mod 1.7) / 1.7. The editor has no
    // day count to carry, so the cycle runs on the time of day alone and the moon simply trails
    // the slider.
    public static readonly Key[] Moon02Azimuth =
    {
        new(0f, 2.3561945f), new(0.1666667f, 2.6179939f), new(0.9166667f, 2.8797933f),
    };

    // The client's body direction: the azimuth and polar angle become (cos a·sin p, sin a·sin p,
    // cos p) in the client's own space, z up, and the scene turns that into (−x, z, −y) - the same
    // turn the lighting sun already goes through in Lighting.SetDayHour, which is what keeps the
    // disc overhead at noon the way the light's own sun is.
    public static OpenTK.Mathematics.Vector3 BodyDir(float azimuth, float polar)
    {
        float sp = MathF.Sin(polar);
        return new OpenTK.Mathematics.Vector3(
            -MathF.Cos(azimuth) * sp,
            MathF.Cos(polar),
            -MathF.Sin(azimuth) * sp);
    }
}
