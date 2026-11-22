using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Salmiak.Core.Formats;
using Salmiak.Core.IO;
using Salmiak.Rendering;

namespace Salmiak;

public partial class MainWindow
{
    //Shadow sidebar: replaces the map panel while the Shadows tool is active, exactly like the
    //asset drawer does for Doodads / WMOs / Textures. The mode radio (brush vs raycast bake)
    //sits on top, then the bake options, then the Bake button with its progress bar below it.
    private System.Windows.Controls.CheckBox? _shadowBrushRow, _shadowRayRow;
    private System.Windows.Controls.Button? _shadowBakeButton, _shadowBakeAllButton, _shadowCancelButton;
    private System.Windows.Controls.TextBlock? _shadowProgressText, _shadowHint;
    private System.Windows.Controls.Border? _shadowFill;
    private const double ShadowBarWidth = 168;
    private bool _shadowBusy;

    //Options are mirrored one way only: dragging a slider or ticking a box writes into the
    //viewport, and RefreshShadowOptions() paints the current viewport values back onto the
    //controls, so the sidebar can never disagree with what the next bake will use.
    private readonly List<(System.Windows.Controls.Slider Sl, System.Windows.Controls.TextBlock Head, string Name, int K)> _shSliders = new();
    private readonly List<(System.Windows.Controls.CheckBox Cb, int K)> _shChecks = new();
    private static readonly System.Windows.Media.Brush ShadowAccent =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2e, 0x6c, 0xc4));
    private static readonly System.Windows.Media.Brush ShadowTrack =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x36, 0x36, 0x3c));
    //A bake that landed is shown in green, but kept away from the pure (0,255,0) the theme uses
    //everywhere else: a full bar of acid green would read as a highlight rather than as a done
    //state, and it fights the blue of every other control on this sidebar.
    private static readonly System.Windows.Media.Brush ShadowDone =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4e, 0x8b, 0x57));
    //The dim colour a control takes while the soft pass is not reading it. The framework has no
    //disabled control state to ask for, so dim paint is what says "this knob does nothing now".
    private static readonly System.Windows.Media.Brush ShadowMuted =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x59, 0x59, 0x60));

    //The sun presets: each is the (height, rotation) pair this bake must be given to put its rays
    //along the direction the 1.12.1 client's own day-night tracks have its light coming from. The
    //client's lighting sun is (cos a sin p, sin a sin p, cos p) at 0x6d3b36 to 0x6d3b4f, the
    //direction light TRAVELS, with a the azimuth track 0xce8d90 (225° at all four keys, so the
    //bearing never changes over a day) and p the polar track 0xce8db0 (127° at 00:00 and 12:00,
    //110° at 06:00 and 18:00). Negating it puts the sun itself toward azimuth 45° and p - 90 above
    //the horizon. This bake traces along (cos H sin R, sin H, cos H cos R) in the same (X, Y,
    //height) space - the pair at GlViewport.TerrainBrush.cs:954 read back through the same axes -
    //so azimuth A and elevation e need H = asin(cos e sin A) and R = atan2(cos e cos A, sin e).
    //The integers below are the nearest pair to each, chosen by re-solving the angles they give
    //rather than by rounding the two numbers: 42 / 63 lands on 45.30° and 19.72°, 34 / 43 on
    //44.68° and 37.32°, 24 / 26 on 45.45° and 55.19°, all within about two thirds of a degree of
    //the track value they are named after.
    //Which way that is, in words, because the compass here is not the one a map reader expects:
    //on a north-up map the client's azimuth runs CLOCKWISE from +X to +Y, so 0° is west, 90° north,
    //180° east, 270° south, and +X itself is WEST. Azimuth 45° is therefore the north-west quarter,
    //the client's 225° of travel is toward the south-east, and every preset below puts the sun over
    //the north-west and runs shadows to the south-east. That is the direction the stock 1.12.1 MCSH
    //payloads were baked at, which is how the 29 / 33 default was recognised by eye against the
    //client's own maps - the pairs are NOT mirrored against it, only the words around them are.
    //Morning and Evening are the same pair because the client's own tracks say they are: its
    //polar is symmetric about 12:00 and 00:00, so 06:00 and 18:00 hold the light at the same
    //height, and its azimuth is one constant. There is exactly one low-sun shape in vanilla.
    //Night is not on the sun tracks at all - the stock MCSH is one static texture the client
    //samples whatever hour it is - so it uses the white moon instead, azimuth 0xce8d0c at 45°
    //and polar 0xce8d24 at 35°, which is the same bearing as the sun and a higher light.
    private readonly List<(System.Windows.Controls.CheckBox Cb, string Label, double Height, double Rotation)> _shPresets = new();

    //The options only the soft pass reads: softness, the hit limit, which layers are softened and
    //the size floor that sends a whole small model to the solid pass.
    private static bool ShSoftOnly(int k) => k == 4 || k == 5 || k == 7 || k == 8;
    private static bool ShSoftOnlyCheck(int k) => k == 8;

    private void BuildShadowPanel()
    {
        var col = new System.Windows.Controls.StackPanel();

        System.Windows.Controls.TextBlock Section(string text)
        {
            var t = new System.Windows.Controls.TextBlock
            {
                Text = text, Foreground = ShadowAccent, FontSize = 12,
                Margin = new Thickness(0, 8, 0, 2),
            };
            col.Children.Add(t);
            return t;
        }

        //The unit is not passed in: the line above each slider is printed by ShText, which knows that
        //a hit limit is meant as "8 of 9 rays" rather than as the bare number the thumb sits at.
        System.Windows.Controls.Slider Make(string label, int k, double min, double max)
        {
            double v = ShGet(k);
            //Painted dim straight away when the soft pass is off, so the sidebar reads the same way
            //RefreshShadowOptions paints it later.
            bool muted = ShSoftOnly(k) && _viewport != null && !_viewport.ShadowHighRes;
            var head = new System.Windows.Controls.TextBlock
            {
                Text = $"{label}: {ShText(k)}", Foreground = muted ? ShadowMuted : System.Windows.Media.Brushes.LightGray,
                FontSize = 11, Margin = new Thickness(0, 6, 0, 2),
            };
            var sl = new System.Windows.Controls.Slider
            {
                Minimum = min, Maximum = max, Value = v,
                Foreground = muted ? ShadowMuted : ShadowAccent, Margin = new Thickness(0, 0, 0, 2),
            };
            //A slider the soft pass is not reading stays put: the thumb is pushed back and only the
            //line above it prints the value a later soft bake would use, so a greyed control cannot
            //be changed behind the user's back.
            var inert = false;
            sl.ValueChanged += (_, ev) =>
            {
                if (inert) return;
                if (ShSoftOnly(k) && _viewport != null && !_viewport.ShadowHighRes)
                {
                    inert = true;
                    sl.Value = ShGet(k);
                    inert = false;
                }
                else
                    ShSet(k, ev.NewValue);
                head.Text = $"{label}: {ShText(k)}";
            };
            col.Children.Add(head);
            col.Children.Add(sl);
            _shSliders.Add((sl, head, label, k));
            return sl;
        }

        System.Windows.Controls.CheckBox MakeCheck(string label, int k)
        {
            bool muted = ShSoftOnlyCheck(k) && _viewport != null && !_viewport.ShadowHighRes;
            var cb = new System.Windows.Controls.CheckBox
            {
                Content = label, Foreground = muted ? ShadowMuted : System.Windows.Media.Brushes.White,
                IsChecked = ShcGet(k), Margin = new Thickness(0, 4, 0, 1),
            };
            cb.Click += (_, _) =>
            {
                //A dim box refuses the toggle rather than flipping and being repainted: its state is
                //only read by the soft pass, so clicking it while that pass is off must do nothing.
                if (ShSoftOnlyCheck(k) && _viewport != null && !_viewport.ShadowHighRes) { RefreshShadowOptions(); return; }
                ShcSet(k, !ShcGet(k));
                RefreshShadowOptions();
            };
            col.Children.Add(cb);
            _shChecks.Add((cb, k));
            return cb;
        }

        System.Windows.Controls.CheckBox MakeRadio(string label, bool brush)
        {
            var cb = new System.Windows.Controls.CheckBox
            {
                Content = label, Foreground = System.Windows.Media.Brushes.White,
                IsChecked = brush == (_viewport?.ShadowMode ?? false), Margin = new Thickness(0, 4, 0, 1),
            };
            cb.Click += (_, _) =>
            {
                if (_viewport == null) return;
                _viewport.SelectShadowMode(brush);
                _viewport.Focus();
            };
            col.Children.Add(cb);
            return cb;
        }

        //A sun preset is a radio, not a stored option: clicking it writes its angles straight into
        //the two sliders the bake reads, so the next bake is exactly that hour, and nothing about
        //the preset itself is remembered anywhere. Its tick is painted from the sliders instead of
        //owning state, which is why two of them can be lit at once when two hours ask for the same
        //pair of degrees, and why dragging a slider to a free angle puts every preset back out.
        System.Windows.Controls.CheckBox MakePreset(string label, double h, double r, string tip)
        {
            var cb = new System.Windows.Controls.CheckBox
            {
                Content = label, Foreground = System.Windows.Media.Brushes.White,
                IsChecked = AtPreset(h, r), Margin = new Thickness(0, 3, 0, 0), ToolTip = tip,
            };
            cb.Click += (_, _) =>
            {
                if (_viewport == null) return;
                _viewport.ShadowSunHeight = (float)h;
                _viewport.ShadowSunRotation = (float)r;
                //Repaints the two slider thumbs and heads, so the degrees the preset stands for are
                //the degrees the sidebar shows the bake will use.
                RefreshShadowOptions();
            };
            col.Children.Add(cb);
            _shPresets.Add((cb, label, h, r));
            return cb;
        }

        Section("Mode");
        _shadowBrushRow = MakeRadio("Brush - paint shadows", true);
        _shadowRayRow = MakeRadio("Raycast - bake chunks", false);

        Section("Shadow view");
        //Not a bake option: this is a display helper, so it sits with the mode row rather than with
        //the options that decide what the rays do. The plain Blizzard dimming is often too subtle to
        //tell where a bake starts and stops, and the violet wash makes it obvious without touching
        //the shadow data.
        MakeCheck("Highlight shadows (display only)", 7);

        Section("Bake options");
        MakeCheck("Doodad shadows (M2)", 0);
        MakeCheck("Alpha-test foliage", 1);
        MakeCheck("Skip transparent", 5);
        MakeCheck("Slopes block sun", 6);
        MakeCheck("Keep existing shadows", 4);

        //The hour the shadows are cast for, as far as the bake is concerned: the sun's two angles
        //are what decide where a shadow falls and how long it runs, so a preset is a shortcut to
        //the two sliders below it and nothing else. Ticking one writes its degrees into them.
        Section("Sun preset");
        MakePreset("Blizzlike - stock shadows", 29, 33,
            "29 / 33, which is the sun the shadows the stock 1.12.1 .adts already carry were cast by: about 45.5° of bearing and 47.2° of height, and on this compass 45° is the north-west quarter, so the sun is over the north-west and the stock shadows run to the south-east. Not a runtime number - the stock MCSH is baked offline - but it is what the client's maps already look like, and it is the closest pair of whole degrees to it. Shortest shadows of the set.");
        MakePreset("Morning 06:00", 42, 63,
            "42 / 63: the client's own lighting sun at 06:00, azimuth track 0xce8d90 at 225° of travel and polar track 0xce8db0 at 110°, so the light travels to the south-east and comes from a bearing of 45° - the north-west - at only 20° above the horizon. Longest shadows of the set, running to the south-east.");
        MakePreset("Noon 12:00", 34, 43,
            "34 / 43: the same tracks at 12:00, where the polar reaches its 127° key, so the light is at 37° above the horizon on the same 45° bearing - still over the north-west, shadows still to the south-east. The bearing never changes over a day, so only the length of the shadows moves.");
        MakePreset("Evening 18:00", 42, 63,
            "42 / 63, identical to Morning: 18:00 sits on the same 110° polar key as 06:00 and the azimuth is one constant all day, so the 1.12.1 client has exactly one low-sun shape - sun over the north-west, shadows running to the south-east - at 20° above the ground. Two ticks lit at once means the sliders are at that pair. Morning is the hour to ship for a long-shadow variant, and reusing it for evening is free.");
        MakePreset("Night - moon 00:00", 24, 26,
            "24 / 26: the white moon at 00:00 instead of the sun - azimuth track 0xce8d0c at 45°, polar track 0xce8d24 at 35° - so a light at 55° above the horizon on the same 45° bearing as everything else, which is over the north-west with shadows to the south-east. The sun tracks say nothing for night, and the stock client ships one static shadow map for all hours, so this is the honest night: nearly the blizzlike shape, slightly higher. Do not use the low-sun pair here.");

        Section("Sun & rays");
        Make("Sun height", 0, -80, 80);
        Make("Sun rotation", 1, 0, 360);
        Make("Max length", 2, 20, 600);
        Make("Alpha cutoff", 3, 0, 255);

        //Everything under this heading is read only by the soft pass, so it goes grey while Soft
        //shadows is off: the framework has no disabled control, and a dim brush plus a click that
        //refuses to write is what makes a control read as unused rather than as another knob.
        Section("Soft shadows");
        var cbSoft = MakeCheck("Soft shadows (slow)", 2);
        cbSoft.ToolTip = "Cast a small grid of rays across every texel instead of one ray at its middle, and shadow the texel only when enough of that grid hits something. This is what thins a tree crown to something near the shadow the client baked, at the cost of tracing samples x samples rays per texel.";
        Make("Softness", 4, 1, 8);
        var slLimit = Make("Hit limit", 5, 1, 64);
        slLimit.ToolTip = "How many of the Softness rays have to hit a see-through layer before the texel is shadowed. 3x means 3x3 = 9 rays, so 8 of 9 lets a single leaf hole through and matches the shadow the client has under a tree. The readout shows the limit the bake can reach, so a number past the ray count reads as the ray count.";
        var cbSeeThrough = MakeCheck("Soften see-through layers only", 8);
        cbSeeThrough.ToolTip = "On: the ray count above is asked only of the layers whose picture really has holes - leaves, a lattice, a torn banner. Bark, a slatted fence, a trunk or a crate is drawn from a picture with no holes in it, so it blocks light from a single ray the way a wall does and keeps a dense shadow. Off: every alpha-flagged layer goes through the ray count, which thins the shadow of every doodad that has leaves on it.";
        var slSolid = Make("Solid under", 7, 0, 12);
        slSolid.ToolTip = "A model or WMO group this small blocks light from a single ray whatever its textures are, because its shadow is only a couple of texels wide and a ray count there would only make it thinner. 0 leaves every model to the pass its textures ask for, which is what the see-through-only checkbox already decides by picture rather than by size. 2 yd is enough to give a small prop a solid shadow.";

        _shadowBakeButton = new System.Windows.Controls.Button
        {
            Content = "Bake Shadows", Foreground = System.Windows.Media.Brushes.White,
            Background = ShadowAccent, BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 3, 8, 4), Margin = new Thickness(0, 8, 0, 2),
            ToolTip = "Ray-bake the chunks you selected, or every edited tile when none are selected",
        };
        _shadowBakeButton.Click += (_, _) => BakeShadowNow();
        col.Children.Add(_shadowBakeButton);

        //The whole map next to the chunks: same settings, every tile the map's WDT promises rather
        //than the ones the view happens to hold. The walk costs one tile at a time, so it does not
        //have to hold a continent - and it is long enough that the bar under it has to be watched.
        _shadowBakeAllButton = new System.Windows.Controls.Button
        {
            Content = "Bake Whole Map", Foreground = System.Windows.Media.Brushes.White,
            Background = ShadowAccent, BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 3, 6, 4), Margin = new Thickness(0, 4, 0, 2),
            ToolTip = "Ray-bake every tile this map's WDT says exists, at the settings on this sidebar. Tiles are walked one at a time starting nearest the camera, so the bar counts chunks across the whole map. Long: a continent is thousands of chunks. Ctrl+Z does not undo a whole map - the export writes the tiles it landed.",
        };
        _shadowBakeAllButton.Click += (_, _) => BakeWholeMapNow();
        col.Children.Add(_shadowBakeAllButton);

        //The stop valve for a walk that is taking too long or has clearly stalled: the tiles that
        //already finished keep their shadows, only the tiles past there are left alone.
        _shadowCancelButton = new System.Windows.Controls.Button
        {
            Content = "Cancel Bake", Foreground = System.Windows.Media.Brushes.White,
            Background = ShadowTrack, BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 3, 6, 4), Margin = new Thickness(0, 4, 0, 2),
            ToolTip = "Stop the bake that is running or queued. The chunks the rays already settled are kept and exported; the rest of the map is left as it was. Press again while it is still winding down and it stops sooner.",
        };
        _shadowCancelButton.Click += (_, _) => CancelShadowNow();
        col.Children.Add(_shadowCancelButton);

        //Progress goes directly under the Bake button, so the thing that fills up sits at the place
        //that started it. The counter line is the one that stays readable while the bake walks the
        //chunks a few at a time between frames.
        _shadowProgressText = new System.Windows.Controls.TextBlock
        { Text = "", Foreground = System.Windows.Media.Brushes.LightGray, FontSize = 10 };
        _shadowFill = new System.Windows.Controls.Border
        {
            Width = 0, Height = 8, Background = ShadowAccent,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
        };
        var bar = new System.Windows.Controls.Border
        {
            Width = ShadowBarWidth, Height = 8, Background = ShadowTrack,
            CornerRadius = new CornerRadius(3), Child = _shadowFill,
            Margin = new Thickness(0, 4, 0, 6),
        };
        col.Children.Add(_shadowProgressText);
        col.Children.Add(bar);

        _shadowHint = new System.Windows.Controls.TextBlock
        {
            Text = "Chunks: click / Shift+drag, C = reset, Shift+C = whole tile. No chunks picked = every edited tile. A checked sun preset writes its degrees into the two sliders; the sliders stay free to drag. Dim controls are read only while Soft shadows is on.",
            Foreground = System.Windows.Media.Brushes.Gray, FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        };
        col.Children.Add(_shadowHint);

        ShadowSide.Child = col;
    }

    //Reads one bake option out of the viewport (index matches the order built above).
    private double ShGet(int k)
    {
        if (_viewport == null) return 0d;
        return (k switch
        {
            0 => _viewport.ShadowSunHeight,
            1 => _viewport.ShadowSunRotation,
            2 => _viewport.ShadowMaxDistance,
            3 => _viewport.ShadowAlphaThreshold,
            4 => _viewport.ShadowHighResSamples,
            5 => _viewport.ShadowHighResThreshold,
            _ => _viewport.ShadowSolidUnder,
        });
    }

    private string ShText(int k)
    {
        if (_viewport == null) return "";
        if (k == 5)
        {
            //Say what the bake can reach rather than what the thumb sits at: a limit past the ray
            //count asks for a hit that cannot happen, and printing it would read as a broken control.
            var n = Math.Clamp(_viewport.ShadowHighResSamples, 1, 8);
            var rays = n * n;
            var lim = Math.Clamp(_viewport.ShadowHighResThreshold, 1, rays);
            return $"{lim} of {rays} rays";
        }
        int v = k switch
        {
            0 => (int)_viewport.ShadowSunHeight,
            1 => (int)_viewport.ShadowSunRotation,
            2 => (int)_viewport.ShadowMaxDistance,
            3 => _viewport.ShadowAlphaThreshold,
            4 => _viewport.ShadowHighResSamples,
            5 => _viewport.ShadowHighResThreshold,
            _ => (int)Math.Round(_viewport.ShadowSolidUnder),
        };
        return k switch
        {
            0 => $"{v}°",  1 => $"{v}°",  2 => $"{v} yd",  3 => $"{v}",
            4 => $"{v}x",  _ => $"{v} yd",
        };
    }

    private void ShSet(int k, double v)
    {
        if (_viewport == null) return;
        switch (k)
        {
            case 0: _viewport.ShadowSunHeight = (float)v; break;
            case 1: _viewport.ShadowSunRotation = (float)v; break;
            case 2: _viewport.ShadowMaxDistance = (float)v; break;
            case 3: _viewport.ShadowAlphaThreshold = (int)v; break;
            case 4: _viewport.ShadowHighResSamples = (int)v; break;
            case 5: _viewport.ShadowHighResThreshold = (int)v; break;
            case 7: _viewport.ShadowSolidUnder = (float)v; break;
        }
    }

    private bool ShcGet(int k)
    {
        if (_viewport == null) return false;
        return (k switch
        {
            0 => _viewport.ShadowDoodads,
            1 => _viewport.ShadowAlphaTest,
            2 => _viewport.ShadowHighRes,
            4 => _viewport.ShadowKeepOld,
            5 => _viewport.ShadowSkipTransparent,
            6 => _viewport.ShadowTerrainBlocks,
            7 => _viewport.ShadowHighlight,
            _ => _viewport.ShadowSoftSeeThroughOnly,
        });
    }

    private void ShcSet(int k, bool v)
    {
        if (_viewport == null) return;
        switch (k)
        {
            case 0: _viewport.ShadowDoodads = v; break;
            case 1: _viewport.ShadowAlphaTest = v; break;
            case 2: _viewport.ShadowHighRes = v; break;
            case 4: _viewport.ShadowKeepOld = v; break;
            case 5: _viewport.ShadowSkipTransparent = v; break;
            case 6: _viewport.ShadowTerrainBlocks = v; break;
            case 7: _viewport.ShadowHighlight = v; break;
            case 8: _viewport.ShadowSoftSeeThroughOnly = v; break;
        }
    }

    //The hour the two sun sliders currently stand for, or "" when they sit at an angle no preset
    //offers. A bake says this in its opening message, which is the only place a long whole-map
    //walk's numbers can later be attributed to one variant rather than another once both are
    //exported under different names.
    private string PresetName()
    {
        for (int i = 0; i < _shPresets.Count; i++)
        {
            var p = _shPresets[i];
            if (AtPreset(p.Height, p.Rotation)) return p.Label;
        }
        return "";
    }

    //True when the two sun sliders currently sit at this preset's pair of whole degrees, which is
    //what the tick is painted from rather than from state of its own: a preset is a shortcut to
    //the sliders, not a mode the bake keeps, so the row of ticks can never claim an hour the next
    //bake would not cast for. Whole degrees is the resolution the readout prints.
    private bool AtPreset(double height, double rotation)
    {
        if (_viewport == null) return false;
        return (int)Math.Round(_viewport.ShadowSunHeight) == (int)height &&
               (int)Math.Round(_viewport.ShadowSunRotation) == (int)rotation;
    }

    //Paints the current viewport settings onto the sidebar controls.
    private void RefreshShadowOptions()
    {
        if (_viewport == null) return;
        //The soft-pass-only controls go dim while Soft shadows is off, which is how a control that
        //does nothing reads here: the framework has no disabled state to ask the control for.
        bool soft = _viewport.ShadowHighRes;
        for (int i = 0; i < _shSliders.Count; i++)
        {
            var (sl, head, name, k) = _shSliders[i];
            double v = ShGet(k);
            sl.Value = v;
            head.Text = $"{name}: {ShText(k)}";
            var muted = ShSoftOnly(k) && !soft;
            head.Foreground = muted ? ShadowMuted : System.Windows.Media.Brushes.LightGray;
            sl.Foreground = muted ? ShadowMuted : ShadowAccent;
        }
        for (int i = 0; i < _shChecks.Count; i++)
        {
            var (cb, k) = _shChecks[i];
            cb.IsChecked = ShcGet(k);
            var muted = ShSoftOnlyCheck(k) && !soft;
            cb.Foreground = muted ? ShadowMuted : System.Windows.Media.Brushes.White;
        }
        //The ticks follow the sliders rather than lead them: exactly the presets whose degrees the
        //sliders now hold are lit, so a free angle the user dragged to leaves every hour out, and
        //the one pair two hours share lights both of them, as their tooltips say it should.
        for (int i = 0; i < _shPresets.Count; i++)
        {
            var p = _shPresets[i];
            p.Cb.IsChecked = AtPreset(p.Height, p.Rotation);
        }
        if (_shadowBrushRow != null) _shadowBrushRow.IsChecked = _viewport.ShadowMode && !_viewport.BakeChunksMode;
        if (_shadowRayRow != null) _shadowRayRow.IsChecked = _viewport.BakeChunksMode;
    }

    //Empties the bar and puts it back in the sidebar's blue. Called straight from the click, before
    //the bake is even prepared: PrepareShadowBake only fires the viewport's own reset once the CPU
    //geometry copies are gathered, so without this a short bake would leave the previous bake's
    //green fill on screen for the whole preparation and the user could not tell a new one started.
    private void ResetShadowBar()
    {
        if (_shadowFill != null)
        {
            _shadowFill.Width = 0;
            _shadowFill.Background = ShadowAccent;
        }
        if (_shadowProgressText != null) _shadowProgressText.Text = "Baking shadows...";
    }

    //Swap the sidebar in/out; the asset drawer and the map panel own the same slot.
    private void UpdateShadowPanel()
    {
        if (_viewport == null || _shadowBusy) return;
        _shadowBusy = true;
        try
        {
            if (_viewport.CurrentTool == GlViewport.Tool.Shadow)
            {
                SidePanel.Visibility = Visibility.Collapsed;
                ShadowSide.Visibility = Visibility.Visible;
                RefreshShadowOptions();
            }
            else if (ShadowSide.Visibility == Visibility.Visible)
            {
                ShadowSide.Visibility = Visibility.Collapsed;
                SidePanel.Visibility = Visibility.Visible;
            }
        }
        finally { _shadowBusy = false; }
    }

    //Bakes straight from the sidebar: the picked chunks when any are selected, otherwise the tiles
    //touched since the last export, which keeps the brush submode useful without a scope picker.
    private void BakeShadowNow()
    {
        if (_viewport == null) return;
        if (_viewport.MapName == null) { Say("Bake shadows: open a terrain map first."); return; }
        int chunks = _viewport.BakedChunkCount;
        bool selected = chunks > 0;
        var scope = selected ? GlViewport.BakeScope.SelectedChunks : GlViewport.BakeScope.EditedTiles;
        //The bar goes empty and blue before anything else happens, so the click reads as a new bake
        //even when the rays finish too fast to watch: the green that is still on screen from the
        //previous bake would otherwise sit there through the whole preparation step.
        ResetShadowBar();
        //No blocking call here: the viewport render loop walks the bake a few chunks per frame, so
        //the window stays alive and the bar under the button fills up while the rays run.
        if (!_viewport.StartShadowBake(scope)) return;
        //The hour the rays are cast for is named in the line the bake starts on, so a run of
        //morning, noon and evening variants stays attributable once both have been exported.
        var hour = PresetName();
        var sh = (int)Math.Round(_viewport.ShadowSunHeight);
        var rot = (int)Math.Round(_viewport.ShadowSunRotation);
        var at = hour.Length > 0 ? $" at sun {sh}° / {rot}° = {hour}" : $" at sun {sh}° / {rot}°";
        Say(selected ? $"Ray-baking {chunks} chunk(s){at} - watch the bar under the button."
            : $"Ray-baking the edited tiles{at} - watch the bar under the button.");
        if (_shadowHint != null) _shadowHint.Text = "Baking, one chunk per slice - Ctrl+Z undoes when the bar is full.";
        //The chunk list is deliberately kept so the sun can be retuned and the same chunks rebaked.
    }

    //The whole map at the settings this sidebar holds: the viewport walks every tile the map's WDT
    //promises, one tile at a time, and the bar under the buttons counts chunks across all of them.
    private void BakeWholeMapNow()
    {
        if (_viewport == null) return;
        if (_viewport.MapName == null) { Say("Bake shadows: open a terrain map first."); return; }
        ResetShadowBar();
        if (!_viewport.StartShadowBake(GlViewport.BakeScope.WholeMap)) return;
        //Which variant this walk is, said while it is still on screen: several full-map bakes at
        //different sun angles are only separable afterwards if the walk names the angles it ran at.
        var hour = PresetName();
        var sh = (int)Math.Round(_viewport.ShadowSunHeight);
        var rot = (int)Math.Round(_viewport.ShadowSunRotation);
        var at = hour.Length > 0 ? $" at sun {sh}° / {rot}° = {hour}" : $" at sun {sh}° / {rot}°";
        Say($"Whole-map bake started{at} - this is every tile the map promises, so the bar counts chunks across the map. Cancel Bake stops it and keeps what landed. Export before starting the next variant: a new whole-map walk replaces the previous one's bits.");
        if (_shadowHint != null) _shadowHint.Text = "Whole map, tile by tile - the Cancel button stops the walk and keeps the tiles that finished.";
    }

    //Stops whatever bake is running or queued; the work already spent is kept.
    private void CancelShadowNow()
    {
        if (_viewport == null) return;
        if (!_viewport.CancelShadowBake()) { Say("Cancel bake: nothing is baking right now."); return; }
        Say("Cancel bake: the chunks already walked are kept, the rest are left alone. The bar stops where the rays did.");
    }
}
