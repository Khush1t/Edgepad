// Edgepad for Windows: tray icon, Fluent flyout (a live trackpad), and a Windows 11–style level pop-up.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using WinUI = Windows.UI.ViewManagement;

namespace Edgepad;

public static class Program
{
    [STAThread]
    static void Main()
    {
        using var single = new Mutex(true, "Edgepad.SingleInstance", out bool first);
        if (!first)
        {
            MessageBox.Show("Edgepad is already running.\n\nClick its icon in the system tray (the ^ next to the clock).", "Edgepad");
            return;
        }
        Log.Start();
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error(e.ExceptionObject);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) => { Log.Error(e.Exception); e.Handled = true; };
#pragma warning disable WPF0001 // Fluent theme following Windows light/dark
        app.ThemeMode = ThemeMode.System;
#pragma warning restore WPF0001
        var core = new Core();
        if (!Environment.GetCommandLineArgs().Contains("--startup")) // opened by hand: show the panel; at sign-in: stay in the tray
            app.Dispatcher.BeginInvoke(core.OpenPanel, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        app.Run();
    }
}

public readonly record struct Activity(Zone Zone, string Glyph, double? Value, string? Text);

/// Wires touchpad → gestures → actions, and owns the tray icon, flyout and pop-up.
public sealed class Core
{
    public readonly Settings S = Settings.Load();
    public event Action<List<(double X, double Y)>>? Touches;
    public event Action<Activity>? Activity;
    readonly Touchpad pad = new();
    readonly GestureEngine engine = new();
    readonly Hud hud = new();
    readonly Flyout flyout;
    readonly Forms.NotifyIcon tray;
    bool locked, asleep;
    double level, seekOffset;
    double? seekBase;
    bool seekDone;
    int seekToken;

    public Core()
    {
        flyout = new Flyout(this);
        pad.Frame += OnFrame;
        SystemEvents.SessionSwitch += (_, e) =>
        {
            if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock) { locked = e.Reason == SessionSwitchReason.SessionLock; Refresh(); }
        };
        SystemEvents.PowerModeChanged += (_, e) =>
        {
            if (e.Mode != PowerModes.StatusChange) { asleep = e.Mode == PowerModes.Suspend; Refresh(); }
        };
        Refresh();
        tray = new Forms.NotifyIcon { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!), Text = "Edgepad", Visible = true };
        tray.MouseUp += (_, e) => { if (e.Button == Forms.MouseButtons.Left) flyout.Toggle(); };
        tray.ContextMenuStrip = new Forms.ContextMenuStrip();
        tray.ContextMenuStrip.Items.Add("Quit Edgepad", null, (_, _) => Quit());
    }

    public bool Listening => pad.Listening;
    public bool TouchpadFound => pad.Found;
    public void OpenPanel() => flyout.Toggle();
    /// Listen only while enabled, unlocked and awake; stopped input costs no battery.
    public void Refresh() => pad.Listen(S.Enabled && !locked && !asleep);
    public void Quit() { tray.Visible = false; pad.Listen(false); Application.Current.Shutdown(); }

    void OnFrame(List<(double X, double Y)> fingers, double t)
    {
        if (flyout.IsVisible) Touches?.Invoke(fingers);
        bool typing = false;
        if (!engine.Down)
        {
            if (fingers.Count == 0) return;
            engine.EdgeWidth = S.EdgeWidth; // read once per touch
            typing = S.TypingGuard && t - pad.LastKeyDown < 1;
        }
        foreach (var e in engine.Feed(fingers, t, typing)) Run(e);
    }

    void Run(GestureEvent e)
    {
        switch (e.Kind, e.Zone)
        {
            case (Kind.SlideBegan, Zone.Left): level = Sys.Brightness ?? 0; break;
            case (Kind.SlideBegan, Zone.Right): level = Sys.Volume ?? 0; break;
            case (Kind.SlideBegan, Zone.Bottom) when S.MediaEdge:
                (seekBase, seekOffset, seekDone) = (null, 0, false);
                StartSeek(++seekToken);
                break;
            case (Kind.Slide, Zone.Bottom) when S.MediaEdge:
                seekOffset += e.Value * 90 * S.Sensitivity;
                Show(Zone.Bottom, seekOffset < 0 ? "\uE892" : "\uE893", text: $"{seekOffset:+0;-0} sec");
                break;
            case (Kind.Slide, Zone.Left or Zone.Right):
                level = Math.Clamp(level + e.Value * S.Sensitivity, 0, 1);
                SetLevel(e.Zone, level);
                break;
            case (Kind.SlideEnded, Zone.Bottom):
                seekDone = true;
                ApplySeek();
                break;
            case (Kind.DoubleTap, Zone.Bottom) when S.MediaEdge:
                var media = e.Value < 1 / 3.0 ? SlotAction.PreviousTrack : e.Value < 2 / 3.0 ? SlotAction.PlayPause : SlotAction.NextTrack;
                media.Run(null);
                Show(Zone.Bottom, media.Glyph(), text: media.Title());
                break;
            case (Kind.DoubleTap, var z) when z != Zone.Bottom && S.Action(z) != SlotAction.None:
                var text = S.Action(z).Run(S.Apps.GetValueOrDefault(z));
                Show(z, S.Action(z).Glyph(), text: text ?? S.Title(z));
                break;
        }
    }

    /// Brightness (left edge) or volume (right edge), from a gesture or the flyout's rails.
    public void SetLevel(Zone z, double v)
    {
        if (z == Zone.Left) Sys.SetBrightness(v); else Sys.SetVolume(v);
        Show(z, z == Zone.Left ? "\uE706" : v == 0 ? "\uE74F" : "\uE767", v);
    }

    void Show(Zone z, string glyph, double? value = null, string? text = null)
    {
        var a = new Activity(z, glyph, value, text);
        Activity?.Invoke(a);
        if (!flyout.IsVisible) hud.Show(a); // the open flyout shows it instead
    }

    async void StartSeek(int token) // the position lookup is async; apply once the gesture has ended too
    {
        var position = await Sys.NowPlaying();
        if (token != seekToken) return;
        if (position == null) { Show(Zone.Bottom, "\uE768", text: "Nothing playing"); return; }
        seekBase = position;
        if (seekDone) ApplySeek();
    }

    void ApplySeek()
    {
        if (seekBase is not double b || !seekDone || seekOffset == 0) return;
        _ = Sys.Seek(Math.Max(0, b + seekOffset));
        seekBase = null;
    }
}

/// Windows light/dark and accent colour, read live.
public static class Theme
{
    static readonly WinUI.UISettings ui = new();
    public static bool Dark => ui.GetColorValue(WinUI.UIColorType.Background).R < 128;
    public static Color Accent { get { var c = ui.GetColorValue(WinUI.UIColorType.Accent); return Color.FromRgb(c.R, c.G, c.B); } }
    public static Color Ink => Dark ? Colors.White : Colors.Black;
    public static SolidColorBrush Brush(Color c, double alpha = 1) => new(Color.FromArgb((byte)(alpha * 255), c.R, c.G, c.B));
    public static readonly FontFamily Icons = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    public static bool Animate => SystemParameters.ClientAreaAnimation; // false when "Animation effects" is off

    /// Borderless window with the system acrylic backdrop and rounded corners (solid fallback on Windows 10).
    public static void Glass(Window w)
    {
        var h = new WindowInteropHelper(w).Handle;
        HwndSource.FromHwnd(h).CompositionTarget.BackgroundColor = Colors.Transparent;
        int dark = Dark ? 1 : 0, round = 2, acrylic = 3;
        DwmSetWindowAttribute(h, 20, ref dark, 4);
        DwmSetWindowAttribute(h, 33, ref round, 4);
        w.Background = DwmSetWindowAttribute(h, 38, ref acrylic, 4) == 0 ? Brushes.Transparent : Brush(Dark ? Color.FromRgb(32, 32, 32) : Color.FromRgb(243, 243, 243));
    }
    public static void Borderless(Window w)
    {
        w.WindowStyle = WindowStyle.None; w.ResizeMode = ResizeMode.NoResize; w.ShowInTaskbar = false; w.Topmost = true;
        System.Windows.Shell.WindowChrome.SetWindowChrome(w, new System.Windows.Shell.WindowChrome { GlassFrameThickness = new Thickness(-1), CaptionHeight = 0, ResizeBorderThickness = new Thickness(0) });
        w.FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        w.SizeToContent = SizeToContent.WidthAndHeight;
    }
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}

/// Windows 11–style level pop-up above the taskbar.
sealed class Hud : Window
{
    readonly DispatcherTimerLite hide;
    public Hud()
    {
        Theme.Borderless(this);
        ShowActivated = false; Focusable = false; IsHitTestVisible = false;
        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle; // click-through, never focused, not in Alt+Tab
            SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x08000000 | 0x20 | 0x80);
        };
        hide = new DispatcherTimerLite(1.2, () =>
        {
            if (!Theme.Animate) { Hide(); return; }
            var fade = new DoubleAnimation(0, TimeSpan.FromSeconds(0.25));
            fade.Completed += (_, _) => { if (Opacity == 0) Hide(); };
            BeginAnimation(OpacityProperty, fade);
        });
    }

    public void Show(Activity a)
    {
        Color ink = Theme.Ink;
        var row = new DockPanel { Width = 220, Height = 52, Margin = new Thickness(18, 0, 18, 0) };
        row.Children.Add(Docked(new TextBlock { Text = a.Glyph, FontFamily = Theme.Icons, FontSize = 18, Foreground = Theme.Brush(ink), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) }, Dock.Left));
        if (a.Value is double v)
        {
            row.Children.Add(Docked(new TextBlock { Text = $"{Math.Round(v * 100)}", FontSize = 14, Width = 30, TextAlignment = TextAlignment.Right, Foreground = Theme.Brush(ink), VerticalAlignment = VerticalAlignment.Center }, Dock.Right));
            row.Children.Add(new Bar(v, Theme.Brush(Theme.Accent), Theme.Brush(ink, 0.25)) { Height = 4, VerticalAlignment = VerticalAlignment.Center });
        }
        else row.Children.Add(new TextBlock { Text = a.Text, FontSize = 14, Foreground = Theme.Brush(ink), VerticalAlignment = VerticalAlignment.Center });
        Content = row;
        if (!IsVisible) { base.Show(); Theme.Glass(this); }
        var area = SystemParameters.WorkArea;
        UpdateLayout();
        (Left, Top) = (area.Left + (area.Width - ActualWidth) / 2, area.Bottom - ActualHeight - 24);
        BeginAnimation(OpacityProperty, null);
        Opacity = 1;
        hide.Restart();
    }

    static UIElement Docked(UIElement e, Dock d) { DockPanel.SetDock(e, d); return e; }
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);
}

/// Thin rounded progress bar.
sealed class Bar : Grid
{
    public Bar(double value, Brush fill, Brush track)
    {
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(value, 0.0001), GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(1 - value, 0.0001), GridUnitType.Star) });
        var t = new Border { Background = track, CornerRadius = new CornerRadius(2) }; SetColumnSpan(t, 2);
        Children.Add(t);
        Children.Add(new Border { Background = fill, CornerRadius = new CornerRadius(2) });
    }
}

/// One-shot restartable timer on the UI thread.
sealed class DispatcherTimerLite
{
    readonly System.Windows.Threading.DispatcherTimer timer;
    public DispatcherTimerLite(double seconds, Action fire)
    {
        timer = new() { Interval = TimeSpan.FromSeconds(seconds) };
        timer.Tick += (_, _) => { timer.Stop(); fire(); };
    }
    public void Restart() { timer.Stop(); timer.Start(); }
}

/// The tray flyout. Rebuilt each time it opens, so it always matches the current theme and settings.
sealed class Flyout : Window
{
    readonly Core core;
    DateTime hiddenAt;
    bool keepOpen; // while a file dialog is up

    public Flyout(Core core)
    {
        this.core = core;
        Theme.Borderless(this);
        Deactivated += (_, _) => { if (!keepOpen) { Hide(); hiddenAt = DateTime.Now; } };
    }

    public void Toggle()
    {
        if (IsVisible || (DateTime.Now - hiddenAt).TotalMilliseconds < 300) return; // the tray click that just closed it
        Content = new PanelView(core, this).Root;
        Show();
        Theme.Glass(this);
        UpdateLayout();
        var area = SystemParameters.WorkArea;
        (Left, Top) = (area.Right - ActualWidth - 12, area.Bottom - ActualHeight - 12);
        Activate();
    }

    public string? ChooseApp()
    {
        keepOpen = true;
        var d = new OpenFileDialog
        {
            Title = "Choose an app", Filter = "Apps|*.exe;*.lnk",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
        };
        var ok = d.ShowDialog(this) == true;
        keepOpen = false;
        Activate();
        return ok ? d.FileName : null;
    }
}

/// The flyout's content: header, live trackpad, toggles, sliders.
sealed class PanelView
{
    public readonly FrameworkElement Root;
    readonly Core core;
    readonly Flyout window;
    readonly Settings S;
    readonly Color ink = Theme.Ink, accent = Theme.Accent;
    const double W = 272, H = 170;
    readonly Canvas pad = new() { Width = W, Height = H, ClipToBounds = true };
    readonly Dictionary<Zone, (Border Track, Border Fill, double Length)> rails = new();
    readonly Dictionary<Zone, Border> badges = new();
    readonly StackPanel readout = new() { VerticalAlignment = VerticalAlignment.Center };
    readonly Canvas dots = new() { IsHitTestVisible = false };
    readonly Path zones = new() { Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    readonly DispatcherTimerLite clearReadout;

    public PanelView(Core core, Flyout window)
    {
        (this.core, this.window, S) = (core, window, core.S);
        clearReadout = new DispatcherTimerLite(1.4, Idle);
        var root = new StackPanel { Width = 300, Margin = new Thickness(14) };
        root.Children.Add(Header());
        root.Children.Add(Trackpad());
        root.Children.Add(Toggles());
        root.Children.Add(Sliders());
        var quit = Clickable(new TextBlock { Text = "Quit", Foreground = Theme.Brush(ink, 0.7), Margin = new Thickness(10, 5, 10, 5) }, core.Quit);
        quit.HorizontalAlignment = HorizontalAlignment.Right;
        root.Children.Add(quit);
        Root = root;
        core.Touches += ShowTouches;
        core.Activity += ShowActivity;
        window.IsVisibleChanged += (_, _) => { if (!window.IsVisible) { core.Touches -= ShowTouches; core.Activity -= ShowActivity; } };
        SetRail(Zone.Left, Sys.Brightness ?? 0);
        SetRail(Zone.Right, Sys.Volume ?? 0);
        Idle();
    }

    FrameworkElement Header()
    {
        var status = new TextBlock { FontSize = 11, Foreground = Theme.Brush(ink, 0.6) };
        void Update() => status.Text = !S.Enabled ? "Paused" : !core.Listening ? "Couldn't read the touchpad" : core.TouchpadFound ? "Listening to your touchpad" : "Touch your touchpad to connect";
        Update();
        var row = new DockPanel { Margin = new Thickness(2, 0, 2, 12) };
        var sw = Switch(S.Enabled, on => { S.Enabled = on; S.Save(); core.Refresh(); Update(); });
        DockPanel.SetDock(sw, Dock.Right);
        row.Children.Add(sw);
        var logo = Logo(24); logo.Margin = new Thickness(0, 0, 10, 0);
        row.Children.Add(logo);
        row.Children.Add(new StackPanel { Children = { new TextBlock { Text = "Edgepad", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Theme.Brush(ink) }, status } });
        return row;
    }

    // The live trackpad: rails on the left/right edges, double-tap badges, media buttons, your fingers.
    FrameworkElement Trackpad()
    {
        zones.Fill = Theme.Brush(accent, 0.2);
        pad.Children.Add(zones);
        Place(readout, 0, 0); readout.Width = W; readout.Height = H;
        pad.Children.Add(readout);
        Rail(Zone.Left, 12); Rail(Zone.Right, W - 12);
        var media = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var a in new[] { SlotAction.PreviousTrack, SlotAction.PlayPause, SlotAction.NextTrack })
            media.Children.Add(Clickable(Icon(a.Glyph(), 12, 0.6), () => a.Run(null), 30, 22));
        media.Opacity = S.MediaEdge ? 1 : 0.3;
        Place(media, W / 2 - 45, H - 26);
        pad.Children.Add(media);
        foreach (var z in Zones.Slots) Badge(z);
        pad.Children.Add(dots);
        return new Border
        {
            Child = pad, CornerRadius = new CornerRadius(12), Background = Theme.Brush(ink, 0.05), BorderBrush = Theme.Brush(ink, 0.08),
            BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 12),
        };
    }

    void Rail(Zone z, double x)
    {
        double length = H - 90;
        var fill = new Border { Background = Theme.Brush(ink, 0.9), CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Bottom };
        var track = new Border { Width = 6, Height = length, CornerRadius = new CornerRadius(3), Background = Theme.Brush(ink, 0.12), Child = fill };
        var hit = new Border { Width = 30, Height = length + 20, Background = Brushes.Transparent, Cursor = Cursors.SizeNS, Child = track };
        void Drag(MouseEventArgs e) => core.SetLevel(z, Math.Clamp(1 - (e.GetPosition(track).Y / length), 0, 1));
        hit.MouseLeftButtonDown += (_, e) => { hit.CaptureMouse(); Drag(e); };
        hit.MouseMove += (_, e) => { if (hit.IsMouseCaptured) Drag(e); };
        hit.MouseLeftButtonUp += (_, _) => hit.ReleaseMouseCapture();
        AutomationProperties(hit, z == Zone.Left ? "Brightness" : "Volume");
        Place(hit, x - 15, (H - length - 20) / 2);
        pad.Children.Add(hit);
        rails[z] = (track, fill, length);
    }

    void SetRail(Zone z, double v)
    {
        if (!rails.TryGetValue(z, out var r)) return;
        r.Fill.Height = Math.Max(6, r.Length * v);
    }

    void Badge(Zone z)
    {
        var a = S.Action(z);
        bool corner = !z.IsEdge(), empty = a == SlotAction.None;
        double size = corner ? 28 : empty ? 20 : 24;
        UIElement content = a == SlotAction.OpenApp && S.Apps.TryGetValue(z, out var app) && AppIcon(app) is { } img
            ? new Image { Source = img, Width = size - 8, Height = size - 8 }
            : Icon(a.Glyph(), corner ? 11 : 9, empty ? 0.45 : 0.9);
        var b = new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = Theme.Brush(ink, empty ? 0.04 : 0.1),
            BorderBrush = Theme.Brush(ink, 0.1), BorderThickness = new Thickness(1), Child = content, Cursor = Cursors.Hand,
            ToolTip = $"Double-tap {Name(z)}: {S.Title(z)}", RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(),
        };
        b.MouseLeftButtonUp += (_, _) => { var m = Menu(z); m.PlacementTarget = b; m.Placement = PlacementMode.Bottom; m.IsOpen = true; };
        AutomationProperties(b, $"Double-tap {Name(z)}: {S.Title(z)}");
        var (x, y) = z switch
        {
            Zone.TopLeft => (22.0, 22.0), Zone.TopRight => (W - 22, 22), Zone.BottomLeft => (22, H - 22), Zone.BottomRight => (W - 22, H - 22),
            Zone.Left => (42, H / 2), Zone.Right => (W - 42, H / 2), _ => (W / 2, 22),
        };
        Place(b, x - size / 2, y - size / 2);
        pad.Children.Add(b);
        badges[z] = b;
    }

    ContextMenu Menu(Zone z)
    {
        var m = new ContextMenu();
        void Add(string title, string? glyph, bool check, Action pick)
        {
            var item = new MenuItem { Header = title, IsChecked = check, Icon = glyph == null ? null : Icon(glyph, 14, 1) };
            item.Click += (_, _) => { pick(); S.Save(); Refresh(z); };
            m.Items.Add(item);
        }
        foreach (var group in Actions.Groups)
        {
            foreach (var a in group) Add(a.Title(), a == SlotAction.None ? null : a.Glyph(), S.Action(z) == a, () => S.Slots[z] = a);
            m.Items.Add(new Separator());
        }
        if (S.Apps.TryGetValue(z, out var app))
            Add($"Open {System.IO.Path.GetFileNameWithoutExtension(app)}", null, S.Action(z) == SlotAction.OpenApp, () => S.Slots[z] = SlotAction.OpenApp);
        Add("Open App…", "\uE7AC", false, () =>
        {
            if (window.ChooseApp() is { } path) { S.Apps[z] = path; S.Slots[z] = SlotAction.OpenApp; }
        });
        return m;
    }

    void Refresh(Zone z) { pad.Children.Remove(badges[z]); pad.Children.Remove(dots); Badge(z); pad.Children.Add(dots); }

    FrameworkElement Toggles()
    {
        var row = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 12) };
        row.Children.Add(Round("\uE768", "Media", S.MediaEdge, on => S.MediaEdge = on));
        row.Children.Add(Round("\uE765", "Typing guard", S.TypingGuard, on => S.TypingGuard = on));
        row.Children.Add(Round("\uE7E8", "Start with Windows", Sys.StartsWithWindows, on => Sys.StartsWithWindows = on));
        return row;
    }

    FrameworkElement Round(string glyph, string label, bool on, Action<bool> set)
    {
        var icon = new TextBlock { Text = glyph, FontFamily = Theme.Icons, FontSize = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var circle = new Border { Width = 42, Height = 42, CornerRadius = new CornerRadius(21), Child = icon, Cursor = Cursors.Hand };
        void Paint() { circle.Background = on ? Theme.Brush(accent) : Theme.Brush(ink, 0.08); icon.Foreground = on ? Brushes.White : Theme.Brush(ink, 0.8); }
        Paint();
        circle.MouseLeftButtonUp += (_, _) => { on = !on; set(on); S.Save(); Paint(); };
        AutomationProperties(circle, label);
        return new StackPanel
        {
            Children = { circle, new TextBlock { Text = label, FontSize = 10.5, Foreground = Theme.Brush(ink, 0.6), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 5, 0, 0) } },
        };
    }

    FrameworkElement Sliders()
    {
        var box = new StackPanel { Margin = new Thickness(12) };
        box.Children.Add(Setting("Sensitivity", 0.5, 4, S.Sensitivity, v => $"{v:0.#}×", v => S.Sensitivity = v, 0.5));
        box.Children.Add(Setting("Edge size", 0.06, 0.2, S.EdgeWidth, v => $"{Math.Round(v * 100)}%", v => { S.EdgeWidth = v; ShowZones(true); }));
        return new Border { Child = box, CornerRadius = new CornerRadius(12), Background = Theme.Brush(ink, 0.05), BorderBrush = Theme.Brush(ink, 0.08), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 8) };
    }

    FrameworkElement Setting(string title, double min, double max, double value, Func<double, string> label, Action<double> apply, double tick = 0)
    {
        var text = new TextBlock { Text = label(value), Foreground = Theme.Brush(ink, 0.6) };
        var slider = new Slider { Minimum = min, Maximum = max, Value = value, TickFrequency = tick, IsSnapToTickEnabled = tick > 0 };
        slider.ValueChanged += (_, e) => { apply(e.NewValue); text.Text = label(e.NewValue); };
        slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => { S.Save(); ShowZones(false); }));
        slider.LostMouseCapture += (_, _) => { S.Save(); ShowZones(false); };
        AutomationProperties(slider, title);
        var head = new DockPanel();
        DockPanel.SetDock(text, Dock.Right);
        head.Children.Add(text);
        head.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Foreground = Theme.Brush(ink) });
        return new StackPanel { Margin = new Thickness(0, 2, 0, 4), Children = { head, slider } };
    }

    void ShowZones(bool show)
    {
        double e = S.EdgeWidth;
        zones.Data = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(0, 0, W, H)),
            new RectangleGeometry(new Rect(W * e, H * e, W * (1 - 2 * e), H * (1 - 2 * e))));
        zones.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    void ShowTouches(List<(double X, double Y)> fingers)
    {
        dots.Children.Clear();
        foreach (var (x, y) in fingers)
        {
            var dot = new Ellipse { Width = 16, Height = 16, Fill = Theme.Brush(ink), Effect = new DropShadowEffect { Color = ink, BlurRadius = 16, ShadowDepth = 0, Opacity = 0.8 } };
            Place(dot, x * W - 8, (1 - y) * H - 8);
            dots.Children.Add(dot);
        }
        if (readout.Tag == null) Idle(); // hide the hint while touching
    }

    void ShowActivity(Activity a)
    {
        if (a.Value is double v) SetRail(a.Zone, v);
        readout.Tag = a;
        readout.Children.Clear();
        readout.Children.Add(Icon(a.Glyph, 16, 1));
        if (a.Value is double value)
        {
            readout.Children.Add(Center(new TextBlock { Text = $"{Math.Round(value * 100)}%", FontSize = 30, FontWeight = FontWeights.SemiBold, Foreground = Theme.Brush(ink) }));
            readout.Children.Add(Center(new TextBlock { Text = a.Zone == Zone.Left ? "Brightness" : "Volume", FontSize = 11, Foreground = Theme.Brush(ink, 0.6) }));
        }
        else readout.Children.Add(Center(new TextBlock { Text = a.Text, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Theme.Brush(ink), Margin = new Thickness(0, 4, 0, 0) }));
        if (badges.TryGetValue(a.Zone, out var b) && Theme.Animate && a.Value == null) Bounce(b);
        clearReadout.Restart();
    }

    void Idle()
    {
        readout.Tag = null;
        readout.Children.Clear();
        if (dots.Children.Count == 0)
            readout.Children.Add(Center(new TextBlock { Text = "Touch your touchpad", FontSize = 11, Foreground = Theme.Brush(ink, 0.4) }));
    }

    static void Bounce(Border b)
    {
        var grow = new DoubleAnimation(1.25, TimeSpan.FromMilliseconds(120)) { AutoReverse = true };
        ((ScaleTransform)b.RenderTransform).BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        ((ScaleTransform)b.RenderTransform).BeginAnimation(ScaleTransform.ScaleYProperty, grow);
    }

    FrameworkElement Logo(double s) // the "E" made of a touchpad's edges, with a fingertip in the accent colour
    {
        string P(double x, double y) => string.Format(CultureInfo.InvariantCulture, "{0},{1}", x * s, y * s);
        string r = (0.16 * s).ToString(CultureInfo.InvariantCulture);
        var path = new Path
        {
            Data = Geometry.Parse($"M {P(.78, .2)} L {P(.36, .2)} A {r},{r} 0 0 0 {P(.2, .36)} L {P(.2, .64)} A {r},{r} 0 0 0 {P(.36, .8)} L {P(.78, .8)} M {P(.2, .5)} L {P(.52, .5)}"),
            Stroke = Theme.Brush(ink), StrokeThickness = s * 0.1, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
        };
        var dot = new Ellipse { Width = s * 0.15, Height = s * 0.15, Fill = Theme.Brush(accent), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(s * 0.665, s * 0.425, 0, 0) };
        return new Grid { Width = s, Height = s, Children = { path, dot } };
    }

    FrameworkElement Switch(bool on, Action<bool> set)
    {
        var knob = new Ellipse { Width = 12, Height = 12 };
        var pill = new Border { Width = 40, Height = 20, CornerRadius = new CornerRadius(10), Child = knob, Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center, BorderThickness = new Thickness(1) };
        void Paint()
        {
            pill.Background = on ? Theme.Brush(accent) : Brushes.Transparent;
            pill.BorderBrush = on ? Theme.Brush(accent) : Theme.Brush(ink, 0.6);
            knob.Fill = on ? Brushes.White : Theme.Brush(ink, 0.7);
            knob.HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            knob.Margin = new Thickness(4, 0, 4, 0);
        }
        Paint();
        pill.MouseLeftButtonUp += (_, _) => { on = !on; set(on); Paint(); };
        AutomationProperties(pill, "Gestures");
        return pill;
    }

    TextBlock Icon(string glyph, double size, double alpha) => new()
    { Text = glyph, FontFamily = Theme.Icons, FontSize = size, Foreground = Theme.Brush(ink, alpha), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    Border Clickable(UIElement content, Action click, double w = double.NaN, double h = double.NaN)
    {
        var b = new Border { Child = content, Width = w, Height = h, CornerRadius = new CornerRadius(6), Background = Brushes.Transparent, Cursor = Cursors.Hand };
        b.MouseEnter += (_, _) => b.Background = Theme.Brush(ink, 0.08);
        b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
        b.MouseLeftButtonUp += (_, _) => click();
        return b;
    }

    static T Center<T>(T e) where T : FrameworkElement { e.HorizontalAlignment = HorizontalAlignment.Center; return e; }
    static void Place(UIElement e, double x, double y) { Canvas.SetLeft(e, x); Canvas.SetTop(e, y); }
    static void AutomationProperties(UIElement e, string name) => System.Windows.Automation.AutomationProperties.SetName(e, name);
    static string Name(Zone z) => z switch
    {
        Zone.TopLeft => "top left", Zone.TopRight => "top right", Zone.BottomLeft => "bottom left", Zone.BottomRight => "bottom right",
        Zone.Left => "left edge", Zone.Right => "right edge", _ => "top edge",
    };

    static BitmapSource? AppIcon(string path)
    {
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            return icon == null ? null : Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        }
        catch { return null; }
    }
}

/// Diagnostics in %LocalAppData%\Edgepad\edgepad.log (rewritten each launch); errors also show a dialog once.
public static class Log
{
    public static readonly string File = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Edgepad", "edgepad.log");
    static bool shown;
    public static void Start()
    {
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(File)!);
            var admin = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            System.IO.File.WriteAllText(File, $"Edgepad {typeof(Log).Assembly.GetName().Version} on {Environment.OSVersion} {RuntimeInformation.OSArchitecture}, admin: {admin}\n");
        }
        catch { }
    }
    public static void Write(string line) { try { System.IO.File.AppendAllText(File, $"{DateTime.Now:HH:mm:ss.fff} {line}\n"); } catch { } }
    public static void Error(object e)
    {
        Write("ERROR " + e);
        if (shown) return;
        shown = true;
        MessageBox.Show($"Edgepad hit an error:\n\n{(e as Exception)?.Message ?? e}\n\nDetails are saved in:\n{File}", "Edgepad", MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
