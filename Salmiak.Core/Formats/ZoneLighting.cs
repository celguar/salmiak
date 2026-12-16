using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace Salmiak.Core.Formats;

public sealed class ZoneLighting
{
    public const int IntBandsPerParam = 18;
    public const int FloatBandsPerParam = 6;
    public const int DefaultNightParam = 16;

    private const int FMap = 1, FX = 2, FZ = 4, FFall0 = 5, FFall1 = 6, FParamClear = 7;

    public DbcFile Light = null!;
    public DbcFile Params = null!;
    public DbcFile IntBand = null!;
    public DbcFile FloatBand = null!;

    private readonly Dictionary<uint, int> _intById = new();
    private readonly Dictionary<uint, int> _floatById = new();
    public bool LightDirty { get; private set; }
    private bool _bandsDirty;

    public static ZoneLighting Load(Func<string, Stream> open)
    {
        var z = new ZoneLighting();
        using (var s = open(@"DBFilesClient\Light.dbc")) z.Light = DbcFile.Read(s);
        using (var s = open(@"DBFilesClient\LightParams.dbc")) z.Params = DbcFile.Read(s);
        using (var s = open(@"DBFilesClient\LightIntBand.dbc")) z.IntBand = DbcFile.Read(s);
        using (var s = open(@"DBFilesClient\LightFloatBand.dbc")) z.FloatBand = DbcFile.Read(s);
        for (int i = 0; i < z.IntBand.RecordCount; i++) z._intById[z.IntBand.GetU(i, 0)] = i;
        for (int i = 0; i < z.FloatBand.RecordCount; i++) z._floatById[z.FloatBand.GetU(i, 0)] = i;
        return z;
    }

    public readonly record struct Zone(
        int RecIndex, uint Id, int MapId, int TileX, int TileY,
        float Falloff0, float Falloff1, uint Param, float AmbientLum, bool IsNight,
        int TileX0, int TileY0, int TileX1, int TileY1, bool IsGlobal)
    {
        public string TileSpan => IsGlobal ? "whole map"
            : TileX0 == TileX1 && TileY0 == TileY1 ? $"tile ({TileX0},{TileY0})"
            : $"tiles ({TileX0}–{TileX1}, {TileY0}–{TileY1})";
    }

    private const float DbcCoordScale = 36f;
    private const float TileSize = 533.33333f;

    public List<Zone> ListZones(int continentId)
    {
        var list = new List<Zone>();
        for (int i = 0; i < Light.RecordCount; i++)
        {
            if (Light.GetI(i, FMap) != continentId) continue;
            float x = Light.GetF(i, FX), zc = Light.GetF(i, FZ);
            int tx = (int)(x / DbcCoordScale / TileSize), ty = (int)(zc / DbcCoordScale / TileSize);
            uint param = Light.GetU(i, FParamClear);
            float f1 = Light.GetF(i, FFall1);
            bool global = f1 <= 1f;
            float rTiles = global ? 0f : f1 / DbcCoordScale / TileSize;
            int tx0 = Math.Clamp((int)(x / DbcCoordScale / TileSize - rTiles), 0, 63);
            int ty0 = Math.Clamp((int)(zc / DbcCoordScale / TileSize - rTiles), 0, 63);
            int tx1 = Math.Clamp((int)(x / DbcCoordScale / TileSize + rTiles), 0, 63);
            int ty1 = Math.Clamp((int)(zc / DbcCoordScale / TileSize + rTiles), 0, 63);
            list.Add(new Zone(i, Light.GetU(i, 0), continentId, tx, ty,
                Light.GetF(i, FFall0), f1, param,
                AmbientLuminance(param), param == DefaultNightParam,
                tx0, ty0, tx1, ty1, global));
        }
        return list;
    }

    private float AmbientLuminance(uint param)
    {
        if (param == 0) return 999f;
        if (!_intById.TryGetValue((param - 1) * IntBandsPerParam + 2, out int idx)) return 999f;
        uint num = IntBand.GetU(idx, 1);
        float max = 0f;
        for (int k = 0; k < (int)num && k < 16; k++)
        {
            uint v = IntBand.GetU(idx, 18 + k);
            max = Math.Max(max, 0.299f * ((v >> 16) & 0xFF) + 0.587f * ((v >> 8) & 0xFF) + 0.114f * (v & 0xFF));
        }
        return max;
    }

    public void MakeNight(int lightRecIndex, float darkness = 1f, int baseParam = DefaultNightParam)
    {
        int param = darkness >= 0.999f ? baseParam : EnsureDarkParam(baseParam, Math.Clamp(darkness, 0.05f, 1f));
        Light.SetU(lightRecIndex, FParamClear, (uint)param);
        Light.SetU(lightRecIndex, FParamClear + 2, (uint)param);
        LightDirty = true;
    }

    private int _darkParamId = -1;

    private int EnsureDarkParam(int baseParam, float darkness)
    {
        if (_darkParamId >= 0) return _darkParamId;

        uint maxP = 0;
        for (int i = 0; i < Params.RecordCount; i++) maxP = Math.Max(maxP, Params.GetU(i, 0));
        uint n = maxP + 1;

        int pIdx = Params.IndexOfId((uint)baseParam);
        if (pIdx < 0) return baseParam;
        int np = Params.AddRecord(Params.Records[pIdx]);
        Params.SetU(np, 0, n);

        for (int k = 1; k <= IntBandsPerParam; k++)
        {
            if (!_intById.TryGetValue((uint)((baseParam - 1) * IntBandsPerParam + k), out int src)) continue;
            int ni = IntBand.AddRecord(IntBand.Records[src]);
            IntBand.SetU(ni, 0, (uint)((n - 1) * IntBandsPerParam + k));
            for (int j = 0; j < 16; j++)
                IntBand.SetU(ni, 18 + j, ScaleColor(IntBand.GetU(ni, 18 + j), darkness));
        }
        for (int k = 1; k <= FloatBandsPerParam; k++)
        {
            if (!_floatById.TryGetValue((uint)((baseParam - 1) * FloatBandsPerParam + k), out int src)) continue;
            int nf = FloatBand.AddRecord(FloatBand.Records[src]);
            FloatBand.SetU(nf, 0, (uint)((n - 1) * FloatBandsPerParam + k));
        }

        _bandsDirty = true;
        _darkParamId = (int)n;
        return _darkParamId;
    }

    private static uint ScaleColor(uint v, float f)
    {
        uint b0 = (uint)Math.Clamp((int)((v & 0xFF) * f + 0.5f), 0, 255);
        uint b1 = (uint)Math.Clamp((int)(((v >> 8) & 0xFF) * f + 0.5f), 0, 255);
        uint b2 = (uint)Math.Clamp((int)(((v >> 16) & 0xFF) * f + 0.5f), 0, 255);
        return (v & 0xFF000000u) | (b2 << 16) | (b1 << 8) | b0;
    }

    // The water's own two colours, per kind. The client's liquid shaders aren't lit by the ground's
    // ambient and diffuse at all: they mix a light and a dark colour by how deep the surface is at
    // the vertex, and Noggit fills those four from light bands 15..18 of the zone's parameter, in
    // its own order - ocean light, ocean dark, river light, river dark (WorldRender.cpp 2006-2037).
    // The alpha of each is not a band but one number from the zone's LightParams row, so the colours
    // come over as vec4s with their alpha already in place; Noggit's own stand-ins for a missing
    // LightParams row are 0.75 shallow / 1 deep and 0.5 / 1 (Sky.h). Vanilla carries no liquid bands
    // at all - it has no LiquidType.dbc and its LightIntBand stops at 14 - so a zone that doesn't
    // set them is left at the blues its water actually shows, which is what these constants are for.
    public readonly record struct Sampled(
        Vector3 Ambient, Vector3 Diffuse, Vector3 SkyTop, Vector3 FogColor,
        float FogEndYards, float FogMultiplier, float ShadowOpacity,
        Vector4 RiverLight, Vector4 RiverDark, Vector4 OceanLight, Vector4 OceanDark,
        Vector3 SkyRing1, Vector3 SkyRing2, Vector3 SkyRing3, Vector3 SkyRing4,
        Vector3 Celestial);

    // The liquid colours of a zone that never set the bands: the blues the vanilla client's own
    // water reads, for lake and sea, taken a step apart in the same hue so a deep shore still
    // separates from shallow water the way the bands of the zones that do set them do.
    public static readonly Vector4 FallbackRiverLight = new(0.450f, 0.546f, 0.679f, 0.5f);
    public static readonly Vector4 FallbackRiverDark = new(0.043f, 0.075f, 0.259f, 1f);
    public static readonly Vector4 FallbackOceanLight = new(0.220f, 0.341f, 0.573f, 0.75f);
    public static readonly Vector4 FallbackOceanDark = new(0.000f, 0.051f, 0.204f, 1f);

    // The strength a shadow darkens the ground with, the red byte of the zone's own shadow band as
    // a fraction. The client's shadow pass is an alpha blend, so this is that pass's alpha rather
    // than a darkening: the vanilla bands carry it anywhere from 0x42 to 0xCC, with 0x4D and 0x42
    // the pair most zones settle on, and a zone that never set the band is left at that same value
    // so its shadows still read instead of going clear.
    public const float ShadowOpacityFallback = 0x4D / 255f;

    private const float MapHalf = 32f * TileSize;

    // The colours and fog a spot is lit with, at one time of day in the 0..2880 half-minute unit
    // the bands key on. The map's whole-map light lights everything and the light zone that reaches
    // the spot is mixed over it by how far inside that zone's falloff the spot sits.
    public Sampled SampleAt(int continent, float glX, float glZ, float time)
    {
        float lx = 36f * (glX + MapHalf), lz = 36f * (glZ + MapHalf);
        uint defParam = 0, zoneParam = 0;
        float bestW = 0f;
        for (int i = 0; i < Light.RecordCount; i++)
        {
            if (Light.GetI(i, FMap) != continent) continue;
            float f1 = Light.GetF(i, FFall1);
            uint p = Light.GetU(i, FParamClear);
            if (f1 <= 1f) { if (defParam == 0) defParam = p; continue; }
            float dx = Light.GetF(i, FX) - lx, dz = Light.GetF(i, FZ) - lz;
            float dist = MathF.Sqrt(dx * dx + dz * dz);
            if (dist >= f1) continue;
            float f0 = Light.GetF(i, FFall0);
            float w = f1 > f0 ? Math.Clamp((f1 - dist) / (f1 - f0), 0f, 1f) : 1f;
            if (w > bestW) { bestW = w; zoneParam = p; }
        }
        return Blend(defParam, zoneParam, bestW, time);
    }

    // The same, for a map that is not one of the two continents: the client keys its light list
    // on the map's own id, not on a continent - entering a map gathers the Light records whose
    // map column is that id (tables 0x6d6170), the record at (0, 0, 0) is the map's whole-map
    // base light and the rest are area lights blended by distance. Dungeons and custom maps
    // carry their own rows there, so a map without a continent still gets a sky and fog of its
    // own. Its whole-map rule is the position and not the falloff, though: Ahn'Qiraj's single
    // row sits at the origin with a falloff of 480/837, which the continent rule above would
    // mistake for an area light. Null when the map carries no rows at all: the client falls
    // back to its id-1 record there, but that global quirk has no business lighting a park the
    // editor invented, and the plain default light stands in better.
    public Sampled? SampleForMap(int mapId, float glX, float glZ, float time)
    {
        float lx = 36f * (glX + MapHalf), lz = 36f * (glZ + MapHalf);
        uint defParam = 0, zoneParam = 0;
        float bestW = 0f;
        bool any = false;
        for (int i = 0; i < Light.RecordCount; i++)
        {
            if (Light.GetI(i, FMap) != mapId) continue;
            any = true;
            float f1 = Light.GetF(i, FFall1);
            uint p = Light.GetU(i, FParamClear);
            float x = Light.GetF(i, FX), y = Light.GetF(i, 3), z = Light.GetF(i, FZ);
            if ((x == 0f && y == 0f && z == 0f) || f1 <= 1f) { if (defParam == 0) defParam = p; continue; }
            float dx = x - lx, dz = z - lz;
            float dist = MathF.Sqrt(dx * dx + dz * dz);
            if (dist >= f1) continue;
            float f0 = Light.GetF(i, FFall0);
            float w = f1 > f0 ? Math.Clamp((f1 - dist) / (f1 - f0), 0f, 1f) : 1f;
            if (w > bestW) { bestW = w; zoneParam = p; }
        }
        return any ? Blend(defParam, zoneParam, bestW, time) : null;
    }

    // The bands of the two parameters a spot ended up between, mixed by the weight the spot sits
    // at: the whole-map light under everything and the zone that reaches it over.
    private Sampled Blend(uint defParam, uint zoneParam, float bestW, float time)
    {
        if (defParam == 0) defParam = zoneParam != 0 ? zoneParam : (uint)DefaultNightParam;
        if (zoneParam == 0) zoneParam = defParam;

        Vector3 amb = Vector3.Lerp(IntBandColor(defParam, 2, time), IntBandColor(zoneParam, 2, time), bestW);
        Vector3 dif = Vector3.Lerp(IntBandColor(defParam, 1, time), IntBandColor(zoneParam, 1, time), bestW);
        Vector3 top = Vector3.Lerp(IntBandColor(defParam, 3, time), IntBandColor(zoneParam, 3, time), bestW);
        Vector3 fog = Vector3.Lerp(IntBandColor(defParam, 8, time), IntBandColor(zoneParam, 8, time), bestW);
        float fogD = Lerp(FloatBandValue(defParam, 1, time), FloatBandValue(zoneParam, 1, time), bestW) / 36f;
        // The fog's start is a fraction of its end, and a band that is missing or reads zero means
        // the zone did not set one, which is Noggit's own tenth.
        float mult = Lerp(TryFloatBand(defParam, 2, time, 0f), TryFloatBand(zoneParam, 2, time, 0f), bestW);
        if (mult <= 0f) mult = 0.1f;
        // The shadow band's own colour is unused: only its red byte goes anywhere, and it goes into
        // the alpha of the client's shadow pass, so the blend reads as one number.
        float shadow = Lerp(IntBandColor(defParam, 9, time).X, IntBandColor(zoneParam, 9, time).X, bestW);
        if (shadow <= 0f) shadow = ShadowOpacityFallback;
        // The liquid colours read the same way as every other colour band, and each keeps its own
        // alpha: a zone that carries no liquid bands, or no LightParams row at all, falls back to
        // the same blues and alphas every other zone-less-water spot gets, so a mixed pair of
        // parameters never drags one half's missing read up as a black water.
        var (riverLight, riverDark, oceanLight, oceanDark) = LiquidColors(defParam, zoneParam, bestW, time);
        // The sky dome's own rings and the bodies' colour. The client's dome is coloured from six
        // colour bands - its band 2 at the apex down to its band 7 at the rim - and the sun and
        // moons take their flat colour from its band 9. Its band k is this file's band k + 1 (the
        // client keys a band off 18·param − 17 + k, this file off 18·(param − 1) + b), so the
        // apex and the rim are the SkyTop and the fog colour already read above, and the four in
        // between plus the bodies' colour are read here.
        Vector3 ring1 = Vector3.Lerp(IntBandColor(defParam, 4, time), IntBandColor(zoneParam, 4, time), bestW);
        Vector3 ring2 = Vector3.Lerp(IntBandColor(defParam, 5, time), IntBandColor(zoneParam, 5, time), bestW);
        Vector3 ring3 = Vector3.Lerp(IntBandColor(defParam, 6, time), IntBandColor(zoneParam, 6, time), bestW);
        Vector3 ring4 = Vector3.Lerp(IntBandColor(defParam, 7, time), IntBandColor(zoneParam, 7, time), bestW);
        Vector3 celestial = Vector3.Lerp(IntBandColor(defParam, 10, time), IntBandColor(zoneParam, 10, time), bestW);
        return new Sampled(amb, dif, top, fog, Math.Clamp(fogD, 150f, 5000f), mult, shadow,
            riverLight, riverDark, oceanLight, oceanDark, ring1, ring2, ring3, ring4, celestial);
    }

    // The four liquid colours of a spot, mixed between the map's whole-map parameter and the zone
    // that reaches it by the same weight the colours above use.
    private (Vector4, Vector4, Vector4, Vector4) LiquidColors(uint defParam, uint zoneParam, float bestW, float time)
    {
        var (defOceanLight, defOceanDark, defRiverLight, defRiverDark) = LiquidOf(defParam, time);
        var (zoneOceanLight, zoneOceanDark, zoneRiverLight, zoneRiverDark) = LiquidOf(zoneParam, time);
        return (Vector4.Lerp(defRiverLight, zoneRiverLight, bestW), Vector4.Lerp(defRiverDark, zoneRiverDark, bestW),
                Vector4.Lerp(defOceanLight, zoneOceanLight, bestW), Vector4.Lerp(defOceanDark, zoneOceanDark, bestW));
    }

    // One parameter's four liquid colours, in the order the caller mixes them: ocean light, ocean
    // dark, river light, river dark. The colours are bands 15..18 in Noggit's own order (its
    // SkyColorNames puts ocean light, ocean dark, river light and river dark at the end of the
    // list, and WorldRender fills the UBO in those four), and each colour's alpha is one number
    // from that parameter's LightParams row. A band that reads empty gets the fallback colour, so
    // the vanilla zones that never set a liquid band still get the blues their water shows.
    private (Vector4, Vector4, Vector4, Vector4) LiquidOf(uint param, float time)
    {
        var (oceanShallow, oceanDeep, riverShallow, riverDeep) = LightAlphas(param);
        Vector4 oceanLight = new(BandColorOr(param, 15, FallbackOceanLight, time), oceanShallow);
        Vector4 oceanDark = new(BandColorOr(param, 16, FallbackOceanDark, time), oceanDeep);
        Vector4 riverLight = new(BandColorOr(param, 17, FallbackRiverLight, time), riverShallow);
        Vector4 riverDark = new(BandColorOr(param, 18, FallbackRiverDark, time), riverDeep);
        return (oceanLight, oceanDark, riverLight, riverDark);
    }

    // One band's colour, or the passed stand-in when the zone left it empty: a liquid colour that
    // reads black would draw water that has no light in it at all, which is not what a zone
    // without the bands means.
    private Vector3 BandColorOr(uint param, int band, Vector4 missing, float time)
    {
        var c = IntBandColor(param, band, time);
        return c == Vector3.Zero ? new(missing.X, missing.Y, missing.Z) : c;
    }

    // The four liquid alphas of a parameter, from its LightParams row: the river's two are the
    // water shallow and deep pair, the ocean's its own. A vanilla client has no LightParams.dbc
    // at all and Noggit reads a missing row as 0.75 / 1 for the sea and 0.5 / 1 for the water
    // (Sky.h's own stand-ins), which is what these fallbacks are.
    private (float, float, float, float) LightAlphas(uint param)
    {
        var oceanShallow = FallbackOceanLight.W;
        var oceanDeep = FallbackOceanDark.W;
        var riverShallow = FallbackRiverLight.W;
        var riverDeep = FallbackRiverDark.W;
        if (Params != null && param != 0)
        {
            int p = Params.IndexOfId(param);
            if (p >= 0)
            {
                // A row that reads zero for one of them only says the zone never filled it: an
                // alpha of nothing would draw water you could not see at all.
                oceanShallow = OrFloat(Params.GetF(p, 7), oceanShallow);
                oceanDeep = OrFloat(Params.GetF(p, 8), oceanDeep);
                riverShallow = OrFloat(Params.GetF(p, 5), riverShallow);
                riverDeep = OrFloat(Params.GetF(p, 6), riverDeep);
            }
        }
        return (oceanShallow, oceanDeep, riverShallow, riverDeep);
    }

    private static float OrFloat(float read, float missing) => read <= 0f ? missing : read;

    private Vector3 IntBandColor(uint param, int band, float time)
    {
        if (param == 0 || !_intById.TryGetValue((param - 1) * IntBandsPerParam + (uint)band, out int idx))
            return Vector3.Zero;
        uint num = IntBand.GetU(idx, 1);
        if (num == 0) return Vector3.Zero;
        if (time <= IntBand.GetU(idx, 2)) return Color(IntBand.GetU(idx, 18));
        for (int k = 1; k < (int)num && k < 16; k++)
        {
            uint t0 = IntBand.GetU(idx, 2 + k - 1), t1 = IntBand.GetU(idx, 2 + k);
            if (time <= t1)
            {
                float f = t1 > t0 ? (time - t0) / (t1 - t0) : 0f;
                return Vector3.Lerp(Color(IntBand.GetU(idx, 18 + k - 1)), Color(IntBand.GetU(idx, 18 + k)), f);
            }
        }
        return Color(IntBand.GetU(idx, 18 + (int)num - 1));
    }

    private float FloatBandValue(uint param, int band, float time) => TryFloatBand(param, band, time, 1000f);

    // One band's value at one time, or the passed stand-in when the zone never set that band.
    // Light.dbc keys its frames in half-minutes, the same 0..2880 unit its colours use.
    private float TryFloatBand(uint param, int band, float time, float missing)
    {
        if (param == 0 || !_floatById.TryGetValue((param - 1) * FloatBandsPerParam + (uint)band, out int idx))
            return missing;
        uint num = FloatBand.GetU(idx, 1);
        if (num == 0) return missing;
        if (time <= FloatBand.GetU(idx, 2)) return FloatBand.GetF(idx, 18);
        for (int k = 1; k < (int)num && k < 16; k++)
        {
            uint t0 = FloatBand.GetU(idx, 2 + k - 1), t1 = FloatBand.GetU(idx, 2 + k);
            if (time <= t1)
            {
                float f = t1 > t0 ? (time - t0) / (t1 - t0) : 0f;
                return Lerp(FloatBand.GetF(idx, 18 + k - 1), FloatBand.GetF(idx, 18 + k), f);
            }
        }
        return FloatBand.GetF(idx, 18 + (int)num - 1);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static Vector3 Color(uint v) =>
        new(((v >> 16) & 0xFF) / 255f, ((v >> 8) & 0xFF) / 255f, (v & 0xFF) / 255f);

    public Dictionary<string, byte[]> BuildPatchFiles()
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (LightDirty) files[@"DBFilesClient\Light.dbc"] = Light.Write();
        if (_bandsDirty)
        {
            files[@"DBFilesClient\LightParams.dbc"] = Params.Write();
            files[@"DBFilesClient\LightIntBand.dbc"] = IntBand.Write();
            files[@"DBFilesClient\LightFloatBand.dbc"] = FloatBand.Write();
        }
        return files;
    }
}
