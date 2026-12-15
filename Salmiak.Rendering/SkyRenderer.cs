using System;
using System.Collections.Generic;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using Salmiak.Core.Formats;
using Salmiak.Core.IO;

namespace Salmiak.Rendering;

// The sky the world draws behind everything, in the shape the 1.12 client draws it: a gradient
// dome coloured from the zone's light bands, the stars and the sun and moon discs over it, all of
// it standing at the camera and all of it drawn before the terrain with the depth test off, so
// the ground paints over whatever sky sits behind it. The client runs the same pass in a far depth
// slice (0.975 to 0.98, benilla-re systems\lighting\sky.md "Sky pass"); the editor draws first
// instead, which lands the same picture and keeps the depth buffer the terrain needs.
//
// The dome is the client's own: one apex and five rings of 24 columns at the polar angles 0,
// 0.17π, 0.20π, 0.23π, 0.24π and 0.25π of a unit cap, the rim sitting at the eye's height, scaled
// by the 6.6666665 the client's device transform carries (sky.md "Sky dome"). Its vertex colours
// are rebuilt every frame from the six colour bands SceneEnv carries - the apex on the zenith
// band, the rim on the horizon band, the four rings between them moved toward the dawn glow by
// the glow track and varied around the dome by the warp track at the camera's heading (sky.md
// "Sky colours").
//
// The bodies are the client's three discs - the sun, the white moon and moon02 - as camera-facing
// quads 12 units out along their track directions, clipped at the eye's height and faded over
// the last 0.4 units of it, the way the disc draw does it (celestial.md "Disc draw"). The stars
// are the client's star model, Environments\Stars\Stars.m2, drawn at the eye with the alpha its
// track gives (celestial.md "Stars"); it is a static model - one bone, no keys - so it draws
// unposed. The client's glares are left out: they are a late-frame effect built on occlusion
// queries the editor has no use for.
//
// Everything reads the hour of day off Lighting, which the time-of-day slider drives, so the sky
// moves with the same clock as the light: the sun disc climbs and sinks on its own track, the
// stars fade in after 22:30 and out before 04:30, and the dome warms at the two ends of the day.
public sealed class SkyRenderer : IDisposable
{
    private MpqManager? _mpq;
    private TextureCache? _tex;

    // The dome: one apex and five rings of 24 columns, the client's own angles and radius.
    private const int DomeCols = 24;
    private const int DomeRings = 5;
    private const int DomeVerts = 1 + DomeRings * DomeCols;
    private const float DomeRadius = 6.6666665f;
    private static readonly float[] RingAngles = { 0f, 0.17f, 0.20f, 0.23f, 0.24f, 0.25f };

    private int _domeShader, _uDomeMvp;
    private int _domeVao, _domePosVbo, _domeColorVbo, _domeEbo;
    private Vector3[] _domePositions = new Vector3[DomeVerts];
    private readonly float[] _domeColors = new float[DomeVerts * 3];

    // The flat program the discs and the stars share: a texture times a flat colour, with a
    // per-vertex alpha (the discs) or a uniform one (the stars).
    private int _flatShader, _uFlatMvp, _uFlatColor, _uFlatAlpha, _uFlatTex;
    private int _discVao, _discVbo, _discEbo;
    private readonly float[] _discVerts = new float[6 * 6];
    // Which index set the EBO currently holds, and whether it holds anything at all: the first
    // draw has to upload its set before it can draw with it.
    private bool _discSplit;
    private bool _discEboFilled;
    private int[] _discTex = new int[3];
    private bool _discTexTried;

    // The star model, built once from the archives the first time it is asked for.
    private int _starVao, _starVbo, _starEbo;
    private (int Start, int Count, int Tex)[] _starSubs = [];
    private bool _starTried;
    // Set when the archive set changed under the renderer: the old texture ids and the old star
    // model belong to the cache that was disposed with them, so the model is torn down and read
    // again. The tear-down happens on the next drawn frame rather than here, because the window
    // hands the archives over from its own thread, where no GL context is current.
    private bool _starsStale;

    // The model's own space stands with its up along Z while the scene's up is Y, the same axis
    // fix every other model in the editor goes through (DoodadRenderer.BuildTransform).
    private static readonly Matrix4 AxisFix = new(
        1, 0,  0, 0,
        0, 0, -1, 0,
        0, 1,  0, 0,
        0, 0,  0, 1);

    // The client hands the window its archives; the dome needs nothing, the bodies do.
    public void Attach(MpqManager mpq, TextureCache tex)
    {
        _mpq = mpq;
        _tex = tex;
        // The old texture cache is gone with the old archive set, so the ids read from it go with
        // it and the star model is rebuilt from the new one.
        _discTex = new int[3];
        _discTexTried = false;
        _starTried = false;
        _starsStale = true;
    }

    public void Render(Camera camera, float aspect)
    {
        if (_domeShader == 0) CreateDome();
        if (_flatShader == 0) CreateFlat();

        var eye = camera.Position;
        var vp = camera.View * camera.Projection(aspect);
        float tod = Lighting.DayHour / 24f;

        // The client's states for the pass: no depth test, no depth writes, blending on for the
        // bodies over the stars, and culling off - the dome and the star box are both seen from
        // inside, so their back faces are the ones on screen.
        GL.Disable(EnableCap.DepthTest);
        GL.DepthMask(false);
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        bool cullWas = GL.IsEnabled(EnableCap.CullFace);
        GL.Disable(EnableCap.CullFace);

        DrawDome(camera, aspect, vp, tod);
        DrawStars(camera, aspect, vp, tod, eye);
        DrawDiscs(camera, aspect, vp, tod, eye);

        GL.Disable(EnableCap.Blend);
        if (cullWas) GL.Enable(EnableCap.CullFace);
        GL.DepthMask(true);
        GL.Enable(EnableCap.DepthTest);
    }

    // The four middle rings' bands and the glow colours built from them, kept as fields so the
    // dome's per-frame colour build does not allocate.
    private readonly Vector3[] _ringBand = new Vector3[4];
    private readonly Vector3[] _glow = new Vector3[5];

    // The dome's colours are the client's own build (sky.md "Sky colours"): the apex keeps the
    // zenith band, the rim keeps the horizon band, and the four rings between them are moved
    // toward the glow by the glow track - G[k] is ring k's band moved toward ring 1's by g - and
    // then varied around the dome by the warp track read at the camera's heading less the column's
    // own angle. A ring on the positive side of the warp is pulled toward its glow colour by
    // (1 − w)·g; one on the negative side is pushed away from it, first toward the apex's band by
    // 0.7·g and then by −w·g along the way there.
    private void DrawDome(Camera camera, float aspect, Matrix4 vp, float tod)
    {
        float g = SkyTracks.Eval(SkyTracks.Glow, tod);
        float heading = camera.Yaw / (2f * MathF.PI);
        Vector3 zenith = SceneEnv.ZenithColor, rim = SceneEnv.HorizonColor;
        _ringBand[0] = SceneEnv.SkyRing1; _ringBand[1] = SceneEnv.SkyRing2;
        _ringBand[2] = SceneEnv.SkyRing3; _ringBand[3] = SceneEnv.SkyRing4;
        for (int k = 1; k <= 4; k++) _glow[k] = Vector3.Lerp(_ringBand[k - 1], _ringBand[0], g);

        int i = 0;
        _domeColors[i++] = zenith.X; _domeColors[i++] = zenith.Y; _domeColors[i++] = zenith.Z;
        for (int k = 1; k <= DomeRings; k++)
        {
            Vector3 band = k <= 4 ? _ringBand[k - 1] : rim;
            for (int c = 0; c < DomeCols; c++)
            {
                Vector3 col;
                if (k <= 4)
                {
                    float phase = heading + 0.25f - c / (float)DomeCols;
                    phase -= MathF.Floor(phase);
                    float w = SkyTracks.Eval(SkyTracks.Warp, phase);
                    if (w >= 0f) col = Vector3.Lerp(band, _glow[k], (1f - w) * g);
                    else
                    {
                        Vector3 p = Vector3.Lerp(_glow[k], zenith, 0.7f * g);
                        col = Vector3.Lerp(_glow[k], p, -w * g);
                    }
                }
                else col = band;
                _domeColors[i++] = col.X; _domeColors[i++] = col.Y; _domeColors[i++] = col.Z;
            }
        }

        GL.UseProgram(_domeShader);
        var model = Matrix4.CreateTranslation(camera.Position);
        var mvp = model * vp;
        GL.UniformMatrix4(_uDomeMvp, false, ref mvp);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _domeColorVbo);
        GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, _domeColors.Length * sizeof(float), _domeColors);
        GL.BindVertexArray(_domeVao);
        GL.DrawElements(PrimitiveType.Triangles, _domeEboCount, DrawElementsType.UnsignedInt, 0);
        GL.BindVertexArray(0);
    }

    private int _domeEboCount;

    // The stars: the client's star model at the eye, with the alpha its track gives - the track's
    // value turned into the byte trunc(track·254 + 1), drawn only above 1, so the stars fade in
    // and out with the hour rather than cutting on and off.
    private void DrawStars(Camera camera, float aspect, Matrix4 vp, float tod, Vector3 eye)
    {
        EnsureStars();
        if (_starVao == 0) return;
        float track = SkyTracks.Eval(SkyTracks.Stars, tod);
        int a = (int)(track * 254f + 1f);
        if (a <= 1) return;

        GL.UseProgram(_flatShader);
        var model = AxisFix * Matrix4.CreateTranslation(eye);
        var mvp = model * vp;
        GL.UniformMatrix4(_uFlatMvp, false, ref mvp);
        var white = Vector3.One;
        GL.Uniform3(_uFlatColor, ref white);
        GL.Uniform1(_uFlatAlpha, a / 255f);
        GL.Uniform1(_uFlatTex, 0);
        GL.BindVertexArray(_starVao);
        // The star model's own attributes carry no alpha, so the flat program's per-vertex alpha
        // is fed the constant one while this VAO is bound.
        GL.VertexAttrib1(3, 1f);
        // The unit is set because the passes before this one may have left another one active.
        GL.ActiveTexture(TextureUnit.Texture0);
        foreach (var (start, count, tex) in _starSubs)
        {
            if (tex == 0) continue;
            GL.BindTexture(TextureTarget.Texture2D, tex);
            GL.DrawElements(PrimitiveType.Triangles, count, DrawElementsType.UnsignedInt, (IntPtr)(start * 4));
        }
        GL.BindVertexArray(0);
    }

    private void EnsureStars()
    {
        // The archive set changed under us: the old star model points at textures the old cache
        // took with it, so it is torn down here - on the drawn frame, where the GL context is
        // current - and read again from the new one below.
        if (_starsStale)
        {
            if (_starVao != 0) { GL.DeleteVertexArray(_starVao); _starVao = 0; }
            if (_starVbo != 0) { GL.DeleteBuffer(_starVbo); _starVbo = 0; }
            if (_starEbo != 0) { GL.DeleteBuffer(_starEbo); _starEbo = 0; }
            _starSubs = [];
            _starsStale = false;
        }
        if (_starTried || _mpq == null || _tex == null) return;
        _starTried = true;
        try
        {
            using var s = _mpq.OpenFile(@"Environments\Stars\Stars.m2");
            var m2 = M2File.Parse(s);
            if (m2 == null || m2.Vertices.Length == 0 || m2.Indices.Length == 0) return;

            _starVao = GL.GenVertexArray();
            GL.BindVertexArray(_starVao);
            _starVbo = GL.GenBuffer();
            GL.BindBuffer(BufferTarget.ArrayBuffer, _starVbo);
            GL.BufferData(BufferTarget.ArrayBuffer, m2.Vertices.Length * sizeof(float), m2.Vertices, BufferUsageHint.StaticDraw);
            const int stride = 8 * sizeof(float);
            GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, stride, 0);
            GL.EnableVertexAttribArray(0);
            GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, stride, 3 * sizeof(float));
            GL.EnableVertexAttribArray(1);
            GL.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, stride, 6 * sizeof(float));
            GL.EnableVertexAttribArray(2);
            _starEbo = GL.GenBuffer();
            GL.BindBuffer(BufferTarget.ElementArrayBuffer, _starEbo);
            GL.BufferData(BufferTarget.ElementArrayBuffer, m2.Indices.Length * sizeof(uint), m2.Indices, BufferUsageHint.StaticDraw);
            GL.BindVertexArray(0);

            var subs = new List<(int, int, int)>();
            foreach (var sm in m2.Submeshes)
            {
                if (string.IsNullOrEmpty(sm.TexturePath)) continue;
                subs.Add((sm.IndexStart, sm.IndexCount, _tex.Get(sm.TexturePath)));
            }
            _starSubs = subs.ToArray();
        }
        catch { }
    }

    // The three discs, each on its own tracks: the sun's polar angle sinks to 100° at 05:30 and
    // 21:30 and climbs to 5° across noon with its size doubling at the ends of the day, the white
    // moon rides the same shape an hour later, and moon02 runs on the client's 1.7-day cycle of
    // the time of day (the editor carries no day count, so the cycle runs on the hour alone).
    // Each is a quad half its size wide, 12 units out, its corners below the eye's height clipped
    // to that plane and the last 0.4 units of it above the plane faded by 2.5·height, which is
    // the disc draw's own horizon treatment (celestial.md "Disc draw").
    private void DrawDiscs(Camera camera, float aspect, Matrix4 vp, float tod, Vector3 eye)
    {
        if (_tex == null) return;
        EnsureDiscTextures();

        DrawDisc(camera, aspect, vp, eye, tod,
            SkyTracks.SunDiscAzimuth, SkyTracks.Eval(SkyTracks.SunDiscPolar, tod),
            SkyTracks.Eval(SkyTracks.SunDiscSize, tod), _discTex[0]);

        DrawDisc(camera, aspect, vp, eye, tod,
            SkyTracks.MoonAzimuth, SkyTracks.Eval(SkyTracks.MoonPolar, tod),
            SkyTracks.Eval(SkyTracks.MoonSize, tod) * 1.75f, _discTex[1]);

        float phase = (tod % 1.7f) / 1.7f;
        DrawDisc(camera, aspect, vp, eye, tod,
            SkyTracks.Eval(SkyTracks.Moon02Azimuth, phase), SkyTracks.Eval(SkyTracks.MoonPolar, tod),
            SkyTracks.Eval(SkyTracks.MoonSize, tod), _discTex[2]);
    }

    private void EnsureDiscTextures()
    {
        if (_discTexTried || _tex == null) return;
        _discTexTried = true;
        _discTex[0] = _tex.Get(@"Textures\sunCenter.blp");
        _discTex[1] = _tex.Get(@"Textures\moon.blp");
        _discTex[2] = _tex.Get(@"Textures\moon02.blp");
    }

    private void DrawDisc(Camera camera, float aspect, Matrix4 vp, Vector3 eye, float tod,
        float azimuth, float polar, float size, int tex)
    {
        if (tex == 0 || size <= 0f) return;
        Vector3 dir = SkyTracks.BodyDir(azimuth, polar);
        Vector3 center = eye + dir * 12f;
        float half = 0.5f * size;

        var cr = Vector3.Cross(Vector3.UnitY, dir);
        Vector3 right = cr.LengthSquared > 1e-6f ? Vector3.Normalize(cr) : Vector3.UnitX;
        Vector3 up2 = Vector3.Cross(dir, right);

        Vector3 tl = center - right * half + up2 * half;
        Vector3 tr = center + right * half + up2 * half;
        Vector3 bl = center - right * half - up2 * half;
        Vector3 br = center + right * half - up2 * half;
        Vector2 uvTl = new(0f, 1f), uvTr = new(1f, 1f), uvBl = new(0f, 0f), uvBr = new(1f, 0f);

        float hTl = tl.Y - eye.Y, hTr = tr.Y - eye.Y;
        if (hTl <= 0f && hTr <= 0f) return; // the whole disc is under the eye's height

        // Clip the corners that sit below the eye's height up to the plane, sliding along the
        // quad's own edge, and fade every corner under 0.4 units above it by 2.5·height.
        ClipToPlane(ref tl, ref bl, ref uvTl, ref uvBl, eye.Y);
        ClipToPlane(ref tr, ref br, ref uvTr, ref uvBr, eye.Y);
        float aTl = AlphaAt(hTl), aTr = AlphaAt(hTr), aBl = AlphaAt(bl.Y - eye.Y), aBr = AlphaAt(br.Y - eye.Y);

        bool split = hTl > 0.401f && hTr > 0.401f && (bl.Y - eye.Y) < 0.401f && (br.Y - eye.Y) < 0.401f;

        GL.UseProgram(_flatShader);
        GL.UniformMatrix4(_uFlatMvp, false, ref vp);
        var col = SceneEnv.CelestialColor;
        GL.Uniform3(_uFlatColor, ref col);
        GL.Uniform1(_uFlatAlpha, 1f);
        GL.Uniform1(_uFlatTex, 0);
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2D, tex);
        GL.BindVertexArray(_discVao);

        int n, idxCount;
        if (split)
        {
            // The quad is split where it crosses 0.4 units above the eye, so the fade stays a
            // band of that height instead of stretching over the whole disc.
            Vector3 ml, mr; Vector2 uvl, uvrm;
            SplitAt(tl, bl, uvTl, uvBl, 0.401f, eye.Y, out ml, out uvl);
            SplitAt(tr, br, uvTr, uvBr, 0.401f, eye.Y, out mr, out uvrm);
            PutDiscVertex(0, tl, uvTl, aTl); PutDiscVertex(1, tr, uvTr, aTr);
            PutDiscVertex(2, ml, uvl, 1f);   PutDiscVertex(3, mr, uvrm, 1f);
            PutDiscVertex(4, bl, uvBl, aBl); PutDiscVertex(5, br, uvBr, aBr);
            n = 6; idxCount = SplitIndices.Length;
            if (!_discEboFilled || !_discSplit) { UploadDiscIndices(SplitIndices); _discSplit = true; _discEboFilled = true; }
        }
        else
        {
            PutDiscVertex(0, tl, uvTl, aTl); PutDiscVertex(1, tr, uvTr, aTr);
            PutDiscVertex(2, bl, uvBl, aBl); PutDiscVertex(3, br, uvBr, aBr);
            n = 4; idxCount = PlainIndices.Length;
            if (!_discEboFilled || _discSplit) { UploadDiscIndices(PlainIndices); _discSplit = false; _discEboFilled = true; }
        }

        GL.BindBuffer(BufferTarget.ArrayBuffer, _discVbo);
        GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, n * 6 * sizeof(float), _discVerts);
        GL.DrawElements(PrimitiveType.Triangles, idxCount, DrawElementsType.UnsignedInt, 0);
        GL.BindVertexArray(0);
    }

    private static readonly uint[] PlainIndices = { 0, 1, 3, 0, 3, 2 };
    private static readonly uint[] SplitIndices = { 0, 1, 3, 0, 3, 2, 2, 3, 5, 2, 5, 4 };

    private void UploadDiscIndices(uint[] indices)
    {
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, _discEbo);
        GL.BufferData(BufferTarget.ElementArrayBuffer, indices.Length * sizeof(uint), indices, BufferUsageHint.DynamicDraw);
    }

    private void PutDiscVertex(int slot, Vector3 pos, Vector2 uv, float alpha)
    {
        int o = slot * 6;
        _discVerts[o] = pos.X; _discVerts[o + 1] = pos.Y; _discVerts[o + 2] = pos.Z;
        _discVerts[o + 3] = uv.X; _discVerts[o + 4] = uv.Y;
        _discVerts[o + 5] = alpha;
    }

    // Slides the lower corner of one of the quad's vertical edges up to the eye's height plane,
    // keeping the edge's texture coordinates with it.
    private static void ClipToPlane(ref Vector3 top, ref Vector3 bottom, ref Vector2 uvTop, ref Vector2 uvBottom, float eyeY)
    {
        float hTop = top.Y - eyeY, hBottom = bottom.Y - eyeY;
        if (hTop <= 0f || hBottom >= 0f) return;
        float t = hTop / (hTop - hBottom);
        bottom = Vector3.Lerp(top, bottom, t);
        uvBottom = Vector2.Lerp(uvTop, uvBottom, t);
    }

    // The vertex where one of the quad's vertical edges crosses `height` above the eye's plane.
    private static void SplitAt(Vector3 top, Vector3 bottom, Vector2 uvTop, Vector2 uvBottom,
        float height, float eyeY, out Vector3 pos, out Vector2 uv)
    {
        float hTop = top.Y - eyeY, hBottom = bottom.Y - eyeY;
        float t = Math.Clamp((hTop - height) / (hTop - hBottom), 0f, 1f);
        pos = Vector3.Lerp(top, bottom, t);
        uv = Vector2.Lerp(uvTop, uvBottom, t);
    }

    // The client's fade: a corner below 0.4 + 0.001 units above the eye's height takes
    // clamp(2.5·height, 0, 1) as its alpha, the ones above keep the colour's own.
    private static float AlphaAt(float heightAboveEye)
        => heightAboveEye < 0.401f ? Math.Clamp(2.5f * heightAboveEye, 0f, 1f) : 1f;

    private void CreateDome()
    {
        var pos = new Vector3[DomeVerts];
        float drop = MathF.Cos(0.25f * MathF.PI) * DomeRadius;
        pos[0] = new Vector3(0f, DomeRadius - drop, 0f);
        int v = 1;
        for (int k = 1; k <= DomeRings; k++)
        {
            float theta = RingAngles[k] * MathF.PI;
            float st = MathF.Sin(theta), ct = MathF.Cos(theta);
            for (int c = 0; c < DomeCols; c++)
            {
                // The client's own vertex - (sin φ·sin θ, cos φ·sin θ, cos θ − cos π⁄4) in its
                // z-up space - turned into the scene's space the way every client direction is
                // (−x, z, −y), so a column's place around the dome and the warp phase read at it
                // agree with the client's.
                float phi = 2f * MathF.PI * c / DomeCols;
                pos[v++] = new Vector3(-MathF.Sin(phi) * st * DomeRadius, ct * DomeRadius - drop, -MathF.Cos(phi) * st * DomeRadius);
            }
        }
        _domePositions = pos;

        var idx = new List<uint>(3 * (DomeCols + (DomeRings - 1) * DomeCols * 2));
        for (int c = 0; c < DomeCols; c++)
        {
            idx.Add(0);
            idx.Add((uint)(1 + c));
            idx.Add((uint)(1 + (c + 1) % DomeCols));
        }
        for (int k = 1; k < DomeRings; k++)
        {
            int r0 = 1 + (k - 1) * DomeCols, r1 = 1 + k * DomeCols;
            for (int c = 0; c < DomeCols; c++)
            {
                int c1 = (c + 1) % DomeCols;
                // Both halves of the quad share the same diagonal (apex-left to rim-right), so the
                // pair tiles without overlapping or leaving the corner gaps a crossed split leaves.
                idx.Add((uint)(r0 + c)); idx.Add((uint)(r0 + c1)); idx.Add((uint)(r1 + c1));
                idx.Add((uint)(r0 + c)); idx.Add((uint)(r1 + c1)); idx.Add((uint)(r1 + c));
            }
        }
        _domeEboCount = idx.Count;

        _domeShader = CompileProgram(DomeVert, DomeFrag);
        _uDomeMvp = GL.GetUniformLocation(_domeShader, "uMvp");

        _domeVao = GL.GenVertexArray();
        GL.BindVertexArray(_domeVao);
        _domePosVbo = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.ArrayBuffer, _domePosVbo);
        GL.BufferData(BufferTarget.ArrayBuffer, _domePositions.Length * Vector3.SizeInBytes, _domePositions, BufferUsageHint.StaticDraw);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, Vector3.SizeInBytes, 0);
        GL.EnableVertexAttribArray(0);
        _domeColorVbo = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.ArrayBuffer, _domeColorVbo);
        GL.BufferData(BufferTarget.ArrayBuffer, _domeColors.Length * sizeof(float), _domeColors, BufferUsageHint.DynamicDraw);
        GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, 3 * sizeof(float), 0);
        GL.EnableVertexAttribArray(1);
        _domeEbo = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, _domeEbo);
        GL.BufferData(BufferTarget.ElementArrayBuffer, idx.Count * sizeof(uint), idx.ToArray(), BufferUsageHint.StaticDraw);
        GL.BindVertexArray(0);
    }

    private void CreateFlat()
    {
        _flatShader = CompileProgram(FlatVert, FlatFrag);
        _uFlatMvp = GL.GetUniformLocation(_flatShader, "uMvp");
        _uFlatColor = GL.GetUniformLocation(_flatShader, "uColor");
        _uFlatAlpha = GL.GetUniformLocation(_flatShader, "uAlpha");
        _uFlatTex = GL.GetUniformLocation(_flatShader, "uTex");

        _discVao = GL.GenVertexArray();
        GL.BindVertexArray(_discVao);
        _discVbo = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.ArrayBuffer, _discVbo);
        GL.BufferData(BufferTarget.ArrayBuffer, _discVerts.Length * sizeof(float), _discVerts, BufferUsageHint.DynamicDraw);
        const int stride = 6 * sizeof(float);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, stride, 0);
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, stride, 3 * sizeof(float));
        GL.EnableVertexAttribArray(2);
        GL.VertexAttribPointer(3, 1, VertexAttribPointerType.Float, false, stride, 5 * sizeof(float));
        GL.EnableVertexAttribArray(3);
        _discEbo = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, _discEbo);
        GL.BindVertexArray(0);
    }

    private const string DomeVert = """
        #version 330 core
        layout(location=0) in vec3 aPos;
        layout(location=1) in vec3 aColor;
        uniform mat4 uMvp;
        out vec3 vColor;
        void main() { vColor = aColor; gl_Position = uMvp * vec4(aPos, 1.0); }
        """;

    private const string DomeFrag = """
        #version 330 core
        in vec3 vColor;
        out vec4 FragColor;
        void main() { FragColor = vec4(vColor, 1.0); }
        """;

    private const string FlatVert = """
        #version 330 core
        layout(location=0) in vec3 aPos;
        layout(location=2) in vec2 aUv;
        layout(location=3) in float aAlpha;
        uniform mat4 uMvp;
        out vec2 vUv;
        out float vAlpha;
        void main() { vUv = aUv; vAlpha = aAlpha; gl_Position = uMvp * vec4(aPos, 1.0); }
        """;

    private const string FlatFrag = """
        #version 330 core
        in vec2 vUv;
        in float vAlpha;
        uniform sampler2D uTex;
        uniform vec3 uColor;
        uniform float uAlpha;
        out vec4 FragColor;
        void main() {
            vec4 t = texture(uTex, vUv);
            FragColor = vec4(t.rgb * uColor, t.a * vAlpha * uAlpha);
        }
        """;

    private static int CompileProgram(string vert, string frag)
    {
        int vs = GL.CreateShader(ShaderType.VertexShader);
        GL.ShaderSource(vs, vert); GL.CompileShader(vs);
        CheckShader(vs);
        int fs = GL.CreateShader(ShaderType.FragmentShader);
        GL.ShaderSource(fs, frag); GL.CompileShader(fs);
        CheckShader(fs);
        int program = GL.CreateProgram();
        GL.AttachShader(program, vs); GL.AttachShader(program, fs); GL.LinkProgram(program);
        GL.DetachShader(program, vs); GL.DetachShader(program, fs);
        GL.DeleteShader(vs); GL.DeleteShader(fs);
        return program;
    }

    private static void CheckShader(int shader)
    {
        GL.GetShader(shader, ShaderParameter.CompileStatus, out int ok);
        if (ok == 0) throw new Exception(GL.GetShaderInfoLog(shader));
    }

    public void Dispose()
    {
        if (_domeShader != 0) GL.DeleteProgram(_domeShader);
        if (_flatShader != 0) GL.DeleteProgram(_flatShader);
        if (_domeVao != 0) GL.DeleteVertexArray(_domeVao);
        if (_domePosVbo != 0) GL.DeleteBuffer(_domePosVbo);
        if (_domeColorVbo != 0) GL.DeleteBuffer(_domeColorVbo);
        if (_domeEbo != 0) GL.DeleteBuffer(_domeEbo);
        if (_discVao != 0) GL.DeleteVertexArray(_discVao);
        if (_discVbo != 0) GL.DeleteBuffer(_discVbo);
        if (_discEbo != 0) GL.DeleteBuffer(_discEbo);
        if (_starVao != 0) GL.DeleteVertexArray(_starVao);
        if (_starVbo != 0) GL.DeleteBuffer(_starVbo);
        if (_starEbo != 0) GL.DeleteBuffer(_starEbo);
    }
}
