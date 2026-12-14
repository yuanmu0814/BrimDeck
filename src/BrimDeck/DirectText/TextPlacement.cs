using System.Windows;
using System.Windows.Media;

namespace BrimDeck;

// Layout can move an already arranged visual. Render transforms can also change between layouts.
// Listen while the visual is on screen, without requesting composition frames while it is idle.
internal sealed class TextPlacement
{
    // WPF raises LayoutUpdated on every subscriber of the dispatcher after any layout pass, wherever it was. A handler per text
    // made each pass (the collapsed row's bars and clock start one many times a second) walk every loaded text up to its root and
    // ask its DPI twice; with the panel open that kept the UI thread busy (2026-12-08). One handler per dispatcher thread now
    // goes over the texts and passes over those not shown; a text that is shown again looks at once, since showing what was
    // hidden starts no layout pass.
    [ThreadStatic] private static Watch? _watch;

    private sealed class Watch
    {
        // Not in any tree: LayoutUpdated is raised on all of the dispatcher's subscribers.
        private readonly UIElement _hook = new();
        private readonly HashSet<TextPlacement> _placements = [];
        // A layout pass can cover several windows on different monitors. Read each root's
        // scale once, and keep neither the scale nor the window alive across passes.
        private readonly Dictionary<Visual, DpiScale> _scales = new(ReferenceEqualityComparer.Instance);
        private TextPlacement[] _pass = [];
        private bool _changed;
        internal Watch() => _hook.LayoutUpdated += (_, _) => Pass();
        internal void Add(TextPlacement placement) => _changed |= _placements.Add(placement);
        internal void Remove(TextPlacement placement) => _changed |= _placements.Remove(placement);
        private void Pass()
        {
            if (_changed) { _pass = [.. _placements]; _changed = false; }
            try
            {
                foreach (var placement in _pass) placement.LayoutChanged(_scales);
            }
            finally { _scales.Clear(); }
        }
    }

    private readonly FrameworkElement _element;
    private readonly List<Transform> _transforms = [];
    private PixelGrid? _last;
    private bool _watched;

    internal TextPlacement(FrameworkElement element)
    {
        _element = element;
        element.Loaded += (_, _) => Attach();
        element.IsVisibleChanged += (_, e) => { if (_watched && e.NewValue is true) LayoutChanged(); };
        element.Unloaded += (_, _) =>
        {
            if (_watched) { _watch?.Remove(this); _watched = false; }
            foreach (var transform in _transforms) transform.Changed -= TransformChanged;
            _transforms.Clear();
            _last = null;
        };
        if (element.IsLoaded) Attach();
    }

    private void Attach()
    {
        if (!_watched) { (_watch ??= new Watch()).Add(this); _watched = true; }
        Track(null);
        _element.InvalidateVisual();
    }

    internal PixelGrid At(double dpi)
    {
        var grid = PixelGrid.Of(_element, dpi, _last);
        _last = grid;
        return grid;
    }

    private void LayoutChanged(Dictionary<Visual, DpiScale>? scales = null)
    {
        if (!_element.IsVisible) return;
        Track(scales);
    }

    // Collect the offsets on the walk that already finds the transforms to subscribe to.
    // During a scale animation keep the existing bitmap, but still update the subscriptions.
    private void Track(Dictionary<Visual, DpiScale>? scales)
    {
        int index = 0;
        Vector location = default;
        bool translated = true, animated = false;
        Visual root = _element;
        while (true)
        {
            var transform = VisualTreeHelper.GetTransform(root);
            if (transform is { IsFrozen: false })
            {
                if (index == _transforms.Count || _transforms[index] != transform)
                {
                    DropAfter(index);
                    _transforms.Add(transform);
                    transform.Changed += TransformChanged;
                }
                index++;
                animated |= transform.HasAnimatedProperties;
            }
            if (VisualTreeHelper.GetParent(root) is not Visual parent) break;
            if (translated && !animated && _last.HasValue) translated = PixelGrid.AddOffset(root, transform, ref location);
            root = parent;
        }
        DropAfter(index);
        if (animated || _last is not { } last) return;
        if (scales == null || !scales.TryGetValue(root, out var scale))
        {
            scale = VisualTreeHelper.GetDpi(root);
            if (scales != null) scales[root] = scale;
        }
        if (last != PixelGrid.FromRoot(_element, root, scale, last.X, translated, location))
            _element.InvalidateVisual();
    }

    private void DropAfter(int index)
    {
        for (int i = _transforms.Count - 1; i >= index; i--)
        {
            _transforms[i].Changed -= TransformChanged;
            _transforms.RemoveAt(i);
        }
    }

    private void TransformChanged(object? sender, EventArgs e)
    {
        if (sender is Transform { HasAnimatedProperties: false } && _element.IsVisible) Check();
    }

    private void Check()
    {
        if (_last is not { } last) return;
        foreach (var transform in _transforms) if (transform.HasAnimatedProperties) return;
        // The scale the last draw used: the grid takes the root's own DPI and needs this one only for a root not on screen.
        if (last != PixelGrid.Of(_element, last.X)) _element.InvalidateVisual();
    }
}
