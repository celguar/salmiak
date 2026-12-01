using System;
using System.Collections.Generic;
using OpenTK.Graphics.OpenGL4;
using Salmiak.Core.IO;

namespace Salmiak.Rendering;

public sealed class TextureCache : IDisposable
{
    private readonly MpqManager _mpq;
    private readonly Dictionary<string, int> _cache = new(StringComparer.OrdinalIgnoreCase);
    private int _fallback = -1;

    public TextureCache(MpqManager mpq) => _mpq = mpq;

    // Getting a texture is the expensive half of bringing a tile in: the archive hands over
    // megabytes that are decrypted and decompressed here, and a whole texture's pixels are then
    // decoded block by block. Both are CPU, so a frame that fetches a tile's textures stops for
    // a tenth of a second each time the camera walks onto new ground. This is the same two-stage
    // door the doodad loader already uses: a loader thread reads and decodes the pixels far away
    // from the frame, and the frame only ever hands already-decoded pixels to the GPU, a few per
    // rendered frame. A texture that is still waiting reads as 0 and its chunk stays undrawn, which
    // is what streaming already looks like while a tile arrives.
    private readonly System.Collections.Concurrent.BlockingCollection<(string Path, byte[] Rgba, int W, int H)> _decoded = new();
    private readonly System.Collections.Concurrent.BlockingCollection<string> _paths = new();
    //The paths the loader thread was asked for and has not delivered yet, so nothing is queued twice.
    //Only the frame ever touches it, which is why a plain set is enough.
    private readonly System.Collections.Generic.HashSet<string> _asked = new(StringComparer.OrdinalIgnoreCase);
    private System.Threading.Thread? _loader;
    private bool _workerStop;
    //How many decoded textures may be waiting for a frame at once. A ground texture is a few MB of
    //pixels, so this is the difference between the map arriving and the map's pixels all being held.
    private const int DecodedCap = 16;

    // Asks the loader thread for a texture's pixels. True when this is the first ask, which is
    // what lets a caller count how many textures it still has waiting. A path that was already
    // uploaded or is already in flight is not queued again.
    public bool RequestDecode(string blpPath)
    {
        blpPath = blpPath.Replace('/', '\\');
        if (_cache.ContainsKey(blpPath)) return false;
        if (!_asked.Add(blpPath)) return false;
        try { _paths.Add(blpPath); }
        //The cache is being taken down, so there is nothing left to wait for: the caller falls back
        //to reading it where it stands, which is what it did before this door existed.
        catch { _asked.Remove(blpPath); return false; }
        EnsureLoader();
        return true;
    }

    // The uploaded texture, or 0 while its pixels are still on their way or waiting for the frame.
    public int TryGet(string blpPath)
    {
        blpPath = blpPath.Replace('/', '\\');
        return _cache.TryGetValue(blpPath, out int id) ? id : 0;
    }

    // Hands decoded pixels to the GPU, at most max of them, and says how many are left waiting.
    // Only the upload is left by the time this runs, so the cost is the texture's bytes crossing
    // to the card rather than the archive work that went before it.
    public int UploadPending(int max)
    {
        int left = _decoded.Count;
        if (left == 0) return 0;
        for (int i = 0; i < max && _decoded.TryTake(out var item, 0); i++)
        {
            var (path, rgba, w, h) = item;
            int id;
            try { id = w > 0 ? UploadRgba(rgba, w, h) : FallbackId(); }
            catch { id = FallbackId(); }
            _cache[path] = id;
            _asked.Remove(path);
        }
        return _decoded.Count;
    }

    // Textures whose pixels the loader thread has not handed over yet, and decoded pixels waiting
    // for a frame to upload them: both keep a cold load and the loading bar going.
    public int PixelsQueued => _decoded.Count;
    public int DecodesQueued => _asked.Count;

    public int Get(string blpPath)
    {
        blpPath = blpPath.Replace('/', '\\');
        if (_cache.TryGetValue(blpPath, out int id)) return id;
        try
        {
            using var s = _mpq.OpenFile(blpPath);
            var (rgba, w, h) = BlpReader.Decode(s);
            id = UploadRgba(rgba, w, h);
        }
        catch { id = FallbackId(); }
        _cache[blpPath] = id;
        return id;
    }

    public int GetOrUploadDecoded(string blpPath, byte[] rgba, int w, int h)
    {
        blpPath = blpPath.Replace('/', '\\');
        if (_cache.TryGetValue(blpPath, out int id)) return id;
        try { id = UploadRgba(rgba, w, h); }
        catch { id = FallbackId(); }
        _cache[blpPath] = id;
        return id;
    }

    public int UploadAlpha(byte[] alpha4096)
    {
        int id = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, id);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.R8, 64, 64, 0,
            PixelFormat.Red, PixelType.UnsignedByte, alpha4096);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
        return id;
    }

    public static void UpdateAlpha(int id, byte[] alpha4096)
    {
        GL.BindTexture(TextureTarget.Texture2D, id);
        GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, 64, 64,
            PixelFormat.Red, PixelType.UnsignedByte, alpha4096);
        GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
    }

    public static void UpdateAlphaRect(int id, byte[] alpha4096, int x, int y, int w, int h)
    {
        if (w <= 0 || h <= 0) return;
        GL.BindTexture(TextureTarget.Texture2D, id);
        GL.PixelStore(PixelStoreParameter.UnpackRowLength, 64);
        GL.PixelStore(PixelStoreParameter.UnpackSkipPixels, x);
        GL.PixelStore(PixelStoreParameter.UnpackSkipRows, y);
        GL.TexSubImage2D(TextureTarget.Texture2D, 0, x, y, w, h,
            PixelFormat.Red, PixelType.UnsignedByte, alpha4096);
        GL.PixelStore(PixelStoreParameter.UnpackRowLength, 0);
        GL.PixelStore(PixelStoreParameter.UnpackSkipPixels, 0);
        GL.PixelStore(PixelStoreParameter.UnpackSkipRows, 0);
    }

    public static void RegenMips(int id)
    {
        GL.BindTexture(TextureTarget.Texture2D, id);
        GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
    }

    //The stand-in texture, for a drawing that wants something bound while a real one is still on
    //its way. Same brown square the cache falls back to when a file cannot be read.
    public int FallbackId()
    {
        if (_fallback >= 0) return _fallback;
        var d = new byte[4 * 4 * 4];
        for (int i = 0; i < d.Length; i += 4) { d[i]=120; d[i+1]=90; d[i+2]=60; d[i+3]=255; }
        _fallback = UploadRgba(d, 4, 4);
        return _fallback;
    }

    private static int UploadRgba(byte[] rgba, int w, int h)
    {
        int id = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, id);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba, w, h, 0,
            PixelFormat.Rgba, PixelType.UnsignedByte, rgba);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.LinearMipmapLinear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
        GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
        return id;
    }

    // One loader is enough for this door: reading the archive already lines up behind the
    // manager's own gate, so a second reader would only wait for the first. The point of the
    // thread is that neither the read nor the decode happens inside a rendered frame.
    private void EnsureLoader()
    {
        if (_workerStop || _loader != null) return;
        _loader = new System.Threading.Thread(LoaderLoop)
        {
            IsBackground = true,
            Name = "TextureLoader",
            Priority = System.Threading.ThreadPriority.BelowNormal,
        };
        _loader.Start();
    }

    private void LoaderLoop()
    {
        try
        {
            //The queue is waited on rather than spun at, and waiting is the whole life of the thread:
            //it stays put while the window is open, so ground reached minutes later still gets read,
            //and it leaves once the cache is closed for adding.
            while (!_workerStop)
            {
                if (!_paths.TryTake(out var path, 200)) continue;
                //Decoded pixels are only held while the frames can still take them in. Asked for
                //ahead of the drawing, a whole map's ground would otherwise sit in memory at once,
                //so the reader waits for the uploads to catch up before opening another file.
                while (!_workerStop && _decoded.Count >= DecodedCap)
                    System.Threading.Thread.Sleep(20);
                if (_workerStop) break;

                byte[] rgba = [];
                int w = 0, h = 0;
                try
                {
                    using var s = _mpq.OpenFile(path);
                    (rgba, w, h) = BlpReader.Decode(s);
                }
                catch { }
                //A path that could not be read goes over as nothing: the frame gives it the fallback
                //and stops asking, which is what a broken path looked like before this door existed.
                _decoded.Add((path, rgba, w, h));
            }
        }
        catch (Exception) { }
    }

    public void Dispose()
    {
        _workerStop = true;
        _paths.CompleteAdding();
        foreach (var id in _cache.Values) GL.DeleteTexture(id);
        if (_fallback >= 0) GL.DeleteTexture(_fallback);
        _cache.Clear(); _fallback = -1;
        _asked.Clear();
        //The pixels still waiting for a frame are dropped: nothing is left to draw, so nothing is
        //left to hand over. They are bytes, not textures, so there is nothing on the card to free.
        while (_decoded.TryTake(out var _dropped, 0)) { }
    }
}
