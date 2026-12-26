// DevicesPage.cs - "Known devices": the third side of the card. Your AirPods, and the iPhones, iPads and Macs they're
// shared with. Click a pair to use it; the pencil gives anything a name of its own (and AirPods Max their colour).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

sealed class DeviceItem
{
    public string Id, Title = "", Note = "", Custom = "", Kind = "", Colour = "";     // Kind: buds, overear, or iPhone / iPad / Mac / ""
    public int Model; public bool IsHost, Current, CanUse, CanRemove;
    public string Signature { get { return string.Join("|", new object[] { Id, Title, Note, Custom, Kind, Colour, Model, IsHost, Current, CanUse, CanRemove }); } }
}

partial class Popup
{
    public event Action DevicesOpened, AllowClicked, NewWanted;
    readonly ClickText addLink = Link("Set up new AirPods");
    public event Action<string> DeviceUsed, DeviceRemoved;
    public event Action<string, string> DeviceRenamed, DeviceRecoloured;

    DockPanel devPane; ScrollViewer devScroll; readonly StackPanel devList = new StackPanel();
    readonly ClickBorder devBack = RoundButton("\uE76B", 11, "Back to settings");
    readonly TextBlock devTitle = new TextBlock { Text = "Known devices", FontSize = 17, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 1) };
    readonly TextBlock devHint = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 12, 4, 0), LineHeight = 16 };
    List<DeviceItem> devItems = new List<DeviceItem>(); string devSig = "", editing;
    TextBox editBox;
    const string UsualHint = "Click a pair to use it. PodPC also changes pair by itself when another one connects.";

    internal static readonly string[][] ColourNames = {
        new[] { "red", "(PRODUCT)RED" }, new[] { "midnight", "Midnight" }, new[] { "starlight", "Starlight" }, new[] { "blue", "Blue" }, new[] { "purple", "Purple" }, new[] { "orange", "Orange" },
        new[] { "silver", "Silver" }, new[] { "spacegray", "Space Gray" }, new[] { "skyblue", "Sky Blue" }, new[] { "green", "Green" }, new[] { "pink", "Pink" } };

    void BuildDevices()
    {
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        devBack.MouseLeftButtonUp += delegate { ShowPage(1); };
        head.Children.Add(devBack); head.Children.Add(devTitle);
        devScroll = new ScrollViewer { Content = devList, MaxHeight = 380, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
        devPane = new DockPanel { Visibility = Visibility.Collapsed, LastChildFill = false };
        DockPanel.SetDock(head, Dock.Top); DockPanel.SetDock(devScroll, Dock.Top); DockPanel.SetDock(addLink, Dock.Top); DockPanel.SetDock(devHint, Dock.Bottom);
        addLink.Margin = new Thickness(4, 8, 4, 0); addLink.HorizontalAlignment = HorizontalAlignment.Left;
        addLink.MouseLeftButtonUp += delegate { if (NewWanted != null) NewWanted(); };
        devPane.Children.Add(head); devPane.Children.Add(devScroll); devPane.Children.Add(addLink); devPane.Children.Add(devHint);
        devHint.Text = UsualHint;
    }

    public bool DevicesShown { get { return page == 2; } }
    public bool Editing { get { return editing != null; } }
    public void DeviceHint(string text) { devHint.Text = text; }

    public void SetDevices(List<DeviceItem> items)
    {
        string sig = string.Join("\n", items.Select(i => i.Signature)) + light;
        if (sig == devSig || editing != null) { if (editing != null) devItems = items; return; }      // never pull the box away while you type
        devSig = sig; devItems = items;
        DrawDevices();
    }

    void DrawDevices()
    {
        if (devPane == null) return;
        Brush fg = Fg, fg2 = Fg2;
        devBack.Background = Neutral(); devBack.BorderBrush = Rim(); ((TextBlock)devBack.Child).Foreground = fg;
        devTitle.Foreground = fg; devHint.Foreground = fg2; addLink.Foreground = new SolidColorBrush(light ? Color.FromRgb(0, 102, 204) : Color.FromRgb(90, 170, 255));
        devList.Children.Clear(); editBox = null;
        Group("AirPods", devItems.Where(i => !i.IsHost).ToList(), "None yet. Pair AirPods in Windows' Bluetooth settings and they appear here.");
        var others = devItems.Where(i => i.IsHost).ToList();
        if (others.Count > 0) Group("Also using your AirPods", others, null);
    }

    void Group(string label, List<DeviceItem> items, string empty)
    {
        devList.Children.Add(new TextBlock { Text = label, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Fg2, Margin = new Thickness(6, devList.Children.Count == 0 ? 0 : 14, 0, 6) });
        var rows = new StackPanel();
        foreach (var i in items)
        {
            if (rows.Children.Count > 0) rows.Children.Add(new Border { Height = 1, Background = Track, Margin = new Thickness(46, 0, 0, 0) });
            rows.Children.Add(Row(i));
        }
        if (items.Count == 0) rows.Children.Add(new TextBlock { Text = empty, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Foreground = Fg2, Margin = new Thickness(4, 12, 4, 12) });
        devList.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(18), Padding = new Thickness(12, 2, 10, 2), Child = rows,
            Background = new SolidColorBrush(light ? Color.FromArgb(0x7A, 255, 255, 255) : Color.FromArgb(0x18, 255, 255, 255))
        });
    }

    static TextBlock Icon(string glyph, double size, Brush b)
    {
        return new TextBlock { Text = glyph, FontSize = size, Foreground = b, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    }

    static readonly Dictionary<string, ImageSource> maxArt = new Dictionary<string, ImageSource>();
    FrameworkElement Picture(DeviceItem i)
    {
        if (i.IsHost) return Icon(i.Kind == "iPad" ? "\uE70A" : i.Kind == "Mac" ? "\uE7F8" : "\uE8EA", 20, Fg);
        UIElement art;
        if (i.Kind == "overear")
        {
            ImageSource src;             // drawn once per colour: it's a detailed picture
            if (!maxArt.TryGetValue(i.Colour, out src)) maxArt[i.Colour] = src = ((Image)MaxGlyph(i.Colour)).Source;
            art = new Image { Source = src };
        }
        else
        {
            art = Both(PodKind(i.Model), 80);
        }
        return new Viewbox { Child = art, Width = 32, Height = 32, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
    }

    ClickBorder SmallButton(string glyph, string tip, Action click)
    {
        var b = new ClickBorder { Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = tip, Child = Icon(glyph, 13, Fg2), VerticalAlignment = VerticalAlignment.Center };
        b.MouseEnter += delegate { b.Background = Track; };
        b.MouseLeave += delegate { b.Background = Brushes.Transparent; };
        b.MouseLeftButtonUp += (s, e) => { e.Handled = true; click(); };
        return Access.Button(b, tip, 14);
    }

    FrameworkElement Row(DeviceItem i)
    {
        var g = new ClickPanel { Margin = new Thickness(0, 9, 0, 9), Background = Brushes.Transparent, Tag = i.Id };
        var pic = new Grid { Width = 34, Height = 34, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        pic.Children.Add(Picture(i)); if (!i.IsHost && !i.CanUse) pic.Opacity = 0.45;
        DockPanel.SetDock(pic, Dock.Left); g.Children.Add(pic);

        if (editing == i.Id) { g.Children.Add(Editor(i)); return g; }

        var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (i.Current) tools.Children.Add(new Border { Width = 26, Height = 28, Child = Icon("\uE73E", 14, new SolidColorBrush(light ? Color.FromRgb(0, 122, 255) : Color.FromRgb(90, 170, 255))), ToolTip = "In use now" });
        tools.Children.Add(SmallButton("\uE70F", "Change the name", delegate { Edit(i.Id); }));
        if (i.CanRemove) tools.Children.Add(SmallButton("\uE74D", "Remove from this list", delegate { if (DeviceRemoved != null) DeviceRemoved(i.Id); }));
        DockPanel.SetDock(tools, Dock.Right); g.Children.Add(tools);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = i.Title, FontSize = 14.5, FontWeight = FontWeights.SemiBold, Foreground = Fg, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = i.Note, FontSize = 12, Foreground = Fg2, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) });
        g.Children.Add(text);
        if (i.CanUse && !i.Current)
        {
            g.Cursor = Cursors.Hand; Access.Button(g, "Use " + i.Title + ". " + i.Note, 8);
            g.MouseLeftButtonUp += delegate { if (DeviceUsed != null) DeviceUsed(i.Id); };
        }
        return g;
    }

    void Edit(string id)
    {
        editing = id; devHint.Text = "Leave it empty to go back to the usual name.";
        DrawDevices(); hideTimer.Stop();
        if (editBox == null) return;
        if (IsVisible) Activate();
        editBox.Focus(); editBox.SelectAll();
        var box = editBox;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() => { if (box == editBox && !box.IsKeyboardFocused) { Keyboard.Focus(box); box.SelectAll(); } }));
    }

    FrameworkElement Editor(DeviceItem i)
    {
        string colour = i.Colour;
        var box = editBox = new TextBox
        {
            Text = i.Custom != "" ? i.Custom : i.Title, MaxLength = 40, FontSize = 14, Foreground = Fg, CaretBrush = Fg, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 5, 8, 5), VerticalContentAlignment = VerticalAlignment.Center
        };
        System.Windows.Automation.AutomationProperties.SetName(box, "Name");
        Action save = delegate
        {
            string name = box.Text; editing = null; devSig = ""; devHint.Text = UsualHint;
            if (colour != i.Colour && DeviceRecoloured != null) DeviceRecoloured(i.Id, colour);
            if (DeviceRenamed != null) DeviceRenamed(i.Id, name); else DrawDevices();
        };
        Action cancel = delegate { editing = null; devSig = ""; devHint.Text = UsualHint; SetDevices(devItems); };
        box.KeyDown += (s, e) => { if (e.Key == Key.Enter) { e.Handled = true; save(); } else if (e.Key == Key.Escape) { e.Handled = true; cancel(); } };
        var frame = new Border { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1.5), BorderBrush = new SolidColorBrush(Blue), Child = box,
            Background = new SolidColorBrush(light ? Color.FromArgb(0xB0, 255, 255, 255) : Color.FromArgb(0x30, 0, 0, 0)) };
        var line = new DockPanel();
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 0) };
        saveButton = SmallButton("\uE73E", "Save", save); tools.Children.Add(saveButton); tools.Children.Add(SmallButton("\uE711", "Cancel", cancel));
        DockPanel.SetDock(tools, Dock.Right); line.Children.Add(tools); line.Children.Add(frame);
        if (i.Kind != "overear") return line;

        // AirPods Max: the colour they're drawn in
        var dots = new WrapPanel { Margin = new Thickness(0, 10, 0, 2) }; var rings = new List<Ellipse>();
        foreach (var c in ColourNames)
        {
            string key = c[0];
            var cell = new ClickGrid { State = () => colour == key, Width = 23, Height = 23, Margin = new Thickness(0, 0, 1, 0), Cursor = Cursors.Hand, ToolTip = c[1], Background = Brushes.Transparent };
            var ring = new Ellipse { Stroke = new SolidColorBrush(Blue), StrokeThickness = 2, Tag = key, Visibility = key == colour ? Visibility.Visible : Visibility.Hidden };
            rings.Add(ring);
            cell.Children.Add(ring);
            cell.Children.Add(new Ellipse { Width = 15, Height = 15, Fill = new SolidColorBrush(key == "red" ? MaxPalette(key).Crown : MaxPalette(key).Cup), Stroke = new SolidColorBrush(Color.FromArgb(0x50, 128, 128, 128)), StrokeThickness = 1 });
            cell.MouseLeftButtonUp += (s, e) => { e.Handled = true; colour = key; foreach (var r in rings) r.Visibility = (string)r.Tag == key ? Visibility.Visible : Visibility.Hidden; };
            Access.Button(cell, c[1], 11);
            dots.Children.Add(cell);
        }
        var both = new StackPanel(); both.Children.Add(line); both.Children.Add(dots);
        return both;
    }
    ClickBorder saveButton;

    void StopEditing() { if (editing == null) return; editing = null; devSig = ""; devHint.Text = UsualHint; }

    public void PreviewDevices(List<DeviceItem> items, string png)
    {
        previewing = true; SetDevices(items); ShowPage(2);
        var wall = new DrawingVisual(); using (var dc = wall.RenderOpen()) dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(48, 56, 92)), null, new Rect(0, 0, 460, 520));
        var b = new System.Windows.Media.Imaging.RenderTargetBitmap(460, 520, 96, 96, PixelFormats.Pbgra32); b.Render(wall);
        SavePreview(png, null, "", b);
    }

    // self-test: opens the page, uses, renames and removes, on a card shown off-screen
    public string ClickThroughDevices()
    {
        var log = new List<string>();
        DevicesOpened += () => SetDevices(new List<DeviceItem> {
            new DeviceItem { Id = "A", Title = "AirPods Pro 3", Kind = "buds", Current = true, CanUse = true },
            new DeviceItem { Id = "B", Title = "Kitchen Max", Custom = "Kitchen Max", Kind = "overear", Colour = "red", CanUse = true },
            new DeviceItem { Id = "C", Title = "AirPods 3", Kind = "buds", CanRemove = true },
            new DeviceItem { Id = "H", Title = "iPad", Kind = "iPad", IsHost = true } });
        DeviceUsed += id => log.Add("use " + id); DeviceRemoved += id => log.Add("remove " + id);
        DeviceRenamed += (id, n) => log.Add("rename " + id + "=" + n); DeviceRecoloured += (id, c) => log.Add("colour " + id + "=" + c);
        Action<UIElement> click = e => e.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
        Func<string, DockPanel> row = id => Find<DockPanel>(devList, d => (d.Tag as string) == id);
        Func<string, string, UIElement> tool = (id, tip) => Find<Border>(row(id), b => (b.ToolTip as string) == tip);
        Left = Top = -5000; Opacity = 0; Show(); UpdateLayout();
        click(gear); click(devicesRow.Root); UpdateLayout();
        log.Add(DevicesShown && devPane.IsVisible && !setPane.IsVisible && !mainPane.IsVisible ? "open" : "NOT OPEN");
        click(row("A")); click(row("B")); click(row("C")); click(row("H"));       // in use, usable, not paired, an iPad: only B does anything
        click(tool("C", "Remove from this list"));
        click(tool("B", "Change the name")); UpdateLayout();
        log.Add(Editing && editBox != null && editBox.Text == "Kitchen Max" ? "editing" : "NOT EDITING");
        SetDevices(new List<DeviceItem>()); log.Add(row("B") != null ? "kept while typing" : "LOST WHILE TYPING");
        click(Find<Grid>(row("B"), g => (g.ToolTip as string) == "Green")); editBox.Text = "Sam's"; click(saveButton);
        log.Add(Editing ? "STILL EDITING" : "saved");
        click(devBack); log.Add(page == 1 && setPane.IsVisible && !devPane.IsVisible ? "back" : "NOT BACK");
        click(backBtn); log.Add(page == 0 && mainPane.IsVisible && !setPane.IsVisible ? "front" : "NOT FRONT");
        Close();
        return string.Join(", ", log);
    }
    static T Find<T>(DependencyObject root, Func<T, bool> want) where T : DependencyObject
    {
        if (root == null) return null;
        var t = root as T; if (t != null && want(t)) return t;
        foreach (object c in LogicalTreeHelper.GetChildren(root)) { var d = c as DependencyObject; if (d == null) continue; var r = Find(d, want); if (r != null) return r; }
        return null;
    }
}
