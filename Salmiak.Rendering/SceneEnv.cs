using OpenTK.Mathematics;
using Salmiak.Core.Formats;

namespace Salmiak.Rendering;

public static class SceneEnv
{
    public static Vector3 HorizonColor = new(0.62f, 0.71f, 0.82f);
    public static Vector3 ZenithColor  = new(0.24f, 0.42f, 0.72f);
    public static float FogStart = 700f;
    public static float FogEnd   = 1350f;

    public static Vector3 Ambient  = new(0.5f, 0.5f, 0.5f);
    public static Vector3 Diffuse  = new(1f, 1f, 1f);

    // The game's fog is not a straight ramp over start..end: the distance through that band is
    // curved by this exponent, which Lighting reads off the zone's own fog band.
    public static float FogRate = 1.5f;

    public static Vector3 LightTint = new(1f, 1f, 1f);

    // What a shadow does to the ground it sits on. The client's shadow pass is a modulate drawn in
    // the zone's own darkened ambient rather than in black, which is why a shadow in game reads as a
    // cool dark ground and not as a hole: a 1-bit MCSH cell covers the ground fully and still leaves
    // that colour through.
    public static Vector3 ShadowColor = new(0.169f, 0.169f, 0.169f);

    // How much of that colour the pass lands, which is the same pass's own alpha: the zone's shadow
    // band carries it as a byte of its own and the ground keeps the rest of its light, so a stock
    // shadow stays a third of the way to the tint instead of going all the way to it.
    public static float ShadowOpacity = ZoneLighting.ShadowOpacityFallback;

    // How much of the ground's sheen the scene shows. The client keeps this as a whole setting of
    // its own (its specular console variable is a strength, not an on/off), and the editor runs it
    // at a half: the sheen sits over the sun's light, and at full it adds another whole copy of a
    // bright layer's colour over it, which clips sun-facing grass and rock to white.
    public static float Specular = 0.5f;
}
