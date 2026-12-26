// NewPage.cs - the card for AirPods this PC doesn't know yet, and the small x that closes the card.
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

partial class Popup
{
    public event Action NewAccepted, NewRefused, Dismissed;

    // ------------------------------------------------------------------ new AirPods
    StackPanel newPane; readonly Grid newArt = new Grid { Height = 118, Margin = new Thickness(0, 14, 0, 12) };
    readonly TextBlock newTitle = new TextBlock { FontSize = 17, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock newText = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(8, 4, 8, 0), MinHeight = 36, LineHeight = 18 };
    readonly ClickBorder newBtn = new ClickBorder { Height = 40, CornerRadius = new CornerRadius(20), Cursor = Cursors.Hand, BorderThickness = new Thickness(1), Margin = new Thickness(0, 14, 0, 0) };
    readonly TextBlock newBtnText = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.White };
    readonly ClickText notNow = new ClickText { Text = "Not now", FontSize = 12.5, Cursor = Cursors.Hand, HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(12, 9, 12, 0), Background = Brushes.Transparent };
    int newStep;             // 0 offered, 1 connecting, 2 done, 3 didn't work

    void BuildNew()
    {
        newBtn.Child = newBtnText; Press(newBtn); Access.Button(newBtn, "Connect", 20); Access.Button(notNow, "Not now", 6);
        newBtn.MouseLeftButtonUp += delegate
        {
            if (offer) { AnswerOffer(true); return; }
            if (newStep == 1) return;
            if (newStep == 2) { FadeOut(); return; }
            if (NewAccepted != null) NewAccepted();
        };
        notNow.MouseLeftButtonUp += delegate { if (offer) { AnswerOffer(false); return; } if (Dismissed != null) Dismissed(); FadeOut(); };
        newPane = new StackPanel { Visibility = Visibility.Collapsed };
        newPane.Children.Add(newArt); newPane.Children.Add(newTitle); newPane.Children.Add(newText); newPane.Children.Add(newBtn); newPane.Children.Add(notNow);
    }

    public bool OfferingNew { get { return IsVisible && !hiding && page == 3 && newStep == 0 && !offer; } }

    // Something is happening on the card that a new one mustn't push away.
    public bool Busy { get { return page == 1 || page == 2 || phase != 0 || (page == 3 ? newStep != 0 : IsMouseOver); } }      // an offer may turn into "ready to connect"

    public void ShowNew(string name, bool over, bool flashing, string colour = "", int model = 0)
    {
        offer = false; newArt.Children.Clear();
        if (over) newArt.Children.Add(new Viewbox { Child = MaxGlyph(colour == "" ? "silver" : colour), Stretch = Stretch.Uniform, Height = 118, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        else newArt.Children.Add(Both(PodKind(model), 108));
        newTitle.Text = "New " + name;
        ShowPage(3);
        NewState(0, flashing ? "Ready to connect to this PC." : "They're not set up on this PC yet.");
    }

    public void NewState(int step, string text)
    {
        newStep = step; newText.Text = text;
        PaintNew(); if (IsVisible) Access.Announce(newText);
        if (step == 1) hideTimer.Stop();
    }

    void PaintNew()
    {
        if (newPane == null) return;
        newTitle.Foreground = Fg; newText.Foreground = notNow.Foreground = Fg2;
        notNow.Text = offer ? offerNoText : "Not now"; System.Windows.Automation.AutomationProperties.SetName(notNow, notNow.Text);
        newBtnText.Text = offer ? offerYesText : newStep == 1 ? (newText.Text.EndsWith("Connecting\u2026") ? "Connecting\u2026" : "Looking for them\u2026") : newStep == 2 ? "Done" : newStep == 3 ? "Try again" : "Connect";
        newBtn.Background = newStep == 2 ? GlassTint(Green, 0xD8) : GlassTint(Blue, 0xE0); newBtn.BorderBrush = Rim(); newBtn.Cursor = newStep == 1 ? Cursors.Arrow : Cursors.Hand;
        newBtn.Opacity = newStep == 1 ? 0.75 : 1; System.Windows.Automation.AutomationProperties.SetName(newBtn, newBtnText.Text);
        notNow.Visibility = newStep == 0 || newStep == 3 ? Visibility.Visible : Visibility.Hidden;
    }

    public void PreviewNew(string name, bool over, bool flashing, int step, string text) { previewing = true; ShowNew(name, over, flashing, over ? "red" : ""); if (step > 0) NewState(step, text); closeBtn.Opacity = 1; }

    // debug (--artwork <png>): everything PodPC can draw, on one sheet
    public static void ArtworkSheet(string png)
    {
        var fg = new SolidColorBrush(Color.FromRgb(245, 245, 247)); var fg2 = new SolidColorBrush(Color.FromRgb(160, 160, 166));
        Func<string, double, Brush, FontWeight, TextBlock> txt = (t, s, b, w) => new TextBlock { Text = t, FontSize = s, Foreground = b, FontWeight = w, FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"), HorizontalAlignment = HorizontalAlignment.Center };
        var all = new StackPanel { Margin = new Thickness(36, 28, 36, 32) };
        Action<string, string[][]> group = (title, items) =>
        {
            var h = txt(title, 21, fg, FontWeights.SemiBold); h.HorizontalAlignment = HorizontalAlignment.Left; h.Margin = new Thickness(8, 14, 0, 10); all.Children.Add(h);
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var i in items)
            {
                UIElement art;
                if (i[0].StartsWith("pods-")) art = Both(i[0].Substring(5), 132);
                else if (i[0].StartsWith("case-")) art = Pic(CasePicture(i[0].Substring(5)), i[0] == "case-classic" ? 142 : 116);
                else art = new Viewbox { Child = MaxGlyph(i[0]), Height = 158 };
                var cell = new StackPanel { Margin = new Thickness(0, 16, 0, 14) }; var hold = new Grid { Height = 162 }; hold.Children.Add(art); cell.Children.Add(hold);
                var n = txt(i[1], 14.5, fg, FontWeights.SemiBold); n.Margin = new Thickness(0, 10, 0, 0); cell.Children.Add(n); cell.Children.Add(txt(i[2], 12, fg2, FontWeights.Normal));
                row.Children.Add(new Border { Width = 182, Margin = new Thickness(0, 0, 12, 0), CornerRadius = new CornerRadius(18), Background = new SolidColorBrush(Color.FromRgb(38, 38, 42)), Child = cell });
            }
            all.Children.Add(row);
        };
        group("AirPods Max 2", new[] { new[] { "red", "(PRODUCT)RED", "code 17, measured" }, new[] { "midnight", "Midnight", "code 12" }, new[] { "starlight", "Starlight", "code 13" }, new[] { "blue", "Blue", "code 14" }, new[] { "orange", "Orange", "code 15" }, new[] { "purple", "Purple", "code 16" } });
        group("AirPods Max, first version", new[] { new[] { "spacegray", "Space Gray", "code 0F" }, new[] { "silver", "Silver", "code 00 or 10" }, new[] { "skyblue", "Sky Blue", "code 03" }, new[] { "pink", "Pink", "code 02" }, new[] { "green", "Green", "code 11" } });
        group("AirPods", new[] { new[] { "pods-pro", "AirPods Pro", "all versions" }, new[] { "pods-open", "AirPods 3, 4 and 5", "no tips, short stem" }, new[] { "pods-classic", "AirPods 1 and 2", "no tips, long stem" } });
        group("Cases", new[] { new[] { "case-pro", "AirPods Pro 2 and 3", "with the strap loop" }, new[] { "case-pro1", "AirPods Pro", "first version" }, new[] { "case-open3", "AirPods 3", "" }, new[] { "case-open4", "AirPods 4 and 5", "" }, new[] { "case-classic", "AirPods 1 and 2", "" } });
        var bg = new Border { Background = new SolidColorBrush(Color.FromRgb(24, 24, 27)), Child = all };
        bg.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity)); bg.Arrange(new Rect(bg.DesiredSize)); bg.UpdateLayout();
        var rb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)(bg.ActualWidth * 1.5), (int)(bg.ActualHeight * 1.5), 144, 144, PixelFormats.Pbgra32); rb.Render(bg);
        var e = new System.Windows.Media.Imaging.PngBitmapEncoder(); e.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rb)); using (var f = System.IO.File.Create(png)) e.Save(f);
        // and the smaller ones large, on dark and on light
        var turn = new StackPanel();
        foreach (byte v in new byte[] { 38, 240 }) { var g = new StackPanel { Orientation = Orientation.Horizontal, Background = new SolidColorBrush(Color.FromRgb(v, v, v)) }; foreach (var k in new[] { "pro", "open", "classic" }) { var b = Both(k, 330); b.Margin = new Thickness(18, 24, 18, 24); g.Children.Add(b); } g.Children.Add(Pic(CasePicture("pro"), 250)); turn.Children.Add(g); }
        turn.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity)); turn.Arrange(new Rect(turn.DesiredSize)); turn.UpdateLayout();
        rb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)turn.ActualWidth, (int)turn.ActualHeight, 96, 96, PixelFormats.Pbgra32); rb.Render(turn);
        e = new System.Windows.Media.Imaging.PngBitmapEncoder(); e.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rb)); using (var f = System.IO.File.Create(png.Replace(".png", "-large.png"))) e.Save(f);
    }

    // ------------------------------------------------------------------ the x: there when the mouse is over the card
    readonly ClickBorder closeBtn = new ClickBorder
    {
        Width = 22, Height = 22, CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1), Cursor = Cursors.Hand, Opacity = 0, ToolTip = "Close",
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, M - 5, M - 5, 0)
    };
    void BuildClose()
    {
        closeBtn.Child = new TextBlock { Text = "\uE711", FontSize = 8.5, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Access.Button(closeBtn, "Close", 11);
        closeBtn.GotKeyboardFocus += delegate { FadeClose(true); }; closeBtn.LostKeyboardFocus += delegate { if (!IsMouseOver) FadeClose(false); };
        closeBtn.MouseLeftButtonUp += (s, e) => { e.Handled = true; CloseByUser(); };
        MouseEnter += delegate { FadeClose(true); };
        MouseLeave += delegate { FadeClose(false); };
        KeyDown += (s, e) => { if (e.Key == Key.Escape && !e.Handled && !Editing) { e.Handled = true; GoBack(); } };
        outer.Children.Add(closeBtn); PaintClose();
    }
    void FadeClose(bool on) { closeBtn.BeginAnimation(OpacityProperty, new DoubleAnimation(on ? 1 : 0, TimeSpan.FromMilliseconds(on ? 120 : 220))); }
    void PaintClose()
    {
        // solid, not glass: it sits on the card's edge, half over whatever is behind
        closeBtn.Background = new SolidColorBrush(light ? Color.FromRgb(250, 250, 252) : Color.FromRgb(72, 72, 80));
        closeBtn.BorderBrush = new SolidColorBrush(light ? Color.FromArgb(0x30, 0, 0, 0) : Color.FromArgb(0x50, 255, 255, 255));
        ((TextBlock)closeBtn.Child).Foreground = Fg;
    }

    // Closed on purpose: it stays away for a moment, whatever the AirPods do next, and a pair that was refused isn't offered again.
    DateTime quietUntil = DateTime.MinValue;
    void CloseByUser()
    {
        quietUntil = DateTime.Now.AddSeconds(15);
        if (offer) { AnswerOffer(false); return; }
        if (page == 3 && (newStep == 0 || newStep == 3) && NewRefused != null) NewRefused();
        if (Dismissed != null) Dismissed();
        FadeOut();
    }

    internal void Refuse() { CloseByUser(); hiding = false; ShowPage(0); }      // self-test
    // self-test: the new-AirPods card and the x, on a card shown off-screen
    public string ClickThroughNew()
    {
        var log = new System.Collections.Generic.List<string>();
        NewAccepted += () => { log.Add("connect"); NewState(1, "Connecting\u2026"); }; NewRefused += () => log.Add("refused"); Dismissed += () => log.Add("dismissed");
        Action<UIElement> click = e => e.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
        Left = Top = -5000; Opacity = 0; Show(); UpdateLayout();
        ShowNew("AirPods Max 2", true, false); UpdateLayout();
        log.Add(page == 3 && newPane.IsVisible && !mainPane.IsVisible && !Busy ? "shown" : "NOT SHOWN");
        click(newBtn); if (!Busy) log.Add("NOT BUSY"); click(newBtn);       // the second click, while connecting, must do nothing
        NewState(3, "Didn't find them."); log.Add(newBtnText.Text == "Try again" && notNow.IsVisible ? "try again" : "NO RETRY");
        NewState(2, "Done."); log.Add(newBtnText.Text == "Done" && !notNow.IsVisible ? "done" : "NOT DONE");
        NewState(0, ""); click(closeBtn); log.Add(DateTime.Now < quietUntil ? "quiet" : "NOT QUIET");
        ShowPage(0); log.Add(mainPane.IsVisible && !newPane.IsVisible ? "front" : "NOT FRONT");
        click(closeBtn);
        Close();
        return string.Join(", ", log);
    }
}
