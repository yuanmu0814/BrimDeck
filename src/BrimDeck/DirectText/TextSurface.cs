using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace BrimDeck;

// A known radial glow can be composited into LCD glyph edges without painting
// a rectangle behind the text. The visual and the rasterizer share the same
// single tint and alpha stops. Never retain a visual in the glyph cache.
internal sealed class TextGlow : Canvas
{
    private readonly Border _face;
    private readonly Profile _profile;

    internal TextGlow(Rect bounds, Color tint, IReadOnlyList<(double Offset, double Share)> stops)
    {
        IsHitTestVisible = false;
        var colors = stops.Select(stop => new GradientStop(Color.FromArgb(
            (byte)Math.Round(tint.A * stop.Share), tint.R, tint.G, tint.B), stop.Offset)).ToArray();
        var brush = new RadialGradientBrush(new GradientStopCollection(colors));
        brush.Freeze();
        _profile = new Profile(tint, colors.Select(s => (s.Offset, s.Color.A)).ToArray());
        _face = new Border { Width = bounds.Width, Height = bounds.Height, Background = brush, IsHitTestVisible = false };
        SetLeft(_face, bounds.Left);
        SetTop(_face, bounds.Top);
        Children.Add(_face);
    }

    internal sealed record Profile(Color Tint, (double Offset, byte Alpha)[] Stops);

    internal sealed record Map(Profile Glow, Rect Bounds)
    {
        internal Map InPixels(Rect bitmap, PixelGrid grid) => new(Glow,
            new Rect((Bounds.X - bitmap.X) * grid.X, (Bounds.Y - bitmap.Y) * grid.Y,
                Bounds.Width * grid.X, Bounds.Height * grid.Y));

        internal Color At(double x, double y, Color ground)
        {
            double dx = (x - Bounds.Left) * 2 / Bounds.Width - 1;
            double dy = (y - Bounds.Top) * 2 / Bounds.Height - 1;
            double radius = Math.Sqrt(dx * dx + dy * dy);
            var stops = Glow.Stops;
            for (int i = 1; i < stops.Length; i++)
            {
                var (end, to) = stops[i];
                if (radius >= end) continue;
                var (start, from) = stops[i - 1];
                double alpha = (from + (to - from) * (radius - start) / (end - start)) / 255;
                byte Mix(byte front, byte back) => (byte)Math.Round(back + (front - back) * alpha);
                var tint = Glow.Tint;
                return Color.FromRgb(Mix(tint.R, ground.R), Mix(tint.G, ground.G), Mix(tint.B, ground.B));
            }
            return ground;
        }
    }

    internal Map? ForLabel(Rect bounds, Matrix placement)
    {
        if (Children.Count != 1 || Children[0] != _face || Background != null || Opacity != 1 ||
            OpacityMask != null || Effect != null || Clip != null || ClipToBounds || !RenderTransform.Value.IsIdentity ||
            placement.M11 != 1 || placement.M22 != 1 || placement.M12 != 0 || placement.M21 != 0) return null;
        bounds.Offset(-placement.OffsetX, -placement.OffsetY);
        return new Map(_profile, bounds);
    }
}

internal static class TextSurface
{
    // Lets a detached overlay host (such as the rebound notice's content slot over its self-drawn backdrop) declare the plain
    // opaque surface color drawn directly beneath it without wrapping the slot in a layout-invalidating Border.
    internal static readonly DependencyProperty DeclaredGroundProperty = DependencyProperty.RegisterAttached(
        "DeclaredGround", typeof(Color?), typeof(TextSurface), new PropertyMetadata(null));
    internal static void SetDeclaredGround(DependencyObject target, Color? color) => target.SetValue(DeclaredGroundProperty, color);

    private static void AppendPlacement(ref Matrix matrix, Visual child)
    {
        if (VisualTreeHelper.GetTransform(child) is { } transform) matrix.Append(transform.Value);
        var offset = VisualTreeHelper.GetOffset(child);
        matrix.Translate(offset.X, offset.Y);
    }

    private static Rect Bounds(Visual child, Dictionary<Visual, Rect>? cache)
    {
        if (cache != null && cache.TryGetValue(child, out var bounds)) return bounds;
        bounds = child is BrowserLabel { TextBounds: { } text } ? text : VisualTreeHelper.GetDescendantBounds(child);
        if (cache != null) cache[child] = bounds;
        return bounds;
    }

    // Rect.IntersectsWith includes two rows that merely share an edge.
    private static bool Overlaps(Rect a, Rect b) =>
        a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;

    // A page's combined bounds can reach the toolbar even where there is no artwork:
    // the glow on the left extends upwards, while the list on the right starts below it.
    // Check those two levels separately, retaining the conservative answer for any
    // actual overlap, effect or painted container.
    private static bool GridClear(Visual visual, Rect area, int depth, Dictionary<Visual, Rect>? cache)
    {
        if (depth == 0 || visual is not Grid { Background: null, Effect: null, ShowGridLines: false } ||
            visual.GetType() != typeof(Grid) || !VisualTreeHelper.GetContentBounds(visual).IsEmpty) return false;
        var placement = Matrix.Identity;
        AppendPlacement(ref placement, visual);
        if (!placement.HasInverse) return false;
        placement.Invert();
        area.Transform(placement);
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
        {
            var child = (Visual)VisualTreeHelper.GetChild(visual, i);
            if (child is UIElement { Visibility: not Visibility.Visible } or UIElement { Opacity: 0 }) continue;
            if (child is UIElement { Effect: not null }) return false;
            var bounds = Bounds(child, cache);
            if (bounds.IsEmpty) continue;
            var matrix = Matrix.Identity;
            AppendPlacement(ref matrix, child);
            bounds.Transform(matrix);
            if (Overlaps(area, bounds) && !GridClear(child, area, depth - 1, cache)) return false;
        }
        return true;
    }

    // A list's edge fade is fully opaque between consecutive opaque stops.
    // Unknown masks, transformed brushes and lines crossing a ramp stay grayscale.
    internal static bool Masked(Visual owner, UIElement host)
    {
        if (host.OpacityMask == null) return false;
        if (host is not ScrollViewer || owner is not FrameworkElement label ||
            host.OpacityMask is not LinearGradientBrush
            {
                Opacity: 1, MappingMode: BrushMappingMode.RelativeToBoundingBox, SpreadMethod: GradientSpreadMethod.Pad,
                HasAnimatedProperties: false, Transform.Value.IsIdentity: true, RelativeTransform.Value.IsIdentity: true,
                StartPoint: { X: 0, Y: 0 }
            } fade || fade.EndPoint is not ({ X: 0, Y: 1 } or { X: 1, Y: 0 })) return true;

        bool horizontal = fade.EndPoint.X == 1;
        double length = horizontal ? host.RenderSize.Width : host.RenderSize.Height;
        double start = 0, end = 0, previous = 0;
        bool opaque = false, finished = false;
        foreach (var stop in fade.GradientStops)
        {
            if (stop.HasAnimatedProperties || !double.IsFinite(stop.Offset) || stop.Offset < previous || stop.Offset > 1) return true;
            previous = stop.Offset;
            if (stop.Color.A != 255) { finished |= opaque; continue; }
            if (finished) return true;
            if (!opaque) start = stop.Offset;
            opaque = true;
            end = stop.Offset;
        }
        if (end <= start || length <= 0) return true;
        var placement = Matrix.Identity;
        for (Visual? node = owner; node != host; node = VisualTreeHelper.GetParent(node) as Visual)
        {
            if (node == null) return true;
            AppendPlacement(ref placement, node);
        }
        var area = Rect.Transform(new Rect(label.RenderSize), placement);
        return horizontal ? area.Left < start * length || area.Right > end * length
                          : area.Top < start * length || area.Bottom > end * length;
    }

    // A previous sibling can paint behind this line (album art, a moving capsule, a chart).
    // Only use LCD coverage when the visual path proves there is a plain opaque fill beneath it.
    internal static Color? Behind(Visual owner, Dictionary<Visual, Rect>? siblingBounds = null)
        => Resolve(owner, siblingBounds, false, out _);

    internal static Color? ForLabel(BrowserLabel label, Dictionary<Visual, Rect>? siblingBounds, out TextGlow.Map? glow)
    {
        var ground = Resolve(label, siblingBounds, true, out glow);
        if (ground == null) glow = null;
        return ground;
    }

    private static Color? Resolve(Visual owner, Dictionary<Visual, Rect>? siblingBounds, bool allowGlow, out TextGlow.Map? glow)
    {
        glow = null;
        if (TextOptions.GetTextRenderingMode(owner) == TextRenderingMode.Grayscale) return null;
        if (Window.GetWindow(owner) is { } windowOwner &&
            (windowOwner.Opacity < 1 || windowOwner.OpacityMask != null || windowOwner.Effect != null)) return null;
        Color? ground = null;
        Visual? baseLayer = null;
        List<Color>? layers = null;
        for (Visual? node = owner; node != null; node = VisualTreeHelper.GetParent(node) as Visual)
        {
            if (node is UIElement surface && (surface.Opacity < 1 || surface.Effect != null || Masked(owner, surface))) return null;
            if (node is IslandBorder island && (island.Opacity < 1 || island.MaterialOpacity > 0 &&
                (island.Gradient != null || island.Decor != null || island.Pattern != null))) return null;
            if (ground.HasValue) continue;
            if (node is DependencyObject dObj && dObj.GetValue(DeclaredGroundProperty) is Color declared && declared.A == 255)
            {
                ground = declared; baseLayer = node; continue;
            }
            Brush? background = node switch { Border border => border.Background, Panel panel => panel.Background, TextBlock block => block.Background, Window window => window.Background, _ => null };
            if (background == null || background.Opacity == 0 || background is SolidColorBrush { Color.A: 0 }) continue;
            // The island keeps its brush so it can animate between the indicator and
            // panel. Its ordinary opaque resting color is just as definite as a frozen fill.
            if (background is not SolidColorBrush solid || !solid.IsFrozen &&
                (node is not IslandBorder || solid.HasAnimatedProperties)) return null;
            var color = solid.Color;
            color.A = (byte)Math.Round(color.A * solid.Opacity);
            if (color.A < 255) (layers ??= []).Add(color);
            else { ground = color; baseLayer = node; }
        }
        if (ground is not { } result) return null;
        // Only inspect sibling artwork when there is an opaque base to composite on.
        // Transparent panels and unknown surfaces need no geometry walk on resize.
        var localBounds = owner is FrameworkElement elementWithSize ? new Rect(elementWithSize.RenderSize) : Rect.Empty;
        var placement = Matrix.Identity;
        for (Visual? node = owner, child = null; node != null; child = node, node = VisualTreeHelper.GetParent(node) as Visual)
        {
            if (child != null) AppendPlacement(ref placement, child);
            if (node is Panel && child != null)
            {
                var area = Rect.Transform(localBounds, placement);
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                {
                    var other = (Visual)VisualTreeHelper.GetChild(node, i);
                    if (other == child) break;
                    if (other is UIElement { Visibility: not Visibility.Visible } or UIElement { Opacity: 0 }) continue;
                    if (area.IsEmpty) return null;
                    // A sibling clipped to its RenderSize with no effect cannot paint outside that box: if our area
                    // does not touch it, skip the expensive GetDescendantBounds walk over its visual subtree.
                    if (other is FrameworkElement { ClipToBounds: true, Effect: null } clipped)
                    {
                        var siblingMatrix = Matrix.Identity;
                        AppendPlacement(ref siblingMatrix, other);
                        var clipBox = Rect.Transform(VisualTreeHelper.GetClip(other)?.Bounds ?? new Rect(clipped.RenderSize), siblingMatrix);
                        if (!Overlaps(area, clipBox)) continue;
                    }
                    var bounds = Bounds(other, siblingBounds);
                    if (bounds.IsEmpty) continue;
                    if (other is UIElement { Effect: not null })
                        bounds = other.TransformToAncestor(node).TransformBounds(bounds);
                    else
                    {
                        var sibling = Matrix.Identity;
                        AppendPlacement(ref sibling, other);
                        bounds = Rect.Transform(bounds, sibling);
                    }
                    if (!Overlaps(area, bounds)) continue;
                    // Only a single known glow directly over a solid surface.
                    // More layers, translucent windows and unrelated artwork stay grayscale.
                    if (allowGlow && layers == null && glow == null && other is TextGlow light &&
                        light.ForLabel(bounds, placement) is { } map) { glow = map; continue; }
                    if (!GridClear(other, area, 2, siblingBounds)) return null;
                }
            }
            if (node == baseLayer) break;
        }
        if (layers == null) return ground;
        for (int i = layers.Count - 1; i >= 0; i--)
        {
            var over = layers[i];
            byte Mix(byte front, byte back) => (byte)((front * over.A + back * (255 - over.A) + 127) / 255);
            result = Color.FromRgb(Mix(over.R, result.R), Mix(over.G, result.G), Mix(over.B, result.B));
        }
        return result;
    }
}
