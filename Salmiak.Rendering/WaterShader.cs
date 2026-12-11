using System;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace Salmiak.Rendering;

// A liquid's surface is the one thing in the world drawn from a whole set of frames rather than
// from a single texture, and it is drawn the same way wherever it lies: over the ground's tiles
// and over a model's own liquid grid alike. The program is therefore one program shared by both,
// and this class is where it lives - the shader, the stack of one black layer that a set with no
// frames yet reads, and the pair of uploads every frame makes of it before any surface is drawn.
//
// The client keeps the two apart only in where the surface sits and what tints it: a map object's
// liquid is a grid of cells rather than a mesh of triangles, and its water is lit by the same deep
// river colour and the same sheen at the same shininess of 6.0 the lake water gets, so one program
// draws both and the vertex says which frames it reads.
public sealed class WaterShader : IDisposable
{
    // The four frame sets bind above the units a ground's own pass holds its textures on, so the
    // water keeps its stacks for as long as it lives and not only until the next tile rebinds a
    // low unit.
    public const int Unit = 8;

    private int _program, _blank;
    private readonly int[] _uSet = new int[4];
    private readonly int[] _uTex = new int[4];

    // The program itself is handed out because the ground's pass draws with it and then leaves
    // its own textures bound: the driver is free to keep a program live past the draw, so the
    // surface pass binds it by hand rather than through SetScene.
    public int Program => _program;

    // The frames run on real time, which is the game's own animtime: about sixteen of them to the
    // second, and every liquid in a view cycles in step because the clock starts with the program.
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    public int UMvp, UModel, UCamPos, UAnimTime, USunDir, USpec, UNormal;
    public int UFogColor, UFogRange, UFogRate, UHighlight;
    public int URiverLight, URiverDark, UOceanLight, UOceanDark;

    public WaterShader()
    {
        int vs = Compile(ShaderType.VertexShader, Vert), fs = Compile(ShaderType.FragmentShader, Frag);
        _program = GL.CreateProgram();
        GL.AttachShader(_program, vs); GL.AttachShader(_program, fs); GL.LinkProgram(_program);
        GL.DetachShader(_program, vs); GL.DetachShader(_program, fs);
        GL.DeleteShader(vs); GL.DeleteShader(fs);

        UMvp         = GL.GetUniformLocation(_program, "uMVP");
        UModel       = GL.GetUniformLocation(_program, "uModel");
        UCamPos      = GL.GetUniformLocation(_program, "uCamPos");
        UAnimTime    = GL.GetUniformLocation(_program, "uAnimTime");
        USunDir      = GL.GetUniformLocation(_program, "uSunDir");
        USpec        = GL.GetUniformLocation(_program, "uSpec");
        UNormal      = GL.GetUniformLocation(_program, "uNormal");
        UFogColor    = GL.GetUniformLocation(_program, "uFogColor");
        UFogRange    = GL.GetUniformLocation(_program, "uFogRange");
        UFogRate     = GL.GetUniformLocation(_program, "uFogRate");
        UHighlight   = GL.GetUniformLocation(_program, "uHighlight");
        URiverLight  = GL.GetUniformLocation(_program, "uRiverLight");
        URiverDark   = GL.GetUniformLocation(_program, "uRiverDark");
        UOceanLight  = GL.GetUniformLocation(_program, "uOceanLight");
        UOceanDark   = GL.GetUniformLocation(_program, "uOceanDark");
        for (var k = 0; k < 4; k++)
        {
            // One uniform per kind rather than an array of them: the four sets are already named
            // one at a time in the fragment because a sampler cannot be picked by a number only
            // learned at run time, and the pair of frames and motion follows the same shape.
            _uSet[k] = GL.GetUniformLocation(_program, "uSet" + k);
            _uTex[k] = GL.GetUniformLocation(_program, "uTex" + k);
        }
    }

    // Everything every liquid in the frame shares: where the eye is, the clock the frames run on,
    // the sun and the sheen strength, the zone's four water colours and the fog band. The model
    // matrix is left to the caller, which is the one thing a view with instances has to say for
    // itself; the ground's water sets it to nothing at all.
    public void SetScene(Camera camera, float aspect, bool highlight)
    {
        var mvp = camera.View * camera.Projection(aspect);
        GL.UseProgram(_program);
        GL.UniformMatrix4(UMvp, false, ref mvp);
        var camPos = camera.Position;
        GL.Uniform3(UCamPos, ref camPos);
        var fog = SceneEnv.HorizonColor;
        GL.Uniform3(UFogColor, ref fog);
        GL.Uniform2(UFogRange, SceneEnv.FogStart, SceneEnv.FogEnd);
        GL.Uniform1(UFogRate, SceneEnv.FogRate);
        GL.Uniform1(UHighlight, highlight ? 1 : 0);
        GL.Uniform1(UAnimTime, (float)_clock.ElapsedMilliseconds);
        // The scene's own sun and sheen strength, the same pair the ground's pass is handed: a sea
        // lit by the zone is lit by the zone the hills are, only at the water's wider shininess.
        var sun = Lighting.SunDir;
        GL.Uniform3(USunDir, ref sun);
        GL.Uniform1(USpec, SceneEnv.Specular);
        // The ground's water lies in the world with its up straight up, so that is the normal the
        // sheen reads by default; a model's own liquid is the one that has a plane to say otherwise.
        GL.Uniform3(UNormal, 0f, 1f, 0f);
        GL.Uniform4(URiverLight, SceneEnv.WaterLightColor);
        GL.Uniform4(URiverDark, SceneEnv.WaterDarkColor);
        GL.Uniform4(UOceanLight, SceneEnv.OceanLightColor);
        GL.Uniform4(UOceanDark, SceneEnv.OceanDarkColor);
    }

    // The frame sets the water in this view reads, asked for once per kind the view actually has
    // in it, so a map with no sea in it never pays for reading the sea's thirty frames. A set
    // whose frames are still on their way keeps the blank stack, which is water at only its zone's
    // tint: what the surface will be once its frames land.
    public void SetSets(int kinds, LiquidTextures? liquids)
    {
        var blank = Blank();
        for (var k = 0; k < 4; k++)
        {
            var (array, frames, animU, animV) = (kinds & (1 << k)) != 0 && liquids != null
                ? liquids.Get(k)
                : (0, 1, 0f, 0f);
            // Until its frames land there is only the blank layer to read, so the loop has to stay
            // on it: a layer past the stack is not something the card can answer for.
            GL.Uniform4(_uSet[k], array != 0 ? frames : 1, animU, animV, 0f);
            BindArray(Unit + k, array != 0 ? array : blank);
            GL.Uniform1(_uTex[k], Unit + k);
        }
    }

    // The surface blends over whatever lies behind it and writes no depth, which is why its
    // waterline is where the geometry meets the plane rather than a hard silhouette.
    public void Begin()
    {
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        GL.DepthMask(false);
    }

    public void End()
    {
        GL.DepthMask(true);
        GL.Disable(EnableCap.Blend);
    }

    private void BindArray(int unit, int texId)
    {
        // A liquid's frames bind as a stack, which is a different binding from the one the ground's
        // units sit on: a sampler2DArray takes its texture from the array binding, and a texture
        // bound to the flat one would leave it reading nothing at all.
        GL.ActiveTexture(TextureUnit.Texture0 + unit);
        GL.BindTexture(TextureTarget.Texture2DArray, texId);
    }

    // A stack of one black layer, for a set a view wants but has nothing to hand yet: the sampler
    // still has to read a texture, and black is the texel that adds nothing to the zone's own
    // water, so a liquid whose frames are still on their way shows as the water it will be anyway.
    private int Blank()
    {
        if (_blank != 0) return _blank;
        byte[] d = [0, 0, 0, 255];
        _blank = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2DArray, _blank);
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
        return _blank;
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
        if (_blank != 0) GL.DeleteTexture(_blank);
        _blank = 0;
        if (_program != 0) GL.DeleteProgram(_program);
        _program = 0;
    }

    // A liquid is not one texture but a whole set of frames, and the vertex says which set it
    // reads by the kind it is shaded as. The set's own motion and its frame count come from the
    // LiquidType table, and the frame is the one the game's own animtime lands on, about
    // sixteen to the second (noggit's liquid_vert.glsl). The uv is what the surface reads at:
    // lake and sea keep the map's own grid and get their motion from the frames alone, while
    // lava and slime slide their frames across the surface, one full repeat over 2.88 seconds.
    private const string Vert = """
        #version 330 core
        layout(location=0) in vec3 aPos;
        layout(location=1) in float aKind;
        layout(location=2) in float aDepth;
        layout(location=3) in vec2 aUv;
        uniform mat4 uMVP;
        uniform mat4 uModel;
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
            // The sheen and the fog both need the place the eye looks from, and a model's liquid
            // is laid out in the model's own space rather than the world's, so the world position
            // is taken through the model rather than read off the vertex.
            vWorld = (uModel * vec4(aPos, 1.0)).xyz;
            vDist = length(vWorld - uCamPos);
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
    private const string Frag = """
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
        uniform vec3 uNormal;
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
                // between the light and the dark of the pair by how deep the surface is at the
                // point, and the alpha of that mix is what says how much of the bottom shows
                // through.
                vec4 tint = mix(vKind == 1 ? uOceanLight : uRiverLight,
                                vKind == 1 ? uOceanDark : uRiverDark, vDepth);
                col = vec4(clamp(texel + tint, 0.0, 1.0).rgb, tint.a);

                // Sea and lake are the only liquids the client lights, and it hands them a sheen
                // of their own: its water pass sets the specular material white at a shininess of
                // 6.0 against the 20 its ground settles on, so the gloss spreads far wider than a
                // hillside's and reads as the game's own path of glare over the water. A map
                // object's water is handed the same pair, and its own plane's normal taken through
                // the instance, so the two waters glare together rather than at two strengths.
                vec3 N = normalize(uNormal);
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
}