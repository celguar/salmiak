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

public partial class MainWindow : Window
{
    private GlViewport? _viewport;
    private MpqManager? _mpq;
    private string _wowDataPath = string.Empty;

    public static string AppVersion
    {
        get { var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version; return v == null ? "" : $"{v.Major}.{v.Minor}"; }
    }

    public MainWindow()
    {
        InitializeComponent();
        Title = $"Salmiak {AppVersion}";
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _viewport = new GlViewport();
        GlHost.Child = _viewport;
        _viewport.CameraUpdated += pos =>
            Dispatcher.Invoke(() => CamText.Text = $"X:{pos.X:F0} Y:{pos.Y:F0} Z:{pos.Z:F0}");
        _viewport.DebugModeChanged += name =>
            Dispatcher.Invoke(() => DebugText.Text = $"View: {name}  (G)");
        //A live readout of how much of the map is streamed in: the count climbs while you travel,
        //so it gets the status bar only and never joins the message log.
        _viewport.TileCountChanged += n =>
            Dispatcher.Invoke(() => Status($"{n} tiles loaded"));
        _viewport.LoadingChanged += loading =>
            Dispatcher.Invoke(() => LoadingText.Visibility =
                loading ? Visibility.Visible : Visibility.Collapsed);
        //A cold load is counted, not guessed at, so the bar the viewport is drawing and this
        //readout agree: the percent says how much of the view has arrived, which is what tells the
        //user the app is still opening rather than sitting still on a half-built map.
        _viewport.LoadProgress += (done, total) => Dispatcher.Invoke(() =>
            LoadingText.Text = total > 0 ? $"Loading {done}%" : "Loading tiles...");
        _viewport.HudChanged += UpdateHud;
        _viewport.ModeChanged += _ => Dispatcher.Invoke(RefreshToolbar);
        _viewport.HelpToggled += () => Dispatcher.Invoke(ToggleHelp);
        _viewport.BrushRadiusChanged += _ => Dispatcher.Invoke(RefreshToolbar);
        _viewport.OpenDoodadPalette += () => Dispatcher.BeginInvoke(FocusDoodadDrawer);
        _viewport.OpenWmoPalette += () => Dispatcher.BeginInvoke(FocusDoodadDrawer);
        _viewport.OpenFlightPathWizard += () => Dispatcher.BeginInvoke(ShowNewFlightPathWizard);
        _viewport.NpcModeEntered += () => Dispatcher.BeginInvoke(LoadNpcSpawns);
        _viewport.HerbModeEntered += () => Dispatcher.BeginInvoke(LoadHerbSpawns);
        _viewport.OpenNewZoneWizard += () => Dispatcher.BeginInvoke(ShowNewZoneWizard);
        _viewport.NpcSelected += s => Dispatcher.BeginInvoke(() => LoadNpcPatrol(s));

        _viewport.SaveRequested += () => Dispatcher.BeginInvoke(() => SaveEdits_Click(this, new RoutedEventArgs()));
        _viewport.LoadRequested += () => Dispatcher.BeginInvoke(() => LoadEdits_Click(this, new RoutedEventArgs()));
        _viewport.CameraSpeedChanged += s => Dispatcher.Invoke(() => SpeedText.Text = $"Speed: {s:F0}");
        _viewport.FlightPathsChanged += on => Dispatcher.Invoke(() => FlightPathsMenu.IsChecked = on);
        _viewport.Notify += msg => Dispatcher.Invoke(() => Say(msg));
        _viewport.OpenGeneratePicker += () => Dispatcher.BeginInvoke(ShowGeneratePicker);

        // Wire up the loading stats checkbox
        LoadingStatsMenu.IsChecked = false; // Default: off (hidden)
        _viewport.ReportPhase = false;

        _viewport.OpenAreaPicker += () => Dispatcher.BeginInvoke(ShowAreaIdPicker);
        _viewport.OpenRoadPicker += () => Dispatcher.BeginInvoke(ShowRoadPicker);
        _viewport.OpenAutoPaintPicker += () => Dispatcher.BeginInvoke(ShowAutoPaintPicker);
        _viewport.OpenRiverPicker += () => Dispatcher.BeginInvoke(ShowRiverPicker);
        _viewport.OpenLiquidPicker += () => Dispatcher.BeginInvoke(ShowLiquidPicker);
        _viewport.OpenTexturePicker += () => Dispatcher.BeginInvoke(FocusDoodadDrawer);
        _viewport.OpenBlendSettings += () => Dispatcher.BeginInvoke(ShowBlendSettings);

        //Shadow sidebar progress: BeginInvoke, because a bake runs on the viewport thread and must
        //not block on the window's dispatcher while it waits for its chunk workers.
        _viewport.ShadowBakeProgressReset += () => Dispatcher.BeginInvoke(ResetShadowBar);
        //The gather costs up to a second and owns no chunk, so it gets its own label: an emptied bar
        //reading "Preparing models" cannot be mistaken for a bake that just finished green.
        _viewport.ShadowBakePreparing += () => Dispatcher.BeginInvoke(() =>
        {
            if (_shadowProgressText != null) _shadowProgressText.Text = "Preparing models...";
        });
        _viewport.ShadowBakeProgress += (done, total) => Dispatcher.BeginInvoke(() =>
        {
            if (total <= 0) return;
            if (_shadowFill != null)
            {
                _shadowFill.Width = Math.Clamp(done * ShadowBarWidth / total, 0d, ShadowBarWidth);
                //The last event of a bake always lands with done == total, so the bar turning green
                //is the bake being over, and nothing else repaints it afterwards.
                _shadowFill.Background = done >= total ? ShadowDone : ShadowAccent;
            }
            if (_shadowProgressText != null) _shadowProgressText.Text = done >= total
                ? $"Baked {done} of {total} chunks"
                : $"{done}/{total} chunks";
        });

        BuildToolbar();
        BuildDoodadDrawer();
        BuildShadowPanel();
        BuildLiquidPanel();
        SpeedText.Text = $"Speed: {_viewport.CameraSpeed:F0}";

        var saved = Properties.Settings.Default.WoWDataPath;
        if (!string.IsNullOrEmpty(saved) && Directory.Exists(saved))
            TryOpenDirectory(saved);
    }

    private string? _hudPaintShown;

    private void UpdateHud(GlViewport.HudState hud)
    {
        HudLoadingWash.Visibility = hud.Loading ? Visibility.Visible : Visibility.Collapsed;
        HudLoading.Visibility = hud.Loading ? Visibility.Visible : Visibility.Collapsed;

        HudBanner.Visibility = hud.Banner.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (hud.Banner.Length > 0)
        {
            HudBanner.Text = hud.Banner;
            HudBanner.Foreground = new System.Windows.Media.SolidColorBrush(hud.BannerColor);
        }
        HudBannerSub.Visibility = hud.BannerSub.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (hud.BannerSub.Length > 0)
        {
            HudBannerSub.Text = hud.BannerSub;
            HudBannerSub.Foreground = new System.Windows.Media.SolidColorBrush(hud.BannerSubColor);
        }

        HudLayers.Visibility = hud.LayerInfo.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (hud.LayerInfo.Length > 0) HudLayers.Text = hud.LayerInfo;

        HudPaint.Visibility = hud.PaintTexturePath != null ? Visibility.Visible : Visibility.Collapsed;
        if (hud.PaintTexturePath != null)
        {
            HudPaintName.Text = hud.PaintName;
            HudPaintSub.Text = hud.PaintSub;
            if (!string.Equals(_hudPaintShown, hud.PaintTexturePath, StringComparison.OrdinalIgnoreCase))
            {
                _hudPaintShown = hud.PaintTexturePath;
                HudPaintImg.Source = GetTextureThumb(hud.PaintTexturePath);
            }
        }

        HudCoords.Visibility = hud.Coords.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (hud.Coords.Length > 0) HudCoords.Text = hud.Coords;

        HudHelp.Visibility = hud.Help.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (hud.Help.Length > 0) HudHelp.Text = hud.Help;

        HudStats.Text = hud.Stats;
    }

    private void LoadingStats_Click(object? sender, RoutedEventArgs e)
    {
        _viewport.ReportPhase = LoadingStatsMenu.IsChecked;
    }

    private Action? _drawerRefresh;

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        _viewport?.Dispose();
        _mpq?.Dispose();
    }
}
