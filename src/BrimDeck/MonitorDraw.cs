using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using BrimDeck.Core;

namespace BrimDeck;

// Drawing shared by the system monitor's page and its collapsed strip. The page draws itself in a few elements that render
// directly instead of a tree of text blocks and borders: a new reading changes what they draw, never the layout, so it costs
// one redraw of the panel and no measuring. The look follows ftop by Nongfsq (https://github.com/Nongfsq/ftop, MIT License;
// see ThirdPartyNotices.txt). The page and the collapsed strip lead their figures alike: CPU, memory and GPU with a dial
// carrying the reading's letter (Dial), the rates with an arrow and the temperatures with a thermometer (Arrow), the drives with a
// box carrying their letter (DriveBox) and their rates with an arrow on a line (DriveRead, DriveWrite).
internal enum MonitorGlyph { Down, Up, Thermometer, Screen, DownTotal, UpTotal, DriveRead, DriveWrite }
// What is drawn of a dial (MonitorDraw.Dial): its track and letter, the arc of its share, or both.
[Flags] internal enum DialParts { Face = 1, Share = 2, All = Face | Share }

internal static class MonitorDraw
{
    // The arrows and the thermometer on a 16 unit grid, stroked. Both arrows span 2.75 to 13.25, about the box's centre: the down
    // arrow drawn a quarter unit higher and the up arrow a quarter lower stood a pixel apart in the collapsed row at 150 %.
    private static readonly Dictionary<MonitorGlyph, Geometry> Glyphs = new()
    {
        [MonitorGlyph.Down] = Frozen("M8,2.75 V13.25 M3.8,9.05 L8,13.25 L12.2,9.05"),
        [MonitorGlyph.Up] = Frozen("M8,13.25 V2.75 M3.8,6.95 L8,2.75 L12.2,6.95"),
        [MonitorGlyph.Thermometer] = Frozen("M6,9.6 V4.4 A2,2 0 0 1 10,4.4 V9.6 A3.2,3.2 0 1 1 6,9.6 Z M8,7.2 V12"),
        // A monitor on its stand, for the frame rate; from 2.25 to 13.75, about the box's centre.
        [MonitorGlyph.Screen] = Frozen("M3.5,2.25 H12.5 A1.5,1.5 0 0 1 14,3.75 V9.75 A1.5,1.5 0 0 1 12.5,11.25 H3.5 A1.5,1.5 0 0 1 2,9.75 V3.75 A1.5,1.5 0 0 1 3.5,2.25 Z M8,11.25 V13.75 M5.5,13.75 H10.5"),
        // Two chevrons down and up (Lucide's chevrons-down and chevrons-up, scaled from 24 to 16), for the traffic over a period: the
        // pair spans 4 to 12 about the box's centre.
        [MonitorGlyph.DownTotal] = Frozen("M4.67,4 L8,7.33 L11.33,4 M4.67,8.67 L8,12 L11.33,8.67"),
        [MonitorGlyph.UpTotal] = Frozen("M4.67,12 L8,8.67 L11.33,12 M4.67,7.33 L8,4 L11.33,7.33"),
        // A drive's rates: an arrow leaving a line (read) and one coming down onto it (written), so they are not taken for the network's
        // arrows; after Lucide's arrow-up-from-line and arrow-down-to-line (ISC License), scaled from 24 to 16.
        [MonitorGlyph.DriveRead] = Frozen("M8,11.33 V2 M4,6 L8,2 L12,6 M3.33,14 H12.67"),
        [MonitorGlyph.DriveWrite] = Frozen("M8,2 V11.33 M4,7.33 L8,11.33 L12,7.33 M3.33,14 H12.67"),
    };
    private static Geometry Frozen(string data) { var geometry = Geometry.Parse(data); geometry.Freeze(); return geometry; }

    // Text set once per string, size, weight and color: the same figures come back every second, so they are not laid out again.
    private static readonly Dictionary<(string, double, bool, bool, string, double), FormattedText> Texts = [];
    // Those texts as drawings, each at the height it is drawn at (BaselineKept).
    private static readonly Dictionary<(FormattedText Text, double Y), Drawing> Drawn = [];
    // Looked up per use: the user's font may change (Fonts.Version), and the texts and letters kept here were set in the old one.
    private static Typeface Regular => Fonts.Face(UiFontRole.Panel);
    private static Typeface Strong => Fonts.Face(UiFontRole.Panel, FontWeights.SemiBold);
    private static Typeface Display => Fonts.Face(UiFontRole.Display, FontWeights.SemiBold);
    private static int _fontSeen = -1;
    private static void KeepFresh() { if (_fontSeen == Fonts.Version) return; _fontSeen = Fonts.Version; Texts.Clear(); Drawn.Clear(); Letters.Clear(); }

    // Clears all static rendering caches across the monitor and device drawing helpers when idle or released (App.Memory.cs).
    internal static void ClearStaticCaches()
    {
        Texts.Clear();
        Drawn.Clear();
        Letters.Clear();
        ArcGeometries.Clear();
        BoxGeometries.Clear();
        Pens.Clear();
        Places.Clear();
        Faints.Clear();
        CellBrushes.Clear();
        TickColors.Clear();
        MonitorThemeColors.ClearStaticCaches();
        StreamedGeometry.ClearCaches();
    }

    public static FormattedText Text(string text, double size, string color, double pixelsPerDip, bool strong = false, bool display = false)
    {
        KeepFresh();
        var key = (text, size, strong, display, color, pixelsPerDip);
        if (Texts.TryGetValue(key, out var known)) return known;
        if (Texts.Count > 768) { Texts.Clear(); Drawn.Clear(); }
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, display ? Display : strong ? Strong : Regular,
            size, UI.Brush(color), pixelsPerDip);
        return Texts[key] = formatted;
    }

    // One line cut with an ellipsis to the width; not cached, as the width varies.
    public static FormattedText Trimmed(string text, double size, string color, double width, double pixelsPerDip, bool strong = false)
        => new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, strong ? Strong : Regular, size, UI.Brush(color), pixelsPerDip)
        { MaxTextWidth = Math.Max(1, width), MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };

    // The text's baseline placed at y, so figures of different sizes on one line sit on one baseline.
    public static void Baseline(DrawingContext drawing, FormattedText text, double x, double baseline) => GlyphPaint.Draw(drawing, text, new Point(x, baseline - text.Baseline));

    // The same for a text drawn again and again at one height, as most of the collapsed row's figures are from one reading to
    // the next. DrawText lays a text's glyphs out again on every call, whether the text is kept (Text) or not: drawn this way,
    // the row's twenty figures took 0.6 ms less of the UI thread each time the row was drawn (measured 2026-11-10). The text is
    // drawn once into a drawing and that is placed along the row. Its height is drawn into the drawing rather than placed: a
    // baseline that falls halfway between two device pixels is put on one of them, and moved there by a transform it fell on
    // the other (seen at 125%), a pixel away from where DrawText puts it.
    public static void BaselineKept(DrawingContext drawing, FormattedText text, double x, double baseline)
    {
        double y = baseline - text.Baseline;
        if (!Drawn.TryGetValue((text, y), out var made))
        {
            var group = new DrawingGroup();
            using (var context = group.Open()) GlyphPaint.Draw(context, text, new Point(0, y));
            group.Freeze();
            if (Drawn.Count > 1024) Drawn.Clear();
            Drawn[(text, y)] = made = group;
        }
        drawing.PushTransform(Placed(new Matrix(1, 0, 0, 1, x, 0)));
        drawing.DrawDrawing(made);
        drawing.Pop();
    }

    // A dial: three quarters of a circle, from lower left over the top to lower right, on the quota rings' track, filled clockwise
    // by the share, with the reading's letter inside. The gap tells it from the full quota rings beside it in the collapsed row,
    // and a letter stays legible at that size where a glyph does not. On the page its centre sits a thirty-second of its size below
    // the centre given, so the open circle looks centred; the letter is centred on its own outline, not on the font's box.
    // parts: the track and the letter (Face), the share's arc (Share), or all of it; the collapsed row draws the two apart, as
    // only the arc moves while a reading eases (MonitorStrip).
    private const double DialStart = Math.PI * 1.25, DialSweep = Math.PI * 1.5;
    // onCentre: the circle's centre is the centre given. The collapsed row asks for it: there the dials stand among whole rings
    // (the quotas', the devices') and beside figures, all on one midline (CompactLine), and a dial lowered to centre its open
    // outline had its top below the rings' and its letter a pixel and a half below the figure after it (150 %).
    public static void Dial(DrawingContext drawing, Point center, double size, double ring, double letterSize, double? share, string color, string letter, double ppd,
        DialParts parts = DialParts.All, PanelLook? look = null, bool onCentre = false)
    {
        var Look = look ?? PanelTheme.Main;
        double radius = size / 2 - ring / 2;
        var c = new Point(center.X, center.Y + (onCentre ? 0 : size / 32));
        if ((parts & DialParts.Face) != 0) DialArc(drawing, c, radius, ring, 1, Look.Hex("ringTrack"));
        if ((parts & DialParts.Share) != 0 && share is { } value && value > .002) DialArc(drawing, c, radius, ring, Math.Min(1, value), color);
        if ((parts & DialParts.Face) == 0) return;
        Letter(drawing, c, letter, letterSize, Look.Primary, ppd);
    }

    // A dial's or a drive box's letter, centred on the point by its own outline.
    private static void Letter(DrawingContext drawing, Point c, string letter, double letterSize, string color, double ppd)
    {
        var text = Text(letter, letterSize, color, ppd, strong: true);
        // Filled as its outline rather than drawn as text: WPF puts a glyph run's baseline on whole device pixels and hints the
        // glyph to them, which at a fractional scale left the letter up to a pixel above the ring's centre (0.7 px at 150 %). The
        // outline is rasterised exactly where it lies, as the ring is, so the two share their centre at any scale. Unhinted, it
        // comes out lighter than the text did (about two thirds of its ink at 150 %); a stroke around it gives the weight back
        // evenly on every side, so the centre stays. The text renderer darkens a letter by a fraction of a pixel that grows much
        // more slowly than the letter, so the stroke follows the square root of its size in device pixels (about half a pixel at
        // 150 %, and close to the text's weight up to 300 %); below 8 px it shrinks with the letter, which keeps the
        // counters of a 100 % letter open.
        // The outline, its bounds and its stroke are made once per letter, size, scale and text color (the page and the collapsed
        // row redraw their dials on every reading and every frame of a move).
        var key = (letter, letterSize, ppd, color);
        if (!Letters.TryGetValue(key, out var made))
        {
            var outline = StreamedGeometry.From(text.BuildGeometry(new Point()));
            double pixels = letterSize * ppd;
            var stroke = new Pen(UI.Brush(color), Math.Min(.06 * pixels, .17 * Math.Sqrt(pixels)) / ppd) { LineJoin = PenLineJoin.Round };
            stroke.Freeze();
            if (Letters.Count > 64) Letters.Clear();
            Letters[key] = made = (outline, outline.Bounds, stroke);
        }
        var (glyph, bounds, weight) = made;
        if (bounds.IsEmpty) return;
        drawing.PushTransform(Placed(new Matrix(1, 0, 0, 1, c.X - bounds.X - bounds.Width / 2, c.Y - bounds.Y - bounds.Height / 2)));
        drawing.DrawGeometry(UI.Brush(color), weight, glyph);
        drawing.Pop();
    }

    // A drive letter's box: a rounded square, wider for a longer text ("+3"), open in the middle of its bottom edge like a dial, on the
    // dials' track, its outline traced clockwise from the opening's left end by the share (the space in use or the drive's busy
    // share), with the text inside. Square where a dial is round, so a drive's "C" is not read as the processor's dial. Without a
    // share (null) only the track shows and the text is drawn in the tertiary color.
    public static double DriveBoxWidth(string text, double height, double stroke, double letterSize, double ppd) =>
        Math.Max(height, Math.Ceiling(Text(text, letterSize, PanelTheme.Main.Primary, ppd, strong: true).WidthIncludingTrailingWhitespace + 2 * stroke + 2 * BoxPad * height));
    private const double BoxPad = 2.5 / 16, BoxRound = 5 / 16d;
    public static void DriveBox(DrawingContext drawing, Rect box, double stroke, double letterSize, double? share, string color, string text, double ppd, PanelLook? look = null)
    {
        var Look = look ?? PanelTheme.Main;
        double radius = BoxRound * box.Height, gap = radius;
        var place = Offset(box.X, box.Y);
        var track = BoxOutline(box.Width, box.Height, stroke, radius, gap, 200);
        drawing.PushTransform(place);
        drawing.DrawGeometry(null, Stroke(Look.Hex("ringTrack"), stroke, PenLineJoin.Round), track);
        if (share is { } value && value > .002)
        {
            int step = Math.Clamp((int)Math.Round(Math.Clamp(value, 0, 1) * 200), 1, 200);
            drawing.DrawGeometry(null, Stroke(color, stroke, PenLineJoin.Round), BoxOutline(box.Width, box.Height, stroke, radius, gap, step));
        }
        drawing.Pop();
        Letter(drawing, new Point(box.X + box.Width / 2, box.Y + box.Height / 2), text, letterSize, share is null ? Look.Tertiary : Look.Primary, ppd);
    }

    // The box's outline on the middle of its stroke at origin (0, 0), quantized into 200 steps and cached by size/stroke/step.
    private static Geometry BoxOutline(double width, double height, double stroke, double radius, double gap, int step)
    {
        var key = (width, height, stroke, step);
        if (BoxGeometries.TryGetValue(key, out var cached)) return cached;
        double gx = stroke / 2, gy = stroke / 2, w = width - stroke, h = height - stroke, r = Math.Max(0, radius - stroke / 2);
        double cx = gx + w / 2, b = gy + h;
        double s0 = Math.Max(0, (cx - gap / 2) - (gx + r));
        double arcLen = Math.PI / 2 * r;
        double s2 = Math.Max(0, (b - r) - (gy + r));
        double s4 = Math.Max(0, (gx + w - r) - (gx + r));
        double s6 = s2;
        double s8 = Math.Max(0, (cx + gap / 2) - (gx + w - r));
        double total = s0 + arcLen + s2 + arcLen + s4 + arcLen + s6 + arcLen + s8;
        double left = (step / 200.0) * total;
        var stream = new StreamGeometry();
        using (var ctx = stream.Open())
        {
            ctx.BeginFigure(new Point(cx - gap / 2, b), isFilled: false, isClosed: false);
            bool Line(double len, Point a, Point ptB)
            {
                double t = len > 0 ? Math.Min(1, left / len) : 1;
                if (t > 0) ctx.LineTo(new Point(a.X + (ptB.X - a.X) * t, a.Y + (ptB.Y - a.Y) * t), true, false);
                left -= len;
                return left > 0;
            }
            bool Arc(Point center, double startAngle)
            {
                double t = arcLen > 0 ? Math.Min(1, left / arcLen) : 1;
                if (r > 0 && t > 0)
                {
                    double angle = startAngle + Math.PI / 2 * t;
                    ctx.ArcTo(new Point(center.X + r * Math.Cos(angle), center.Y + r * Math.Sin(angle)), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
                }
                left -= arcLen;
                return left > 0;
            }
            if (Line(s0, new(cx - gap / 2, b), new(gx + r, b))
                && Arc(new(gx + r, b - r), Math.PI / 2)
                && Line(s2, new(gx, b - r), new(gx, gy + r))
                && Arc(new(gx + r, gy + r), Math.PI)
                && Line(s4, new(gx + r, gy), new(gx + w - r, gy))
                && Arc(new(gx + w - r, gy + r), Math.PI * 1.5)
                && Line(s6, new(gx + w, gy + r), new(gx + w, b - r))
                && Arc(new(gx + w - r, b - r), 0))
            {
                Line(s8, new(gx + w - r, b), new(cx + gap / 2, b));
            }
        }
        stream.Freeze();
        if (BoxGeometries.Count > 256) BoxGeometries.Clear();
        return BoxGeometries[key] = stream;
    }

    private static void DialArc(DrawingContext drawing, Point c, double radius, double thickness, double fraction, string color)
    {
        int step = fraction >= 1 ? 360 : Math.Clamp((int)Math.Round(Math.Clamp(fraction, 0, 1) * 360), 1, 360);
        var key = (radius, step);
        if (!ArcGeometries.TryGetValue(key, out var geometry))
        {
            double sweep = DialSweep * (step / 360.0);
            Point at(double angle) => new(radius * Math.Sin(angle), -radius * Math.Cos(angle));
            var stream = new StreamGeometry();
            using (var ctx = stream.Open())
            {
                ctx.BeginFigure(at(DialStart), isFilled: false, isClosed: false);
                ctx.ArcTo(at(DialStart + sweep), new Size(radius, radius), 0, sweep > Math.PI, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: false);
            }
            stream.Freeze();
            if (ArcGeometries.Count > 512) ArcGeometries.Clear();
            ArcGeometries[key] = geometry = stream;
        }
        drawing.PushTransform(Offset(c.X, c.Y));
        drawing.DrawGeometry(null, Stroke(color, thickness, PenLineJoin.Miter), geometry);
        drawing.Pop();
    }

    // A rate's arrow (or the thermometer) in the color, stroked, in a square of the size with its top left corner at the point.
    public static void Arrow(DrawingContext drawing, Point at, double size, double thickness, MonitorGlyph glyph, string color)
    {
        double scale = size / 16;
        drawing.PushTransform(Placed(new Matrix(scale, 0, 0, scale, at.X, at.Y)));
        drawing.DrawGeometry(null, Stroke(color, thickness / scale, PenLineJoin.Round), Glyphs[glyph]);
        drawing.Pop();
    }

    // What the dials and the arrows draw with, kept across redraws: the page and the collapsed row keep their sizes, colors and
    // places from one reading to the next, and each redraw made them again (the letters' outlines and strokes, the tracks, the
    // pens and the transforms that place them). Keys hold everything the drawing depends on; each table is emptied when it
    // grows past a handful of entries, as when a dial moves across the row.
    private static readonly Dictionary<(string Letter, double Size, double Ppd, string Color), (Geometry Glyph, Rect Bounds, Pen Weight)> Letters = [];
    private static readonly Dictionary<(double Radius, int Step), Geometry> ArcGeometries = [];
    private static readonly Dictionary<(double Width, double Height, double Stroke, int Step), Geometry> BoxGeometries = [];
    private static readonly Dictionary<(string Color, double Thickness, PenLineJoin Join), Pen> Pens = [];
    private static readonly Dictionary<(double M11, double M12, double M21, double M22, double Ox, double Oy), Transform> Places = [];
    private static readonly Dictionary<(string Color, byte Alpha), string> Faints = [];
    private static readonly Dictionary<(string Color, int Step), Brush> CellBrushes = [];
    private static readonly Dictionary<int, string> TickColors = [];

    internal static Pen Stroke(string color, double thickness, PenLineJoin join = PenLineJoin.Round)
    {
        var key = (color, thickness, join);
        if (Pens.TryGetValue(key, out var pen)) return pen;
        pen = new Pen(UI.Brush(color), thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = join };
        pen.Freeze();
        if (Pens.Count > 128) Pens.Clear();
        return Pens[key] = pen;
    }

    internal static Pen TickPen(PanelLook look, double thickness)
    {
        int gen = look.Generation;
        if (!TickColors.TryGetValue(gen, out var hex))
        {
            if (TickColors.Count > 16) TickColors.Clear();
            TickColors[gen] = hex = look.Current["textPrimary"].WithAlpha(0xB3).ToString();
        }
        return Stroke(hex, thickness, PenLineJoin.Miter);
    }

    // Shared frozen brush cache for CPU dot matrix cells (used by both ColumnGraph and MonitorStrip).
    internal static Brush CellBrush(string color, int step)
    {
        var key = (color, step);
        if (!CellBrushes.TryGetValue(key, out var brush))
        {
            var c = (Color)ColorConverter.ConvertFromString(color);
            c.A = (byte)Math.Round(c.A * CoreMatrix.Alpha(step) / 255d);
            var made = new SolidColorBrush(c); made.Freeze();
            if (CellBrushes.Count > 128) CellBrushes.Clear();
            CellBrushes[key] = brush = made;
        }
        return brush;
    }

    internal static Transform Offset(double x, double y) => Placed(new Matrix(1, 0, 0, 1, x, y));

    internal static Transform Placed(Matrix place)
    {
        var key = (place.M11, place.M12, place.M21, place.M22, place.OffsetX, place.OffsetY);
        if (Places.TryGetValue(key, out var known)) return known;
        var transform = new MatrixTransform(place); transform.Freeze();
        // Room for the row's figures and a page's as well, each at its own place.
        if (Places.Count > 512) Places.Clear();
        return Places[key] = transform;
    }

    // A color made fainter, for the second segment of a bar and the fill under a sparkline.
    public static string Faint(string color, double alpha)
    {
        byte a = (byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255);
        var key = (color, a);
        if (Faints.TryGetValue(key, out var known)) return known;
        var parsed = ThemeColor.Parse(color);
        if (Faints.Count > 128) Faints.Clear();
        return Faints[key] = parsed.WithAlpha(a).ToString();
    }

    public static double PixelsPerDip(Visual visual) => UI.PixelsPerDip(visual);

    // A cached drawing, drawn at its origin, placed at a point.
    public static void Place(DrawingContext drawing, Point at, Drawing cached)
    {
        drawing.PushTransform(Offset(at.X, at.Y));
        drawing.DrawDrawing(cached);
        drawing.Pop();
    }

    // The last minute of readings as a smooth line over a faint fill, newest at the right edge of the area, each reading's place
    // fixed (SystemSampler.HistoryLength places across the area) so the line moves along as readings come. top is the reading
    // that reaches the top of the area. Colors come from the monitor's palette, so the line suits every theme.
    public static void Sparkline(DrawingContext drawing, Rect area, IReadOnlyList<double> history, double top, string color, double fill, double stroke = 1.4)
    {
        int count = history.Count;
        if (count < 3 || area.Width < 8 || area.Height < 4 || !(top > 0)) return;
        double step = area.Width / (Native.SystemSampler.HistoryLength - 1);
        Span<Point> points = count <= 128 ? stackalloc Point[count] : new Point[count];
        for (int i = 0; i < count; i++)
            points[i] = new Point(area.Right - (count - 1 - i) * step, area.Bottom - 1 - Math.Clamp(history[i] / top, 0, 1) * (area.Height - 2));
        var line = new StreamGeometry();
        var under = new StreamGeometry();
        using (var context = line.Open()) Curve(context, points, false, area.Bottom);
        using (var context = under.Open()) Curve(context, points, true, area.Bottom);
        line.Freeze(); under.Freeze();
        if (fill > 0) drawing.DrawGeometry(UI.Brush(Faint(color, fill)), null, under);
        drawing.DrawGeometry(null, Stroke(color, stroke, PenLineJoin.Round), line);
    }

    // Catmull-Rom through the points, as cubic Béziers; closed down to the bottom for the fill.
    private static void Curve(StreamGeometryContext context, ReadOnlySpan<Point> p, bool closed, double bottom)
    {
        context.BeginFigure(closed ? new Point(p[0].X, bottom) : p[0], closed, closed);
        if (closed) context.LineTo(p[0], false, false);
        for (int i = 0; i < p.Length - 1; i++)
        {
            Point a = p[Math.Max(0, i - 1)], b = p[i], c = p[i + 1], d = p[Math.Min(p.Length - 1, i + 2)];
            var c1 = new Point(b.X + (c.X - a.X) / 6, b.Y + (c.Y - a.Y) / 6);
            var c2 = new Point(c.X - (d.X - b.X) / 6, c.Y - (d.Y - b.Y) / 6);
            // A curve may not overshoot the bottom of its area.
            c1.Y = Math.Min(c1.Y, bottom); c2.Y = Math.Min(c2.Y, bottom);
            context.BezierTo(c1, c2, c, true, true);
        }
        if (closed) context.LineTo(new Point(p[^1].X, bottom), false, false);
    }
}

// A drawing kept until what it shows changes. Text is the costly part of a redraw (each DrawText lays its glyphs out again), and
// during a move only the bars and arcs change: the text is drawn once per reading into a frozen drawing, which every frame
// then places as a whole. The key is a value tuple of what the drawing shows, compared without allocating.
internal sealed class DrawingCache<TKey> where TKey : struct, IEquatable<TKey>
{
    private TKey _key;
    private DrawingGroup? _drawing;
    // The text in it was laid out in the font of its day: another font draws it again.
    private int _font = -1;

    public Drawing Get(TKey key, Action<DrawingContext> draw)
    {
        if (_drawing is not null && key.Equals(_key) && _font == Fonts.Version) return _drawing;
        _font = Fonts.Version;
        var group = new DrawingGroup();
        using (var context = group.Open()) draw(context);
        group.Freeze();
        _drawing = group; _key = key;
        return group;
    }
}

// Redraws the elements whose values are easing, while any is, with the display. Otherwise it is unhooked and the panel costs
// nothing between readings.
internal static class Motion
{
    private static readonly List<UIElement> Moving = [];
    private static bool _hooked;
    // Whether hover and press feedback eases; off with the app's animations. Readings say so with each update (motion).
    public static bool Enabled { get; set; } = true;
    private static TimeSpan _last;
    private static double _period = 1000 / 60.0;
    private static int _every = 1;
    private static bool _pacingCached;
    private static readonly Dictionary<UIElement, Func<double, bool>> Steps = [];

    static Motion() => Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => _pacingCached = false;

    // step(now) redraws the element and returns whether it still moves.
    public static void Start(UIElement element, Func<double, bool> step)
    {
        Steps[element] = step;
        if (!Moving.Contains(element)) Moving.Add(element);
        if (_hooked) return;
        _hooked = true; _last = TimeSpan.Zero;
        if (!_pacingCached) { (_period, _every) = Pacing(); _pacingCached = true; }
        CompositionTarget.Rendering += Tick;
    }

    // The frames a second the motion draws at: the display's, or half of it above 180 Hz (Tick). WPF's own animations that play
    // in place of a step (Timeline.DesiredFrameRate, IslandNotice's rebound) keep the same pace.
    public static int FrameRate
    {
        get
        {
            if (!_pacingCached) { (_period, _every) = Pacing(); _pacingCached = true; }
            return Math.Max(1, (int)Math.Round(1000 / (_period * _every)));
        }
    }

    // The display's refresh period in milliseconds, from the desktop compositor, and how many of its frames make one of ours.
    // DWM_TIMING_INFO is packed to the byte and 292 bytes long; only its refresh rate is read (a ratio, after the size).
    [StructLayout(LayoutKind.Explicit, Size = 292)]
    private struct DwmTimingInfo
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(4)] public uint RateNumerator;
        [FieldOffset(8)] public uint RateDenominator;
    }
    private static (double Period, int Every) Pacing()
    {
        double hertz = 0;
        var info = new DwmTimingInfo { Size = 292 };
        if (DwmGetCompositionTimingInfo(IntPtr.Zero, ref info) == 0 && info.RateDenominator > 0)
            hertz = info.RateNumerator / (double)info.RateDenominator;
        if (!(hertz >= 24 && hertz <= 500)) hertz = 60;
        return (1000 / hertz, hertz > 180 ? 2 : 1);
    }
    [DllImport("dwmapi")] private static extern int DwmGetCompositionTimingInfo(IntPtr window, ref DwmTimingInfo info);

    private static bool _ticking;
    private static void Tick(object? sender, EventArgs e)
    {
        // A step can resize a layered window, which raises Rendering synchronously. A nested tick
        // would remove entries still indexed by the outer loop, including newly started animations.
        if (_ticking) return;
        _ticking = true;
        try { Advance(e); }
        finally { _ticking = false; }
    }

    private static void Advance(EventArgs e)
    {
        // Every display frame, or every other one above 180 Hz. Drawing only every other frame at 144 Hz looked lighter, but a WPF
        // frame with nothing to draw lets the render loop fall out of step, and the next frame then came a refresh late: three
        // steps in ten were uneven, against one in sixteen when every frame draws. What a frame draws is kept small instead
        // (DrawingCache), so following the display costs little. The rhythm counts from the display's own refresh period.
        if (e is RenderingEventArgs args)
        {
            var time = args.RenderingTime;
            if (_last != TimeSpan.Zero && (time - _last).TotalMilliseconds < _every * _period - _period / 2) return;
            _last = time;
        }
        double now = Eased.Now;
        for (int i = Moving.Count - 1; i >= 0; i--)
        {
            var element = Moving[i];
            if (!Steps.TryGetValue(element, out var step)) { Moving.RemoveAt(i); continue; }
            if (!element.IsVisible) { step(now + 1000); Moving.RemoveAt(i); Steps.Remove(element); continue; }
            if (!step(now)) { Moving.RemoveAt(i); Steps.Remove(element); }
        }
        if (Moving.Count > 0) return;
        _hooked = false; CompositionTarget.Rendering -= Tick;
    }
}
