using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BrimDeck;

internal static class CompactRaster
{
    internal static LayoutRequest Request(string text, Typeface face, double size) => new(text,
        new TextStyle(face.FontFamily.Source, (float)size, face.Weight.ToOpenTypeWeight(), face.Style != FontStyles.Normal));

    // The retained WPF drawing also references the bitmap. Clear the image and mask on unload
    // so a detached element kept for reuse no longer holds its pixel buffer through its visual.
    private sealed class Slot(DirectTextRenderer.RasterKey key, BitmapSource bitmap)
    {
        internal readonly DirectTextRenderer.RasterKey Key = key;
        internal readonly ImageDrawing Drawing = new() { ImageSource = bitmap };
        private ImageBrush? _mask;
        internal long Bytes => (long)Key.Width * Key.Height * 4;
        internal ImageBrush Mask(Rect bounds)
        {
            _mask ??= new ImageBrush(Drawing.ImageSource) { ViewportUnits = BrushMappingMode.Absolute };
            _mask.Viewport = bounds;
            return _mask;
        }
        internal void Release()
        {
            Drawing.ImageSource = null;
            if (_mask != null) _mask.ImageSource = null;
        }
    }

    private sealed class Images(Visual visual)
    {
        private readonly List<Slot> _pieces = [];
        internal readonly TextPlacement? Placement = visual is FrameworkElement element ? new TextPlacement(element) : null;
        private WeakReference<DrawingContext>? _context;
        private int _next;
        private Color? _background;
        private bool _backgroundReady;
        internal long Bytes => _pieces.Sum(p => p.Bytes);
        internal void Clear() { foreach (var piece in _pieces) piece.Release(); _pieces.Clear(); _context = null; _next = 0; _backgroundReady = false; }
        private void BeginContext(DrawingContext dc)
        {
            if (_context != null && _context.TryGetTarget(out var last) && last == dc) return;
            if (_next < _pieces.Count)
            {
                for (int i = _next; i < _pieces.Count; i++) _pieces[i].Release();
                _pieces.RemoveRange(_next, _pieces.Count - _next);
            }
            (_context ??= new(dc)).SetTarget(dc);
            _next = 0;
            _backgroundReady = false;
        }
        internal Color? Background(DrawingContext dc, Visual owner)
        {
            BeginContext(dc);
            if (!_backgroundReady)
            {
                _background = TextSurface.Behind(owner);
                _backgroundReady = true;
            }
            return _background;
        }
        internal Slot Get(DrawingContext dc, TextImage image, DirectLayout layout)
        {
            BeginContext(dc);
            int slot = _next++;
            if (slot < _pieces.Count && _pieces[slot].Key == image.Key) return _pieces[slot];
            var entry = new Slot(image.Key, DirectTextRenderer.Current.Raster(image.Key, layout));
            if (slot < _pieces.Count) { _pieces[slot].Release(); _pieces[slot] = entry; }
            else _pieces.Add(entry);
            return entry;
        }
    }

    private static readonly ConditionalWeakTable<Visual, Images> Owners = new();
    internal static long BitmapBytes(Visual owner) => Owners.TryGetValue(owner, out var images) ? images.Bytes : 0;
    internal static void Release(Visual owner) { if (Owners.TryGetValue(owner, out var images)) images.Clear(); }
    private static Images For(Visual owner) => Owners.GetValue(owner, visual =>
    {
        var images = new Images(visual);
        if (visual is FrameworkElement element) element.Unloaded += (_, _) => images.Clear();
        return images;
    });

    internal static PixelGrid Grid(Visual owner, double dpi) => For(owner).Placement?.At(dpi) ?? PixelGrid.Of(owner, dpi);

    // Vertical baseline snaps to whole device pixels in BrowserRaster, so the ink middle offset relative to the snapped baseline
    // depends on the sample, scale, aliasing and the quarter of a device pixel the text starts on across (PixelGrid.Quarter): a
    // slanted stroke, as in 天 or 分, covers its first and last rows by more or less as it moves across, and the ink's middle moves
    // with it by a few hundredths of a pixel. Measured on the quarter the text is drawn on, a piece whose ideal baseline lies about
    // half a pixel between two rows takes the upper row while that keeps its ink within the tolerance of its line (Higher).
    private readonly record struct Calibration(LayoutRequest Sample, double Sx, double Sy, double Across, bool Aliased);
    private static readonly Dictionary<Calibration, double> Rises = [];
    private static int _fontVersion = -1;
#if MEM_BENCH
    internal static object BenchStats() => new { rises = Rises.Count };
#endif

    internal static void ClearRises()
    {
        Rises.Clear();
        Rises.TrimExcess(0);
    }

    // Centre by the reference ink in device pixels. Hinting and the system's contrast curve affect its first
    // and last rows. Measure that same native raster directly on the scratch buffer without allocating a BitmapSource.
    internal static double Rise(LayoutRequest request, InkKind kind, PixelGrid grid, double x, double middle, bool aliased)
    {
        if (_fontVersion != Fonts.Version) { ClearRises(); _fontVersion = Fonts.Version; }
        var sample = request with { Text = CompactText.Sample(kind) };
        double yPhase = PixelGrid.Phase(middle * grid.Y + grid.PhaseY);
        double across = PixelGrid.Phase(PixelGrid.Quarter(x * grid.X + grid.PhaseX));
        var key = new Calibration(sample, grid.X, grid.Y, across, aliased);
        if (!Rises.TryGetValue(key, out double inkOffsetFromBaseline))
        {
            var renderer = DirectTextRenderer.Current;
            var layout = renderer.Layout(sample);
            var phase = new PixelGrid(grid.X, grid.Y, 0, 0);
            double top = (layout.Overhang.Top - (layout.Metrics.LayoutHeight + layout.Overhang.Bottom)) / 2;
            var image = TextImage.At(layout, sample, phase, across / grid.X, top, Colors.White, aliased, compact: true);
            double inkMidPx = BrowserRaster.MeasureInkMiddle(image.Key, layout);
            double baseline0 = Math.Round((top + layout.Baseline) * grid.Y);
            double topPx0 = image.Destination.Y * grid.Y;
            inkOffsetFromBaseline = double.IsFinite(inkMidPx) ? inkMidPx - (baseline0 - topPx0) : double.NaN;
            if (Rises.Count >= 256) ClearRises();
            Rises[key] = inkOffsetFromBaseline;
        }
        if (double.IsFinite(inkOffsetFromBaseline))
            return (Higher(yPhase - inkOffsetFromBaseline) - yPhase) / grid.Y;
        var fallback = DirectTextRenderer.Current.Layout(sample);
        return (fallback.Overhang.Top - (fallback.Metrics.LayoutHeight + fallback.Overhang.Bottom)) / 2 + fallback.Baseline;
    }

    // The whole-pixel baseline for an ideal one (in device pixels, down the screen). Ink an odd number of rows tall, as most
    // Chinese at the row's sizes, has its middle between two rows, so on a line on a pixel's edge it lies half a pixel off
    // whichever row it takes. Rounded down there, "工具调用" reached two rows below the digits beside it and one above them, and
    // looked lower than "Claude 5h" next to it. A baseline whose pixel above keeps the ink within the tolerance takes that pixel:
    // the characters then reach one row past the Latin words above and below. A hundredth of a pixel is kept back from the
    // tolerance, as the ink is measured on a sample drawn apart from the row.
    internal static double Higher(double ideal)
    {
        double below = Math.Floor(ideal);
        return ideal - below <= CompactText.Tolerance - .01 ? below : below + 1;
    }

    internal static double Draw(DrawingContext dc, Visual owner, LayoutRequest request, InkKind kind, Brush brush,
        double x, double middle, PixelGrid grid, IReadOnlyList<(int Start, int Length, Brush Brush)>? ranges)
    {
        bool aliased = TextOptions.GetTextRenderingMode(owner) == TextRenderingMode.Aliased
            || (owner is not FrameworkElement && VisualTreeHelper.GetParent(owner) is DependencyObject parent && TextOptions.GetTextRenderingMode(parent) == TextRenderingMode.Aliased);
        double baseline = CompactText.Place(request, kind, grid, x, middle, aliased);
        var layout = DirectTextRenderer.Current.Layout(request);
        var solid = ranges is null ? brush as SolidColorBrush : null;
        var image = TextImage.At(layout, request, grid, x, baseline - layout.Baseline, solid?.Color ?? Colors.White, aliased, compact: true);
        var images = For(owner);
        if (solid != null) image = image with { Key = image.Key with { Background = images.Background(dc, owner) } };
        var slot = images.Get(dc, image, layout);
        if (solid != null)
        {
            dc.PushOpacity(solid.Opacity);
            slot.Drawing.Rect = image.Destination;
            dc.DrawDrawing(slot.Drawing);
            dc.Pop();
        }
        else
        {
            // The karaoke brushes move in the marquee's coordinates. Keep their color and animation in WPF,
            // using only the native glyph coverage as a mask.
            dc.PushOpacityMask(slot.Mask(image.Destination));
            if (ranges is null) dc.DrawRectangle(brush, null, image.Destination);
            else foreach (var (start, length, paint) in ranges)
            {
                layout.Native.HitTestTextPosition((uint)start, false, out var from);
                layout.Native.HitTestTextPosition((uint)(start + length - 1), true, out var to);
                double left = start == 0 ? image.Destination.Left : x + from.X;
                double right = start + length == request.Text.Length ? image.Destination.Right : x + to.X;
                dc.DrawRectangle(paint, null, new Rect(new Point(left, image.Destination.Top), new Point(right, image.Destination.Bottom)));
            }
            dc.Pop();
        }
        return layout.Metrics.WidthIncludingTrailingWhitespace;
    }
}
