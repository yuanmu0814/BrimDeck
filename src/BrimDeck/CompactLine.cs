using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrimDeck.Core;

namespace BrimDeck;

// The one line every part of the collapsed row stands on. The parts are built apart (the system readings and the devices draw
// themselves, the notices and the file count are laid out from elements, the title is a marquee, the clock is filled outlines),
// and each used to find the middle of the row and the place of its text by itself: a figure drawn at the row's half plus .36 of
// its size, rounded to a whole DIP; a count centred by its line box, which holds the font's ascent and descent and so stood a
// pixel below the figures; an open dial centred by its outline, its letter a pixel and a half below the figure beside it. Each
// was right or wrong by its own amount at each display scale and each height of the row.
//
// Here the row has one midline, on a whole device pixel below the row's top (Middle), and its text one baseline for each size, on
// a whole device pixel too (Baseline): the one that puts the middle of the font's digits on the midline, taken from the font's own
// outlines, so it holds for a font the user chose. A mark is centred on the midline (rings, dials, icons); text of any kind,
// digits, Latin or Chinese, in any weight, shares the baseline of its size.
//
// A part keeps its own height. Inside it the midline is Middle of that height, and the row puts the part where the two midlines
// meet (Top), which is a whole device pixel: so a part standing alone (a line of the column on a side edge) is laid out the same.
internal static class CompactLine
{
    private static double Scale(double dpi) => double.IsFinite(dpi) && dpi > 0 ? dpi : 1;
    public static double Snap(double value, double dpi) => double.IsFinite(value) ? Math.Round(value * Scale(dpi), MidpointRounding.AwayFromZero) / Scale(dpi) : 0;

    // The midline of a box this tall, below its top: half its height, on a whole device pixel.
    public static double Middle(double height, double dpi) => Snap(Math.Max(0, double.IsFinite(height) ? height : 0) / 2, dpi);

    // Where a part this tall starts below the row's top, so that its midline is the row's.
    public static double Top(double row, double height, double dpi) => Middle(row, dpi) - Middle(height, dpi);


    // The baseline of text of this size in a box this tall, below the box's top.
    public static double Baseline(double height, double size, double dpi) => Above(Middle(height, dpi), size, dpi);

    // The baseline that puts the digits' middle on a line (middle, below the same top), on a whole device pixel.
    public static double Above(double middle, double size, double dpi) => Snap(middle + Rise * size, dpi);

    // How tall the font's digits are, for each DIP of its size.
    public static double DigitHeight => 2 * Rise;

    // How far the middle of the panel font's digits lies above the baseline, for each DIP of its size: from the outlines of all
    // ten, so lining digits give half their height and old-style ones the middle of the band they fill. The regular weight
    // speaks for all weights (a font's digits keep their height across its weights), which keeps one baseline for one size.
    private static double Rise
    {
        get
        {
            if (_riseFont == Fonts.Version) return _rise;
            const double size = 100;
            var text = new FormattedText("0123456789", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Fonts.Face(UiFontRole.Panel), size, Brushes.Black, 1);
            var ink = text.BuildGeometry(new Point()).Bounds;
            // A font that draws no digits: about what Segoe UI's give.
            _rise = ink.IsEmpty || ink.Height <= 0 ? .35 : Math.Clamp((text.Baseline - (ink.Top + ink.Bottom) / 2) / size, .2, .5);
            _riseFont = Fonts.Version;
            return _rise;
        }
    }
    private static double _rise;
    private static int _riseFont = -1;

    // Puts a text block's baseline at the given height below the top of the panel it lies in (a Grid or a Canvas, which leave it
    // at its top): by its top margin, off the layout's rounding, which would move the block and its baseline with it by up to
    // half a pixel. The block's own baseline holds whatever it shows later (a running time), as long as its font stays.
    public static void Place(TextBlock text, double baseline)
    {
        text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double own = OwnBaseline(text);
        text.VerticalAlignment = VerticalAlignment.Top; text.UseLayoutRounding = false;
        var margin = text.Margin;
        text.Margin = new Thickness(margin.Left, baseline - own, margin.Right, 0);
    }

    private static double OwnBaseline(TextBlock text) => double.IsFinite(text.BaselineOffset) ? text.BaselineOffset : text.FontFamily.Baseline * text.FontSize;

    // Puts a text block so that the middle of its ink, as the screen draws it, lies on a line (middle, below the top of the panel
    // it lies in), its baseline on a whole device pixel. For a line that stands alone in a box (a notice on the island, a button's
    // label), not for the collapsed row, whose parts share one baseline for each size (Above).
    //
    // The outlines do not say where the ink is drawn: the screen draws glyphs fitted to its pixels, and Microsoft YaHei's fitting
    // moves Chinese characters by a different amount at each pixel size. At 12.5 DIPs on a display at 100 percent its characters
    // reach from 1 pixel below the baseline to 11 above, where their outlines reach from 1.7 below to 10.4 above: centred by the
    // outlines (the digits' middle, Above), Chinese stood a pixel high at 100 percent and level at 150.
    public static void Centre(TextBlock text, double middle, double dpi) => Place(text, Snap(middle + DrawnRise(text, dpi), dpi));

    // How far the middle of a text block's ink lies above its baseline as drawn at this scale, in DIPs: measured on a sample in
    // each of its runs' fonts, sizes and weights, Chinese characters where the run holds any and digits otherwise. A sample and not
    // the text itself, so that words that reach below the baseline (Typing) or hold only short letters stand as the others do.
    public static double DrawnRise(TextBlock text, double dpi)
    {
        dpi = Scale(dpi);
        var runs = text.Inlines.OfType<Run>().Where(run => !string.IsNullOrWhiteSpace(run.Text))
            .Select(run => (run.FontFamily, run.FontSize, run.FontWeight, Wide: Wide(run.Text))).ToList();
        if (runs.Count == 0) runs.Add((text.FontFamily, text.FontSize, text.FontWeight, Wide(text.Text ?? "")));
        string key = string.Join("|", runs.Select(run => $"{run.FontFamily.Source}/{run.FontSize:R}/{run.FontWeight}/{run.Wide}"))
            + $"|{text.FontFamily.Source}/{text.FontSize:R}/{text.FontWeight}|{dpi:R}|{Fonts.Version}";
        lock (Drawn)
            if (Drawn.TryGetValue(key, out double known)) return known;
        var sample = new TextBlock { FontFamily = text.FontFamily, FontSize = text.FontSize, FontWeight = text.FontWeight, Foreground = Brushes.Black, TextWrapping = TextWrapping.NoWrap };
        foreach (var run in runs)
            sample.Inlines.Add(new Run(run.Wide ? "国中永" : "0123456789") { FontFamily = run.FontFamily, FontSize = run.FontSize, FontWeight = run.FontWeight });
        double tallest = runs.Max(run => run.FontSize), baseline = Math.Round(2 * tallest * dpi) / dpi, height = 3 * tallest;
        sample.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        sample.VerticalAlignment = VerticalAlignment.Top; sample.UseLayoutRounding = false;
        sample.Margin = new Thickness(0, baseline - OwnBaseline(sample), 0, 0);
        var host = new Canvas { Width = Math.Ceiling(sample.DesiredSize.Width) + 2, Height = height };
        host.Children.Add(sample);
        host.Measure(new Size(host.Width, height)); host.Arrange(new Rect(0, 0, host.Width, height));
        int w = Math.Max(1, (int)Math.Ceiling(host.Width * dpi)), h = Math.Max(1, (int)Math.Ceiling(height * dpi));
        var picture = new RenderTargetBitmap(w, h, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
        picture.Render(host);
        var pixels = new byte[w * h * 4];
        picture.CopyPixels(pixels, w * 4, 0);
        // Each row's most opaque pixel: a stroke that covers part of a row shows by how much, so the edges come to a fraction.
        var (first, last, firstAlpha, lastAlpha) = CompactText.AlphaSpan(pixels, w, h, 0);
        double rise = first < 0 ? Rise * text.FontSize : baseline - (first + 1 - firstAlpha + last + lastAlpha) / 2 / dpi;
        lock (Drawn)
        {
            if (Drawn.Count > 64) Drawn.Clear();
            Drawn[key] = rise;
        }
        return rise;
    }
    private static readonly Dictionary<string, double> Drawn = [];

    // Whether a text holds Chinese, Japanese or Korean characters, which stand taller than digits and are fitted apart.
    private static bool Wide(string text) => CompactText.Wide(text);
}

// A mark of a part of the collapsed row (an icon) whose box is centred on the part's midline (CompactLine.Middle of the part's
// height, a whole device pixel), whatever its own height: centred in the part's height instead, a 15 DIP icon in a 14 DIP part
// stood half a device pixel above the row's midline at 150 %.
internal sealed class CompactMark : System.Windows.Controls.Decorator
{
    public CompactMark(UIElement child) { Child = child; UseLayoutRounding = false; }

    protected override Size MeasureOverride(Size available)
    {
        if (Child is null) return default;
        Child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return new(Child.DesiredSize.Width, double.IsFinite(Height) ? Height : Child.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        if (Child is null) return size;
        var own = Child.DesiredSize;
        double middle = CompactLine.Middle(size.Height, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        Child.Arrange(new Rect(0, middle - own.Height / 2, own.Width, own.Height));
        return size;
    }
}
