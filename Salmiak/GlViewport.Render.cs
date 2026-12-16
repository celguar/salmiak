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
    private bool _wireframe;

    // The hour of day the scene is lit with. The sun's direction comes from it alone, and the
    // zone's colour bands key their frames on the same clock, so one number moves both.
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public float DayHour { get; set; } = 12f;

    // The zone's own light bands, read once from the client's DBCs and kept for as long as the
    // window holds the same MPQ: they are asked for at the camera every frame, but parsed once.
    private Salmiak.Core.Formats.ZoneLighting? _zoneLight;
    private bool _zoneLightTried;

    // The map's own id, resolved from the Map.dbc directory column once per map name: the client
    // keys its light list on that number, and so does the light below. -2 means never resolved.
    private int _mapIdCached = -2;
    private string? _mapIdCachedFor;

    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private long _lastMs;

    public event Action<Vector3>? CameraUpdated;
    public event Action<string>? DebugModeChanged;

    private static readonly string[] DebugModeNames =
    {
        "Normal", "Alpha layer 1", "Diffuse only (no blend)", "UV coords", "Lighting only",
    };

    private int _fpsCount;
    private long _fpsWindowStart;
    private float _fps, _frameMsAvg;
    private double _frameMsAccum;

    private int _tickNo;

    //Where a frame's time went, so a stall can be pointed at a phase rather than guessed at. A
    //walking camera that stops for a second reads as one number today; with the phases kept apart it
    //says whether the frame was asking for work, handing it to the card or drawing at all. The
    //figures walked to the status line and to the log are averages over the same second the fps come
    //from, and the waiting counts say how much was still settling when the frame looked.
    private double _accOtherMs, _accStreamMs, _accUploadMs, _accDrawMs;
    private int _accFrames;
    private int _accWaitChunks, _accWaitBatches, _accWaitModels, _accWaitTiles;
    private int _accWaitPixels, _accWaitAsked;
    private string _phaseText = "";
    private bool _reportPhaseView;
    //Reads the frame's phases apart: it answers "what came since the last asking", which is why it is
    //asked at each door of the frame and nothing else asks from it. It is born with the first frame,
    //so the first answer is a real one and not the time the window had been open.
    private System.Diagnostics.Stopwatch? _phaseClock;

    //One asking of that clock, already in milliseconds. Nothing else in the window asks from it, so
    //each answer is the cost of the code that ran between two doors and the whole frame is counted
    //exactly once.
    private double PhaseMark()
    {
        var clock = _phaseClock ??= new System.Diagnostics.Stopwatch();
        return clock.ElapsedTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    }

    private void OnRenderTick(TimeSpan _)
    {
        RenderTarget.Screen = Framebuffer;
        _glDc = wglGetCurrentDC();
        _glRc = wglGetCurrentContext();
        if (!_glReady)
        {
            _glReady = true;
            var hz = SceneEnv.HorizonColor;
            GL.ClearColor(hz.X, hz.Y, hz.Z, 1f);
            GL.Enable(EnableCap.DepthTest);
            _sky = new SkyRenderer();
            // The archives may already be in hand when the first frame runs; if they are, the sky
            // reads its stars and discs from them right away.
            if (_mpq != null && _texCache != null) _sky.Attach(_mpq, _texCache);
            _brush = new BrushOverlay();
            _text = new TextOverlay();
            _gizmo = new GizmoRenderer();
        }
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        _dpiX = dpi.DpiScaleX; _dpiY = dpi.DpiScaleY;
        if (_pendingStream is { } ps) { _pendingStream = null; StreamMap(ps.Wdt, ps.Name); }
        if (_pendingWmoScene is { } pw) { _pendingWmoScene = null; LoadGlobalWmo(pw.Wdt, pw.Name); }
        PollMouse();
        //Shadow bake: walk the pending ray job a slice per rendered frame, which keeps the window
        //drawing (and the sidebar progress bar moving) while thousands of texels are being tested.
        StepBakeFrame();

        _tickNo++;
        if (ModalOpen)
        {
            if ((_tickNo & 7) != 0) return;
        }
        else
        {
            bool interactive = _cursorInside || _lmb || _rmb || _flightDrawing;
            if (!interactive && (_tickNo & 3) != 0) return;
        }

        long t0 = _sw.ElapsedTicks;
        RenderFrame();
        _frameMsAccum += (_sw.ElapsedTicks - t0) * 1000.0 / Stopwatch.Frequency;
        _fpsCount++;
        long nowMs = _sw.ElapsedMilliseconds;
        if (nowMs - _fpsWindowStart >= 1000)
        {
            _fps = _fpsCount * 1000f / (nowMs - _fpsWindowStart);
            _frameMsAvg = (float)(_frameMsAccum / Math.Max(1, _fpsCount));
            _fpsCount = 0; _frameMsAccum = 0;
            _fpsWindowStart = nowMs;

            //The phase the frame time went into, once a second, and only when something was
            //settling: an idle window that is only drawing has nothing to say about it, and the log
            //would otherwise fill itself every second of every visit.
            SetPhaseText();
            if (_reportPhaseView) Notify?.Invoke($"Frame work: {_phaseText}");
            _accOtherMs = _accStreamMs = _accUploadMs = _accDrawMs = 0d;
            _accWaitChunks = _accWaitBatches = _accWaitModels = _accWaitTiles = 0;
            _accWaitPixels = _accWaitAsked = 0;
            _accFrames = 0;
            // Only report if enabled, and sync the view setting with the internal state
            _reportPhaseView = false;
        }
    }

    // The light the whole scene is drawn with, settled before anything is drawn so the sky, the
    // ground and the models all read the same hour and the same zone. The hour alone turns into the
    // sun's direction, and the colours and fog come from the client's light bands sampled where the
    // camera stands, which is what the client does at the player and Noggit does at the cursor:
    // walking into another light zone changes the colours without touching a single setting.
    private void UpdateWorldLight()
    {
        Lighting.SetDayHour(DayHour);

        // The bands never move while the window holds the same MPQ, so they are read once and
        // kept; only the frame the hour asks for changes from here on.
        if (_zoneLightTried)
        {
            if (_zoneLight == null)
            {
                Lighting.ApplyDefault();
                return;
            }
        }
        else if (_mpq != null)
        {
            _zoneLightTried = true;
            var mpq = _mpq;
            try { _zoneLight = Salmiak.Core.Formats.ZoneLighting.Load(p => mpq.OpenFile(p)); }
            catch { _zoneLight = null; }
            if (_zoneLight == null)
            {
                Lighting.ApplyDefault();
                return;
            }
        }
        if (_zoneLight == null)
        {
            Lighting.ApplyDefault();
            return;
        }

        // The two continents carry the light bands under their own names, and every other map
        // under its own id in the same table: a dungeon or a custom map reads the rows the client
        // would gather for that map, and only a map the table knows nothing about - a park the
        // editor invented - keeps the plain midday light instead.
        var cam = _camera.Position;
        int continent = ContinentOf(_mapName);
        var sky = continent >= 0
            ? _zoneLight.SampleAt(continent, cam.X, cam.Z, Lighting.DayKey)
            : KnownMapIdOf(_mapName) is int mapId
                ? _zoneLight.SampleForMap(mapId, cam.X, cam.Z, Lighting.DayKey)
                : null;
        if (sky == null) Lighting.ApplyDefault();
        else Lighting.ApplyZone(sky.Value);
    }

    // The map's own id from the Map.dbc directory column - the same name the editor loads the map
    // by - or -1 when the table knows no such map. Resolved once per name and kept, because the
    // light below asks for it every frame.
    private int KnownMapIdOf(string? map)
    {
        if (string.IsNullOrEmpty(map)) return -1;
        if (_mapIdCachedFor == map) return _mapIdCached;
        _mapIdCachedFor = map;
        _mapIdCached = -1;
        if (_mpq == null) return -1;
        try
        {
            using var s = _mpq.OpenFile(@"DBFilesClient\Map.dbc");
            var dbc = Salmiak.Core.Formats.DbcFile.Read(s);
            for (int i = 0; i < dbc.RecordCount; i++)
            {
                uint dirOfs = dbc.GetU(i, 1);
                if (dirOfs == 0 || dirOfs >= dbc.StringBlock.Length) continue;
                int end = (int)dirOfs;
                while (end < dbc.StringBlock.Length && dbc.StringBlock[end] != 0) end++;
                string dir = System.Text.Encoding.UTF8.GetString(dbc.StringBlock, (int)dirOfs, end - (int)dirOfs);
                if (string.Equals(dir, map, StringComparison.OrdinalIgnoreCase))
                {
                    _mapIdCached = (int)dbc.GetU(i, 0);
                    return _mapIdCached;
                }
            }
        }
        catch { /* the table is unreadable: the map stays unregistered and the light stays plain */ }
        return _mapIdCached;
    }

    private void RenderFrame()
    {
        if (!IsHandleCreated) return;
        GL.Viewport(0, 0, Width, Height);

        long now = _sw.ElapsedMilliseconds;
        float dt = (now - _lastMs) / 1000f;
        _lastMs = now;

        bool active = IsAppActive();
        if (active) ProcessKeyboardInput(dt);
        if (active && (EditMode || TextureMode) && !DoodadMode && !WmoMode && !_blendMode && !GenerateMode &&
            !_areaMode && !_hmPlacing && !BakeChunksMode && _lmb) EditStep(dt);

        var other = PhaseMark();

        UpdateStreaming();
        StepWmoColdLoad();

        var stream = PhaseMark();
        //Ground and models that are still coming in are handed over a few per rendered frame, in the
        //order the camera reached them. By the time a texture gets here its bytes have already been
        //read and decoded away from the frame, so the only cost left is the upload itself: what used
        //to stop the frame was the archive and the decoding sitting on this side of the door.
        _chunksLeft = _terrain != null ? _terrain.DrainUploads(TextureUploadBudget, MapUploadBudget) : 0;
        _batchesLeft = _wmos != null ? _wmos.FillPendingBatches() : 0;

        if (_doodads != null && _doodads.DrainReady() > 0) RefreshPlacements();
        DrainMinimap();

        var upload = PhaseMark();

        // The clear colour is the horizon band of the light the scene is drawn with, so the sky
        // meets the ground without a seam where the dome's rim ends; it is read again every frame
        // because the hour and the zone under the camera both move it.
        var hz = SceneEnv.HorizonColor;
        GL.ClearColor(hz.X, hz.Y, hz.Z, 1f);
        GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

        //Cold load: the world is not whole yet, so the client's loading screen stands in for the
        //scene rather than half a continent being drawn over a stutter. The frame that finds the
        //work done still draws the filled bar, and the one after it hands the window over to the
        //scene, so the bar is always seen full once instead of jumping out of existence.
        if (_loadScreen != null && _loadScreen.IsActive)
        {
            _loadScreen.Render(Width, Height);
            DrawOverlay();
            if (!_coldLoad) _loadScreen.Disable();
            CameraUpdated?.Invoke(_camera.Position);
            PhaseFrame(other, stream, upload);
            return;
        }

        float aspect = Width > 0 && Height > 0 ? (float)Width / Height : 1f;
        if (_doodads != null) { _doodads.Highlight = DoodadMode; _doodads.AnimateDoodads = DoodadAnimation; }
        if (_wmos != null) { _wmos.Highlight = WmoMode; _wmos.HighlightLiquids = LiquidMode; }
        if (_terrain != null) { _terrain.HighlightLiquids = LiquidMode; _terrain.HighlightShadows = ShadowHighlight; }

        //The scene's light follows the hour of day and the zone the camera stands in, which is how
        //the client and Noggit keep it: one sun whose direction only the hour sets, colours and fog
        //read from the Light.dbc bands at the place looked at. Asking per frame is what makes the
        //colours change as the camera walks from one light zone into the next.
        UpdateWorldLight();

        _sky?.Render(_camera, aspect);
        if (_terrain != null) _terrain.IsolateLayerIndex = (TextureMode && IsolateLayer) ? PaintLayer : -1;
        _terrain?.Render(_camera, aspect);
        _doodads?.Render(_camera, aspect);
        _wmos?.Render(_camera, aspect);
        // The liquid surface comes after everything the world is made of, the way the client keeps
        // it: the water is tested against the depth the ground, the doodads and the models already
        // wrote and blends over whatever is behind it, so a doodad or a wall that stands in a river
        // keeps its own colour only down to where the liquid plane crosses it and the drowned half
        // comes through the water's alpha. Drawn at the tail of the ground's pass instead, the
        // objects painted over it at full brightness and read as sitting on top of the sea.
        _terrain?.RenderWater(_camera, aspect);

        if (FlightMode && _brush != null)
        {
            float netAlpha = _flightDrawing ? 0.1f : _selectedPath != null ? 0.25f : 1f;
            if (_flightVertCount >= 2)
                _brush.RenderColored(_camera, aspect, _flightVerts, _flightVertCount, PrimitiveType.Lines, 0.2f, 0.9f, 1f, netAlpha);
            if (_selPathVertCount >= 2)
                _brush.RenderColored(_camera, aspect, _selPathVerts, _selPathVertCount, PrimitiveType.Lines, 1f, 0.85f, 0.1f);
            if (_wpVertCount >= 2)
                _brush.RenderColored(_camera, aspect, _wpVerts, _wpVertCount, PrimitiveType.Lines, 0.5f, 1f, 0.5f);
            if (_stopVertCount >= 2)
                _brush.RenderColored(_camera, aspect, _stopVerts, _stopVertCount, PrimitiveType.Lines, 1f, 0.55f, 0.1f);
            if (_selNodeVertCount >= 2)
                _brush.RenderColored(_camera, aspect, _selNodeVerts, _selNodeVertCount, PrimitiveType.Lines, 1f, 0.2f, 0.9f);
        }

        if (RiverMode && _brush != null && _riverVertCount >= 2)
            _brush.RenderColored(_camera, aspect, _riverVerts, _riverVertCount, PrimitiveType.Lines, 0.25f, 0.85f, 1f);

        if (NpcMode && _brush != null)
        {
            if (_patrolVertCount >= 2)
                _brush.RenderColored(_camera, aspect, _patrolVerts, _patrolVertCount, PrimitiveType.Lines, 1f, 0.6f, 0.15f);
            if (_patrolSelVertCount >= 2)
                _brush.RenderColored(_camera, aspect, _patrolSelVerts, _patrolSelVertCount, PrimitiveType.Lines, 1f, 0.2f, 0.9f);
        }

        if (LiquidMode && _brush != null) DrawLiquidOverlay(aspect);

        if (WmoMode && !string.IsNullOrEmpty(_placeWmo) && _wmos != null &&
            PickPlacement(_mouseX, _mouseY, out var wmoHit))
        {
            _wmos.RenderPreview(_camera, aspect, BuildWmoDef(wmoHit));
        }
        else if (DoodadMode && !string.IsNullOrEmpty(_placeDoodad) && _doodads != null &&
            PickPlacement(_mouseX, _mouseY, out var ghostHit))
        {
            _doodads.RenderPreview(_camera, aspect, BuildPlacementDef(ghostHit));
        }
        else if ((EditMode || TextureMode) && !DoodadMode && !WmoMode && !_blendMode && !GenerateMode && !_areaMode && !_hmPlacing && !RiverMode && _brush != null && !CursorOverMinimap() && PickTerrain(_mouseX, _mouseY, out var brushHit))
        {
            int ringN = BuildBrushRing(brushHit);
            if (TextureMode)
                _brush.RenderColored(_camera, aspect, _ring, ringN, PrimitiveType.LineLoop, 0.85f, 0.45f, 1f);
            else
                _brush.Render(_camera, aspect, _ring, ringN);
        }

        if (GenerateMode && _brush != null && PickTerrain(_mouseX, _mouseY, out var genHit) &&
            TryGetChunkAt(genHit, out _, out var hoverChunk, out _, out _, out _, out _))
        {
            _brush.Render(_camera, aspect, _outline, BuildChunkOutline(hoverChunk));
        }

        if (_areaMode && _brush != null)
        {
            if (_zoneOverlayStamp != _tileCache.Count) RebuildZoneOverlay();
            foreach (var (v, n, r, g, b) in _zoneBatches)
                if (n >= 2) _brush.RenderColored(_camera, aspect, v, n, PrimitiveType.Lines, r, g, b, 0.8f);

            if (_zoneRectAnchor is { } za)
            {
                const float cs2 = AdtFile.ChunkSize, half = 32f * AdtFile.TileSize;
                int c0 = Math.Min(za.Col, _zoneRectCur.Col), c1 = Math.Max(za.Col, _zoneRectCur.Col) + 1;
                int r0 = Math.Min(za.Row, _zoneRectCur.Row), r1 = Math.Max(za.Row, _zoneRectCur.Row) + 1;
                var rect = new float[]
                {
                    c0 * cs2 - half, 0, r0 * cs2 - half,  c1 * cs2 - half, 0, r0 * cs2 - half,
                    c1 * cs2 - half, 0, r1 * cs2 - half,  c0 * cs2 - half, 0, r1 * cs2 - half,
                };
                for (int i = 0; i < 4; i++)
                {
                    float hY = HeightAtGL(rect[i * 3], rect[i * 3 + 2]);
                    rect[i * 3 + 1] = (float.IsNaN(hY) ? _camera.Position.Y - 50f : hY) + 1f;
                }
                _brush.RenderColored(_camera, aspect, rect, 4, PrimitiveType.LineLoop, 1f, 1f, 1f);
            }
            else if (PickTerrain(_mouseX, _mouseY, out var areaHit) &&
                     TryGetChunkAt(areaHit, out _, out var areaHover, out _, out _, out _, out _))
            {
                _brush.Render(_camera, aspect, _outline, BuildChunkOutline(areaHover));
            }
        }

        if (BakeChunksMode && _brush != null) RenderBakeOverlay(aspect);

        if (_hmPlacing && _hmCornerA != null && _brush != null &&
            PickTerrain(_mouseX, _mouseY, out var hmCur))
        {
            int n = BuildRectOutline(_hmCornerA.Value, hmCur);
            if (n >= 2) _brush.RenderColored(_camera, aspect, _rectOutline, n, PrimitiveType.LineLoop, 0.25f, 1f, 0.5f);
        }

        if (_blendMode && _brush != null)
        {
            if (_compatVerts > 0)
                _brush.RenderColored(_camera, aspect, _compatBuf, _compatVerts,
                    OpenTK.Graphics.OpenGL4.PrimitiveType.Lines, 0.3f, 1f, 0.45f);
            foreach (var sel in _blendSel)
            {
                var ch = sel.Adt.Chunks[sel.CRow, sel.CCol];
                if (ch != null) _brush.Render(_camera, aspect, _outline, BuildChunkOutline(ch));
            }
        }

        bool armed = (DoodadMode && !string.IsNullOrEmpty(_placeDoodad)) || (WmoMode && !string.IsNullOrEmpty(_placeWmo));
        if (!armed && (DoodadMode || WmoMode) && _gizmo != null && _sel != null &&
            TryGetSelTransform(out var gc, out var gr, out var gIsWmo))
        {
            _gizmo.Render(_camera, aspect, gc, gr, _gizmoAxis, !gIsWmo);
        }

        if (_screenshotPending) { _screenshotPending = false; CaptureScreenshot(); }

        DrawOverlay();

        PhaseFrame(other, stream, upload);
        CameraUpdated?.Invoke(_camera.Position);
    }

    //One frame's time, split at the four doors it passes: the window and its input, asking the loaders
    //for work, handing whatever is waiting to the card, and drawing. The clock this reads only ever
    //answers "what came since the last time you asked", so asking at each door is what keeps them
    //apart. The very first answer reaches back to the clock's birth rather than to a previous frame,
    //so that one sample is left out.
    private void PhaseFrame(double other, double stream, double upload)
    {
        var draw = PhaseMark();
        _accOtherMs += other;
        _accStreamMs += stream;
        _accUploadMs += upload;
        _accDrawMs += draw;

        var models = _doodads?.ModelsQueued ?? 0;
        var tiles = MissingTiles(CameraTile());
        //The loader thread's own backlog: how many textures it has still to read and how many it has
        //already decoded but the frames have not put on the card yet. A walking camera that stops
        //while this is large is waiting for the archive, not for the card, and the numbers say so.
        var pixels = _texCache?.PixelsQueued ?? 0;
        var asked = _texCache?.DecodesQueued ?? 0;
        _accWaitChunks = Math.Max(_accWaitChunks, _chunksLeft);
        _accWaitBatches = Math.Max(_accWaitBatches, _batchesLeft);
        _accWaitModels = Math.Max(_accWaitModels, models);
        _accWaitTiles = Math.Max(_accWaitTiles, tiles);
        _accWaitPixels = Math.Max(_accWaitPixels, pixels);
        _accWaitAsked = Math.Max(_accWaitAsked, asked);
        //if (_chunksLeft > 0 || _batchesLeft > 0 || models > 0 || tiles > 0 || pixels > 0 || asked > 0) _reportPhaseView = true;
        _accFrames++;
    }

    //The breakdown, averaged over the same second the fps are counted over: what a frame spent at
    //each door, and the worst number of things still settling inside that second.
    private void SetPhaseText()
    {
        if (_reportPhaseView)
        {
            if (_accFrames == 0) { _phaseText = ""; return; }
            double n = _accFrames;
            _phaseText =
                $"other {_accOtherMs / n:F1} · stream {_accStreamMs / n:F1} · upload {_accUploadMs / n:F1} · draw {_accDrawMs / n:F1} ms" +
                $" · waiting {_accWaitChunks} chunks, {_accWaitBatches} batches, {_accWaitModels} models, {_accWaitTiles} tiles" +
                $" · loader {_accWaitPixels} decoded, {_accWaitAsked} asked";
        }
    }
}
