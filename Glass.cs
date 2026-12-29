// Glass.cs - Apple-style "Liquid Glass" card for PodPC.
//
// The screen behind the card is captured (the card is excluded from capture), then in one pass
// on a worker thread: blurred, refracted at the rim like the bevel of a lens (with slight
// chromatic fringing), saturated, tinted light/dark to suit the backdrop, given a top sheen
// and a pixel-crisp specular rim. The UI thread only uploads the finished bitmap, so
// animations stay smooth. Static backdrops are detected and not re-processed.
// The card's visual tree is built once and updated in place.
using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using SD = System.Drawing;

class Tile
{
    // One battery tile: ring + glyph, percentage, and a label that says where the bud is.
    // A bud that has just moved (out of the case, into an ear...) lifts on a spring, gets a soft blue halo
    // pulse and a label naming the change ("Left · Out of case"); the other tiles step back while it does.
    public readonly StackPanel Root = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
    readonly Ellipse track = new Ellipse { StrokeThickness = 5 };
    readonly Path glow = new Path { StrokeThickness = 11, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
    readonly Path ring = new Path { StrokeThickness = 5, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
    readonly Ellipse halo = new Ellipse { StrokeThickness = 2, Opacity = 0, IsHitTestVisible = false };
    readonly Ellipse focusDisc = new Ellipse { Opacity = 0, IsHitTestVisible = false };
    readonly Border ear;
    readonly UIElement glyph;
    readonly TextBlock pct = new TextBlock { FontSize = 15, FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI") };
    readonly TextBlock bolt = new TextBlock { Text = "\uE945", FontSize = 12, Margin = new Thickness(0, 3, 3, 0), FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") };
    readonly TextBlock label = new TextBlock { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 1, 0, 0), FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI") };
    readonly TranslateTransform lift = new TranslateTransform();
    readonly ScaleTransform haloScale = new ScaleTransform(1, 1, 33, 33);
    readonly string name;
    readonly bool isCase;
    string sig;
    int loc = -2;                    // -1 unknown, 0 out, 1 in ear, 2 in case
    string moveText; DateTime movedAt = DateTime.MinValue;
    public bool Focused { get { return (DateTime.Now - movedAt).TotalSeconds < 4; } }
    static readonly Color Green = Color.FromRgb(52, 199, 89), Red = Color.FromRgb(255, 69, 58), Blue = Color.FromRgb(10, 132, 255);

    // over-ear headphones (AirPods Max): "On head" / "Off head" / "In Smart Case" instead of ear and case words
    readonly bool overEar;

    // The headphones are shown large with a battery underneath, like the card on an iPhone, not in a ring.
    readonly Border battFill = new Border { CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(1.5) };
    readonly Border battBody = new Border { Width = 26, Height = 12.5, CornerRadius = new CornerRadius(3.8), BorderThickness = new Thickness(1.1) };
    readonly Border battNub = new Border { Width = 1.8, Height = 4.4, CornerRadius = new CornerRadius(0, 1.4, 1.4, 0), Margin = new Thickness(1, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };

    public Tile(string name, UIElement glyph, bool isCase, bool overEar = false)
    {
        this.name = name; this.glyph = glyph; this.isCase = isCase; this.overEar = overEar;
        double box = overEar ? 136 : 66;
        var g = new Grid { Width = box, Height = box };
        haloScale.CenterX = haloScale.CenterY = box / 2;
        halo.RenderTransform = haloScale;
        g.Children.Add(focusDisc); g.Children.Add(halo);
        g.Children.Add(track); g.Children.Add(glow); g.Children.Add(ring);
        var gh = new Grid(); gh.Children.Add(glyph); gh.RenderTransform = lift;
        g.Children.Add(gh);
        ear = new Border
        {
            Width = 15, Height = 15, CornerRadius = new CornerRadius(7.5), Background = new SolidColorBrush(Blue),
            BorderBrush = Brushes.White, BorderThickness = new Thickness(1.5), Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 1, 0),
            Child = new TextBlock { Text = "\uE767", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 7, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        g.Children.Add(ear);
        if (overEar) track.Visibility = focusDisc.Visibility = Visibility.Collapsed;
        Root.Children.Add(g);
        var pr = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0), Height = 21 };
        bolt.Foreground = new SolidColorBrush(Green);
        pr.Children.Add(bolt);
        if (overEar)
        {
            battBody.Child = battFill; battBody.VerticalAlignment = VerticalAlignment.Center;
            pr.Children.Add(battBody); pr.Children.Add(battNub);
        }
        pr.Children.Add(pct);
        Root.Children.Add(pr);
        Root.Children.Add(label);
    }

    string Where(int l)
    {
        if (overEar) return l == 1 ? "On head" : l == 0 ? "Off head" : l == 2 ? "In Smart Case" : "";
        return l == 1 ? "In ear" : l == 0 ? "Out" : l == 2 ? "In case" : "";
    }
    string Move(int from, int to)
    {
        if (overEar)
        {
            if (to == 1) return "On head";
            if (to == 2) return "In Smart Case";
            if (to == 0) return from == 2 ? "Out of Smart Case" : "Off head";
            return "";
        }
        if (to == 1) return "In ear";
        if (to == 2) return "In case";
        if (to == 0) return from == 2 ? "Out of case" : from == 1 ? "Out of ear" : "Out";
        return "";
    }

    // p: percent (-1 unknown); loc: where the bud is (ignored for the case); detail: extra word for the case ("Open")
    public void Set(int p, bool charging, int newLoc, string detail, bool stale, bool light, Brush fg, Brush fg2, Brush trackB, bool animate)
    {
        bool moved = !isCase && newLoc >= 0 && loc >= 0 && newLoc != loc;
        if (moved) { moveText = Move(loc, newLoc); movedAt = DateTime.Now; }
        bool focus = Focused;
        string s = p + "|" + charging + "|" + newLoc + "|" + detail + "|" + stale + "|" + light + "|" + focus;
        int prevLoc = loc;
        if (!isCase && newLoc != -2) loc = newLoc;
        if (s == sig && !moved) return;
        sig = s;
        track.Stroke = trackB;
        bool inCase = !isCase && loc == 2;
        if (p >= 0)
        {
            double f = Math.Max(0.002, Math.Min(0.998, p / 100.0)), rr = 30.5, c = 33, a = f * 2 * Math.PI;
            var fig = new PathFigure { StartPoint = new Point(c, c - rr) };
            fig.Segments.Add(new ArcSegment(new Point(c + rr * Math.Sin(a), c - rr * Math.Cos(a)), new Size(rr, rr), 0, f > 0.5, SweepDirection.Clockwise, true));
            var geo = new PathGeometry(); geo.Figures.Add(fig); geo.Freeze();
            var col = p <= 20 ? Red : Green;
            bool dim = stale || inCase;
            ring.Data = geo; glow.Data = geo;
            ring.Stroke = new SolidColorBrush(dim ? Color.FromArgb(0x80, col.R, col.G, col.B) : col);
            glow.Stroke = new SolidColorBrush(Color.FromArgb(dim ? (byte)0 : (byte)0x30, col.R, col.G, col.B));
            ring.Visibility = glow.Visibility = overEar ? Visibility.Collapsed : Visibility.Visible;
            battFill.Background = new SolidColorBrush(stale ? Color.FromArgb(0x80, col.R, col.G, col.B) : col);
            battFill.Width = Math.Max(2.5, (26 - 2 * 1.1 - 2 * 1.5) * Math.Min(1, p / 100.0));
        }
        else ring.Visibility = glow.Visibility = Visibility.Collapsed;
        battBody.BorderBrush = battNub.Background = fg2;
        battBody.Visibility = battNub.Visibility = p >= 0 ? Visibility.Visible : Visibility.Collapsed;
        pct.Text = p >= 0 ? p + "%" : "";
        pct.Foreground = stale || inCase ? fg2 : fg;
        bolt.Visibility = charging && p >= 0 ? Visibility.Visible : Visibility.Collapsed;
        ear.Visibility = !isCase && !overEar && loc == 1 ? Visibility.Visible : Visibility.Collapsed;

        // label: "Left · In ear" / "Left · Out of case" (just moved, in blue) / "Case · Open"
        string state = isCase ? detail : (focus && moveText != null ? moveText : Where(loc));
        label.Text = string.IsNullOrEmpty(state) ? name : string.IsNullOrEmpty(name) ? state : name + " \u00B7 " + state;
        label.Foreground = focus ? new SolidColorBrush(light ? Color.FromRgb(0, 113, 227) : Color.FromRgb(64, 156, 255)) : fg2;
        label.FontWeight = focus ? FontWeights.SemiBold : FontWeights.Normal;

        // glyph: lifted when out, resting when in the ear, sunk and faded when back in the case
        double y = isCase ? 0 : loc == 0 ? -4 : loc == 2 ? 3 : 0;
        double op = isCase ? 1 : loc == 2 ? (overEar ? 0.6 : 0.45) : 1;
        focusDisc.Fill = new SolidColorBrush(light ? Color.FromArgb(0x16, 10, 132, 255) : Color.FromArgb(0x26, 64, 156, 255));
        halo.Stroke = new SolidColorBrush(light ? Color.FromRgb(0, 113, 227) : Color.FromRgb(64, 156, 255));
        if (animate && moved)
        {
            var spring = new ElasticEase { Oscillations = 1, Springiness = 6, EasingMode = EasingMode.EaseOut };
            lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(y + (prevLoc == 2 ? 6 : -3), y, TimeSpan.FromMilliseconds(620)) { EasingFunction = spring });
            glyph.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(op, TimeSpan.FromMilliseconds(260)));
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            haloScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.92, 1.28, TimeSpan.FromMilliseconds(900)) { EasingFunction = ease });
            haloScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.92, 1.28, TimeSpan.FromMilliseconds(900)) { EasingFunction = ease });
            halo.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.75, 0, TimeSpan.FromMilliseconds(900)) { EasingFunction = ease });
        }
        else if (!animate)
        {
            lift.BeginAnimation(TranslateTransform.YProperty, null); lift.Y = y;
            glyph.BeginAnimation(UIElement.OpacityProperty, null); glyph.Opacity = op;
        }
        else
        {
            lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(y, TimeSpan.FromMilliseconds(300)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            glyph.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(op, TimeSpan.FromMilliseconds(260)));
        }
        double fd = focus ? 1 : 0;
        if (animate) focusDisc.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(fd, TimeSpan.FromMilliseconds(focus ? 200 : 500)));
        else { focusDisc.BeginAnimation(UIElement.OpacityProperty, null); focusDisc.Opacity = fd; }
    }

    // Another model: the same tile with another picture.
    public void SetPicture(ImageSource s, double height)
    {
        var i = glyph as Image; if (i == null) return;
        i.Source = s; i.Height = height; i.Width = height * s.Width / s.Height;
    }

    // the other tiles step back while one bud has the spotlight
    public void SetDimmed(bool dim, bool animate)
    {
        double o = dim ? 0.5 : 1;
        if (animate) Root.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(o, TimeSpan.FromMilliseconds(dim ? 220 : 450)));
        else { Root.BeginAnimation(UIElement.OpacityProperty, null); Root.Opacity = o; }
    }
}

// One line of the settings page that leads somewhere else.
class NavRow
{
    public readonly ClickPanel Root = new ClickPanel { Margin = new Thickness(0, 10, 0, 10), Background = Brushes.Transparent, Cursor = Cursors.Hand, Whole = true };
    readonly TextBlock name = new TextBlock { FontSize = 14.5, FontWeight = FontWeights.SemiBold }, note = new TextBlock { FontSize = 12, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock arrow = new TextBlock { Text = "\uE76C", FontSize = 12, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 4, 0) };
    public NavRow(string title, Action go)
    {
        name.Text = title; Access.Button(Root, title, 8);
        DockPanel.SetDock(arrow, Dock.Right); Root.Children.Add(arrow);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center }; text.Children.Add(name); text.Children.Add(note);
        Root.Children.Add(text);
        Root.MouseLeftButtonUp += delegate { go(); };
    }
    public void Set(string sentence, Brush fg, Brush fg2) { name.Foreground = fg; note.Foreground = arrow.Foreground = fg2; note.Text = sentence; System.Windows.Automation.AutomationProperties.SetHelpText(Root, sentence); }
}

// One line of the settings page: a name, one plain sentence, and an iPhone-style switch.
class SettingRow
{
    public readonly ClickPanel Root = new ClickPanel { Margin = new Thickness(0, 10, 0, 10), Background = Brushes.Transparent, Cursor = Cursors.Hand, Whole = true };
    readonly TextBlock name = new TextBlock { FontSize = 14.5, FontWeight = FontWeights.SemiBold }, note = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0), LineHeight = 16 };
    readonly Border track = new Border { Width = 46, Height = 28, CornerRadius = new CornerRadius(14), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) };
    readonly TranslateTransform slide = new TranslateTransform();
    readonly SolidColorBrush fill = new SolidColorBrush();
    bool enabled = true;
    public bool On { get; private set; }

    public SettingRow(string title, Action<bool> changed)
    {
        name.Text = title; Root.State = () => On; Access.Button(Root, title, 8);
        var knob = new Ellipse
        {
            Width = 24, Height = 24, Fill = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(2, 0, 0, 0), RenderTransform = slide,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 5, ShadowDepth = 1.2, Direction = 270, Opacity = 0.28 }
        };
        track.Child = knob; track.Background = fill;
        DockPanel.SetDock(track, Dock.Right); Root.Children.Add(track);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center }; text.Children.Add(name); text.Children.Add(note);
        Root.Children.Add(text);
        Root.MouseLeftButtonUp += delegate { if (enabled) changed(!On); };
    }

    public void Set(bool on, bool isEnabled, string sentence, Brush fg, Brush fg2, bool light, bool animate)
    {
        On = on; enabled = isEnabled;
        name.Foreground = fg; note.Foreground = fg2; note.Text = sentence; System.Windows.Automation.AutomationProperties.SetHelpText(Root, sentence);
        Root.Cursor = enabled ? Cursors.Hand : Cursors.Arrow; track.Opacity = enabled ? 1 : 0.45;
        var c = on ? Color.FromRgb(52, 199, 89) : light ? Color.FromArgb(0x2C, 60, 60, 67) : Color.FromArgb(0x3C, 255, 255, 255);
        double x = on ? 18 : 0;
        if (animate)
        {
            slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(x, TimeSpan.FromMilliseconds(240)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            fill.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(c, TimeSpan.FromMilliseconds(200)));
        }
        else
        {
            slide.BeginAnimation(TranslateTransform.XProperty, null); slide.X = x;
            fill.BeginAnimation(SolidColorBrush.ColorProperty, null); fill.Color = c;
        }
    }
}

partial class Popup : Window
{
    public event Action PrimaryClicked, ReportClicked, TeachClicked;
    public event Action<bool> AutoSwitched, SmartSwitched;
    public event Action<int> ModeClicked;          // 1 off, 2 noise cancellation, 3 transparency, 4 adaptive

    // noise control (only with the AAP service)
    readonly Border modesBg = new Border();
    readonly ClickBorder[] modeBtn = new ClickBorder[4];
    readonly TextBlock[] modeTxt = new TextBlock[4];
    bool modesOn; int modeShown = -1;

    const double GW = 388;   // card width (DIP)
    const double M = 36;     // transparent margin for the shadow
    const double R = 30;     // corner radius

    readonly DispatcherTimer hideTimer = new DispatcherTimer(), glassTimer = new DispatcherTimer();
    readonly Grid outer = new Grid(), card = new Grid();
    readonly Border shadowLayer = new Border(), glassLayer = new Border(), host = new Border();
    readonly ScaleTransform zoom = new ScaleTransform(1, 1);

    // content (built once, updated in place)
    readonly TextBlock title = new TextBlock { FontSize = 17, FontWeight = FontWeights.SemiBold };
    readonly TextBlock status = new TextBlock { FontSize = 13 };
    readonly Ellipse dot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(1, 1, 7, 0), VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock hint = new TextBlock { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 9, 0, 0) };
    readonly ClickBorder gear = RoundButton("\uE713", 14, "Settings"), btn = new ClickBorder();
    readonly TextBlock btnText = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly Tile left, right, caseT;
    // AirPods Max: one large tile in place of left / right / case
    Tile maxT; Grid batteryRow; bool overEar, noAdaptive, noOff;
    public string PreviewTitle = "AirPods Pro";

    WriteableBitmap wb; int wbW, wbH;
    byte[] lastRaw; int lastRawW, lastRawH; long lastHash; bool lastLight;
    int shW, shH;
    volatile bool glassBusy;
    bool userOpened, light, excluded, hiding;
    double dpi = 1;
    bool onPc, auto;

    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint a);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);

    static readonly Color Green = Color.FromRgb(52, 199, 89), Blue = Color.FromRgb(0, 122, 255);

    public Popup()
    {
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize; Topmost = true; ShowInTaskbar = false; ShowActivated = false;
        Width = GW + 2 * M; SizeToContent = SizeToContent.Height;
        UseLayoutRounding = true; SnapsToDevicePixels = true;
        FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI");
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);

        outer.RenderTransform = zoom; outer.RenderTransformOrigin = new Point(0.5, 0.85);
        shadowLayer.IsHitTestVisible = false;
        outer.Children.Add(shadowLayer);
        card.Margin = new Thickness(M);
        glassLayer.CornerRadius = new CornerRadius(R); glassLayer.IsHitTestVisible = false;
        glassLayer.Background = new SolidColorBrush(Color.FromArgb(0xD8, 40, 40, 46));   // until the first frame
        card.Children.Add(glassLayer);
        host.Padding = new Thickness(22, 18, 22, 20);
        card.Children.Add(host);
        outer.Children.Add(card);
        BuildClose();
        Content = outer;

        // header
        var stack = new StackPanel();
        var head = new DockPanel();
        gear.VerticalAlignment = VerticalAlignment.Top; gear.ToolTip = "Settings";
        gear.MouseLeftButtonUp += delegate { OpenSettings(true); };
        DockPanel.SetDock(gear, Dock.Right); head.Children.Add(gear);
        var titles = new StackPanel();
        titles.Children.Add(title);
        var st = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
        st.Children.Add(dot); st.Children.Add(status);
        titles.Children.Add(st);
        head.Children.Add(titles);
        stack.Children.Add(head);
        // batteries
        left = new Tile("Left", Bud(true), false); right = new Tile("Right", Bud(false), false); caseT = new Tile("Case", CaseGlyph(), true);
        var row = new Grid { Margin = new Thickness(0, 18, 0, 16) };
        for (int i = 0; i < 3; i++) row.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(left.Root, 0); Grid.SetColumn(right.Root, 1); Grid.SetColumn(caseT.Root, 2);
        row.Children.Add(left.Root); row.Children.Add(right.Root); row.Children.Add(caseT.Root);
        stack.Children.Add(row);
        batteryRow = row;
        // noise control, like Control Centre's segmented picker
        var mg = new Grid();
        string[] labels = { "Off", "Noise Cancel", "Transparency", "Adaptive" };
        for (int i = 0; i < 4; i++)
        {
            mg.ColumnDefinitions.Add(new ColumnDefinition());
            int mode = i + 1;
            var t = new TextBlock { Text = labels[i], FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var b = Access.Button(new ClickBorder { Height = 26, CornerRadius = new CornerRadius(13), Cursor = Cursors.Hand, Child = t, Background = Brushes.Transparent, State = () => modeShown == mode }, labels[i] == "Noise Cancel" ? "Noise Cancellation" : labels[i], 13);
            b.MouseLeftButtonUp += delegate { if (ModeClicked != null) ModeClicked(mode); };
            Grid.SetColumn(b, i); mg.Children.Add(b);
            modeBtn[i] = b; modeTxt[i] = t;
        }
        modesBg.Child = mg; modesBg.CornerRadius = new CornerRadius(16); modesBg.Padding = new Thickness(3);
        modesBg.Margin = new Thickness(0, 0, 0, 14); modesBg.Visibility = Visibility.Collapsed;
        stack.Children.Add(modesBg);
        BuildLinks(); stack.Children.Add(linksRow);
        // button
        btn.Height = 40; btn.CornerRadius = new CornerRadius(20); btn.Cursor = Cursors.Hand; btn.BorderThickness = new Thickness(1);
        BuildIndicator();
        var bc = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        bc.Children.Add(ind); bc.Children.Add(btnText);
        btn.Child = bc; Access.Button(btn, "Use on this PC", 20);
        btn.MouseLeftButtonUp += delegate { if (PrimaryClicked != null) PrimaryClicked(); };
        Press(btn);
        stack.Children.Add(btn);
        stack.Children.Add(hint);
        System.Windows.Automation.AutomationProperties.SetLiveSetting(status, System.Windows.Automation.AutomationLiveSetting.Polite);
        System.Windows.Automation.AutomationProperties.SetLiveSetting(newText, System.Windows.Automation.AutomationLiveSetting.Polite);
        Title = "PodPC"; KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
        mainPane = stack; BuildSettings(); BuildDevices(); BuildNew(); BuildMore();
        var panes = new Grid(); panes.Children.Add(mainPane); panes.Children.Add(setPane); panes.Children.Add(devPane); panes.Children.Add(newPane); panes.Children.Add(morePane);
        host.Child = panes;
        SizeChanged += delegate { if (IsVisible) { Place(); EnsureShadow(); } };

        SourceInitialized += delegate
        {
            var h = new WindowInteropHelper(this).Handle;
            SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x80);            // tool window: no Alt+Tab
            excluded = SetWindowDisplayAffinity(h, 0x11);                    // WDA_EXCLUDEFROMCAPTURE
            var hs = HwndSource.FromHwnd(h);
            if (hs != null && hs.CompositionTarget != null) dpi = hs.CompositionTarget.TransformToDevice.M11;
        };
        hideTimer.Tick += delegate { if (!IsMouseOver && !Editing) FadeOut(); };
        MouseEnter += delegate { hideTimer.Stop(); };
        MouseLeave += delegate { if (IsVisible && !hiding) { hideTimer.Stop(); hideTimer.Start(); } };
        Deactivated += delegate { if (userOpened) FadeOut(); };
        glassTimer.Interval = TimeSpan.FromMilliseconds(200);
        glassTimer.Tick += delegate { if (excluded && IsVisible && !hiding) KickGlass(false); };
        ApplyTheme();
    }

    static void Press(Border b)
    {
        b.RenderTransformOrigin = new Point(0.5, 0.5);
        b.MouseEnter += delegate { b.Opacity = 0.9; };
        b.MouseLeave += delegate { b.Opacity = 1; b.RenderTransform = null; };
        b.MouseLeftButtonDown += delegate { b.RenderTransform = new ScaleTransform(0.97, 0.97); };
        b.MouseLeftButtonUp += delegate { b.RenderTransform = null; };
    }

    // ------------------------------------------------------------------ show / hide
    public void ShowNear(bool byUser) { ShowNear(byUser, 6); }

    public void ShowNear(bool byUser, double seconds)
    {
        if (!byUser && (!IsVisible || hiding) && (!PopUps || FullScreenBusy())) return;
        if (!byUser && DateTime.Now < quietUntil && (!IsVisible || hiding) && !(page == 3 && newStep == 0 && !offer)) return;      // just closed with the x
        if (byUser) { userOpened = true; quietUntil = DateTime.MinValue; }
        bool wasHidden = !IsVisible || hiding || Opacity < 0.05;
        hiding = false;
        if (!IsVisible) { Opacity = 0; Show(); }
        UpdateLayout();
        Place();
        EnsureShadow();
        KickGlass(wb == null);                    // very first frame is done synchronously
        if (byUser) { Activate(); if (wasHidden) FocusPage(); }
        if (wasHidden)
        {
            userOpened = byUser;
            BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)));
            var spring = new ElasticEase { Oscillations = 1, Springiness = 7, EasingMode = EasingMode.EaseOut };
            zoom.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.92, 1, TimeSpan.FromMilliseconds(520)) { EasingFunction = spring });
            zoom.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.92, 1, TimeSpan.FromMilliseconds(520)) { EasingFunction = spring });
        }
        glassTimer.Start();
        if (page == 1 || page == 2 || page == 4) seconds = Math.Max(seconds, 30);
        if (page == 3 && newStep == 1) seconds = 120;
        hideTimer.Stop(); hideTimer.Interval = TimeSpan.FromSeconds(seconds); hideTimer.Start();
    }

    // bottom right, just above the taskbar
    void Place()
    {
        var wa = SystemParameters.WorkArea;
        Left = wa.Right - 12 - GW - M;
        Top = wa.Bottom - 12 - (ActualHeight - M);
    }

    public void HideIn(double seconds)
    {
        if (!IsVisible || hiding || settingsOpen) return;
        hideTimer.Stop(); hideTimer.Interval = TimeSpan.FromSeconds(seconds); hideTimer.Start();
    }

    // Full-screen game, video or presentation in front: don't pop up on our own (Windows' own
    // "busy" state, the same one that holds back notifications).
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    internal static bool? BusyForTest;       // the self-tests mustn't depend on what's on the screen
    public static bool FullScreenBusy()
    {
        if (BusyForTest != null) return BusyForTest.Value;
        int st; if (SHQueryUserNotificationState(out st) != 0) return false;
        return st == 2 || st == 3 || st == 4;     // QUNS_BUSY, QUNS_RUNNING_D3D_FULL_SCREEN, QUNS_PRESENTATION_MODE
    }

    public void FadeOut()
    {
        hideTimer.Stop();
        if (!IsVisible || hiding) return;
        hiding = true;
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        zoom.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        zoom.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        var a = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
        a.Completed += delegate { if (hiding) { Hide(); glassTimer.Stop(); hiding = false; userOpened = false; ShowPage(0); } };
        BeginAnimation(OpacityProperty, a);
    }

    // ------------------------------------------------------------------ content updates
    Brush Fg { get { return new SolidColorBrush(light ? Color.FromRgb(29, 29, 31) : Colors.White); } }
    Brush Fg2 { get { return new SolidColorBrush(light ? Color.FromArgb(0xA0, 30, 30, 34) : Color.FromArgb(0xB0, 255, 255, 255)); } }
    Brush Track { get { return new SolidColorBrush(light ? Color.FromArgb(0x1E, 0, 0, 0) : Color.FromArgb(0x30, 255, 255, 255)); } }

    PodState lastS; int lastCase = -1, lastL = -1, lastR = -1; Color lastDot;
    DispatcherTimer focusTimer; internal bool previewing;

    // debug: render the card over a sample backdrop to a PNG (no screen capture, no animation)
    public void SavePreview(string path, PodState s, string statusText, ImageSource backdrop)
    {
        previewing = true;
        glassLayer.Background = Brushes.Transparent; shadowLayer.Background = null;
        Render(PreviewTitle, statusText, Green, s, s != null ? s.Case : -1, statusText.StartsWith("Connected"), true, "Ctrl + Alt + A to switch");
        double W = GW + 2 * M;
        outer.Measure(new Size(W, double.PositiveInfinity));
        double H = outer.DesiredSize.Height;
        outer.Arrange(new Rect(0, 0, W, H)); outer.UpdateLayout();
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawImage(backdrop, new Rect(0, 0, W, H));
            // stand-in for the live glass: the backdrop blurred is approximated by a frosted tint
            dc.DrawRoundedRectangle(new SolidColorBrush(light ? Color.FromArgb(0xC8, 246, 246, 250) : Color.FromArgb(0xB8, 38, 38, 44)),
                new Pen(new SolidColorBrush(Color.FromArgb(0x50, 255, 255, 255)), 1), new Rect(M, M, GW, H - 2 * M), R, R);
        }
        int sc = 2;
        var bg = new RenderTargetBitmap((int)(W * sc), (int)(H * sc), 96 * sc, 96 * sc, PixelFormats.Pbgra32);
        bg.Render(dv);
        bg.Render(outer);
        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bg));
        using (var f = System.IO.File.Create(path)) enc.Save(f);
    }
    public void SetLightForPreview(bool l) { light = l; ApplyTheme(); }

    // Another pair: its batteries aren't the last one's.
    public void ResetValues() { lastS = null; lastL = lastR = lastCase = -1; UpdateValues(); }

    string maxColour;
    // Switches the card to over-ear headphones: one big tile with the headphones drawn in their colour.
    public void SetOverEar(bool on, string colour)
    {
        overEar = on;
        if (maxT != null && on && colour != maxColour) { batteryRow.Children.Remove(maxT.Root); maxT = null; }
        if (on && maxT == null)
        {
            maxColour = colour;
            var art = (Image)MaxGlyph(colour); art.Width = 114; art.Height = 114 * art.Source.Height / art.Source.Width;
            maxT = new Tile("", art, false, true);
            Grid.SetColumnSpan(maxT.Root, 3);
            batteryRow.Children.Add(maxT.Root);
        }
        left.Root.Visibility = right.Root.Visibility = caseT.Root.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        if (maxT != null) maxT.Root.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        UpdateValues(); UpdateModes();
    }

    public static void Previews(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);
        // a soft wallpaper-like backdrop
        var wall = new DrawingVisual();
        using (var dc = wall.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(38, 52, 92), Color.FromRgb(120, 64, 110), 35), null, new Rect(0, 0, 460, 520));
            dc.DrawEllipse(new RadialGradientBrush(Color.FromArgb(0xA0, 255, 160, 90), Color.FromArgb(0, 255, 160, 90)), null, new Point(380, 120), 220, 220);
            dc.DrawEllipse(new RadialGradientBrush(Color.FromArgb(0x90, 80, 170, 255), Color.FromArgb(0, 80, 170, 255)), null, new Point(60, 420), 260, 260);
        }
        var wb = new RenderTargetBitmap(460, 520, 96, 96, PixelFormats.Pbgra32); wb.Render(wall); wb.Freeze();
        Func<int, bool, int, bool, int, bool, bool, PodState> st = (l, lEar, r, rEar, c, both, lid) => new PodState
        {
            L = l, R = r, Case = c, LEar = lEar, REar = rEar, BothInCase = both, LidOpen = lid,
            LChg = both, RChg = both, CaseChg = false, At = DateTime.Now
        };
        foreach (bool lt in new[] { false, true })
        {
            string sfx = lt ? "-light" : "-dark";
            var p = new Popup(); p.SetLightForPreview(lt);
            p.SavePreview(System.IO.Path.Combine(dir, "1-case-open" + sfx + ".png"), st(80, false, 80, false, 50, true, true), "Case open", wb);
            p.SavePreview(System.IO.Path.Combine(dir, "2-left-out" + sfx + ".png"), st(80, false, -1, false, -1, false, true), "Left out of case", wb);
            p.SavePreview(System.IO.Path.Combine(dir, "3-left-in-ear" + sfx + ".png"), st(80, true, -1, false, -1, false, true), "Left in ear", wb);
            foreach (int md in new[] { 0x2019, 0x200F }) { var pm = new Popup(); pm.SetLightForPreview(lt); pm.SetModel(md); pm.PreviewTitle = md == 0x2019 ? "AirPods 4" : "AirPods 2"; pm.SavePreview(System.IO.Path.Combine(dir, "20-model-" + md.ToString("X4") + sfx + ".png"), st(80, false, 80, false, 50, true, true), "Case open", wb); }
            var q = new Popup(); q.SetLightForPreview(lt);
            var s4 = st(78, true, 80, false, 50, false, true); s4.RChg = true;
            q.SavePreview(System.IO.Path.Combine(dir, "4-left-only-settled" + sfx + ".png"), s4, "Left in ear \u00B7 Right in case", wb);
            var r = new Popup(); r.SetLightForPreview(lt);
            r.SetModes(true, 4, false, true);
            r.SavePreview(System.IO.Path.Combine(dir, "5-both-in-ear" + sfx + ".png"), st(78, true, 77, true, 50, false, false), "Connected to this PC", wb);
            foreach (bool pc in new[] { true, false })
            {
                var tw = new Popup(); tw.SetLightForPreview(lt); tw.SetModes(true, 4, false, true); tw.PrimaryLabel = pc ? "Send back to iPhone" : "Use on this PC";
                tw.SetLinks(pc ? "Sam\u2019s iPhone" : "Samantha\u2019s work iPhone 17 Pro", "iPhone", pc, pc ? "Playing" : "Connected", pc ? "Connected" : "Playing");
                tw.SavePreview(System.IO.Path.Combine(dir, "21-two-devices-" + (pc ? "pc" : "phone") + sfx + ".png"), st(78, true, 77, true, 50, false, false), pc ? "Connected to this PC" : "On your iPhone \u00B7 ready here too", wb);
            }
            var bd0 = new Popup(); bd0.SetLightForPreview(lt);
            bd0.SavePreview(System.IO.Path.Combine(dir, "12-bluetooth" + sfx + ".png"), null, "Bluetooth isn't working", wb);
            var se = new Popup(); se.SetLightForPreview(lt); se.SetModes(true, 4, false, true);
            se.previewing = true; se.SetSettings(true, true, 1); se.SetNotes(null, null, "AirPods Pro 3, Living room Max"); se.OpenSettings(true);
            se.SavePreview(System.IO.Path.Combine(dir, "10-settings" + sfx + ".png"), st(78, true, 77, true, 50, false, false), "Connected to this PC", wb);
            var sn = new Popup(); sn.SetLightForPreview(lt); sn.previewing = true; sn.SetSettings(true, false, 2); sn.OpenSettings(true);
            sn.SavePreview(System.IO.Path.Combine(dir, "11-settings-basic" + sfx + ".png"), st(78, true, 77, true, 50, false, false), "Connected to this PC", wb);
            var hb = new Popup(); hb.SetLightForPreview(lt); hb.previewing = true; hb.SetSettings(false, false, 3); hb.SetNotes("Off until you've used these on this PC once.", "Xbox Wireless Controller", "Studio pair"); hb.OpenSettings(true);
            hb.SavePreview(System.IO.Path.Combine(dir, "13-settings-controller" + sfx + ".png"), st(78, true, 77, true, 50, false, false), "Connected to this PC", wb);
            var mo = new Popup(); mo.SetLightForPreview(lt); mo.previewing = true; mo.SetOptions(true, true, true, true, false, false, true); mo.ShowPage(4);
            mo.SavePreview(System.IO.Path.Combine(dir, "17-more" + sfx + ".png"), st(78, true, 77, true, 50, false, false), "", wb);
            var of = new Popup(); of.SetLightForPreview(lt); of.previewing = true; of.ShowOffer("Tell you about new versions?", "PodPC would ask GitHub once a day. It sends nothing about you, and never installs anything by itself.", "Yes please", "No thanks", null, null);
            of.SavePreview(System.IO.Path.Combine(dir, "18-updates-question" + sfx + ".png"), st(78, true, 77, true, 50, false, false), "", wb);
            var bo = new Popup(); bo.SetLightForPreview(lt); bo.PrimaryLabel = "Turn on Bluetooth";
            bo.SavePreview(System.IO.Path.Combine(dir, "19-bluetooth-off" + sfx + ".png"), null, "Bluetooth is off", wb);
            foreach (int stp in new[] { 0, 1, 2 })
            {
                var nw = new Popup(); nw.SetLightForPreview(lt);
                nw.PreviewNew(stp == 2 ? "AirPods 3" : "AirPods Max 2", stp != 2, false, stp, stp == 1 ? App.HowToFlash(0x202D) : "They're set up on this PC. You can name them under Settings \u203A Known devices.");
                nw.SavePreview(System.IO.Path.Combine(dir, "16-new-" + stp + sfx + ".png"), st(78, true, 77, true, 50, false, false), "", wb);
            }
            foreach (string ed in new[] { null, "B" })
            {
                var kd = new Popup(); kd.SetLightForPreview(lt); kd.previewing = true; kd.SetModes(true, 4, false, true);
                kd.SetDevices(new System.Collections.Generic.List<DeviceItem> {
                    new DeviceItem { Id = "A", Title = "AirPods Pro 3", Note = "L 78% R 77% \u00B7 connected", Kind = "buds", Current = true, CanUse = true },
                    new DeviceItem { Id = "B", Title = "Living room Max", Custom = "Living room Max", Note = "AirPods Max 2 \u00B7 90% \u00B7 nearby", Kind = "overear", Colour = "midnight", CanUse = true },
                    new DeviceItem { Id = "C", Title = "Old pair", Custom = "Old pair", Note = "AirPods 3 \u00B7 not paired with this PC", Kind = "buds", CanRemove = true },
                    new DeviceItem { Id = "H", Title = "iPhone", Note = "connected to your AirPods", Kind = "iPhone", IsHost = true },
                    new DeviceItem { Id = "I", Title = "Travel iPad", Custom = "Travel iPad", Note = "iPad \u00B7 has shared your AirPods", Kind = "iPad", IsHost = true, CanRemove = true } });
                kd.ShowPage(2); if (ed != null) kd.Edit(ed);
                kd.SavePreview(System.IO.Path.Combine(dir, (ed == null ? "14-devices" : "15-devices-rename") + sfx + ".png"), st(78, true, 77, true, 50, false, false), "Connected to this PC", wb);
            }
            // AirPods Max 2 (PRODUCT)RED: awake out of the Smart Case, then on the head, then charging
            foreach (string col in new[] { "red", "midnight" })
            {
                App.OverEar = true;
                var mx = new Popup(); mx.SetLightForPreview(lt); mx.SetOverEar(true, col); mx.PreviewTitle = "AirPods Max";
                Func<int, bool, bool, bool, PodState> ms = (b, head, sc, chg) => new PodState { L = b, R = b, LEar = head, REar = head, BothInCase = sc, LChg = chg, RChg = chg, Case = -1, At = DateTime.Now };
                mx.SavePreview(System.IO.Path.Combine(dir, "6-max-" + col + "-off-head" + sfx + ".png"), ms(90, false, false, false), "Nearby, not being worn", wb);
                mx.SavePreview(System.IO.Path.Combine(dir, "7-max-" + col + "-on-head" + sfx + ".png"), ms(90, true, false, false), "Connected to this PC", wb);
                mx.SavePreview(System.IO.Path.Combine(dir, "8-max-" + col + "-charging" + sfx + ".png"), ms(15, false, false, true), "Charging", wb);
                App.OverEar = false;
                // the artwork on its own, large, for checking the detail
                var big = (FrameworkElement)MaxGlyph(col); big.Width = 400; big.Height = 360;
                var bd = new Border { Width = 440, Height = 400, Background = new SolidColorBrush(lt ? Color.FromRgb(242, 242, 247) : Color.FromRgb(28, 28, 32)), Child = big };
                bd.Measure(new Size(440, 400)); bd.Arrange(new Rect(0, 0, 440, 400)); bd.UpdateLayout();
                var rb = new RenderTargetBitmap(880, 800, 192, 192, PixelFormats.Pbgra32); rb.Render(bd);
                var pe = new PngBitmapEncoder(); pe.Frames.Add(BitmapFrame.Create(rb));
                using (var f = System.IO.File.Create(System.IO.Path.Combine(dir, "9-max-" + col + "-large" + sfx + ".png"))) pe.Save(f);
            }
        }
    }

    // ---- connect progress: spinning ring -> white disc with a green tick drawn in (Apple style)
    readonly Grid ind = new Grid { Width = 20, Height = 20, Margin = new Thickness(0, 0, 9, 0), Visibility = Visibility.Collapsed };
    Ellipse ringTrack, ringArc, okDisc; Path okTick;
    readonly RotateTransform spin = new RotateTransform(0, 10, 10);
    readonly ScaleTransform okScale = new ScaleTransform(0, 0, 10, 10);
    int phase;                                   // 0 normal, 1 connecting, 2 ready
    public int Phase { get { return phase; } }

    void BuildIndicator()
    {
        ringTrack = new Ellipse { Stroke = new SolidColorBrush(Color.FromArgb(0x55, 255, 255, 255)), StrokeThickness = 2.4 };
        // arc = 28% of the circumference, round caps, spun continuously
        ringArc = new Ellipse { Stroke = Brushes.White, StrokeThickness = 2.4, StrokeDashCap = PenLineCap.Round,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            StrokeDashArray = new DoubleCollection { 6.4, 30 }, RenderTransform = spin };
        okDisc = new Ellipse { Fill = Brushes.White, RenderTransform = okScale };
        okTick = new Path
        {
            Data = Geometry.Parse("M5.6,10.4 L8.7,13.4 L14.5,7.2"), Stroke = new SolidColorBrush(Green), StrokeThickness = 2.3,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            StrokeDashArray = new DoubleCollection { 6.2, 6.2 }, StrokeDashOffset = 6.2
        };
        ind.Children.Add(ringTrack); ind.Children.Add(ringArc); ind.Children.Add(okDisc); ind.Children.Add(okTick);
    }

    public void SetPhase(int p)
    {
        if (p == phase) return;
        phase = p;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        if (p == 1)
        {
            ind.Visibility = Visibility.Visible;
            ringTrack.Opacity = 1; ringArc.Opacity = 1; okDisc.Opacity = 1; okScale.ScaleX = okScale.ScaleY = 0;
            okTick.BeginAnimation(Shape.StrokeDashOffsetProperty, null); okTick.StrokeDashOffset = 6.2;
            spin.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(850)) { RepeatBehavior = RepeatBehavior.Forever });
            ind.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        }
        else if (p == 2)
        {
            ind.Visibility = Visibility.Visible;
            ringArc.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(140)));
            ringTrack.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(140)));
            var pop = new DoubleAnimation(0.4, 1, TimeSpan.FromMilliseconds(420)) { EasingFunction = new BackEase { Amplitude = 0.45, EasingMode = EasingMode.EaseOut } };
            okScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            okScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
            okTick.BeginAnimation(Shape.StrokeDashOffsetProperty, new DoubleAnimation(6.2, 0, TimeSpan.FromMilliseconds(300)) { BeginTime = TimeSpan.FromMilliseconds(160), EasingFunction = ease });
        }
        else
        {
            spin.BeginAnimation(RotateTransform.AngleProperty, null);
            ind.Visibility = Visibility.Collapsed;
        }
        UpdateValues();
        if (IsVisible) btnText.BeginAnimation(OpacityProperty, new DoubleAnimation(0.3, 1, TimeSpan.FromMilliseconds(220)));
        btn.Cursor = p == 1 ? Cursors.Arrow : Cursors.Hand;
    }
    public string PrimaryLabel;

    public void Render(string titleText, string statusText, Color dotColor, PodState s, int lastCaseVal, bool isOnPc, bool isAuto, string hintText)
    {
        title.Text = titleText;
        if (status.Text != statusText)
        {
            status.Text = statusText;
            if (IsVisible) Access.Announce(status);
            if (IsVisible) status.BeginAnimation(OpacityProperty, new DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(220)));
        }
        lastDot = dotColor; dot.Fill = new SolidColorBrush(dotColor);
        hint.Text = hintText;
        lastS = s; lastCase = lastCaseVal; onPc = isOnPc; auto = isAuto;
        UpdateValues();
    }

    void UpdateValues()
    {
        var s = lastS;
        Brush fg = Fg, fg2 = Fg2, tr = Track;
        title.Foreground = fg; status.Foreground = fg2; hint.Foreground = fg2; hint.Opacity = 0.8;
        int caseVal = s != null && s.Case >= 0 ? s.Case : lastCase;
        // A bud in the case isn't the one broadcasting, so its battery is often missing from the advert:
        // show the last level we knew, faded, rather than a dash.
        if (s != null && s.L >= 0) lastL = s.L;
        if (s != null && s.R >= 0) lastR = s.R;
        int lv = s != null && s.L >= 0 ? s.L : lastL, rv = s != null && s.R >= 0 ? s.R : lastR;
        int ll = s == null ? -1 : App.Loc(s, true), rl = s == null ? -1 : App.Loc(s, false);
        bool anim = IsVisible && !previewing;
        bool lf = false, rf = false;
        if (overEar)
        {
            int bv = Math.Max(lv, rv);
            maxT.Set(bv, s != null && (s.LChg || s.RChg), ll, null, s == null || (s.L < 0 && s.R < 0), light, fg, fg2, tr, anim);
            lf = maxT.Focused;      // keeps the card refreshing until the "On head" highlight fades
        }
        else
        {
        left.Set(lv, s != null && s.LChg, ll, null, s == null || s.L < 0, light, fg, fg2, tr, anim);
        right.Set(rv, s != null && s.RChg, rl, null, s == null || s.R < 0, light, fg, fg2, tr, anim);
        caseT.Set(caseVal, s != null && s.CaseChg, -2, s != null && s.LidOpen && (ll == 2 || rl == 2 || s.BothInCase) ? "Open" : null,
            s == null || (s.Case < 0 && caseVal >= 0), light, fg, fg2, tr, anim);
        lf = left.Focused; rf = right.Focused;
        left.SetDimmed((rf && !lf), anim); right.SetDimmed((lf && !rf), anim); caseT.SetDimmed(lf || rf, anim);
        }
        if ((lf || rf) && focusTimer == null)
        {
            focusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.1) };
            focusTimer.Tick += delegate { focusTimer.Stop(); focusTimer = null; UpdateValues(); };
            focusTimer.Start();
        }
        gear.Background = Neutral(); gear.BorderBrush = Rim(); ((TextBlock)gear.Child).Foreground = fg2;
        // primary button: blue tinted glass to take, clear glass to give back
        if (phase == 1) { btnText.Text = "Connecting\u2026"; btnText.Foreground = Brushes.White; btn.Background = GlassTint(Blue, 0xE0); }
        else if (phase == 2) { btnText.Text = "Ready \u00B7 press play"; btnText.Foreground = Brushes.White; btn.Background = GlassTint(Green, 0xD8); }
        else
        {
            btnText.Text = PrimaryLabel ?? (onPc ? "Send back to iPhone" : "Use on this PC");
            btnText.Foreground = onPc ? fg : Brushes.White;
            btn.Background = onPc ? Neutral() : GlassTint(Blue, 0xE0);
        }
        btn.BorderBrush = Rim(); System.Windows.Automation.AutomationProperties.SetName(btn, btnText.Text);
    }

    Brush Neutral()
    {
        return new LinearGradientBrush(
            light ? Color.FromArgb(0x8C, 255, 255, 255) : Color.FromArgb(0x30, 255, 255, 255),
            light ? Color.FromArgb(0x60, 255, 255, 255) : Color.FromArgb(0x1A, 255, 255, 255), 90);
    }
    static Brush GlassTint(Color c, byte a)
    {
        return new LinearGradientBrush(new GradientStopCollection {
            new GradientStop(Color.FromArgb(a, (byte)Math.Min(255, c.R + 40), (byte)Math.Min(255, c.G + 40), (byte)Math.Min(255, c.B + 25)), 0),
            new GradientStop(Color.FromArgb((byte)(a - 0x18), c.R, c.G, c.B), 0.55),
            new GradientStop(Color.FromArgb((byte)(a - 0x10), (byte)(c.R * 0.85), (byte)(c.G * 0.85), (byte)(c.B * 0.9)), 1) }, 90);
    }
    static Brush Rim()
    {
        return new LinearGradientBrush(new GradientStopCollection {
            new GradientStop(Color.FromArgb(0xD0, 255, 255, 255), 0),
            new GradientStop(Color.FromArgb(0x14, 255, 255, 255), 0.4),
            new GradientStop(Color.FromArgb(0x14, 255, 255, 255), 0.7),
            new GradientStop(Color.FromArgb(0x70, 255, 255, 255), 1) }, new Point(0, 0), new Point(1, 1));
    }

    void ApplyTheme() { UpdateValues(); UpdateModes(); UpdateLinks(); UpdateSettings(false); if (page == 2 && !Editing) DrawDevices(); PaintNew(); PaintClose(); UpdateMore(false); }

    public void SetModes(bool show, int mode, bool offOk, bool adaptiveOk)
    {
        if (show == modesOn && mode == modeShown && noOff == !offOk && noAdaptive == !adaptiveOk) return;
        modesOn = show; modeShown = mode; noOff = !offOk; noAdaptive = !adaptiveOk;
        UpdateModes();
    }
    void UpdateModes()
    {
        modesBg.Visibility = modesOn ? Visibility.Visible : Visibility.Collapsed;
        modesBg.Background = new SolidColorBrush(light ? Color.FromArgb(0x16, 0, 0, 0) : Color.FromArgb(0x1C, 255, 255, 255));
        foreach (int k in new[] { 0, 3 })
        {
            bool gone = k == 0 ? noOff : noAdaptive;
            modeBtn[k].Visibility = gone ? Visibility.Collapsed : Visibility.Visible;
            ((Grid)modeBtn[0].Parent).ColumnDefinitions[k].Width = gone ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        }
        for (int i = 0; i < 4; i++)
        {
            bool on = modeShown == i + 1;
            modeBtn[i].Background = on ? new SolidColorBrush(light ? Colors.White : Color.FromArgb(0x40, 255, 255, 255)) : (Brush)Brushes.Transparent;
            modeTxt[i].Foreground = on ? Fg : Fg2;
            modeTxt[i].FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    // ------------------------------------------------------------------ settings, on the back of the same card
    // Two switches. Everything else PodPC decides for itself.
    FrameworkElement mainPane; DockPanel setPane; int page;      // 0 the front, 1 settings, 2 known devices, 3 new AirPods or a question, 4 more options
    bool settingsOpen { get { return page != 0; } }
    readonly ClickBorder backBtn = RoundButton("\uE76B", 11, "Back"); readonly Border setGroup = new Border { CornerRadius = new CornerRadius(18), Padding = new Thickness(16, 4, 14, 4) };
    readonly TextBlock setTitle = new TextBlock { Text = "Settings", FontSize = 17, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 1) };
    readonly Border setLine = new Border { Height = 1 };
    readonly ClickText foot = new ClickText { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
    readonly ClickText reportLink = Link("Report a problem"), teachLink = Link("Teach PodPC"), moreLink = Link("More options");
    SettingRow autoRow, smartRow; NavRow devicesRow; readonly Border setLine2 = new Border { Height = 1 }; string autoNote, heldBack, devicesNote = "";
    bool smartOn; int smartState = 1;
    public bool CanTeach;

    static ClickBorder RoundButton(string icon, double size, string name)
    {
        var b = new ClickBorder
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Cursor = Cursors.Hand,
            Child = new TextBlock { Text = icon, FontSize = size, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        Press(b);
        return Access.Button(b, name, 14);
    }
    static ClickText Link(string text) { return Access.Button(new ClickText { Text = text, FontSize = 12, Cursor = Cursors.Hand, Background = Brushes.Transparent, Padding = new Thickness(0, 4, 0, 4), VerticalAlignment = VerticalAlignment.Center }, text, 4); }

    void BuildSettings()
    {
        autoRow = new SettingRow("Switch automatically", on => { auto = on; UpdateSettings(true); if (AutoSwitched != null) AutoSwitched(on); });
        smartRow = new SettingRow("Smart listening", on =>
        {
            if (smartState == 3) { if (AllowClicked != null) AllowClicked(); return; }
            smartOn = on; UpdateSettings(true); if (SmartSwitched != null) SmartSwitched(on);
        });
        devicesRow = new NavRow("Known devices", () => ShowPage(2));
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 16) };
        backBtn.MouseLeftButtonUp += delegate { OpenSettings(false); };
        head.Children.Add(backBtn); head.Children.Add(setTitle);
        var rows = new StackPanel(); rows.Children.Add(autoRow.Root); rows.Children.Add(setLine); rows.Children.Add(smartRow.Root); rows.Children.Add(setLine2); rows.Children.Add(devicesRow.Root);
        setGroup.Child = rows;
        var bottom = new DockPanel { Margin = new Thickness(4, 12, 4, 0), LastChildFill = false };
        reportLink.MouseLeftButtonUp += delegate { if (ReportClicked != null) ReportClicked(); };
        teachLink.MouseLeftButtonUp += delegate { if (TeachClicked != null) TeachClicked(); };
        moreLink.MouseLeftButtonUp += delegate { ShowPage(4); };
        teachLink.Margin = moreLink.Margin = new Thickness(16, 0, 0, 0);
        Access.Button(foot, "PodPC", 4); SetUpdate(null);
        foot.Cursor = Cursors.Hand; foot.ToolTip = "See what's new and check for updates (opens GitHub)"; foot.Background = Brushes.Transparent;
        foot.MouseLeftButtonUp += delegate { try { System.Diagnostics.Process.Start("https://github.com/jallkay/PodPC/releases/latest"); } catch { } };
        DockPanel.SetDock(foot, Dock.Right); bottom.Children.Add(foot);
        bottom.Children.Add(reportLink); bottom.Children.Add(moreLink); bottom.Children.Add(teachLink);
        setPane = new DockPanel { Visibility = Visibility.Collapsed, LastChildFill = false };
        DockPanel.SetDock(head, Dock.Top); DockPanel.SetDock(setGroup, Dock.Top); DockPanel.SetDock(bottom, Dock.Bottom);
        setPane.Children.Add(head); setPane.Children.Add(setGroup); setPane.Children.Add(bottom);
    }

    // auto: a sentence instead of the usual one; held: the controller that keeps the hand-over service from starting
    public void SetNotes(string auto, string held, string devices)
    {
        if (autoNote == auto && heldBack == held && devicesNote == devices) return;
        autoNote = auto; heldBack = held; devicesNote = devices;
        UpdateSettings(false);
    }

    // smart: 0 these AirPods can't do it, 1 ready, 2 needs the hand-over service, 3 the service is held back by a controller
    public void SetSettings(bool autoOn, bool smart, int state)
    {
        if (auto == autoOn && smartOn == smart && smartState == state && autoRow.On == autoOn) return;
        auto = autoOn; smartOn = smart; smartState = state;
        UpdateSettings(settingsOpen);
    }

    void UpdateSettings(bool animate)
    {
        if (setPane == null) return;
        Brush fg = Fg, fg2 = Fg2;
        backBtn.Background = Neutral(); backBtn.BorderBrush = Rim(); ((TextBlock)backBtn.Child).Foreground = fg;
        setTitle.Foreground = fg; foot.Foreground = fg2; setLine.Background = setLine2.Background = Track;
        devicesRow.Set(devicesNote == "" ? "Your AirPods and their names." : devicesNote, fg, fg2);
        setGroup.Background = new SolidColorBrush(light ? Color.FromArgb(0x7A, 255, 255, 255) : Color.FromArgb(0x18, 255, 255, 255));
        if (newer) foot.Foreground = new SolidColorBrush(light ? Color.FromRgb(0, 102, 204) : Color.FromRgb(90, 170, 255));
        reportLink.Foreground = teachLink.Foreground = moreLink.Foreground = new SolidColorBrush(light ? Color.FromRgb(0, 102, 204) : Color.FromRgb(90, 170, 255));
        teachLink.Visibility = CanTeach ? Visibility.Visible : Visibility.Collapsed;
        autoRow.Set(auto, true, autoNote ?? "Play something on this PC and your " + (overEar ? "headphones" : "AirPods") + " come over.", fg, fg2, light, animate);
        smartRow.Set(smartOn && smartState == 1, smartState == 1 || smartState == 3, smartState == 3 ? "Off while " + heldBack + " is paired. Click to allow it." : smartState == 2 ? "Needs Mac-style hand-over. Run PodPC Setup to add it."
            : "Adapts to the noise around you, and turns the sound down when you talk.", fg, fg2, light, animate);
        smartRow.Root.Visibility = setLine.Visibility = smartState == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // self-test: clicks through the settings page of a card shown off-screen
    public string ClickThrough()
    {
        var log = new System.Collections.Generic.List<string>();
        AutoSwitched += on => log.Add("auto " + on); SmartSwitched += on => log.Add("smart " + on);
        ReportClicked += () => log.Add("report"); ModeClicked += m => log.Add("mode " + m);
        Action<UIElement> click = e => e.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
        SetModes(true, 2, false, true); SetSettings(true, false, 1);
        Left = Top = -5000; Opacity = 0; Show(); UpdateLayout(); double h = ActualHeight;
        click(modeBtn[3]);
        click(gear); UpdateLayout(); log.Add(settingsOpen && setPane.IsVisible && !mainPane.IsVisible ? "open" : "NOT OPEN");
        log.Add(Math.Abs(ActualHeight - h) < 1 ? "same size" : "size " + h + " -> " + ActualHeight);
        click(autoRow.Root); click(smartRow.Root); click(reportLink);
        SetSettings(false, false, 2); click(smartRow.Root);         // greyed out: must do nothing
        SetSettings(false, true, 1); log.Add(!autoRow.On && smartRow.On ? "shows false/true" : "WRONG STATE");
        click(backBtn); log.Add(!settingsOpen && mainPane.IsVisible && !setPane.IsVisible ? "closed" : "NOT CLOSED");
        Close();
        return string.Join(", ", log);
    }

    public void ShowSettings() { OpenSettings(true); ShowNear(true, 30); }

    public void CloseSettings() { ShowPage(0); }
    void OpenSettings(bool open) { ShowPage(open ? 1 : 0); }

    void ShowPage(int to)
    {
        if (to == page) return;
        bool open = to > page; page = to;
        StopEditing(); UpdateSettings(false);
        if (to == 2) { devHint.Text = UsualHint; if (DevicesOpened != null) DevicesOpened(); DrawDevices(); devScroll.ScrollToTop(); }
        // The front stays in the layout, so the card keeps its size while it turns to the settings and back.
        mainPane.Visibility = to == 0 ? Visibility.Visible : Visibility.Hidden;
        setPane.Visibility = to == 1 ? Visibility.Visible : Visibility.Collapsed; devPane.Visibility = to == 2 ? Visibility.Visible : Visibility.Collapsed;
        newPane.Visibility = to == 3 ? Visibility.Visible : Visibility.Collapsed; if (to == 3) PaintNew(); else offer = false;
        morePane.Visibility = to == 4 ? Visibility.Visible : Visibility.Collapsed; if (to == 4) UpdateMore(false);
        FocusPage();
        FrameworkElement show = to == 0 ? mainPane : to == 1 ? setPane : to == 2 ? devPane : to == 3 ? (FrameworkElement)newPane : morePane;
        if (!IsVisible || previewing) return;
        var t = new TranslateTransform(); show.RenderTransform = t;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        t.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(open ? 22 : -22, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        show.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
        hideTimer.Stop(); hideTimer.Interval = TimeSpan.FromSeconds(open ? 30 : 6); if (!IsMouseOver) hideTimer.Start();
    }

    // ------------------------------------------------------------------ glass pipeline
    void KickGlass(bool sync)
    {
        if (glassBusy) return;
        if (!excluded && IsVisible && Opacity > 0.01 && wb != null) return;   // can't see behind ourselves
        int x = (int)Math.Round(Left * dpi), y = (int)Math.Round(Top * dpi);
        int w = (int)Math.Ceiling(ActualWidth * dpi), h = (int)Math.Ceiling(ActualHeight * dpi);
        int gw = (int)Math.Round(card.ActualWidth * dpi), gh = (int)Math.Round(card.ActualHeight * dpi);
        int g0 = (int)Math.Round(M * dpi);
        if (w <= 0 || h <= 0 || gw <= 0 || gh <= 0) return;
        double d = dpi; bool lt = light;
        glassBusy = true;
        Action work = () =>
        {
            byte[] outp = null; double lum = -1; byte[] raw = null;
            try
            {
                raw = Capture(x + g0, y + g0, gw, gh);           // just the card
                long hash = Hash(raw, gw, gh);
                bool same = hash == lastHash && lt == lastLight && wbW == gw && wbH == gh;
                if (!same)
                {
                    outp = new byte[gw * gh * 4];
                    Process(raw, gw, gh, 0, 0, gw, gh, R * d, d, lt, outp, out lum);
                    lastHash = hash; lastLight = lt;
                }
            }
            catch { }
            Action apply = () =>
            {
                glassBusy = false;
                if (outp == null) return;
                if (wb == null || wbW != gw || wbH != gh)
                {
                    wb = new WriteableBitmap(gw, gh, 96 * d, 96 * d, PixelFormats.Pbgra32, null);
                    wbW = gw; wbH = gh;
                    glassLayer.Background = new ImageBrush(wb) { Stretch = Stretch.Fill };
                }
                wb.WritePixels(new Int32Rect(0, 0, gw, gh), outp, gw * 4, 0);
                bool nl = light ? lum > 0.48 : lum > 0.62;           // adaptive tint with hysteresis
                if (lum >= 0 && nl != light) { light = nl; ApplyTheme(); lastHash = 0; }
            };
            if (sync) apply(); else Dispatcher.BeginInvoke(apply);
        };
        if (sync) work(); else Task.Run(work);
    }

    static byte[] Capture(int x, int y, int w, int h)
    {
        var raw = new byte[w * h * 4];
        using (var bmp = new SD.Bitmap(w, h, SD.Imaging.PixelFormat.Format32bppArgb))
        {
            using (var g = SD.Graphics.FromImage(bmp)) g.CopyFromScreen(x, y, 0, 0, new SD.Size(w, h));
            var bd = bmp.LockBits(new SD.Rectangle(0, 0, w, h), SD.Imaging.ImageLockMode.ReadOnly, SD.Imaging.PixelFormat.Format32bppArgb);
            for (int row = 0; row < h; row++) Marshal.Copy(bd.Scan0 + row * bd.Stride, raw, row * w * 4, w * 4);
            bmp.UnlockBits(bd);
        }
        return raw;
    }

    static long Hash(byte[] raw, int gw, int gh)
    {
        long hsh = gw * 31 + gh;
        for (int i = 0; i < raw.Length; i += 53) hsh = hsh * 1000003 ^ raw[i];
        return hsh;
    }

    static void Process(byte[] src, int w, int h, int gx, int gy, int gw, int gh, double rad, double dpi, bool light, byte[] dst, out double lum)
    {
        const int S = 4;                                    // blur at 1/4 size: soft but not mushy
        int sw = gw / S + 2, sh = gh / S + 2;
        var r = new float[sw * sh]; var g = new float[sw * sh]; var b = new float[sw * sh];
        double lsum = 0;
        for (int sy = 0; sy < sh; sy++)
            for (int sx = 0; sx < sw; sx++)
            {
                float ar = 0, ag = 0, ab = 0;
                for (int yy = 0; yy < S; yy++)
                {
                    int py = Math.Min(h - 1, Math.Max(0, gy + sy * S + yy));
                    for (int xx = 0; xx < S; xx++)
                    {
                        int px = Math.Min(w - 1, Math.Max(0, gx + sx * S + xx));
                        int o = (py * w + px) * 4;
                        ab += src[o]; ag += src[o + 1]; ar += src[o + 2];
                    }
                }
                int i = sy * sw + sx; const float n = S * S; r[i] = ar / n; g[i] = ag / n; b[i] = ab / n;
                lsum += 0.2126 * r[i] + 0.7152 * g[i] + 0.0722 * b[i];
            }
        lum = lsum / (sw * sh) / 255.0;
        for (int pass = 0; pass < 3; pass++) { Blur(r, sw, sh, 2); Blur(g, sw, sh, 2); Blur(b, sw, sh, 2); }

        double band = 24 * dpi, cx = gw / 2.0, cy = gh / 2.0, hx = gw / 2.0 - rad, hy = gh / 2.0 - rad;
        double rimW = 1.0 * dpi;
        double tintA = light ? 0.40 : 0.30, tintC = light ? 250 : 18;
        for (int y = 0; y < gh; y++)
        {
            double sheen = y < gh * 0.5 ? 1 - y / (gh * 0.5) : 0; sheen = sheen * sheen * (light ? 16 : 22);
            for (int x = 0; x < gw; x++)
            {
                int o = (y * gw + x) * 4;
                double px = x + 0.5 - cx, py = y + 0.5 - cy;
                double qx = Math.Abs(px) - hx, qy = Math.Abs(py) - hy;
                double ox = Math.Max(qx, 0), oy = Math.Max(qy, 0);
                double dOut = Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0) - rad;
                double alpha = Math.Min(1, Math.Max(0, 0.5 - dOut));
                if (alpha <= 0) { dst[o] = dst[o + 1] = dst[o + 2] = dst[o + 3] = 0; continue; }
                double dIn = -dOut;
                double nx, ny;
                if (qx > 0 && qy > 0) { double l = Math.Sqrt(ox * ox + oy * oy); nx = ox / l * Math.Sign(px); ny = oy / l * Math.Sign(py); }
                else if (qx > qy) { nx = Math.Sign(px); ny = 0; }
                else { nx = 0; ny = Math.Sign(py); }

                // lens bevel: a circular profile so the bend is strong right at the rim only
                double t = Math.Max(0, 1 - dIn / band);
                double off = band * (1 - Math.Sqrt(Math.Max(0, 1 - t * t))) * 1.35;
                double fr = 1 + 0.16 * t;                          // chromatic fringe grows toward the rim
                double cr = Sample(r, sw, sh, (x - nx * off * fr) / S, (y - ny * off * fr) / S);
                double cg = Sample(g, sw, sh, (x - nx * off) / S, (y - ny * off) / S);
                double cb = Sample(b, sw, sh, (x - nx * off / fr) / S, (y - ny * off / fr) / S);

                // vibrancy, then tint
                double L = 0.299 * cr + 0.587 * cg + 0.114 * cb;
                const double sat = 1.55;
                cr = L + (cr - L) * sat; cg = L + (cg - L) * sat; cb = L + (cb - L) * sat;
                cr = cr * (1 - tintA) + tintC * tintA; cg = cg * (1 - tintA) + tintC * tintA; cb = cb * (1 - tintA) + tintC * tintA;
                cr += sheen; cg += sheen; cb += sheen;

                // soft inner glow along the bevel
                double glow = 0.16 * t * t * t;
                // crisp specular rim: a 1px line, bright where it faces the light (top-left),
                // with a glint on the opposite corner and a dimmer line elsewhere
                double facing = -(nx * 0.6 + ny * 0.8);
                double k = Math.Max(0, 1 - Math.Abs(dIn - rimW * 0.5) / (rimW * 0.5 + 0.55));
                double spec = k * (0.30 + 0.70 * Math.Pow(Math.Max(0, facing), 1.6) + 0.50 * Math.Pow(Math.Max(0, -facing), 3));
                // faint second highlight just inside the rim (thickness of the glass)
                double k2 = Math.Max(0, 1 - Math.Abs(dIn - 3.2 * dpi) / (0.9 * dpi));
                spec += k2 * 0.12 * Math.Max(0, facing);
                double lift = Math.Min(1, glow + spec);
                cr += (255 - cr) * lift; cg += (255 - cg) * lift; cb += (255 - cb) * lift;

                dst[o] = (byte)(Clamp(cb) * alpha); dst[o + 1] = (byte)(Clamp(cg) * alpha);
                dst[o + 2] = (byte)(Clamp(cr) * alpha); dst[o + 3] = (byte)(255 * alpha);
            }
        }
    }

    static double Clamp(double v) { return v < 0 ? 0 : v > 255 ? 255 : v; }

    static double Sample(float[] c, int w, int h, double x, double y)
    {
        x = Math.Max(0, Math.Min(w - 1.001, x - 0.5)); y = Math.Max(0, Math.Min(h - 1.001, y - 0.5));
        int x0 = (int)x, y0 = (int)y; double fx = x - x0, fy = y - y0;
        int i = y0 * w + x0;
        double top = c[i] + (c[i + 1] - c[i]) * fx, bot = c[i + w] + (c[i + w + 1] - c[i + w]) * fx;
        return top + (bot - top) * fy;
    }

    static void Blur(float[] c, int w, int h, int rad)
    {
        var tmp = new float[c.Length]; float inv = 1f / (2 * rad + 1);
        for (int y = 0; y < h; y++)
        {
            float acc = 0;
            for (int k = -rad; k <= rad; k++) acc += c[y * w + Math.Min(w - 1, Math.Max(0, k))];
            for (int x = 0; x < w; x++)
            {
                tmp[y * w + x] = acc * inv;
                acc += c[y * w + Math.Min(w - 1, x + rad + 1)] - c[y * w + Math.Max(0, x - rad)];
            }
        }
        for (int x = 0; x < w; x++)
        {
            float acc = 0;
            for (int k = -rad; k <= rad; k++) acc += tmp[Math.Min(h - 1, Math.Max(0, k)) * w + x];
            for (int y = 0; y < h; y++)
            {
                c[y * w + x] = acc * inv;
                acc += tmp[Math.Min(h - 1, y + rad + 1) * w + x] - tmp[Math.Max(0, y - rad) * w + x];
            }
        }
    }

    // Soft shadow as a cached bitmap (a DropShadowEffect re-renders every frame of every animation)
    void EnsureShadow()
    {
        int W = (int)Math.Round(ActualWidth * dpi), H = (int)Math.Round(ActualHeight * dpi);
        if (W <= 0 || H <= 0 || (W == shW && H == shH)) return;
        shW = W; shH = H;
        double m = M * dpi, rad = R * dpi, gw = card.ActualWidth * dpi, gh = card.ActualHeight * dpi;
        var wide = new float[W * H]; var tight = new float[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                // card rectangle, pushed down a little for the wide shadow
                wide[y * W + x] = Cover(x, y - 12 * dpi, m, gw, gh, rad);
                tight[y * W + x] = Cover(x, y - 2 * dpi, m, gw, gh, rad);
            }
        int rw = (int)(9 * dpi), rt = (int)(2.5 * dpi);
        for (int p = 0; p < 3; p++) { Blur(wide, W, H, rw); Blur(tight, W, H, rt); }
        var px = new byte[W * H * 4];
        for (int i = 0; i < W * H; i++)
        {
            double a = Math.Min(1, wide[i] * 0.34 + tight[i] * 0.16);
            px[i * 4 + 3] = (byte)(255 * a);          // black, premultiplied
        }
        var bmp = BitmapSource.Create(W, H, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32, null, px, W * 4);
        bmp.Freeze();
        shadowLayer.Background = new ImageBrush(bmp) { Stretch = Stretch.Fill };
    }

    static float Cover(double x, double y, double m, double gw, double gh, double rad)
    {
        double px = x + 0.5 - (m + gw / 2), py = y + 0.5 - (m + gh / 2);
        double qx = Math.Abs(px) - (gw / 2 - rad), qy = Math.Abs(py) - (gh / 2 - rad);
        double ox = Math.Max(qx, 0), oy = Math.Max(qy, 0);
        double d = Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0) - rad;
        return (float)Math.Min(1, Math.Max(0, 0.5 - d));
    }

    // ------------------------------------------------------------------ debug: save what's on screen
    public void SaveSnapshot(string path)
    {
        KickGlass(true);
        int W = (int)Math.Ceiling(ActualWidth * dpi), H = (int)Math.Ceiling(ActualHeight * dpi);
        lastRaw = Capture((int)Math.Round(Left * dpi), (int)Math.Round(Top * dpi), W, H);
        var rtb = new RenderTargetBitmap(W, H, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
        rtb.Render(outer);
        var bg = BitmapSource.Create(W, H, 96 * dpi, 96 * dpi, PixelFormats.Bgra32, null, lastRaw, W * 4);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawImage(bg, new Rect(0, 0, W / dpi, H / dpi));
            dc.DrawImage(rtb, new Rect(0, 0, W / dpi, H / dpi));
        }
        var outB = new RenderTargetBitmap(W, H, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
        outB.Render(dv);
        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(outB));
        using (var f = System.IO.File.Create(path)) enc.Save(f);
    }

    // ------------------------------------------------------------------ glyphs (built once)

    // AirPods Max from the front: one thick soft-touch arch whose rails hold the knit mesh, steel collars and
    // short telescoping rods, and two aluminium cups that lean in like an upside-down V with big knit cushions
    // facing each other. The Digital Crown sits on top of the cup on the right of the picture.
    // Drawn once into a bitmap: the soft shading uses blurs, which would be slow to redraw every frame.
    struct MaxColours { public Color Band, Cup, Cushion, Crown; }

    static MaxColours MaxPalette(string colour)
    {
        Func<int, int, int, Color> c = (r, g, b) => Color.FromRgb((byte)r, (byte)g, (byte)b);
        switch ((colour ?? "").ToLowerInvariant().Replace(" ", "").Replace("(", "").Replace(")", "").Replace("product", ""))
        {
            // (PRODUCT)RED edition: silver, with a red Crown (and red mesh inside the cups, not visible from the front)
            case "red":       return new MaxColours { Band = c(236, 235, 232), Cup = c(204, 205, 208), Cushion = c(222, 222, 223), Crown = c(206, 18, 44) };
            case "midnight":  return new MaxColours { Band = c(56, 59, 65),    Cup = c(74, 82, 95),    Cushion = c(86, 89, 101),   Crown = c(60, 66, 77) };
            case "starlight": return new MaxColours { Band = c(236, 228, 217), Cup = c(205, 192, 176), Cushion = c(226, 213, 198), Crown = c(214, 202, 187) };
            case "blue":      return new MaxColours { Band = c(98, 114, 127),  Cup = c(128, 154, 168), Cushion = c(112, 140, 152), Crown = c(120, 146, 160) };
            case "purple":    return new MaxColours { Band = c(217, 212, 225), Cup = c(186, 176, 209), Cushion = c(184, 176, 212), Crown = c(190, 181, 212) };
            case "orange":    return new MaxColours { Band = c(251, 183, 149), Cup = c(221, 168, 146), Cushion = c(246, 183, 150), Crown = c(226, 172, 150) };
            case "spacegray": case "spacegrey": return new MaxColours { Band = c(58, 58, 61), Cup = c(104, 105, 110), Cushion = c(74, 75, 80), Crown = c(98, 99, 104) };
            case "skyblue":   return new MaxColours { Band = c(206, 219, 229), Cup = c(182, 204, 220), Cushion = c(150, 182, 208), Crown = c(182, 204, 220) };
            case "green":     return new MaxColours { Band = c(220, 230, 212), Cup = c(198, 214, 190), Cushion = c(172, 196, 172), Crown = c(198, 214, 190) };
            case "pink":      return new MaxColours { Band = c(247, 219, 212), Cup = c(236, 192, 184), Cushion = c(232, 152, 142), Crown = c(236, 192, 184) };
            default:          return new MaxColours { Band = c(238, 238, 237), Cup = c(206, 207, 210), Cushion = c(218, 218, 220), Crown = c(210, 211, 214) };
        }
    }

    public static UIElement MaxGlyph(string colour)
    {
        const double W = 680, H = 768;
        var m = MaxPalette(colour);
        Func<Color, double, Color> k = (c, f) => Color.FromRgb((byte)(c.R * f), (byte)(c.G * f), (byte)(c.B * f));
        Func<Color, double, Color> lift = (c, t) => Color.FromRgb((byte)(c.R + (255 - c.R) * t), (byte)(c.G + (255 - c.G) * t), (byte)(c.B + (255 - c.B) * t));
        Func<double, SolidColorBrush> black = o => new SolidColorBrush(Color.FromArgb((byte)(o * 255), 0, 0, 0));
        Func<double, SolidColorBrush> white = o => new SolidColorBrush(Color.FromArgb((byte)(o * 255), 255, 255, 255));
        // gradient between two points of the drawing: position, colour, position, colour...
        Func<double, double, double, double, object[], Brush> grad = (x1, y1, x2, y2, st) =>
        {
            var g = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(x1, y1), EndPoint = new Point(x2, y2) };
            for (int i = 0; i < st.Length; i += 2) g.GradientStops.Add(new GradientStop((Color)st[i + 1], Convert.ToDouble(st[i])));
            return g;
        };
        Func<Canvas, string, Brush, Path> fill = (cv, d, br) => { var p = new Path { Data = Geometry.Parse(d), Fill = br }; cv.Children.Add(p); return p; };
        Func<Canvas, string, Brush, double, double, Path> soft = (cv, d, br, w, blur) =>
        {
            var p = new Path { Data = Geometry.Parse(d), Stroke = br, StrokeThickness = w, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
            if (blur > 0) p.Effect = new System.Windows.Media.Effects.BlurEffect { Radius = blur };
            cv.Children.Add(p); return p;
        };
        // a layer that only shows inside one shape
        Func<Canvas, string, Canvas> inside = (cv, d) => { var l = new Canvas { Width = W, Height = H, Clip = Geometry.Parse(d) }; cv.Children.Add(l); return l; };
        Func<double, double, double, Color, double, Brush> dots = (size, r, angle, col, o) =>
        {
            var dg = new DrawingGroup();
            var b2 = new SolidColorBrush(col) { Opacity = o };
            dg.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, size, size))));
            dg.Children.Add(new GeometryDrawing(b2, null, new EllipseGeometry(new Point(size * .25, size * .25), r, r)));
            dg.Children.Add(new GeometryDrawing(b2, null, new EllipseGeometry(new Point(size * .75, size * .75), r, r)));
            return new DrawingBrush(dg) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, size, size), ViewportUnits = BrushMappingMode.Absolute, Transform = new RotateTransform(angle) };
        };
        bool dark = m.Band.R + m.Band.G + m.Band.B < 330;
        var root = new Canvas { Width = W, Height = H };

        // --- headband
        const string mesh = "M92,190 C122,120 212,40 340,40 C468,40 558,120 588,190 C528,128 438,93 340,93 C242,93 152,128 92,190 Z";
        const string band = "M4,352 C8,282 28,226 62,180 C112,82 216,13 340,13 C464,13 568,82 618,180 C652,226 672,282 676,352 L635,352 C632,292 616,238 588,190 C558,120 468,40 340,40 C212,40 122,120 92,190 C64,238 48,292 45,352 Z";
        fill(root, mesh, grad(0, 40, 0, 190, new object[] { 0, k(m.Band, dark ? 1.25 : 0.86), 0.35, k(m.Band, dark ? 1.4 : 0.93), 1, k(m.Band, 0.8) }));
        var ml = inside(root, mesh);
        fill(ml, "M0,0 H680 V200 H0 Z", dots(7, 1.75, 0, dark ? Colors.White : Colors.Black, dark ? 0.2 : 0.17));
        soft(ml, "M92,190 C122,120 212,40 340,40 C468,40 558,120 588,190", black(0.4), 16, 14);        // shade under the rail
        fill(root, band, grad(0, 13, 0, 352, new object[] { 0, lift(m.Band, 0.12), 0.5, m.Band, 1, k(m.Band, 0.95) }));
        var bl = inside(root, band);
        soft(bl, "M8,352 C12,284 32,230 66,184 C116,88 218,19 340,19 C462,19 564,88 614,184 C648,230 668,284 672,352", white(dark ? 0.2 : 0.75), 9, 8);
        soft(bl, "M45,352 C48,292 64,238 92,190 C122,120 212,40 340,40 C468,40 558,120 588,190 C616,238 632,292 635,352", black(dark ? 0.5 : 0.24), 13, 13);
        soft(bl, "M4,352 C8,282 28,226 62,180", black(0.2), 7, 8);
        soft(bl, "M676,352 C672,282 652,226 618,180", black(0.2), 7, 8);
        soft(bl, "M60,176 C74,186 84,190 94,186", black(0.16), 12, 14);          // where the rails meet the stem
        soft(bl, "M620,176 C606,186 596,190 586,186", black(0.16), 12, 14);

        // --- one side, drawn on the left and mirrored for the right
        const string cup = "M34,402 C12,404 5,430 13,466 C33,556 96,676 146,731 C172,759 214,763 233,742 C243,728 242,706 232,688 L98,420 C84,402 60,398 34,402 Z";
        const string cushion = "M126,372 C95,372 76,394 78,424 C82,474 112,546 152,614 C182,666 208,702 238,714 C265,722 292,710 300,684 C305,661 292,631 272,591 C237,521 192,433 167,394 C156,378 143,372 126,372 Z";
        foreach (bool right in new[] { false, true })
        {
            var side = new Canvas { Width = W, Height = H };
            if (right) side.RenderTransform = new ScaleTransform(-1, 1, W / 2, 0);
            root.Children.Add(side);

            // steel: collar, then the rod that slides into the band
            object[] steel = { 0, Color.FromRgb(120, 121, 126), 0.16, Color.FromRgb(236, 237, 240), 0.4, Color.FromRgb(150, 152, 158), 0.62, Color.FromRgb(250, 250, 252), 0.84, Color.FromRgb(140, 142, 148), 1, Color.FromRgb(96, 97, 103) };
            fill(side, "M12,360 H37 V396 C37,410 31,414 24,414 C17,414 12,408 12,396 Z", grad(12, 0, 37, 0, steel));
            fill(side, "M2,350 H47 V361 C47,363 46,364 44,364 H5 C3,364 2,363 2,361 Z", grad(2, 0, 47, 0, steel));
            fill(side, "M2,350 H47 V352.5 H2 Z", black(0.28));

            // cup: anodised aluminium. Light runs along its length; it darkens towards the bottom and at both edges
            fill(side, cup, grad(40, 590, 178, 520, new object[] { 0, k(m.Cup, 0.74), 0.16, lift(m.Cup, 0.12), 0.42, k(m.Cup, 0.9), 0.72, lift(m.Cup, 0.42), 0.9, k(m.Cup, 0.88), 1, k(m.Cup, 0.55) }));
            var cl = inside(side, cup);
            fill(cl, "M0,390 H260 V768 H0 Z", grad(60, 400, 190, 750, new object[] { 0, Color.FromArgb(70, 255, 255, 255), 0.35, Color.FromArgb(0, 255, 255, 255), 0.36, Color.FromArgb(0, 0, 0, 0), 1, Color.FromArgb(120, 0, 0, 0) }));
            soft(cl, "M20,420 C30,404 60,402 86,414", white(0.55), 10, 12);
            soft(cl, cup, black(0.34), 5, 6);
            soft(cl, cushion, black(0.44), 16, 20);                                  // the cushion's shadow
            fill(side, "M48,433 L54,432 C56,432 57,433 57.5,435 L60,444 C60.5,446 59.5,447 58,447 L53,448 Z", black(0.5));        // vent
            fill(side, "M50.5,436 L54,435.4 L56.6,445 L54,445.5 Z", black(0.35));
            soft(side, "M197,711 L213,733", black(0.62), 3.4, 0);

            // cushion: a fat knit roll, lit from the upper outside, turning away towards the ear opening
            fill(side, cushion, grad(118, 580, 236, 520, new object[] { 0, k(m.Cushion, 0.62), 0.2, k(m.Cushion, 0.88), 0.48, lift(m.Cushion, 0.16), 0.74, m.Cushion, 0.9, k(m.Cushion, 0.86), 1, k(m.Cushion, 0.7) }));
            var ul = inside(side, cushion);
            fill(ul, "M60,360 H320 V730 H60 Z", dots(5.6, 1.35, 27, dark ? Colors.White : Colors.Black, dark ? 0.13 : 0.1));
            soft(ul, "M112,392 C132,380 146,392 160,416", white(dark ? 0.16 : 0.6), 22, 24);
            soft(ul, "M150,398 C186,452 232,540 262,602 C280,638 288,662 284,684", white(dark ? 0.12 : 0.34), 12, 14);   // the roll's inner edge
            soft(ul, "M134,404 C166,458 214,548 244,610 C258,640 264,664 262,690", black(dark ? 0.34 : 0.15), 9, 12);     // crease beside it
            soft(ul, "M160,640 C190,694 226,722 262,716 C290,708 302,690 300,664", black(0.3), 20, 24);
            soft(ul, cushion, black(0.24), 4, 6);
        }

        // --- Digital Crown, tilted with the cup
        var cr = new Canvas { Width = W, Height = H, RenderTransform = new RotateTransform(24, 648, 416) };
        root.Children.Add(cr);
        fill(cr, "M629,421 H667 V429 H629 Z", black(0.4)).Effect = new System.Windows.Media.Effects.BlurEffect { Radius = 5 };
        const string knob = "M632,404 H664 C668,404 670,407 670,410 V420 C670,424 668,426 664,426 H632 C628,426 626,424 626,420 V410 C626,407 628,404 632,404 Z";
        fill(cr, knob, grad(626, 0, 670, 0, new object[] { 0, k(m.Crown, 0.5), 0.2, m.Crown, 0.42, lift(m.Crown, 0.3), 0.7, m.Crown, 1, k(m.Crown, 0.5) }));
        var kl = inside(cr, knob);
        for (double x = 629; x < 670; x += 3.4) soft(kl, "M" + x.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",409 V428", black(0.26), 1.2, 0);
        fill(kl, "M626,403 H670 V408.5 H626 Z", new SolidColorBrush(lift(m.Crown, 0.24)));
        soft(kl, "M632,405 H664", white(0.4), 1.6, 1);

        root.Measure(new Size(W, H)); root.Arrange(new Rect(0, 0, W, H)); root.UpdateLayout();
        var bmp = new RenderTargetBitmap((int)W, (int)H, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(root); bmp.Freeze();
        var img = new Image { Source = bmp, Width = 40, Height = 40 * H / W, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        return img;
    }

}
