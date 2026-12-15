using OpenTK.Mathematics;
using Salmiak.Core.Formats;

namespace Salmiak.Rendering;

public static class SceneEnv
{
    public static Vector3 HorizonColor = new(0.62f, 0.71f, 0.82f);
    public static Vector3 ZenithColor  = new(0.24f, 0.42f, 0.72f);
    public static float FogStart = 700f;
    public static float FogEnd   = 1350f;

    // The sky dome's four middle rings, between the zenith colour at the apex and the horizon
    // colour at the rim. The client colours its dome from six colour bands of the zone's light
    // (its bands 2 to 7, the apex down to the rim) and moves them toward the dawn glow at the
    // hours the glow track names; Lighting fills these from the zone's bands 4 to 7. A zone that
    // carries no bands gets the plain ramp between the two colours the dome already had, so the
    // dome reads the same with and without a Light.dbc to read.
    public static Vector3 SkyRing1 = Ramp(0.2f);
    public static Vector3 SkyRing2 = Ramp(0.4f);
    public static Vector3 SkyRing3 = Ramp(0.6f);
    public static Vector3 SkyRing4 = Ramp(0.8f);

    // The flat colour the client draws the sun disc and both moons with: its colour band 9, the
    // band every body's colour is copied from at the light table's build. Lighting fills it from
    // the zone's band 10; a zone without one keeps white, which is what the bodies' own colour
    // stands in for.
    public static Vector3 CelestialColor = new(1f, 1f, 1f);

    internal static Vector3 Ramp(float t)
        => ZenithColor + (HorizonColor - ZenithColor) * t;

    public static Vector3 Ambient  = new(0.5f, 0.5f, 0.5f);
    public static Vector3 Diffuse  = new(1f, 1f, 1f);

    // The game's fog is not a straight ramp over start..end: the distance through that band is
    // curved by this exponent, which Lighting reads off the zone's own fog band.
    public static float FogRate = 1.5f;

    public static Vector3 LightTint = new(1f, 1f, 1f);

    // Water is not lit the way the ground is: the client tints it with its own pair of colours, read
    // from four more of the zone's light bands and mixed by how deep the surface is at the point.
    // The pair is the river's for the lake waters and the ocean's for the sea, and each colour's own
    // alpha is how much of the bottom shows through at its end of that mix, which the client reads
    // from the LightParams row and Noggit falls back to 0.5 shallow / 1 deep and 0.75 / 1. The alpha
    // rides in the colour's fourth channel, the way the bands keep it, so a mix of the pair carries
    // it along with the channels.
    public static Vector4 WaterLightColor = new(0.48f, 0.62f, 0.76f, 0.5f);
    public static Vector4 WaterDarkColor  = new(0.2f, 0.31f, 0.45f, 1f);
    public static Vector4 OceanLightColor = new(0.4f, 0.62f, 0.9f, 0.75f);
    public static Vector4 OceanDarkColor  = new(0.06f, 0.22f, 0.45f, 1f);

    // What a shadow does to the ground it sits on. The client's shadow pass is a modulate drawn in
    // the zone's own darkened ambient rather than in black, which is why a shadow in game reads as a
    // cool dark ground and not as a hole: a 1-bit MCSH cell covers the ground fully and still leaves
    // that colour through.
    public static Vector3 ShadowColor = new(0.169f, 0.169f, 0.169f);

    // How much of that colour the pass lands, which is the same pass's own alpha: the zone's shadow
    // band carries it as a byte of its own and the ground keeps the rest of its light, so a stock
    // shadow stays a third of the way to the tint instead of going all the way to it.
    public static float ShadowOpacity = ZoneLighting.ShadowOpacityFallback;

    // How much of the sheen the scene shows, on the ground and on sea and lake alike. The client
    // keeps this as a whole setting of its own (its specular console variable is a strength, not an
    // on/off), and the editor runs it at a half: the sheen sits over the sun's light, and at full it
    // adds another whole copy of a bright layer's colour over it, which clips sun-facing grass and
    // rock to white. Each pass keeps its own shininess, the ground's 20 and the water's 6.0, in its
    // own shader.
    public static float Specular = 0.5f;
}
