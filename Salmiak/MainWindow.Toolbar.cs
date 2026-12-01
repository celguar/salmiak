using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using Salmiak.Core.Formats;
using Salmiak.Core.IO;
using Salmiak.Rendering;

namespace Salmiak;

public partial class MainWindow
{

    private readonly Dictionary<GlViewport.Tool, System.Windows.Controls.Button> _toolButtons = new();
    private static readonly System.Windows.Media.Brush ToolIdle =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x33, 0x33, 0x3a));
    private static readonly System.Windows.Media.Brush ToolActive =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2e, 0x6c, 0xc4));

    // The time-of-day slider and the hour it is set to live in the toolbar's DayPanel, which the
    // markup declares empty: the slider itself is made here because the other sliders in this app
    // are made here too, and making them anywhere else has never been tried.
    private System.Windows.Controls.Slider? _daySlider;

    private void BuildToolbar()
    {
        var tools = new (GlViewport.Tool Tool, string Label, string Tip)[]
        {
            (GlViewport.Tool.Navigate, "Nav",     "Navigate - no editing"),
            (GlViewport.Tool.Sculpt,   "Raise",   "Sculpt raise/lower  (Ctrl+E)\nLMB raise · Ctrl+LMB lower"),
            (GlViewport.Tool.Flatten,  "Flatten", "Flatten to first-clicked height  (Ctrl+F)"),
            (GlViewport.Tool.Smooth,   "Smooth",  "Smooth / blur  (Ctrl+B)"),
            (GlViewport.Tool.Noise,    "Noise",   "Noise / roughen  (Ctrl+K)"),
            (GlViewport.Tool.Delete,   "Holes",   "Delete terrain / punch holes  (Ctrl+H)"),
            (GlViewport.Tool.Shadow,   "Shadows", "Shadows - raycast bake chunks (Ctrl+I) or paint with the shadow brush (Ctrl+M)"),
            (GlViewport.Tool.Liquid,   "Liquids", "Liquids - select / place / re-level  (Ctrl+U)"),
            (GlViewport.Tool.Texture,  "Texture", "Texture paint  (Ctrl+T)"),
            (GlViewport.Tool.Doodad,   "Doodad",  "Place / edit doodads  (Ctrl+D)"),
            (GlViewport.Tool.Wmo,      "WMO",     "Place / edit WMOs  (Ctrl+W)"),
            (GlViewport.Tool.Flight,   "Taxi",    "Taxi mode - taxi paths, zeppelins, boats  (B)"),
            (GlViewport.Tool.Zone,     "Zones",   "Zone mode - inspect / paint chunk zones, create new zones  (Ctrl+A)"),
            (GlViewport.Tool.Npc,      "NPCs",    "Show creature spawns from the world database (view only)"),
            (GlViewport.Tool.Herb,     "Herbs",   "Show herb/mining-vein spawns from the world database (view only)"),
        };
        foreach (var (tool, label, tip) in tools)
        {
            if (tool == GlViewport.Tool.Texture)
                ToolbarPanel.Children.Add(new System.Windows.Controls.Border
                { Width = 1, Background = System.Windows.Media.Brushes.DimGray, Margin = new Thickness(5, 2, 5, 2) });
            var b = new System.Windows.Controls.Button
            {
                Content = label, Tag = tool, ToolTip = tip,
                Margin = new Thickness(2, 0, 2, 0), Padding = new Thickness(9, 3, 9, 3),
                Background = ToolIdle, Foreground = System.Windows.Media.Brushes.White,
                BorderThickness = new Thickness(0),
            };
            b.Click += (_, _) => { _viewport!.ActivateTool(tool); _viewport.Focus(); RefreshToolbar(); };
            _toolButtons[tool] = b;
            ToolbarPanel.Children.Add(b);
        }
        HelpText.Text = HelpSheet;
        WireDayControl();
        RefreshToolbar();
    }

    //The hour the scene is lit with sits on the toolbar rather than in a tool's sidebar: it is not
    //a bake option and it belongs to whatever the window is showing, so it is never hidden the way
    //the shadow sidebar is. Dragging it moves the sun and re-keys the zone's colour bands, and the
    //line beside it says the hour back in the clock the day-night tracks use, because that is the
    //one number that decides both.
    private void WireDayControl()
    {
        if (DayPanel == null) return;
        if (_daySlider == null)
        {
            _daySlider = new System.Windows.Controls.Slider
            { Width = 120, Minimum = 0, Maximum = 24, Value = 12, Foreground = ToolActive,
              ToolTip = "Time of day: the hour the sun leans at, and the hour the zone's own colours and fog are read at" };
            DayPanel.Children.Add(_daySlider);
            _daySlider.ValueChanged += (_, ev) =>
            {
                if (_viewport == null) return;
                _viewport.DayHour = (float)ev.NewValue;
                RefreshDayLight();
            };
        }
        RefreshDayLight();
    }

    //Paints the hour the viewport is lit with back onto the toolbar, so the readout can never
    //disagree with the sun and the zone colours the next frame will draw.
    private void RefreshDayLight()
    {
        if (DayText == null) return;
        float hour = _viewport?.DayHour ?? 12f;
        DayText.Text = $"Light: {ClockLabel(hour)}";
        if (_daySlider != null) _daySlider.Value = hour;
    }

    //The hour as the clock the day-night tracks key on: whole hours and minutes, wrapping at
    //midnight, which is the unit the zone's colour bands key their frames on.
    private static string ClockLabel(float hour)
    {
        int hh = (int)Math.Floor(hour) % 24;
        if (hh < 0) hh += 24;
        int mm = (int)Math.Round((hour - Math.Floor(hour)) * 60);
        if (mm > 59) { mm = 0; hh = (hh + 1) % 24; }
        return $"{hh}:{mm:00}";
    }

    private void RefreshToolbar()
    {
        if (_viewport == null || _toolButtons.Count == 0) return;
        RefreshDayLight();
        //The shadow sidebar runs first: when it leaves, it hands the panel slot back to the map
        //panel, and the drawers below then re-decide whether they own that slot. The liquid sidebar
        //goes last so that, while it is the tool that is active, it wins the slot outright.
        UpdateShadowPanel();
        UpdateDoodadDrawer();
        UpdateLiquidPanel();
        var cur = _viewport.CurrentTool;
        foreach (var (tool, btn) in _toolButtons)
            btn.Background = tool == cur ? ToolActive : ToolIdle;

        string name = cur switch
        {
            GlViewport.Tool.Navigate => "Navigate",     GlViewport.Tool.Sculpt => "Sculpt (raise/lower)",
            GlViewport.Tool.Flatten => "Flatten",       GlViewport.Tool.Smooth => "Smooth",
            GlViewport.Tool.Noise => "Noise",           GlViewport.Tool.Delete => "Delete / holes",
            GlViewport.Tool.Shadow => _viewport.BakeChunksMode ? "Shadows - raycast bake" : "Shadow brush",
            GlViewport.Tool.Liquid => "Liquids",
            GlViewport.Tool.Texture => "Texture paint",
            GlViewport.Tool.Doodad => "Doodads",        GlViewport.Tool.Wmo => "WMOs",
            GlViewport.Tool.Flight => "Taxi mode",      GlViewport.Tool.Npc => "NPC view",
            GlViewport.Tool.Zone => "Zone mode",   GlViewport.Tool.Herb => "Herb/Vein view",
            _ => cur.ToString(),
        };
        bool brushTool = cur is GlViewport.Tool.Sculpt or GlViewport.Tool.Flatten or GlViewport.Tool.Smooth
            or GlViewport.Tool.Noise or GlViewport.Tool.Delete or GlViewport.Tool.Shadow
            or GlViewport.Tool.Liquid or GlViewport.Tool.Texture;
        ToolHud.Text = brushTool
            ? $"{name}   ·   brush {_viewport.BrushRadius:F0}   str {_viewport.BrushStrength:F0}   {_viewport.BrushFalloff}"
            : name;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeMsg
    {
        public IntPtr Hwnd; public uint Message; public IntPtr WParam, LParam; public uint Time;
        public int X, Y;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PeekMessage(out NativeMsg msg, IntPtr hwnd, uint filterMin, uint filterMax, uint remove);

    private static void ArmHotkeySwallow(System.Windows.Controls.TextBox box, char key)
    {
        while (PeekMessage(out _, IntPtr.Zero, 0x0100, 0x0103, 1)) { }

        char upper = char.ToUpperInvariant(key);
        System.Windows.Input.TextCompositionEventHandler? h = null;
        h = (_, e) =>
        {
            bool held = (GetAsyncKeyState(upper) & 0x8000) != 0;
            if (held && e.Text.Length == 1 && char.ToUpperInvariant(e.Text[0]) == upper)
            {
                e.Handled = true;
                return;
            }
            box.PreviewTextInput -= h;
        };
        box.PreviewTextInput += h;
    }

    private void ToggleHelp() => HelpPopup.IsOpen = !HelpPopup.IsOpen;

    private void HelpOverlay_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        HelpPopup.IsOpen = false;

    private const string HelpSheet =
@"MODES
  Ctrl+E  Sculpt terrain         Ctrl+T  Texture paint
  Ctrl+D  Doodads                Ctrl+W  WMOs
  B       Taxi mode              Ctrl+A  Area-id paint
  Esc     Deselect / exit the current mode

SHADOWS
  Ctrl+I  enter/leave the Shadows tool (raycast: pick chunks to bake)
  the left sidebar then holds the bake options and the Bake button
   click a chunk = add it to the bake list   ·   Shift+drag = add a block of chunks
   C resets the list   ·   Shift+C = every chunk of the tile under the cursor
   Esc or Ctrl+I again leaves the tool   ·   the Bake button bakes what you picked
   shadows are traced against real WMO + M2 triangles; Ctrl+Z undoes one bake
   clicking chunks never sculpts: while the picker is open the brush stays off
   sun height 30° / rotation 34°, alpha 200 and a 250 yd reach match the retail client's own shadows
   water is not a blocker: lake beds and shorelines get the shadow their bank casts on them
   the bake runs chunk by chunk between frames, so the sidebar bar moves while it works
   Ctrl+M switches the tool to the freehand shadow brush (same sidebar)

SCULPT  (Ctrl+E)
  LMB raise   ·   Ctrl+LMB lower   ·   Ctrl+scroll  brush size
  middle-click  brush strength + falloff
  Ctrl+F Flatten   Ctrl+B Smooth   Ctrl+K Noise
  Ctrl+H Delete/holes (Ctrl+LMB fills back)
  Ctrl+M Shadow brush (paint baked shadow, Ctrl+LMB erase)
  Ctrl+J River/valley carve (click points, Enter carves)
  Ctrl+Q  doodads & WMOs follow the terrain

LIQUIDS  (Ctrl+U)
  click a liquid = select its whole body   ·   scroll = surface height (Shift coarse)
  Ctrl+N pick a liquid to place (preview follows cursor, click fills)   Del remove   Esc deselect
  the surface is one absolute height, not a fresh reading per click: the first click takes it from the
  terrain, every later click reuses it, so a river keeps one level even when the brush has to be clicked
  several times to reach the far end
  the left sidebar holds Create liquid (the 4 types), the level box (the height the next click writes),
  Set level (put that height over everything you selected), Level to cursor, Extend along bed (the
  surface walks the terrain until the bed rises above it), Keep each chunk's own height (off = one flat
  plane, which welds separately placed groups onto one level), Auto level (off = the box height rules
  every click), Join bodies across heights (off: the bed decides, so a neighbour at another height
  joins where the ground under their boundary is under water and a dam or a waterfall keeps its
  pool apart; on: every chunk of that liquid) and Flow past the brush (chunks the surface walks into
  straight after a click, 0 = brush only)

TEXTURE PAINT  (Ctrl+T)
  LMB paint (the texture's layer is found per chunk)   ·   Ctrl+LMB erase that texture
  X strip the texture's layer from the hovered chunk
  Shift+scroll base/blend   N pick texture   P pipette   I isolate layer   J dither
  Ctrl+G generate   Ctrl+R road   Ctrl+P slope auto-paint   Ctrl+L blend seam   Ctrl+C / Ctrl+V copy / paste

DOODADS (Ctrl+D)  /  WMOs (Ctrl+W)
  click select   ·   drag centre = move, rings = rotate, (doodad) scale
  N palette   ·   Del delete   ·   RMB menu/copy   ·   armed: LMB place, PgUp/PgDn lift, O collide
  R random yaw   L align to ground

FLIGHT PATHS  (B)
  click a path   ·   drag waypoints   ·   N new route (name/cost/mount)   ·   middle-click edit a node
  drawing: MMB = waypoint at camera   ·   Enter = finish

CAMERA   WASD move · E/Space up · Q down · RMB look · scroll = speed
VIEW     F wireframe · G debug view · T doodads on/off · Y WMOs on/off · M minimap · Ctrl+Shift+P screenshot to clipboard
EDIT     Ctrl+Z undo · Ctrl+Y (or Ctrl+Shift+Z) redo · Ctrl+S save · Ctrl+O load
LOG      Log button in the status bar: every message this session made, newest first, scrollable (×N = repeats in a row)
HELP     F1  toggle this sheet";
}
