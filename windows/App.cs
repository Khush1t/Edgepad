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
        Sys.RefreshBrightness();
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
            case (Kind.SlideBegan, Zone.Left): level = Sys.Brightness ?? 0.5; break;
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

/// Windows 11–style level pop-up above the taskbar. Built once; each update only changes values.
sealed class Hud : Window
{
    readonly DispatcherTimerLite hide;
    readonly TextBlock glyph = new() { FontFamily = Theme.Icons, FontSize = 18, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
    readonly TextBlock number = new() { FontSize = 14, Width = 30, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock text = new() { FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
    readonly Border track = new() { Height = 4, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center };
    readonly ScaleTransform fillScale = new();
    readonly Border fill = new() { Height = 4, CornerRadius = new CornerRadius(2), RenderTransformOrigin = new Point(0, 0.5) };
    readonly Grid bar = new() { VerticalAlignment = VerticalAlignment.Center };

    public Hud()
    {
        Theme.Borderless(this);
        ShowActivated = false; Focusable = false; IsHitTestVisible = false;
        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle; // click-through, never focused, not in Alt+Tab
            SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x08000000 | 0x20 | 0x80);
        };
        fill.RenderTransform = fillScale;
        bar.Children.Add(track);
        bar.Children.Add(fill);
        var row = new DockPanel { Width = 220, Height = 52, Margin = new Thickness(18, 0, 18, 0) };
        DockPanel.SetDock(glyph, Dock.Left); DockPanel.SetDock(number, Dock.Right);
        row.Children.Add(glyph); row.Children.Add(number); row.Children.Add(text); row.Children.Add(bar);
        Content = row;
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
        glyph.Text = a.Glyph;
        bool level = a.Value is double;
        bar.Visibility = number.Visibility = level ? Visibility.Visible : Visibility.Collapsed;
        text.Visibility = level ? Visibility.Collapsed : Visibility.Visible;
        if (a.Value is double v) { fillScale.ScaleX = v; number.Text = $"{Math.Round(v * 100)}"; }
        else text.Text = a.Text;
        if (!IsVisible)
        {
            var ink = Theme.Brush(Theme.Ink);
            glyph.Foreground = number.Foreground = text.Foreground = ink;
            track.Background = Theme.Brush(Theme.Ink, 0.25);
            fill.Background = Theme.Brush(Theme.Accent);
            base.Show();
            Theme.Glass(this);
            var area = SystemParameters.WorkArea;
            (Left, Top) = (area.Left + (area.Width - ActualWidth) / 2, area.Bottom - ActualHeight - 24);
        }
        BeginAnimation(OpacityProperty, null);
        Opacity = 1;
        hide.Restart();
    }

    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);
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
        Sys.RefreshBrightness();
        var root = new PanelView(core, this).Root;
        Content = root;
        Show();
        Theme.Glass(this);
        UpdateLayout();
        var area = SystemParameters.WorkArea;
        (Left, Top) = (area.Right - ActualWidth - 12, area.Bottom - ActualHeight - 12);
        Activate();
        if (!Theme.Animate) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var slide = new TranslateTransform(0, 14);
        root.RenderTransform = slide;
        slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        root.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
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

/// The flyout's content, laid out like the macOS panel: header, a live glass touchpad
/// (level rails on the edges, double-tap badges, your fingers), round toggles, a slider card, footer.
/// Everything is built once per opening; touch frames only move existing elements.
sealed class PanelView
{
    public readonly FrameworkElement Root;
    readonly Core core;
    readonly Flyout window;
    readonly Settings S;
    readonly Color ink = Theme.Ink, accent = Theme.Accent;
    readonly bool dark = Theme.Dark;
    const double W = 264, H = 165, RailLength = H - 88;
    readonly Canvas pad = new() { Width = W, Height = H };
    readonly Dictionary<Zone, (Border Track, Border Fill)> rails = new();
    readonly Dictionary<Zone, Border> badges = new();
    readonly Path zones = new() { Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    readonly Ellipse[] fingers = new Ellipse[5];
    readonly StackPanel readout = new() { Width = W, IsHitTestVisible = false, Opacity = 0 };
    readonly TextBlock readGlyph, readValue, readLabel;
    readonly StackPanel hint;
    readonly DispatcherTimerLite settle;
    Zone active;

    public PanelView(Core core, Flyout window)
    {
        (this.core, this.window, S) = (core, window, core.S);
        readGlyph = Icon("", 15, 1);
        readValue = new TextBlock { FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"), FontSize = 32, FontWeight = FontWeights.SemiBold, Foreground = Theme.Brush(ink), HorizontalAlignment = HorizontalAlignment.Center };
        readLabel = new TextBlock { FontSize = 11, Foreground = Theme.Brush(ink, 0.55), HorizontalAlignment = HorizontalAlignment.Center };
        hint = new StackPanel { Width = W, IsHitTestVisible = false, Children = { new TextBlock { Text = "Touch your touchpad", FontSize = 11.5, Foreground = Theme.Brush(ink, 0.35), HorizontalAlignment = HorizontalAlignment.Center } } };
        settle = new DispatcherTimerLite(1.4, () => SetActive(Zone.None));

        var root = new StackPanel { Width = 290, Margin = new Thickness(13) };
        root.Children.Add(Header());
        root.Children.Add(Spaced(Glass(Touchpad(), 22)));
        root.Children.Add(Spaced(Toggles()));
        root.Children.Add(Spaced(Glass(Sliders(), 18)));
        root.Children.Add(Footer());
        Root = root;

        core.Touches += ShowTouches;
        core.Activity += ShowActivity;
        window.IsVisibleChanged += (_, _) => { if (!window.IsVisible) { core.Touches -= ShowTouches; core.Activity -= ShowActivity; } };
        SetRail(Zone.Left, Sys.Brightness ?? 0.5);
        SetRail(Zone.Right, Sys.Volume ?? 0);
    }

    static FrameworkElement Spaced(FrameworkElement e) { e.Margin = new Thickness(0, 0, 0, 11); return e; }

    /// Frosted card: a light sheen over the window's acrylic, with a brighter top rim — like the Mac's glass.
    Border Glass(UIElement child, double radius) => new()
    {
        Child = child, CornerRadius = new CornerRadius(radius), BorderThickness = new Thickness(1),
        Background = new LinearGradientBrush(Color.FromArgb((byte)(dark ? 30 : 150), 255, 255, 255), Color.FromArgb((byte)(dark ? 12 : 90), 255, 255, 255), 90),
        BorderBrush = new LinearGradientBrush(Color.FromArgb((byte)(dark ? 70 : 230), 255, 255, 255), Color.FromArgb((byte)(dark ? 14 : 70), 255, 255, 255), 90),
    };

    FrameworkElement Header()
    {
        var status = new TextBlock { FontSize = 10.5, Foreground = Theme.Brush(ink, 0.55) };
        void Update() => status.Text = !S.Enabled ? "Paused" : !core.Listening ? "Couldn't read the touchpad" : core.TouchpadFound ? "Listening to your touchpad" : "Touch your touchpad to connect";
        Update();
        var row = new DockPanel { Margin = new Thickness(2, 0, 2, 11) };
        var sw = Switch(S.Enabled, "Gestures", on => { S.Enabled = on; S.Save(); core.Refresh(); Update(); });
        DockPanel.SetDock(sw, Dock.Right);
        row.Children.Add(sw);
        var logo = Logo(24); logo.Margin = new Thickness(0, 0, 9, 0);
        row.Children.Add(logo);
        row.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = "Edgepad", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Theme.Brush(ink) }, status } });
        return row;
    }

    FrameworkElement Touchpad()
    {
        zones.Fill = Theme.Brush(accent, 0.2);
        pad.Children.Add(zones);
        Place(hint, 0, H / 2 - 9); pad.Children.Add(hint);
        readout.Children.Add(readGlyph); readout.Children.Add(readValue); readout.Children.Add(readLabel);
        Place(readout, 0, H / 2 - 34); pad.Children.Add(readout);
        Rail(Zone.Left, 12); Rail(Zone.Right, W - 12);
        var media = new StackPanel { Orientation = Orientation.Horizontal, Opacity = S.MediaEdge ? 1 : 0.3 };
        foreach (var a in new[] { SlotAction.PreviousTrack, SlotAction.PlayPause, SlotAction.NextTrack })
            media.Children.Add(Clickable(Icon(a.Glyph(), 11, 0.55), () => a.Run(null), 34, 22, a.Title()));
        Place(media, W / 2 - 51, H - 26); pad.Children.Add(media);
        foreach (var z in Zones.Slots) Badge(z);
        for (int i = 0; i < fingers.Length; i++) // pooled finger dots with a soft glow (a gradient, not a blur effect, so moving them is cheap)
        {
            var glow = new RadialGradientBrush { GradientStops = { new(ink, 0), new(ink, 0.32), new(Color.FromArgb(90, ink.R, ink.G, ink.B), 0.5), new(Color.FromArgb(0, ink.R, ink.G, ink.B), 1) } };
            glow.Freeze();
            fingers[i] = new Ellipse { Width = 34, Height = 34, Fill = glow, Visibility = Visibility.Hidden, IsHitTestVisible = false };
            pad.Children.Add(fingers[i]);
        }
        return new Border { Child = pad, ClipToBounds = true, CornerRadius = new CornerRadius(22) };
    }

    void Rail(Zone z, double x)
    {
        var fill = new Border { Background = Theme.Brush(ink, 0.9), CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Bottom };
        var track = new Border { Width = 6, Height = RailLength, CornerRadius = new CornerRadius(3), Background = Theme.Brush(ink, 0.12), Child = fill };
        var hit = new Border { Width = 30, Height = RailLength + 20, Background = Brushes.Transparent, Cursor = Cursors.SizeNS, Child = track };
        void Drag(MouseEventArgs e) => core.SetLevel(z, Math.Clamp(1 - e.GetPosition(track).Y / RailLength, 0, 1));
        hit.MouseLeftButtonDown += (_, e) => { hit.CaptureMouse(); Drag(e); };
        hit.MouseMove += (_, e) => { if (hit.IsMouseCaptured) Drag(e); };
        hit.MouseLeftButtonUp += (_, _) => hit.ReleaseMouseCapture();
        Name(hit, z == Zone.Left ? "Brightness" : "Volume");
        Place(hit, x - 15, (H - RailLength - 20) / 2);
        pad.Children.Add(hit);
        rails[z] = (track, fill);
    }

    void SetRail(Zone z, double v) { if (rails.TryGetValue(z, out var r)) r.Fill.Height = Math.Max(r.Track.Width, RailLength * v); }

    void Badge(Zone z)
    {
        var a = S.Action(z);
        bool corner = !z.IsEdge(), empty = a == SlotAction.None;
        double size = corner ? 28 : empty ? 20 : 23;
        UIElement content = a == SlotAction.OpenApp && S.Apps.TryGetValue(z, out var app) && AppIcon(app) is { } img
            ? new Image { Source = img, Width = size - 9, Height = size - 9 }
            : Icon(a.Glyph(), corner ? 11 : 9, empty ? 0.5 : 0.9);
        var b = Glass(content, size / 2);
        (b.Width, b.Height, b.Opacity, b.Cursor) = (size, size, empty ? 0.55 : 1, Cursors.Hand);
        b.ToolTip = $"Double-tap {Spoken(z)}: {S.Title(z)}";
        b.RenderTransformOrigin = new Point(0.5, 0.5);
        b.RenderTransform = new ScaleTransform();
        b.MouseLeftButtonUp += (_, _) => { var m = Menu(z); m.PlacementTarget = b; m.Placement = PlacementMode.Bottom; m.IsOpen = true; };
        Name(b, $"Double-tap {Spoken(z)}: {S.Title(z)}");
        var (x, y) = z switch
        {
            Zone.TopLeft => (23.0, 23.0), Zone.TopRight => (W - 23, 23), Zone.BottomLeft => (23, H - 23), Zone.BottomRight => (W - 23, H - 23),
            Zone.Left => (40, H / 2), Zone.Right => (W - 40, H / 2), _ => (W / 2, 23),
        };
        Place(b, x - size / 2, y - size / 2);
        pad.Children.Insert(pad.Children.IndexOf(fingers[0]) is >= 0 and var i ? i : pad.Children.Count, b); // under the finger dots
        badges[z] = b;
    }

    ContextMenu Menu(Zone z)
    {
        var m = new ContextMenu();
        void Add(string title, string? glyph, bool check, Action pick)
        {
            var item = new MenuItem { Header = title, IsChecked = check, Icon = glyph == null ? null : Icon(glyph, 14, 1) };
            item.Click += (_, _) => { pick(); S.Save(); pad.Children.Remove(badges[z]); Badge(z); };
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

    FrameworkElement Toggles()
    {
        var row = new UniformGrid { Columns = 2, HorizontalAlignment = HorizontalAlignment.Center, Width = 180 };
        row.Children.Add(Round("\uE768", "Media", S.MediaEdge, on => S.MediaEdge = on));
        row.Children.Add(Round("\uE765", "Typing guard", S.TypingGuard, on => S.TypingGuard = on));
        return row;
    }

    FrameworkElement Round(string glyph, string label, bool on, Action<bool> set)
    {
        var icon = Icon(glyph, 14, 1);
        var circle = Glass(icon, 19);
        (circle.Width, circle.Height, circle.Cursor) = (38, 38, Cursors.Hand);
        void Paint()
        {
            if (on) { circle.Background = Theme.Brush(accent); circle.BorderBrush = Theme.Brush(Colors.White, 0.25); }
            else { var g = Glass(new Grid(), 19); circle.Background = g.Background; circle.BorderBrush = g.BorderBrush; }
            icon.Foreground = on ? Brushes.White : Theme.Brush(ink, 0.6);
        }
        Paint();
        circle.MouseLeftButtonUp += (_, _) => { on = !on; set(on); S.Save(); Paint(); };
        Name(circle, $"{label}, {(on ? "on" : "off")}");
        return new StackPanel
        {
            Children = { circle, new TextBlock { Text = label, FontSize = 10, Foreground = Theme.Brush(ink, 0.55), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 5, 0, 0) } },
        };
    }

    FrameworkElement Sliders()
    {
        var box = new StackPanel { Margin = new Thickness(12, 10, 12, 12) };
        box.Children.Add(Setting("Sensitivity", 0.5, 4, 0.5, S.Sensitivity, v => $"{v:0.#}×", v => S.Sensitivity = v));
        box.Children.Add(Setting("Edge size", 0.06, 0.2, 0.01, S.EdgeWidth, v => $"{Math.Round(v * 100)}%", v => S.EdgeWidth = v, showZones: true));
        return box;
    }

    /// Mac-style slider: thin accent track, white knob. Arrow keys step it too.
    FrameworkElement Setting(string title, double min, double max, double step, double value, Func<double, string> label, Action<double> apply, bool showZones = false)
    {
        const double width = 240;
        var text = new TextBlock { Text = label(value), FontSize = 11.5, Foreground = Theme.Brush(ink, 0.55) };
        var fill = new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = Theme.Brush(accent), HorizontalAlignment = HorizontalAlignment.Left };
        var knob = new Ellipse { Width = 18, Height = 18, Fill = Brushes.White, Stroke = Theme.Brush(Colors.Black, 0.12), HorizontalAlignment = HorizontalAlignment.Left };
        var track = new Grid { Height = 22, Background = Brushes.Transparent, Cursor = Cursors.Hand, Focusable = true, FocusVisualStyle = null };
        track.Children.Add(new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = Theme.Brush(ink, 0.15) });
        track.Children.Add(fill);
        track.Children.Add(knob);
        void Set(double v)
        {
            value = Math.Clamp(Math.Round((v - min) / step) * step + min, min, max);
            double x = (value - min) / (max - min) * (width - 18);
            fill.Width = x + 9;
            knob.Margin = new Thickness(x, 0, 0, 0);
            text.Text = label(value);
            apply(value);
            if (showZones) ShowZones(true);
        }
        Set(value);
        ShowZones(false);
        void Drag(MouseEventArgs e) => Set(min + Math.Clamp((e.GetPosition(track).X - 9) / (width - 18), 0, 1) * (max - min));
        void Done() { S.Save(); ShowZones(false); }
        track.MouseLeftButtonDown += (_, e) => { track.CaptureMouse(); track.Focus(); Drag(e); };
        track.MouseMove += (_, e) => { if (track.IsMouseCaptured) Drag(e); };
        track.MouseLeftButtonUp += (_, _) => { track.ReleaseMouseCapture(); Done(); };
        track.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Left or Key.Down) Set(value - step); else if (e.Key is Key.Right or Key.Up) Set(value + step); else return;
            Done(); e.Handled = true;
        };
        Name(track, title);
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };
        DockPanel.SetDock(text, Dock.Right);
        head.Children.Add(text);
        head.Children.Add(new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Theme.Brush(ink) });
        return new StackPanel { Width = width, Margin = new Thickness(0, 2, 0, 2), Children = { head, track } };
    }

    FrameworkElement Footer()
    {
        var row = new DockPanel { Margin = new Thickness(2, 0, 2, 0) };
        var quit = Glass(new TextBlock { Text = "Quit", FontSize = 12, Foreground = Theme.Brush(ink), Margin = new Thickness(14, 5, 14, 6) }, 14);
        quit.Cursor = Cursors.Hand;
        quit.MouseLeftButtonUp += (_, _) => core.Quit();
        Name(quit, "Quit Edgepad");
        DockPanel.SetDock(quit, Dock.Right);
        row.Children.Add(quit);
        var label = new TextBlock { Text = "Start with Windows", FontSize = 12, Foreground = Theme.Brush(ink, 0.55), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        row.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { label, Switch(Sys.StartsWithWindows, "Start with Windows", on => Sys.StartsWithWindows = on, small: true) } });
        return row;
    }

    void ShowZones(bool show)
    {
        double e = S.EdgeWidth;
        zones.Data = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(0, 0, W, H)),
            new RectangleGeometry(new Rect(W * e, H * e, W * (1 - 2 * e), H * (1 - 2 * e))));
        zones.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    void ShowTouches(List<(double X, double Y)> touching)
    {
        for (int i = 0; i < fingers.Length; i++)
        {
            if (i < touching.Count) { Place(fingers[i], touching[i].X * W - 17, (1 - touching[i].Y) * H - 17); fingers[i].Visibility = Visibility.Visible; }
            else fingers[i].Visibility = Visibility.Hidden;
        }
        hint.Visibility = touching.Count == 0 && active == Zone.None ? Visibility.Visible : Visibility.Hidden;
    }

    void ShowActivity(Activity a)
    {
        if (a.Value is double v) { SetRail(a.Zone, v); readValue.Text = $"{Math.Round(v * 100)}%"; readLabel.Text = a.Zone == Zone.Left ? "Brightness" : "Volume"; }
        else { readValue.Text = a.Text; readLabel.Text = ""; }
        readValue.FontSize = a.Value == null ? 15 : 32;
        readGlyph.Text = a.Glyph;
        if (a.Value == null && badges.TryGetValue(a.Zone, out var b) && Theme.Animate) Bounce(b);
        SetActive(a.Zone);
        settle.Restart();
    }

    /// The zone that just changed glows (its rail thickens) and its readout shows; Zone.None fades back to idle.
    void SetActive(Zone z)
    {
        if (z == active) return;
        if (rails.TryGetValue(active, out var old)) Glow(old.Track, false);
        if (rails.TryGetValue(z, out var now)) Glow(now.Track, true);
        bool showing = z != Zone.None;
        Fade(readout, showing ? 1 : 0);
        hint.Visibility = showing ? Visibility.Hidden : Visibility.Visible;
        active = z;
    }

    void Glow(Border track, bool on)
    {
        track.Width = on ? 9 : 6;
        track.Effect = on ? new DropShadowEffect { Color = ink, BlurRadius = 14, ShadowDepth = 0, Opacity = 0.7 } : null;
    }

    static void Fade(UIElement e, double to)
    {
        if (Theme.Animate) e.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(to > 0 ? 150 : 350)));
        else { e.BeginAnimation(UIElement.OpacityProperty, null); e.Opacity = to; }
    }

    static void Bounce(Border b)
    {
        var grow = new DoubleAnimation(1.25, TimeSpan.FromMilliseconds(120)) { AutoReverse = true, EasingFunction = new QuadraticEase() };
        ((ScaleTransform)b.RenderTransform).BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        ((ScaleTransform)b.RenderTransform).BeginAnimation(ScaleTransform.ScaleYProperty, grow);
    }

    FrameworkElement Logo(double s) // the "E" made of a touchpad's edges, with a glowing fingertip in the accent colour
    {
        string P(double x, double y) => string.Format(CultureInfo.InvariantCulture, "{0},{1}", x * s, y * s);
        string r = (0.16 * s).ToString(CultureInfo.InvariantCulture);
        var path = new Path
        {
            Data = Geometry.Parse($"M {P(.78, .2)} L {P(.36, .2)} A {r},{r} 0 0 0 {P(.2, .36)} L {P(.2, .64)} A {r},{r} 0 0 0 {P(.36, .8)} L {P(.78, .8)} M {P(.2, .5)} L {P(.52, .5)}"),
            Stroke = Theme.Brush(ink), StrokeThickness = s * 0.1, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
        };
        var dot = new Ellipse
        {
            Width = s * 0.15, Height = s * 0.15, Fill = Theme.Brush(accent), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(s * 0.665, s * 0.425, 0, 0), Effect = new DropShadowEffect { Color = accent, BlurRadius = 6, ShadowDepth = 0, Opacity = 0.9 },
        };
        return new Grid { Width = s, Height = s, Children = { path, dot } };
    }

    /// Mac-style switch: accent pill with a white knob that slides.
    FrameworkElement Switch(bool on, string label, Action<bool> set, bool small = false)
    {
        double w = small ? 32 : 40, h = small ? 18 : 22;
        var shift = new TranslateTransform();
        var knob = new Ellipse { Width = h - 4, Height = h - 4, Fill = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(2, 0, 0, 0), RenderTransform = shift, Effect = new DropShadowEffect { BlurRadius = 3, ShadowDepth = 1, Opacity = 0.25 } };
        var pill = new Border { Width = w, Height = h, CornerRadius = new CornerRadius(h / 2), Child = knob, Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center };
        void Paint(bool animate)
        {
            pill.Background = on ? Theme.Brush(accent) : Theme.Brush(ink, 0.18);
            double x = on ? w - h : 0;
            if (animate && Theme.Animate) shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(x, TimeSpan.FromMilliseconds(150)) { EasingFunction = new CubicEase() });
            else { shift.BeginAnimation(TranslateTransform.XProperty, null); shift.X = x; }
            Name(pill, $"{label}, {(on ? "on" : "off")}");
        }
        Paint(false);
        pill.MouseLeftButtonUp += (_, _) => { on = !on; set(on); Paint(true); };
        return pill;
    }

    TextBlock Icon(string glyph, double size, double alpha) => new()
    { Text = glyph, FontFamily = Theme.Icons, FontSize = size, Foreground = Theme.Brush(ink, alpha), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    Border Clickable(UIElement content, Action click, double w, double h, string name)
    {
        var b = new Border { Child = content, Width = w, Height = h, CornerRadius = new CornerRadius(6), Background = Brushes.Transparent, Cursor = Cursors.Hand };
        b.MouseEnter += (_, _) => b.Background = Theme.Brush(ink, 0.08);
        b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
        b.MouseLeftButtonUp += (_, _) => click();
        Name(b, name);
        return b;
    }

    static void Place(UIElement e, double x, double y) { Canvas.SetLeft(e, x); Canvas.SetTop(e, y); }
    static void Name(UIElement e, string name) => System.Windows.Automation.AutomationProperties.SetName(e, name);
    static string Spoken(Zone z) => z switch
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
