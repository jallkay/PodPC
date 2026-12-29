// MorePage.cs - "More options": the few things some people want differently. Everything here has a sensible setting already.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

partial class Popup
{
    public event Action<string, bool> OptionSwitched;             // popups, pause, mic, tray, updates
    public bool PopUps = true;                                    // cards that come up by themselves

    DockPanel morePane; readonly ClickBorder moreBack = RoundButton("\uE76B", 11, "Back to settings");
    readonly TextBlock moreTitle = new TextBlock { Text = "More options", FontSize = 17, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 1) };
    readonly Border moreGroup = new Border { CornerRadius = new CornerRadius(18), Padding = new Thickness(16, 4, 14, 4) };
    readonly Dictionary<string, SettingRow> options = new Dictionary<string, SettingRow>(); readonly Dictionary<string, bool> optionOn = new Dictionary<string, bool>();
    readonly List<Border> moreLines = new List<Border>();
    static readonly string[][] OptionText = {
        // key, title, sentence when on, sentence when off
        new[] { "popups", "Pop up by itself", "A card for battery, cases and switching.", "Only when you click the tray icon." },
        new[] { "pause", "Pause when you take one out", "And carry on when it's back in.", "Keeps playing." },
        new[] { "mic", "AirPods microphone on calls", "Your voice goes through the AirPods, and the sound drops to call quality.", "Calls use this PC's own microphone, so everything stays at full quality." },
        new[] { "quiet", "Quiet speakers", "This PC's speakers stay off while you wear your AirPods nearby.", "Sounds can play out loud before your AirPods take over." },
        new[] { "squeeze", "Squeeze to mute on calls", "Squeeze once to mute the microphone, and again to unmute.", "A squeeze does what it always does." },
        new[] { "tray", "Battery on the tray icon", "Shows the lower of the two.", "Shows two AirPods." },
        new[] { "updates", "Tell me about updates", "Asks GitHub once a day. Never installs anything.", "PodPC doesn't go online." } };

    void BuildMore()
    {
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 16) };
        moreBack.MouseLeftButtonUp += delegate { ShowPage(1); };
        head.Children.Add(moreBack); head.Children.Add(moreTitle);
        var rows = new StackPanel();
        foreach (var o in OptionText)
        {
            string key = o[0];
            if (rows.Children.Count > 0) { var l = new Border { Height = 1 }; moreLines.Add(l); rows.Children.Add(l); }
            var r = new SettingRow(o[1], on => { optionOn[key] = on; UpdateMore(true); if (OptionSwitched != null) OptionSwitched(key, on); });
            options[key] = r; optionOn[key] = false; rows.Children.Add(r.Root);
        }
        moreGroup.Child = rows;
        morePane = new DockPanel { Visibility = Visibility.Collapsed, LastChildFill = false };
        DockPanel.SetDock(head, Dock.Top); DockPanel.SetDock(moreGroup, Dock.Top);
        morePane.Children.Add(head); morePane.Children.Add(moreGroup);
    }

    public void SetOptions(bool popups, bool pause, bool mic, bool squeeze, bool tray, bool updates, bool service)
    {
        PopUps = popups;
        optionOn["popups"] = popups; optionOn["pause"] = pause; optionOn["mic"] = mic; optionOn["squeeze"] = squeeze && service; handOver = service; optionOn["tray"] = tray; optionOn["updates"] = updates;
        UpdateMore(page == 4);
    }

    public void SetQuiet(bool on) { optionOn["quiet"] = on; }
    bool handOver = true; public bool MicClear, MicNeedsFFmpeg;
    void UpdateMore(bool animate)
    {
        if (morePane == null) return;
        moreBack.Background = Neutral(); moreBack.BorderBrush = Rim(); ((TextBlock)moreBack.Child).Foreground = Fg; moreTitle.Foreground = Fg;
        moreGroup.Background = new SolidColorBrush(light ? Color.FromArgb(0x7A, 255, 255, 255) : Color.FromArgb(0x18, 255, 255, 255));
        foreach (var l in moreLines) l.Background = Track;
        foreach (var o in OptionText) options[o[0]].Set(optionOn[o[0]], o[0] != "squeeze" || handOver, o[0] == "squeeze" && !handOver ? "Needs Mac-style hand-over. Run PodPC Setup to add it." : o[0] == "mic" && MicNeedsFFmpeg ? (optionOn["mic"] ? "The sound drops to call quality. " : "") + "Run PodPC Setup again and tick AirPods microphone to use it with full sound." : o[0] == "mic" && MicClear && optionOn["mic"] ? "Your voice goes through the AirPods, and the sound stays at full quality." : optionOn[o[0]] ? o[2] : o[3], Fg, Fg2, light, animate);
    }

    // The version in the corner of the settings; it turns into the way to a newer one.
    public void SetUpdate(string version)
    {
        var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        foot.Text = version == null ? "PodPC " + v.Major + "." + v.Minor : "Get PodPC " + version;
        newer = version != null; AutomationProperties.SetName(foot, version == null ? foot.Text + ". See what's new on GitHub" : foot.Text + " from GitHub");
        UpdateSettings(false);
    }
    bool newer;

    // ------------------------------------------------------------------ a question or some news, on the same card as new AirPods
    Action offerYes, offerNo; string offerYesText, offerNoText; bool offer;
    public void ShowOffer(string title, string text, string yes, string no, Action onYes, Action onNo)
    {
        newArt.Children.Clear();
        newArt.Children.Add(Both(PodKind(artModel), 104));
        newTitle.Text = title; offer = true; offerYesText = yes; offerNoText = no; offerYes = onYes; offerNo = onNo;
        ShowPage(3); NewState(0, text);
    }
    internal string newTitleText { get { return newTitle.Text; } }
    void AnswerOffer(bool yes)
    {
        var a = yes ? offerYes : offerNo; offer = false; offerYes = offerNo = null;
        FadeOut(); if (a != null) a();
    }

    // ------------------------------------------------------------------ keyboard: where Tab starts on each page
    void FocusPage()
    {
        if (!IsActive) return;
        FrameworkElement f = page == 0 ? btn : page == 1 ? backBtn : page == 2 ? devBack : page == 3 ? newBtn : (FrameworkElement)moreBack;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() => { if (f.IsVisible && !Editing) f.Focus(); }));
    }
    void GoBack() { if (page == 2 || page == 4) ShowPage(1); else if (page == 1) ShowPage(0); else CloseByUser(); }

    // self-test: every clickable thing on every page has a name, takes the keyboard, and can be pressed by a screen reader
    public string CheckAccess()
    {
        var log = new List<string>();
        Left = Top = -5000; Opacity = 0; Show();
        SetModes(true, 2, true, true); SetSettings(true, false, 1); SetOptions(true, true, true, false, false, false, true);
        SetDevices(new List<DeviceItem> { new DeviceItem { Id = "A", Title = "One", Kind = "buds", Current = true, CanUse = true }, new DeviceItem { Id = "B", Title = "Two", Kind = "overear", CanUse = true } });
        for (int pg = 0; pg <= 4; pg++)
        {
            if (pg == 3) ShowNew("AirPods 4", false, false); else ShowPage(pg);
            if (pg == 2) DrawDevices();
            UpdateLayout();
            int n = 0;
            foreach (var e in All(host).Where(x => x.IsVisible && x.Cursor == Cursors.Hand))
            {
                n++; var p = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(e);
                if (!e.Focusable) log.Add("page " + pg + ": NOT REACHABLE " + e.GetType().Name + " " + AutomationProperties.GetName(e));
                else if (p == null || string.IsNullOrEmpty(p.GetName())) log.Add("page " + pg + ": NO NAME " + e.GetType().Name);
                else if (p.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke) == null && p.GetPattern(System.Windows.Automation.Peers.PatternInterface.Toggle) == null) log.Add("page " + pg + ": CAN'T PRESS " + p.GetName());
            }
            log.Add(n.ToString());
        }
        ShowPage(4); var row = options["mic"].Root; var tp = (System.Windows.Automation.Provider.IToggleProvider)System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(row).GetPattern(System.Windows.Automation.Peers.PatternInterface.Toggle);
        log.Add("mic " + tp.ToggleState); Access.Click(row); log.Add("then " + tp.ToggleState);
        GoBack(); log.Add("esc to page " + page); GoBack(); log.Add("esc to page " + page);
        Close();
        return string.Join(", ", log);
    }
    static IEnumerable<FrameworkElement> All(DependencyObject d)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = VisualTreeHelper.GetChild(d, i); var f = c as FrameworkElement;
            if (f != null) yield return f;
            foreach (var x in All(c)) yield return x;
        }
    }
}
