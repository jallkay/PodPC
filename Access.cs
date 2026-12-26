// Access.cs - the card's own buttons and switches, made to work with the keyboard and with screen readers (Narrator).
// They are drawn shapes, not Windows controls, so Windows has to be told what each one is, what it's called and how to
// press it. Tab moves, Enter or Space presses, Esc goes back; the blue outline only shows when you use the keyboard.
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

interface IPressable { Func<bool> State { get; } bool Whole { get; } }      // State: for switches and choices; Whole: its insides aren't read out one by one

class ClickBorder : Border, IPressable
{
    public Func<bool> State { get; set; } public bool Whole { get { return true; } }
    protected override AutomationPeer OnCreateAutomationPeer() { return new ClickPeer(this); }
}
class ClickPanel : DockPanel, IPressable
{
    public Func<bool> State { get; set; } public bool Whole { get; set; }
    protected override AutomationPeer OnCreateAutomationPeer() { return new ClickPeer(this); }
}
class ClickGrid : Grid, IPressable
{
    public Func<bool> State { get; set; } public bool Whole { get { return true; } }
    protected override AutomationPeer OnCreateAutomationPeer() { return new ClickPeer(this); }
}
class ClickText : TextBlock, IPressable
{
    public Func<bool> State { get; set; } public bool Whole { get { return true; } }
    protected override AutomationPeer OnCreateAutomationPeer() { return new ClickPeer(this); }
}

sealed class ClickPeer : FrameworkElementAutomationPeer, IInvokeProvider, IToggleProvider
{
    readonly IPressable me;
    public ClickPeer(FrameworkElement e) : base(e) { me = (IPressable)e; }
    protected override AutomationControlType GetAutomationControlTypeCore() { return me.State != null ? AutomationControlType.CheckBox : AutomationControlType.Button; }
    protected override string GetClassNameCore() { return me.State != null ? "CheckBox" : "Button"; }
    protected override bool IsControlElementCore() { return true; }
    protected override bool IsContentElementCore() { return true; }
    protected override List<AutomationPeer> GetChildrenCore() { return me.Whole ? null : base.GetChildrenCore(); }
    public override object GetPattern(PatternInterface p)
    {
        if (p == PatternInterface.Invoke && me.State == null) return this;
        if (p == PatternInterface.Toggle && me.State != null) return this;
        return base.GetPattern(p);
    }
    public void Invoke() { Owner.Dispatcher.BeginInvoke(new Action(() => Access.Click((UIElement)Owner))); }
    public void Toggle() { Invoke(); }
    public ToggleState ToggleState { get { return me.State != null && me.State() ? ToggleState.On : ToggleState.Off; } }
}

static class Access
{
    public static void Click(UIElement e)
    {
        e.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
    }

    // Makes a drawn shape a proper button: reachable with Tab, pressed with Enter or Space, and named.
    public static T Button<T>(T e, string name, double round) where T : FrameworkElement, IPressable
    {
        e.Focusable = true; e.FocusVisualStyle = Outline(round);
        AutomationProperties.SetName(e, name);
        e.KeyDown += (s, k) => { if ((k.Key == Key.Enter || k.Key == Key.Space) && e.IsFocused && !k.IsRepeat) { k.Handled = true; Click(e); } };
        return e;
    }

    static Style Outline(double round)
    {
        var r = new FrameworkElementFactory(typeof(Rectangle));
        r.SetValue(Shape.StrokeProperty, new SolidColorBrush(Color.FromRgb(64, 156, 255))); r.SetValue(Shape.StrokeThicknessProperty, 2.0);
        r.SetValue(Rectangle.RadiusXProperty, round + 3); r.SetValue(Rectangle.RadiusYProperty, round + 3); r.SetValue(FrameworkElement.MarginProperty, new Thickness(-3));
        var st = new Style(); st.Setters.Add(new Setter(Control.TemplateProperty, new ControlTemplate { VisualTree = r }));
        return st;
    }

    // Read out when it changes, without having to go and look ("Moved to iPhone").
    public static void Announce(TextBlock t)
    {
        var p = UIElementAutomationPeer.FromElement(t); if (p != null) p.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
