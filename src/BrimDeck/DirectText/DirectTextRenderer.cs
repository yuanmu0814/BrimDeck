using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vortice.DirectWrite;
using DWeight = Vortice.DirectWrite.FontWeight;

namespace BrimDeck;

internal readonly record struct TextStyle(string Chain, float Size, int Weight, bool Italic = false, bool Tabular = false);
internal readonly record struct TextTail(int Start, TextStyle Style);
internal readonly record struct LayoutRequest(string Text, TextStyle Style, float Width = 65536,
    bool Wrap = false, bool Trim = false, TextTail? Tail = null, bool Center = false);

// The origin's device-pixel phase and both scale factors. Translation by whole pixels can reuse the same bitmap.
internal readonly record struct PixelGrid(double X, double Y, double PhaseX, double PhaseY)
{
    public static PixelGrid Of(Visual visual, double dpi, PixelGrid? retained = null)
    {
        Visual root = visual;
        bool animating = false;
        bool translated = true;
        Vector location = default;
        while (VisualTreeHelper.GetParent(root) is Visual parent)
        {
            // The opener popup translates its entire content during entry. Its HWND is
            // pixel aligned. Rasterize in the content's resting coordinate system.
            if (root is FrameworkElement { Parent: System.Windows.Controls.Primitives.Popup,
                LayoutTransform.Value.IsIdentity: true, RenderTransform: TranslateTransform { HasAnimatedProperties: true } }) break;
            var placement = VisualTreeHelper.GetTransform(root);
            if (placement is { HasAnimatedProperties: true })
            {
                if (retained is { X: > 0 } previous) return previous;
                animating = true;
            }
            if (translated) translated = AddOffset(root, placement, ref location);
            root = parent;
        }
        return FromRoot(visual, root, VisualTreeHelper.GetDpi(root), dpi, translated, location, animating);
    }

    // A translation (including the identity) and a layout offset add directly in the parent's
    // coordinates. Keep WPF's full transform for scaling, rotation and effects.
    internal static bool AddOffset(Visual visual, Transform? transform, ref Vector location)
    {
        if (VisualTreeHelper.GetEffect(visual) != null) return false;
        if (transform != null)
        {
            var m = transform.Value;
            if (m.M11 != 1 || m.M22 != 1 || m.M12 != 0 || m.M21 != 0) return false;
            location += new Vector(m.OffsetX, m.OffsetY);
        }
        location += VisualTreeHelper.GetOffset(visual);
        return true;
    }

    internal static PixelGrid FromRoot(Visual visual, Visual root, DpiScale rootDpi, double dpi,
        bool translated, Vector location, bool animating = false)
    {
        // Newly realized template children of a detached DPI root can still report 96 DPI.
        // The composition target's device scale is the scale of the root, including in
        // RenderTargetBitmap. A standalone measurement visual can supply its own DPI.
        if (rootDpi.DpiScaleX == 1 && rootDpi.DpiScaleY == 1 && dpi != 1 && PresentationSource.FromVisual(root) == null)
            rootDpi = new DpiScale(dpi, dpi);
        if (animating) return new PixelGrid(rootDpi.DpiScaleX, rootDpi.DpiScaleY, 0, 0);
        // Most labels only have layout offsets up to the root. Their phase is
        // already known without allocating a general transform or walking back up.
        if (translated) return new(rootDpi.DpiScaleX, rootDpi.DpiScaleY,
            Phase(location.X * rootDpi.DpiScaleX), Phase(location.Y * rootDpi.DpiScaleY));
        var matrix = new Matrix(rootDpi.DpiScaleX, 0, 0, rootDpi.DpiScaleY, 0, 0);
        var transform = visual.TransformToAncestor(root);
        Point Device(double x, double y) => matrix.Transform(transform.Transform(new Point(x, y)));
        var origin = Device(0, 0);
        double sx = Device(1, 0).X - origin.X, sy = Device(0, 1).Y - origin.Y;
        return new(sx > 0 ? Math.Round(sx, 8) : dpi, sy > 0 ? Math.Round(sy, 8) : dpi, Phase(origin.X), Phase(origin.Y));
    }

    internal static double Phase(double x) => Math.Round(x - Math.Floor(x), 6) % 1;
    // A text's start across, on the quarter of a device pixel its first glyph is drawn at (BrowserRaster.Runs, as Skia places
    // glyphs). A text that moves by layout lands somewhere new on every frame; on the quarter it keeps one of four bitmaps
    // instead of making a new one each frame (2026-12-08: a notice or a lyric resizing the collapsed row redrew all its text
    // on every frame of the motion). Down the baseline is rounded to a whole pixel by where it lies, so that stays exact.
    internal static double Quarter(double x) => Math.Floor(x * 4 + .5) / 4;
}

internal sealed class DirectLayout(IDWriteTextLayout native) : IDisposable
{
    public readonly IDWriteTextLayout Native = native;
    public readonly TextMetrics Metrics = native.Metrics;
    public readonly float Baseline = native.LineMetrics[0].Baseline;
    public readonly OverhangMetrics Overhang = native.OverhangMetrics;
    public void Dispose() => Native.Dispose();
}

internal sealed class DirectTextRenderer
{
    // The app and the off-screen render checks both create WPF visuals on an STA dispatcher.
    private static readonly Lazy<DirectTextRenderer> Shared = new(() => new DirectTextRenderer());
    public static DirectTextRenderer Current
    {
        get
        {
            Application.Current?.Dispatcher.VerifyAccess();
            return Shared.Value;
        }
    }

    private readonly IDWriteFactory3 _write = Factory();
    private readonly IDWriteTypography _tabular;
    private readonly Dictionary<TextStyle, IDWriteTextFormat1> _formats = [];
    private readonly Dictionary<LayoutRequest, DirectLayout> _layouts = [];
    private readonly Queue<LayoutRequest> _layoutOrder = [];
    private readonly Dictionary<string, IDWriteFontFallback> _fallbacks = [];
    private int _version = -1;
    private string _locale = "";

    private DirectTextRenderer()
    {
        _tabular = _write.CreateTypography();
        _tabular.AddFontFeature(new FontFeature { NameTag = FontFeatureTag.TabularFigures, Parameter = 1 });
    }

    private static IDWriteFactory3 Factory()
    {
        using var factory = DWrite.DWriteCreateFactory<IDWriteFactory3>();
        return (IDWriteFactory3?)factory.QueryInterfaceOrNull<IDWriteFactory8>()
            ?? (IDWriteFactory3?)factory.QueryInterfaceOrNull<IDWriteFactory7>()
            ?? (IDWriteFactory3?)factory.QueryInterfaceOrNull<IDWriteFactory6>()
            ?? factory.QueryInterface<IDWriteFactory5>();
    }

    private unsafe IDWriteFontFallback Fallback(string chain)
    {
        if (_fallbacks.TryGetValue(chain, out var fallback)) return fallback;
        var families = chain.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        using var builder = _write.CreateFontFallbackBuilder();
        // One mapping with an ordered family array. The builder copies the UTF-16 names before returning.
        if (families.Length > 1)
        {
            var names = new nint[families.Length - 1];
            try
            {
                for (int i = 0; i < names.Length; i++) names[i] = Marshal.StringToCoTaskMemUni(families[i + 1]);
                fixed (nint* pointers = names)
                    builder.AddMapping([new UnicodeRange { Last = 0x10FFFF }], 1, (nint)pointers, (uint)names.Length, null, null, null, 1);
            }
            finally { foreach (var name in names) Marshal.FreeCoTaskMem(name); }
        }
        using var system = _write.SystemFontFallback;
        builder.AddMappings(system);
        return _fallbacks[chain] = builder.CreateFontFallback();
    }

    private IDWriteTextFormat1 Format(TextStyle style)
    {
        if (_formats.TryGetValue(style, out var format)) return format;
        using var basic = _write.CreateTextFormat(style.Chain.Split(',')[0].Trim(), null, (DWeight)style.Weight,
            style.Italic ? Vortice.DirectWrite.FontStyle.Italic : Vortice.DirectWrite.FontStyle.Normal,
            Vortice.DirectWrite.FontStretch.Normal, style.Size, _locale);
        format = basic.QueryInterface<IDWriteTextFormat1>();
        format.FontFallback = Fallback(style.Chain);
        return _formats[style] = format;
    }

    private static void Clear<TKey, TValue>(Dictionary<TKey, TValue> entries) where TKey : notnull where TValue : IDisposable
    {
        foreach (var value in entries.Values) value.Dispose();
        entries.Clear();
    }

    internal static void ClearCaches()
    {
        BrowserRaster.ClearFaces();
        BrowserRaster.ClearModes();
        BrowserRaster.ReleaseScratchTarget();
        if (!Shared.IsValueCreated) return;
        var renderer = Shared.Value;
        Clear(renderer._layouts); renderer._layouts.TrimExcess(0);
        renderer._layoutOrder.Clear(); renderer._layoutOrder.TrimExcess();
        Clear(renderer._formats); renderer._formats.TrimExcess(0);
        Clear(renderer._fallbacks); renderer._fallbacks.TrimExcess(0);
        renderer._rasters.Clear(); renderer._rasters.TrimExcess(0);
        renderer._rasterOrder.Clear(); renderer._rasterOrder.TrimExcess();
        renderer._bytes = 0;
    }

    internal static void ReleaseImages()
    {
        BrowserRaster.ClearRunImages();
        BrowserRaster.ReleaseScratchTarget();
        if (!Shared.IsValueCreated) return;
        var renderer = Shared.Value;
        renderer._rasters.Clear(); renderer._rasters.TrimExcess(0);
        renderer._rasterOrder.Clear(); renderer._rasterOrder.TrimExcess();
        renderer._bytes = 0;
        Clear(renderer._layouts); renderer._layouts.TrimExcess(0);
        renderer._layoutOrder.Clear(); renderer._layoutOrder.TrimExcess();
    }

    public DirectLayout Layout(LayoutRequest request)
    {
        if (_version != Fonts.Version || _locale != CultureInfo.CurrentUICulture.Name || _formats.Count >= 192)
        {
            Clear(_layouts); _layoutOrder.Clear(); Clear(_formats); Clear(_fallbacks);
            _version = Fonts.Version; _locale = CultureInfo.CurrentUICulture.Name;
        }
        if (_layouts.TryGetValue(request, out var layout)) return layout;
        while (_layouts.Count >= 256 && _layoutOrder.Count > 0)
        {
            var oldest = _layoutOrder.Dequeue();
            if (_layouts.Remove(oldest, out var evicted)) evicted.Dispose();
        }
#if MEM_BENCH
        MemBench.RecordLayout();
#endif
        var format = Format(request.Style);
        var native = _write.CreateTextLayout(request.Text, format, request.Width, 65536);
        native.WordWrapping = request.Wrap ? WordWrapping.Wrap : WordWrapping.NoWrap;
        if (request.Center) native.TextAlignment = Vortice.DirectWrite.TextAlignment.Center;
        if (request.Trim)
        {
            using var sign = _write.CreateEllipsisTrimmingSign(format);
            native.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, sign);
        }
        if (request.Style.Tabular) native.SetTypography(_tabular, new TextRange(0, (uint)request.Text.Length));
        if (request.Tail is { } tail)
        {
            var range = TailRange(request, tail);
            native.SetFontFamilyName(tail.Style.Chain.Split(',')[0].Trim(), range);
            native.SetFontSize(tail.Style.Size, range);
            native.SetFontWeight((DWeight)tail.Style.Weight, range);
        }
        var created = new DirectLayout(native);
        _layouts[request] = created;
        _layoutOrder.Enqueue(request);
        return created;
    }

#if MEM_BENCH
    internal static object BenchStats()
    {
        if (!Shared.IsValueCreated) return new { created = false };
        var r = Shared.Value;
        return new { layouts = r._layouts.Count, formats = r._formats.Count, rasters = r._rasters.Count, rasterBytes = r._bytes };
    }
#endif

    private static TextRange TailRange(LayoutRequest request, TextTail tail) =>
        new((uint)tail.Start, (uint)(request.Text.Length - tail.Start));

    internal readonly record struct RasterKey(LayoutRequest Request, int Width, int Height, double ScaleX, double ScaleY,
        double OriginX, double OriginY, Color Color, Color TailColor, bool Aliased, int FontVersion, bool Compact, Color? Background = null);

    private readonly Dictionary<RasterKey, BitmapSource> _rasters = [];
    private readonly Queue<RasterKey> _rasterOrder = [];
    private long _bytes;

    public BitmapSource Raster(RasterKey key, DirectLayout layout)
    {
        if (_rasters.TryGetValue(key, out var image)) return image;
        image = BrowserRaster.Render(key, layout, key.Color, key.Background);
        long bytes = (long)key.Width * key.Height * 4;
        const long limit = 512 * 1024;
        if (bytes <= limit)
        {
            while (_bytes + bytes > limit || _rasterOrder.Count >= 256)
            {
                var oldest = _rasterOrder.Dequeue();
                if (_rasters.Remove(oldest)) _bytes -= (long)oldest.Width * oldest.Height * 4;
            }
            _bytes += bytes;
            _rasters.Add(key, image);
            _rasterOrder.Enqueue(key);
        }
        return image;
    }
}

internal readonly record struct TextImage(DirectTextRenderer.RasterKey Key, Rect Destination)
{
    public static TextImage At(DirectLayout layout, LayoutRequest request, PixelGrid grid, double x, double y,
        Color color, bool aliased, Color tail = default, bool compact = false)
    {
        var ink = layout.Overhang;
        double px = PixelGrid.Quarter(x * grid.X + grid.PhaseX), py = y * grid.Y + grid.PhaseY;
        // Ink bounds include fallback glyphs, italic overhang and all wrapped lines. One guard pixel for antialiasing.
        double left = Math.Floor(px - ink.Left * grid.X) - 1, top = Math.Floor(py - ink.Top * grid.Y) - 1;
        int width = Math.Max(1, (int)(Math.Ceiling(px + (layout.Metrics.LayoutWidth + ink.Right) * grid.X) + 1 - left));
        // Bitmap strikes may advance to the next integer pixel. Keep the last glyph inside
        // the image even when the natural layout gave it a fractional advance.
        width += (request.Text.Length + 1) / 2;
        int height = Math.Max(1, (int)(Math.Ceiling(py + (layout.Metrics.LayoutHeight + ink.Bottom) * grid.Y) + 1 - top));
        return new(new(request, width, height, grid.X, grid.Y, Math.Round(px - left, 6), Math.Round(py - top, 6), color,
            tail, aliased, Fonts.Version, compact), new Rect((left - grid.PhaseX) / grid.X, (top - grid.PhaseY) / grid.Y, width / grid.X, height / grid.Y));
    }
}
