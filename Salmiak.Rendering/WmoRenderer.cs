using System;
using System.Collections.Generic;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using Salmiak.Core.Formats;
using Salmiak.Core.IO;

namespace Salmiak.Rendering;

public sealed class WmoRenderer : IDisposable
{
    private const float MapHalf = 32f * AdtFile.TileSize;

    private readonly MpqManager _mpq;
    private TextureCache? _tex;
    private int _shader, _uMVP, _uModel, _uTex, _uHasVColor, _uAlphaTest, _uCamPos, _uFogColor, _uFogRange, _uAlpha, _uHighlight, _uLightTint;
    // The world's own light: where the sun is, what the zone says its ambient and diffuse are, and
    // how far the fog reaches. Plus the model's own light, which lights the groups the sun does not.
    private int _uSunDir, _uAmbient, _uDiffuse, _uFogRate, _uModelAmbient, _uExteriorLit;

    private int _idShader, _uIdMVP, _uIdTex, _uIdColor;
    private int _fbo, _fboColor, _fboDepth, _fboW, _fboH;
    private int _thumbFbo, _thumbColor, _thumbDepth, _thumbSize;

    public bool Highlight { get; set; }

    private sealed class GpuGroup
    {
        public int Vao, Vbo, Ebo;
        public bool HasVColor;
        // The world's sun lights this group, instead of the model's own light.
        public bool ExteriorLit;
        public (int Start, int Count, int TexId, bool AlphaTest)[] Batches = [];
        // The group's own liquid grid, drawn by the shared water program: which of the four frame
        // sets it reads, and the card's copy of its quads. LiquidKind is -1 when the group has no
        // liquid to draw.
        public int LiquidKind = -1;
        public int LiquidVao, LiquidVbo, LiquidEbo;
        public int LiquidIndexCount;
    }
    private sealed class GpuWmo
    {
        public List<GpuGroup> Groups = new();
        public WmoFile.Root Root = null!;
        public Vector3 Center;
        public float Radius;
        public Vector3 BoundsMin, BoundsMax;
    }

    private readonly Dictionary<string, GpuWmo?> _models = new(StringComparer.OrdinalIgnoreCase);

    private struct Instance { public GpuWmo Wmo; public Matrix4 Transform; public AdtFile? Adt; public int Index; }
    private readonly List<Instance> _instances = new();
    private readonly Dictionary<(AdtFile, int), int> _instanceIndex = new();

    public bool UpdateInstance(AdtFile adt, int index, Matrix4 transform)
    {
        if (!_instanceIndex.TryGetValue((adt, index), out int k) || k >= _instances.Count) return false;
        var inst = _instances[k];
        inst.Transform = transform;
        _instances[k] = inst;
        return true;
    }

    public bool Enabled { get; set; } = true;

    public float RenderDistance { get; set; } = 900f;

    public DoodadRenderer? DoodadSink { get; set; }

    // The group's own liquid is drawn by the same water program the ground's water uses, and from
    // the same frame sets: a renderer is handed the loader the way the ground's renderer is, and
    // one with nothing handed still draws its models, only without their water in them.
    private WaterShader? _water;
    public LiquidTextures? Liquids { get; set; }
    // Whether the liquid tool is up, which is the mark the ground's liquid carries while it is: a
    // model's moat reads as liquid too rather than as plain geometry.
    public bool HighlightLiquids { get; set; }

    // The floats a liquid vertex carries to the water program - position, kind, depth and a uv pair
    // - the same seven the ground's water is built in, so one program draws both.
    private const int WaterFloats = 7;

    //A model's ground is asked for rather than read: the loader thread opens and decodes it away
    //from the frame, the frame uploads it a few per frame, and a batch whose ground is still coming
    //is drawn in the fallback colour and settled later without uploading its geometry again. What
    //still had to be paid inside the frame was reading the root and its groups and their triangles.
    //A drawing that wants its models whole in one go - a thumbnail, a preview - asks for the old
    //synchronous door instead.
    public bool StageTextures { get; set; } = true;

    //Batches whose ground has not arrived yet, by group and slot: the geometry is on the card
    //already, so settling one costs filling in a number.
    private readonly List<(GpuGroup, int, string)> _pendingBatches = new();

    public WmoRenderer(MpqManager mpq) => _mpq = mpq;

    public bool TryGetModelAabb(string path, out Vector3 min, out Vector3 max)
    {
        var w = GetWmo(path);
        if (w == null) { min = max = default; return false; }
        min = w.BoundsMin; max = w.BoundsMax;
        return true;
    }

    public bool TryGetRadius(string path, out float radius)
    {
        var w = GetWmo(path);
        if (w == null) { radius = 0f; return false; }
        radius = w.Radius;
        return true;
    }

    //The load is budgeted the way terrain meshing is: only maxNew WMO roots are opened and
    //uploaded in one call, and whatever is still waiting is handed back, so a whole map's
    //buildings come in a few roots per rendered frame instead of in one frozen breath.
    //Cached roots are free on every later call, which is what lets the view be reloaded
    //frame after frame until nothing is left waiting.
    public int Load(IEnumerable<AdtFile> adts, TextureCache tex, int maxNew = int.MaxValue)
    {
        _tex = tex;
        if (_shader == 0) CreateShader();
        _instances.Clear();
        _instanceIndex.Clear();

        int fresh = 0, pending = 0;
        foreach (var adt in adts)
        for (int i = 0; i < adt.Wmos.Count; i++)
        {
            var w = adt.Wmos[i];
            if (string.IsNullOrEmpty(w.ModelPath)) continue;
            if (!_models.ContainsKey(w.ModelPath))
            {
                if (fresh >= maxNew) { pending++; continue; }
                fresh++;
            }
            var wmo = GetWmo(w.ModelPath);
            if (wmo == null) continue;
            var transform = BuildTransform(w);
            _instanceIndex[(adt, i)] = _instances.Count;
            _instances.Add(new Instance { Wmo = wmo, Transform = transform, Adt = adt, Index = i });
            EmitInteriorDoodads(wmo.Root, w.DoodadSet, transform);
        }
        return pending;
    }

    //Fills in the ground of the batches that were drawn before it arrived: their geometry is already
    //on the card, so settling one costs an id rather than another upload. Run every frame, after the
    //textures the cache finished decoding have been handed over.
    public int FillPendingBatches()
    {
        if (_tex == null) return _pendingBatches.Count;
        for (int i = _pendingBatches.Count - 1; i >= 0; i--)
        {
            var (g, k, path) = _pendingBatches[i];
            int id = _tex.TryGet(path);
            if (id == 0) continue;
            var (start, count, _, alphaTest) = g.Batches[k];
            g.Batches[k] = (start, count, id, alphaTest);
            _pendingBatches.RemoveAt(i);
        }
        return _pendingBatches.Count;
    }

    //Models' batches still standing in the fallback colour, for the loading bar and for the frame's
    //breakdown: nothing pays for this once the ground is whole.
    public int BatchesQueued => _pendingBatches.Count;

    //One model's batches, filled where the frame stands rather than a few frames later. A thumbnail
    //and a preview are seen the moment they are asked for, so a model still in the stand-in colour
    //there would read as a broken pick; a walking camera, which is where the stall used to be, never
    //asks for this. Only the textures that are still missing pay, and only for the model looked at.
    private void FillBatchesOf(GpuWmo w)
    {
        if (_tex == null) return;
        for (int i = _pendingBatches.Count - 1; i >= 0; i--)
        {
            var (g, k, path) = _pendingBatches[i];
            if (!w.Groups.Contains(g)) continue;
            var (start, count, _, alphaTest) = g.Batches[k];
            g.Batches[k] = (start, count, _tex.Get(path), alphaTest);
            _pendingBatches.RemoveAt(i);
        }
    }

    private void EmitInteriorDoodads(WmoFile.Root root, int doodadSet, Matrix4 wmoTransform)
    {
        if (DoodadSink == null || root.Doodads.Count == 0 || root.DoodadSets.Count == 0) return;

        void Emit(int start, int count)
        {
            for (int i = start; i < start + count && i < root.Doodads.Count; i++)
            {
                var dd = root.Doodads[i];
                if (string.IsNullOrEmpty(dd.Path)) continue;
                var local = Matrix4.CreateScale(dd.Scale)
                          * Matrix4.CreateFromQuaternion(new Quaternion(dd.Rotation.X, dd.Rotation.Y, dd.Rotation.Z, dd.Rotation.W))
                          * Matrix4.CreateTranslation(dd.Position.X, dd.Position.Y, dd.Position.Z);
                DoodadSink.AddExternal(dd.Path, local * wmoTransform);
            }
        }

        Emit(root.DoodadSets[0].Start, root.DoodadSets[0].Count);
        if (doodadSet > 0 && doodadSet < root.DoodadSets.Count)
            Emit(root.DoodadSets[doodadSet].Start, root.DoodadSets[doodadSet].Count);
    }

    public static Matrix4 BuildTransform(WmoDef w)
    {
        var axisFix = new Matrix4(
            1, 0,  0, 0,
            0, 0, -1, 0,
            0, 1,  0, 0,
            0, 0,  0, 1);
        
        var rot = Matrix4.CreateRotationX(MathHelper.DegreesToRadians(w.Rotation.Z))
                * Matrix4.CreateRotationZ(MathHelper.DegreesToRadians(-w.Rotation.X))
                * Matrix4.CreateRotationY(MathHelper.DegreesToRadians(w.Rotation.Y - 90f));
        var translate = Matrix4.CreateTranslation(w.Position.X - MapHalf, w.Position.Y, w.Position.Z - MapHalf);
        return axisFix * rot * translate;
    }

    public void Invalidate(string rootPath)
    {
        if (!_models.TryGetValue(rootPath, out var m)) return;
        if (m != null)
            foreach (var g in m.Groups)
            { GL.DeleteVertexArray(g.Vao); GL.DeleteBuffer(g.Vbo); GL.DeleteBuffer(g.Ebo);
              if (g.LiquidVao != 0) { GL.DeleteVertexArray(g.LiquidVao); GL.DeleteBuffer(g.LiquidVbo); GL.DeleteBuffer(g.LiquidEbo); } }
        _models.Remove(rootPath);
        //The CPU copy the rays read belongs to the same model, so it goes with it: keeping the
        //geometry of an object that was taken out of the world would leave a bake able to cast its
        //shadow again.
        if (_cpuGroups.TryGetValue(rootPath, out var cpu))
        {
            _cpuGroups.Remove(rootPath);
            _cpuFloats -= cpu.Floats;
            if (_cpuFloats < 0) _cpuFloats = 0;
        }
    }

    private GpuWmo? GetWmo(string rootPath)
    {
        if (_models.TryGetValue(rootPath, out var cached)) return cached;

        GpuWmo? wmo = null;
        var cpuGroups = new List<WmoFile.Group>();
        try
        {
            WmoFile.Root root;
            using (var rs = _mpq.OpenFile(rootPath))
                root = WmoFile.ParseRoot(rs);

            var built = new GpuWmo { Root = root };
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            string baseName = rootPath.Substring(0, rootPath.Length - 4);
            for (int g = 0; g < root.GroupCount; g++)
            {
                string groupPath = $"{baseName}_{g:000}.wmo";
                if (!_mpq.FileExists(groupPath)) continue;
                using var gs = _mpq.OpenFile(groupPath);
                var grp = WmoFile.ParseGroup(gs, root);
                if (grp == null) continue;
                cpuGroups.Add(grp);
                int n = grp.Vertices.Length / WmoFile.GroupVertexStride;
                for (int v = 0; v < n; v++)
                {
                    int o = v * WmoFile.GroupVertexStride;
                    var p = new Vector3(grp.Vertices[o], grp.Vertices[o + 1], grp.Vertices[o + 2]);
                    min = Vector3.ComponentMin(min, p);
                    max = Vector3.ComponentMax(max, p);
                }
                var gpu = Upload(grp);
                UploadLiquid(grp, gpu, ref min, ref max);
                built.Groups.Add(gpu);
            }
            if (built.Groups.Count > 0)
            {
                if (min.X > max.X) { min = max = Vector3.Zero; }
                built.Center = (min + max) * 0.5f;
                built.Radius = (max - min).Length * 0.5f;
                built.BoundsMin = min;
                built.BoundsMax = max;
                wmo = built;
            }
        }
        catch { wmo = null; }

        _models[rootPath] = wmo;
        //The group files were just read and decompressed here for the upload: hand their triangles
        //to the CPU side as well, which is what the shadow baker reuses instead of parsing every
        //one of them again. A root that could not be read keeps an empty entry, so neither the
        //renderer nor a later bake tries it again.
        if (wmo == null) cpuGroups.Clear();
        HoldCpu(rootPath, cpuGroups);
        return wmo;
    }

    //CPU-side group triangles for the shadow baker (parsed without touching GL). A root that was
    //already drawn gets these straight out of GetWmo: the group files behind a whole city of
    //buildings - Ironforge, Orgrimmar - were decompressed and parsed once for the upload already,
    //and parsing them a second time for the rays is what made a bake near such a neighbourhood
    //spend tens of seconds getting ready. The copies stay between bakes, so re-baking a stretch
    //costs no parse at all, and the cache is bounded: past its budget everything held is dropped
    //and whatever a later bake wants is read again.
    private sealed class CpuWmo
    {
        public List<WmoFile.Group> Groups = new();
        public long Floats;
    }
    private readonly Dictionary<string, CpuWmo> _cpuGroups = new(StringComparer.OrdinalIgnoreCase);
    private long _cpuFloats;
    //Vertex and index floats held for the rays, about 100 MB.
    private const long CpuFloatBudget = 24L << 20;
    //Decoded BLP pixels shared with the upload, about 48 MB.
    private readonly Dictionary<string, (byte[] Rgba, int W, int H)> _cpuTex = new(StringComparer.OrdinalIgnoreCase);
    private long _cpuTexBytes;
    private const long CpuTexBudget = 48L << 20;

    private void HoldCpu(string rootPath, List<WmoFile.Group> groups)
    {
        long floats = 0;
        foreach (var g in groups) floats += g.Vertices.Length + (long)g.Indices.Length;
        if (_cpuFloats + floats > CpuFloatBudget) { _cpuGroups.Clear(); _cpuFloats = 0; }
        if (_cpuGroups.TryGetValue(rootPath, out var old)) _cpuFloats -= old.Floats;
        _cpuGroups[rootPath] = new CpuWmo { Groups = groups, Floats = floats };
        _cpuFloats += floats;
    }

    public List<WmoFile.Group> GetCpuGroups(string rootPath)
    {
        if (rootPath == null || rootPath.Length == 0) return [];
        if (_cpuGroups.TryGetValue(rootPath, out var hit)) return hit.Groups;
        var found = new List<WmoFile.Group>();
        try
        {
            WmoFile.Root root;
            using (var rs = _mpq.OpenFile(rootPath))
                root = WmoFile.ParseRoot(rs);
            string baseName = rootPath.Substring(0, rootPath.Length - 4);
            for (int g = 0; g < root.GroupCount; g++)
            {
                string groupPath = $"{baseName}_{g:000}.wmo";
                if (!_mpq.FileExists(groupPath)) continue;
                using var gs = _mpq.OpenFile(groupPath);
                var grp = WmoFile.ParseGroup(gs, root);
                if (grp == null) continue;
                found.Add(grp);
            }
        }
        catch { found.Clear(); }
        //A root that could not be read is stored empty as well, so a later bake does not open it
        //again either.
        HoldCpu(rootPath, found);
        return found;
    }

    public void ClearCpuGeometry()
    {
        _cpuGroups.Clear();
        _cpuFloats = 0;
        _cpuTex.Clear();
        _cpuTexBytes = 0;
    }

    //The rays' cache probed without opening anything: a hit means the pixels are already in hand and
    //can be uploaded where the frame stands, a miss means the loader thread has to go get them.
    private (byte[] Rgba, int W, int H) CpuTextureCached(string texPath)
    {
        texPath = texPath.Replace('/', '\\');
        if (_cpuTex.TryGetValue(texPath, out var hit)) return hit;
        return (new byte[0], 0, 0);
    }

    //A BLP decoded for the rays, kept until the pixel budget is over. The upload reads it through
    //the same door, so a WMO that is drawn as well as baked pays for its bark and leaves once, and
    //a later bake of the same stretch pays not at all. A texture that could not be read is kept
    //empty as well, so the same broken path is not opened again every bake.
    public (byte[] Rgba, int W, int H) CpuTexture(string texPath)
    {
        texPath = texPath.Replace('/', '\\');
        if (_cpuTex.TryGetValue(texPath, out var hit)) return hit;
        var dec = (new byte[0], 0, 0);
        try
        {
            using var ts = _mpq.OpenFile(texPath);
            dec = BlpReader.Decode(ts);
        }
        catch { }
        var (rgba, w, h) = dec;
        if (_cpuTexBytes + rgba.Length > CpuTexBudget) { _cpuTex.Clear(); _cpuTexBytes = 0; }
        _cpuTex[texPath] = dec;
        _cpuTexBytes += rgba.Length;
        return dec;
    }

    private GpuGroup Upload(WmoFile.Group grp)
    {
        var g = new GpuGroup();
        g.Vao = GL.GenVertexArray();
        GL.BindVertexArray(g.Vao);

        g.Vbo = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.ArrayBuffer, g.Vbo);
        GL.BufferData(BufferTarget.ArrayBuffer, grp.Vertices.Length * sizeof(float), grp.Vertices, BufferUsageHint.StaticDraw);

        int stride = WmoFile.GroupVertexStride * sizeof(float);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, stride, 0);
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, stride, 3 * sizeof(float));
        GL.EnableVertexAttribArray(1);
        GL.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, stride, 6 * sizeof(float));
        GL.EnableVertexAttribArray(2);
        GL.VertexAttribPointer(3, 4, VertexAttribPointerType.Float, false, stride, 8 * sizeof(float));
        GL.EnableVertexAttribArray(3);
        g.HasVColor = grp.HasVertexColors;
        g.ExteriorLit = grp.ExteriorLit;

        g.Ebo = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, g.Ebo);
        GL.BufferData(BufferTarget.ElementArrayBuffer, grp.Indices.Length * sizeof(uint), grp.Indices, BufferUsageHint.StaticDraw);

        GL.BindVertexArray(0);

        var batches = new (int, int, int, bool)[grp.Batches.Count];
        for (int i = 0; i < grp.Batches.Count; i++)
        {
            var b = grp.Batches[i];
            int texId = 0;
            if (!string.IsNullOrEmpty(b.TexturePath) && _tex != null)
            {
                //The rays' own decoded pixels are used when they are already there, so a model that
                //is both drawn and baked pays for its bark once. When they are not, the staged door
                //asks the loader thread for them: the geometry is uploaded now, its ground arrives a
                //frame or two later, and a batch that is still waiting stands in brown. Reading a
                //BLP and decoding it here is what used to stop the frame.
                var (trgb, tw, th) = CpuTextureCached(b.TexturePath);
                if (tw > 0) texId = _tex.GetOrUploadDecoded(b.TexturePath, trgb, tw, th);
                else if (StageTextures)
                {
                    _tex.RequestDecode(b.TexturePath);
                    texId = _tex.TryGet(b.TexturePath);
                    if (texId == 0)
                    {
                        texId = _tex.FallbackId();
                        _pendingBatches.Add((g, i, b.TexturePath));
                    }
                }
                else
                {
                    var (rgb, w, h) = CpuTexture(b.TexturePath);
                    texId = w > 0 ? _tex.GetOrUploadDecoded(b.TexturePath, rgb, w, h) : _tex.Get(b.TexturePath);
                }
            }
            batches[i] = (b.IndexStart, b.IndexCount, texId, b.AlphaTest);
        }
        g.Batches = batches;
        return g;
    }

    // The group's liquid grid, built into the quads the water program draws. The arm is the
    // group's: the type of the first tile with liquid, row-major over the tile grid, picks the
    // frames the whole grid is drawn with - the way the client draws one set per group. Types 0,
    // 4 and 8 draw water, 2 and 6 lava, 3 and 7 slime, and the rest nothing at all; the tile's
    // bit 7 is the parity flag the client's flood fill stores, which this data sets on only a few
    // tiles and which the client otherwise draws through, so it is left aside.
    private void UploadLiquid(WmoFile.Group grp, GpuGroup g, ref Vector3 min, ref Vector3 max)
    {
        g.LiquidKind = -1;
        if (!grp.HasLiquid) return;
        int vx = grp.LiquidVertsX, vy = grp.LiquidVertsY;
        int tx = grp.LiquidTilesX, ty = grp.LiquidTilesY;
        if (vx <= 0 || vy <= 0 || tx <= 0 || ty <= 0
            || grp.LiquidVerts.Length < vx * vy * 8 || grp.LiquidTiles.Length < tx * ty) return;

        int kind = -1;
        for (int i = 0; i < grp.LiquidTiles.Length; i++)
        {
            int nib = grp.LiquidTiles[i] & 0xF;
            if (nib == 0xF) continue;
            kind = nib is 0 or 4 or 8 ? 0 : nib is 2 or 6 ? 2 : nib is 3 or 7 ? 3 : -1;
            break;
        }
        if (kind < 0) return;

        var corner = new Vector3(grp.LiquidCorner.X, grp.LiquidCorner.Y, grp.LiquidCorner.Z);
        bool water = kind == 0;
        // The client's strip walks a tile's corners as top-left, bottom-left, bottom-right,
        // top-right, each a cell of 4.1666665 yards from the grid's corner.
        int[] ox = { 0, 0, 1, 1 }, oy = { 0, 1, 1, 0 };
        var verts = new List<float>(tx * ty * 6 * 8);
        var indices = new List<uint>(tx * ty * 6);
        float hmin = float.MaxValue, hmax = float.MinValue;

        for (int y = 0; y < ty; y++)
        for (int x = 0; x < tx; x++)
        {
            if ((grp.LiquidTiles[y * tx + x] & 0xF) == 0xF) continue;
            uint baseIdx = (uint)(verts.Count / WaterFloats);
            for (int c = 0; c < 4; c++)
            {
                int off = ((y + oy[c]) * vx + (x + ox[c])) * 8;
                float px = (x + ox[c]) * 4.1666665f + corner.X;
                float py = (y + oy[c]) * 4.1666665f + corner.Y;
                float height = BitConverter.ToSingle(grp.LiquidVerts, off + 4);
                if (height < hmin) hmin = height;
                if (height > hmax) hmax = height;
                verts.Add(px); verts.Add(py); verts.Add(height);
                verts.Add(kind);
                if (water)
                {
                    // Water carries its depth in the first channel byte and reads the frames at
                    // the grid's own uv, a whole tile to a cell.
                    verts.Add(grp.LiquidVerts[off] / 255f);
                    verts.Add((px - corner.X) * 0.24f);
                    verts.Add((py - corner.Y) * 0.24f);
                }
                else
                {
                    // Magma carries the pair of coordinates its frames read at, a sixteenth of a
                    // unit to the count, and no depth to be mixed by.
                    short s = BitConverter.ToInt16(grp.LiquidVerts, off);
                    short t = BitConverter.ToInt16(grp.LiquidVerts, off + 2);
                    verts.Add(1f);
                    verts.Add(s * (1f / 256f));
                    verts.Add(t * (1f / 256f));
                }
            }
            indices.Add(baseIdx); indices.Add(baseIdx + 1); indices.Add(baseIdx + 2);
            indices.Add(baseIdx); indices.Add(baseIdx + 2); indices.Add(baseIdx + 3);
        }
        if (verts.Count == 0) return;

        g.LiquidVao = GL.GenVertexArray();
        GL.BindVertexArray(g.LiquidVao);
        g.LiquidVbo = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.ArrayBuffer, g.LiquidVbo);
        GL.BufferData(BufferTarget.ArrayBuffer, verts.Count * sizeof(float), verts.ToArray(), BufferUsageHint.StaticDraw);
        // Seven floats to the vertex, the layout the water program reads: position, kind, depth and
        // a uv pair - the same shape the ground's water is built in, so one program draws both.
        const int stride = WaterFloats * sizeof(float);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, stride, 0);
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(1, 1, VertexAttribPointerType.Float, false, stride, 3 * sizeof(float));
        GL.EnableVertexAttribArray(1);
        GL.VertexAttribPointer(2, 1, VertexAttribPointerType.Float, false, stride, 4 * sizeof(float));
        GL.EnableVertexAttribArray(2);
        GL.VertexAttribPointer(3, 2, VertexAttribPointerType.Float, false, stride, 5 * sizeof(float));
        GL.EnableVertexAttribArray(3);
        g.LiquidEbo = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, g.LiquidEbo);
        GL.BufferData(BufferTarget.ElementArrayBuffer, indices.Count * sizeof(uint), indices.ToArray(), BufferUsageHint.StaticDraw);
        GL.BindVertexArray(0);
        g.LiquidKind = kind;
        g.LiquidIndexCount = indices.Count;

        // The grid lies in the model's own space like its triangles, so it widens the model's
        // bounds by however far its cells reach past them.
        min = Vector3.ComponentMin(min, new Vector3(corner.X, corner.Y, hmin));
        max = Vector3.ComponentMax(max, new Vector3(corner.X + tx * 4.1666665f, corner.Y + ty * 4.1666665f, hmax));
    }

    public void Render(Camera camera, float aspect)
    {
        if (!Enabled || _instances.Count == 0 || _shader == 0) return;

        var vp = camera.View * camera.Projection(aspect);
        var frustum = new Frustum(vp);
        GL.UseProgram(_shader);
        GL.Uniform1(_uTex, 0);
        var camPos = camera.Position;
        GL.Uniform3(_uCamPos, ref camPos);
        var fogColor = SceneEnv.HorizonColor;
        GL.Uniform3(_uFogColor, ref fogColor);
        GL.Uniform2(_uFogRange, SceneEnv.FogStart, SceneEnv.FogEnd);
        GL.Uniform3(_uSunDir, ref Lighting.SunDir);
        var zoneAmbient = SceneEnv.Ambient;
        GL.Uniform3(_uAmbient, ref zoneAmbient);
        var zoneDiffuse = SceneEnv.Diffuse;
        GL.Uniform3(_uDiffuse, ref zoneDiffuse);
        GL.Uniform1(_uFogRate, SceneEnv.FogRate);
        var tint = SceneEnv.LightTint; GL.Uniform3(_uLightTint, ref tint);
        GL.Uniform1(_uAlpha, 1f);
        GL.Uniform1(_uHighlight, Highlight ? 1 : 0);
        GL.ActiveTexture(TextureUnit.Texture0);

        foreach (var inst in _instances)
        {
            // What lights this model: the sun and the zone's colours for the groups the world
            // lights, the model's own MOHD light for the ones it does not.
            var modelAmbient = (Vector3)inst.Wmo.Root.AmbientColor;
            GL.Uniform3(_uModelAmbient, ref modelAmbient);
            var center = Vector3.TransformPosition(inst.Wmo.Center, inst.Transform);
            float scale = MathF.Max(inst.Transform.Row0.Xyz.Length,
                          MathF.Max(inst.Transform.Row1.Xyz.Length, inst.Transform.Row2.Xyz.Length));
            float radius = inst.Wmo.Radius * scale;
            if ((center - camPos).Length - radius > RenderDistance) continue;
            if (!frustum.IntersectsSphere(center, radius)) continue;

            var mvp = inst.Transform * vp;
            var model = inst.Transform;
            GL.UniformMatrix4(_uMVP, false, ref mvp);
            GL.UniformMatrix4(_uModel, false, ref model);
            foreach (var grp in inst.Wmo.Groups)
            {
                GL.Uniform1(_uHasVColor, grp.HasVColor ? 1 : 0);
                GL.Uniform1(_uExteriorLit, grp.ExteriorLit ? 1 : 0);
                GL.BindVertexArray(grp.Vao);
                foreach (var (start, count, texId, alphaTest) in grp.Batches)
                {
                    GL.Uniform1(_uAlphaTest, alphaTest ? 1 : 0);
                    GL.BindTexture(TextureTarget.Texture2D, texId);
                    GL.DrawElements(PrimitiveType.Triangles, count, DrawElementsType.UnsignedInt, start * sizeof(uint));
                }
            }
        }
        GL.BindVertexArray(0);

        // The group's own liquid grid, drawn last by the shared water program: it is tested
        // against the depth the geometry above already wrote and blends over whatever lies behind
        // it, the way the client keeps its liquid passes after the scene's.
        RenderLiquid(camera, aspect, vp, frustum, camPos);
    }

    // A model's own liquid, drawn by the water program the ground's water uses. The instances are
    // culled the same way the geometry is, and only the frame sets the visible liquid actually
    // reads are asked for, so a map whose water is all one kind never pays for the others.
    private void RenderLiquid(Camera camera, float aspect, Matrix4 vp, Frustum frustum, Vector3 camPos)
    {
        if (Liquids == null) return;

        // The frames a group's liquid reads are stacked here rather than left to the ground's water
        // pass, so the model's moat is never left waiting on a renderer that may not be drawing: a
        // map viewed without its ground still puts its water on the card. The call is cheap when
        // nothing is ready, and stacking a set that is already up is a no-op.
        Liquids.TakeUploads(4);

        var visible = new List<Instance>();
        int kinds = 0;
        foreach (var inst in _instances)
        {
            var center = Vector3.TransformPosition(inst.Wmo.Center, inst.Transform);
            float scale = MathF.Max(inst.Transform.Row0.Xyz.Length,
                          MathF.Max(inst.Transform.Row1.Xyz.Length, inst.Transform.Row2.Xyz.Length));
            float radius = inst.Wmo.Radius * scale;
            if ((center - camPos).Length - radius > RenderDistance) continue;
            if (!frustum.IntersectsSphere(center, radius)) continue;
            bool has = false;
            foreach (var grp in inst.Wmo.Groups)
                if (grp.LiquidKind >= 0) { kinds |= 1 << grp.LiquidKind; has = true; }
            if (has) visible.Add(inst);
        }
        if (visible.Count == 0) return;

        _water ??= new WaterShader();
        _water.Begin();
        _water.SetScene(camera, aspect, HighlightLiquids);
        // The water program is bound by hand here rather than left to the ground's pass: the
        // geometry above drew with the model's own shader, and the surface reads its frames through
        // a program of its own, so the draws that follow have to name it.
        GL.UseProgram(_water.Program);
        _water.SetSets(kinds, Liquids);

        foreach (var inst in visible)
        {
            var mvp = inst.Transform * vp;
            var model = inst.Transform;
            GL.UniformMatrix4(_water.UMvp, false, ref mvp);
            GL.UniformMatrix4(_water.UModel, false, ref model);
            // The liquid plane faces the group's own up, which in the model's space is +Z; where
            // that lands in the world is what the sheen reads, so it is taken through the instance
            // rather than assumed, and a model turned on its side keeps its glare right.
            var n = Vector3.TransformNormal(Vector3.UnitZ, inst.Transform);
            GL.Uniform3(_water.UNormal, ref n);
            foreach (var grp in inst.Wmo.Groups)
            {
                if (grp.LiquidKind < 0 || grp.LiquidIndexCount == 0) continue;
                GL.BindVertexArray(grp.LiquidVao);
                GL.BindBuffer(BufferTarget.ElementArrayBuffer, grp.LiquidEbo);
                GL.DrawElements(PrimitiveType.Triangles, grp.LiquidIndexCount, DrawElementsType.UnsignedInt, 0);
            }
        }
        GL.BindVertexArray(0);
        _water.End();
    }

    private void CreateShader()
    {
        const string vert = """
            #version 330 core
            layout(location=0) in vec3 aPos;
            layout(location=1) in vec3 aNorm;
            layout(location=2) in vec2 aUV;
            layout(location=3) in vec4 aColor;
            uniform mat4 uMVP;
            uniform mat4 uModel;
            out vec3 vNorm;
            out vec2 vUV;
            out vec4 vColor;
            out vec3 vWorld;
            void main() {
                vNorm = mat3(uModel) * aNorm;
                vUV = aUV;
                vColor = aColor;
                vWorld = (uModel * vec4(aPos, 1.0)).xyz;
                gl_Position = uMVP * vec4(aPos, 1.0);
            }
            """;
        const string frag = """
            #version 330 core
            in vec3 vNorm;
            in vec2 vUV;
            in vec4 vColor;
            in vec3 vWorld;
            uniform sampler2D uTex;
            uniform int uHasVColor;
            uniform int uAlphaTest;
            uniform vec3 uCamPos;
            uniform vec3 uFogColor;
            uniform vec2 uFogRange;
            uniform float uFogRate;
            uniform float uAlpha;
            uniform int uHighlight;
            uniform vec3 uLightTint;
            // The way Noggit shades a model, which is the way its own light used to: the sun's
            // half is the zone's diffuse times the way it leans to the sun, and the half that
            // reaches everywhere is the zone's ambient kept between seventy and one hundred and
            // ten percent of itself by the same lean. A model's vertex colour is added to
            // whichever half lit it, and a group the world does not light - the inside of a
            // building - gets its own MOHD colour instead of the zone's and no sun at all.
            uniform vec3 uSunDir;
            uniform vec3 uAmbient;
            uniform vec3 uDiffuse;
            uniform vec3 uModelAmbient;
            uniform int uExteriorLit;
            out vec4 FragColor;
            void main() {
                vec4 tex = texture(uTex, vUV);
                if (uAlphaTest == 1 && tex.a < 0.5) discard;
                vec3 n = normalize(vNorm);
                float ndl = clamp(dot(n, uSunDir), 0.0, 1.0);
                vec3 light = mix(uModelAmbient, uAmbient, float(uExteriorLit));
                // Noggit keeps a group's own colour off the shade when it has none to give.
                if (uHasVColor == 1)
                    light += vColor.rgb;
                vec3 lit = tex.rgb * (mix(light * 0.7, light * 1.1, 0.5 + 0.5 * ndl)
                    + float(uExteriorLit) * uDiffuse * ndl);
                lit = clamp(lit, 0.0, 1.0);
                lit *= uLightTint;
                if (uHighlight == 1) lit = mix(lit, vec3(0.35, 0.7, 1.0), 0.25);
                //The same curved band the ground fogs by, so a model and the hill behind it fade
                //at one rate rather than at two.
                float dist = length(vWorld - uCamPos);
                float span = max(uFogRange.y - uFogRange.x, 0.001);
                float f1 = dist * (-(1.0 / span)) + uFogRange.y / span;
                float fog = 1.0 - min(pow(max(f1, 0.0), uFogRate), 1.0);
                FragColor = vec4(mix(lit, uFogColor, fog), uAlpha);
            }
            """;

        int vs = Compile(ShaderType.VertexShader, vert), fs = Compile(ShaderType.FragmentShader, frag);
        _shader = GL.CreateProgram();
        GL.AttachShader(_shader, vs); GL.AttachShader(_shader, fs); GL.LinkProgram(_shader);
        GL.DetachShader(_shader, vs); GL.DetachShader(_shader, fs);
        GL.DeleteShader(vs); GL.DeleteShader(fs);
        _uMVP = GL.GetUniformLocation(_shader, "uMVP");
        _uModel = GL.GetUniformLocation(_shader, "uModel");
        _uTex = GL.GetUniformLocation(_shader, "uTex");
        _uHasVColor = GL.GetUniformLocation(_shader, "uHasVColor");
        _uAlphaTest = GL.GetUniformLocation(_shader, "uAlphaTest");
        _uCamPos = GL.GetUniformLocation(_shader, "uCamPos");
        _uFogColor = GL.GetUniformLocation(_shader, "uFogColor");
        _uFogRange = GL.GetUniformLocation(_shader, "uFogRange");
        _uAlpha = GL.GetUniformLocation(_shader, "uAlpha");
        _uHighlight = GL.GetUniformLocation(_shader, "uHighlight");
        _uLightTint = GL.GetUniformLocation(_shader, "uLightTint");
        _uSunDir = GL.GetUniformLocation(_shader, "uSunDir");
        _uAmbient = GL.GetUniformLocation(_shader, "uAmbient");
        _uDiffuse = GL.GetUniformLocation(_shader, "uDiffuse");
        _uFogRate = GL.GetUniformLocation(_shader, "uFogRate");
        _uModelAmbient = GL.GetUniformLocation(_shader, "uModelAmbient");
        _uExteriorLit = GL.GetUniformLocation(_shader, "uExteriorLit");
    }

    public byte[]? RenderThumbnail(string path, int size, float yawDeg = 0f)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (_shader == 0) CreateShader();
        var wmo = GetWmo(path);
        if (wmo == null) return null;
        FillBatchesOf(wmo);
        EnsureThumbFbo(size);

        var center = wmo.Center;
        float r = MathF.Max(wmo.Radius, 0.5f);
        var dir = Vector3.Normalize(new Vector3(0.9f, -1.3f, 0.7f));
        if (yawDeg != 0f)
        {
            float a = MathHelper.DegreesToRadians(yawDeg);
            float c = MathF.Cos(a), s = MathF.Sin(a);
            dir = new Vector3(dir.X * c - dir.Y * s, dir.X * s + dir.Y * c, dir.Z);
        }
        var eye = center + dir * (r * 3.0f);
        var view = Matrix4.LookAt(eye, center, Vector3.UnitZ);
        var proj = Matrix4.CreatePerspectiveFieldOfView(MathHelper.DegreesToRadians(40f), 1f, r * 0.05f, r * 12f);
        var vp = view * proj;
        var identity = Matrix4.Identity;

        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _thumbFbo);
        GL.Viewport(0, 0, size, size);
        GL.ClearColor(0.60f, 0.62f, 0.66f, 1f);
        GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
        GL.Enable(EnableCap.DepthTest);
        GL.DepthMask(true);
        GL.Disable(EnableCap.Blend);

        GL.UseProgram(_shader);
        GL.Uniform1(_uTex, 0);
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.UniformMatrix4(_uMVP, false, ref vp);
        GL.UniformMatrix4(_uModel, false, ref identity);
        GL.Uniform3(_uCamPos, ref eye);
        var fc = SceneEnv.HorizonColor; GL.Uniform3(_uFogColor, ref fc);
        GL.Uniform2(_uFogRange, 1e9f, 1e9f + 1f);
        // A preview stands on no zone, so it keeps a plain daylight of its own, the same one a zone
        // with nothing to read gives: a mid-grey ambient for the zone, the hour's sun - asked for in
        // the model's own space, since this drawing keeps the model with no axis fix in front of it
        // - and the model's own MOHD light for the groups the world's sun does not light.
        var ownLight = (Vector3)wmo.Root.AmbientColor;
        var sun = Lighting.SunDirModel;
        GL.Uniform3(_uSunDir, ref sun);
        GL.Uniform3(_uAmbient, 0.498f, 0.498f, 0.498f);
        GL.Uniform3(_uDiffuse, 1f, 1f, 1f);
        GL.Uniform3(_uModelAmbient, ref ownLight);
        GL.Uniform1(_uFogRate, 1f);
        GL.Uniform3(_uLightTint, 1f, 1f, 1f);
        GL.Uniform1(_uAlpha, 1f);
        GL.Uniform1(_uHighlight, 0);

        foreach (var grp in wmo.Groups)
        {
            GL.Uniform1(_uHasVColor, grp.HasVColor ? 1 : 0);
            GL.Uniform1(_uExteriorLit, grp.ExteriorLit ? 1 : 0);
            GL.BindVertexArray(grp.Vao);
            foreach (var (start, count, texId, alphaTest) in grp.Batches)
            {
                GL.Uniform1(_uAlphaTest, alphaTest ? 1 : 0);
                GL.BindTexture(TextureTarget.Texture2D, texId);
                GL.DrawElements(PrimitiveType.Triangles, count, DrawElementsType.UnsignedInt, start * sizeof(uint));
            }
        }
        GL.BindVertexArray(0);

        var px = new byte[size * size * 4];
        GL.ReadPixels(0, 0, size, size, PixelFormat.Rgba, PixelType.UnsignedByte, px);

        GL.BindFramebuffer(FramebufferTarget.Framebuffer, RenderTarget.Screen);
        var hz = SceneEnv.HorizonColor; GL.ClearColor(hz.X, hz.Y, hz.Z, 1f);
        return px;
    }

    private void EnsureThumbFbo(int size)
    {
        if (_thumbFbo != 0 && _thumbSize == size) return;
        if (_thumbFbo != 0) { GL.DeleteFramebuffer(_thumbFbo); GL.DeleteTexture(_thumbColor); GL.DeleteRenderbuffer(_thumbDepth); }
        _thumbSize = size;
        _thumbFbo = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _thumbFbo);
        _thumbColor = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, _thumbColor);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, size, size, 0, PixelFormat.Rgba, PixelType.UnsignedByte, IntPtr.Zero);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _thumbColor, 0);
        _thumbDepth = GL.GenRenderbuffer();
        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _thumbDepth);
        GL.RenderbufferStorage(RenderbufferTarget.Renderbuffer, RenderbufferStorage.DepthComponent24, size, size);
        GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, RenderbufferTarget.Renderbuffer, _thumbDepth);
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, RenderTarget.Screen);
    }

    public void RenderPreview(Camera camera, float aspect, WmoDef def)
    {
        if (string.IsNullOrEmpty(def.ModelPath)) return;
        if (_shader == 0) CreateShader();
        var wmo = GetWmo(def.ModelPath);
        if (wmo == null) return;
        FillBatchesOf(wmo);

        var vp = camera.View * camera.Projection(aspect);
        var transform = BuildTransform(def);
        var mvp = transform * vp;
        var model = transform;

        GL.UseProgram(_shader);
        GL.Uniform1(_uTex, 0);
        var camPos = camera.Position; GL.Uniform3(_uCamPos, ref camPos);
        var fogColor = SceneEnv.HorizonColor; GL.Uniform3(_uFogColor, ref fogColor);
        GL.Uniform2(_uFogRange, SceneEnv.FogStart, SceneEnv.FogEnd);
        GL.Uniform3(_uSunDir, ref Lighting.SunDir);
        var zoneAmbient = SceneEnv.Ambient;
        GL.Uniform3(_uAmbient, ref zoneAmbient);
        var zoneDiffuse = SceneEnv.Diffuse;
        GL.Uniform3(_uDiffuse, ref zoneDiffuse);
        GL.Uniform1(_uFogRate, SceneEnv.FogRate);
        var ownLight = (Vector3)wmo.Root.AmbientColor;
        GL.Uniform3(_uModelAmbient, ref ownLight);
        var ptint = SceneEnv.LightTint; GL.Uniform3(_uLightTint, ref ptint);
        GL.Uniform1(_uAlpha, 0.5f);
        GL.Uniform1(_uHighlight, 0);
        GL.UniformMatrix4(_uMVP, false, ref mvp);
        GL.UniformMatrix4(_uModel, false, ref model);
        GL.ActiveTexture(TextureUnit.Texture0);

        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        GL.DepthMask(false);
        foreach (var grp in wmo.Groups)
        {
            GL.Uniform1(_uHasVColor, grp.HasVColor ? 1 : 0);
            GL.Uniform1(_uExteriorLit, grp.ExteriorLit ? 1 : 0);
            GL.BindVertexArray(grp.Vao);
            foreach (var (start, count, texId, alphaTest) in grp.Batches)
            {
                GL.Uniform1(_uAlphaTest, alphaTest ? 1 : 0);
                GL.BindTexture(TextureTarget.Texture2D, texId);
                GL.DrawElements(PrimitiveType.Triangles, count, DrawElementsType.UnsignedInt, start * sizeof(uint));
            }
        }
        GL.BindVertexArray(0);
        GL.DepthMask(true);
        GL.Disable(EnableCap.Blend);
        GL.Uniform1(_uAlpha, 1f);
    }

    public (AdtFile Adt, int Index)? Pick(Camera camera, float aspect, int mx, int my, int width, int height)
    {
        if (_instances.Count == 0 || width <= 0 || height <= 0) return null;
        if (mx < 0 || my < 0 || mx >= width || my >= height) return null;
        if (_idShader == 0) CreateIdShader();
        EnsureFbo(width, height);

        var vp = camera.View * camera.Projection(aspect);
        var frustum = new Frustum(vp);

        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        GL.Viewport(0, 0, width, height);
        GL.ClearColor(0f, 0f, 0f, 0f);
        GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
        GL.Enable(EnableCap.DepthTest);
        GL.DepthMask(true);
        GL.Disable(EnableCap.Blend);
        GL.Disable(EnableCap.Dither);
        GL.UseProgram(_idShader);
        GL.Uniform1(_uIdTex, 0);
        GL.ActiveTexture(TextureUnit.Texture0);

        for (int k = 0; k < _instances.Count; k++)
        {
            var inst = _instances[k];
            var center = Vector3.TransformPosition(inst.Wmo.Center, inst.Transform);
            float scale = MathF.Max(inst.Transform.Row0.Xyz.Length,
                          MathF.Max(inst.Transform.Row1.Xyz.Length, inst.Transform.Row2.Xyz.Length));
            if (!frustum.IntersectsSphere(center, inst.Wmo.Radius * scale)) continue;

            int id = k + 1;
            GL.Uniform3(_uIdColor, (id & 0xFF) / 255f, ((id >> 8) & 0xFF) / 255f, ((id >> 16) & 0xFF) / 255f);
            var mvp = inst.Transform * vp;
            GL.UniformMatrix4(_uIdMVP, false, ref mvp);
            foreach (var grp in inst.Wmo.Groups)
            {
                GL.BindVertexArray(grp.Vao);
                foreach (var (start, count, texId, alphaTest) in grp.Batches)
                {
                    GL.BindTexture(TextureTarget.Texture2D, texId);
                    GL.DrawElements(PrimitiveType.Triangles, count, DrawElementsType.UnsignedInt, start * sizeof(uint));
                }
            }
        }
        GL.BindVertexArray(0);

        var px = new byte[4];
        GL.ReadPixels(mx, height - 1 - my, 1, 1, PixelFormat.Rgba, PixelType.UnsignedByte, px);
        int pid = px[0] | (px[1] << 8) | (px[2] << 16);

        GL.BindFramebuffer(FramebufferTarget.Framebuffer, RenderTarget.Screen);
        GL.Viewport(0, 0, width, height);
        var hz = SceneEnv.HorizonColor;
        GL.ClearColor(hz.X, hz.Y, hz.Z, 1f);

        if (pid <= 0 || pid > _instances.Count) return null;
        var hit = _instances[pid - 1];
        return hit.Adt != null ? (hit.Adt, hit.Index) : null;
    }

    private void CreateIdShader()
    {
        const string vert = """
            #version 330 core
            layout(location=0) in vec3 aPos;
            layout(location=2) in vec2 aUV;
            uniform mat4 uMVP;
            out vec2 vUV;
            void main() { vUV = aUV; gl_Position = uMVP * vec4(aPos, 1.0); }
            """;
        const string frag = """
            #version 330 core
            in vec2 vUV;
            uniform sampler2D uTex;
            uniform vec3 uIdColor;
            out vec4 FragColor;
            void main() {
                if (texture(uTex, vUV).a < 0.1) discard;
                FragColor = vec4(uIdColor, 1.0);
            }
            """;
        int vs = Compile(ShaderType.VertexShader, vert), fs = Compile(ShaderType.FragmentShader, frag);
        _idShader = GL.CreateProgram();
        GL.AttachShader(_idShader, vs); GL.AttachShader(_idShader, fs); GL.LinkProgram(_idShader);
        GL.DetachShader(_idShader, vs); GL.DetachShader(_idShader, fs);
        GL.DeleteShader(vs); GL.DeleteShader(fs);
        _uIdMVP = GL.GetUniformLocation(_idShader, "uMVP");
        _uIdTex = GL.GetUniformLocation(_idShader, "uTex");
        _uIdColor = GL.GetUniformLocation(_idShader, "uIdColor");
    }

    private void EnsureFbo(int width, int height)
    {
        if (_fbo != 0 && _fboW == width && _fboH == height) return;
        if (_fbo != 0) { GL.DeleteFramebuffer(_fbo); GL.DeleteTexture(_fboColor); GL.DeleteRenderbuffer(_fboDepth); }

        _fboW = width; _fboH = height;
        _fbo = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        _fboColor = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, _fboColor);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, width, height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, IntPtr.Zero);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _fboColor, 0);
        _fboDepth = GL.GenRenderbuffer();
        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _fboDepth);
        GL.RenderbufferStorage(RenderbufferTarget.Renderbuffer, RenderbufferStorage.DepthComponent24, width, height);
        GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, RenderbufferTarget.Renderbuffer, _fboDepth);
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, RenderTarget.Screen);
    }

    private static int Compile(ShaderType t, string src)
    {
        int id = GL.CreateShader(t); GL.ShaderSource(id, src); GL.CompileShader(id);
        GL.GetShader(id, ShaderParameter.CompileStatus, out int ok);
        if (ok == 0) throw new Exception(GL.GetShaderInfoLog(id));
        return id;
    }

    public void Dispose()
    {
        foreach (var m in _models.Values)
            if (m != null)
                foreach (var g in m.Groups)
                { GL.DeleteVertexArray(g.Vao); GL.DeleteBuffer(g.Vbo); GL.DeleteBuffer(g.Ebo);
                  if (g.LiquidVao != 0) { GL.DeleteVertexArray(g.LiquidVao); GL.DeleteBuffer(g.LiquidVbo); GL.DeleteBuffer(g.LiquidEbo); } }
        _models.Clear();
        _cpuGroups.Clear();
        _cpuFloats = 0;
        _cpuTex.Clear();
        _cpuTexBytes = 0;
        _instances.Clear();
        _water?.Dispose();
        _water = null;
        if (_shader != 0) GL.DeleteProgram(_shader);
        if (_idShader != 0) GL.DeleteProgram(_idShader);
        if (_fbo != 0) { GL.DeleteFramebuffer(_fbo); GL.DeleteTexture(_fboColor); GL.DeleteRenderbuffer(_fboDepth); }
        if (_thumbFbo != 0) { GL.DeleteFramebuffer(_thumbFbo); GL.DeleteTexture(_thumbColor); GL.DeleteRenderbuffer(_thumbDepth); }
        _shader = 0; _idShader = 0; _fbo = 0; _thumbFbo = 0;
    }
}
