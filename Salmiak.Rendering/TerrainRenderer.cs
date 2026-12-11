using System;
using System.Collections.Generic;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using Salmiak.Core.Formats;

namespace Salmiak.Rendering;

public sealed class TerrainRenderer : IDisposable
{
    private const float ChunkStep = AdtFile.ChunkSize / 8f;
    private const int   Stride    = 8 * sizeof(float);

    private int _shader;
    private bool _ready;

    public int DebugMode { get; set; }

    public int IsolateLayerIndex { get; set; } = -1;

    public bool FlatLight { get; set; }

    private int _uMVP, _uNLayers, _uDebug, _uHasShadow, _uIsolate;
    private int _uTex0, _uTex1, _uTex2, _uTex3;
    private int _uAlpha1, _uAlpha2, _uAlpha3, _uShadow;
    private int _uCamPos, _uFogColor, _uFogRange, _uLightTint, _uFlatLight, _uShadowHi;
    private int _uSunDir, _uAmbient, _uDiffuse, _uFogRate, _uSpec, _uShadowColor, _uShadowOpacity;

    private struct ChunkDraw
    {
        public int  Ebo;
        public int  IndexCount;
        public int  NLayers;
        public int  Cr, Cc;
        public int  Tex0, Tex1, Tex2, Tex3;
        public int  Alpha1, Alpha2, Alpha3;
        public int  Shadow;
        // The layer's texture, kept by name while its pixels are still on their way: the loader
        // thread reads and decodes them away from the frame and the frame uploads them a few at a
        // time, so a fresh tile says which ground it wants before the ground can be drawn.
        public string Path0, Path1, Path2, Path3;
        public ushort Pending;
    }
    private int _fallbackTex;
    private int _blankTex;

    // A tile's textures are fetched through the loader thread rather than inside the frame that
    // built the tile, which is what keeps walking onto new ground from stopping the drawing. A
    // renderer that draws once and immediately - the minimap's own copy of the ground - asks for
    // the old synchronous door instead, where waiting for the pixels is what it wants.
    public bool StageTextures { get; set; } = true;

    // Chunks still waiting for a texture or a blend map: only the count matters to the frame, and
    // it is what drives the pass that hands the waiting things over.
    private int _pendingChunks;

    private int _waterShader, _uWaterMVP, _uWaterCamPos, _uWaterFogColor, _uWaterFogRange, _uWaterHighlight, _uWaterFogRate;
    private int _uWaterAnimTime;
    private int _uWaterSet0, _uWaterSet1, _uWaterSet2, _uWaterSet3;
    private int _uWaterRiverLight, _uWaterRiverDark, _uWaterOceanLight, _uWaterOceanDark;
    private int _uWaterTex0, _uWaterTex1, _uWaterTex2, _uWaterTex3;
    private int _uWaterSunDir, _uWaterSpec;

    // The frames every liquid is animated from, which the archives are the only one who can read:
    // whoever built the renderer hands its loader over, and a renderer that gets nothing still draws
    // its water, only without the frames in it.
    public LiquidTextures? Liquids { get; set; }

    public bool HighlightLiquids { get; set; }

    //Display-only helper for the shadow sidebar: shadowed ground is tinted dark violet in the
    //terrain shader instead of the subtle Blizzard dimming, so the shape of a bake is readable at a
    //glance. It never touches the MCSH data, so exports stay exactly gamelike.
    public bool HighlightShadows { get; set; }
    // A liquid's vertex carries where it is, which of the four frame sets it shades as, how deep it
    // sits over the ground it drowns, and where its own frames read on the surface: the game's own
    // MCLQ vertex, whose four channel bytes hold the depth for lake and sea and the pair of
    // coordinates for lava and slime (MapHeaders.h's mclq_vertex).
    private const int WaterFloats = 7;
    private const int WaterStride = WaterFloats * sizeof(float);

    // The liquids' frames run on real time, which is the game's own animtime: about sixteen of them
    // to the second, and every sea in a map cycles in step because the clock starts when the
    // renderer is built.
    private readonly System.Diagnostics.Stopwatch _liquidClock = System.Diagnostics.Stopwatch.StartNew();

    private sealed class Tile
    {
        public int Vao, Vbo;
        public ChunkDraw[] Draws = [];
        public int WaterVao, WaterVbo, WaterEbo, WaterIndexCount;
        // Which of the four frame sets this tile's water reads as, one bit per kind, so the frame
        // only ever asks the archives for the sets a visible map actually has in it.
        public int WaterKinds;
        public Vector3 BoundsMin, BoundsMax;
        //Which of this tile's chunks are still waiting for something to be uploaded. The frame
        //only looks at these, so a settled map pays nothing for the staging.
        public List<int> Waiting = new();
    }
    private readonly Dictionary<AdtFile, Tile> _tiles = new();

    public int SetVisible(IReadOnlyCollection<AdtFile> adts, TextureCache? tex, int maxBuilds = int.MaxValue)
    {
        if (_shader == 0) { _shader = CreateShader(); CacheUniforms(); }
        _texCache = tex;
        if (_waterShader == 0)
        {
            _waterShader = CreateWaterShader();
            _uWaterMVP = GL.GetUniformLocation(_waterShader, "uMVP");
            _uWaterCamPos = GL.GetUniformLocation(_waterShader, "uCamPos");
            _uWaterFogColor = GL.GetUniformLocation(_waterShader, "uFogColor");
            _uWaterFogRange = GL.GetUniformLocation(_waterShader, "uFogRange");
            _uWaterHighlight = GL.GetUniformLocation(_waterShader, "uHighlight");
            _uWaterFogRate = GL.GetUniformLocation(_waterShader, "uFogRate");
            _uWaterAnimTime = GL.GetUniformLocation(_waterShader, "uAnimTime");
            // One uniform per kind rather than an array of them: the four sets are already named
            // one at a time in the fragment because a sampler cannot be picked by a number only
            // learned at run time, and the pair of frames and motion follows the same shape.
            _uWaterSet0 = GL.GetUniformLocation(_waterShader, "uSet0");
            _uWaterSet1 = GL.GetUniformLocation(_waterShader, "uSet1");
            _uWaterSet2 = GL.GetUniformLocation(_waterShader, "uSet2");
            _uWaterSet3 = GL.GetUniformLocation(_waterShader, "uSet3");
            _uWaterRiverLight = GL.GetUniformLocation(_waterShader, "uRiverLight");
            _uWaterRiverDark = GL.GetUniformLocation(_waterShader, "uRiverDark");
            _uWaterOceanLight = GL.GetUniformLocation(_waterShader, "uOceanLight");
            _uWaterOceanDark = GL.GetUniformLocation(_waterShader, "uOceanDark");
            _uWaterTex0 = GL.GetUniformLocation(_waterShader, "uTex0");
            _uWaterTex1 = GL.GetUniformLocation(_waterShader, "uTex1");
            _uWaterTex2 = GL.GetUniformLocation(_waterShader, "uTex2");
            _uWaterTex3 = GL.GetUniformLocation(_waterShader, "uTex3");
            // Sea and lake are the one thing in the world the client lights besides the ground, and
            // the sheen it hands them is the scene's own sun at the scene's own strength: the water
            // program declares its pair of its own because the ground's locations belong to a
            // different program.
            _uWaterSunDir = GL.GetUniformLocation(_waterShader, "uSunDir");
            _uWaterSpec = GL.GetUniformLocation(_waterShader, "uSpec");
        }

        var wanted = adts as HashSet<AdtFile> ?? new HashSet<AdtFile>(adts);

        var gone = new List<AdtFile>();
        foreach (var key in _tiles.Keys) if (!wanted.Contains(key)) gone.Add(key);
        foreach (var key in gone) { FreeTile(_tiles[key]); _tiles.Remove(key); }

        int built = 0, pending = 0;
        foreach (var adt in adts)
        {
            if (_tiles.ContainsKey(adt)) continue;
            if (built < maxBuilds) { _tiles[adt] = BuildTile(adt, tex, StageTextures); built++; }
            else pending++;
        }

        _ready = true;
        return pending;
    }

    //How many chunks of the ground this view holds are still waiting for a texture, a blend map or
    //a shadow map: the frame that is drawing spends its time on a few of them, in the order the
    //camera reached them, so the ground nearest the player settles first. A texture's pixels have
    //already been read and decoded by the loader thread by the time this runs, so what is left here
    //is the upload itself: the card, not the archive. A chunk that is still waiting is not drawn at
    //all rather than drawn with the wrong ground, which is what a tile arriving looks like anyway.
    public int DrainUploads(int maxTextures, int maxMaps)
    {
        var tex = _texCache;

        //What the liquid loader finished decoding, a whole set at a time. The sets are asked for by
        //the water pass rather than by a chunk waiting for its ground, so they are stacked whether or
        //not anything is still missing: a settled map still has its frames to put on the card.
        Liquids?.TakeUploads(4);

        if (tex == null) return _pendingChunks;

        //What the loader thread finished decoding, a few this frame. This happens whether or not a
        //chunk is waiting for the moment: a model asked for its ground on its own, so the pixels
        //still have to reach the card, and the batches below are waiting for the same ids.
        tex.UploadPending(Math.Max(0, maxTextures));
        if (_pendingChunks == 0) return 0;

        var texBudget = Math.Max(0, maxTextures);
        var mapBudget = Math.Max(0, maxMaps);

        foreach (var e in _tiles)
        {
            var tile = e.Value;
            if (tile.Waiting.Count == 0) continue;
            var adt = e.Key;

            for (int w = tile.Waiting.Count - 1; w >= 0; w--)
            {
                //A draw is a value, not an object: what gets settled below has to be put back into
                //the tile's own array, or the frame reads the same waiting copy again next frame and
                //the chunk is never drawn at all.
                var at = tile.Waiting[w];
                var cd = tile.Draws[at];
                var chunk = adt.Chunks[cd.Cr, cd.Cc];
                int waiting = cd.Pending;
                if (chunk == null)
                {
                    tile.Waiting.RemoveAt(w);
                    _pendingChunks--;
                    continue;
                }

                if ((waiting & 15) != 0)
                {
                    if ((waiting & 1) != 0 && texBudget > 0 && (cd.Tex0 = tex.TryGet(cd.Path0)) != 0) { waiting &= ~1; texBudget--; }
                    if ((waiting & 2) != 0 && texBudget > 0 && (cd.Tex1 = tex.TryGet(cd.Path1)) != 0) { waiting &= ~2; texBudget--; }
                    if ((waiting & 4) != 0 && texBudget > 0 && (cd.Tex2 = tex.TryGet(cd.Path2)) != 0) { waiting &= ~4; texBudget--; }
                    if ((waiting & 8) != 0 && texBudget > 0 && (cd.Tex3 = tex.TryGet(cd.Path3)) != 0) { waiting &= ~8; texBudget--; }
                }
                //The blend maps and the shadow map are the tile's own bytes, so there is nothing to
                //wait for: what costs the frame is making the texture and giving it mipmaps, which is
                //why they get their own budget rather than sharing the ground textures'.
                if ((waiting & 16) != 0 && mapBudget > 0) { cd.Alpha1 = chunk.AlphaMaps[0] is byte[] m0 ? tex.UploadAlpha(m0) : 0; waiting &= ~16; mapBudget--; }
                if ((waiting & 32) != 0 && mapBudget > 0) { cd.Alpha2 = chunk.AlphaMaps[1] is byte[] m1 ? tex.UploadAlpha(m1) : 0; waiting &= ~32; mapBudget--; }
                if ((waiting & 64) != 0 && mapBudget > 0) { cd.Alpha3 = chunk.AlphaMaps[2] is byte[] m2 ? tex.UploadAlpha(m2) : 0; waiting &= ~64; mapBudget--; }
                if ((waiting & 128) != 0 && mapBudget > 0) { cd.Shadow = chunk.ShadowMap is byte[] ms ? tex.UploadAlpha(ms) : 0; waiting &= ~128; mapBudget--; }

                cd.Pending = (ushort)waiting;
                tile.Draws[at] = cd;
                if (waiting == 0)
                {
                    tile.Waiting.RemoveAt(w);
                    _pendingChunks--;
                }
            }
        }
        if (_pendingChunks < 0) _pendingChunks = 0;
        return _pendingChunks;
    }

    //Chunks still waiting for something handed to the GPU, for the loading bar and for the frame's
    //own breakdown: a tile whose ground is all uploaded costs this nothing at all.
    public int ChunksPending => _pendingChunks;

    private TextureCache? _texCache;

    private Tile BuildTile(AdtFile adt, TextureCache? tex, bool stage)
    {
        var verts           = new List<float>();
        var drawList        = new List<ChunkDraw>();
        var chunkIndexLists = new List<List<uint>>();
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        //The chunks that still want something handed to the GPU, by index into this tile's draws.
        var waitingDraws    = new List<int>();

        for (int cy = 0; cy < AdtFile.ChunksPerSide; cy++)
        for (int cx = 0; cx < AdtFile.ChunksPerSide; cx++)
        {
            var chunk = adt.Chunks[cy, cx];
            if (chunk == null) continue;

            int baseVert = verts.Count / 8;
            var chunkIdx = new List<uint>();
            BuildChunk(chunk, verts, chunkIdx);
            chunkIndexLists.Add(chunkIdx);

            for (int v = baseVert; v < verts.Count / 8; v++)
            {
                var p = new Vector3(verts[v * 8], verts[v * 8 + 1], verts[v * 8 + 2]);
                min = Vector3.ComponentMin(min, p);
                max = Vector3.ComponentMax(max, p);
            }

            var cd = new ChunkDraw
            {
                IndexCount = chunkIdx.Count,
                NLayers    = Math.Max(1, chunk.NLayers),
                Cr = cy, Cc = cx,
            };
            cd.Path0 = TexPath(adt, chunk, 0);
            cd.Path1 = TexPath(adt, chunk, 1);
            cd.Path2 = TexPath(adt, chunk, 2);
            cd.Path3 = TexPath(adt, chunk, 3);
            if (tex != null && stage)
            {
                // The texture is only asked for here: its pixels come from the loader thread and
                // the frame uploads them later, so a layer that is still waiting leaves the chunk
                // undrawn rather than stopping the frame.
                ushort waiting = 0;
                if (cd.Path0 != "") { tex.RequestDecode(cd.Path0); cd.Tex0 = tex.TryGet(cd.Path0); if (cd.Tex0 == 0) waiting |= 1; }
                if (cd.Path1 != "") { tex.RequestDecode(cd.Path1); cd.Tex1 = tex.TryGet(cd.Path1); if (cd.Tex1 == 0) waiting |= 2; }
                if (cd.Path2 != "") { tex.RequestDecode(cd.Path2); cd.Tex2 = tex.TryGet(cd.Path2); if (cd.Tex2 == 0) waiting |= 4; }
                if (cd.Path3 != "") { tex.RequestDecode(cd.Path3); cd.Tex3 = tex.TryGet(cd.Path3); if (cd.Tex3 == 0) waiting |= 8; }
                //The blend maps and the shadow map are the tile's own bytes, already in hand, but
                //each is still its own texture to make and to give it mipmaps, so they wait for the
                //frame's budget like everything else that is made per chunk.
                if (chunk.NLayers > 1 && chunk.AlphaMaps[0] != null) waiting |= 16;
                if (chunk.NLayers > 2 && chunk.AlphaMaps[1] != null) waiting |= 32;
                if (chunk.NLayers > 3 && chunk.AlphaMaps[2] != null) waiting |= 64;
                if (chunk.ShadowMap != null) waiting |= 128;
                cd.Pending = waiting;
                if (waiting != 0) waitingDraws.Add(drawList.Count);
            }
            else
            {
                cd.Tex0 = GetTex(tex, adt, chunk, 0);
                if (chunk.NLayers > 1) { cd.Tex1 = GetTex(tex, adt, chunk, 1); cd.Alpha1 = GetAlpha(tex, chunk, 0); }
                if (chunk.NLayers > 2) { cd.Tex2 = GetTex(tex, adt, chunk, 2); cd.Alpha2 = GetAlpha(tex, chunk, 1); }
                if (chunk.NLayers > 3) { cd.Tex3 = GetTex(tex, adt, chunk, 3); cd.Alpha3 = GetAlpha(tex, chunk, 2); }
                if (tex != null && chunk.ShadowMap != null) cd.Shadow = tex.UploadAlpha(chunk.ShadowMap);
            }
            drawList.Add(cd);
        }

        var tile = new Tile { Draws = drawList.ToArray(), Waiting = waitingDraws };
        _pendingChunks += waitingDraws.Count;
        if (min.X > max.X) { min = max = Vector3.Zero; }

        tile.Vao = GL.GenVertexArray();
        GL.BindVertexArray(tile.Vao);
        tile.Vbo = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.ArrayBuffer, tile.Vbo);
        GL.BufferData(BufferTarget.ArrayBuffer, verts.Count * sizeof(float), verts.ToArray(), BufferUsageHint.StaticDraw);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, Stride, 0);
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, Stride, 3 * sizeof(float));
        GL.EnableVertexAttribArray(1);
        GL.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, Stride, 6 * sizeof(float));
        GL.EnableVertexAttribArray(2);
        GL.BindVertexArray(0);

        for (int i = 0; i < tile.Draws.Length; i++)
        {
            var idxList = chunkIndexLists[i];
            int ebo = GL.GenBuffer();
            GL.BindBuffer(BufferTarget.ElementArrayBuffer, ebo);
            GL.BufferData(BufferTarget.ElementArrayBuffer, idxList.Count * sizeof(uint), idxList.ToArray(), BufferUsageHint.StaticDraw);
            tile.Draws[i].Ebo = ebo;
        }

        BuildWater(adt, tile, ref min, ref max);

        tile.BoundsMin = min;
        tile.BoundsMax = max;
        return tile;
    }

    public void RebuildTile(AdtFile adt, TextureCache? tex)
    {
        if (_tiles.TryGetValue(adt, out var old))
        {
            FreeTile(old);
            _tiles[adt] = BuildTile(adt, tex, false);
        }
    }

    public void RebuildWater(AdtFile adt)
    {
        if (!_tiles.TryGetValue(adt, out var tile)) return;
        if (tile.WaterVao != 0)
        {
            GL.DeleteVertexArray(tile.WaterVao); GL.DeleteBuffer(tile.WaterVbo); GL.DeleteBuffer(tile.WaterEbo);
            tile.WaterVao = tile.WaterVbo = tile.WaterEbo = 0; tile.WaterIndexCount = 0;
        }
        var min = tile.BoundsMin; var max = tile.BoundsMax;
        BuildWater(adt, tile, ref min, ref max);
        tile.BoundsMin = min; tile.BoundsMax = max;
    }

    public void UpdateTileHeights(AdtFile adt)
    {
        if (!_tiles.TryGetValue(adt, out var tile) || tile.Vao == 0) return;

        var verts = new List<float>();
        var scratch = new List<uint>();
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);

        for (int cy = 0; cy < AdtFile.ChunksPerSide; cy++)
        for (int cx = 0; cx < AdtFile.ChunksPerSide; cx++)
        {
            var chunk = adt.Chunks[cy, cx];
            if (chunk == null) continue;
            int baseVert = verts.Count / 8;
            scratch.Clear();
            BuildChunk(chunk, verts, scratch);
            for (int v = baseVert; v < verts.Count / 8; v++)
            {
                var p = new Vector3(verts[v * 8], verts[v * 8 + 1], verts[v * 8 + 2]);
                min = Vector3.ComponentMin(min, p);
                max = Vector3.ComponentMax(max, p);
            }
        }

        GL.BindVertexArray(tile.Vao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, tile.Vbo);
        GL.BufferData(BufferTarget.ArrayBuffer, verts.Count * sizeof(float), verts.ToArray(), BufferUsageHint.DynamicDraw);
        GL.BindVertexArray(0);

        if (min.X <= max.X) { tile.BoundsMin = Vector3.ComponentMin(tile.BoundsMin, min); tile.BoundsMax = Vector3.ComponentMax(tile.BoundsMax, max); }
    }

    private void FreeTile(Tile t)
    {
        GL.DeleteVertexArray(t.Vao);
        GL.DeleteBuffer(t.Vbo);
        foreach (var d in t.Draws)
        {
            if (d.Ebo != 0) GL.DeleteBuffer(d.Ebo);
            if (d.Alpha1 != 0) GL.DeleteTexture(d.Alpha1);
            if (d.Alpha2 != 0) GL.DeleteTexture(d.Alpha2);
            if (d.Alpha3 != 0) GL.DeleteTexture(d.Alpha3);
            if (d.Shadow != 0) GL.DeleteTexture(d.Shadow);
        }
        if (t.WaterVao != 0) { GL.DeleteVertexArray(t.WaterVao); GL.DeleteBuffer(t.WaterVbo); GL.DeleteBuffer(t.WaterEbo); }
        //Whatever it was still waiting for goes with it: the view no longer wants that ground, so
        //nothing is left to upload and the count of waiting chunks must not keep the load going.
        if (t.Waiting.Count > 0 && _pendingChunks >= t.Waiting.Count) _pendingChunks -= t.Waiting.Count;
        t.Waiting.Clear();
    }

    public bool TryGetChunkShadow(AdtFile adt, int cr, int cc, out int glId)
    {
        glId = 0;
        if (!_tiles.TryGetValue(adt, out var tile)) return false;
        foreach (var d in tile.Draws)
            if (d.Cr == cr && d.Cc == cc) { glId = d.Shadow; return glId != 0; }
        return false;
    }

    public bool TryGetChunkAlpha(AdtFile adt, int cr, int cc, int mapIdx, out int glId)
    {
        glId = 0;
        if (!_tiles.TryGetValue(adt, out var tile)) return false;
        foreach (var d in tile.Draws)
            if (d.Cr == cr && d.Cc == cc)
            {
                glId = mapIdx switch { 0 => d.Alpha1, 1 => d.Alpha2, 2 => d.Alpha3, _ => 0 };
                return glId != 0;
            }
        return false;
    }

    private static void BuildWater(AdtFile adt, Tile tile, ref Vector3 min, ref Vector3 max)
    {
        var verts   = new List<float>();
        var indices = new List<uint>();

        int kinds = 0;
        for (int cy = 0; cy < AdtFile.ChunksPerSide; cy++)
        for (int cx = 0; cx < AdtFile.ChunksPerSide; cx++)
        {
            var chunk = adt.Chunks[cy, cx];
            var liq = chunk?.Liquid;
            if (chunk == null || liq == null) continue;

            //Which set the surface is shaded as, not which liquid it is: the game's LiquidType table
            //says lake water, sea, lava and slime, and the green lava at 15 shares the ordinary
            //lava's frames and shading. An id the table has no row for draws as lake water, the same
            //fallback the client answers with.
            int kind = Math.Max(0, LiquidLayer.KindOf(liq.Type));
            kinds |= 1 << kind;

            for (int row = 0; row < 8; row++)
            for (int col = 0; col < 8; col++)
            {
                if (!liq.Render[row * 8 + col]) continue;

                uint b = (uint)(verts.Count / WaterFloats);
                EmitWater(verts, chunk, liq, col,     row,     kind);
                EmitWater(verts, chunk, liq, col + 1, row,     kind);
                EmitWater(verts, chunk, liq, col,     row + 1, kind);
                EmitWater(verts, chunk, liq, col + 1, row + 1, kind);
                indices.AddRange([b, b + 2, b + 1, b + 1, b + 2, b + 3]);
            }
        }

        tile.WaterKinds = kinds;
        tile.WaterIndexCount = indices.Count;
        if (tile.WaterIndexCount == 0) return;

        for (int v = 0; v < verts.Count / WaterFloats; v++)
        {
            var p = new Vector3(verts[v * WaterFloats], verts[v * WaterFloats + 1], verts[v * WaterFloats + 2]);
            min = Vector3.ComponentMin(min, p);
            max = Vector3.ComponentMax(max, p);
        }

        tile.WaterVao = GL.GenVertexArray();
        GL.BindVertexArray(tile.WaterVao);
        tile.WaterVbo = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.ArrayBuffer, tile.WaterVbo);
        GL.BufferData(BufferTarget.ArrayBuffer, verts.Count * sizeof(float), verts.ToArray(), BufferUsageHint.StaticDraw);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, WaterStride, 0);
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(1, 1, VertexAttribPointerType.Float, false, WaterStride, 3 * sizeof(float));
        GL.EnableVertexAttribArray(1);
        GL.VertexAttribPointer(2, 1, VertexAttribPointerType.Float, false, WaterStride, 4 * sizeof(float));
        GL.EnableVertexAttribArray(2);
        GL.VertexAttribPointer(3, 2, VertexAttribPointerType.Float, false, WaterStride, 5 * sizeof(float));
        GL.EnableVertexAttribArray(3);
        tile.WaterEbo = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, tile.WaterEbo);
        GL.BufferData(BufferTarget.ElementArrayBuffer, indices.Count * sizeof(uint), indices.ToArray(), BufferUsageHint.StaticDraw);
        GL.BindVertexArray(0);
    }

    //One vertex of the surface: where it is, which set it reads, how deep it sits and where its
    //frames read. A liquid the editor laid down carries the map's own grid uv, a vertex every four
    //units of texture which spans two repeats across a chunk, and that is what the client gives
    //lake and sea, whose files keep no room for a pair of their own; lava and slime carry the pair
    //the MCLQ read them.
    private static void EmitWater(List<float> v, MapChunk ch, LiquidLayer liq, int col, int row, int kind)
    {
        var p = ChunkPos(ch, col, row);
        p.Y = liq.Heights[row * 9 + col];
        int i = row * 9 + col;
        v.Add(p.X); v.Add(p.Y); v.Add(p.Z);
        v.Add((float)kind);
        v.Add(liq.Depth[i]);
        v.Add(liq.UvU[i]); v.Add(liq.UvV[i]);
    }

    public int VisibleTileCount { get; private set; }

    public void Render(Camera camera, float aspect)
    {
        if (!_ready || _tiles.Count == 0) return;

        var mvp = camera.View * camera.Projection(aspect);
        var frustum = new Frustum(mvp);

        var visible = new List<Tile>(_tiles.Count);
        foreach (var t in _tiles.Values)
            if (frustum.IntersectsBox(t.BoundsMin, t.BoundsMax)) visible.Add(t);
        VisibleTileCount = visible.Count;

        GL.UseProgram(_shader);
        GL.UniformMatrix4(_uMVP, false, ref mvp);
        GL.Uniform1(_uDebug, DebugMode);
        GL.Uniform1(_uIsolate, IsolateLayerIndex);
        GL.Uniform1(_uTex0,   0); GL.Uniform1(_uTex1,   1);
        GL.Uniform1(_uTex2,   2); GL.Uniform1(_uTex3,   3);
        GL.Uniform1(_uAlpha1, 4); GL.Uniform1(_uAlpha2, 5); GL.Uniform1(_uAlpha3, 6);
        GL.Uniform1(_uShadow, 7);
        var camPos = camera.Position;
        GL.Uniform3(_uCamPos, ref camPos);
        var fog = SceneEnv.HorizonColor;
        GL.Uniform3(_uFogColor, ref fog);
        GL.Uniform2(_uFogRange, SceneEnv.FogStart, SceneEnv.FogEnd);
        GL.Uniform1(_uFogRate, SceneEnv.FogRate);
        var tint = SceneEnv.LightTint;
        GL.Uniform3(_uLightTint, ref tint);
        var sun = Lighting.SunDir;
        GL.Uniform3(_uSunDir, ref sun);
        var amb = SceneEnv.Ambient;
        GL.Uniform3(_uAmbient, ref amb);
        var dif = SceneEnv.Diffuse;
        GL.Uniform3(_uDiffuse, ref dif);
        GL.Uniform1(_uSpec, SceneEnv.Specular);
        var shadow = SceneEnv.ShadowColor;
        GL.Uniform3(_uShadowColor, ref shadow);
        GL.Uniform1(_uShadowOpacity, SceneEnv.ShadowOpacity);
        GL.Uniform1(_uFlatLight, FlatLight ? 1 : 0);
        GL.Uniform1(_uShadowHi, HighlightShadows ? 1 : 0);
        int fb = Fallback();

        foreach (var tile in visible)
        {
            GL.BindVertexArray(tile.Vao);
            foreach (var cd in tile.Draws)
            {
                //A chunk whose ground has not all arrived is not drawn at all: half a tile's layers
                //missing would read as ground that changes colour as it streams in.
                if (cd.Ebo == 0 || cd.IndexCount == 0 || cd.Pending != 0) continue;
                GL.Uniform1(_uNLayers, cd.NLayers);
                GL.Uniform1(_uHasShadow, cd.Shadow != 0 ? 1 : 0);
                Bind(0, cd.Tex0 != 0 ? cd.Tex0 : fb);
                Bind(1, cd.Tex1 != 0 ? cd.Tex1 : fb);
                Bind(2, cd.Tex2 != 0 ? cd.Tex2 : fb);
                Bind(3, cd.Tex3 != 0 ? cd.Tex3 : fb);
                Bind(4, cd.Alpha1);
                Bind(5, cd.Alpha2);
                Bind(6, cd.Alpha3);
                Bind(7, cd.Shadow);
                GL.BindBuffer(BufferTarget.ElementArrayBuffer, cd.Ebo);
                GL.DrawElements(PrimitiveType.Triangles, cd.IndexCount, DrawElementsType.UnsignedInt, 0);
            }
        }
        GL.BindVertexArray(0);
    }

    // The liquid surface is a pass of its own, run after the ground, the doodads and the models
    // rather than at the tail of the ground's. The order is what makes water cover the world instead
    // of only the ground: the surface is depth tested against whatever was drawn before it and
    // blends over whatever lies behind it, so a post sunk in a river keeps its own colour only down
    // to the line where the liquid plane crosses it, and the drowned half comes through the water's
    // own alpha. Drawn before them, the models and the doodads simply painted over the water at full
    // brightness, which read as objects standing on top of a sea instead of in it. The client keeps
    // this order too: its liquid passes come after the scene's, and they write no depth, which is
    // also why its waterline is where the geometry meets the plane rather than a hard silhouette.
    public void RenderWater(Camera camera, float aspect)
    {
        if (!_ready || _tiles.Count == 0 || DebugMode != 0) return;

        var mvp = camera.View * camera.Projection(aspect);
        var frustum = new Frustum(mvp);
        var visible = new List<Tile>(_tiles.Count);
        foreach (var t in _tiles.Values)
            if (frustum.IntersectsBox(t.BoundsMin, t.BoundsMax)) visible.Add(t);

        // The frame sets the water in this view reads, asked for once per kind the view actually
        // has in it, so a map with no sea in it never pays for reading the sea's thirty frames.
        // A set whose frames are still on their way keeps its blank stack, which is water at
        // only its zone's tint: what the surface will be once its frames land.
        int kinds = 0;
        foreach (var t in visible) kinds |= t.WaterKinds;
        var arrays = new int[4];
        // One set per kind, as the shader reads them: how many frames the loop has, then how far
        // the set slides over the surface. A set that is not in this view or whose frames are
        // still on their way keeps one frame, which is read from the blank stack below.
        var sets = new float[16];
        for (int k = 0; k < 4; k++)
        {
            sets[k * 4] = 1f;
            if ((kinds & (1 << k)) == 0) continue;
            var (array, frames, animU, animV) = Liquids?.Get(k) ?? (0, 1, 0f, 0f);
            arrays[k] = array;
            // Until its frames land there is only the blank layer to read, so the loop has to
            // stay on it: a layer past the stack is not something the card can answer for.
            sets[k * 4] = array != 0 ? frames : 1;
            sets[k * 4 + 1] = animU;
            sets[k * 4 + 2] = animV;
        }

        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        GL.DepthMask(false);
        GL.UseProgram(_waterShader);
        GL.UniformMatrix4(_uWaterMVP, false, ref mvp);
        var camPos = camera.Position;
        GL.Uniform3(_uWaterCamPos, ref camPos);
        var fog = SceneEnv.HorizonColor;
        GL.Uniform3(_uWaterFogColor, ref fog);
        GL.Uniform2(_uWaterFogRange, SceneEnv.FogStart, SceneEnv.FogEnd);
        GL.Uniform1(_uWaterFogRate, SceneEnv.FogRate);
        GL.Uniform1(_uWaterHighlight, HighlightLiquids ? 1 : 0);
        GL.Uniform1(_uWaterAnimTime, (float)_liquidClock.ElapsedMilliseconds);
        // The scene's own sun and sheen strength, the same pair the ground's pass is handed: a
        // sea lit by the zone is lit by the zone the hills are, only at the water's wider
        // shininess, which the shader keeps.
        var sun = Lighting.SunDir;
        GL.Uniform3(_uWaterSunDir, ref sun);
        GL.Uniform1(_uWaterSpec, SceneEnv.Specular);
        //The four sets are separate uniforms, so their locations are the driver's own and only
        //the names say which is which: adding one to the first is not how they were laid out.
        var setLoc = new[] { _uWaterSet0, _uWaterSet1, _uWaterSet2, _uWaterSet3 };
        for (var k = 0; k < 4; k++)
            GL.Uniform4(setLoc[k], sets[k * 4], sets[k * 4 + 1], sets[k * 4 + 2], sets[k * 4 + 3]);
        GL.Uniform4(_uWaterRiverLight, SceneEnv.WaterLightColor.X, SceneEnv.WaterLightColor.Y,
            SceneEnv.WaterLightColor.Z, SceneEnv.WaterLightColor.W);
        GL.Uniform4(_uWaterRiverDark, SceneEnv.WaterDarkColor.X, SceneEnv.WaterDarkColor.Y,
            SceneEnv.WaterDarkColor.Z, SceneEnv.WaterDarkColor.W);
        GL.Uniform4(_uWaterOceanLight, SceneEnv.OceanLightColor.X, SceneEnv.OceanLightColor.Y,
            SceneEnv.OceanLightColor.Z, SceneEnv.OceanLightColor.W);
        GL.Uniform4(_uWaterOceanDark, SceneEnv.OceanDarkColor.X, SceneEnv.OceanDarkColor.Y,
            SceneEnv.OceanDarkColor.Z, SceneEnv.OceanDarkColor.W);
        // The sets sit above the units the ground's own pass holds textures on, so the water keeps
        // its stacks for as long as it lives and not only until the next tile rebinds a low unit.
        // A set with no frames yet reads the blank stack rather than nothing at all: a sampler has
        // to have a texture, and black is the one texel that leaves water at exactly the zone's own
        // colour, which is what the surface will be once its frames land.
        const int WaterUnit = 8;
        var blank = Blank();
        var texLoc = new[] { _uWaterTex0, _uWaterTex1, _uWaterTex2, _uWaterTex3 };
        for (var k = 0; k < 4; k++)
        {
            BindArray(WaterUnit + k, arrays[k] != 0 ? arrays[k] : blank);
            GL.Uniform1(texLoc[k], WaterUnit + k);
        }

        foreach (var tile in visible)
        {
            if (tile.WaterIndexCount == 0) continue;
            GL.BindVertexArray(tile.WaterVao);
            GL.BindBuffer(BufferTarget.ElementArrayBuffer, tile.WaterEbo);
            GL.DrawElements(PrimitiveType.Triangles, tile.WaterIndexCount, DrawElementsType.UnsignedInt, 0);
        }
        GL.BindVertexArray(0);
        GL.DepthMask(true);
        GL.Disable(EnableCap.Blend);
    }

    private static void Bind(int unit, int texId)
    {
        GL.ActiveTexture(TextureUnit.Texture0 + unit);
        GL.BindTexture(TextureTarget.Texture2D, texId);
    }

    // A liquid's frames bind as a stack, which is a different binding from the one the ground's units
    // sit on: a sampler2DArray takes its texture from the array binding, and a texture bound to the
    // flat one would leave it reading nothing at all.
    private static void BindArray(int unit, int texId)
    {
        GL.ActiveTexture(TextureUnit.Texture0 + unit);
        GL.BindTexture(TextureTarget.Texture2DArray, texId);
    }

    private static void BuildChunk(MapChunk chunk, List<float> verts, List<uint> indices)
    {
        uint baseIdx = (uint)(verts.Count / 8);

        var pos = new Vector3[145];
        int vi = 0;
        for (int row = 0; row < 9; row++)
        {
            for (int col = 0; col < 9; col++)
                pos[vi++] = ChunkPos(chunk, col, row);
            if (row < 8)
                for (int col = 0; col < 8; col++)
                    pos[vi++] = ChunkPos(chunk, col+.5f, row+.5f);
        }
        for (int i = 0; i < 145; i++)
            pos[i].Y += chunk.Heights[i];

        var nrm = new Vector3[145];
        for (int row = 0; row < 8; row++)
        for (int col = 0; col < 8; col++)
        {
            int tl=row*17+col, tr=tl+1, bl=(row+1)*17+col, br=bl+1, c=row*17+9+col;
            Acc(nrm,pos,tl,c,tr); Acc(nrm,pos,tr,c,br);
            Acc(nrm,pos,br,c,bl); Acc(nrm,pos,bl,c,tl);
        }
        for (int i=0;i<145;i++) { float l=nrm[i].Length; nrm[i]=l>1e-4f?nrm[i]/l:Vector3.UnitY; }

        vi = 0;
        for (int row = 0; row < 9; row++)
        {
            for (int col = 0; col < 9; col++) Emit(verts, pos[vi], nrm[vi], col/8f, row/8f, ref vi);
            if (row < 8)
                for (int col = 0; col < 8; col++) Emit(verts, pos[vi], nrm[vi], (col+.5f)/8f, (row+.5f)/8f, ref vi);
        }

        for (int row = 0; row < 8; row++)
        for (int col = 0; col < 8; col++)
        {
            uint tl=baseIdx+(uint)(row*17+col),   tr=tl+1,
                 bl=baseIdx+(uint)((row+1)*17+col), br=bl+1,
                 c =baseIdx+(uint)(row*17+9+col);

            int hRow=row/2, hCol=col/2;
            if ((chunk.Holes&(1<<(hRow*4+hCol)))!=0) continue;

            indices.AddRange([tl,c,tr, tr,c,br, br,c,bl, bl,c,tl]);
        }
    }

    private static Vector3 ChunkPos(MapChunk ch, float col, float row) =>
        new(-(ch.Position.Y - col * ChunkStep), ch.Position.Z, -(ch.Position.X - row * ChunkStep));

    private static void Emit(List<float> v, Vector3 p, Vector3 n, float u, float t, ref int vi)
    { v.Add(p.X);v.Add(p.Y);v.Add(p.Z); v.Add(n.X);v.Add(n.Y);v.Add(n.Z); v.Add(u);v.Add(t); vi++; }

    private static void Acc(Vector3[] n, Vector3[] p, int a, int b, int c)
    { var x=Vector3.Cross(p[b]-p[a],p[c]-p[a]); n[a]+=x;n[b]+=x;n[c]+=x; }

    private static void WeldBorders(List<float> verts, uint?[,] grid)
    {
        for (int cy = 0; cy < AdtFile.ChunksPerSide; cy++)
        for (int cx = 0; cx < AdtFile.ChunksPerSide - 1; cx++)
        {
            if (!grid[cy, cx].HasValue || !grid[cy, cx + 1].HasValue) continue;
            int baseA = (int)grid[cy, cx]!.Value;
            int baseB = (int)grid[cy, cx + 1]!.Value;
            for (int r = 0; r <= 8; r++)
                Equalize(verts, baseA + r * 17 + 8, baseB + r * 17);
        }

        for (int cy = 0; cy < AdtFile.ChunksPerSide - 1; cy++)
        for (int cx = 0; cx < AdtFile.ChunksPerSide; cx++)
        {
            if (!grid[cy, cx].HasValue || !grid[cy + 1, cx].HasValue) continue;
            int baseA = (int)grid[cy, cx]!.Value;
            int baseB = (int)grid[cy + 1, cx]!.Value;
            for (int c = 0; c <= 8; c++)
                Equalize(verts, baseA + c, baseB + 8 * 17 + c);
        }
    }

    private static void Equalize(List<float> v, int idxA, int idxB)
    {
        float avgY = (v[idxA * 8 + 1] + v[idxB * 8 + 1]) * 0.5f;
        v[idxA * 8 + 1] = avgY;
        v[idxB * 8 + 1] = avgY;

        float nx = (v[idxA * 8 + 3] + v[idxB * 8 + 3]) * 0.5f;
        float ny = (v[idxA * 8 + 4] + v[idxB * 8 + 4]) * 0.5f;
        float nz = (v[idxA * 8 + 5] + v[idxB * 8 + 5]) * 0.5f;
        float len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
        if (len > 1e-4f) { nx /= len; ny /= len; nz /= len; }
        v[idxA * 8 + 3] = nx; v[idxA * 8 + 4] = ny; v[idxA * 8 + 5] = nz;
        v[idxB * 8 + 3] = nx; v[idxB * 8 + 4] = ny; v[idxB * 8 + 5] = nz;
    }

    //Which ground a layer of a chunk wants, by name: "" when there is none. Kept apart from asking
    //for it because the staged path wants the name to remember until the pixels arrive.
    private static string TexPath(AdtFile adt, MapChunk chunk, int layer)
    {
        if (layer >= chunk.NLayers) return "";
        uint idx = chunk.Layers[layer].TextureIndex;
        if (idx >= (uint)adt.Textures.Count) return "";
        return adt.Textures[(int)idx];
    }

    private static int GetTex(TextureCache? tex, AdtFile adt, MapChunk chunk, int layer)
    {
        if (tex == null) return 0;
        var path = TexPath(adt, chunk, layer);
        return path == "" ? 0 : tex.Get(path);
    }

    private static int GetAlpha(TextureCache? tex, MapChunk chunk, int mapIdx)
    {
        if (tex == null) return 0;
        var data = chunk.AlphaMaps[mapIdx];
        return data != null ? tex.UploadAlpha(data) : 0;
    }

    private int Fallback()
    {
        if (_fallbackTex != 0) return _fallbackTex;
        byte[] d = [120, 90, 60, 255];
        _fallbackTex = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, _fallbackTex);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba, 1, 1, 0,
            PixelFormat.Rgba, PixelType.UnsignedByte, d);
        return _fallbackTex;
    }

    // A stack of one black layer, for a set a view wants but has nothing to hand yet: the sampler
    // still has to read a texture, and black is the texel that adds nothing to the zone's own water,
    // so a liquid whose frames are still on their way shows as the water it will be anyway.
    private int Blank()
    {
        if (_blankTex != 0) return _blankTex;
        byte[] d = [0, 0, 0, 255];
        _blankTex = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2DArray, _blankTex);
        GL.TexImage3D(TextureTarget.Texture2DArray, 0, PixelInternalFormat.Rgba, 1, 1, 1, 0,
            PixelFormat.Rgba, PixelType.UnsignedByte, d);
        // It has only one layer and one texel, so it asks the card to stay on the level it has and
        // to keep going past its edge the way a real set does, rather than let a lod invent one.
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMaxLevel, 0);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapS,
            (int)TextureWrapMode.Repeat);
        GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapT,
            (int)TextureWrapMode.Repeat);
        return _blankTex;
    }

    private void CacheUniforms()
    {
        _uMVP    = GL.GetUniformLocation(_shader, "uMVP");
        _uNLayers= GL.GetUniformLocation(_shader, "uNLayers");
        _uDebug  = GL.GetUniformLocation(_shader, "uDebug");
        _uIsolate= GL.GetUniformLocation(_shader, "uIsolate");
        _uTex0   = GL.GetUniformLocation(_shader, "uTex0");
        _uTex1   = GL.GetUniformLocation(_shader, "uTex1");
        _uTex2   = GL.GetUniformLocation(_shader, "uTex2");
        _uTex3   = GL.GetUniformLocation(_shader, "uTex3");
        _uAlpha1 = GL.GetUniformLocation(_shader, "uAlpha1");
        _uAlpha2 = GL.GetUniformLocation(_shader, "uAlpha2");
        _uAlpha3 = GL.GetUniformLocation(_shader, "uAlpha3");
        _uShadow = GL.GetUniformLocation(_shader, "uShadow");
        _uHasShadow = GL.GetUniformLocation(_shader, "uHasShadow");
        _uCamPos = GL.GetUniformLocation(_shader, "uCamPos");
        _uFogColor = GL.GetUniformLocation(_shader, "uFogColor");
        _uFogRange = GL.GetUniformLocation(_shader, "uFogRange");
        _uFogRate = GL.GetUniformLocation(_shader, "uFogRate");
        _uLightTint = GL.GetUniformLocation(_shader, "uLightTint");
        _uFlatLight = GL.GetUniformLocation(_shader, "uFlatLight");
        _uShadowHi = GL.GetUniformLocation(_shader, "uShadowHi");
        _uSunDir = GL.GetUniformLocation(_shader, "uSunDir");
        _uAmbient = GL.GetUniformLocation(_shader, "uAmbient");
        _uDiffuse = GL.GetUniformLocation(_shader, "uDiffuse");
        _uSpec = GL.GetUniformLocation(_shader, "uSpec");
        _uShadowColor = GL.GetUniformLocation(_shader, "uShadowColor");
        _uShadowOpacity = GL.GetUniformLocation(_shader, "uShadowOpacity");
    }

    private static int CreateShader()
    {
        const string vert = """
            #version 330 core
            layout(location=0) in vec3 aPos;
            layout(location=1) in vec3 aNorm;
            layout(location=2) in vec2 aUV;
            uniform mat4 uMVP;
            out vec3 vNorm;
            out vec2 vUV;
            out vec3 vWorld;
            void main() { vNorm=aNorm; vUV=aUV; vWorld=aPos; gl_Position=uMVP*vec4(aPos,1.0); }
            """;

        const string frag = """
            #version 330 core
            in vec3 vNorm;
            in vec2 vUV;
            in vec3 vWorld;
            uniform sampler2D uTex0, uTex1, uTex2, uTex3;
            uniform sampler2D uAlpha1, uAlpha2, uAlpha3;
            uniform sampler2D uShadow;
            uniform int uNLayers;
            uniform int uDebug;
            uniform int uIsolate;
            uniform int uHasShadow;
            uniform vec3 uCamPos;
            uniform vec3 uFogColor;
            uniform vec2 uFogRange;
            uniform float uFogRate;
            uniform vec3 uLightTint;
            uniform int uFlatLight;
            uniform int uShadowHi;
            uniform vec3 uSunDir;
            uniform vec3 uAmbient;
            uniform vec3 uDiffuse;
            uniform float uSpec;
            uniform vec3 uShadowColor;
            uniform float uShadowOpacity;
            out vec4 FragColor;
            void main() {
                vec2 dUV = vUV * 8.0;
                vec2 aUV = (vUV * 63.0 + 0.5) / 64.0;
                //Shadow texels are whole cells of the chunk, so the chunk's own 0..1 uv reads the
                //grid straight: texel k sits at (k+0.5)/64, which is the middle of cell k. The 63
                //division belongs to the layer alpha maps, whose last row and column are duplicated
                //on load, not to MCSH shadows.
                vec2 sUV = vUV;

                if (uDebug == 1) { float a = texture(uAlpha1, aUV).r; FragColor = vec4(a, a, a, 1.0); return; }
                if (uDebug == 2) { FragColor = vec4(texture(uTex0, dUV).rgb, 1.0); return; }
                if (uDebug == 3) { FragColor = vec4(vUV, 0.0, 1.0); return; }
                if (uDebug == 4) {
                    //The light on its own, so a layer's shading can be read without its texture: the
                    //zone's ambient between a ground tone and a sky tone, plus what the sun adds.
                    float ndl = clamp(dot(normalize(vNorm), uSunDir), 0.0, 1.0);
                    vec3 light = mix(uAmbient * 0.699999988, uAmbient * 1.10000002, 0.5 + (0.5 * ndl));
                    FragColor = vec4(light + uDiffuse * ndl, 1.0); return;
                }

                vec3 col;
                //The texture's own alpha rides the sheen below, so the blend keeps it beside the
                //colour rather than dropping it.
                float texA = 1.0;
                if (uIsolate >= 0) {
                    float cov = 1.0;
                    if (uIsolate == 0) col = texture(uTex0, dUV).rgb;
                    else if (uIsolate == 1 && uNLayers > 1) { col = texture(uTex1,dUV).rgb; cov = texture(uAlpha1,aUV).r; }
                    else if (uIsolate == 2 && uNLayers > 2) { col = texture(uTex2,dUV).rgb; cov = texture(uAlpha2,aUV).r; }
                    else if (uIsolate == 3 && uNLayers > 3) { col = texture(uTex3,dUV).rgb; cov = texture(uAlpha3,aUV).r; }
                    else col = vec3(0.04);
                    col *= mix(0.12, 1.0, cov);
                    texA = cov;
                } else {
                    vec4 t0 = texture(uTex0, dUV);
                    col = t0.rgb; texA = t0.a;
                    if (uNLayers > 1) { float a=texture(uAlpha1,aUV).r; vec4 t=texture(uTex1,dUV); col=mix(col, t.rgb, a); texA=mix(texA, t.a, a); }
                    if (uNLayers > 2) { float a=texture(uAlpha2,aUV).r; vec4 t=texture(uTex2,dUV); col=mix(col, t.rgb, a); texA=mix(texA, t.a, a); }
                    if (uNLayers > 3) { float a=texture(uAlpha3,aUV).r; vec4 t=texture(uTex3,dUV); col=mix(col, t.rgb, a); texA=mix(texA, t.a, a); }
                }
                if (uFlatLight == 1) {
                    //The flat pass the minimap draws keeps the scene's own sun, only without the
                    //zone's colours, so its tiles still read against the shaded world.
                    float nd = max(dot(normalize(vNorm), uSunDir), 0.0);
                    FragColor = vec4(col * (0.80 + 0.20 * nd), 1.0);
                    return;
                }

                //The client's shading, kept as it is: the zone's ambient is mixed between a ground
                //tone and a sky tone by how much of the sun the surface turns to, the zone's diffuse
                //adds over that, and a sheen sits where the surface reflects the camera back. The
                //lit result is clamped before it is fogged, as the client leaves it.
                vec3 N = normalize(vNorm);
                float nDotL = clamp(dot(N, uSunDir), 0.0, 1.0);
                vec3 currColor = mix(uAmbient * 0.699999988, uAmbient * 1.10000002, 0.5 + (0.5 * nDotL));
                vec3 lDiffuse = uDiffuse * nDotL;
                vec3 reflection = normalize(N - uSunDir);
                float sheen = max(dot(reflection, normalize(uCamPos - vWorld)), 0.0);
                //The sheen is the client's own specular terrain pass rather than Noggit's stand-in for
                //it: the client hands it a white light at the layer's alpha, at a shininess of 20
                //rather than the 8 Noggit settled on, and at a strength of its own, which the editor
                //keeps at a half so a sun-facing hillside keeps its colour instead of clipping to
                //white. The sheen stays where the surface really mirrors the eye, so it still only
                //shows on the band of ground that leans at the sun the same way the eye does.
                vec3 spc = vec3(texA * pow(sheen, 20.0) * uSpec);
                vec3 lit = clamp(col * (currColor + lDiffuse + spc), 0.0, 1.0);

                //A shadow blends the ground toward the zone's shadow colour by the band's own byte,
                //which is what the client's second pass does and why a shadow in game keeps the
                //texture in it: its shadow map is the MCSH bits blown up to whole texels of zero or
                //full (ExpandShadowBitsToTexels, 0x7B7930, over s_shadowTexel = {0x0000, 0xFFFF}), so
                //a covered cell says how much of the pass lands, and the pass's alpha is the shadow
                //band's byte on top of that. Noggit's own terrain multiplies by one minus its map,
                //which reads right over the soft gradient its bake leaves but goes to black inside a
                //stock shadow, where a 1-bit cell reaches one and leaves nothing behind to keep.
                float shTex = (uHasShadow == 1) ? texture(uShadow, sUV).r : 0.0;
                lit = mix(lit, uShadowColor, shTex * uShadowOpacity);
                lit *= uLightTint;
                //Highlight is a display aid for the shadow sidebar, and nothing else: the Blizzard
                //dimming above is what the client does and it is hard to read on grass or dark rock,
                //so on the highlight toggle shadowed ground also takes a dark violet wash that keeps
                //the terrain texture visible through it. Only texels carrying shadow are touched, and
                //mixing by the sampled value keeps the edges of a bake as soft as the shadow itself.
                if (uShadowHi == 1) lit = mix(lit, lit * 0.22 + vec3(0.28, 0.02, 0.44), shTex);

                //The game's fog is curved over the zone's own band instead of being a straight ramp,
                //so ground stays clear until it nears the far end. The span is guarded because a
                //renderer that wants no fog asks for a band that is as good as closed.
                float dist = length(vWorld - uCamPos);
                float span = max(uFogRange.y - uFogRange.x, 0.001);
                float f1 = dist * (-(1.0 / span)) + uFogRange.y / span;
                float fog = 1.0 - min(pow(max(f1, 0.0), uFogRate), 1.0);
                FragColor = vec4(mix(lit, uFogColor, fog), 1.0);
            }
            """;

        int vs=Compile(ShaderType.VertexShader,vert), fs=Compile(ShaderType.FragmentShader,frag);
        int p=GL.CreateProgram();
        GL.AttachShader(p,vs); GL.AttachShader(p,fs); GL.LinkProgram(p);
        GL.DetachShader(p,vs); GL.DetachShader(p,fs);
        GL.DeleteShader(vs); GL.DeleteShader(fs);
        return p;
    }

    private static int Compile(ShaderType t, string src)
    {
        int id=GL.CreateShader(t); GL.ShaderSource(id,src); GL.CompileShader(id);
        GL.GetShader(id,ShaderParameter.CompileStatus,out int ok);
        if(ok==0) throw new Exception(GL.GetShaderInfoLog(id));
        return id;
    }

    private static int CreateWaterShader()
    {
        // A liquid is not one texture but a whole set of frames, and the vertex says which set it
        // reads by the kind it is shaded as. The set's own motion and its frame count come from the
        // LiquidType table, and the frame is the one the game's own animtime lands on, about
        // sixteen to the second (noggit's liquid_vert.glsl). The uv is what the surface reads at:
        // lake and sea keep the map's own grid and get their motion from the frames alone, while
        // lava and slime slide their frames across the surface, one full repeat over 2.88 seconds.
        const string vert = """
            #version 330 core
            layout(location=0) in vec3 aPos;
            layout(location=1) in float aKind;
            layout(location=2) in float aDepth;
            layout(location=3) in vec2 aUv;
            uniform mat4 uMVP;
            uniform vec3 uCamPos;
            uniform float uAnimTime;
            uniform vec4 uSet0;
            uniform vec4 uSet1;
            uniform vec4 uSet2;
            uniform vec4 uSet3;
            flat out int vKind;
            flat out int vFrame;
            out float vDepth;
            out vec2 vUv;
            out float vDist;
            out vec3 vWorld;
            void main() {
                gl_Position = uMVP * vec4(aPos, 1.0);
                vDist = length(aPos - uCamPos);
                //The sheen needs the place the eye looks from, per fragment rather than per corner:
                //a liquid's surface is drawn from corners only four units apart, and a gloss measured
                //at the corners and stretched between them lands its edge in the wrong place once the
                //sea runs to the horizon.
                vWorld = aPos;
                vDepth = aDepth;
                int k = int(aKind + 0.5);
                vKind = k;
                vec4 s;
                if (k == 0) s = uSet0;
                else if (k == 1) s = uSet1;
                else if (k == 2) s = uSet2;
                else s = uSet3;
                int n = int(s.x + 0.5);
                vFrame = n > 1 ? int(ceil(uAnimTime / 60.0)) % n : 0;
                // Lake and sea read the map's own grid and get their motion from the frames alone,
                // which is the AnimationX and AnimationY the game carries for them; lava and slime
                // slide a whole repeat across the surface every 2.88 seconds of the game's time.
                if (k == 2 || k == 3) vUv = aUv + s.yz * (uAnimTime / 2880.0);
                else vUv = aUv * s.y;
            }
            """;

        // The card has no way to pick a sampler with a number it only learns at run time, so the
        // four sets are named one at a time, the way noggit's own liquid_frag.glsl does it.
        const string frag = """
            #version 330 core
            flat in int vKind;
            flat in int vFrame;
            in float vDepth;
            in vec2 vUv;
            in float vDist;
            in vec3 vWorld;
            uniform vec3 uCamPos;
            uniform vec3 uFogColor;
            uniform vec2 uFogRange;
            uniform float uFogRate;
            uniform int uHighlight;
            uniform vec3 uSunDir;
            uniform float uSpec;
            uniform vec4 uRiverLight;
            uniform vec4 uRiverDark;
            uniform vec4 uOceanLight;
            uniform vec4 uOceanDark;
            uniform sampler2DArray uTex0;
            uniform sampler2DArray uTex1;
            uniform sampler2DArray uTex2;
            uniform sampler2DArray uTex3;
            out vec4 FragColor;
            void main() {
                vec4 texel;
                if (vKind == 0) texel = texture(uTex0, vec3(vUv, vFrame));
                else if (vKind == 1) texel = texture(uTex1, vec3(vUv, vFrame));
                else if (vKind == 2) texel = texture(uTex2, vec3(vUv, vFrame));
                else texel = texture(uTex3, vec3(vUv, vFrame));

                vec4 col;
                if (vKind == 2 || vKind == 3) {
                    // Lava and slime are their frames alone, their own alpha and all: they carry no
                    // depth to be mixed by, so nothing of the zone's colours is added to them, and
                    // the client's magma pass turns the lighting off outright, so they take no sheen
                    // either.
                    col = texel;
                } else {
                    // Lake and sea are the frames added over the zone's own water, which is mixed
                    // between the light and the dark of the pair by how deep the surface sits, and
                    // the alpha of that mix is what says how much of the bottom shows through.
                    vec4 tint = mix(vKind == 1 ? uOceanLight : uRiverLight,
                                    vKind == 1 ? uOceanDark : uRiverDark, vDepth);
                    col = vec4(clamp(texel + tint, 0.0, 1.0).rgb, tint.a);

                    // Sea and lake are the only liquids the client lights, and it hands them a sheen
                    // of their own: their pass sets the specular material white at a shininess of 6.0
                    // (0x685080, 0x68508a) against the 20 its ground settles on, so the gloss spreads
                    // far wider than a hillside's and reads as the game's own path of glare over the
                    // water. It rides on the water's own colour rather than over it, the way the
                    // ground's does, so a sunlit sea keeps its hue instead of clipping to white.
                    // The liquid's corners all carry one normal, straight up, because the client's
                    // vertex fill writes a constant (0, 0, 1) and nothing in the surface's shape
                    // changes it: so the gloss is not the waves' own form, it sits where the eye
                    // mirrors the sun off a flat plane, and it moves with the camera.
                    vec3 N = vec3(0.0, 1.0, 0.0);
                    vec3 reflection = normalize(N - uSunDir);
                    float sheen = max(dot(reflection, normalize(uCamPos - vWorld)), 0.0);
                    col.rgb = clamp(col.rgb * (1.0 + pow(sheen, 6.0) * uSpec), 0.0, 1.0);
                }

                if (uHighlight == 1) {
                    col = mix(col, vec4(0.4, 0.9, 1.0, col.a), 0.35);
                    col.a = min(col.a + 0.2, 1.0);
                }

                float span = max(uFogRange.y - uFogRange.x, 0.001);
                float f1 = vDist * (-(1.0 / span)) + uFogRange.y / span;
                float fog = 1.0 - min(pow(max(f1, 0.0), uFogRate), 1.0);
                FragColor = vec4(mix(col.rgb, uFogColor, fog), col.a);
            }
            """;

        int vs=Compile(ShaderType.VertexShader,vert), fs=Compile(ShaderType.FragmentShader,frag);
        int p=GL.CreateProgram();
        GL.AttachShader(p,vs); GL.AttachShader(p,fs); GL.LinkProgram(p);
        GL.DetachShader(p,vs); GL.DetachShader(p,fs);
        GL.DeleteShader(vs); GL.DeleteShader(fs);
        return p;
    }

    public void Dispose()
    {
        foreach (var t in _tiles.Values) FreeTile(t);
        _tiles.Clear();
        if (_fallbackTex != 0) GL.DeleteTexture(_fallbackTex);
        if (_blankTex != 0) GL.DeleteTexture(_blankTex);
        _fallbackTex = _blankTex = 0;
        if (_shader != 0) GL.DeleteProgram(_shader);
        if (_waterShader != 0) GL.DeleteProgram(_waterShader);
        _shader = 0; _waterShader = 0;
        _ready = false;
    }
}
