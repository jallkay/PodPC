// Pods.cs - the drawings of AirPods and their cases. Original artwork, drawn from shapes: no Apple pictures are used.
//   pro      silicone tips, short stem          AirPods Pro, all versions
//   open     no tips, short stem                AirPods 3, 4 and 5
//   classic  no tips, long stem                 AirPods 1 and 2
// Each is drawn once into a bitmap (the soft shading uses blurs, too slow to redraw every frame) and kept.
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

partial class Popup
{
    const double PW = 380, PH = 500;                     // the drawing board for one AirPod
    static readonly Dictionary<string, ImageSource> podArt = new Dictionary<string, ImageSource>();

    internal static string PodKind(int model)
    {
        if (model == 0x2002 || model == 0x200F) return "classic";
        return model == 0x2013 || model == 0x2019 || model == 0x201B || model == 0x2030 || model == 0x2036 ? "open" : "pro";
    }
    internal static string CaseKind(int model)
    {
        if (PodKind(model) == "classic") return "classic";
        return model == 0x2013 ? "open3" : PodKind(model) == "open" ? "open4" : model == 0x200E ? "pro1" : "pro";     // the first Pro case has no loop for a strap
    }

    // ---- brushes
    static Color Gy(double v) { byte b = (byte)Math.Round(v); return Color.FromRgb(b, b, (byte)Math.Min(255, b + (b < 250 ? 3 : 0))); }
    static Brush Ink(double o) { return new SolidColorBrush(Color.FromArgb((byte)(o * 255), 20, 20, 30)); }
    static Brush Lit(double o) { return new SolidColorBrush(Color.FromArgb((byte)(o * 255), 255, 255, 255)); }
    static Brush Lin(double x1, double y1, double x2, double y2, params object[] st)
    {
        var g = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(x1, y1), EndPoint = new Point(x2, y2) };
        for (int i = 0; i < st.Length; i += 2) g.GradientStops.Add(new GradientStop((Color)st[i + 1], Convert.ToDouble(st[i])));
        return g;
    }
    static Brush Rad(double x, double y, double r, params object[] st)
    {
        var g = new RadialGradientBrush { MappingMode = BrushMappingMode.Absolute, Center = new Point(x, y), GradientOrigin = new Point(x, y), RadiusX = r, RadiusY = r };
        for (int i = 0; i < st.Length; i += 2) g.GradientStops.Add(new GradientStop((Color)st[i + 1], Convert.ToDouble(st[i])));
        return g;
    }
    static Path Fill(Panel cv, string d, Brush b, double blur = 0)
    {
        var p = new Path { Data = Geometry.Parse(d), Fill = b }; if (blur > 0) p.Effect = new BlurEffect { Radius = blur }; cv.Children.Add(p); return p;
    }
    static Path Line(Panel cv, string d, Brush b, double w, double blur = 0)
    {
        var p = new Path { Data = Geometry.Parse(d), Stroke = b, StrokeThickness = w, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round };
        if (blur > 0) p.Effect = new BlurEffect { Radius = blur }; cv.Children.Add(p); return p;
    }
    static Canvas Inside(Panel cv, string d) { var l = new Canvas { Width = cv.Width, Height = cv.Height, Clip = Geometry.Parse(d) }; cv.Children.Add(l); return l; }
    static Path Oval(Panel cv, double x, double y, double rx, double ry, double turn, Brush b, double blur = 0)
    {
        var p = new Path { Data = new EllipseGeometry(new Point(x, y), rx, ry), Fill = b, RenderTransform = new RotateTransform(turn, x, y) };
        if (blur > 0) p.Effect = new BlurEffect { Radius = blur }; cv.Children.Add(p); return p;
    }
    // a black opening with a fine rim, like the vents
    static void Vent(Panel cv, double x, double y, double w, double h, double turn)
    {
        var g = new Canvas { Width = PW, Height = PH, RenderTransform = new RotateTransform(turn, x, y) }; cv.Children.Add(g);
        var outer = new Rectangle { Width = w + 7, Height = h + 7, RadiusX = (h + 7) / 2, RadiusY = (h + 7) / 2, Fill = Lin(0, 0, 0, h + 7, 0, Gy(168), 1, Gy(236)) }; Canvas.SetLeft(outer, x - w / 2 - 3.5); Canvas.SetTop(outer, y - h / 2 - 3.5); g.Children.Add(outer);
        var r = new Rectangle { Width = w, Height = h, RadiusX = h / 2, RadiusY = h / 2, Fill = Lin(0, 0, 0, h, 0, Color.FromRgb(16, 16, 20), 0.6, Color.FromRgb(38, 38, 44), 1, Color.FromRgb(70, 70, 78)) }; Canvas.SetLeft(r, x - w / 2); Canvas.SetTop(r, y - h / 2); g.Children.Add(r);
    }

    static ImageSource Shot(FrameworkElement root, double w, double h, bool mirror)
    {
        if (mirror) { root.RenderTransform = new ScaleTransform(-1, 1, w / 2, 0); }
        var hold = new Grid { Width = w, Height = h }; hold.Children.Add(root);
        hold.Measure(new Size(w, h)); hold.Arrange(new Rect(0, 0, w, h)); hold.UpdateLayout();
        var b = new RenderTargetBitmap((int)w, (int)h, 96, 96, PixelFormats.Pbgra32); b.Render(hold); b.Freeze(); return b;
    }

    // One AirPod, standing on its stem: the stem on the outside, the head towards the other one.
    static ImageSource PodPicture(bool left, string kind)
    {
        string key = kind + (left ? "L" : "R"); ImageSource done; if (podArt.TryGetValue(key, out done)) return done;
        var root = new Canvas { Width = PW, Height = PH };
        bool pro = kind == "pro", classic = kind == "classic";
        double foot = classic ? 478 : 436, sl = classic ? 78 : 70, sr = classic ? 134 : 134;         // the stem: bottom, left, right
        string f = foot.ToString(System.Globalization.CultureInfo.InvariantCulture), f2 = (foot - 16).ToString(System.Globalization.CultureInfo.InvariantCulture);
        string body = pro
            ? "M70," + f2 + " V214 C54,190 44,160 48,126 C54,68 104,34 162,36 C222,38 272,78 280,132 C286,176 268,210 236,226 C204,241 168,238 142,226 C136,236 134,250 134,268 V" + f2 + " C134," + f + " 126," + f + " 118," + f + " H86 C78," + f + " 70," + f + " 70," + f2 + " Z"
            : classic
            ? "M78," + f2 + " V146 C78,84 120,40 180,38 C246,36 296,78 298,132 C300,184 262,220 212,220 C178,220 150,208 134,190 V" + f2 + " C134," + f + " 127," + f + " 120," + f + " H92 C85," + f + " 78," + f + " 78," + f2 + " Z"
            : "M70," + f2 + " V196 C62,146 78,92 122,62 C170,30 234,42 272,86 C300,118 314,158 308,196 C303,224 282,240 252,242 C212,244 172,232 144,208 C136,220 134,238 134,258 V" + f2 + " C134," + f + " 126," + f + " 118," + f + " H86 C78," + f + " 70," + f + " 70," + f2 + " Z";

        // shadow on the ground
        Oval(root, (sl + sr) / 2 + 16, foot + 6, 62, 9, 0, Ink(0.34), 14);

        // silicone tip, behind the head: it points in and slightly down
        if (pro)
        {
            var t = new Canvas { Width = PW, Height = PH, RenderTransform = new RotateTransform(33, 236, 178) }; root.Children.Add(t);
            const string tip = "M226,112 C256,94 296,100 318,132 C334,158 334,198 318,224 C296,256 256,262 226,244 C214,224 214,132 226,112 Z";
            Fill(t, tip, Lin(0, 100, 0, 256, 0, Gy(250), 0.3, Gy(238), 0.65, Gy(206), 1, Gy(166)));
            var tl = Inside(t, tip);
            Line(tl, "M236,100 C262,120 262,236 236,256", Ink(0.2), 9, 10);                               // the fold where it meets the head
            Line(tl, "M262,112 C284,112 304,122 314,142", Lit(0.95), 9, 9);
            Line(tl, "M262,248 C292,246 318,226 326,196", Ink(0.2), 14, 16);
            Oval(t, 318, 178, 15, 33, 0, Lin(303, 0, 333, 0, 0, Gy(150), 1, Gy(226)));
            Oval(t, 320, 178, 10.5, 26, 0, Lin(0, 152, 0, 204, 0, Color.FromRgb(24, 24, 28), 1, Color.FromRgb(74, 74, 82)));
            for (int i = -3; i <= 3; i++) Line(t, "M" + (313 + Math.Abs(i)).ToString(System.Globalization.CultureInfo.InvariantCulture) + "," + (178 + i * 6.4).ToString(System.Globalization.CultureInfo.InvariantCulture) + " h" + (13 - 2 * Math.Abs(i)), Lit(0.13), 1.6);
            Line(t, tip, Ink(0.14), 2);
        }

        // head and stem, one piece of glossy white
        Fill(root, body, Rad(pro ? 124 : classic ? 168 : 158, pro ? 84 : 92, pro ? 222 : 206, 0, Gy(255), 0.3, Gy(251), 0.52, Gy(236), 0.74, Gy(206), 0.92, Gy(170), 1, Gy(158)));
        var l = Inside(root, body);
        // the stem is a cylinder; its shading fades in below the head, so the two run into each other
        var stem = new Canvas { Width = PW, Height = PH, OpacityMask = Lin(0, 176, 0, 300, 0, Color.FromArgb(0, 0, 0, 0), 0.5, Color.FromArgb(150, 0, 0, 0), 1, Color.FromArgb(255, 0, 0, 0)) }; l.Children.Add(stem);
        Fill(stem, "M0,0 H" + sr + " V" + PH + " H0 Z", Lin(sl, 0, sr, 0, 0, Gy(168), 0.12, Gy(214), 0.34, Gy(255), 0.52, Gy(247), 0.78, Gy(206), 0.93, Gy(168), 1, Gy(150)));
        Fill(stem, "M" + sr + ",0 H" + PW + " V" + PH + " H" + sr + " Z", Brushes.Transparent);
        Line(stem, "M" + (sl + 23) + ",230 V" + (foot - 30), Lit(0.95), 9, 9);
        Line(l, pro ? "M284,150 C282,204 236,240 176,238 C156,236 142,230 134,250" : classic ? "M300,140 C298,196 254,224 204,222 C172,220 150,210 134,196" : "M310,176 C312,222 280,246 244,244 C202,244 168,230 140,212", Ink(0.42), 30, 30);      // underside
        Line(l, pro ? "M62,120 C72,74 112,48 160,48" : classic ? "M92,130 C96,82 134,52 178,50" : "M80,140 C82,102 104,74 136,60", Lit(1), 20, 18);                                       // light from the upper outside
        Line(l, pro ? "M196,58 C234,72 258,98 264,130" : classic ? "M216,54 C254,66 278,92 284,122" : "M216,58 C250,72 276,102 288,136", Lit(0.7), 9, 10);
        Line(l, pro ? "M286,120 C292,160 280,196 246,218" : classic ? "M306,120 C306,170 280,206 236,222" : "M300,120 C318,160 318,200 296,226", Ink(0.24), 13, 14);          // the far side turning away
        Line(l, pro ? "M206,214 C230,206 250,190 260,168" : classic ? "M212,198 C240,194 262,178 272,156" : "M232,224 C256,222 276,212 286,196", Lit(0.42), 8, 11);               // light coming back off the table

        // openings
        if (pro) { Vent(root, 112, 92, 62, 25, -34); Oval(root, 150, 246, 0, 0, 0, Ink(0)); }
        else if (classic)
        {
            Oval(root, 292, 134, 9.5, 31, -4, Lin(282, 0, 302, 0, 0, Color.FromRgb(20, 20, 24), 1, Color.FromRgb(84, 84, 92)));
            Oval(root, 226, 124, 10, 10, 0, Lin(0, 114, 0, 134, 0, Gy(150), 1, Gy(238))); Oval(root, 226, 124, 7, 7, 0, new SolidColorBrush(Color.FromRgb(26, 26, 30)));
            Vent(root, 128, 72, 30, 9, -42);
        }
        else
        {
            Oval(root, 297, 178, 16.5, 43, -14, Lin(280, 0, 314, 0, 0, Gy(150), 1, Gy(238)));
            Oval(root, 299, 178, 12, 37, -14, Lin(0, 140, 0, 216, 0, Color.FromRgb(22, 22, 26), 1, Color.FromRgb(78, 78, 86)));
            Vent(root, 190, 88, 56, 25, 24);
        }

        // the metal end of the stem
        string cap = "M" + (sl + 5) + "," + (foot - 11) + " H" + (sr - 5) + " V" + (foot - 6) + " C" + (sr - 6) + "," + foot + " " + (sr - 14) + "," + foot + " " + (sr - 18) + "," + foot + " H" + (sl + 18) + " C" + (sl + 14) + "," + foot + " " + (sl + 6) + "," + foot + " " + (sl + 5) + "," + (foot - 6) + " Z";
        Fill(root, cap, Lin(sl, 0, sr, 0, 0, Gy(120), 0.25, Gy(214), 0.45, Gy(248), 0.7, Gy(170), 1, Gy(108)));
        Line(root, "M" + (sl + 4) + "," + (foot - 12) + " H" + (sr - 4), Ink(0.28), 1.6);

        Line(root, body, Ink(0.15), 2.2);                                   // a hair of an edge, so white shows on white
        return podArt[key] = Shot(root, PW, PH, !left);
    }

    // The case from the front, lid closed. w x h as the real ones measure, in the same scale.
    static void CaseSize(string kind, out double w, out double h)
    {
        if (kind == "classic") { w = 443; h = 535; } else if (kind == "open3") { w = 544; h = 464; } else if (kind == "open4") { w = 501; h = 462; } else { w = 606; h = 452; }
    }
    static ImageSource CasePicture(string kind)
    {
        string key = "case-" + kind; ImageSource done; if (podArt.TryGetValue(key, out done)) return done;
        double w, h; CaseSize(kind, out w, out h);
        const double pad = 22; var root = new Canvas { Width = w + 2 * pad, Height = h + 2 * pad };
        double x0 = pad, y0 = pad, x1 = pad + w, y1 = pad + h, r = kind == "classic" ? 128 : 172, q = r * 0.3; var inv = System.Globalization.CultureInfo.InvariantCulture;
        string body = string.Format(inv, "M{0},{1} H{2} C{3},{1} {4},{5} {4},{6} V{7} C{4},{8} {3},{9} {2},{9} H{0} C{10},{9} {11},{8} {11},{7} V{6} C{11},{5} {10},{1} {0},{1} Z", x0 + r, y0, x1 - r, x1 - q, x1, y0 + q, y0 + r, y1 - r, y1 - q, y1, x0 + q, x0);
        double seam = y0 + h * (kind == "classic" ? 0.27 : 0.315);

        Oval(root, x0 + w / 2, y1 - 2, w * 0.4, 12, 0, Ink(0.4), 18);
        if (kind == "pro")                                                  // the strap loop on the right side
        {
            var loop = new Rectangle { Width = 26, Height = 92, RadiusX = 13, RadiusY = 13, Fill = Lin(0, 0, 0, 92, 0, Gy(120), 0.3, Gy(226), 0.7, Gy(196), 1, Gy(104)) };
            Canvas.SetLeft(loop, x1 - 19); Canvas.SetTop(loop, seam + 44); root.Children.Add(loop);
        }
        Fill(root, body, Lin(x0, 0, x1, 0, 0, Gy(164), 0.05, Gy(200), 0.14, Gy(232), 0.3, Gy(247), 0.52, Gy(252), 0.74, Gy(243), 0.88, Gy(222), 0.96, Gy(190), 1, Gy(156)));
        var l = Inside(root, body);
        Fill(l, string.Format(inv, "M{0},{1} H{2} V{3} H{0} Z", x0, y0, x1, y1), Lin(0, y0, 0, y1, 0, Color.FromArgb(150, 255, 255, 255), 0.2, Color.FromArgb(40, 255, 255, 255), 0.55, Color.FromArgb(0, 0, 0, 0), 0.8, Color.FromArgb(22, 20, 20, 34), 0.93, Color.FromArgb(66, 20, 20, 34), 1, Color.FromArgb(120, 20, 20, 34)));
        Func<double, Brush> fade = o => new LinearGradientBrush(new GradientStopCollection { new GradientStop(Color.FromArgb(0, 255, 255, 255), 0), new GradientStop(Color.FromArgb((byte)(o * 255), 255, 255, 255), 0.3), new GradientStop(Color.FromArgb((byte)(o * 255), 255, 255, 255), 0.62), new GradientStop(Color.FromArgb(0, 255, 255, 255), 1) }, 90);
        Fill(l, string.Format(inv, "M{0},{1} H{2} V{3} H{0} Z", x0 + w * 0.1, y0 + 14, x0 + w * 0.17, y1 - 20), fade(0.95), 24);         // window light down the left, gone before the corners
        Fill(l, string.Format(inv, "M{0},{1} H{2} V{3} H{0} Z", x1 - w * 0.14, y0 + 14, x1 - w * 0.1, y1 - 20), fade(0.55), 18);
        Line(l, string.Format(inv, "M{0},{1} H{2}", x0 + r * 0.9, y0 + 16, x1 - r * 0.9), Lit(1), 14, 14);
        // the lid's edge: a shadow, then the light it catches
        Line(l, string.Format(inv, "M{0},{1} H{2}", x0, seam + 5, x1), Ink(0.14), 10, 10);
        Line(l, string.Format(inv, "M{0},{1} H{2}", x0, seam, x1), Ink(0.5), 2.6);
        Line(l, string.Format(inv, "M{0},{1} H{2}", x0, seam + 3, x1), Lit(0.9), 2);
        // the light
        double lx = x0 + w / 2, ly = seam + (y1 - seam) * (kind == "classic" ? 0.2 : 0.24);
        Oval(l, lx, ly, 22, 22, 0, new SolidColorBrush(Color.FromArgb(120, 52, 199, 89)), 20);
        Oval(l, lx, ly, 8.5, 8.5, 0, Rad(lx, ly - 2, 9, 0, Color.FromRgb(160, 255, 180), 0.6, Color.FromRgb(52, 211, 94), 1, Color.FromRgb(38, 170, 74)));
        Line(root, body, Ink(0.16), 2.6);
        return podArt[key] = Shot(root, root.Width, root.Height, false);
    }

    static Image Pic(ImageSource s, double height)
    {
        var i = new Image { Source = s, Height = height, Width = height * s.Width / s.Height, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(i, BitmapScalingMode.HighQuality); return i;
    }
    static Image Bud(bool left, string kind = "pro") { return Pic(PodPicture(left, kind), 38); }
    static double CaseHeight(string kind) { return kind == "classic" ? 37 : 30; }
    static Image CaseGlyph(string kind = "pro") { return Pic(CasePicture(kind), CaseHeight(kind)); }

    // Both AirPods side by side, "height" high.
    static FrameworkElement Both(string kind, double height)
    {
        var two = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        two.Children.Add(Pic(PodPicture(true, kind), height)); var r = Pic(PodPicture(false, kind), height); r.Margin = new Thickness(-height * (kind == "pro" ? 0.04 : 0.09), 0, 0, 0); two.Children.Add(r);
        return two;
    }

    // The card's three pictures, for this model.
    int artModel = -1;
    public void SetModel(int model)
    {
        if (model == artModel) return;
        artModel = model;
        left.SetPicture(PodPicture(true, PodKind(model)), 38); right.SetPicture(PodPicture(false, PodKind(model)), 38);
        caseT.SetPicture(CasePicture(CaseKind(model)), CaseHeight(CaseKind(model)));
    }
}
