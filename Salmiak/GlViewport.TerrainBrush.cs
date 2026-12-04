using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows.Forms;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using OpenTK.Wpf;
using Salmiak.Core.Formats;
using Salmiak.Core.IO;
using Salmiak.Rendering;

namespace Salmiak;

public sealed partial class GlViewport
{
    private float[] _ring = new float[(BrushSegments + 1) * 3];

    private const int BrushSegments = 48;

    public event Action<float>? BrushRadiusChanged;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public float BrushRadius { get; set; } = 20f;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public float BrushStrength { get; set; } = 40f;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool FlattenMode { get; set; }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool DeleteMode { get; set; }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool SmoothMode { get; set; }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool NoiseMode { get; set; }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public float NoiseGrain { get; set; } = 8f;

    public enum BrushShape { Smooth, Linear, Flat, Sphere }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public BrushShape BrushFalloff { get; set; } = BrushShape.Smooth;

    private static float Falloff(float dist, float radius, BrushShape shape)
    {
        if (dist >= radius) return 0f;
        float t = 1f - dist / radius;
        return shape switch
        {
            BrushShape.Flat   => 1f,
            BrushShape.Linear => t,
            BrushShape.Sphere => MathF.Sqrt(MathF.Max(0f, 1f - (1f - t) * (1f - t))),
            _                 => t * t * (3f - 2f * t),
        };
    }

    private enum SculptTool { Sculpt, Flatten, Delete, Smooth, Noise, Shadow }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool ShadowMode { get; set; }

    //Shadow bake settings: ray-traced shadows from WMO/M2 triangles (ported from WoWViewer's baker).
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    //The sun angles the bake traces along. WoW Viewer's own defaults are 30 / 34, and its vector is
    //(cos H sin R, sin H, cos H cos R) in the client's (X, Y, height) space, which puts "Sun Height
    //30°" on a horizontal axis - a sun about 46° above the ground. The pair below is the nearest
    //whole degrees to the sun the stock 1.12.1 MCSH payloads were baked at: 29 / 33 reads back as
    //45.5° of bearing and 47.2° of height, and it is what the user's own eyes called the closest
    //match. On this compass 45° of bearing is the north-west quarter - the client's azimuth runs
    //clockwise from +X to +Y, with 0° at west, 90° at north, 180° at east, 270° at south, so +X
    //itself is west - so the default sun sits over the north-west and its shadows run to the south-
    //east, the way the stock 1.12.1 maps already draw them. See the sun vector build in PrepareShadowBake
    //for how these two angles become a GL-space ray.
    public float ShadowSunHeight { get; set; } = 29f;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public float ShadowSunRotation { get; set; } = 33f;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    //In ADT units, so 250 is 7.5 chunks of reach. WoW Viewer's own default, 150, only reaches 4.5
    //chunks and clips the crown of the taller trees: at the retail sun, a shadow runs about as far
    //above the ground as the object is tall. Longer rays also mean more work for texels that have
    //nothing near them, so raise it only as far as the scenery actually needs.
    public float ShadowMaxDistance { get; set; } = 250f;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool ShadowDoodads { get; set; } = true;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool ShadowWmos { get; set; } = true;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool ShadowKeepOld { get; set; }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool ShadowTerrainBlocks { get; set; }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool ShadowAlphaTest { get; set; } = true;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    //Alpha ≥ this blocks light. 200 is where the ray-traced trees stop eating the leaves of
    //Blizzard's own shadows; 128 lets too much foliage cast.
    public int ShadowAlphaThreshold { get; set; } = 200;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool ShadowSkipTransparent { get; set; }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool ShadowHighRes { get; set; }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    //Sub-texel rays per texel side: 3 means a 3x3 set of rays across the texel, so 9 rays.
    public int ShadowHighResSamples { get; set; } = 3;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    //How many of those rays have to hit for the texel to be shadowed, so 8 of a 3x3 set lets one
    //ray's worth of leaf holes through. Capped at samples x samples when the bake is prepared.
    public int ShadowHighResThreshold { get; set; } = 8;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    //Only the layers whose texture really has holes go through the ray count above. A layer that is
    //flagged alpha-test but whose picture is opaque - bark, a slatted fence, a wire - blocks light
    //from a single ray, like a WMO wall does, which is what keeps a small prop's shadow solid while
    //a tree crown stays thin. Unchecking puts every alpha-flagged layer back into the ray count.
    public bool ShadowSoftSeeThroughOnly { get; set; } = true;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    //A whole model whose box is smaller than this blocks light from a single ray whatever its
    //textures are, because its shadow is only a few texels wide and a ray count there would only
    //thin it by accident. 0 leaves every model to the pass its textures ask for.
    public float ShadowSolidUnder { get; set; }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    //Display only: paints rendered shadows dark violet so a bake's outline is readable at a glance,
    //which the plain Blizzard dimming often is not. Kept out of the bake options because it changes
    //nothing about what gets ray-traced or exported, and the gamelike look stays the default.
    public bool ShadowHighlight { get; set; }

    //WholeMap bakes every tile the WDT says exists instead of the ones the view happens to hold,
    //which is what lets a whole continent be settled in one go - see the tile-at-a-time walk below.
    public enum BakeScope { SelectedChunks, EditedTiles, AllTiles, WholeMap }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool DoodadFollow { get; set; }

    private float _flattenTarget = float.NaN;

    private uint _noiseSeed;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool RiverMode { get; private set; }

    private readonly List<Vector3> _riverNodes = new();

    private float _riverBedWidth = 14f;

    private float _riverBankWidth = 10f;

    private float _riverDepth = 6f;

    private int _riverWaterType = 1;

    private float _riverWaterDepth = 3f;

    private bool _prevCtrlJ, _prevRvEnter, _prevRvBack;

    private float[] _riverVerts = [];

    private int _riverVertCount;

    public event Action? OpenRiverPicker;

    public float RiverBedWidth => _riverBedWidth;

    public float RiverBankWidth => _riverBankWidth;

    public float RiverDepth => _riverDepth;

    public int RiverWaterType => _riverWaterType;

    public float RiverWaterDepth => _riverWaterDepth;

    public void SetRiverConfig(float bedWidth, float bankWidth, float depth, int waterType, float waterDepth)
    {
        _riverBedWidth = Math.Clamp(bedWidth, 4f, 60f);
        _riverBankWidth = Math.Clamp(bankWidth, 2f, 40f);
        _riverDepth = Math.Clamp(depth, 1f, 30f);
        _riverWaterType = Math.Clamp(waterType, 0, 4);
        _riverWaterDepth = Math.Clamp(waterDepth, 0.5f, _riverDepth);
        RebuildRiverPreview();
        Notify?.Invoke("River: click waypoints along the terrain, Enter carves, Backspace undoes a point.");
    }

    private int BuildBrushRing(Vector3 center)
    {
        int n = BrushSegments;
        for (int i = 0; i < n; i++)
        {
            float a = MathF.PI * 2f * i / n;
            float x = center.X + MathF.Cos(a) * BrushRadius;
            float z = center.Z + MathF.Sin(a) * BrushRadius;
            float y = HeightAtGL(x, z);
            if (float.IsNaN(y)) y = center.Y;
            _ring[i * 3] = x; _ring[i * 3 + 1] = y + 0.4f; _ring[i * 3 + 2] = z;
        }
        return n;
    }

    private void EditStep(float dt)
    {
        if (_terrain == null || _wdt == null) return;
        if (!string.IsNullOrEmpty(PlaceDoodad)) return;
        //The chunk picker of the Shadows tool is a click target, not a brush: while chunks are
        //being picked nothing may sculpt, otherwise a selection click also lifts the terrain.
        if (BakeChunksMode) return;
        if (!PickTerrain(_mouseX, _mouseY, out var hit)) return;

        if (TextureMode)
        {
            if (RoadMode) { if (RoadReady) ApplyRoadBrush(hit); return; }
            if (AutoPaintMode) { if (AutoPaintReady) ApplyAutoPaintBrush(hit); return; }
            bool erase = (GetAsyncKeyState((int)Keys.ControlKey) & 0x8000) != 0;
            if (erase && (!string.IsNullOrEmpty(PaintTexture) || PaintLayer >= 1)) { ApplyEraseBrush(hit, dt); return; }
            if (!string.IsNullOrEmpty(PaintTexture)) ApplyPaintBrush(hit, dt);
            return;
        }

        if (RiverMode) return;
        if (ShadowMode && !BakeChunksMode) { ApplyShadowBrush(hit, (GetAsyncKeyState((int)Keys.ControlKey) & 0x8000) != 0); return; }
        if (DeleteMode) { DeleteTerrainAt(hit, (GetAsyncKeyState((int)Keys.ControlKey) & 0x8000) != 0); return; }
        if (SmoothMode) { ApplySmooth(hit, dt); return; }
        if (NoiseMode) { ApplyNoise(hit, dt); return; }
        if (FlattenMode) ApplyFlatten(hit, dt);
        else
        {
            bool lower = (GetAsyncKeyState((int)Keys.ControlKey) & 0x8000) != 0;
            ApplyBrush(hit, dt, lower);
        }
    }

    private void ApplyShadowBrush(Vector3 hit, bool erase)
    {
        float r = BrushRadius;
        var rebuild = new HashSet<AdtFile>();
        var edited = new HashSet<AdtFile>();

        foreach (var kv in _tileCache)
        {
            var adt = kv.Value;
            if (adt == null) continue;
            if (!TileOverlapsBrush(kv.Key, hit, r)) continue;

            for (int cy = 0; cy < AdtFile.ChunksPerSide; cy++)
            for (int cx = 0; cx < AdtFile.ChunksPerSide; cx++)
            {
                var chunk = adt.Chunks[cy, cx];
                if (chunk == null || !BrushHitsChunk(chunk, hit, r)) continue;
                if (erase && chunk.ShadowMap == null) continue;

                if (_stroke != null && !_stroke.Shadows.ContainsKey(chunk))
                {
                    _stroke.Shadows[chunk] = chunk.ShadowMap != null ? (byte[])chunk.ShadowMap.Clone() : null;
                    _stroke.Tiles.Add(adt);
                }

                bool freshMap = chunk.ShadowMap == null;
                chunk.ShadowMap ??= new byte[4096];
                var map = chunk.ShadowMap;

                float cs = AdtFile.ChunkSize, sx = 64f / cs;
                int rx0 = 64, ry0 = 64, rx1 = -1, ry1 = -1;
                int tX0 = Math.Clamp((int)MathF.Floor((hit.X - r + chunk.Position.Y) * sx), 0, 63);
                int tX1 = Math.Clamp((int)MathF.Ceiling((hit.X + r + chunk.Position.Y) * sx), 0, 63);
                int tZ0 = Math.Clamp((int)MathF.Floor((hit.Z - r + chunk.Position.X) * sx), 0, 63);
                int tZ1 = Math.Clamp((int)MathF.Ceiling((hit.Z + r + chunk.Position.X) * sx), 0, 63);
                bool changed = false;

                for (int tz = tZ0; tz <= tZ1; tz++)
                for (int txp = tX0; txp <= tX1; txp++)
                {
                    //Same grid as the baker: texel (txp, tz) covers ChunkSize/64 of ground and is
                    //painted at the middle of that cell, which is where the client and the terrain
                    //shader read it back, so strokes land on the cells the rays would have filled.
                    float gx = -(chunk.Position.Y - (txp + 0.5f) * cs / 64f);
                    float gz = -(chunk.Position.X - (tz + 0.5f) * cs / 64f);
                    float dx = gx - hit.X, dz = gz - hit.Z;
                    float d = MathF.Sqrt(dx * dx + dz * dz);
                    if (d >= r) continue;
                    float f = Falloff(d, r, BrushFalloff);
                    if (f < 0.999f && f < Fbm(gx * 2.3f, gz * 2.3f)) continue;

                    int idx = tz * 64 + txp;
                    byte nv = erase ? (byte)0 : (byte)255;
                    if (map[idx] == nv) continue;
                    map[idx] = nv;
                    changed = true;
                    if (txp < rx0) rx0 = txp; if (txp > rx1) rx1 = txp;
                    if (tz < ry0) ry0 = tz; if (tz > ry1) ry1 = tz;
                }

                if (!changed) { if (freshMap) chunk.ShadowMap = null; continue; }
                edited.Add(adt);

                if (erase)
                {
                    bool any = false;
                    for (int i = 0; i < 4096 && !any; i++) any = map[i] != 0;
                    if (!any) { chunk.ShadowMap = null; rebuild.Add(adt); continue; }
                }

                if (freshMap) rebuild.Add(adt);
                else if (!rebuild.Contains(adt) && _terrain!.TryGetChunkShadow(adt, cy, cx, out int glId))
                {
                    TextureCache.UpdateAlphaRect(glId, map, rx0, ry0, rx1 - rx0 + 1, ry1 - ry0 + 1);
                    _dirtyAlpha.Add(glId);
                }
                else rebuild.Add(adt);
            }
        }

        foreach (var adt in rebuild) { edited.Add(adt); _terrain!.RebuildTile(adt, _texCache); }
        foreach (var adt in edited) MarkEdited(adt);
    }

    //A ray bake is a job, not a call: the viewport render loop resumes it frame by frame so the
    //window keeps drawing (and the sidebar bar keeps moving) while thousands of texels are tested.
    private sealed class BakeJob
    {
        public List<(AdtFile Adt, MapChunk Ch)> Targets = new();
        public List<ShadowOcc> Wmos = new();
        public List<ShadowOcc> M2s = new();
        public ShadowOpt Opt = null!;
        public Stroke Rec = null!;
        public bool[] Touched = [];
        public Vector3 Sun;
        public float MaxDist, Cs, TexStep;
        public int SubSamples, SubThreshold;
        public int Index;
        //Current slice size, in chunks; 0 until the first slice has been timed.
        public int Slice;
        //The ground each target's rays start on, as the span of the tile it lives in: the box test
        //below needs it per chunk, and a chunk's own heightmap is not enough because a texel on a
        //chunk border leans on the next chunk's height vertices, which can be much higher or lower.
        public float[] HyLo = [], HyHi = [];
        public string Map = "";
        //A whole-map bake walks one tile per turn, so the bar it fills cannot be counted in the
        //chunks of a single tile: the job is told how many chunks the earlier tiles already
        //finished and how many the whole map has, and reports those two instead of its own.
        public bool Whole;
        public int BaseDone, TotalChunks;
        //What the rays actually found, counted per chunk so a walk can be read out loud rather than
        //inferred from how long it took: a bake that found no ground to trace from, or no model in
        //reach to trace against, finishes just as fast as one that traced, and only the counts tell
        //those three apart - no ground, no occluders, or rays that agreed with the file's own bits.
        public int[] TexGround = [], TexNoGround = [], TexShadow = [];
    };

    private BakeJob? _job;

    //A bake that was only asked for: the click queues it, the render loop gathers on a later frame.
    //Gathering is not cheap (CPU copies of every WMO group and M2 model that can reach the chunks,
    //plus one triangle template and box list per geometry) and doing it inside the click spends the
    //whole frame there, so an emptied bar would only be drawn once the rays had already started.
    private BakeScope _queuedScope;
    private bool _bakeQueued;
    private bool _bakeQueuedIdleDrawn;

    //Blocking bake for the map menu, which has no viewport frames to drive the incremental one.
    public int BakeShadows(BakeScope scope)
    {
        if (_job != null) { Notify?.Invoke("Bake shadows: a bake is already running in the viewport, wait for its bar."); return 0; }
        if (_bakeQueued) { Notify?.Invoke("Bake shadows: a bake is queued in the viewport and gathering its models - wait for its bar."); return 0; }
        //A whole map is never baked in one breath: it is hundreds of tiles, and blocking here would
        //sit the window in the middle of the frame that asked for it. The sidebar walks it instead.
        if (scope == BakeScope.WholeMap)
        {
            Notify?.Invoke("Bake shadows: use the shadow sidebar's Whole map button for that - the map menu's bake would freeze the window for the whole continent.");
            return 0;
        }
        _cancelAsked = false;
        _bakeCancelled = false;
        if (!PrepareScopedShadowBake(scope)) return 0;
        BakeChunks(-1);
        return FinishShadowBake();
    }

    //Starts a bake that the viewport render loop walks slice by slice, so the window keeps drawing
    //and the shadow sidebar's progress bar moves while the rays run.
    public bool StartShadowBake(BakeScope scope)
    {
        if (_job != null) { Notify?.Invoke("Bake shadows: a bake is already running - wait until its bar is full."); return false; }
        if (_bakeQueued) { Notify?.Invoke("Bake shadows: the models of the bake you started are still being gathered - wait for its bar."); return false; }
        //Nothing heavy here on pain of the click never reading: the bar is emptied and labelled, the
        //model gather happens in StepBakeFrame, and it gets its own frame, so the sidebar always
        //shows an empty blue bar with "Preparing models" before any ray is traced. A whole-map bake
        //only counts the tiles its WDT promises here, which is a 64 by 64 read of one table.
        _cancelAsked = false;
        _bakeCancelled = false;
        _bakeWholeMap = scope == BakeScope.WholeMap;
        if (_bakeWholeMap && !QueueWholeMap()) { _bakeWholeMap = false; return false; }
        _queuedScope = scope;
        _bakeQueued = true;
        _bakeQueuedIdleDrawn = false;
        //A whole-map walk owns the tile cache: the prefetch thread would otherwise evict the tiles
        //it is holding, or stream a whole map's worth of ADTs after it. It is handed back at the
        //end of the walk.
        if (scope == BakeScope.WholeMap) StopWorker();
        ShadowBakeProgressReset?.Invoke();
        ShadowBakePreparing?.Invoke();
        Notify?.Invoke(scope == BakeScope.WholeMap
            ? "Whole-map bake started - every tile this map's WDT promises, one tile at a time. Watch the bar: it counts chunks across the whole map. Its numbers are also written to whole-bake-diag.txt in the Salmiak folder next to settings.json, which is what the walk can be read from exactly. Ctrl+Z does not undo a whole map; the Cancel button stops the walk and keeps the tiles that finished."
            : "Ray-baking shadows frame by frame - watch the bar under the Bake button, it turns green when the bake lands; Ctrl+Z undoes it.");
        return true;
    }

    //Stops the bake that is running or queued. The chunks the rays already settled are kept: a
    //whole-map bake packs a tile's bits the moment that tile is done, and an ordinary one finishes
    //what it has walked, so a cancel that found the rays stuck costs no work already spent.
    public bool CancelShadowBake()
    {
        if (!_bakeQueued && !_bakeWholeMap && _job == null)
        {
            Notify?.Invoke("Bake shadows: nothing to cancel.");
            return false;
        }
        if (_cancelAsked)
        {
            Notify?.Invoke("Bake shadows: cancel is still being honoured - the bake stops at its next slice.");
            return true;
        }
        _cancelAsked = true;
        Notify?.Invoke(_bakeWholeMap
            ? "Bake shadows: cancelling - the tiles that already finished are kept, the rest of the map is left alone."
            : "Bake shadows: cancelling - the chunks already walked are kept, the rest are left as they were.");
        return true;
    }

    //Every tile the WDT says exists, nearest to the camera first: the stretch the user is looking
    //at settles while they watch, and the rest of the continent follows behind it. One tile at a
    //time, because a continent is hundreds of tiles and a parsed ADT is megabytes - the walk opens
    //a tile, ray-bakes its chunks against that tile and its ring, and keeps only the packed MCSH
    //bits (512 bytes a chunk) that the export patches back into the pristine .adt.
    private bool _bakeWholeMap;
    private volatile bool _cancelAsked;
    private bool _bakeCancelled;
    private readonly List<(int X, int Y)> _wholeQueue = new();
    private readonly HashSet<(int X, int Y)> _wholeLoaded = new();
    private int _wholeTileX = -1, _wholeTileY = -1;
    //The tile the whole-map walk is baking right now, handed straight to the chunk gather: the walk
    //owns the tile cache and drops tiles as it goes, so looking this tile up again by key would work
    //only as long as nothing else evicted it.
    private AdtFile? _wholeAdt;
    private int _wholeTileIdx, _wholeDone, _wholeTotal, _wholeBakedChunks, _wholeBakedTiles;
    //What the rays actually found across the walk, so a whole map that finished in seconds can say
    //why: no ground means the tiles were never really there to trace from, no occluders means the
    //gather found nothing to cast, and ground plus occluders with no shadowed texel means the sun
    //angle or the pass the models were put in is what let the light through.
    private long _wholeGrounded, _wholeNoGround, _wholeShadowed, _wholeWmoSeen, _wholeM2Seen;
    //When the walk started, in the same clock the rest of the viewport reads: a continent is 741
    //tiles and one tile of 256 chunks costs 5-20 s of rays, so the bar alone cannot tell the user
    //whether the walk is running or idling, and the pace it made so far can.
    private long _wholeStartMs;
    //The name of this walk build, printed in its lines: a whole-map walk changes behaviour across
    //builds, and a session that was left running from an older one shows the older walk, so the
    //stamp is what tells a stale build from a walk that genuinely found nothing.
    private const string WalkStamp = "walk v13";
    //Tiles the walk could not trace at all, split the two ways it happens: the WDT promised a cell
    //the archives do not hold, versus a tile that was read but gave no chunks to bake. Only the
    //first explains a walk that finishes in seconds on a real map.
    private int _wholeTilesMissing, _wholeTilesEmpty;
    //The two ways a whole-map tile ends with no dark texel, kept apart because they ask for opposite
    //things: a tile the walk found no models for is open sea or bare grass, and its zero is the
    //truth; a tile that gathered hundreds of WMOs and thousands of M2s and still settled nothing is
    //the ray or the box test that hands those models out being wrong. Saying one number for both is
    //what let a landed walk read as "nothing to cast" when something was in reach and not cast.
    private int _wholeNoModelsTiles, _wholeQuietTiles;
    //The second kind, named: the tiles that gathered models yet produced no shadow, with what they
    //gathered and the ground span their own chunks sit on. A name plus its numbers is what lets the
    //reach probe be aimed at one of them; a bare count could only be guessed at.
    private readonly List<string> _wholeQuietList = new();
    //Why the last tile of a whole-map walk was skipped, so the log can name the guard that refused it
    //rather than guess: "no terrain renderer to bake into" and "no chunks in scope" look identical to
    //the user but ask for opposite fixes.
    private string _wholeLastFail = "";

    //The whole-map walk's numbers are also written to a file next to settings.json: the in-app log is
    //for the user to read, and a photo of it cannot be trusted for the digits the diagnosis is made
    //of. The file holds the same lines in a form that can be read exactly, and it is rewritten as
    //the walk goes, so a walk that is stopped or that dies part way still leaves what it knew.
    private readonly List<string> _wholeDiag = new();
    private string _wholeDiagPath = "";

    //A whole-map bake keeps its results as packed MCSH payloads rather than as parsed tiles, so
    //the export never has to hold a continent in memory: key is the tile, and inside it the
    //"indexX_indexY" the injector reads off each MCNK header of the raw .adt.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(int X, int Y), Dictionary<string, byte[]>> _mapShadows = new();

    //Every tile the WDT says exists, nearest to the camera first: the stretch the user is looking
    //at settles while they watch, and the rest of the continent follows behind it. The count is
    //turned into chunk slots straight away, so the bar can be told its total before a tile is
    //opened - a tile the archives do not hold still owns its full grid of slots, which are counted
    //as walked.
    private bool QueueWholeMap()
    {
        _wholeQueue.Clear();
        _wholeLoaded.Clear();
        _wholeTileX = _wholeTileY = -1;
        _wholeAdt = null;
        _wholeTileIdx = _wholeDone = 0;
        _wholeBakedChunks = _wholeBakedTiles = 0;
        _wholeGrounded = _wholeNoGround = _wholeShadowed = _wholeWmoSeen = _wholeM2Seen = 0;
        _wholeTilesMissing = _wholeTilesEmpty = 0;
        _wholeNoModelsTiles = _wholeQuietTiles = 0;
        _wholeQuietList.Clear();
        _wholeLastFail = "";
        _wholeDiag.Clear();
        _wholeDiagPath = "";
        _wholeStartMs = _sw.ElapsedMilliseconds;
        if (_wdt == null) { Notify?.Invoke("Bake shadows: a whole-map bake needs a streamed map, not one building."); return false; }
        const int gs = WdtFile.GridSize;
        var tiles = new List<(int X, int Y)>();
        for (int ty = 0; ty < gs; ty++)
            for (int tx = 0; tx < gs; tx++)
                if (_wdt.TileExists[ty, tx]) tiles.Add((tx, ty));
        if (tiles.Count == 0) { Notify?.Invoke("Bake shadows: this map's WDT holds no tiles at all."); return false; }
        //Nearest tile to the camera first, and after that always the closest tile still waiting. A
        //plain row order would make the walk jump the whole map every other row and re-read a tile
        //and its ring for every step; hugging the tile just baked keeps the ring the walk already
        //holds, so a step only opens the strip that moved into reach.
        var (cx, cy) = CameraTile();
        var taken = new bool[tiles.Count];
        int bestX = cx, bestY = cy;
        for (int n = 0; n < tiles.Count; n++)
        {
            int best = -1, bestD = int.MaxValue;
            for (int i = 0; i < tiles.Count; i++)
            {
                if (taken[i]) continue;
                int dx = tiles[i].X - bestX, dy = tiles[i].Y - bestY;
                int d = dx * dx + dy * dy;
                //Ties go to a fixed order, so two bakes of the same map walk it the same way and a
                //cancel always stops at the same place.
                if (best < 0 || d < bestD ||
                    (d == bestD && (tiles[i].Y < tiles[best].Y ||
                     (tiles[i].Y == tiles[best].Y && tiles[i].X < tiles[best].X))))
                {
                    bestD = d;
                    best = i;
                }
            }
            taken[best] = true;
            _wholeQueue.Add(tiles[best]);
            bestX = tiles[best].X;
            bestY = tiles[best].Y;
        }
        //A walk owns its packed bits from an empty slate. A second sun variant baked over the same
        //map would otherwise inherit the tiles of the first variant that this walk happens not to
        //change a chunk in, and the next export would ship a set of ADTs whose shadows belong to
        //two different hours at once. Nothing here is lost on a first bake - the dictionary is
        //empty when a map is opened - and the earlier set is still on disk if it was exported
        //before this walk replaced it, which is what a run of variants has to do anyway.
        if (_mapShadows.Count > 0)
        {
            Notify?.Invoke($"Whole-map bake: the {_mapShadows.Count} tile(s) of packed shadow bits the previous whole-map bake left in memory are dropped now, before this one starts. Export or discard them first if they were wanted; only the tiles this walk lands will be in the next export.");
            _mapShadows.Clear();
        }
        _wholeTotal = _wholeQueue.Count * AdtFile.ChunksPerSide * AdtFile.ChunksPerSide;
        Diag($"start ({WalkStamp}) map {_mapName} tiles {tiles.Count} slots {_wholeTotal} cache {_tileCache.Count} camera {cx}_{cy} maxdist {ShadowMaxDistance} sun {ShadowSunHeight}°/{ShadowSunRotation}°");
        return true;
    }

    //Reads one tile of a whole-map bake: the user's own copy when they edited it, the streamed one
    //when the view already has it, and otherwise straight out of the archives. A tile that is not
    //in the archives is left in the cache as nothing at all, so the walk never re-opens it.
    private AdtFile? TileForBake(int tx, int ty)
    {
        if (tx < 0 || ty < 0 || tx >= WdtFile.GridSize || ty >= WdtFile.GridSize) return null;
        var key = (tx, ty);
        if (_editedTiles.TryGetValue(key, out var edited) && edited != null)
        {
            //The user's copy goes into the cache as well, because the gather reads occluders out of
            //the cache: baking over their objects is what they asked for. Dropping it from the cache
            //later costs nothing - the edited set still owns it, and the loader hands it back.
            _tileCache[key] = edited;
            _wholeLoaded.Add(key);
            return edited;
        }
        if (_tileCache.TryGetValue(key, out var held)) return held;
        AdtFile? adt = null;
        var map = _mapName;
        if (_mpq != null && map != null)
        {
            try
            {
                var path = $@"World\Maps\{map}\{map}_{tx}_{ty}.adt";
                if (_mpq.FileExists(path))
                {
                    using var s = _mpq.OpenFile(path);
                    adt = AdtFile.Parse(s);
                }
            }
            catch { adt = null; }
        }
        _tileCache[key] = adt;
        //Bits an earlier pass of this map's whole-map walk settled for this tile go onto the tile as
        //it is read: the walk keeps results as packed bits, not as parsed tiles, so this is the one
        //place where a tile that was baked far from the camera gets its work back - both for the
        //rays, when a later pass overlaps it, and for the view, when the user flies closer.
        if (adt != null && !_mapShadows.IsEmpty && _mapShadows.TryGetValue(key, out var settledBits))
            AdtShadowInjector.ApplyShadowBits(adt, settledBits);
        if (adt != null) _wholeLoaded.Add(key);
        return adt;
    }

    //The tiles this walk opened are dropped once they can no longer reach the tile being baked,
    //which is what keeps the walk at one tile plus its ring. Tiles the view is drawing stay put,
    //since dropping them would have the streaming loader read them again right away.
    private void ReleaseWholeTiles(int tx, int ty, int pad)
    {
        var (cx, cy) = CameraTile();
        var keep = new List<(int X, int Y)>();
        foreach (var k in _wholeLoaded)
        {
            if (Math.Max(Math.Abs(k.X - tx), Math.Abs(k.Y - ty)) <= pad) { keep.Add(k); continue; }
            if (Math.Max(Math.Abs(k.X - cx), Math.Abs(k.Y - cy)) <= LoadRadius) { keep.Add(k); continue; }
            _tileCache.TryRemove(k, out _);
        }
        _wholeLoaded.Clear();
        foreach (var k in keep) _wholeLoaded.Add(k);
    }

    //One tile of a whole-map bake: the tile and the ring its rays can reach go into the tile cache
    //for the ordinary gather to read, and the job it leaves is stamped as a whole-map one so the
    //bar counts chunks across every tile rather than across this one.
    private bool PrepareWholeTileBake(int tx, int ty)
    {
        _wholeTileX = tx;
        _wholeTileY = ty;
        var adt = TileForBake(tx, ty);
        _wholeAdt = adt;
        if (adt == null)
        {
            //The map's WDT promised a tile the archives do not hold, so there are 64 chunks to
            //count as walked and nothing to trace. Counting them is what keeps the bar honest.
            _wholeDone += AdtFile.ChunksPerSide * AdtFile.ChunksPerSide;
            _wholeTilesMissing++;
            //Said for every tile the archives do not hold rather than only the first two: these are
            //rare on a real map, and a walk that quietly skipped a hundred of them would otherwise
            //read as a walk that was simply quick.
            var line = $"whole map tile {_wholeTileIdx} at {tx}_{ty} ({WalkStamp}): the archives do not hold it, nothing to trace";
            Notify?.Invoke(line);
            if (_wholeTileIdx <= 2) Diag(line);
            ReleaseWholeTiles(tx, ty, 0);
            return false;
        }
        //What the read gave, for the first tiles only, and every number about it that the gather
        //line could disagree with: the slot count the ADT's own MCNK headers promised, how many of
        //them the parser handed over, the dimensions of the array those were read out of, whether
        //the cache still holds this tile under its key and whether the entry it holds is the very
        //same object the read returned. Those numbers are what separates a tile that was never
        //really read from one whose chunks were looked for in the wrong place, and the gather line
        //below repeats them for the object it was actually given, so the two cannot quietly be
        //about different tiles.
        if (_wholeTileIdx <= 2)
        {
            int slots = 0, filled = 0;
            for (int cy = 0; cy < AdtFile.ChunksPerSide; cy++)
                for (int cx = 0; cx < AdtFile.ChunksPerSide; cx++)
                {
                    slots++;
                    if (adt.Chunks[cy, cx] != null) filled++;
                }
            int rows = adt.Chunks.GetLength(0), cols = adt.Chunks.GetLength(1);
            var key = (tx, ty);
            var inCache = _tileCache.TryGetValue(key, out var cachedTile) && cachedTile != null;
            var sameAsCache = inCache && cachedTile == adt;
            var sameAsField = _wholeAdt == adt;
            var cacheText = inCache ? "yes" : "no";
            var cacheSameText = sameAsCache ? "yes" : "no";
            var fieldSameText = sameAsField ? "yes" : "no";
            var line = $"read ({WalkStamp}) tile {_wholeTileIdx} at {tx}_{ty}: const {AdtFile.ChunksPerSide} · array {rows}x{cols} flat {adt.Chunks.Length} · slots {slots} · filled {filled} · cache tiles {_tileCache.Count} · key {tx}_{ty} held {cacheText} · same as cache {cacheSameText} · same as field {fieldSameText}";
            Notify?.Invoke(line);
            Diag(line);
        }
        var pad = (int)Math.Ceiling(Math.Max(10f, ShadowMaxDistance) / AdtFile.TileSize) + 1;
        for (int dy = -pad; dy <= pad; dy++)
            for (int dx = -pad; dx <= pad; dx++)
                if (dx != 0 || dy != 0) TileForBake(tx + dx, ty + dy);
        //The chunks this step traces, counted here in the open: a step of a walk is about this one
        //tile, the read above has just shown its array and how many of its slots hold a chunk, and
        //the list made here is the list the rays get. Looking for the chunks further down, in a call
        //that reaches this tile only through its parameters, is what let a walk of 489 tiles count
        //its 125184 slots in twenty seconds while tracing nothing - the gather there printed nothing
        //at all, and a whole map's chunks were never in the bake even once. Within one tile the
        //chunks are all different, so nothing has to be recognised as already gathered.
        var stepTargets = new List<(AdtFile Adt, MapChunk Ch)>();
        for (int cy = 0; cy < adt.Chunks.GetLength(0); cy++)
            for (int cx = 0; cx < adt.Chunks.GetLength(1); cx++)
            {
                var chStep = adt.Chunks[cy, cx];
                if (chStep != null) stepTargets.Add((adt, chStep));
            }
        if (_wholeTileIdx <= 6)
            Diag($"gathered ({WalkStamp}) tile {_wholeTileIdx} at {tx}_{ty} · array {adt.Chunks.GetLength(0)}x{adt.Chunks.GetLength(1)} · chunks for this step {stepTargets.Count}");
        if (!PrepareShadowBake(BakeScope.WholeMap, stepTargets))
        {
            _wholeDone += AdtFile.ChunksPerSide * AdtFile.ChunksPerSide;
            _wholeTilesEmpty++;
            Diag($"empty ({WalkStamp}) tile {_wholeTileIdx} at {tx}_{ty} · last fail {_wholeLastFail}");
            //Said for every one of these too: a tile that gave no chunks is the one case where the
            //bar moves and the rays do not, so it has to be on screen whatever the tile it is.
            Notify?.Invoke($"whole map tile {_wholeTileIdx} at {tx}_{ty} ({WalkStamp}): was read but gave no chunks to trace ({_wholeLastFail}); its slots are counted as walked");
            ReleaseWholeTiles(tx, ty, pad);
            return false;
        }
        _job!.BaseDone = _wholeDone;
        _job!.TotalChunks = _wholeTotal;
        _job!.Whole = true;
        return true;
    }

    //A tile of a whole-map bake is over: its chunks' bits are packed and kept on their own, the
    //tile itself is let go, and nothing is pushed onto the undo stack - a whole map's worth of
    //shadow is tens of megabytes of shadow maps, which no one wants to keep twice.
    private void FinishWholeTile()
    {
        if (_job is not { } j) return;
        var targets = j.Targets;
        var baked = 0;
        for (int i = 0; i < targets.Count; i++) if (j.Touched[i]) baked++;

        var tile = targets.Count > 0 ? targets[0].Adt : null;
        //A tile the user already edited is held whole in the edited set and exports through that
        //path, which carries their heights, textures and objects as well; only the tiles this walk
        //read from the archives have to have their bits kept on the side.
        bool editedAlready = false;
        if (tile != null)
            foreach (var kv in _editedTiles)
                if (kv.Value == tile) { editedAlready = true; break; }

        if (tile != null && !editedAlready)
        {
            var packed = new Dictionary<string, byte[]>();
            foreach (var (adt, ch) in targets)
            {
                if (ch == null) continue;
                var before = AdtShadowInjector.PackShadowBits(j.Rec.Shadows.TryGetValue(ch, out var was) ? was : null);
                var after = AdtShadowInjector.PackShadowBits(ch.ShadowMap);
                //A chunk the bake settled exactly as the archive's own file had is left out, so a
                //tile nothing changed never lands in the patch at all.
                if (SequenceEqual(before, after)) continue;
                packed[$"{ch.IndexX}_{ch.IndexY}"] = after;
            }
            if (packed.Count > 0 && _wholeTileX >= 0) _mapShadows[(_wholeTileX, _wholeTileY)] = packed;
        }

        if (baked > 0) { _wholeBakedChunks += baked; _wholeBakedTiles++; }
        long tg = 0, tn = 0, ts = 0;
        for (int i = 0; i < targets.Count; i++)
        {
            if (j.TexGround != null && i < j.TexGround.Length) tg += j.TexGround[i];
            if (j.TexNoGround != null && i < j.TexNoGround.Length) tn += j.TexNoGround[i];
            if (j.TexShadow != null && i < j.TexShadow.Length) ts += j.TexShadow[i];
        }
        _wholeGrounded += tg; _wholeNoGround += tn; _wholeShadowed += ts;
        _wholeWmoSeen += j.Wmos.Count; _wholeM2Seen += j.M2s.Count;
        //A tile with no dark texel in it is only honest once its two causes are told apart, so the
        //count of what the gather handed this tile and of the ground its own chunks stand on are
        //kept here, at the place both are still true of THIS tile rather than of the walk.
        int models = j.Wmos.Count + j.M2s.Count;
        var loSpan = j.HyLo != null && j.HyLo.Length > 0 ? j.HyLo[0] : 0f;
        var hiSpan = j.HyHi != null && j.HyHi.Length > 0 ? j.HyHi[0] : 0f;
        var spanText = $"ground span {loSpan:F0} .. {hiSpan:F0}";
        if (models == 0) _wholeNoModelsTiles++;
        else if (ts == 0)
        {
            //Models in reach and not one texel dark: not a tile that can be waved away. It is named
            //in the file straight away, whatever the gate below decides, because the walk of a map
            //has only a handful of these and the reach probe is aimed at them.
            _wholeQuietTiles++;
            var quietWhere = $"tile {_wholeTileX}_{_wholeTileY}: WMO {j.Wmos.Count} · M2 {j.M2s.Count} · {spanText}";
            if (_wholeQuietList.Count < 12) _wholeQuietList.Add(quietWhere);
            Diag($"quiet ({WalkStamp}) tile {_wholeTileIdx} at {_wholeTileX}_{_wholeTileY}: models {models} · dark 0 · chunks changed {baked} · {spanText}");
        }
        //Only the tiles the view draws have a mesh to rebuild, which RebuildTile answers for
        //itself: for everything else this finds nothing and costs nothing.
        if (tile != null) _terrain?.RebuildTile(tile, _texCache);
        //Slots counted as walked: a tile that ran out of chunks owns all 64 of them, a tile that
        //was cut short by a cancel only the chunks its rays actually walked, so the bar of a
        //cancelled walk stops short of full instead of claiming the tiles past it.
        _wholeDone += j.Index >= targets.Count ? AdtFile.ChunksPerSide * AdtFile.ChunksPerSide : j.Index;
        //The on-screen reading of a walked tile is said for EVERY tile it finishes, in a short form:
        //a tile is under a second of rays at these settings, so the status bar and the log move with
        //the work. The line used to be sent only for the first tiles and then every thirty-second,
        //which at that pace put it twenty-odd seconds behind the rays, so a reader who looked up saw
        //the same reading as the line above it and assumed the walk had told them about an older
        //tile. It is said after this tile's slots were counted, so the tile that prints owns them,
        //and its own numbers rather than the walk's, which is what separates "this tile has nothing
        //to cast" from "this tile had models and cast nothing".
        var warn = models > 0 && ts == 0 ? " · models in reach, nothing dark" : "";
        Notify?.Invoke($"whole map tile {_wholeTileIdx}/{_wholeQueue.Count} at {_wholeTileX}_{_wholeTileY}: models WMO {j.Wmos.Count} + M2 {j.M2s.Count} · texels {tg + tn} · dark {ts}{warn} · chunks changed {baked} · walked {_wholeDone}/{_wholeTotal} · {WholePace()}");
        //The file keeps the long form, and not of every tile: a whole map of long lines is more
        //than the one who reads it after the fact needs, and the short on-screen line of every tile
        //already carries the same digits. The tile's ground span is in it because that is the number
        //the ray corridor and the box test are measured against, and it is what tells a tile of
        //open sea some five hundred units down from a tile of jungle.
        if (_wholeTileIdx <= 6 || _wholeTileIdx % 16 == 0)
            Diag($"done ({WalkStamp}) tile {_wholeTileIdx}/{_wholeQueue.Count} at {_wholeTileX}_{_wholeTileY}: texels {tg + tn} · ground {tg} · none {tn} · dark {ts} · models {models} · WMO {j.Wmos.Count} · M2 {j.M2s.Count} · chunks changed {baked} · {spanText} · done {_wholeDone}/{_wholeTotal} · {WholePace()}");
        if (_wholeTileX >= 0) ReleaseWholeTiles(_wholeTileX, _wholeTileY, (int)Math.Ceiling(Math.Max(10f, ShadowMaxDistance) / AdtFile.TileSize) + 1);
        _job = null;
    }

    private static bool SequenceEqual(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    //What pace the walk has made so far, and what that says about the tiles left. The number is
    //quoted with its unit because a bare "56,5" read as 56 milliseconds and made a walk that traced
    //nothing look like a walk that was simply quick. The measured pace of a walk over Azeroth's 741
    //tiles, now that its chunks really reach the rays, is 3-4 s for a tile with buildings and trees
    //in it and a fraction of a second for a tile of open water or flat grass with no model at all,
    //so a whole map comes out in tens of minutes rather than hours - the map's own WDT puts
    //hundreds of cheap tiles in the queue, and only the built-up tiles pay for the rays.
    private string WholePace()
    {
        if (_wholeTileIdx < 1) return "";
        var spentMs = Math.Max(1L, _sw.ElapsedMilliseconds - _wholeStartMs);
        var perTileMs = (double)spentMs / _wholeTileIdx;
        var leftTiles = Math.Max(0, _wholeQueue.Count - _wholeTileIdx);
        var leftMs = perTileMs * leftTiles;
        var leftMin = (long)Math.Round(leftMs / 60000d);
        var perTileText = perTileMs < 1000d ? $"{(long)Math.Round(perTileMs * 10d) / 10d} ms"
                         : perTileMs < 60000d ? $"{(long)Math.Round(perTileMs / 1000d)} s"
                         : $"{(long)Math.Round(perTileMs / 60000d)} min";
        return $"Pace {perTileText} per tile so far, about {(long)Math.Round(leftMin / 60d)} h {(long)Math.Round(leftMin % 60d)} min of tiles left.";
    }

    //The file next to settings.json where the walk's lines are kept, and one line added to it. Every
    //line carries the build stamp, which is what separates a walk that ran from this source from one
    //the user left running from an older build: the log on screen cannot say that of itself, and the
    //digits of a photo of it cannot be trusted either.
    private void Diag(string line)
    {
        //A continent's walk prints several lines a tile over hundreds of tiles, so the room kept is
        //for the whole walk rather than for its beginning, and the file is rewritten every so often
        //rather than per line: the lines that decide the diagnosis are the first tiles' and the ones
        //said when a walk stops, and those always go through.
        if (_wholeDiag.Count < 3000) _wholeDiag.Add(line);
        if (_wholeDiagPath.Length == 0)
            try
            {
                _wholeDiagPath = System.IO.Path.Join(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData),
                                                   "Salmiak", "whole-bake-diag.txt");
            }
            catch { _wholeDiagPath = ""; }
        if (_wholeDiagPath.Length == 0) return;
        //Rewritten whole in stretches rather than per line, since a continent is hundreds of tiles and
        //rewriting for every one of them would buy the walk nothing: the lines that matter (the start,
        //the first tiles, why a walk stopped) always go through.
        if (_wholeDiag.Count <= 16 || _wholeDiag.Count % 32 == 0 ||
            line.StartsWith("start") || line.StartsWith("landed") || line.StartsWith("stopped"))
            try { System.IO.File.WriteAllText(_wholeDiagPath, String.Join("\r\n", _wholeDiag) + "\r\n"); }
            catch { }
    }

    //The walk ran out of tiles, or the user stopped it: the bar is only filled when it ran to the
    //end, since a cancelled one reading green would claim rays that never ran. What the tiles that
    //did finish settled on stays in _mapShadows either way, which is what a cancel keeps.
    private void FinishWholeMapBake()
    {
        _bakeWholeMap = false;
        _cancelAsked = false;
        var tiles = _wholeTileIdx;
        //Why the tiles that were refused got refused, said once at the end rather than once a tile:
        //the guard that refused them is what decides which side of the walk has to be fixed.
        var refusal = "";
        if (_wholeTilesEmpty > 0)
            refusal = $"The {_wholeTilesEmpty} tile(s) that gave no chunks were refused by: {_wholeLastFail}";
        //Why the walk's zeros are what they are, split rather than added: the tiles that had nothing
        //in reach to cast are open sea and bare grass, and a zero there is the truth rather than a
        //bug - a ray from a sea floor five hundred units down cannot reach the models of the land
        //next door. The tiles that DID gather models and still settled not one texel dark are not
        //explained that way, so they are named with their own numbers and their ground span, which
        //is what lets the next look be aimed at one tile instead of at the map.
        var quiet = "";
        if (_wholeQuietTiles > 0)
        {
            quiet = $" Tiles that gathered models and settled no shadow ({_wholeQuietTiles} of {tiles}): {String.Join("  |  ", _wholeQuietList)}";
            if (_wholeQuietTiles > _wholeQuietList.Count)
                quiet += $" · only the first {_wholeQuietList.Count} are listed, the rest are in the log file.";
        }
        if (!_bakeCancelled && _wholeTotal > 0 && _wholeDone >= _wholeTotal)
        {
            ShadowBakeProgress?.Invoke(_wholeTotal, _wholeTotal);
            Diag($"landed ({WalkStamp}) tiles {tiles} · missing {_wholeTilesMissing} · empty {_wholeTilesEmpty} · no-models tiles {_wholeNoModelsTiles} · quiet tiles {_wholeQuietTiles} · chunks changed {_wholeBakedChunks} · tiles changed {_wholeBakedTiles} · texels {_wholeGrounded + _wholeNoGround} · ground {_wholeGrounded} · none {_wholeNoGround} · dark {_wholeShadowed} · WMO {_wholeWmoSeen} · M2 {_wholeM2Seen} · last fail {_wholeLastFail} · sun {ShadowSunHeight}°/{ShadowSunRotation}° · {String.Join(" || ", _wholeQuietList)} · {WholePace()}");
            Notify?.Invoke($"Whole-map bake landed: {_wholeBakedChunks} chunk(s) changed over {_wholeBakedTiles} of {tiles} tile(s) of {_mapName}. " +
                           $"{_wholeGrounded + _wholeNoGround} texels looked at, {_wholeGrounded} with ground, {_wholeShadowed} dark; " +
                           $"{_wholeWmoSeen} WMO + {_wholeM2Seen} M2 placements gathered across the walk; " +
                           $"{_wholeTilesMissing} tile(s) the WDT promised were not in the archives, {_wholeTilesEmpty} gave no chunks. " +
                           $"Of the {tiles} tiles walked, {_wholeNoModelsTiles} had no model in reach to cast - open sea and bare grass, whose zero shadow is correct - and {_wholeTilesEmpty} gave no chunks at all. A whole-map bake is not undone by Ctrl+Z - the export writes these tiles, and a later per-chunk bake is still undoable. " +
                           $"Baked tiles you fly to later draw these bits. {WalkStamp} {WholePace()} {quiet} {refusal}");
        }
        else
        {
            Diag($"stopped ({WalkStamp}) tiles {tiles} · walked {_wholeDone}/{_wholeTotal} · missing {_wholeTilesMissing} · empty {_wholeTilesEmpty} · no-models tiles {_wholeNoModelsTiles} · quiet tiles {_wholeQuietTiles} · chunks changed {_wholeBakedChunks} · texels {_wholeGrounded + _wholeNoGround} · ground {_wholeGrounded} · none {_wholeNoGround} · dark {_wholeShadowed} · WMO {_wholeWmoSeen} · M2 {_wholeM2Seen} · last fail {_wholeLastFail} · sun {ShadowSunHeight}°/{ShadowSunRotation}° · {String.Join(" || ", _wholeQuietList)} · {WholePace()}");
            Notify?.Invoke($"Whole-map bake stopped: {_wholeDone} of {_wholeTotal} chunks of {tiles} tile(s) of {_mapName} are kept, the tiles past there were left alone. " +
                           $"Across the walk: {_wholeGrounded} texels had ground, {_wholeNoGround} had none, {_wholeShadowed} settled dark, " +
                           $"{_wholeWmoSeen} WMO + {_wholeM2Seen} M2 placements gathered; {_wholeTilesMissing} tile(s) the WDT promised were not in the archives and {_wholeTilesEmpty} gave no chunks. " +
                           $"Of the tiles walked, {_wholeNoModelsTiles} had no model in reach to cast - open sea and bare grass, whose zero shadow is correct. {WalkStamp} {WholePace()} {quiet} {refusal}");
        }
        //The loader was parked for the walk; it goes back to what it does on its own afterwards.
        if (_wdt != null) StartWorker();
        _wholeQueue.Clear();
        _wholeLoaded.Clear();
        _wholeTileX = _wholeTileY = -1;
        _wholeAdt = null;
        _wholeDone = 0;
        _wholeTotal = 0;
        _wholeTileIdx = 0;
        _wholeBakedChunks = 0;
        _wholeBakedTiles = 0;
        _wholeGrounded = 0;
        _wholeNoGround = 0;
        _wholeShadowed = 0;
        _wholeWmoSeen = 0;
        _wholeM2Seen = 0;
        _wholeNoModelsTiles = 0;
        _wholeQuietTiles = 0;
        _wholeQuietList.Clear();
        _bakeCancelled = false;
    }

    //The scopes that are not a whole-map walk gather their chunks the usual way: the selection the
    //user clicked, the tiles edited this session, the tiles the view has streamed. A whole-map walk
    //never comes here - the step that read its tile hands that tile's chunks straight over, and this
    //is the only place a scope is asked for by name.
    private bool PrepareScopedShadowBake(BakeScope scope)
    {
        return PrepareShadowBake(scope, CollectBakeTargets(scope, null));
    }

    //The chunks to bake arrive already gathered; the real triangles that can cast on them are found
    //here, and the work is left on _job. Everything expensive but chunk independent happens here so
    //the rays can be sliced into frames.
    //The chunks are handed in rather than looked for here on the walk's own fields: a whole-map walk
    //of 489 tiles asked this call for chunks and got none for every single one of them, while the
    //step that had just read the tile printed its array as 16x16 flat 256 with 256 slots filled. The
    //gather that was supposed to run between the two never printed its own line once, so a step of a
    //walk now says which chunks it means at the place it can see them, and this call only counts how
    //many came in.
    private bool PrepareShadowBake(BakeScope scope, List<(AdtFile Adt, MapChunk Ch)> targets)
    {
        if (_terrain == null) { _wholeLastFail = "no terrain renderer to bake into"; return false; }
        MakeCurrent();

        float pitch = MathHelper.DegreesToRadians(Math.Clamp(ShadowSunHeight, -80f, 80f));
        float yaw = MathHelper.DegreesToRadians(ShadowSunRotation);
        //WoW Viewer builds (cos(H)·sin(R), sin(H), cos(H)·cos(R)) in WoW's own (X, Y, height) space,
        //so its elevation sine lands on a horizontal axis and "Sun Height 30°" is really a sun about
        //46° above the horizon. Salmiak rays run in GL space, where x = -adtY, z = -adtX and y is the
        //height, which turns the very same pair of angles into the vector below: 30 / 34 reproduces
        //the shadows the 1.12 client has, the way WoW Viewer's own defaults do.
        var sun = new Vector3(-MathF.Sin(pitch), MathF.Cos(pitch) * MathF.Cos(yaw), -MathF.Cos(pitch) * MathF.Sin(yaw));
        float maxDist = Math.Max(10f, ShadowMaxDistance);
        //The rays one texel gets: samples x samples of them, and the texel is shadowed once
        //subThreshold of those hit, so 8 of 3x3 lets a single leaf hole through. Clamped to the set
        //the bake can actually reach: a limit past the number of rays would ask for a hit that
        //cannot happen, which is how a 4x set with a limit of 15 used to lose shadows.
        int subSamples = ShadowHighRes ? Math.Clamp(ShadowHighResSamples, 1, 8) : 1;
        int subThreshold = Math.Clamp(ShadowHighResThreshold, 1, subSamples * subSamples);
        float solidUnder = Math.Max(0f, ShadowSolidUnder);
        int alphaThreshold = Math.Clamp(ShadowAlphaThreshold, 0, 255);

        //The count as it arrives here, before anything else can trim it: where the chunks were
        //gathered prints its own line saying how many it put in the list, and this line says how
        //many came. The two agreeing means the rays are traced over exactly those chunks; the two
        //disagreeing means the list lost its contents as it was passed over.
        if (scope == BakeScope.WholeMap && _wholeTileIdx <= 6)
            Diag($"collect ({WalkStamp}) tile {_wholeTileIdx} at {_wholeTileX}_{_wholeTileY} · scope {(int)scope} of 4 · targets arriving {targets.Count}");
        if (targets.Count == 0)
        {
            var why = scope switch
            {
                BakeScope.SelectedChunks => "Bake shadows: no chunks selected - click chunks, press Shift+C for the whole tile, or pick the Edited tiles scope.",
                //A whole-map walk counts such tiles on its own and says the total once, so one tile
                //of a thousand does not get its own message.
                BakeScope.WholeMap => "",
                _ => "Bake shadows: nothing in scope.",
            };
            _wholeLastFail = "no chunks in scope";
            if (why.Length > 0) Notify?.Invoke(why);
            return false;
        }
        //The whole-map walk's own tile is handed to the reach by its key as well as by the object,
        //so a tile the loader dropped between the steps still gets its WMOs and M2s parsed.
        var seedX = scope == BakeScope.WholeMap ? _wholeTileX : -1;
        var seedY = scope == BakeScope.WholeMap ? _wholeTileY : -1;
        var wantTiles = BakeTilesInReach(targets, maxDist, seedX, seedY);
        //The tiles to parse geometry out of, as (key, tile) pairs rather than as a walk of the tile
        //cache: a whole-map bake owns its tile outright, and the cache is a shared, streaming thing
        //that can have dropped it a moment after the walk read it.
        var reachTiles = new List<((int X, int Y) Key, AdtFile Tile)>();
        foreach (var kv in _tileCache)
            if (kv.Value != null && wantTiles.Contains(kv.Key)) reachTiles.Add((kv.Key, kv.Value));
        //The tile a whole-map step read is put in by its key whatever the cache holds, because the
        //cache is streaming and can have dropped it a moment after the read; without it the rays of
        //that tile have no ground of their own tile to start on. The tile in question is the one the
        //step itself put in the list, not a field the step also happens to keep.
        if (scope == BakeScope.WholeMap && targets.Count > 0 && seedX >= 0)
        {
            var stepTile = targets[0].Adt;
            var held = false;
            foreach (var rt in reachTiles)
                if (rt.Tile == stepTile) { held = true; break; }
            if (!held) reachTiles.Add(((seedX, seedY), stepTile));
        }

        //Real triangle occluders: WMO group geometry (local space + world inverse transform).
        var wmoOcc = new List<ShadowOcc>();
        var m2Occ = new List<ShadowOcc>();
        var wmoTex = new Dictionary<string, (byte[] Rgba, int W, int H)>(StringComparer.OrdinalIgnoreCase);
        //A model's own triangles, texture ranges and per-triangle boxes are the same for every
        //placement of it, and a forest reuses the same tree hundreds of times, so parse them into
        //one template per geometry and stamp a cheap placement copy off it. Both dictionaries key
        //on the cached geometry object, which the renderers hand back unchanged for a repeated path.
        var wmoTpl = new Dictionary<WmoFile.Group, ShadowOcc>();
        var m2Tpl = new Dictionary<Salmiak.Rendering.DoodadRenderer.CpuModel, ShadowOcc>();

        if (ShadowWmos && _wmos != null && _mpq != null)
            foreach (var rt in reachTiles)
            {
                var a = rt.Tile;
                if (a == null) continue;
                foreach (var w in a.Wmos)
                {
                    if (string.IsNullOrEmpty(w.ModelPath)) continue;
                    var groups = _wmos.GetCpuGroups(w.ModelPath);
                    if (groups.Count == 0) continue;
                    //The placement's transform, and nothing else. The box each group is culled by
                    //comes from that group's own triangles below, which lets a model that was never
                    //uploaded for drawing still bake, and keeps a block of a city from being culled
                    //by a sphere as large as the block.
                    var wxf = Salmiak.Rendering.WmoRenderer.BuildTransform(w);
                    var winv = wxf.Inverted();
                    foreach (var grp in groups)
                    {
                        if (grp.Vertices.Length < WmoFile.GroupVertexStride || grp.Indices.Length < 3) continue;
                        if (!wmoTpl.TryGetValue(grp, out var tpl))
                        {
                            var ranges = new List<TriRange>(grp.Batches.Count);
                            foreach (var bt in grp.Batches)
                            {
                                if (bt.IndexCount < 3) continue;
                                var tr = new TriRange { Start = bt.IndexStart, Count = bt.IndexCount, Alpha = bt.AlphaTest, Tex = bt.TexturePath ?? "" };
                                if (tr.Alpha && tr.Tex.Length > 0)
                                {
                                    if (!wmoTex.TryGetValue(tr.Tex, out var dec))
                                        //The renderer's own decoded pixels: a WMO that is on screen has
                                        //them already, so a bake near a city opens no BLP at all.
                                        dec = _wmos!.CpuTexture(tr.Tex);
                                    wmoTex[tr.Tex] = dec;
                                    var (decRgba, decW, decH) = dec;
                                    tr.Rgba = decRgba; tr.TW = decW; tr.TH = decH;
                                }
                                ranges.Add(tr);
                            }
                            tpl = wmoTpl[grp] = new ShadowOcc { W = true, V = grp.Vertices, Idx = grp.Indices,
                                                                Stride = WmoFile.GroupVertexStride, Ranges = ranges.ToArray() };
                            tpl.BBox = BuildTriBoxes(tpl.V, tpl.Idx, tpl.Stride);
                            tpl.Grid = BuildTriGrid(tpl.Ranges, tpl.Idx, tpl.BBox);
                            tpl.LB = tpl.Grid != null ? GridBox(tpl.Grid) : LocalBoxOf(tpl.V, tpl.Stride);
                        }
                        if (tpl.Ranges.Length == 0 || tpl.LB.Length < 6) continue;
                        //The group's own box through this placement's transform, re-boxed along the
                        //world axes: this is what rejects the buildings a ray cannot reach at all.
                        var wb = TransformBox(tpl.LB, wxf);
                        if (wb.Length < 6) continue;
                        var wcen = new Vector3((wb[0] + wb[3]) * 0.5f, (wb[1] + wb[4]) * 0.5f, (wb[2] + wb[5]) * 0.5f);
                        var wdi = new Vector3(wb[3] - wb[0], wb[4] - wb[1], wb[5] - wb[2]);
                        //A group this small is only a few texels wide on the ground, so its shadow
                        //is asked for by one ray whatever its textures are: counting rays there would
                        //only make the blob thinner and let a post or a small gate lose its shadow.
                        wmoOcc.Add(new ShadowOcc { W = true, SolidForced = solidUnder > 0f && Math.Max(Math.Max(wdi.X, wdi.Y), wdi.Z) <= solidUnder,
                                                   WC = wcen, WR = Math.Max(2f, wdi.Length * 0.5f), Scale = 1f, Inv = winv,
                                                   V = tpl.V, Idx = tpl.Idx, Stride = tpl.Stride,
                                                   Ranges = tpl.Ranges, BBox = tpl.BBox,
                                                   LB = tpl.LB, WB = wb, Grid = tpl.Grid });
                    }
                }
            }

        if (ShadowDoodads && _doodads != null)
            foreach (var rt in reachTiles)
            {
                var a = rt.Tile;
                if (a == null) continue;
                foreach (var d in a.Doodads)
                {
                    if (string.IsNullOrEmpty(d.ModelPath)) continue;
                    var cm = _doodads.GetCpuGeometry(d.ModelPath);
                    if (cm == null || cm.Indices.Length < 3 || cm.Submeshes.Length == 0) continue;
                    //The model's own box comes from the CPU copy that was just read, not from the
                    //renderer: a doodad whose GPU copy is still on its way can be baked anyway, and
                    //its sphere then only has to be close enough for the box below to do the real
                    //rejecting.
                    var mrad = cm.Radius;
                    var dxf = Salmiak.Rendering.DoodadRenderer.BuildTransform(d);
                    if (!m2Tpl.TryGetValue(cm, out var tpl))
                    {
                        var ranges = new List<TriRange>(cm.Submeshes.Length);
                        foreach (var sm in cm.Submeshes)
                        {
                            if (sm.Count < 3) continue;
                            var tex = sm.Tex ?? "";
                            var tr = new TriRange { Start = sm.Start, Count = sm.Count, Alpha = true, Tex = tex };
                            if (tex.Length > 0 && cm.Textures.TryGetValue(tex, out var ct))
                            {
                                var (ctRgba, ctW, ctH) = ct;
                                tr.Rgba = ctRgba; tr.TW = ctW; tr.TH = ctH;
                            }
                            ranges.Add(tr);
                        }
                        tpl = m2Tpl[cm] = new ShadowOcc { W = false, V = cm.Vertices, Idx = cm.Indices,
                                                          Stride = 8, Ranges = ranges.ToArray() };
                        tpl.BBox = BuildTriBoxes(tpl.V, tpl.Idx, tpl.Stride);
                        tpl.Grid = BuildTriGrid(tpl.Ranges, tpl.Idx, tpl.BBox);
                        tpl.LB = tpl.Grid != null ? GridBox(tpl.Grid) : LocalBoxOf(tpl.V, tpl.Stride);
                    }
                    if (tpl.Ranges.Length == 0 || tpl.LB.Length < 6) continue;
                    //The model's box through this placement, same as a WMO group gets its own: the
                    //rays of a chunk only ever meet a doodad whose turned, scaled box lies inside
                    //the segment they sweep.
                    var wb = TransformBox(tpl.LB, dxf);
                    if (wb.Length < 6) continue;
                    var wcen = new Vector3((wb[0] + wb[3]) * 0.5f, (wb[1] + wb[4]) * 0.5f, (wb[2] + wb[5]) * 0.5f);
                    var wdi = new Vector3(wb[3] - wb[0], wb[4] - wb[1], wb[5] - wb[2]);
                    float dr = Math.Max(0.5f, mrad * Math.Abs(d.Scale));
                    m2Occ.Add(new ShadowOcc { W = false, SolidForced = solidUnder > 0f &&
                                                Math.Max(Math.Max(wdi.X, wdi.Y), wdi.Z) <= solidUnder,
                                                WC = wcen, WR = Math.Max(dr, wdi.Length * 0.5f), Inv = dxf.Inverted(),
                                              Scale = Math.Abs(d.Scale) < 1e-4f ? 1f : d.Scale,
                                              V = tpl.V, Idx = tpl.Idx, Stride = tpl.Stride,
                                              Ranges = tpl.Ranges, BBox = tpl.BBox,
                                              LB = tpl.LB, WB = wb, Grid = tpl.Grid });
                }
            }

        //What each texture layer is made of, decided once per texture and per layer: how much of it
        //is opaque enough to block light at all (the skip-transparent heuristic), and whether it is
        //see-through, which is what the soft ray count is applied to. A layer flagged alpha-test but
        //drawn from an opaque picture - bark, a slatted fence, a wire - is not see-through, so it
        //blocks from a single ray the way a wall does, and a tree's crown is left to the rays while
        //its trunk is not. ShadowSoftSeeThroughOnly off calls every flagged layer see-through, which
        //is how the bake behaved before, when all of a doodad went through the ray count.
        var texCover = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var lst in new[] { wmoOcc, m2Occ })
            foreach (var m in lst)
            {
                bool anySt = false, anySolid = false;
                foreach (var r in m.Ranges)
                {
                    r.Blocks = true;
                    r.SeeThrough = false;
                    if (!r.Alpha || r.Rgba == null || r.TW <= 0)
                    {
                        //Flagged but no pixels to sample: nothing can be asked of it, so it blocks
                        //fully; only the old all-flagged-is-soft mode sends it to the ray count.
                        r.SeeThrough = r.Alpha && !ShadowSoftSeeThroughOnly;
                    }
                    else
                    {
                        if (!texCover.TryGetValue(r.Tex, out var cov))
                            texCover[r.Tex] = cov = AlphaCoveragePercent(r.Rgba, r.TW, r.TH, alphaThreshold);
                        r.Blocks = cov >= 3;
                        r.SeeThrough = !ShadowSoftSeeThroughOnly || cov < 99;
                    }
                    if (r.SeeThrough) anySt = true; else anySolid = true;
                }
                if (m.SolidForced) { anySolid = true; anySt = false; }
                //A placement of nothing but see-through layers still costs a sphere and a box test
                //per solid ray, and the other way round; these two flags drop it from the pass it
                //cannot be seen in at all.
                m.AnySeeThrough = anySt;
                m.AnySolid = anySolid;
            }

        var rec = new Stroke();
        float cs = AdtFile.ChunkSize;
        //The client's own matrix settles the grid: AllocShadowTexture makes one 64x64 texture per
        //chunk, and the shadow pass binds it to Tex1, whose transform is the alpha matrix scaled by
        //0.125 (MapRenderChunk.cpp: alphaScale.x = -s_geoToTex * 0.125, s_geoToTex = -1 / vertexList
        //[1].y = 1 / 4.1666665f). So texcoord = world offset / ChunkSize: texel k covers the world
        //CELL from k * ChunkSize/64 up to one cell further east, and the texel is read at the middle
        //of that cell, not at its west edge. Tracing at the centre is what keeps one chunk's last
        //cell butting against the next chunk's first one; dividing the chunk by 63 walked the grid
        //short of its own border, and then the outermost chunk of a TILE traced its last texel
        //exactly on the tile edge, where the height lookup has no height at all - those texels were
        //skipped and left a shadowless line one texel wide along tile borders, which a later bake
        //could not clear either because it never looked at them.
        float texStep = cs / 64f;
        var opt = new ShadowOpt { AlphaTest = ShadowAlphaTest, AlphaThreshold = alphaThreshold,
                                   SkipTransparent = ShadowSkipTransparent, Terrain = ShadowTerrainBlocks,
                                   SubSamples = subSamples, SubThreshold = subThreshold };

        //The ground each target's rays start on, once per tile rather than per chunk: the box test
        //that gathers a chunk's occluders has to know how high the ground runs, and a texel that sits
        //on a chunk border leans on the next chunk's height vertices, which can be far higher or
        //lower than the chunk's own ground - a chunk at the foot of a cliff is the case where this
        //matters most. A texel outside a streamed tile has no ground at all, so it needs no span.
        var hyLo = new float[targets.Count];
        var hyHi = new float[targets.Count];
        var spanOf = new Dictionary<AdtFile, (float Lo, float Hi)>();
        for (int i = 0; i < targets.Count; i++)
        {
            var adt = targets[i].Adt;
            if (!spanOf.TryGetValue(adt, out var span))
                spanOf[adt] = span = GroundSpan(adt);
            hyLo[i] = span.Lo;
            hyHi[i] = span.Hi;
        }

        foreach (var (adt, ch) in targets)
        {
            rec.Shadows[ch] = ch.ShadowMap != null ? (byte[])ch.ShadowMap.Clone() : null;
            rec.Tiles.Add(adt);
        }

        var touched = new bool[targets.Count];
        _job = new BakeJob { Targets = targets, Wmos = wmoOcc, M2s = m2Occ, Opt = opt, Rec = rec,
                             TexGround = new int[targets.Count], TexNoGround = new int[targets.Count],
                             TexShadow = new int[targets.Count],
                             Touched = touched, Sun = sun, MaxDist = maxDist, Cs = cs, TexStep = texStep,
                             SubSamples = subSamples, SubThreshold = subThreshold,
                             HyLo = hyLo, HyHi = hyHi,
                             Map = _mapName ?? "" };
        if (scope == BakeScope.WholeMap)
        {
            //The bar of a whole-map bake counts chunks across every tile, so this tile's job is
            //told what the earlier tiles already finished and how many slots the map has.
            _job.Whole = true;
            _job.BaseDone = _wholeDone;
            _job.TotalChunks = _wholeTotal;
            Diag($"job ({WalkStamp}) tile {_wholeTileX}_{_wholeTileY}: chunks {targets.Count} · WMO {wmoOcc.Count} · M2 {m2Occ.Count} · reach tiles {reachTiles.Count} · want tiles {wantTiles.Count}");
            //A tile whose whole million texels come out lit, while its neighbours with the same
            //number of placements in reach come out with a hundred thousand of them dark, has one
            //cause left: the box test that picks the placements a chunk may be shadowed by is
            //dropping them for that tile's chunks. This line measures that instead of guessing at
            //it - the tile's own ground span, and for three of its chunks how many of the gathered
            //placements survive that test, plus the verdict of one ray traced from the middle texel
            //of each of those chunks against exactly that surviving set. The span is printed with
            //them because it is what the test is measured against.
            //The first tiles of a walk are probed so the shape of the work reads, and every
            //sixteenth after that so the tiles the walk called quiet get probed too: a tile
            //reported as "models gathered, nothing dark" is only worth believing once the box test
            //and one ray traced against what that test kept have been shown for it, and those tiles
            //fall on this same gate.
            if ((_wholeTileIdx <= 6 || _wholeTileIdx % 16 == 0) && targets.Count > 0)
            {
                var lo = hyLo[0];
                var hi = hyHi[0];
                var text = "";
                var probes = Math.Min(3, targets.Count);
                for (int p = 0; p < probes; p++)
                {
                    var pick = p == 0 ? 0 : p == 1 ? targets.Count / 2 : targets.Count - 1;
                    var chp = targets[pick].Ch;
                    if (chp == null) continue;
                    var ccp = new Vector3(-chp.Position.Y + cs / 2f, chp.Position.Z, -chp.Position.X + cs / 2f);
                    var lw = new List<ShadowOcc>();
                    var lm = new List<ShadowOcc>();
                    foreach (var m in wmoOcc)
                        if (BakeNear(ccp, hyLo[pick], hyHi[pick], cs, maxDist, sun, 0f, m)) lw.Add(m);
                    foreach (var m in m2Occ)
                        if (BakeNear(ccp, hyLo[pick], hyHi[pick], cs, maxDist, sun, 0f, m)) lm.Add(m);
                    var blocked = "-";
                    var at = "";
                    var gy = HeightAtGL(-chp.Position.Y + 32.5f * texStep, -chp.Position.X + 32.5f * texStep);
                    if (float.IsFinite(gy))
                    {
                        var rayFrom = new Vector3(-chp.Position.Y + 32.5f * texStep, gy + 0.3f, -chp.Position.X + 32.5f * texStep);
                        var far = 0f;
                        var hitAny = SunRayOccluded(opt, rayFrom, sun, maxDist, lw, lm, 0, false, out far);
                        blocked = hitAny ? "yes" : "no";
                        at = $" · first hit at {far}";
                    }
                    text += $" · chunk {pick}: local WMO {lw.Count} · local M2 {lm.Count} · middle texel ground {gy} · blocked {blocked}{at}";
                }
                Diag($"reach ({WalkStamp}) tile {_wholeTileX}_{_wholeTileY}: ground span {lo} .. {hi} · chunks probed {probes}{text}");
            }
            //Resetting here would empty a bar that is already part way across the map.
        }
        else ShadowBakeProgressReset?.Invoke();
        return true;
    }

    //Chunks the bake scope covers; an empty selection never widens to the whole map.
    private List<(AdtFile Adt, MapChunk Ch)> CollectBakeTargets(BakeScope scope, AdtFile? wholeTile)
    {
        var seen = new HashSet<MapChunk>();
        var targets = new List<(AdtFile Adt, MapChunk Ch)>();
        //Each tile that gets walked prints its own numbers inside WalkTileChunks, where the counters
        //of that walk are kept: the gather line used to print them from here, and a print at this
        //distance read them as their declared values (tiles tried 0 of a walk that had run), which
        //made a walk that ran look like one that never started. One print per tile walked, at the
        //place that knows, and the gather line only carries what it holds itself.
        if (scope == BakeScope.SelectedChunks)
        {
            foreach (var k in _bakeChunks)
            {
                int tileX = BakeChunkTile(k.Col), tileY = BakeChunkTile(k.Row);
                if (!_tileCache.TryGetValue((tileX, tileY), out var a) || a == null) continue;
                var ch = a.Chunks[BakeChunkLocal(k.Row), BakeChunkLocal(k.Col)];
                if (ch != null && seen.Add(ch)) targets.Add((a, ch));
            }
            //An empty selection stays empty: the caller refuses such a bake instead of widening it
            //to the whole map, because these users asked for chunks they picked.
        }
        else if (scope == BakeScope.EditedTiles) foreach (var a in _editedTiles.Values) if (a != null) WalkTileChunks(a, seen, targets, "edited tile");
        else if (scope == BakeScope.WholeMap)
        {
            //Three sources for this tile's chunks, tried in order: the tile the step before this
            //read out of the archives and handed over as a parameter, the cache's entry for the
            //walk's key, and the field the walk keeps. Whichever carries chunks is what the rays get,
            //and WalkTileChunks prints its own line naming the source it was handed and what that
            //tile's array held, so the file says which of the three was tried and rules out the rest
            //by what it found - a tile that came in as nothing at all prints differently from one
            //whose array held no chunks.
            if (wholeTile != null) WalkTileChunks(wholeTile, seen, targets, "handed over");
            if (targets.Count == 0 && _wholeTileX >= 0)
            {
                if (_tileCache.TryGetValue((_wholeTileX, _wholeTileY), out var wt) && wt != null)
                    WalkTileChunks(wt, seen, targets, "cache entry for the key");
                else if (_wholeTileIdx <= 2)
                    Notify?.Invoke($"Bake shadows: the whole-map walk is on tile {_wholeTileX}_{_wholeTileY} but the cache holds nothing for it - the tile was read and then dropped, so its chunks never reached the rays.");
            }
            if (targets.Count == 0 && _wholeAdt != null) WalkTileChunks(_wholeAdt, seen, targets, "the walk's own field");
        }
        else foreach (var kv in _tileCache) if (kv.Value != null) WalkTileChunks(kv.Value, seen, targets, "streamed tile");
        //What the gather itself holds: the scope it was asked for, whether a tile was handed over at
        //all, and how many chunk pairs it is returning. The per-tile numbers live in the walk's own
        //line, printed where its counters are; this line only carries the two things this scope owns,
        //which is what tells a walk that found no chunks from a gather that never got them.
        if (scope == BakeScope.WholeMap && _wholeTileIdx <= 6)
        {
            var handed = wholeTile != null ? "yes" : "no";
            var line = $"gather ({WalkStamp}) tile {_wholeTileIdx} at {_wholeTileX}_{_wholeTileY} · scope {(int)scope} of 4 · param tile {handed} · returning chunks {targets.Count}";
            Notify?.Invoke(line);
            Diag(line);
        }
        return targets;
    }

    //One tile's chunks put into the bake's target list, walking the tile's own array by its own
    //dimensions, and the numbers about that walk printed here, where they are kept: the tile's
    //dimensions and flat length, how many of its slots held a chunk and how many held nothing, what
    //the seen set refused because the chunk was already in for another tile, and how many pairs are
    //going out. Printing at this point is the whole point of the diagnosis: the same numbers printed
    //further away read back as their declared values, which made a walk that had run look like one
    //that never started. The walk names the source it was given, so the three sources of a whole-map
    //step can be told apart in the file.
    private void WalkTileChunks(AdtFile? a, HashSet<MapChunk> seen, List<(AdtFile Adt, MapChunk Ch)> targets, string source)
    {
        var tried = 0;
        var held = 0;
        var empty = 0;
        var dupes = 0;
        var taken = 0;
        var dim0 = 0;
        var dim1 = 0;
        var flat = 0;
        if (a != null)
        {
            tried = 1;
            var grid = a.Chunks;
            dim0 = grid.GetLength(0);
            dim1 = grid.GetLength(1);
            flat = grid.Length;
            for (int cy = 0; cy < dim0; cy++)
                for (int cx = 0; cx < dim1; cx++)
                {
                    var ch = grid[cy, cx];
                    if (ch == null) { empty++; continue; }
                    held++;
                    if (seen.Add(ch)) { taken++; targets.Add((a, ch)); }
                    else dupes++;
                }
        }
        if (_wholeTileIdx <= 6 || _wholeTileIdx % 16 == 0)
            Diag($"walk ({WalkStamp}) {source} · tiles tried {tried} · chunk array {dim0}x{dim1} flat {flat} · slots walked {empty + held} · holding a chunk {held} · holding nothing {empty} · already in for another tile {dupes} · chunk(s) taken {taken} · list now {targets.Count}");
    }

    //Tiles whose geometry can reach those chunks: the tiles the chunks live in, padded by the ray
    //length because a shadow crosses a tile border. Only these get their WMO/M2 geometry parsed,
    //which is what keeps baking a handful of chunks snappy in a streamed map. One tile is 533 yd,
    //so any reach up to that (the sidebar's 250 default included) still pads by exactly one ring.
    private HashSet<(int X, int Y)> BakeTilesInReach(List<(AdtFile Adt, MapChunk Ch)> targets, float maxDist,
                                                     int seedX, int seedY)
    {
        const float tileSize = AdtFile.TileSize;
        int pad = (int)Math.Ceiling(Math.Max(1f, maxDist) / tileSize) + 1;
        var want = new HashSet<(int X, int Y)>();
        void PadAround(int tx, int ty)
        {
            for (int dy = -pad; dy <= pad; dy++)
                for (int dx = -pad; dx <= pad; dx++)
                    want.Add((tx + dx, ty + dy));
        }
        foreach (var t in targets)
            foreach (var kv in _tileCache)
            {
                if (kv.Value != t.Adt) continue;
                var (tx, ty) = kv.Key;
                PadAround(tx, ty);
            }
        //The tile a whole-map walk is baking is padded by the key it is on, not by the object the
        //cache holds for it: the streaming loader is free to drop a tile the walk opened, and a
        //tile that is no longer in the cache is invisible to the identity walk above, which leaves
        //the rays of that tile with no tile to cast against at all - the cheapest thing a step can
        //do, and the one that let a whole map count its slots in seconds.
        if (seedX >= 0 && seedY >= 0) PadAround(seedX, seedY);
        return want;
    }

    //Runs one slice of the pending job: slice chunks worth of rays (-1 = every remaining chunk),
    //in parallel, and each chunk's grid in parallel row bands when the slice is too short to fill
    //the cores by itself. The viewport render loop calls it a few chunks per frame, so the window
    //keeps drawing between slices and only the chunk work below has to stay untouched.
    private void BakeChunks(int slice)
    {
        if (_job is not { } j) return;
        var targets = j.Targets;
        var touched = j.Touched;
        var wmoOcc = j.Wmos;
        var m2Occ = j.M2s;
        var opt = j.Opt;
        var sun = j.Sun;
        var cs = j.Cs;
        var texStep = j.TexStep;
        var maxDist = j.MaxDist;
        var subSamples = j.SubSamples;
        var subThreshold = j.SubThreshold;
        var from = j.Index;
        var to = slice < 0 ? targets.Count : Math.Min(targets.Count, from + slice);
        j.Index = to;

        //One progress event per slice, fired here rather than from the chunk workers: this runs on
        //the window's render thread, so the queued update reaches the sidebar bar at the frame end.
        //A whole-map job reports where its own chunks land inside the whole map's slot count, so
        //the bar reads as the continent rather than as the tile it happens to be holding.
        if (to > from) ShadowBakeProgress?.Invoke(j.BaseDone + to, j.TotalChunks > 0 ? j.TotalChunks : targets.Count);

        //Every ray of this bake runs along the sun exactly, so the box cull per chunk below has only
        //the straight segment to hold.
        System.Threading.Tasks.Parallel.For(from, to, i =>
        {
            var ch = targets[i].Ch;

            var cc = new Vector3(-ch.Position.Y + cs / 2f, ch.Position.Z, -ch.Position.X + cs / 2f);

            //The ground these rays start on, from the tile this chunk lives in (see PrepareShadowBake,
            //where it is measured once per tile). A chunk at the foot of a cliff or of a city wall
            //keeps its occluder whatever the height difference is.
            var hy0 = i < j.HyLo.Length ? j.HyLo[i] : -1e4f;
            var hy1 = i < j.HyHi.Length ? j.HyHi[i] : 1e4f;

            //No broadphase shortcut here. A chunk with nothing in reach still has to have every one
            //of its texels rewritten, otherwise a shadow the user brushed into such a chunk - or one
            //a previous bake left behind when the occluders were in reach then - stays in the map
            //forever and never gets cleared by the bake that should clear it.
            var localW = new List<ShadowOcc>();
            var localM = new List<ShadowOcc>();
            foreach (var m in wmoOcc)
                if (BakeNear(cc, hy0, hy1, cs, maxDist, sun, 0f, m)) localW.Add(m);
            foreach (var m in m2Occ)
                if (BakeNear(cc, hy0, hy1, cs, maxDist, sun, 0f, m)) localM.Add(m);

            var old = ch.ShadowMap;
            var map = old != null ? (byte[])old.Clone() : new byte[4096];

            //Aim at ~16 ray tasks whatever the slice holds: a one-chunk pick would otherwise run its
            //4096 rays on a single core, while a whole tile's chunks already fill the pool by
            //themselves. Bands write disjoint row ranges of map, so the grid stays race-free.
            var bands = Math.Clamp(16 / Math.Max(1, to - from), 1, 16);
            //Each band counts its own texels into its own slots, which is what keeps the same
            //race-free rule for the walk-out counters.
            var cnt = new int[bands * 3];
            System.Threading.Tasks.Parallel.For(0, bands, b =>
            {
                int gCnt = 0, nCnt = 0, sCnt = 0;
                for (int row = b * 64 / bands; row < (b + 1) * 64 / bands; row++)
                for (int col = 0; col < 64; col++)
                {
                    int idx = row * 64 + col;
                    if (ShadowKeepOld && old != null && old[idx] != 0) continue;

                    //Middle of the texel's cell, the point the client samples it at (see texStep).
                    float gx = -ch.Position.Y + (col + 0.5f) * texStep;
                    float gz = -ch.Position.X + (row + 0.5f) * texStep;
                    float gy = HeightAtGL(gx, gz);
                    if (float.IsNaN(gy))
                    {
                        //No ground to trace from, which leaves tiles that are not streamed. Clearing
                        //keeps a bake total: every texel of every selected chunk gets a verdict, so
                        //stale shadow cannot hide behind a skipped texel.
                        if (map[idx] != 0) map[idx] = 0;
                        nCnt++;
                        continue;
                    }

                    //Water is deliberately not consulted here. The lake bed is lit like any other
                    //ground in the client's own MCSH payloads, so a submerged texel keeps the shadow
                    //its bank casts on it; skipping it leaves a crisp shadow edge at the shoreline,
                    //which is not what the 1.12 tiles have. The heightmap only decides where a ray
                    //starts, and the sole texels left out are those with no height to start at.
                    var origin = new Vector3(gx, gy + 0.3f, gz);
                    bool shadowed = false;
                    gCnt++;
                    if (!(opt.Terrain && TerrainBlocksRay(origin, sun, 32f)))
                    {
                        float dist = float.MaxValue;
                        //PASS 1: the layers that block light on their own, at the texel's middle:
                        //walls, roofs, trunks, crates and any alpha-flagged layer whose picture has
                        //no holes in it. One hit settles the texel, the way a single ray did before.
                        shadowed = SunRayOccluded(opt, origin, sun, maxDist, localW, localM, 0, false, out dist);
                        if (!shadowed && subSamples > 1)
                        {
                            //PASS 2: the see-through layers only, on a subSamples x subSamples grid
                            //of rays spread over the texel. The texel is shadowed once subThreshold
                            //of those rays hit, so 8 of a 3x3 set lets one leaf hole through: that is
                            //what makes a crown read like the client's own shadow rather than a solid
                            //blob, and it is only ever asked of leaves, never of a small solid prop.
                            int totalHits = 0;
                            float cell = texStep / subSamples;
                            //The walk stops as soon as the limit is met: the rays after it could only
                            //agree, and tracing them would buy nothing.
                            for (int sy = 0; sy < subSamples && totalHits < subThreshold; sy++)
                            for (int sx = 0; sx < subSamples && totalHits < subThreshold; sx++)
                            {
                                float px = gx + (sx + 0.5f - subSamples * 0.5f) * cell;
                                float pz = gz + (sy + 0.5f - subSamples * 0.5f) * cell;
                                float py = HeightAtGL(px, pz);
                                if (float.IsNaN(py)) continue;
                                //Only the starting point moves: every sub-ray still runs along the
                                //sun exactly, so the texel reads as the spread of its own ground
                                //cell rather than as a fan of directions.
                                var sub = new Vector3(px, py + 0.3f, pz);
                                float hd;
                                if (SunRayOccluded(opt, sub, sun, maxDist, localW, localM, 1, true, out hd))
                                    totalHits++;
                            }
                            if (totalHits >= subThreshold) shadowed = true;
                        }
                        else if (!shadowed) shadowed = SunRayOccluded(opt, origin, sun, maxDist, localW, localM, 1, true, out dist);
                    }

                    if (shadowed) sCnt++;
                    byte val = shadowed ? (byte)255 : (byte)0;
                    if (old == null ? val == 0 : old[idx] == val) continue;
                    map[idx] = val;
                }
                //The band's own counts go into its own slots of the shared array, which is what keeps
                //the rule the bands were cut by: each owns a disjoint set of rows, so no two of them
                //ever write the same slot, and the chunk's counters can be summed once afterwards.
                cnt[b * 3] = gCnt; cnt[b * 3 + 1] = nCnt; cnt[b * 3 + 2] = sCnt;
            });

            //What moved comes from diffing the grid once instead of a flag inside the ray loop,
            //because the bands write it at the same time. 4096 bytes is nothing next to the rays.
            if (j.TexGround != null && i < j.TexGround.Length)
            {
                int gs = 0, ns = 0, ss = 0;
                for (int b = 0; b < bands; b++)
                {
                    gs += cnt[b * 3]; ns += cnt[b * 3 + 1]; ss += cnt[b * 3 + 2];
                }
                j.TexGround[i] = gs; j.TexNoGround[i] = ns; j.TexShadow[i] = ss;
            }
            bool changedAny = false;
            bool any = false;
            for (int k = 0; k < 4096; k++)
            {
                if (map[k] != 0) any = true;
                if (old == null ? map[k] != 0 : map[k] != old[k]) changedAny = true;
            }

            if (!changedAny) return;
            ch.ShadowMap = any ? map : null;
            touched[i] = true;
        });
    }

    //Closes the job: pushes one undo stroke over everything the rays touched and rebuilds the tiles
    //whose texels actually changed, so Ctrl+Z can roll a whole multi-frame bake back at once.
    private int FinishShadowBake()
    {
        if (_job is not { } j) return 0;
        var targets = j.Targets;

        //Finish the progress bar: the last event always lands after the workers queued their own.
        //A cancelled bake does not fill it, since the chunks past where the rays stopped never got
        //a verdict of their own and a green bar would read as a bake that ran to the end.
        if (!_bakeCancelled) ShadowBakeProgress?.Invoke(targets.Count, targets.Count);

        int baked = 0;
        var dirty = new HashSet<AdtFile>();
        for (int i = 0; i < targets.Count; i++)
            if (j.Touched[i]) { baked++; dirty.Add(targets[i].Adt); }

        //The CPU copies stay. They are what the next bake of the same stretch reads, and both
        //renderers keep them within their own budget, so getting ready for a second bake of a city
        //costs no read and no parse at all - which is why a bake near Ironforge or Orgrimmar used to
        //spend tens of seconds before its bar could even start moving.

        if (baked == 0) { _job = null; Notify?.Invoke("Bake shadows: no occluders found in scope, nothing changed."); return 0; }

        PushUndo(j.Rec);
        foreach (var a in dirty) { MarkEdited(a); _terrain?.RebuildTile(a, _texCache); }
        Notify?.Invoke($"Ray-baked {baked} of {targets.Count} chunk(s) ({j.Wmos.Count} WMO + {j.M2s.Count} M2 occluders, " +
                       $"sun height {ShadowSunHeight}°, rotation {ShadowSunRotation}°, max {ShadowMaxDistance} yd). Ctrl+Z undoes.");
        _job = null;
        _bakeCancelled = false;
        return baked;
    }

    //One frame's worth of the pending bake. The slice is sized from what the last one cost rather
    //than a fixed step count: a 100-chunk selection would otherwise spend most of its wall clock
    //in a hundred redraws instead of in rays, while a whole map would freeze the window on one
    //enormous slice. Sizing by milliseconds keeps the bar moving and the redraws cheap.
    private void StepBakeFrame()
    {
        //The user asked this bake to stop. The work already spent is kept, which for a whole-map
        //walk means every tile that finished already handed over its bits: only the tile in the
        //middle of its chunks is left half-baked, and that tile's chunks keep what they settled on.
        if (_cancelAsked && (_job != null || _bakeQueued || _bakeWholeMap))
        {
            _cancelAsked = false;
            _bakeQueued = false;
            _bakeQueuedIdleDrawn = false;
            _bakeCancelled = true;
            if (_job != null)
            {
                if (_job.Whole) FinishWholeTile();
                else FinishShadowBake();
            }
            if (_bakeWholeMap) FinishWholeMapBake();
            return;
        }

        //A queued bake gets one frame of its own, with no rays and no gather in it: that frame is
        //what draws the empty blue bar and the "Preparing models" label the click asked for, and the
        //gather then costs the next frame while the sidebar still reads the same way.
        if (_job == null && _bakeQueued)
        {
            if (!_bakeQueuedIdleDrawn)
            {
                _bakeQueuedIdleDrawn = true;
                return;
            }

            var scope = _queuedScope;
            _bakeQueued = false;
            _bakeQueuedIdleDrawn = false;
            //A whole-map bake gathers nothing here: its first tile is opened by the turn below,
            //which reads that tile and its ring and hands the ordinary job machinery the chunks.
            if (scope != BakeScope.WholeMap) PrepareScopedShadowBake(scope);
            return;
        }

        //A whole-map walk takes its turns between tiles: with no job waiting, the next tile of the
        //queue is opened and its job is built, and the ordinary slice machinery below then walks its
        //64 chunks over the next few frames. One tile per frame is enough: reading and parsing one
        //ADT plus gathering its ring is the heavier part of a tile's cost on its own.
        if (_bakeWholeMap && _job == null)
        {
            if (_wholeTileIdx >= _wholeQueue.Count) { FinishWholeMapBake(); return; }
            var (tx, ty) = _wholeQueue[_wholeTileIdx++];
            if (!PrepareWholeTileBake(tx, ty))
            {
                //Nothing to trace in this tile; the frame ends here and the next one takes the next
                //tile, so a map of empty tiles still walks its queue at a tile a frame.
                ShadowBakeProgress?.Invoke(_wholeDone, _wholeTotal);
            }
            return;
        }

        if (_job is not { } j) return;
        //A bake is tied to the map its chunks came from, and a loaded map invalidates them.
        if (j.Map != _mapName)
        {
            _job = null;
            if (_bakeWholeMap) FinishWholeMapBake();
            Notify?.Invoke("Bake shadows: the map changed while rays were running, that bake was dropped.");
            return;
        }
        int remaining = j.Targets.Count - j.Index;
        if (remaining <= 0) { if (j.Whole) FinishWholeTile(); else FinishShadowBake(); return; }
        //First slice still guesses from the chunk count; afterwards it comes from measured cost.
        int slice = j.Slice > 0 ? j.Slice : Math.Max(1, remaining / 40);
        slice = Math.Min(slice, remaining);
        long t0 = _sw.ElapsedTicks;
        BakeChunks(slice);
        double spent = Math.Max(1d, (_sw.ElapsedTicks - t0) * 1000d / Stopwatch.Frequency);
        //Scale the next slice to about 12 ms of rays, which keeps a frame's worth of bake near the
        //frame budget whatever the chunks happen to cost in this part of the map.
        j.Slice = Math.Clamp((int)(slice * 12d / spent + 0.5d), 1, 1024);
        if (j.Index >= j.Targets.Count) { if (j.Whole) FinishWholeTile(); else FinishShadowBake(); }
    }

    private sealed class ShadowOpt
    {
        public bool AlphaTest, SkipTransparent, Terrain;
        public int AlphaThreshold, SubSamples, SubThreshold;
    }

    private sealed class ShadowOcc
    {
        public bool W;
        //This placement is asked to block light from a single ray whatever its layers are, because
        //its whole box is small enough that its shadow is a few texels wide.
        public bool SolidForced;
        //Whether this placement has anything at all for each of the two passes below: a placement of
        //nothing but leaves still pays a sphere and a box test for the pass it cannot be seen in.
        public bool AnySeeThrough, AnySolid;
        public Vector3 WC;
        public float WR, Scale;
        public Matrix4 Inv;
        public float[] V = [];
        public uint[] Idx = [];
        public int Stride;
        public TriRange[] Ranges = [];
        public float[] BBox = [];
        //The box around this placement's own triangles in world space, and the same box in the
        //geometry's own space. A whole city block is culled by a sphere as large as the block, so
        //near Ironforge the sphere lets nearly every ray through and the ray then pays for a
        //transform and a walk over the same building again; the box is what rejects it.
        public float[] WB = [];
        public float[] LB = [];
        //The triangles of this geometry bucketed in its own space, shared by every placement of it
        //since a ray is brought into that space anyway. Null when the geometry is too small for one
        //to pay off, in which case its triangles are simply walked.
        public TriGrid? Grid;
    }

    //The local-space triangle grid a ray walks: every triangle a range covers is bucketed into the
    //cells its own box touches, so a ray only meets the triangles sitting in the cells it crosses
    //instead of every triangle of every building in reach. A triangle whose box spans many cells
    //goes to Wide instead, which is always tested: there are few of them, long walls and floor
    //quads, and pasting them into hundreds of cells would cost more than testing them does.
    private sealed class TriGrid
    {
        public int DX, DY, DZ;
        public float MinX, MinY, MinZ, Cell;
        public int[] Start = [];   // one past the last triangle of each cell, so cells + 1 entries
        public int[] Tri = [];
        public int[] Wide = [];
        public int[] RangeOf = []; // which entry of Ranges covers a triangle, -1 when none does
    }

    private sealed class TriRange
    {
        public int Start, Count;
        public bool Alpha, Blocks;
        //This layer lets light through: it is flagged alpha-test and its picture really has holes,
        //so a ray is only sure it is blocked once several of the texel's rays hit it. A flagged
        //layer drawn from an opaque picture is not see-through and blocks on its own.
        public bool SeeThrough;
        public string Tex = "";
        public byte[]? Rgba;
        public int TW, TH;
    }

    private static float[] BuildTriBoxes(float[] v, uint[] idx, int stride)
    {
        int n = idx.Length / 3;
        var bb = new float[n * 6];
        for (int t = 0; t < n; t++)
        {
            int ii = t * 3, b = t * 6;
            int o0 = (int)idx[ii] * stride, o1 = (int)idx[ii + 1] * stride, o2 = (int)idx[ii + 2] * stride;
            if (o2 + 2 >= v.Length)
            {
                bb[b] = bb[b + 1] = bb[b + 2] = float.MinValue;
                bb[b + 3] = bb[b + 4] = bb[b + 5] = float.MaxValue;
                continue;
            }
            float minX = v[o0], minY = v[o0 + 1], minZ = v[o0 + 2];
            float maxX = minX, maxY = minY, maxZ = minZ;
            //Measured straight here, without a pair-sized array per triangle: this runs over every
            //triangle of every model a bake reads, which is a large share of what getting ready
            //costs near a city, and allocating for each triangle buries the compiler in garbage.
            for (int k = 1; k <= 2; k++)
            {
                int o = k == 1 ? o1 : o2;
                if (v[o] < minX) minX = v[o]; else if (v[o] > maxX) maxX = v[o];
                if (v[o + 1] < minY) minY = v[o + 1]; else if (v[o + 1] > maxY) maxY = v[o + 1];
                if (v[o + 2] < minZ) minZ = v[o + 2]; else if (v[o + 2] > maxZ) maxZ = v[o + 2];
            }
            bb[b] = minX; bb[b + 1] = minY; bb[b + 2] = minZ;
            bb[b + 3] = maxX; bb[b + 4] = maxY; bb[b + 5] = maxZ;
        }
        return bb;
    }

    //The box around a geometry's own vertices, in its own space: the loosest box that costs nothing
    //but a pass over the positions, and the fallback for a model with no grid of its own. Empty when
    //there is nothing measurable in there.
    private static float[] LocalBoxOf(float[] v, int stride)
    {
        var bb = new float[] { float.MaxValue, float.MaxValue, float.MaxValue,
                               float.MinValue, float.MinValue, float.MinValue };
        for (int o = 0; o + 2 < v.Length; o += stride)
        {
            float x = v[o], y = v[o + 1], z = v[o + 2];
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) continue;
            if (x < bb[0]) bb[0] = x;
            if (y < bb[1]) bb[1] = y;
            if (z < bb[2]) bb[2] = z;
            if (x > bb[3]) bb[3] = x;
            if (y > bb[4]) bb[4] = y;
            if (z > bb[5]) bb[5] = z;
        }
        return bb[0] > bb[3] ? [] : bb;
    }

    //The same box through a transform, re-boxed along the axes: a WMO is rotated, so the rays have
    //to be rejected in world space against a box that grew to hold the turned one.
    private static float[] TransformBox(float[] box, Matrix4 xf)
    {
        if (box.Length < 6) return [];
        var bb = new float[] { float.MaxValue, float.MaxValue, float.MaxValue,
                               float.MinValue, float.MinValue, float.MinValue };
        for (int c = 0; c < 8; c++)
        {
            var p = Vector3.TransformPosition(new Vector3((c & 1) == 0 ? box[0] : box[3],
                                                           (c & 2) == 0 ? box[1] : box[4],
                                                           (c & 4) == 0 ? box[2] : box[5]), xf);
            if (p.X < bb[0]) bb[0] = p.X;
            if (p.Y < bb[1]) bb[1] = p.Y;
            if (p.Z < bb[2]) bb[2] = p.Z;
            if (p.X > bb[3]) bb[3] = p.X;
            if (p.Y > bb[4]) bb[4] = p.Y;
            if (p.Z > bb[5]) bb[5] = p.Z;
        }
        return bb[0] > bb[3] ? [] : bb;
    }

    //A grid's own box: the cells cover the boxes of every triangle bucketed into it, wide ones
    //included, so this is the box the rays of this geometry can ever touch and the box a placement
    //is culled by.
    private static float[] GridBox(TriGrid g)
    {
        if (g.DX <= 0) return [];
        return new float[] { g.MinX, g.MinY, g.MinZ,
                             g.MinX + g.DX * g.Cell, g.MinY + g.DY * g.Cell, g.MinZ + g.DZ * g.Cell };
    }

    //The triangles of one geometry, bucketed in its own space: every triangle a range covers goes
    //into the cells its own box touches, so a ray only meets the triangles that sit in the cells it
    //crosses. A cell size around the size of a triangle is what keeps a ray down to the handful of
    //triangles it passes, and triangles whose box spans many cells are kept aside in Wide instead,
    //since pasting a long wall into a hundred cells costs more than testing it does for the few
    //rays that reach it. Null for geometry too small or too lopsided for this to pay off, in which
    //case its triangles are simply walked.
    private static TriGrid? BuildTriGrid(TriRange[] ranges, uint[] idx, float[] bb)
    {
        int nTri = idx.Length / 3;
        if (nTri < 96) return null;

        // which range covers which triangle: a triangle no range covers is never tested at all, so
        // it must not be in the grid either.
        var rangeOf = new int[nTri];
        for (int i = 0; i < nTri; i++) rangeOf[i] = -1;
        for (int r = 0; r < ranges.Length; r++)
        {
            var rg = ranges[r];
            int last = Math.Min(rg.Start + rg.Count, (int)idx.Length);
            for (int rt = Math.Max(0, rg.Start) / 3, lastTri = last / 3; rt < lastTri; rt++)
                rangeOf[rt] = r;
        }

        float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
        var span = 0f;
        var covered = 0;
        for (int t = 0; t < nTri; t++)
        {
            if (rangeOf[t] < 0) continue;
            var b = t * 6;
            if (b + 5 >= bb.Length || bb[b] > bb[b + 3]) continue;
            float sx = bb[b + 3] - bb[b], sy = bb[b + 4] - bb[b + 1], sz = bb[b + 5] - bb[b + 2];
            span += Math.Max(Math.Max(sx, sy), sz);
            covered++;
            if (bb[b] < minX) minX = bb[b];
            if (bb[b + 1] < minY) minY = bb[b + 1];
            if (bb[b + 2] < minZ) minZ = bb[b + 2];
            //The box's far corner, not its near one: measured from the near corner, the grid's own
            //extent stopped at the largest triangle start instead of the largest triangle end, so
            //the tallest part of any occluder sat outside the grid. A ray was then cut short at that
            //wall by the slab test below and never reached those triangles at all, which is what
            //made the cell walk disagree with walking every triangle near Ironforge.
            if (bb[b + 3] > maxX) maxX = bb[b + 3];
            if (bb[b + 4] > maxY) maxY = bb[b + 4];
            if (bb[b + 5] > maxZ) maxZ = bb[b + 5];
        }
        if (covered == 0 || !(minX <= maxX) || !(minY <= maxY) || !(minZ <= maxZ)) return null;
        float ex = maxX - minX, ey = maxY - minY, ez = maxZ - minZ;
        var biggest = Math.Max(Math.Max(Math.Max(ex, ey), ez), 1e-3f);

        //A cell around the size of a triangle is what keeps a ray down to the handful of triangles
        //it really passes: a triangle then lands in a couple of cells, and the ray crosses only the
        //cells it goes through. Bounded so a whole city cannot ask for a million cells.
        var cell = Math.Max(1f, span / covered);
        if (biggest / cell > 256f) cell = biggest / 256f;
        if (!(cell > 1e-4f) || !float.IsFinite(cell)) return null;
        int dx = Math.Max(1, (int)Math.Floor(ex / cell) + 1),
            dy = Math.Max(1, (int)Math.Floor(ey / cell) + 1),
            dz = Math.Max(1, (int)Math.Floor(ez / cell) + 1);
        var cells = (long)dx * dy * dz;
        if (cells > (1L << 20)) return null;
        int cc = (int)cells;

        int x0 = 0, x1 = 0, y0 = 0, y1 = 0, z0 = 0, z1 = 0;
        var eps = cell * 1e-3f;
        //The cells a triangle's own box touches. The box is grown a hair on both sides, never only
        //shifted: shifted, a box that sits just under a cell wall lost that wall's cell, and a ray
        //that only crossed that cell then never saw the triangle at all - which is what made the
        //grid disagree with walking every triangle near Ironforge, where the vertices sit on the
        //third-unit lattice and land against the cell walls.
        bool CellsOf(int t)
        {
            var b = t * 6;
            if (b + 5 >= bb.Length || bb[b] > bb[b + 3]) return false;
            x0 = Math.Clamp((int)Math.Floor((bb[b] - eps - minX) / cell), 0, dx - 1);
            x1 = Math.Clamp((int)Math.Floor((bb[b + 3] + eps - minX) / cell), 0, dx - 1);
            y0 = Math.Clamp((int)Math.Floor((bb[b + 1] - eps - minY) / cell), 0, dy - 1);
            y1 = Math.Clamp((int)Math.Floor((bb[b + 4] + eps - minY) / cell), 0, dy - 1);
            z0 = Math.Clamp((int)Math.Floor((bb[b + 2] - eps - minZ) / cell), 0, dz - 1);
            z1 = Math.Clamp((int)Math.Floor((bb[b + 5] + eps - minZ) / cell), 0, dz - 1);
            return true;
        }

        var count = new int[cc];
        var wide = new List<int>();
        for (int t = 0; t < nTri; t++)
        {
            if (rangeOf[t] < 0) continue;
            if (!CellsOf(t)) { wide.Add(t); continue; }
            if ((x1 - x0 + 1) * (y1 - y0 + 1) * (z1 - z0 + 1) > 8) { wide.Add(t); continue; }
            for (var z = z0; z <= z1; z++)
                for (var y = y0; y <= y1; y++)
                {
                    var row = (z * dy + y) * dx;
                    for (var x = x0; x <= x1; x++) count[row + x]++;
                }
        }

        var start = new int[cc + 1];
        for (int c = 0; c < cc; c++) start[c + 1] = start[c] + count[c];
        var tri = new int[start[cc]];
        for (int c = 0; c < cc; c++) count[c] = start[c];
        for (int t = 0; t < nTri; t++)
        {
            if (rangeOf[t] < 0) continue;
            if (!CellsOf(t)) continue;
            if ((x1 - x0 + 1) * (y1 - y0 + 1) * (z1 - z0 + 1) > 8) continue;
            for (var z = z0; z <= z1; z++)
                for (var y = y0; y <= y1; y++)
                {
                    var row = (z * dy + y) * dx;
                    for (var x = x0; x <= x1; x++) tri[count[row + x]++] = t;
                }
        }
        return new TriGrid
        {
            DX = dx, DY = dy, DZ = dz,
            MinX = minX, MinY = minY, MinZ = minZ, Cell = cell,
            Start = start, Tri = tri, Wide = wide.ToArray(), RangeOf = rangeOf,
        };
    }

    //The loose test used when a placement carries no box of its own: the model's sphere, inflated by
    //the reach of a ray from the chunk, plus the test that it is not behind the chunk along the sun.
    private static bool BakeNearSphere(Vector3 cc, ShadowOcc m, float cs, float maxDist, Vector3 sun)
    {
        float dx = m.WC.X - cc.X, dy = m.WC.Y - cc.Y, dz = m.WC.Z - cc.Z;
        float r = maxDist + cs + m.WR;
        if (dx * dx + dy * dy + dz * dz > r * r) return false;
        return dx * sun.X + dy * sun.Y + dz * sun.Z >= -m.WR - cs;
    }

    //Can the rays that start inside this chunk ever reach this placement's own box? They run maxDist
    //along the sun from the chunk's footprint at its own ground, hy0 to hy1, so they sweep that
    //footprint pushed by the segment they trace - per axis, by how far the sun goes along it. This
    //box replaces the sphere test above for everything the baker builds now, and the difference is
    //large near a city: a block of buildings is culled by a sphere as large as the block, which
    //accepted nearly every chunk and left every ray of the bake to be moved into the model's space
    //and walked over the same building again. dev is how far a soft pass can swing a ray sideways.
    private static bool BakeNear(Vector3 cc, float hy0, float hy1, float cs, float maxDist,
                                 Vector3 sun, float dev, ShadowOcc m)
    {
        var wb = m.WB;
        if (wb.Length < 6) return BakeNearSphere(cc, m, cs, maxDist, sun);
        float reachX = maxDist * (MathF.Abs(sun.X) + dev);
        float reachY = maxDist * (MathF.Abs(sun.Y) + dev);
        float reachZ = maxDist * (MathF.Abs(sun.Z) + dev);
        float x0 = cc.X - cs, x1 = cc.X + cs;
        float z0 = cc.Z - cs, z1 = cc.Z + cs;
        if (wb[3] < x0 - (sun.X < 0f ? reachX : 0f) || wb[0] > x1 + (sun.X > 0f ? reachX : 0f)) return false;
        if (wb[4] < hy0 - (sun.Y < 0f ? reachY : 0f) || wb[1] > hy1 + (sun.Y > 0f ? reachY : 0f)) return false;
        if (wb[5] < z0 - (sun.Z < 0f ? reachZ : 0f) || wb[2] > z1 + (sun.Z > 0f ? reachZ : 0f)) return false;
        return true;
    }

    //The lowest and highest ground a tile's heightmaps give: the rays of a bake start on the ground
    //of the tile their texel sits in, so this is the span they sweep vertically. Every chunk of the
    //tile is walked because a texel on a chunk border is read over the seam, where the neighbouring
    //chunk's own height vertices take part and can be far off a cliff. A tile with no readable height
    //gets a span wide enough that nothing is rejected because of it.
    private (float, float) GroundSpan(AdtFile adt)
    {
        float mn = float.MaxValue, mx = float.MinValue;
        for (int cy = 0; cy < AdtFile.ChunksPerSide; cy++)
            for (int cx = 0; cx < AdtFile.ChunksPerSide; cx++)
            {
                var ch = adt.Chunks[cy, cx];
                if (ch == null) continue;
                float zBase = ch.Position.Z;
                foreach (var h in ch.Heights)
                {
                    if (!float.IsFinite(h)) continue;
                    var at = zBase + h;
                    if (at < mn) mn = at;
                    if (at > mx) mx = at;
                }
            }
        if (!(mn <= mx)) { mn = 0f; mx = 0f; }
        //The margin is the ray's own lift plus the texels that lean over the tile's own edge.
        return (mn - 1f, mx + 1f);
    }

    private bool TerrainBlocksRay(Vector3 origin, Vector3 dir, float maxT)
    {
        for (float t = 1.5f; t < maxT; t += 1f + t * 0.06f)
        {
            float px = origin.X + dir.X * t, py = origin.Y + dir.Y * t, pz = origin.Z + dir.Z * t;
            float h = HeightAtGL(px, pz);
            if (!float.IsNaN(h) && h > py + 0.5f) return true;
        }
        return false;
    }

    //How much of a texture is left opaque by the cutoff, in percent: under 3% is a layer that might
    //as well not be there, 99 and up is a picture with no holes in it, so nothing about it can let
    //light through whatever its flag says.
    private static int AlphaCoveragePercent(byte[]? rgba, int w, int h, int threshold)
    {
        if (rgba == null || w <= 0 || h <= 0) return 100;
        int stepX = Math.Max(1, w / 16), stepY = Math.Max(1, h / 16);
        int samples = 0, solid = 0;
        for (int y = 0; y < h; y += stepY)
            for (int x = 0; x < w; x += stepX)
            {
                int ai = (y * w + x) * 4 + 3;
                if (ai >= rgba.Length) continue;
                samples++;
                if (rgba[ai] >= threshold) solid++;
            }
        if (samples == 0) return 100;
        return (int)(solid * 100d / samples + 0.5d);
    }

    //kind picks which half of the occluders this ray is asked about: 0 only the layers that block on
    //their own (walls, solid M2 parts), 1 only the see-through layers (leaves, a slatted fence), and
    //2 both, which is what a bake does when it has a single ray per texel to spend.
    private bool SunRayOccluded(ShadowOpt opt, Vector3 origin, Vector3 dir, float maxDist,
                                 List<ShadowOcc> w, List<ShadowOcc> m, int kind, bool alphaTest, out float dist)
    {
        dist = -1f;
        //The alpha-test checkbox gates per-texel alpha sampling; with it off, even a see-through
        //layer is treated as fully solid wherever it is consulted.
        bool sample = alphaTest && opt.AlphaTest;
        //Two loops rather than one over a list of lists: this runs for every ray of every texel, so
        //an array of the two lists would be allocated as many times as it is called.
        foreach (var occ in w)
        {
            //The two flags say whether a placement has anything at all for the pass this ray belongs
            //to, which keeps a whole crown of leaves out of the solid pass and a whole building out
            //of the see-through one, for the price of a flag instead of a sphere and a box test.
            if (kind == 0 ? !occ.AnySolid : kind == 1 ? !occ.AnySeeThrough : false) continue;
            if (RayOccludes(opt, occ, origin, dir, maxDist, sample, kind, out dist)) return true;
        }
        foreach (var occ in m)
        {
            if (kind == 0 ? !occ.AnySolid : kind == 1 ? !occ.AnySeeThrough : false) continue;
            if (RayOccludes(opt, occ, origin, dir, maxDist, sample, kind, out dist)) return true;
        }
        return false;
    }

    //One triangle of an occluder against a ray that was already brought into the occluder's own
    //space. Both walks below call this, so a bake that buckets the triangles into cells and one that
    //simply walks them decide exactly the same thing about every triangle they look at.
    private static bool TriOccludes(TriRange rg, ShadowOcc occ, int tri,
                                    float lox, float loy, float loz, float ldx, float ldy, float ldz,
                                    float maxLocal, bool alphaTest, int threshold, out float t)
    {
        t = 0f;
        var v = occ.V;
        var idx = occ.Idx;
        var bb = occ.BBox;
        var stride = occ.Stride;
        var nTri = idx.Length / 3;

        //The triangle's own box, as a slab of the ray: most of the triangles a ray is close to are
        //thrown away here, on six comparisons.
        var b = tri * 6;
        if (bb != null && tri < nTri && b + 5 < bb.Length)
        {
            float t0 = 0f, t1 = maxLocal;
            for (int ax = 0; ax < 3; ax++)
            {
                float od = ax == 0 ? lox : ax == 1 ? loy : loz;
                float dd = ax == 0 ? ldx : ax == 1 ? ldy : ldz;
                float blo = bb[b + ax], bhi = bb[b + 3 + ax];
                if (MathF.Abs(dd) < 1e-6f) { if (od < blo || od > bhi) return false; continue; }
                float ta = (blo - od) / dd, tb = (bhi - od) / dd;
                if (ta > tb) (ta, tb) = (tb, ta);
                if (ta > t0) t0 = ta;
                if (tb < t1) t1 = tb;
                if (t0 > t1) return false;
            }
        }

        var ii = tri * 3;
        if (ii + 2 >= idx.Length) return false;
        uint i0 = idx[ii], i1 = idx[ii + 1], i2 = idx[ii + 2];
        int o0 = (int)i0 * stride, o1 = (int)i1 * stride, o2 = (int)i2 * stride;
        if (o2 + 7 >= v.Length) return false;

        float axx = v[o0], ayy = v[o0 + 1], azz = v[o0 + 2];
        float e1x = v[o1] - axx, e1y = v[o1 + 1] - ayy, e1z = v[o1 + 2] - azz;
        float e2x = v[o2] - axx, e2y = v[o2 + 1] - ayy, e2z = v[o2 + 2] - azz;
        float px = ldy * e2z - ldz * e2y, py = ldz * e2x - ldx * e2z, pz = ldx * e2y - ldy * e2x;
        float det = e1x * px + e1y * py + e1z * pz;
        if (det > -1e-7f && det < 1e-7f) return false;
        float invDet = 1f / det;

        float sx = lox - axx, sy = loy - ayy, sz = loz - azz;
        float u = (sx * px + sy * py + sz * pz) * invDet;
        if (u < 0f || u > 1f) return false;
        float qx = sy * e1z - sz * e1y, qy = sz * e1x - sx * e1z, qz = sx * e1y - sy * e1x;
        float vv = (ldx * qx + ldy * qy + ldz * qz) * invDet;
        if (vv < 0f || u + vv > 1f) return false;
        float tt = (e2x * qx + e2y * qy + e2z * qz) * invDet;
        if (tt < 0.05f || tt > maxLocal) return false;

        bool sampleAlpha = rg.Alpha && alphaTest;
        var rgba = rg.Rgba;
        int tw = rg.TW, th = rg.TH;
        if (sampleAlpha && (rgba == null || rgba.Length < 4 || tw <= 0 || th <= 0)) sampleAlpha = false;
        if (sampleAlpha && rgba != null)
        {
            float u0 = v[o0 + 6], u1 = v[o1 + 6], u2 = v[o2 + 6];
            float w0 = v[o0 + 7], w1 = v[o1 + 7], w2 = v[o2 + 7];
            if (u0 != 0f || u1 != 0f || u2 != 0f || w0 != 0f || w1 != 0f || w2 != 0f)
            {
                float bw = 1f - u - vv;
                float hu = bw * u0 + u * u1 + vv * u2;
                float hv = bw * w0 + u * w1 + vv * w2;
                int tx = (int)((hu - MathF.Floor(hu)) * tw);
                int ty = (int)((hv - MathF.Floor(hv)) * th);
                if (tx < 0) tx = 0; else if (tx >= tw) tx = tw - 1;
                if (ty < 0) ty = 0; else if (ty >= th) ty = th - 1;
                int ai = (ty * tw + tx) * 4 + 3;
                if (ai >= rgba.Length || rgba[ai] < threshold) return false;
            }
        }

        t = tt;
        return true;
    }

    //Does one sun ray of the bake hit this occluder at all? Three filters run before a single
    //triangle is looked at, and they are ordered by how much each one costs: the model's sphere is
    //the cheap reject for something far away, the box around its own triangles is what rejects the
    //buildings a ray cannot reach at all - a whole block of a city is inside its own sphere almost
    //anywhere near it, so the sphere alone leaves every ray of a bake in Ironforge to be moved into
    //the model's space and walked over the same building - and then the ray only meets the triangles
    //that sit in the cells it crosses, instead of every triangle of the model.
    //kind keeps a ray to one half of an occluder: 0 asks only the layers that block on their own,
    //1 only the see-through ones, 2 asks both. A placement whose SolidForced flag is set was told to
    //behave as if all of it blocked on its own, since its shadow is too small for a ray count to
    //mean anything.
    private static bool RayOccludes(ShadowOpt opt, ShadowOcc occ, Vector3 origin, Vector3 dir, float maxDist,
                                     bool alphaTest, int kind, out float dist)
    {
        dist = -1f;
        bool wantSolid = kind == 0, wantSoft = kind == 1;
        float wx = occ.WC.X - origin.X, wy = occ.WC.Y - origin.Y, wz = occ.WC.Z - origin.Z;
        float along = wx * dir.X + wy * dir.Y + wz * dir.Z;
        float tClosest = along < 0f ? 0f : along > maxDist ? maxDist : along;
        float cx = wx - dir.X * tClosest, cy = wy - dir.Y * tClosest, cz = wz - dir.Z * tClosest;
        if (cx * cx + cy * cy + cz * cz > occ.WR * occ.WR) return false;

        float tNear = 0f, tFar = maxDist;
        var wb = occ.WB;
        if (wb.Length == 6)
        {
            for (int ax = 0; ax < 3; ax++)
            {
                float od = ax == 0 ? origin.X : ax == 1 ? origin.Y : origin.Z;
                float dd = ax == 0 ? dir.X : ax == 1 ? dir.Y : dir.Z;
                float blo = wb[ax], bhi = wb[3 + ax];
                if (MathF.Abs(dd) < 1e-6f) { if (od < blo || od > bhi) return false; continue; }
                float ta = (blo - od) / dd, tb = (bhi - od) / dd;
                if (ta > tb) (ta, tb) = (tb, ta);
                if (ta > tNear) tNear = ta;
                if (tb < tFar) tFar = tb;
                if (tNear > tFar) return false;
            }
        }

        var lo = Vector3.TransformPosition(origin, occ.Inv);
        var ld = Vector3.TransformVector(dir, occ.Inv);
        float lox = lo.X, loy = lo.Y, loz = lo.Z;
        float ldx = ld.X, ldy = ld.Y, ldz = ld.Z;
        float scale = occ.Scale <= 0f ? 1f : occ.Scale;
        float maxLocal = maxDist / scale;
        var idx = occ.Idx;
        var threshold = opt.AlphaThreshold;
        float hit;

        var g = occ.Grid;
        if (g != null)
        {
            //the few triangles the grid could not hold, which are tested whatever the ray
            for (int k = 0; k < g.Wide.Length; k++)
            {
                int tri = g.Wide[k], rg = g.RangeOf[tri];
                if (rg < 0) continue;
                var wr = occ.Ranges[rg];
                bool st = !occ.SolidForced && wr.SeeThrough;
                if (wantSolid && st) continue;
                if (wantSoft && !st) continue;
                if (opt.SkipTransparent && !wr.Blocks) continue;
                if (TriOccludes(wr, occ, tri, lox, loy, loz, ldx, ldy, ldz, maxLocal, alphaTest, threshold, out hit))
                { dist = hit * scale; return true; }
            }

            //the cells the ray crosses between here and the far end of its reach
            float gx0 = g.MinX, gy0 = g.MinY, gz0 = g.MinZ;
            float gx1 = gx0 + g.DX * g.Cell, gy1 = gy0 + g.DY * g.Cell, gz1 = gz0 + g.DZ * g.Cell;
            bool miss = false;
            float a0 = 0f, a1 = maxLocal;
            for (int ax = 0; ax < 3 && !miss; ax++)
            {
                float od = ax == 0 ? lox : ax == 1 ? loy : loz;
                float dd = ax == 0 ? ldx : ax == 1 ? ldy : ldz;
                float blo = ax == 0 ? gx0 : ax == 1 ? gy0 : gz0;
                float bhi = ax == 0 ? gx1 : ax == 1 ? gy1 : gz1;
                if (MathF.Abs(dd) < 1e-6f) { if (od < blo || od > bhi) miss = true; continue; }
                float ta = (blo - od) / dd, tb = (bhi - od) / dd;
                if (ta > tb) (ta, tb) = (tb, ta);
                if (ta > a0) a0 = ta;
                if (tb < a1) a1 = tb;
                if (a0 > a1) miss = true;
            }
            if (!miss)
            {
                var cell = g.Cell;
                //the cell holding the ray's entry point, and the parameter of the next cell wall of
                //each axis behind it: the walk always steps through the wall that comes first
                int cxw = Math.Clamp((int)Math.Floor((lox + ldx * a0 - gx0) / cell), 0, g.DX - 1);
                int cyw = Math.Clamp((int)Math.Floor((loy + ldy * a0 - gy0) / cell), 0, g.DY - 1);
                int czw = Math.Clamp((int)Math.Floor((loz + ldz * a0 - gz0) / cell), 0, g.DZ - 1);
                var ddx = MathF.Abs(ldx) < 1e-6f ? float.MaxValue : cell / MathF.Abs(ldx);
                var ddy = MathF.Abs(ldy) < 1e-6f ? float.MaxValue : cell / MathF.Abs(ldy);
                var ddz = MathF.Abs(ldz) < 1e-6f ? float.MaxValue : cell / MathF.Abs(ldz);
                var edge = ldx > 0f ? gx0 + (cxw + 1) * cell : gx0 + cxw * cell;
                float mx = MathF.Abs(ldx) < 1e-6f ? float.MaxValue : (edge - lox) / ldx;
                edge = ldy > 0f ? gy0 + (cyw + 1) * cell : gy0 + cyw * cell;
                float my = MathF.Abs(ldy) < 1e-6f ? float.MaxValue : (edge - loy) / ldy;
                edge = ldz > 0f ? gz0 + (czw + 1) * cell : gz0 + czw * cell;
                float mz = MathF.Abs(ldz) < 1e-6f ? float.MaxValue : (edge - loz) / ldz;
                int at = (czw * g.DY + cyw) * g.DX + cxw;
                for (;;)
                {
                    for (int k = g.Start[at], end = g.Start[at + 1]; k < end; k++)
                    {
                        int tri = g.Tri[k], rg = g.RangeOf[tri];
                        if (rg < 0) continue;
                        var wr = occ.Ranges[rg];
                        bool st = !occ.SolidForced && wr.SeeThrough;
                        if (wantSolid && st) continue;
                        if (wantSoft && !st) continue;
                        if (opt.SkipTransparent && !wr.Blocks) continue;
                        if (TriOccludes(wr, occ, tri, lox, loy, loz, ldx, ldy, ldz, maxLocal, alphaTest, threshold, out hit))
                        { dist = hit * scale; return true; }
                    }
                    //step across the nearest wall, and stop once the ray is out of its reach
                    var axisWall = mx <= my && mx <= mz ? 0 : my <= mz ? 1 : 2;
                    var stepAt = axisWall == 0 ? mx : axisWall == 1 ? my : mz;
                    if (stepAt > a1) break;
                    if (axisWall == 0) { cxw += ldx > 0f ? 1 : -1; mx += ddx; if (cxw < 0 || cxw >= g.DX) break; at = (czw * g.DY + cyw) * g.DX + cxw; }
                    else if (axisWall == 1) { cyw += ldy > 0f ? 1 : -1; my += ddy; if (cyw < 0 || cyw >= g.DY) break; at = (czw * g.DY + cyw) * g.DX + cxw; }
                    else { czw += ldz > 0f ? 1 : -1; mz += ddz; if (czw < 0 || czw >= g.DZ) break; at = (czw * g.DY + cyw) * g.DX + cxw; }
                }
            }
            return false;
        }

        //no grid: the triangles of every range, in the order they are stored
        foreach (var rg in occ.Ranges)
        {
            bool st = !occ.SolidForced && rg.SeeThrough;
            if (wantSolid && st) continue;
            if (wantSoft && !st) continue;
            if (opt.SkipTransparent && !rg.Blocks) continue;
            int last = Math.Min(rg.Start + rg.Count, idx.Length);
            for (int tri = Math.Max(0, rg.Start) / 3, lastTri = last / 3; tri < lastTri; tri++)
                if (TriOccludes(rg, occ, tri, lox, loy, loz, ldx, ldy, ldz, maxLocal, alphaTest, threshold, out hit))
                { dist = hit * scale; return true; }
        }
        return false;
    }

    private static bool BrushHitsChunk(Salmiak.Core.Formats.MapChunk chunk, Vector3 hit, float r)
    {
        const float cs = AdtFile.ChunkSize;
        float minX = -chunk.Position.Y, maxX = minX + cs;
        float minZ = -chunk.Position.X, maxZ = minZ + cs;
        float nx = Math.Clamp(hit.X, minX, maxX);
        float nz = Math.Clamp(hit.Z, minZ, maxZ);
        float dx = hit.X - nx, dz = hit.Z - nz;
        return dx * dx + dz * dz <= r * r;
    }

    private void ApplyBrush(Vector3 hit, float dt, bool lower)
    {
        const float step = AdtFile.ChunkSize / 8f;
        float r = BrushRadius;
        float amount = BrushStrength * dt * (lower ? -1f : 1f);
        var affected = new HashSet<AdtFile>();

        if (DoodadFollow) CaptureFollowClearance(hit, r);

        foreach (var kv in _tileCache)
        {
            var adt = kv.Value;
            if (adt == null) continue;
            (int tx, int ty) = kv.Key;
            float oX = -(32 - tx) * AdtFile.TileSize, oZ = -(32 - ty) * AdtFile.TileSize;
            if (hit.X + r < oX || hit.X - r > oX + AdtFile.TileSize ||
                hit.Z + r < oZ || hit.Z - r > oZ + AdtFile.TileSize) continue;

            for (int cy = 0; cy < AdtFile.ChunksPerSide; cy++)
            for (int cx = 0; cx < AdtFile.ChunksPerSide; cx++)
            {
                var chunk = adt.Chunks[cy, cx];
                if (chunk == null) continue;
                float ccx = -(chunk.Position.Y - 4 * step), ccz = -(chunk.Position.X - 4 * step);
                if (MathF.Abs(ccx - hit.X) > r + 30f || MathF.Abs(ccz - hit.Z) > r + 30f) continue;

                if (_stroke != null && !_stroke.Heights.ContainsKey(chunk))
                    _stroke.Heights[chunk] = (float[])chunk.Heights.Clone();

                bool touched = false;
                int vi = 0;
                for (int row = 0; row < 9; row++)
                {
                    for (int col = 0; col < 9; col++) { if (Adjust(chunk, col, row, vi, amount, r, hit, step, BrushFalloff)) touched = true; vi++; }
                    if (row < 8)
                        for (int col = 0; col < 8; col++) { if (Adjust(chunk, col + .5f, row + .5f, vi, amount, r, hit, step, BrushFalloff)) touched = true; vi++; }
                }
                if (touched) affected.Add(adt);
            }
        }

        if (_stroke != null) foreach (var adt in affected) _stroke.Tiles.Add(adt);
        foreach (var adt in affected) { MarkEdited(adt); _terrain!.UpdateTileHeights(adt); }

        if (DoodadFollow) FollowObjects(hit, r);
    }

    private readonly Dictionary<(AdtFile, int), float> _followClearD = new();

    private readonly Dictionary<(AdtFile, int), float> _followClearW = new();

    private void CaptureFollowClearance(Vector3 hit, float radius)
    {
        const float mapHalf = 32f * AdtFile.TileSize;
        float r2 = radius * radius;
        foreach (var kv in _tileCache)
        {
            var adt = kv.Value;
            if (adt == null) continue;
            for (int i = 0; i < adt.Doodads.Count; i++)
            {
                var key = (adt, i);
                if (_followClearD.ContainsKey(key)) continue;
                var p = adt.Doodads[i].Position;
                float gx = p.X - mapHalf, gz = p.Z - mapHalf, dx = gx - hit.X, dz = gz - hit.Z;
                if (dx * dx + dz * dz >= r2) continue;
                float g = HeightAtGL(gx, gz);
                if (float.IsNaN(g)) continue;
                _followClearD[key] = p.Y - g;
                if (_stroke != null && !_stroke.DoodadPos.ContainsKey(key)) _stroke.DoodadPos[key] = p;
            }
            for (int i = 0; i < adt.Wmos.Count; i++)
            {
                var key = (adt, i);
                if (_followClearW.ContainsKey(key)) continue;
                var p = adt.Wmos[i].Position;
                float gx = p.X - mapHalf, gz = p.Z - mapHalf, dx = gx - hit.X, dz = gz - hit.Z;
                if (dx * dx + dz * dz >= r2) continue;
                float g = HeightAtGL(gx, gz);
                if (float.IsNaN(g)) continue;
                _followClearW[key] = p.Y - g;
                if (_stroke != null && !_stroke.WmoPos.ContainsKey(key)) _stroke.WmoPos[key] = p;
            }
        }
    }

    private void FollowObjects(Vector3 hit, float radius)
    {
        const float mapHalf = 32f * AdtFile.TileSize;
        float r2 = radius * radius;
        bool needFull = false;
        foreach (var kv in _tileCache)
        {
            var adt = kv.Value;
            if (adt == null) continue;
            for (int i = 0; i < adt.Doodads.Count; i++)
            {
                if (!_followClearD.TryGetValue((adt, i), out float clr)) continue;
                var d = adt.Doodads[i];
                float gx = d.Position.X - mapHalf, gz = d.Position.Z - mapHalf, dx = gx - hit.X, dz = gz - hit.Z;
                if (dx * dx + dz * dz >= r2) continue;
                float g = HeightAtGL(gx, gz);
                if (float.IsNaN(g)) continue;
                d.Position.Y = g + clr;
                adt.Doodads[i] = d;
                MarkEdited(adt);
                if (_doodads == null || !_doodads.UpdateInstance(adt, i, DoodadRenderer.BuildTransform(d))) needFull = true;
            }
            for (int i = 0; i < adt.Wmos.Count; i++)
            {
                if (!_followClearW.TryGetValue((adt, i), out float clr)) continue;
                var d = adt.Wmos[i];
                float gx = d.Position.X - mapHalf, gz = d.Position.Z - mapHalf, dx = gx - hit.X, dz = gz - hit.Z;
                if (dx * dx + dz * dz >= r2) continue;
                float g = HeightAtGL(gx, gz);
                if (float.IsNaN(g)) continue;
                d.Position.Y = g + clr;
                adt.Wmos[i] = d;
                MarkEdited(adt);
                if (_wmos == null || !_wmos.UpdateInstance(adt, i, WmoRenderer.BuildTransform(d))) needFull = true;
            }
        }
        if (needFull) RefreshStreaming();
    }

    private void ApplyFlatten(Vector3 hit, float dt)
    {
        if (float.IsNaN(_flattenTarget))
        {
            float t = HeightAtGL(hit.X, hit.Z);
            if (float.IsNaN(t)) return;
            _flattenTarget = t;
        }

        const float step = AdtFile.ChunkSize / 8f;
        float r = BrushRadius;
        float rate = Math.Clamp(BrushStrength * dt * 0.05f, 0f, 1f);
        var affected = new HashSet<AdtFile>();

        if (DoodadFollow) CaptureFollowClearance(hit, r);

        foreach (var kv in _tileCache)
        {
            var adt = kv.Value;
            if (adt == null) continue;
            (int tx, int ty) = kv.Key;
            float oX = -(32 - tx) * AdtFile.TileSize, oZ = -(32 - ty) * AdtFile.TileSize;
            if (hit.X + r < oX || hit.X - r > oX + AdtFile.TileSize ||
                hit.Z + r < oZ || hit.Z - r > oZ + AdtFile.TileSize) continue;

            for (int cy = 0; cy < AdtFile.ChunksPerSide; cy++)
            for (int cx = 0; cx < AdtFile.ChunksPerSide; cx++)
            {
                var chunk = adt.Chunks[cy, cx];
                if (chunk == null) continue;
                float ccx = -(chunk.Position.Y - 4 * step), ccz = -(chunk.Position.X - 4 * step);
                if (MathF.Abs(ccx - hit.X) > r + 30f || MathF.Abs(ccz - hit.Z) > r + 30f) continue;

                if (_stroke != null && !_stroke.Heights.ContainsKey(chunk))
                    _stroke.Heights[chunk] = (float[])chunk.Heights.Clone();

                bool touched = false;
                int vi = 0;
                for (int row = 0; row < 9; row++)
                {
                    for (int col = 0; col < 9; col++) { if (FlattenVert(chunk, col, row, vi, rate, r, hit, step)) touched = true; vi++; }
                    if (row < 8)
                        for (int col = 0; col < 8; col++) { if (FlattenVert(chunk, col + .5f, row + .5f, vi, rate, r, hit, step)) touched = true; vi++; }
                }
                if (touched) affected.Add(adt);
            }
        }

        if (_stroke != null) foreach (var adt in affected) _stroke.Tiles.Add(adt);
        foreach (var adt in affected) { MarkEdited(adt); _terrain!.UpdateTileHeights(adt); }

        if (DoodadFollow) FollowObjects(hit, r);
    }

    private bool FlattenVert(Salmiak.Core.Formats.MapChunk ch, float col, float row, int vi,
                             float rate, float radius, Vector3 hit, float step)
    {
        float gx = -(ch.Position.Y - col * step);
        float gz = -(ch.Position.X - row * step);
        float dx = gx - hit.X, dz = gz - hit.Z;
        float d = MathF.Sqrt(dx * dx + dz * dz);
        if (d >= radius) return false;
        float f = Falloff(d, radius, BrushFalloff);
        float absH = ch.Position.Z + ch.Heights[vi];
        float nh = absH + (_flattenTarget - absH) * (rate * f);
        ch.Heights[vi] = nh - ch.Position.Z;
        return true;
    }

    private void ApplySmooth(Vector3 hit, float dt)
    {
        const float step = AdtFile.ChunkSize / 8f;
        float r = BrushRadius;
        float rate = Math.Clamp(BrushStrength * dt * 0.06f, 0f, 1f);

        double sum = 0, wsum = 0;
        foreach (var kv in _tileCache)
        {
            var adt = kv.Value; if (adt == null) continue;
            if (!TileOverlapsBrush(kv.Key, hit, r)) continue;
            for (int cy = 0; cy < AdtFile.ChunksPerSide; cy++)
            for (int cx = 0; cx < AdtFile.ChunksPerSide; cx++)
            {
                var chunk = adt.Chunks[cy, cx];
                if (chunk == null || !ChunkNearBrush(chunk, hit, r, step)) continue;
                ForEachVertex(chunk, step, (gx, gz, vi) =>
                {
                    float d = Dist(gx, gz, hit);
                    if (d >= r) return;
                    float w = Falloff(d, r, BrushFalloff);
                    sum += w * (chunk.Position.Z + chunk.Heights[vi]);
                    wsum += w;
                });
            }
        }
        if (wsum <= 0) return;
        float avg = (float)(sum / wsum);

        if (DoodadFollow) CaptureFollowClearance(hit, r);

        var affected = new HashSet<AdtFile>();
        foreach (var kv in _tileCache)
        {
            var adt = kv.Value; if (adt == null) continue;
            if (!TileOverlapsBrush(kv.Key, hit, r)) continue;
            for (int cy = 0; cy < AdtFile.ChunksPerSide; cy++)
            for (int cx = 0; cx < AdtFile.ChunksPerSide; cx++)
            {
                var chunk = adt.Chunks[cy, cx];
                if (chunk == null || !ChunkNearBrush(chunk, hit, r, step)) continue;
                if (_stroke != null && !_stroke.Heights.ContainsKey(chunk))
                    _stroke.Heights[chunk] = (float[])chunk.Heights.Clone();
                bool touched = false;
                ForEachVertex(chunk, step, (gx, gz, vi) =>
                {
                    float d = Dist(gx, gz, hit);
                    if (d >= r) return;
                    float f = Falloff(d, r, BrushFalloff);
                    float absH = chunk.Position.Z + chunk.Heights[vi];
                    chunk.Heights[vi] = (absH + (avg - absH) * rate * f) - chunk.Position.Z;
                    touched = true;
                });
                if (touched) affected.Add(adt);
            }
        }

        if (_stroke != null) foreach (var adt in affected) _stroke.Tiles.Add(adt);
        foreach (var adt in affected) { MarkEdited(adt); _terrain!.UpdateTileHeights(adt); }
        if (DoodadFollow) FollowObjects(hit, r);
    }

    private void ApplyNoise(Vector3 hit, float dt)
    {
        const float step = AdtFile.ChunkSize / 8f;
        float r = BrushRadius;
        float amp = BrushStrength * dt * 0.6f;
        var affected = new HashSet<AdtFile>();

        foreach (var kv in _tileCache)
        {
            var adt = kv.Value; if (adt == null) continue;
            if (!TileOverlapsBrush(kv.Key, hit, r)) continue;
            for (int cy = 0; cy < AdtFile.ChunksPerSide; cy++)
            for (int cx = 0; cx < AdtFile.ChunksPerSide; cx++)
            {
                var chunk = adt.Chunks[cy, cx];
                if (chunk == null || !ChunkNearBrush(chunk, hit, r, step)) continue;
                if (_stroke != null && !_stroke.Heights.ContainsKey(chunk))
                    _stroke.Heights[chunk] = (float[])chunk.Heights.Clone();
                bool touched = false;
                ForEachVertex(chunk, step, (gx, gz, vi) =>
                {
                    float d = Dist(gx, gz, hit);
                    if (d >= r) return;
                    float f = Falloff(d, r, BrushFalloff);
                    chunk.Heights[vi] += NoiseAt(gx, gz) * amp * f;
                    touched = true;
                });
                if (touched) affected.Add(adt);
            }
        }

        if (_stroke != null) foreach (var adt in affected) _stroke.Tiles.Add(adt);
        foreach (var adt in affected) { MarkEdited(adt); _terrain!.UpdateTileHeights(adt); }
    }

    private float NoiseAt(float gx, float gz)
    {
        float cell = MathF.Max(NoiseGrain, 1f);
        float fx = gx / cell, fz = gz / cell;
        int ix = (int)MathF.Floor(fx), iz = (int)MathF.Floor(fz);
        float tx = fx - ix, tz = fz - iz;
        tx = tx * tx * (3f - 2f * tx);
        tz = tz * tz * (3f - 2f * tz);
        float v00 = LatticeHash(ix, iz),     v10 = LatticeHash(ix + 1, iz);
        float v01 = LatticeHash(ix, iz + 1), v11 = LatticeHash(ix + 1, iz + 1);
        float a = v00 + (v10 - v00) * tx;
        float b = v01 + (v11 - v01) * tx;
        return a + (b - a) * tz;
    }

    private float LatticeHash(int x, int z)
    {
        uint h = unchecked((uint)x * 73856093u ^ (uint)z * 19349663u ^ _noiseSeed * 83492791u);
        h ^= h >> 13; h *= 0x85ebca6bu; h ^= h >> 16;
        return h / (float)uint.MaxValue * 2f - 1f;
    }

    private static float Dist(float gx, float gz, Vector3 hit)
    { float dx = gx - hit.X, dz = gz - hit.Z; return MathF.Sqrt(dx * dx + dz * dz); }

    private static bool TileOverlapsBrush((int tx, int ty) key, Vector3 hit, float r)
    {
        float oX = -(32 - key.tx) * AdtFile.TileSize, oZ = -(32 - key.ty) * AdtFile.TileSize;
        return !(hit.X + r < oX || hit.X - r > oX + AdtFile.TileSize ||
                 hit.Z + r < oZ || hit.Z - r > oZ + AdtFile.TileSize);
    }

    private static bool ChunkNearBrush(Salmiak.Core.Formats.MapChunk chunk, Vector3 hit, float r, float step)
    {
        float ccx = -(chunk.Position.Y - 4 * step), ccz = -(chunk.Position.X - 4 * step);
        return MathF.Abs(ccx - hit.X) <= r + 30f && MathF.Abs(ccz - hit.Z) <= r + 30f;
    }

    private static void ForEachVertex(Salmiak.Core.Formats.MapChunk ch, float step, Action<float, float, int> visit)
    {
        int vi = 0;
        for (int row = 0; row < 9; row++)
        {
            for (int col = 0; col < 9; col++)
            { visit(-(ch.Position.Y - col * step), -(ch.Position.X - row * step), vi); vi++; }
            if (row < 8)
                for (int col = 0; col < 8; col++)
                { visit(-(ch.Position.Y - (col + .5f) * step), -(ch.Position.X - (row + .5f) * step), vi); vi++; }
        }
    }

    public bool LoadedHeightRange(out float min, out float max)
    {
        min = float.MaxValue; max = float.MinValue; bool any = false;
        foreach (var kv in _tileCache)
        {
            var adt = kv.Value; if (adt == null) continue;
            for (int cy = 0; cy < AdtFile.ChunksPerSide; cy++)
            for (int cx = 0; cx < AdtFile.ChunksPerSide; cx++)
            {
                var chunk = adt.Chunks[cy, cx]; if (chunk == null) continue;
                float bz = chunk.Position.Z;
                foreach (float hgt in chunk.Heights)
                { float a = bz + hgt; if (a < min) min = a; if (a > max) max = a; any = true; }
            }
        }
        if (!any) { min = 0f; max = 100f; }
        return any;
    }

    private float[]? _hmLum;

    private int _hmW, _hmH;

    private float _hmMinH, _hmMaxH;

    private bool _hmFlipV;

    private bool _hmPlacing;

    private Vector3? _hmCornerA;

    private readonly float[] _rectOutline = new float[4 * 64 * 3];

    public bool HeightmapPlacing => _hmPlacing;

    public bool BeginHeightmapPlacement(float[] lum, int iw, int ih, float minH, float maxH, bool flipV)
    {
        if (_terrain == null || _wdt == null) { Notify?.Invoke("Heightmap: load a terrain map first."); return false; }
        if (lum == null || iw <= 0 || ih <= 0 || lum.Length < iw * ih) { Notify?.Invoke("Heightmap: invalid image."); return false; }
        _hmLum = lum; _hmW = iw; _hmH = ih; _hmMinH = minH; _hmMaxH = maxH; _hmFlipV = flipV;
        _hmPlacing = true; _hmCornerA = null;
        Notify?.Invoke("Heightmap: click the first corner of the region (Esc to cancel).");
        ModeChanged?.Invoke(ModeLabel());
        return true;
    }

    private void CancelHeightmapPlacement(bool notify = true)
    {
        _hmPlacing = false; _hmCornerA = null; _hmLum = null;
        if (notify) Notify?.Invoke("Heightmap placement cancelled.");
        ModeChanged?.Invoke(ModeLabel());
    }

    private void HeightmapClick(int mx, int my)
    {
        if (!PickTerrain(mx, my, out var hit)) return;
        if (_hmCornerA == null)
        {
            _hmCornerA = hit;
            Notify?.Invoke("Heightmap: click the opposite corner (Esc to cancel).");
        }
        else
        {
            if (ApplyHeightmapRect(_hmCornerA.Value, hit)) CancelHeightmapPlacement(false);
            else _hmCornerA = null;
        }
    }

    private bool ApplyHeightmapRect(Vector3 a, Vector3 b)
    {
        if (_hmLum == null || _terrain == null) return false;
        float minX = MathF.Min(a.X, b.X), maxX = MathF.Max(a.X, b.X);
        float minZ = MathF.Min(a.Z, b.Z), maxZ = MathF.Max(a.Z, b.Z);
        float spanX = maxX - minX, spanZ = maxZ - minZ;
        if (spanX < 1f || spanZ < 1f) { Notify?.Invoke("Heightmap: region too small - click the first corner again."); return false; }

        const float step = AdtFile.ChunkSize / 8f;
        const float ts = AdtFile.TileSize;
        var rec = new Stroke();
        int verts = 0;

        foreach (var kv in _tileCache)
        {
            var adt = kv.Value; if (adt == null) continue;
            var (tx, ty) = kv.Key;
            float tMinX = (tx - 32) * ts, tMinZ = (ty - 32) * ts;
            if (tMinX + ts < minX || tMinX > maxX || tMinZ + ts < minZ || tMinZ > maxZ) continue;

            for (int cy = 0; cy < AdtFile.ChunksPerSide; cy++)
            for (int cx = 0; cx < AdtFile.ChunksPerSide; cx++)
            {
                var chunk = adt.Chunks[cy, cx]; if (chunk == null) continue;
                float[]? snapshot = null;
                float bz = chunk.Position.Z;
                ForEachVertex(chunk, step, (gx, gz, vi) =>
                {
                    if (gx < minX || gx > maxX || gz < minZ || gz > maxZ) return;
                    snapshot ??= (float[])chunk.Heights.Clone();
                    float u = (gx - minX) / spanX;
                    float v = (gz - minZ) / spanZ;
                    float s = SampleBilinear(_hmLum, _hmW, _hmH, u, _hmFlipV ? 1f - v : v);
                    chunk.Heights[vi] = (_hmMinH + s * (_hmMaxH - _hmMinH)) - bz;
                    verts++;
                });
                if (snapshot != null) { rec.Heights[chunk] = snapshot; rec.Tiles.Add(adt); }
            }
        }

        if (verts == 0) { Notify?.Invoke("Heightmap: rectangle covered no loaded terrain - click the first corner again."); return false; }
        PushUndo(rec);
        foreach (var adt in rec.Tiles) { MarkEdited(adt); _terrain.UpdateTileHeights(adt); }
        Notify?.Invoke($"Heightmap applied: {verts} vertices across {rec.Tiles.Count} tile(s)  [{_hmMinH:F0}–{_hmMaxH:F0} yd].");
        return true;
    }

    private int BuildRectOutline(Vector3 a, Vector3 b)
    {
        float minX = MathF.Min(a.X, b.X), maxX = MathF.Max(a.X, b.X);
        float minZ = MathF.Min(a.Z, b.Z), maxZ = MathF.Max(a.Z, b.Z);
        float spanX = maxX - minX, spanZ = maxZ - minZ;
        const int per = 48;
        int n = 0;
        void Put(float x, float z)
        {
            if ((n + 1) * 3 > _rectOutline.Length) return;
            float y = HeightAtGL(x, z); if (float.IsNaN(y)) y = a.Y;
            _rectOutline[n * 3] = x; _rectOutline[n * 3 + 1] = y + 0.5f; _rectOutline[n * 3 + 2] = z; n++;
        }
        for (int i = 0; i < per; i++) Put(minX + spanX * i / per, minZ);
        for (int i = 0; i < per; i++) Put(maxX, minZ + spanZ * i / per);
        for (int i = 0; i < per; i++) Put(maxX - spanX * i / per, maxZ);
        for (int i = 0; i < per; i++) Put(minX, maxZ - spanZ * i / per);
        return n;
    }

    private static float SampleBilinear(float[] lum, int iw, int ih, float u, float v)
    {
        u = Math.Clamp(u, 0f, 1f); v = Math.Clamp(v, 0f, 1f);
        float fx = u * (iw - 1), fy = v * (ih - 1);
        int x0 = (int)MathF.Floor(fx), y0 = (int)MathF.Floor(fy);
        int x1 = Math.Min(x0 + 1, iw - 1), y1 = Math.Min(y0 + 1, ih - 1);
        float tx = fx - x0, ty = fy - y0;
        float top = lum[y0 * iw + x0] + (lum[y0 * iw + x1] - lum[y0 * iw + x0]) * tx;
        float bot = lum[y1 * iw + x0] + (lum[y1 * iw + x1] - lum[y1 * iw + x0]) * tx;
        return top + (bot - top) * ty;
    }

    private void DeleteTerrainAt(Vector3 hit, bool restore)
    {
        const float step = AdtFile.ChunkSize / 8f;
        float r = BrushRadius;
        var affected = new HashSet<AdtFile>();

        foreach (var kv in _tileCache)
        {
            var adt = kv.Value;
            if (adt == null) continue;
            (int tx, int ty) = kv.Key;
            float oX = -(32 - tx) * AdtFile.TileSize, oZ = -(32 - ty) * AdtFile.TileSize;
            if (hit.X + r < oX || hit.X - r > oX + AdtFile.TileSize ||
                hit.Z + r < oZ || hit.Z - r > oZ + AdtFile.TileSize) continue;

            for (int cy = 0; cy < AdtFile.ChunksPerSide; cy++)
            for (int cx = 0; cx < AdtFile.ChunksPerSide; cx++)
            {
                var chunk = adt.Chunks[cy, cx];
                if (chunk == null) continue;
                float ccx = -(chunk.Position.Y - 4 * step), ccz = -(chunk.Position.X - 4 * step);
                if (MathF.Abs(ccx - hit.X) > r + 30f || MathF.Abs(ccz - hit.Z) > r + 30f) continue;

                ushort before = chunk.Holes, mask = before;
                for (int hRow = 0; hRow < 4; hRow++)
                for (int hCol = 0; hCol < 4; hCol++)
                {
                    float gx = -(chunk.Position.Y - (hCol * 2 + 1) * step);
                    float gz = -(chunk.Position.X - (hRow * 2 + 1) * step);
                    float dx = gx - hit.X, dz = gz - hit.Z;
                    if (dx * dx + dz * dz > r * r) continue;
                    int bit = 1 << (hRow * 4 + hCol);
                    mask = (ushort)(restore ? (mask & ~bit) : (mask | bit));
                }
                if (mask == before) continue;
                if (_stroke != null && !_stroke.Holes.ContainsKey(chunk)) _stroke.Holes[chunk] = before;
                chunk.Holes = mask;
                affected.Add(adt);
            }
        }

        if (_stroke != null) foreach (var adt in affected) _stroke.Tiles.Add(adt);
        foreach (var adt in affected) { MarkEdited(adt); _terrain!.RebuildTile(adt, _texCache); }
    }

    private static bool Adjust(Salmiak.Core.Formats.MapChunk ch, float col, float row, int vi,
                               float amount, float radius, Vector3 hit, float step, BrushShape shape)
    {
        float gx = -(ch.Position.Y - col * step);
        float gz = -(ch.Position.X - row * step);
        float dx = gx - hit.X, dz = gz - hit.Z;
        float d = MathF.Sqrt(dx * dx + dz * dz);
        if (d >= radius) return false;
        ch.Heights[vi] += amount * Falloff(d, radius, shape);
        return true;
    }

    private void ToggleRiverMode()
    {
        if (!EditMode || DoodadMode || WmoMode)
        {
            Notify?.Invoke("Enable terrain edit mode (Ctrl+E) to use the river carver.");
            return;
        }
        RiverMode = !RiverMode;
        _riverNodes.Clear();
        _riverVertCount = 0;
        if (RiverMode)
        {
            OpenRiverPicker?.Invoke();
            Notify?.Invoke("River: click waypoints, Enter carves, Backspace removes a point, Esc cancels.");
            return;
        }
        Notify?.Invoke("River carve off.");
    }

    private void RiverClick(int mx, int my)
    {
        if (!PickTerrain(mx, my, out var hit)) return;
        _riverNodes.Add(hit);
        RebuildRiverPreview();
    }

    private static Vector3 CatmullRom(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float t)
    {
        float t2 = t * t, t3 = t2 * t;
        return 0.5f * (2f * p1 + (-p0 + p2) * t
                       + (2f * p0 - 5f * p1 + 4f * p2 - p3) * t2
                       + (-p0 + 3f * p1 - 3f * p2 + p3) * t3);
    }

    private List<Vector3> SampleRiverSpline(float spacing)
    {
        var pts = new List<Vector3>();
        int n = _riverNodes.Count;
        if (n < 2) return pts;
        for (int i = 0; i < n - 1; i++)
        {
            var p0 = _riverNodes[Math.Max(i - 1, 0)];
            var p1 = _riverNodes[i];
            var p2 = _riverNodes[i + 1];
            var p3 = _riverNodes[Math.Min(i + 2, n - 1)];
            float dx = p2.X - p1.X, dz = p2.Z - p1.Z;
            int steps = Math.Max(2, (int)MathF.Ceiling(MathF.Sqrt(dx * dx + dz * dz) / spacing));
            for (int s = i == 0 ? 0 : 1; s <= steps; s++)
                pts.Add(CatmullRom(p0, p1, p2, p3, s / (float)steps));
        }
        return pts;
    }

    private static (float D2, float RefY) NearestOnSpline(List<Vector3> pts, float gx, float gz)
    {
        float best = float.MaxValue, refY = 0f;
        for (int i = 0; i < pts.Count - 1; i++)
        {
            float ax = pts[i].X, az = pts[i].Z;
            float bx = pts[i + 1].X, bz = pts[i + 1].Z;
            float abx = bx - ax, abz = bz - az;
            float len2 = abx * abx + abz * abz;
            float t = len2 > 1e-6f ? Math.Clamp(((gx - ax) * abx + (gz - az) * abz) / len2, 0f, 1f) : 0f;
            float px = ax + abx * t, pz = az + abz * t;
            float dx = gx - px, dz = gz - pz;
            float d2 = dx * dx + dz * dz;
            if (d2 < best) { best = d2; refY = pts[i].Y + (pts[i + 1].Y - pts[i].Y) * t; }
        }
        return (best, refY);
    }

    private void RebuildRiverPreview()
    {
        var verts = new List<float>();
        foreach (var nd in _riverNodes) AppendCross(verts, nd + new Vector3(0f, 0.6f, 0f), 1.6f);

        var pts = SampleRiverSpline(3f);
        float half = _riverBedWidth * 0.5f;
        for (int i = 0; i < pts.Count - 1; i++)
        {
            void Seg(Vector3 a, Vector3 b)
            {
                float ya = HeightAtGL(a.X, a.Z), yb = HeightAtGL(b.X, b.Z);
                verts.Add(a.X); verts.Add(float.IsNaN(ya) ? a.Y + 0.5f : ya + 0.5f); verts.Add(a.Z);
                verts.Add(b.X); verts.Add(float.IsNaN(yb) ? b.Y + 0.5f : yb + 0.5f); verts.Add(b.Z);
            }
            var p = pts[i]; var q = pts[i + 1];
            float dx = q.X - p.X, dz = q.Z - p.Z;
            float len = MathF.Sqrt(dx * dx + dz * dz);
            if (len < 1e-4f) continue;
            var perp = new Vector3(-dz / len * half, 0f, dx / len * half);
            Seg(p, q);
            Seg(p + perp, q + perp);
            Seg(p - perp, q - perp);
        }

        _riverVertCount = verts.Count / 3;
        if (_riverVerts.Length < verts.Count) _riverVerts = new float[verts.Count];
        verts.CopyTo(_riverVerts);
    }

    private void CarveRiver()
    {
        if (_riverNodes.Count < 2) { Notify?.Invoke("River: click at least two waypoints first."); return; }
        var pts = SampleRiverSpline(2f);
        if (pts.Count < 2) return;

        float halfBed = _riverBedWidth * 0.5f;
        float outer = halfBed + _riverBankWidth;
        const float step = AdtFile.ChunkSize / 8f;

        float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
        foreach (var p in pts)
        { minX = MathF.Min(minX, p.X); maxX = MathF.Max(maxX, p.X); minZ = MathF.Min(minZ, p.Z); maxZ = MathF.Max(maxZ, p.Z); }
        minX -= outer; maxX += outer; minZ -= outer; maxZ += outer;

        var rec = new Stroke();
        var affected = new HashSet<AdtFile>();
        _carveSnapshotTarget = rec;

        foreach (var kv in _tileCache)
        {
            var adt = kv.Value;
            if (adt == null) continue;
            (int tx, int ty) = kv.Key;
            float oX = -(32 - tx) * AdtFile.TileSize, oZ = -(32 - ty) * AdtFile.TileSize;
            if (maxX < oX || minX > oX + AdtFile.TileSize || maxZ < oZ || minZ > oZ + AdtFile.TileSize) continue;

            for (int cy = 0; cy < AdtFile.ChunksPerSide; cy++)
            for (int cx = 0; cx < AdtFile.ChunksPerSide; cx++)
            {
                var chunk = adt.Chunks[cy, cx];
                if (chunk == null) continue;
                float cMinX = -chunk.Position.Y, cMinZ = -chunk.Position.X;
                if (maxX < cMinX || minX > cMinX + AdtFile.ChunkSize ||
                    maxZ < cMinZ || minZ > cMinZ + AdtFile.ChunkSize) continue;

                bool touched = false;
                int vi = 0;
                for (int row = 0; row < 9; row++)
                {
                    for (int col = 0; col < 9; col++) { if (CarveVertex(chunk, col, row, vi, pts, halfBed, outer, step)) touched = true; vi++; }
                    if (row < 8)
                        for (int col = 0; col < 8; col++) { if (CarveVertex(chunk, col + .5f, row + .5f, vi, pts, halfBed, outer, step)) touched = true; vi++; }
                }
                if (touched)
                {
                    affected.Add(adt);
                    rec.Tiles.Add(adt);
                }
            }
        }
        foreach (var adt in affected) { MarkEdited(adt); _terrain!.UpdateTileHeights(adt); }

        if (_riverWaterType > 0)
        {
            var waterAdts = new HashSet<AdtFile>();
            foreach (var kv in _tileCache)
            {
                var adt = kv.Value;
                if (adt == null) continue;
                (int tx, int ty) = kv.Key;
                float oX = -(32 - tx) * AdtFile.TileSize, oZ = -(32 - ty) * AdtFile.TileSize;
                if (maxX < oX || minX > oX + AdtFile.TileSize || maxZ < oZ || minZ > oZ + AdtFile.TileSize) continue;

                for (int cy = 0; cy < AdtFile.ChunksPerSide; cy++)
                for (int cx = 0; cx < AdtFile.ChunksPerSide; cx++)
                {
                    var chunk = adt.Chunks[cy, cx];
                    if (chunk == null || chunk.Liquid != null) continue;
                    float cMinX = -chunk.Position.Y, cMinZ = -chunk.Position.X;
                    if (maxX < cMinX || minX > cMinX + AdtFile.ChunkSize ||
                        maxZ < cMinZ || minZ > cMinZ + AdtFile.ChunkSize) continue;

                    var liq = BuildRiverLiquid(chunk, pts, halfBed, step);
                    if (liq == null) continue;
                    if (!rec.Liquid.ContainsKey(chunk)) rec.Liquid[chunk] = chunk.Liquid;
                    chunk.Liquid = liq;
                    rec.Tiles.Add(adt);
                    waterAdts.Add(adt);
                }
            }
            foreach (var adt in waterAdts) { MarkEdited(adt); _terrain!.RebuildWater(adt); }
        }

        _carveSnapshotTarget = null;
        if (rec.Heights.Count > 0 || rec.Liquid.Count > 0) PushUndo(rec);
        _riverNodes.Clear();
        _riverVertCount = 0;
        Notify?.Invoke($"River carved through {rec.Heights.Count} chunk(s){(_riverWaterType > 0 ? $", {rec.Liquid.Count} with liquid" : "")}. Ctrl+Z undoes.");
    }

    private Stroke? _carveSnapshotTarget;

    private bool CarveVertex(Salmiak.Core.Formats.MapChunk ch, float col, float row, int vi,
                             List<Vector3> pts, float halfBed, float outer, float step)
    {
        float gx = -(ch.Position.Y - col * step);
        float gz = -(ch.Position.X - row * step);
        var (d2, refY) = NearestOnSpline(pts, gx, gz);
        if (d2 >= outer * outer) return false;
        float d = MathF.Sqrt(d2);

        float baseY = ch.Position.Z;
        float h = baseY + ch.Heights[vi];
        float target;
        if (d <= halfBed)
        {
            float u = d / halfBed;
            target = refY - _riverDepth * (1f - u * u);
            target += (Fbm(gx * 0.09f, gz * 0.09f) - 0.5f) * _riverDepth * 0.18f;
        }
        else
        {
            float s = Smoothstep(0f, 1f, (d - halfBed) / MathF.Max(outer - halfBed, 0.01f));
            target = refY + (h - refY) * s;
        }
        if (target >= h) return false;

        if (_carveSnapshotTarget != null && !_carveSnapshotTarget.Heights.ContainsKey(ch))
            _carveSnapshotTarget.Heights[ch] = (float[])ch.Heights.Clone();
        ch.Heights[vi] = target - baseY;
        return true;
    }

    private LiquidLayer? BuildRiverLiquid(Salmiak.Core.Formats.MapChunk chunk, List<Vector3> pts,
                                          float halfBed, float step)
    {
        Span<float> levels = stackalloc float[81];
        float lo = float.MaxValue, hi = float.MinValue;
        for (int row = 0; row < 9; row++)
        for (int col = 0; col < 9; col++)
        {
            float gx = -(chunk.Position.Y - col * step);
            float gz = -(chunk.Position.X - row * step);
            var (_, refY) = NearestOnSpline(pts, gx, gz);
            float lvl = refY - _riverDepth + _riverWaterDepth;
            levels[row * 9 + col] = lvl;
            lo = MathF.Min(lo, lvl); hi = MathF.Max(hi, lvl);
        }

        var render = new bool[64];
        bool any = false;
        for (int row = 0; row < 8; row++)
        for (int col = 0; col < 8; col++)
        {
            float gx = -(chunk.Position.Y - (col + 0.5f) * step);
            float gz = -(chunk.Position.X - (row + 0.5f) * step);
            var (d2, refY) = NearestOnSpline(pts, gx, gz);
            if (d2 > halfBed * halfBed) continue;
            float lvl = refY - _riverDepth + _riverWaterDepth;
            float ground = HeightAtGL(gx, gz);
            if (!float.IsNaN(ground) && lvl > ground + 0.05f) { render[row * 8 + col] = true; any = true; }
        }
        if (!any) return null;

        var liq = new LiquidLayer { Type = _riverWaterType, MinHeight = lo, MaxHeight = hi };
        // The client's own depth byte is the surface over the ground in eighths of a yard, so the
        // carved river fills it from the bed it just cut: shallow at the banks, deep in the run.
        // A liquid whose kind carries texture coordinates instead - lava, slime - keeps the grid
        // uv it starts on, since its channel bytes hold the pair rather than a depth.
        const float ChannelUnits = 255f / 8f;
        for (int row = 0; row < 9; row++)
        for (int col = 0; col < 9; col++)
        {
            int i = row * 9 + col;
            liq.Heights[i] = levels[i];
            if (LiquidLayer.KindOf(_riverWaterType) < 2)
            {
                float ground = chunk.Position.Z + chunk.Heights[row * 17 + col];
                liq.Depth[i] = Math.Clamp((levels[i] - ground) / ChannelUnits, 0f, 1f);
            }
        }
        for (int i = 0; i < 64; i++) liq.Render[i] = render[i];
        return liq;
    }
}
