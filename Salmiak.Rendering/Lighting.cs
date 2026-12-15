using System;
using OpenTK.Mathematics;
using Salmiak.Core.Formats;

namespace Salmiak.Rendering;

// The world's own light, in the shape the game and Noggit draw it with: one sun, a direction that
// depends only on the time of day, and colours that come from the zone's Light.dbc. The renderer
// shaders then keep the shading form those two use, with these values as its uniforms.
//
// The direction is read straight off the client: DayNight::SetDirection keeps the sun's azimuth at
// the one constant 3.926991 radians for the whole day and lerps its elevation between two values
// over the four quarters of a day, and World.cpp hands the resulting m_light1.m_dir to the light.
// That direction is the way the light travels, and Noggit's shaders turn it into the way to the sun
// by negating it, so the vector stored below is already the way to the sun, in this GL space.
public static class Lighting
{
    // A day is 2880 of these, half a minute each from midnight to midnight, which is the unit the
    // Light.dbc colour bands key their frames on.
    public static float DayKey = 1440f;
    public static float DayHour => DayKey / 120f;

    // The direction to the sun, in GL space. Noon sits at the day's high elevation and points the
    // same way the shadow bake's validated sun did, and the low-elevation pair it passes through is
    // the direction a bake of preset 42/63 bakes against.
    public static Vector3 SunDir = new(-0.5647f, 0.6018f, -0.5647f);

    // The same sun in a model's own space, which stands with its up along Z while the scene's up
    // is Y: the renderers turn a model into the scene with an axis fix, and a drawing that shows a
    // model whole and on its own - a drawer's thumbnail - keeps the model as it came off the file
    // with no axis fix in front of it, so it has to have the sun turned the same way round. Asked
    // for in the scene's space instead, the sun comes in sideways and leaves roofs, and every wall
    // that faces away from it, on the ambient half alone.
    public static Vector3 SunDirModel => new(SunDir.X, -SunDir.Z, SunDir.Y);

    // The zone's two light colours live on SceneEnv, which is what the renderers read: ambient is
    // what a surface facing away from the sun is lit by, diffuse is what the sun itself adds. Both
    // belong to the zone sampled at the place looked at.
    //
    // The sky reads more of the same bands than the ground does: the dome's four middle rings are
    // bands 4 to 7 and the sun and moons their flat colour is band 10, both carried on the sample
    // the zone was asked for, and both landed on SceneEnv with the rest.

    // Noggit's fog far clip: 791.666687 for vanilla zones, 1583.333374 for wrath/tbc ones. The
    // curve exponent below is read off this, so a zone whose fog range reaches past it gets the
    // gentlest curve instead of a steep one.
    public static float FogFarClip = 791.666687f;

    // The day's elevation table, in radians: the high and the low value, twice, for the day's four
    // quarters. The client keeps the azimuth as the one constant its table is read against.
    private static readonly float[] Phi = { 2.2165682f, 1.9198623f, 2.2165682f, 1.9198623f };
    private static readonly float Azimuth = 3.926991f;

    // Setting the hour moves the sun and re-keys the colour bands, which are looked up at the
    // camera on the next frame.
    public static void SetDayHour(float hour)
    {
        hour = hour % 24f;
        if (hour < 0f) hour += 24f;
        DayKey = hour * 120f;

        var progress = hour / 24f;
        var quarter = (int)(progress / 0.25f);
        if (quarter > 3) quarter = 3;
        var rise = progress / 0.25f - quarter;
        var elev = Phi[quarter] + (Phi[(quarter + 1) & 3] - Phi[quarter]) * rise;

        // The client's travel direction is (cosAz·sinEl, sinAz·sinEl, cosEl); negated and turned
        // into this GL space, that is the vector below.
        var sinElev = MathF.Sin(elev);
        SunDir = new(sinElev * MathF.Cos(Azimuth), -MathF.Cos(elev), sinElev * MathF.Sin(Azimuth));
    }

    // The zone's colours and fog, as sampled at the camera. Noggit keeps fog as a curve over the
    // zone's own start and end rather than a straight ramp, and its exponent comes from how much of
    // the fog far clip the range takes up.
    public static void ApplyZone(ZoneLighting.Sampled sky)
    {
        // The bands come from the file formats, which keep their own numbers; the scene keeps the
        // ones the shaders are handed, so the colours are turned over here.
        SceneEnv.Ambient = (Vector3) sky.Ambient;
        SceneEnv.Diffuse = (Vector3) sky.Diffuse;
        SceneEnv.HorizonColor = (Vector3) sky.FogColor;
        SceneEnv.ZenithColor = (Vector3) sky.SkyTop;
        SceneEnv.SkyRing1 = (Vector3) sky.SkyRing1;
        SceneEnv.SkyRing2 = (Vector3) sky.SkyRing2;
        SceneEnv.SkyRing3 = (Vector3) sky.SkyRing3;
        SceneEnv.SkyRing4 = (Vector3) sky.SkyRing4;
        SceneEnv.CelestialColor = (Vector3) sky.Celestial;
        SceneEnv.ShadowColor = ShadowOf((Vector3) sky.Ambient);
        SceneEnv.ShadowOpacity = sky.ShadowOpacity;
        EditorFogBand(sky.FogEndYards, sky.FogMultiplier);
        // The water's colours ride with the rest of the zone's: the shaders read them straight off
        // the scene, and the alpha of each is what the mix carries, so it goes over as it is.
        SceneEnv.WaterLightColor = (Vector4) sky.RiverLight;
        SceneEnv.WaterDarkColor = (Vector4) sky.RiverDark;
        SceneEnv.OceanLightColor = (Vector4) sky.OceanLight;
        SceneEnv.OceanDarkColor = (Vector4) sky.OceanDark;
    }

    // The colour the client's shadow pass is drawn in, and the band that says how much of it lands.
    // Its light state keeps a shadow colour of its own (DayNight::SetLightColors, 0x7EE750: the band
    // 1 ambient with each channel (c + 3)·85 >> 8, and the alpha of that colour set from the band 8
    // shadow entry), that colour becomes an eight-by-eight texture of its own (CWorld::SetShadowColor,
    // 0x780660), and the chunk's shadow pass is one more blend drawn with that texture and the shadow
    // map as its two stages (CMapRenderChunk::RenderMultiPassAlpha, 0x7D0D70). So shadowed ground is
    // mixed toward the tint by the band's byte, not multiplied by it: the tint alone is the zone's
    // ambient at about a third of itself - a whole byte of the band rather than a float scale, which
    // is what keeps the tint the client's own byte arithmetic gives, and the default 0x7f7f7f of a
    // zone with nothing to read darkens to 43. The strength is the zone's own byte: the bands of this
    // data carry it in the 0x42..0xCC range, so a stock shadow is well short of the tint.
    private static Vector3 ShadowOf(Vector3 ambient)
        => new(ShadowOfChannel(ambient.X), ShadowOfChannel(ambient.Y), ShadowOfChannel(ambient.Z));

    private static float ShadowOfChannel(float channel)
    {
        var c = (int)Math.Clamp(MathF.Round(channel * 255f), 0f, 255f);
        return ((c + 3) * 85 >> 8) / 255f;
    }

    // The fog band the scene draws with, from the zone's own distance and multiplier. The client
    // fogs from wherever its multiplier puts the near end, which is right at the controls but
    // drowns the map an editor reads, so the far end stays the zone's own and the near end is
    // pushed out to how much of the view the editor wants clear: the zone's fog colour and its
    // distance still carry the zone, and a zone whose fog reaches farther than the editor's own
    // band still loses its horizon that far out.
    private static void EditorFogBand(float zoneEnd, float multiplier)
    {
        var end = Math.Max(zoneEnd, EditorFogEnd);
        var start = Math.Max(end * (multiplier <= 0f ? 0.1f : multiplier), end - EditorClearReach);
        SceneEnv.FogStart = start;
        SceneEnv.FogEnd = end;
        var range = end - start;
        SceneEnv.FogRate = range <= FogFarClip ? (1f - range / FogFarClip) * 5.5f + 1.5f : 1.5f;
    }

    // How far the editor keeps the view clear, and the far end its own band fades to when the zone
    // does not reach that far: the numbers the editor used before the zone's fog was read at all.
    private static readonly float EditorClearReach = 650f;
    private static readonly float EditorFogEnd = 1350f;

    // No zone data to read, so the scene keeps a plain daylight of its own: the client's own default
    // vertex colour is 0x7f7f7f per channel, which is the mid-grey ambient that shading stands in
    // for when a zone's Light.dbc cannot be read, and the fog falls back to the editor's own band.
    public static void ApplyDefault()
    {
        SceneEnv.Ambient = new(0.498f, 0.498f, 0.498f);
        SceneEnv.Diffuse = new(1f, 1f, 1f);
        // No zone to read the sky's rings and the bodies' colour from, so they go back to the plain
        // ramp between the two colours the dome had before the bands were read at all.
        SceneEnv.SkyRing1 = SceneEnv.Ramp(0.2f);
        SceneEnv.SkyRing2 = SceneEnv.Ramp(0.4f);
        SceneEnv.SkyRing3 = SceneEnv.Ramp(0.6f);
        SceneEnv.SkyRing4 = SceneEnv.Ramp(0.8f);
        SceneEnv.CelestialColor = new(1f, 1f, 1f);
        SceneEnv.ShadowColor = ShadowOf(SceneEnv.Ambient);
        SceneEnv.ShadowOpacity = ZoneLighting.ShadowOpacityFallback;
        // No zone to read the water colours from, so they go back to the stand-ins the zones that
        // never set the bands get: the blues the vanilla client's own water shows.
        SceneEnv.WaterLightColor = (Vector4) ZoneLighting.FallbackRiverLight;
        SceneEnv.WaterDarkColor = (Vector4) ZoneLighting.FallbackRiverDark;
        SceneEnv.OceanLightColor = (Vector4) ZoneLighting.FallbackOceanLight;
        SceneEnv.OceanDarkColor = (Vector4) ZoneLighting.FallbackOceanDark;
        EditorFogBand(0f, 0f);
    }
}
