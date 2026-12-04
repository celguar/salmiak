using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using OpenTK.Graphics.OpenGL4;
using Salmiak.Core.IO;

namespace Salmiak.Rendering;

// The liquids are the one kind of surface the client never draws from a single texture: every one
// of them is a whole set of frames that stand in for the animation, one after another at about
// sixteen to the second, and the game reads them as a stack - lake water from river\lake_a.1
// through lake_a.30, sea from ocean\ocean_h.*, lava from lava\lava.*, slime from slime\slime.*.
// The sets are why this class exists apart from the texture cache: an array of frames is not one
// texture you can hand over on its own, it is a dozen or thirty files that have to be read first
// and stacked as one layer per frame before the card ever sees them, and a liquid whose set the
// archive does not have has to keep working as one frame of nothing rather than stop drawing.
//
// The four sets sit at the kind a surface is shaded as, which is not the liquid's own id: the id
// is what the MCNK flags and the MCLQ tiles hand out, and the kind is the Type column of the game's
// LiquidType table, which the green-lava variant shares with the ordinary lava.
public sealed class LiquidTextures : IDisposable
{
    private readonly MpqManager _mpq;

    // The most frames any set is asked for. The vanilla sets are thirty long, and the count that
    // actually matters is the number the archive has: the game stops at the first frame that isn't
    // there, so a trimmed set stays a trimmed loop rather than a loop with a hole in it.
    private const int MaxFrames = 30;

    private static readonly string[] PrefixOfKind =
    {
        @"XTextures\river\lake_a.",
        @"XTextures\ocean\ocean_h.",
        @"XTextures\lava\lava.",
        @"XTextures\slime\slime.",
    };
    // How far a set's own texture slides over the surface while its frames run: one whole repeat
    // across, none up, which is the AnimationX and AnimationY of the game's LiquidType rows and
    // what noggit hands the shader for every liquid it has. Water and sea get their motion from
    // the frames alone, and their uv is the map's own grid; lava and slime get the slide.
    private static readonly float[] AnimUOfKind = { 1f, 1f, 1f, 1f };
    private static readonly float[] AnimVOfKind = { 0f, 0f, 0f, 0f };

    // Which set a liquid's own id reads as: lake water 1, sea 2, lava 3, slime 4, and the green lava
    // the mclq settings put at 15 is the lava set again. Everything else is not a liquid at all, and
    // answers -1 for a set that does not exist.
    private static readonly int[] KindOfLiquidId = { -1, 0, 1, 2, 3, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, 2 };

    public static int KindOf(int liquidId)
        => liquidId >= 0 && liquidId < KindOfLiquidId.Length ? KindOfLiquidId[liquidId] : -1;

    private sealed class Set
    {
        public int Kind, Frames, Array, Received, Valid, W, H;
        public float AnimU, AnimV;
        public bool Asked, Up;
        // The frames held until the set is stacked, and nothing once they are in the card: the
        // stack is the largest thing this class owns, so letting it go is what keeps a map's sets
        // from sitting in memory as well as on the card.
        public byte[][]? Frame;

        public Set(int kind, float animU, float animV)
        {
            Kind = kind; AnimU = animU; AnimV = animV;
            // Until the archive says otherwise, a set is asked for as the whole loop of frames.
            Frames = MaxFrames; Array = 0;
            Frame = new byte[MaxFrames][];
        }

        // One frame's pixels, held until the set is stacked. A frame that never arrived or never
        // decoded is kept as nothing so the frames that did arrive keep their own place in the
        // loop; a set whose frames all failed is stacked as one black layer, which is the least
        // the liquid can show as and leaves it lit by the zone's own water colours.
        public void Push(int index, byte[] rgba, int w, int h)
        {
            var held = Frame;
            if (held == null || index < 0) return;
            if (w > 0 && h > 0)
            {
                // The set's frames are one size, so the first one read says what the stack is.
                if (Valid == 0) { W = w; H = h; }
                else if (w != W || h != H) return;
                if (index >= Frames) return;
                held[index] = rgba;
                ++Valid;
                return;
            }
            // Nothing came back for this frame, which is the archive saying the set ends here: a
            // set the game trimmed stays a trimmed loop rather than a loop with a hole in it.
            if (index < Frames) Frames = Math.Max(index, 1);
        }

        // The set is ready once every frame it asked for has come back, whether it read or not.
        public bool Ready() => Received >= Frames;

        public void Upload()
        {
            var count = Math.Max(1, Frames);
            var w = Math.Max(1, W);
            var h = Math.Max(1, H);
            var data = new byte[count * w * h * 4];
            if (Valid == 0)
            {
                // Nothing to stack: one layer of black, which is the texel that adds nothing to the
                // zone's own water, so a liquid the archives have no frames for still reads as the
                // colour its zone gives it rather than as a picture of nothing.
                w = h = 1; count = 1;
                data = [0, 0, 0, 255];
            }
            else
            {
                var layer = w * h * 4;
                var held = Frame;
                for (var f = 0; f < count; ++f)
                {
                    // A frame the archive does not have is left as the clear the buffer already
                    // holds: the loop stops short of it, so it never shows.
                    var src = held?[f];
                    if (src == null) continue;
                    System.Buffer.BlockCopy(src, 0, data, f * layer, Math.Min(src.Length, layer));
                }
            }

            //The shader only ever cycles over the layers the stack really has, so the loop length is
            //what was uploaded rather than what was asked for: a set that ended early or whose frames
            //all failed keeps its own short loop.
            Frames = count;
            Array = GL.GenTexture();
            GL.BindTexture(TextureTarget.Texture2DArray, Array);
            GL.TexImage3D(TextureTarget.Texture2DArray, 0, PixelInternalFormat.Rgba, w, h, count, 0,
                PixelFormat.Rgba, PixelType.UnsignedByte, data);

            var levels = 0;
            for (var m = Math.Min(w, h); m > 1; m >>= 1) ++levels;
            GL.GenerateMipmap(GenerateMipmapTarget.Texture2DArray);
            // The card stops three levels short of the bottom of the stack, which is what the game's
            // own liquid looks like far away: the frames are kept legible rather than averaged into
            // each other, and a set that has no room for that stop still keeps its own bottom.
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMaxLevel,
                Math.Max(levels - 3, 0));
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter,
                (int)TextureMinFilter.LinearMipmapLinear);
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMagFilter,
                (int)TextureMagFilter.Linear);
            // A liquid's uv runs past its own tile as often as it likes: the water is a surface that
            // goes on, not a picture that ends.
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapS,
                (int)TextureWrapMode.Repeat);
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapT,
                (int)TextureWrapMode.Repeat);
            //The pixels are in the card now, so the ones held for the stack are let go.
            Frame = null;
            Up = true;
        }

        public void Release()
        {
            if (Array != 0) { GL.DeleteTexture(Array); Array = 0; }
            Frame = null;
        }
    }

    private readonly Set?[] _sets = new Set?[PrefixOfKind.Length];

    // The same two-stage door the texture cache uses: the archive is read and the pixels decoded on
    // a thread of its own, and a rendered frame only ever stacks frames that are already in memory.
    // A liquid whose set is still on its way reads as no array at all, which leaves it at its tint.
    private readonly System.Collections.Concurrent.BlockingCollection<int> _asked = new();
    private readonly System.Collections.Concurrent.BlockingCollection<(int Kind, int Frame, byte[] Rgba, int W, int H)> _decoded = new();
    private System.Threading.Thread? _loader;
    private bool _workerStop;

    public LiquidTextures(MpqManager mpq) => _mpq = mpq;

    // Everything the shaders want for a set: its array, zero while the frames are still on their
    // way or there is nothing in the archive to read; how many frames the loop has; and how far its
    // own motion runs over the surface. The first ask is what puts the set on the loader's list, so
    // a map with no sea in it never pays for reading the sea's thirty frames.
    public (int Array, int Frames, float AnimU, float AnimV) Get(int kind)
    {
        if (kind < 0 || kind >= _sets.Length) return (0, 0, 0f, 0f);
        var s = _sets[kind] ??= new Set(kind, AnimUOfKind[kind], AnimVOfKind[kind]);
        if (!s.Asked)
        {
            s.Asked = true;
            EnsureLoader();
            // A set that cannot be queued any more is done as one frame: the archive is going
            // away, and one frame of the liquid is all it can still show.
            if (!_asked.TryAdd(kind)) s.Frames = 1;
        }
        return (s.Array, Math.Max(1, s.Frames), s.AnimU, s.AnimV);
    }

    // Stacks the sets whose frames have all come back, up to the number passed, and says how many
    // it put on the card: the frame stops when that says nothing was ready rather than wait for a
    // read that is still going on the other thread.
    public int TakeUploads(int limit = 4)
    {
        // The frames that are waiting are taken all at once and sorted into their sets, so a set is
        // never stacked half its frames over and again.
        var batch = new List<(int Kind, int Frame, byte[] Rgba, int W, int H)>();
        while (_decoded.TryTake(out var got, 0)) batch.Add(got);
        foreach (var got in batch)
        {
            var s = _sets[got.Kind];
            if (s == null || s.Up) continue;
            ++s.Received;
            s.Push(got.Frame, got.Rgba, got.W, got.H);
        }

        var done = 0;
        for (var kind = 0; kind < _sets.Length; ++kind)
        {
            var s = _sets[kind];
            if (s == null || s.Up || !s.Asked || !s.Ready()) continue;
            s.Upload();
            if (++done >= limit) break;
        }
        return done;
    }

    // The set the liquid's frames are read by: it stops at the first frame the archive does not
    // have, and a frame that will not decode goes over as nothing so the loop keeps its place.
    private void LoaderLoop()
    {
        try
        {
            while (!_workerStop)
            {
                if (!_asked.TryTake(out var kind, 200)) continue;
                for (var f = 0; f < MaxFrames; ++f)
                {
                    var path = PrefixOfKind[kind] + (f + 1) + ".blp";
                    // The set ends here, and the frame that is not there is sent as nothing so the
                    // set hears where it ends rather than waiting for thirty frames that never come.
                    if (!_mpq.FileExists(path))
                    {
                        _decoded.Add((kind, f, [], 0, 0));
                        break;
                    }
                    byte[] rgba = [];
                    int w = 0, h = 0;
                    try
                    {
                        using var s = _mpq.OpenFile(path);
                        (rgba, w, h) = BlpReader.Decode(s);
                    }
                    catch { }
                    // The decoded frames are only held while the frames can still stack them: asked
                    // ahead of the drawing, a map's whole sets would otherwise sit in memory at once,
                    // so the reader waits for the stacks to catch up before opening another file.
                    while (!_workerStop && _decoded.Count >= DecodedCap)
                        System.Threading.Thread.Sleep(20);
                    if (_workerStop) break;
                    _decoded.Add((kind, f, rgba, w, h));
                }
            }
        }
        catch (Exception) { }
    }

    // How many decoded frames may be waiting for a frame at once: a liquid's frame is a fraction of
    // what a whole ground texture is, so the cap is what keeps a map's sets from all being held
    // before the first of them was ever stacked.
    private const int DecodedCap = 12;

    private void EnsureLoader()
    {
        if (_workerStop || _loader != null) return;
        _loader = new System.Threading.Thread(LoaderLoop)
        {
            IsBackground = true,
            Name = "LiquidLoader",
            Priority = System.Threading.ThreadPriority.BelowNormal,
        };
        _loader.Start();
    }

    public void Dispose()
    {
        _workerStop = true;
        _asked.CompleteAdding();
        foreach (var s in _sets) s?.Release();
        while (_decoded.TryTake(out var _dropped, 0)) { }
    }
}
