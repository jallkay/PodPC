// Links.cs - who the AirPods are connected to, on the front of the card.
//   AirPods hold two connections at once. When that's this PC and something else, the card shows both side by side: the one
//   that has the sound in blue, and what it's doing. Click the other one to move the sound there. The other device's name is the one it introduces itself with to other
//   Apple devices ("Sam's iPhone"), unless you've named it under Known devices. The name stays on this PC, and is left out
//   of the log and of problem reports.
using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

static class HostNames
{
    // The name in a message from another device, or null. Only if the message is about its sender.
    internal static string From(byte[] p, int at, string sender)
    {
        string addr = Value(p, at, "btAddress"), name = Value(p, at, "btName");
        if (name == null || name.Trim() == "") return null;
        if (addr != null && Digits(addr).Length == 12 && Digits(addr) != Digits(sender)) return null;
        return name.Trim();
    }
    static string Digits(string m) { return (m ?? "").Replace(":", "").Replace("-", "").ToUpperInvariant(); }

    // the text that follows a key: a short string (0x40 + length) or one with its length in the next byte (0x61)
    static string Value(byte[] p, int at, string key)
    {
        for (int i = Math.Max(at, 0); i + 1 + key.Length < p.Length; i++)
        {
            if (p[i] != 0x40 + key.Length || Encoding.ASCII.GetString(p, i + 1, key.Length) != key) continue;
            int o = i + 1 + key.Length, n = 0;
            if (p[o] > 0x40 && p[o] <= 0x60) { n = p[o] - 0x40; o++; }
            else if (p[o] == 0x61 && o + 1 < p.Length) { n = p[o + 1]; o += 2; }
            return n > 0 && o + n <= p.Length ? Encoding.UTF8.GetString(p, o, n) : null;
        }
        return null;
    }
}

partial class App
{
    // What each side of the row says. type: 0 nothing, 1 a call, 2 media.
    internal static void LinkNotes(bool here, int type, bool sourceHere, out string pc, out string other)
    {
        string has = type > 0 && sourceHere == here ? (type == 1 ? "On a call" : "Playing") : "Ready to play";
        pc = here ? has : "Connected"; other = here ? "Connected" : has;
    }

    // The AirPods don't always say so when the other device goes. But they broadcast how many are connected, and if that's one
    // while they're linked to this PC, it's this PC: there's nobody to ask for the sound, or to give it back to.
    // (29 December 2026: PodPC went on asking an iPhone that had left, and held the music back while it waited.)
    DateTime aloneSince = DateTime.MinValue, linkOpenAt = DateTime.MinValue;
    internal static bool OnlyUs(bool open, int conn, double heardAgo, bool thinksOtherwise) { return open && conn >= 4 && conn <= 7 && heardAgo < 6 && thinksOtherwise; }
    void AloneTick(DateTime now)
    {
        bool open = link != null && link.AapOpen; if (!open) linkOpenAt = DateTime.MinValue; else if (linkOpenAt == DateTime.MinValue) linkOpenAt = now;
        bool only = OnlyUs(open, mine == null ? 0 : mine.Conn, mine == null ? 99 : (now - mine.At).TotalSeconds, aap.OwnsConnection == 0 || OtherHost() != null);
        if (!only || selfMac == null || (now - linkOpenAt).TotalSeconds < 6) { aloneSince = DateTime.MinValue; return; }
        if (aloneSince == DateTime.MinValue) aloneSince = now;
        if ((now - aloneSince).TotalSeconds < 3) return;
        aloneSince = DateTime.MinValue; bool away = aap.OwnsConnection == 0;
        Log("only this PC is connected to the AirPods" + (away ? ": the sound is here" : ""));
        aap.Connected = new List<string> { selfMac }; greetedHosts.Clear();
        if (aap.AudioSourceMac != selfMac) { aap.AudioSourceMac = null; aap.AudioSourceType = 0; }
        if (away) { aap.OwnsConnection = 1; EndTake(); }
        OnRouteToPc();                                  // also if the sound had already been moved off them
        if (popup.IsVisible) RenderPopup();
    }

    string LinkTitle(string m)
    {
        HostDevice h; string kind = "";
        if (hosts.TryGetValue(m, out h)) { if (h.Name != "") return h.Name; if (h.Called != "") return h.Called; kind = h.Kind; }
        return kind != "" ? kind : "Another Apple device";
    }

    // Clicked on the card. Not a plain switch-over: if the sound has moved there by itself in the meantime, there's nothing to do.
    internal bool PickLink(bool pc)
    {
        if (busyAct || pc == (linkedHere && (!TwoHost || aap.OwnsConnection == 1))) { RenderPopup(); return false; }
        Log(pc ? "this PC picked on the card" : "the other device picked on the card");
        if (!testing) Toggle(true);
        return true;
    }

    void ShowLinks()
    {
        string o = link != null && link.AapOpen && linkedHere ? OtherHost() : null;
        if (o == null) { popup.SetLinks(null, "", false, "", ""); return; }
        HostDevice h; string kind = hosts.TryGetValue(o, out h) ? h.Kind : "";
        string a, b; bool here = linkedHere && (!TwoHost || aap.OwnsConnection == 1); LinkNotes(here, aap.AudioSourceType, aap.AudioSourceMac == selfMac, out a, out b);
        popup.SetLinks(LinkTitle(o), kind, here, a, b);
    }
}

partial class Popup
{
    readonly Grid linksRow = new Grid { Margin = new Thickness(0, 0, 0, 14), Visibility = Visibility.Collapsed };
    readonly ClickBorder[] linkBox = new ClickBorder[2]; public event Action<bool> LinkClicked;      // true: this PC
    readonly TextBlock[] linkIcon = new TextBlock[2], linkName = new TextBlock[2], linkNote = new TextBlock[2];
    string linkOther, linkKind = "", linkA = "", linkB = ""; bool linkHere;
    internal string LinksText { get { return linkOther == null ? "" : linkName[0].Text + ": " + linkA + " | " + linkName[1].Text + ": " + linkB; } }

    void BuildLinks()
    {
        linksRow.ColumnDefinitions.Add(new ColumnDefinition()); linksRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) }); linksRow.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < 2; i++)
        {
            linkIcon[i] = Icon("\uE7F8", 18, Fg); linkIcon[i].Width = 22;
            linkName[i] = new TextBlock { FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            linkNote[i] = new TextBlock { FontSize = 11.5, Margin = new Thickness(0, 1, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            var words = new StackPanel { Margin = new Thickness(9, 0, 0, 1), VerticalAlignment = VerticalAlignment.Center }; words.Children.Add(linkName[i]); words.Children.Add(linkNote[i]);
            var d = new DockPanel(); DockPanel.SetDock(linkIcon[i], Dock.Left); d.Children.Add(linkIcon[i]); d.Children.Add(words);
            int me = i; Func<bool> has = () => (me == 0) == linkHere;
            linkBox[i] = new ClickBorder { State = has, CornerRadius = new CornerRadius(14), Padding = new Thickness(11, 7, 10, 7), BorderThickness = new Thickness(1), Child = d };
            var bx = Access.Button(linkBox[i], "", 14); bx.RenderTransformOrigin = new Point(0.5, 0.5);
            bx.MouseEnter += delegate { if (!has()) bx.Opacity = 0.8; };
            bx.MouseLeave += delegate { bx.Opacity = 1; bx.RenderTransform = null; };
            bx.MouseLeftButtonDown += delegate { if (!has()) bx.RenderTransform = new ScaleTransform(0.97, 0.97); };
            bx.MouseLeftButtonUp += delegate { bx.RenderTransform = null; bx.Opacity = 1; if (!has() && phase != 1 && LinkClicked != null) LinkClicked(me == 0); };
            Grid.SetColumn(linkBox[i], i * 2); linksRow.Children.Add(linkBox[i]);
        }
        linkName[0].Text = "This PC";
    }

    public void SetLinks(string other, string kind, bool here, string a, string b)
    {
        if (other == linkOther && kind == linkKind && here == linkHere && a == linkA && b == linkB) return;
        linkOther = other; linkKind = kind; linkHere = here; linkA = a; linkB = b;
        UpdateLinks();
    }

    internal string ClickLinks()
    {
        var got = new System.Collections.Generic.List<string>(); Action<bool> h = pc => got.Add(pc ? "pc" : "phone"); LinkClicked += h;
        Action<int> click = i => linkBox[i].RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
        SetLinks("Phone", "iPhone", true, "Playing", "Connected"); click(0); click(1); SetLinks("Phone", "iPhone", false, "Connected", "Playing"); click(1); click(0);
        phase = 1; click(0); phase = 0; LinkClicked -= h; return string.Join(" ", got);
    }

    void UpdateLinks()
    {
        linksRow.Visibility = linkOther != null ? Visibility.Visible : Visibility.Collapsed;
        if (linkOther == null || linkBox[0] == null) return;
        linkName[1].Text = linkOther;
        linkIcon[1].Text = linkKind == "iPad" ? "\uE70A" : linkKind == "Mac" ? "\uE7F8" : "\uE8EA";
        for (int i = 0; i < 2; i++)
        {
            bool on = (i == 0) == linkHere;
            linkNote[i].Text = i == 0 ? linkA : linkB;
            linkBox[i].Background = new SolidColorBrush(on ? Color.FromArgb((byte)(light ? 0x20 : 0x38), 0, 122, 255) : light ? Color.FromArgb(0x10, 0, 0, 0) : Color.FromArgb(0x16, 255, 255, 255));
            linkBox[i].BorderBrush = new SolidColorBrush(on ? Color.FromArgb(0xB0, 10, 132, 255) : Color.FromArgb(0, 0, 0, 0));
            linkBox[i].Cursor = on ? System.Windows.Input.Cursors.Arrow : System.Windows.Input.Cursors.Hand;
            linkBox[i].ToolTip = on ? "The sound is here" : i == 0 ? "Use on this PC" : linkOther == "Another Apple device" ? "Send to the other device" : "Send to " + linkOther;
            linkIcon[i].Foreground = linkName[i].Foreground = Fg;
            linkNote[i].Foreground = on ? new SolidColorBrush(light ? Color.FromRgb(0, 88, 208) : Color.FromRgb(110, 182, 255)) : Fg2;
            System.Windows.Automation.AutomationProperties.SetName(linkBox[i], linkName[i].Text + ": " + linkNote[i].Text);
        }
    }
}
