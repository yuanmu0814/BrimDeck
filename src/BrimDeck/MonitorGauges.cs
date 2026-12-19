using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BrimDeck.Core;

namespace BrimDeck;

// The system monitor page's gauges. Each draws itself and takes the size its cell gives it, so a new reading redraws it without
// measuring anything; values ease to each reading in a little under half a second (Eased, Motion) and then rest. Hover and press
// feedback fades in and out over Soft.Quick in the same way.

// The frame rate's line under memory and network, laid out as the power line is: the program's icon (or a screen in the frame
// rate's color, for the desktop or a program without one), the frames a
// second and "FPS", the program's name, its readings so far as a curve, and the refresh rate of the display it is on at the right
// end, which is also the curve's top, so it shows how far the frames stay below what the display can show (a game drawing faster
// than its display raises the top to its highest reading). A dash while there is no reading, as without permission to read
// Windows' frame events.
internal sealed class FramesBlock : RasterTextElement
{
    // The look of the panel this element is drawn in (PanelLook.Of); the main look outside a panel.
    private PanelLook Look => PanelLook.Of(this);
    private readonly string _color;
    private readonly double _body, _caption;
    private FrameSample? _frames;
    private readonly DrawingCache<(IReadOnlyList<double>, double, double, double)> _curve = new();

    public FramesBlock(string color, double body, double caption, double row)
    {
        _color = color; _body = body; _caption = caption;
        Height = row; Focusable = false;
        Describe();
    }

    public void Set(MonitorSnapshot snapshot)
    {
        var frames = snapshot.Frames.OrDefault;
        if (ReferenceEquals(frames, _frames)) return;
        // The curve moves with every reading; the tooltip's words only when the figure, the program or the display change.
        string figure = Figure;
        bool same = frames is not null && _frames is not null && frames.Program == _frames.Program && frames.Refresh == _frames.Refresh;
        _frames = frames;
        if (!same || Figure != figure) Describe();
        InvalidateVisual();
    }

    private string Figure => _frames is { } frames && double.IsFinite(frames.PerSecond)
        ? Math.Clamp(Math.Round(frames.PerSecond, MidpointRounding.AwayFromZero), 0, 999).ToString("0", System.Globalization.CultureInfo.InvariantCulture) : "—";
    private static string Hertz(double hertz) => Math.Round(hertz).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " Hz";

    private void Describe()
    {
        if (_frames is not { } frames)
        {
            ToolTip = Loc.T("帧率：暂无读数。一直没有读数时，请在设置的“系统监控”页授权读取帧率。",
                "Frame rate: no reading. If none comes, allow reading frame rates on the System monitor page of the settings.");
            AutomationProperties.SetName(this, Loc.T("帧率", "Frame rate"));
            return;
        }
        ToolTip = Loc.T($"{frames.Program}：每秒 {Figure} 帧", $"{frames.Program}: {Figure} frames a second")
            + Loc.T("\n前台程序的帧率；前台程序不在绘制时，显示最近一个在绘制的程序。", "\nThe frame rate of the program in front; while it draws nothing, of the last program that did.")
            + (frames.Refresh is { } hertz ? Loc.T($"\n所在显示器刷新率 {Hertz(hertz)}", $"\nIts display's refresh rate: {Hertz(hertz)}") : "");
        AutomationProperties.SetName(this, Loc.T($"帧率 {Figure} FPS，{frames.Program}", $"Frame rate {Figure} FPS, {frames.Program}"));
    }

    protected override Size MeasureOverride(Size availableSize) => new(0, Height);

    protected override void OnRender(DrawingContext drawing)
    {
        double w = ActualWidth, h = ActualHeight, ppd = MonitorDraw.PixelsPerDip(this);
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        // The glyph in the room a dial takes, as the network line's arrows are, so the figures line up with memory's.
        double badge = Math.Round(_body + 5), glyph = Math.Round(badge * .72), baseline = Math.Round(h / 2 + _body * .38), gap = Math.Round(_body * .8);
        if (ProcessIcons.For(_frames?.Path) is { } icon)
        {
            double size = Math.Round(_body + 3);
            drawing.DrawImage(icon, new Rect((badge - size) / 2, Math.Round(h / 2 - size / 2), size, size));
        }
        else MonitorDraw.Arrow(drawing, new Point((badge - glyph) / 2, h / 2 - glyph / 2), glyph, Math.Max(1, glyph * .09), MonitorGlyph.Screen, _frames is null ? Look.Tertiary : _color);
        double x = badge + Math.Round(_body * .5);
        var number = MonitorDraw.Text(Figure, _body + 1, Look.Primary, ppd, strong: true);
        MonitorDraw.Baseline(drawing, number, x, baseline); x += number.WidthIncludingTrailingWhitespace;
        var unit = MonitorDraw.Text("FPS", _caption, Look.Tertiary, ppd);
        MonitorDraw.Baseline(drawing, unit, x + 3, baseline); x += 3 + unit.WidthIncludingTrailingWhitespace;
        if (_frames is not { } frames) return;
        // The refresh rate at the right end, then the name after the figure, cut to the room between them.
        double right = w;
        if (frames.Refresh is { } hertz)
        {
            var rate = MonitorDraw.Text(Hertz(hertz), _caption, Look.Tertiary, ppd);
            right = w - rate.WidthIncludingTrailingWhitespace;
            MonitorDraw.Baseline(drawing, rate, right, baseline);
            right -= gap;
        }
        double nameRoom = Math.Min(right - x - gap, Math.Max(60, (right - x) * .4));
        if (nameRoom > 24)
        {
            var name = MonitorDraw.Trimmed(frames.Program, _caption, Look.Tertiary, nameRoom, ppd);
            MonitorDraw.Baseline(drawing, name, x + gap, baseline);
            x += gap + Math.Min(nameRoom, name.WidthIncludingTrailingWhitespace);
        }
        // The curve in the room left, as tall as the power line's, scaled to the refresh rate (or the highest reading above it).
        var history = frames.History;
        double start = Math.Max(x + 10, w * .45), areaWidth = right - start, areaHeight = Math.Min(h - 4, Math.Ceiling(_body * 1.5) - 4);
        if (history.Count >= 3 && areaWidth >= 24 && areaHeight >= 6)
        {
            double top = Math.Max(frames.Refresh ?? 60, history.Max());
            var area = new Rect(start, Math.Round((h - areaHeight) / 2), areaWidth, areaHeight);
            MonitorDraw.Place(drawing, area.TopLeft, _curve.Get((history, area.Width, area.Height, top), context =>
                MonitorDraw.Sparkline(context, new Rect(0, 0, area.Width, area.Height), history, top, _color, .16)));
        }
    }
}

// A dial with the reading's letter (MonitorDraw.Dial, as the collapsed strip has it), a figure with its unit, and a detail after
// it, on one baseline: "(C) 47 % 3.41 GHz". Aligned right, the dial still leads and the whole line ends at the right edge. As a
// button it lights its dial under the pointer and takes clicks.
// The main gauge fills the room after its figure (and its detail) with the last minute's trend (Trend), a soft line in its own color.
internal sealed class FigureGauge : RasterTextElement
{
    // The look of the panel this element is drawn in (PanelLook.Of); the main look outside a panel.
    private PanelLook Look => PanelLook.Of(this);
    private readonly string _letter, _color;
    private readonly double _figure, _small;
    private readonly bool _right;
    private bool _button;
    private string? _buttonName;
    private Eased _share, _hover = new(0, Eased.Hover);
    private bool _hasShare, _pressed;
    private string _number = "—", _unit = "", _detail = "", _tip = "", _detailColor = PanelTheme.Main.Tertiary;
    // The graphics memory's share after the detail ("显存 26%"), in its own level's color, apart from the temperature's.
    private string _memory = "", _memoryColor = PanelTheme.Main.Tertiary;
    private readonly DrawingCache<(string, string, string, string, string, string, string, double, double, double)> _text = new();
    private (string, string, string, string, string, string, string, double, double, double) _layoutKey;
    private (double X, double Start, double End, double Baseline, double TailWidth, double NumberW, double UnitW) _layoutCache;
    private readonly DrawingCache<(IReadOnlyList<double>, double, double)> _trend = new();
    private IReadOnlyList<double> _history = [];

    // The last minute of readings, 0 to 1, drawn after the figure; empty draws nothing.
    public IReadOnlyList<double> Trend { set { if (!ReferenceEquals(value, _history)) { _history = value; InvalidateVisual(); } } }
    public event Action? Clicked;

    public FigureGauge(string letter, string color, double figure, double small, bool right = false, string? button = null)
    {
        _letter = letter; _color = color; _figure = figure; _small = small; _right = right; _button = button is not null;
        Height = Math.Ceiling(figure * 1.4); Focusable = false;
        Button = button;
    }

    // What a click does, for screen readers, or null for a gauge that takes no clicks; the graphics gauge takes them only while
    // there is another adapter to switch to.
    public string? Button
    {
        set
        {
            if (value == _buttonName && _button == value is not null) return;
            _buttonName = value;
            if (!(_button = value is not null)) { _pressed = false; Hover(false); }
            Cursor = _button ? Cursors.Hand : null;
            AutomationProperties.SetName(this, value ?? "");
        }
    }

    // For screen readers: the reading and what it shows after the figure, "CPU 占用 47% · 62 °C", and on the small gauge what a
    // click does (its Button name, which can change); the tooltip stays the help text.
    protected override AutomationPeer OnCreateAutomationPeer() => new DrawnPeer(this, AutomationControlType.ProgressBar, Spoken,
        () => Clicked?.Invoke(), () => _button, () => _hasShare ? _share.Target : null);
    private string Spoken()
    {
        string name = _letter switch { "C" => "CPU", "G" => "GPU", _ => _letter };
        string reading = _hasShare ? Loc.T($"{name} 占用 {_number}{_unit}", $"{name} usage {_number}{_unit}") : name + " · " + DrawnPeer.FirstLine(ToolTip);
        return reading + (_detail.Length > 0 ? " · " + _detail : "") + (_memory.Length > 0 ? " · " + _memory : "") + (_button && !string.IsNullOrEmpty(_buttonName) ? Loc.T("，", ", ") + _buttonName : "");
    }

    // detailColor: the detail's color, the tertiary text color by default (a temperature takes its level's). memory: the graphics
    // memory's share after the detail, in memoryColor (the tertiary text color by default, its own level's when high).
    public void Set(double? share, string number, string unit, string detail, string tip, bool motion, string? detailColor = null,
        string memory = "", string? memoryColor = null)
    {
        detailColor ??= Look.Tertiary; memoryColor ??= Look.Tertiary;
        bool changed = number != _number || unit != _unit || detail != _detail || detailColor != _detailColor || memory != _memory || memoryColor != _memoryColor
            || (share is not null) != _hasShare;
        _number = number; _unit = unit; _detail = detail; _detailColor = detailColor; _memory = memory; _memoryColor = memoryColor; _hasShare = share is not null;
        if (tip != _tip) { _tip = tip; ToolTip = tip.Length > 0 ? tip : null; }
        if (share is { } value && _share.Set(value, motion)) Motion.Start(this, Step);
        else if (changed) InvalidateVisual();
    }
    private bool Step(double now) { InvalidateVisual(); return _share.Moving(now) || _hover.Moving(now); }
    // A dial's ring and letter for its size, in the collapsed strip's proportions (a ring an eighth of the dial thinned a little,
    // as the page's dials are larger; a letter seven sixteenths of it).
    public static double DialRing(double size) => Math.Max(1.2, size * .1);
    public static double DialLetter(double size) => Math.Max(1, size * 7 / 16);
    private void Hover(bool on) { if (_hover.Fade(on, Motion.Enabled)) Motion.Start(this, Step); else InvalidateVisual(); }

    protected override Size MeasureOverride(Size availableSize) => new(0, Height);

    protected override void OnRender(DrawingContext drawing)
    {
        double ppd = MonitorDraw.PixelsPerDip(this), h = ActualHeight, w = ActualWidth, now = Eased.Now;
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        double badge = Math.Round(_figure + 3), gap = Math.Round(_figure * .4);
        string tertiary = Look.Tertiary;
        var textKey = (_number, _unit, _detail, _detailColor, _memory, _memoryColor, tertiary, w, h, ppd);
        Drawing textDrawing;
        if (textKey != _layoutKey)
        {
            var number = MonitorDraw.Text(_number, _figure, Look.Primary, ppd, display: true);
            var unit = MonitorDraw.Text(_unit, _small, Look.Secondary, ppd);
            var detail = MonitorDraw.Text(_detail, _small, _detailColor, ppd);
            string joiner = _detail.Length > 0 && _memory.Length > 0 ? " · " : "";
            var join = MonitorDraw.Text(joiner, _small, tertiary, ppd);
            var memory = MonitorDraw.Text(_memory, _small, _memoryColor, ppd);
            bool tail = _detail.Length > 0 || _memory.Length > 0;
            double tailWidth = tail ? gap + detail.WidthIncludingTrailingWhitespace + join.WidthIncludingTrailingWhitespace + memory.WidthIncludingTrailingWhitespace : 0;
            double numberW = number.WidthIncludingTrailingWhitespace;
            double unitW = _unit.Length > 0 ? 2 + unit.WidthIncludingTrailingWhitespace : 0;
            double width = badge + gap + numberW + unitW + tailWidth;
            double x = _right ? Math.Max(0, w - width) : 0;
            double baseline = Math.Round(h / 2 + number.Baseline - number.Height / 2 + _figure * .05);
            double start = x + badge + gap;
            double end = start + numberW + unitW + tailWidth + gap * 1.5;
            _layoutCache = (x, start, end, baseline, tailWidth, numberW, unitW);
            _layoutKey = textKey;
            textDrawing = _text.Get(textKey, context =>
            {
                double cx = start;
                MonitorDraw.Baseline(context, number, cx, baseline); cx += numberW;
                if (_unit.Length > 0) { MonitorDraw.Baseline(context, unit, cx + 2, baseline); cx += unitW; }
                if (!tail) return;
                cx += gap;
                cx = Part(context, detail, _detail, _detailColor, cx, w, baseline, ppd);
                if (joiner.Length > 0 && w - cx <= join.WidthIncludingTrailingWhitespace + 12) return;
                cx = Part(context, join, joiner, tertiary, cx, w, baseline, ppd);
                Part(context, memory, _memory, _memoryColor, cx, w, baseline, ppd);
            });
        }
        else
        {
            textDrawing = _text.Get(textKey, static _ => { });
        }
        var (lx, _, lend, _, _, _, _) = _layoutCache;
        var center = new Point(lx + badge / 2, h / 2);
        double hover = _button ? PressFeedback.FillShown(Math.Clamp(_hover.At(now), 0, 1), _pressed) : 0;
        if (hover > .01)
        {
            drawing.PushOpacity(hover);
            drawing.DrawEllipse(UI.Brush(_pressed ? Look.Hex("pressed") : Look.Hex("hover")), null, center, badge / 2 + 2, badge / 2 + 2);
            drawing.Pop();
        }
        MonitorDraw.Dial(drawing, center, badge, DialRing(badge), DialLetter(badge), _hasShare ? _share.At(now) : null, _color, _letter, ppd, look: Look);
        if (_history.Count >= 3 && !_right)
        {
            var area = new Rect(lend, Math.Round(h * .2), Math.Max(0, w - lend - 6), Math.Round(h * .6));
            if (area.Width >= 48)
                MonitorDraw.Place(drawing, area.TopLeft, _trend.Get((_history, area.Width, area.Height), context =>
                    MonitorDraw.Sparkline(context, new Rect(0, 0, area.Width, area.Height), _history, 1, _color, .14, 1.3)));
        }
        drawing.DrawDrawing(textDrawing);
    }

    // A piece of the detail at x, whole or cut with an ellipsis to the room before end; where it ends (end once cut, x when empty
    // or with no room left).
    private double Part(DrawingContext context, FormattedText text, string words, string color, double x, double end, double baseline, double ppd)
    {
        double room = end - x;
        if (words.Length == 0 || room <= 12) return words.Length == 0 ? x : end;
        if (text.WidthIncludingTrailingWhitespace <= room) { MonitorDraw.Baseline(context, text, x, baseline); return x + text.WidthIncludingTrailingWhitespace; }
        MonitorDraw.Baseline(context, MonitorDraw.Trimmed(words, _small, color, room, ppd), x, baseline);
        return end;
    }

    // Touch and a pen do not hover (motion-review F4).
    protected override void OnMouseEnter(MouseEventArgs e) { base.OnMouseEnter(e); if (_button && PressFeedback.Hovers(true, e.StylusDevice is not null)) Hover(true); }
    protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); if (_button) { _pressed = false; Hover(false); } }
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!_button) return;
        _pressed = true; InvalidateVisual(); e.Handled = true;
    }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_button || !_pressed) return;
        _pressed = false; InvalidateVisual(); e.Handled = true; Clicked?.Invoke();
    }
}

// One column of a graph: its value (0..1), an optional tick (0..1, the core's frequency), its color and group (a gap separates
// groups), its tooltip, and under it, where the panel is tall enough, a figure and a smaller line. Hot is the color the dot matrix
// takes at the core's level (the warning or critical color of a busy core); without it the matrix uses Color.
internal sealed record GraphColumn(double Value, double? Tick, string Color, int Group, string Tip, string? Label = null, string? Sub = null, string? Hot = null, Func<string>? Describe = null)
{
    public string TooltipText => Describe is not null ? Describe() : Tip;
}

// Columns side by side, ftop's core columns: the fill is the value, the tick the frequency. Used for the processor's cores, the
// graphics adapter's engines, and small for the gauge shown beside the main one. As a button the whole graph takes clicks.
internal sealed class ColumnGraph : RasterTextElement
{
    // The look of the panel this element is drawn in (PanelLook.Of); the main look outside a panel.
    private PanelLook Look => PanelLook.Of(this);
    private const double Rest = 3;
    private readonly double _maxColumn, _label, _gap;
    private readonly bool _labels, _button;
    private readonly CoreDisplay _display;
    private readonly int _matrixColumns;
    private readonly bool _fill;
    private MatrixGrid _grid;
    private (int, double, double, double) _gridKey;
    private (int, double, int) _geoKey;
    private double[] _geoX = [];
    private double _geoWidth;
    private int[] _lastSteps = [];
    private bool _renderedMatrix;
    private IReadOnlyList<GraphColumn> _columns = [];
    private Eased[] _values = [], _ticks = [];
    private bool[] _hasTick = [];
    private readonly ToolTip _tip = new();
    private int _tipIndex = -1;
    // The tracks and the figures under the columns, drawn again only when the figures or the size change (_labelsVersion).
    private readonly DrawingCache<(int, double, double, double)> _fixed = new();
    private int _labelsVersion;
    private readonly string _name, _action;
    public event Action? Clicked;

    // name: what the graph shows, for screen readers ("CPU 各核心占用").
    // display: columns, or a dot matrix of the cores as chosen in the settings (CoreDisplay); only the processor's graph takes it.
    // fill: the dot matrix fills the whole graph with cells stretched to rectangles (CoreMatrix.Fill), for a grid tile the user sized;
    // otherwise its cells are squares of at most MaxCell.
    public ColumnGraph(double maxColumn, double label, bool labels, double gap = 3, string? button = null, string name = "", CoreDisplay display = CoreDisplay.Columns, int matrixColumns = 0,
        bool fill = false)
    {
        _maxColumn = maxColumn; _label = label; _labels = labels; _gap = gap; _button = button is not null; _name = name; _action = button ?? ""; _display = display; _matrixColumns = matrixColumns;
        _fill = fill;
        ClipToBounds = true; SnapsToDevicePixels = true;
        if (button is not null) { Cursor = Cursors.Hand; AutomationProperties.SetName(this, button); }
        else ToolTipService.SetPlacement(this, System.Windows.Controls.Primitives.PlacementMode.Mouse);
    }

    public void Set(IReadOnlyList<GraphColumn> columns, bool motion)
    {
        bool same = columns.Count == _columns.Count;
        if (same)
            for (int i = 0; i < columns.Count; i++)
                if (columns[i].Group != _columns[i].Group) { same = false; break; }
        if (!same) { _values = new Eased[columns.Count]; _ticks = new Eased[columns.Count]; _hasTick = new bool[columns.Count]; _lastSteps = new int[columns.Count]; Array.Fill(_lastSteps, -1); motion = false; }
        bool labelsChanged = !same;
        if (!labelsChanged && _labels)
            for (int i = 0; i < columns.Count; i++)
                if (columns[i].Label != _columns[i].Label || columns[i].Sub != _columns[i].Sub) { labelsChanged = true; break; }
        if (labelsChanged) _labelsVersion++;
        bool moving = false;
        for (int i = 0; i < columns.Count; i++)
        {
            moving |= _values[i].Set(columns[i].Value, motion);
            bool tick = columns[i].Tick is not null;
            if (tick) moving |= _ticks[i].Set(columns[i].Tick!.Value, motion && _hasTick[i]);
            _hasTick[i] = tick;
        }
        _columns = columns;
        if (_tipIndex >= 0 && _tipIndex < columns.Count && _tip.IsOpen) _tip.Content = columns[_tipIndex].TooltipText;
        if (moving) Motion.Start(this, Step); else InvalidateVisual();
        // Once per reading, not per frame: the columns a screen reader lists are these.
        DrawnPeer.Refresh(this);
    }
    private bool Step(double now)
    {
        bool moving = false;
        for (int i = 0; i < _values.Length; i++) if (_values[i].Moving(now)) { moving = true; break; }
        if (!moving)
            for (int i = 0; i < _ticks.Length; i++) if (_ticks[i].Moving(now)) { moving = true; break; }
        if (_renderedMatrix && _lastSteps.Length == _values.Length)
        {
            bool changed = false;
            for (int i = 0; i < _values.Length; i++)
                if (CoreMatrix.Step(_values[i].At(now)) != _lastSteps[i]) { changed = true; break; }
            if (changed || !moving) InvalidateVisual();
        }
        else InvalidateVisual();
        return moving;
    }

    protected override Size MeasureOverride(Size availableSize) => new(0, 0);

    // For screen readers: a list of the columns, each read as its tooltip says ("性能核 3 · 47% · 3.41 GHz"); as a button, the
    // graph's name and what a click does.
    protected override AutomationPeer OnCreateAutomationPeer() => _button
        ? new DrawnPeer(this, AutomationControlType.Button, () => _name + Loc.T("，", ", ") + _action, () => Clicked?.Invoke())
        : new DrawnPeer(this, AutomationControlType.List, () => _name, parts: Parts);
    private IEnumerable<DrawnPart> Parts()
    {
        double ppd = MonitorDraw.PixelsPerDip(this);
        if (UseMatrix(ActualWidth, ppd))
        {
            var grid = Grid(ActualWidth, ActualHeight, ppd);
            for (int i = 0; i < grid.Count; i++)
            {
                var (x, y) = grid.Origin(i);
                yield return new DrawnPart(i.ToString(), _columns[i].TooltipText.Replace("\n", Loc.T("，", ", ")), new Rect(x, y, grid.Cell, grid.Tall));
            }
            yield break;
        }
        var (xs, column) = Geometry(ActualWidth);
        for (int i = 0; i < xs.Length; i++)
            yield return new DrawnPart(i.ToString(), _columns[i].TooltipText.Replace("\n", Loc.T("，", ", ")), new Rect(xs[i], 0, column, ActualHeight));
    }

    // Whether the cores are drawn as the dot matrix: as the setting says, and with Auto once the columns would be thinner than
    // CoreMatrix.ReadableColumn device pixels (they are at least a DIP wide, so a crowd of cores would overflow the graph).
    private bool UseMatrix(double width, double ppd)
    {
        if (_display == CoreDisplay.Columns || _columns.Count == 0) return false;
        if (_display == CoreDisplay.Matrix) return true;
        double gaps = 0;
        for (int i = 1; i < _columns.Count; i++) gaps += Gap(i);
        return CoreMatrix.Use(_display, Math.Min((width - gaps) / _columns.Count, _maxColumn), ppd);
    }

    // The matrix's placement, kept while the count, the size and the scale stay the same.
    private MatrixGrid Grid(double width, double height, double ppd)
    {
        var key = (_columns.Count, width, height, ppd);
        if (_grid.Count != _columns.Count || key != _gridKey) { _grid = _fill ? CoreMatrix.Fill(_columns.Count, width, height, ppd, _matrixColumns) : CoreMatrix.Fit(_columns.Count, width, height, ppd, MaxCell, preferredColumns: _matrixColumns); _gridKey = key; }
        return _grid;
    }
    // A few cores in a wide graph stay squares of a sensible size.
    private const double MaxCell = 14;

    // The room under the columns for their figures. With the figure line alone, the line's baseline sits on the graph's bottom
    // edge, level with the foot of the graph beside it (the engines' names and the small cores); a second line needs room for both.
    private double LabelHeight(double ppd)
    {
        if (!_labels) return 0;
        for (int i = 0; i < _columns.Count; i++)
            if (_columns[i].Sub is { Length: > 0 }) return Math.Ceiling(_label * 2.5);
        return 3 + Math.Ceiling(MonitorDraw.Text("3D", _label, Look.Primary, ppd, strong: true).Baseline);
    }

    private (double[] X, double Width) Geometry(double width)
    {
        int count = _columns.Count;
        if (count == 0) return ([], 0);
        var key = (count, width, _labelsVersion);
        if (key == _geoKey && _geoX.Length == count) return (_geoX, _geoWidth);
        double gaps = 0;
        for (int i = 1; i < count; i++) gaps += Gap(i);
        double column = Math.Clamp((width - gaps) / count, 1, _maxColumn);
        var x = _geoX.Length == count ? _geoX : new double[count];
        x[0] = 0;
        for (int i = 1; i < count; i++) x[i] = x[i - 1] + column + Gap(i);
        _geoX = x; _geoWidth = column; _geoKey = key;
        return (x, column);
    }
    private double Gap(int index) => _columns[index].Group != _columns[index - 1].Group ? _gap * 2.4 : _columns.Count > 48 ? Math.Min(_gap, 1.5) : _gap;

    protected override void OnRender(DrawingContext drawing)
    {
        double w = ActualWidth, ppd = MonitorDraw.PixelsPerDip(this), h = ActualHeight - LabelHeight(ppd), now = Eased.Now;
        if (_button) drawing.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, ActualHeight));
        if (_columns.Count > 0 && h > 4 && UseMatrix(w, ppd)) { _renderedMatrix = true; Matrix(drawing, w, ppd, now); return; }
        _renderedMatrix = false;
        var (xs, column) = Geometry(w);
        if (xs.Length == 0 || h <= 4) return;
        double radius = Math.Min(column / 2, 5);
        drawing.DrawDrawing(_fixed.Get((_labelsVersion, w, ActualHeight, ppd), context => Fixed(context, xs, column, h, radius, ppd)));
        var tick = MonitorDraw.TickPen(Look, Math.Max(1, Math.Min(1.6, column / 6)));
        for (int i = 0; i < xs.Length; i++)
        {
            var c = _columns[i];
            double fill = Math.Max(Rest, Math.Clamp(_values[i].At(now), 0, 1) * h);
            drawing.DrawRoundedRectangle(UI.Brush(c.Color), null, new Rect(xs[i], h - fill, column, fill), radius, radius);
            if (_hasTick[i] && column >= 6)
            {
                double y = Math.Round((1 - Math.Clamp(_ticks[i].At(now), 0, 1)) * (h - 2)) + 1, inset = column * .2;
                drawing.DrawLine(tick, new Point(xs[i] + inset, y), new Point(xs[i] + column - inset, y));
            }
        }
    }

    // The dot matrix: the empty cells (kept, drawn again only when the count, the size or the scale change), then each core's cell in
    // its color at the brightness step of its eased load; a busy core takes its warning or critical color (GraphColumn.Hot).
    private void Matrix(DrawingContext drawing, double w, double ppd, double now)
    {
        var grid = Grid(w, ActualHeight, ppd);
        double side = Math.Min(grid.Cell, grid.Tall), radius = side >= 5 ? side * .18 : 0;
        drawing.DrawDrawing(_fixed.Get((_labelsVersion, w, ActualHeight, ppd), context =>
        {
            var track = UI.Brush(Look.Fill);
            for (int i = 0; i < grid.Count; i++)
            {
                var (x, y) = grid.Origin(i);
                context.DrawRoundedRectangle(track, null, new Rect(x, y, grid.Cell, grid.Tall), radius, radius);
            }
        }));
        if (_lastSteps.Length != grid.Count) _lastSteps = new int[grid.Count];
        for (int i = 0; i < grid.Count; i++)
        {
            var c = _columns[i];
            var (x, y) = grid.Origin(i);
            int step = CoreMatrix.Step(_values[i].At(now));
            _lastSteps[i] = step;
            drawing.DrawRoundedRectangle(MonitorDraw.CellBrush(c.Hot ?? c.Color, step), null, new Rect(x, y, grid.Cell, grid.Tall), radius, radius);
        }
    }

    // The tracks, and under each column, where the column is wide enough to hold them, its figure and a second line.
    private void Fixed(DrawingContext drawing, double[] xs, double column, double h, double radius, double ppd)
    {
        var track = UI.Brush(Look.Fill);
        for (int i = 0; i < xs.Length; i++)
        {
            var c = _columns[i];
            drawing.DrawRoundedRectangle(track, null, new Rect(xs[i], 0, column, h), radius, radius);
            if (!_labels) continue;
            if (c.Label is { Length: > 0 } label && MonitorDraw.Text(label, _label, Look.Primary, ppd, strong: true) is var top && top.Width <= column + 4)
                GlyphPaint.Draw(drawing, top, new Point(xs[i] + (column - top.Width) / 2, h + 3), this);
            if (c.Sub is { Length: > 0 } sub && MonitorDraw.Text(sub, _label - 1.5, Look.Tertiary, ppd) is var bottom && bottom.Width <= column + 6)
                GlyphPaint.Draw(drawing, bottom, new Point(xs[i] + (column - bottom.Width) / 2, h + 3 + _label * 1.25), this);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_button) return;
        var at = e.GetPosition(this);
        double ppd = MonitorDraw.PixelsPerDip(this);
        int index;
        if (UseMatrix(ActualWidth, ppd)) index = Grid(ActualWidth, ActualHeight, ppd).CellAt(at.X, at.Y);
        else
        {
            var (xs, column) = Geometry(ActualWidth);
            double x = at.X;
            index = Array.FindLastIndex(xs, start => x >= start - _gap / 2);
            if (index >= 0 && x > xs[index] + column + _gap) index = -1;
        }
        if (index == _tipIndex) return;
        _tipIndex = index;
        _tip.Content = index < 0 ? null : _columns[index].TooltipText;
        ToolTip = index < 0 ? null : _tip;
    }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { base.OnMouseLeftButtonUp(e); if (_button) { e.Handled = true; Clicked?.Invoke(); } }
}

// One wide column, as ftop draws the GPU beside the cores: the fill is usage, the line its memory in use against its size, which
// is also written at the top ("显存 18%", or the share alone where the column is too narrow for the words, or nothing where it is too short),
// so the memory shows without pointing at the block.
internal sealed class BlockGauge : RasterTextElement
{
    // The look of the panel this element is drawn in (PanelLook.Of); the main look outside a panel.
    private PanelLook Look => PanelLook.Of(this);
    private readonly string _color;
    private Eased _value, _tick, _hover = new(0, Eased.Hover);
    private bool _hasTick, _hasValue;
    private readonly string _action;
    // The memory line's words, in full and the share alone, and the caption's size (0: no words).
    private readonly double _caption;
    private string _label = "", _short = "";
    private readonly DrawingCache<(string, string, double, double, double, string)> _words = new();
    public event Action? Clicked;

    public BlockGauge(string color, string button, double caption = 0)
    {
        _color = color; _action = button; _caption = caption; Cursor = Cursors.Hand; AutomationProperties.SetName(this, button); SnapsToDevicePixels = true;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new DrawnPeer(this, AutomationControlType.Button, Spoken, () => Clicked?.Invoke());
    // For screen readers, named as the block it is, with the memory its line shows, so it never reads the same as the small GPU figure beside the main
    // gauge that does the same thing (I-02): "GPU 占用块：占用 12% · 显存 18%，切换为以 GPU 为主".
    // Without a reading it says what the tooltip says (the adapter has none, and why), never a usage of zero.
    private string Spoken() => MonitorSpeech.GpuBlock(_hasValue ? _value.Target : null, _hasTick ? _tick.Target : null, DrawnPeer.FirstLine(ToolTip), _action);

    // value: the adapter's usage, or null while it has no reading (the block then draws empty and reads as having none).
    public void Set(double? value, double? tick, string tip, bool motion)
    {
        ToolTip = tip;
        _hasValue = value is not null;
        bool moving = _value.Set(value ?? 0, motion);
        if (tick is { } t) moving |= _tick.Set(t, motion && _hasTick);
        _hasTick = tick is not null;
        _short = tick is { } share ? MonitorFormat.Percent(share) + "%" : "";
        _label = tick is null ? "" : Loc.T("显存 ", "VRAM ") + _short;
        if (moving) Motion.Start(this, Step); else InvalidateVisual();
    }
    private bool Step(double now) { InvalidateVisual(); return _value.Moving(now) || _tick.Moving(now) || _hover.Moving(now); }
    private void Hover(bool on) { if (_hover.Fade(on, Motion.Enabled)) Motion.Start(this, Step); else InvalidateVisual(); }

    protected override Size MeasureOverride(Size availableSize) => new(0, 0);

    protected override void OnRender(DrawingContext drawing)
    {
        double w = ActualWidth, h = ActualHeight, now = Eased.Now, radius = Math.Min(8, w / 4);
        if (w <= 0 || h <= 0) return;
        var box = new Rect(0, 0, w, h);
        drawing.DrawRoundedRectangle(UI.Brush(Look.Fill), null, box, radius, radius);
        double hover = Math.Clamp(_hover.At(now), 0, 1);
        if (hover > .01) { drawing.PushOpacity(hover); drawing.DrawRoundedRectangle(UI.Brush(Look.Hex("hover")), null, box, radius, radius); drawing.Pop(); }
        double fill = Math.Max(3, Math.Clamp(_value.At(now), 0, 1) * h);
        drawing.DrawRoundedRectangle(UI.Brush(_color), null, new Rect(0, h - fill, w, fill), radius, radius);
        Rect words = Rect.Empty;
        if (_label.Length > 0 && _caption > 0 && h >= _caption * 3 + 8)
        {
            double ppd = MonitorDraw.PixelsPerDip(this);
            var label = (_words.Get((_label, _short, w, _caption, ppd, Look.Secondary), context =>
            {
                var text = MonitorDraw.Text(_label, _caption, Look.Secondary, ppd);
                if (text.WidthIncludingTrailingWhitespace > w - 6) text = MonitorDraw.Text(_short, _caption, Look.Secondary, ppd);
                if (text.WidthIncludingTrailingWhitespace <= w - 6) MonitorDraw.Baseline(context, text, Math.Round((w - text.Width) / 2), Math.Round(4 + text.Baseline));
            }));
            drawing.DrawDrawing(label);
            words = label.Bounds;
        }
        if (!_hasTick || w < 10) return;
        var pen = MonitorDraw.TickPen(Look, 1.6);
        double y = Math.Round((1 - Math.Clamp(_tick.At(now), 0, 1)) * (h - 2)) + 1;
        double left = w * .2, right = w * .8;
        // A tick that falls on the label does not run through its letters: the line leaves a gap of the label's width there.
        if (!words.IsEmpty && y >= words.Top - 2 && y <= words.Bottom + 2 && words.Right > left && words.Left < right)
        {
            if (words.Left - 2 > left) drawing.DrawLine(pen, new Point(left, y), new Point(words.Left - 2, y));
            if (words.Right + 2 < right) drawing.DrawLine(pen, new Point(words.Right + 2, y), new Point(right, y));
        }
        else drawing.DrawLine(pen, new Point(left, y), new Point(right, y));
    }
    protected override void OnMouseEnter(MouseEventArgs e) { base.OnMouseEnter(e); if (PressFeedback.Hovers(true, e.StylusDevice is not null)) Hover(true); }
    protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); Hover(false); }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { base.OnMouseLeftButtonUp(e); e.Handled = true; Clicked?.Invoke(); }
}

// Memory: the badge with its arc and the figure, then a bar of the memory in use and, lighter, the file cache, its color the
// level; under it a thin line, the committed memory against its limit. The words and the other figures are in the tooltip.
// Short of room (compact), the figure and the bar share one line. Showing what is free (DeckSettings.MonitorShowFree), the arc, the
// figure and the bar show the memory available, the cache within it lighter; the color still follows the memory in use.
internal sealed class MemoryBlock : RasterTextElement
{
    // The look of the panel this element is drawn in (PanelLook.Of); the main look outside a panel.
    private PanelLook Look => PanelLook.Of(this);
    private readonly MonitorColors _colors;
    private readonly bool _compact, _free, _compactBar;
    private readonly double _body, _caption;
    private Eased _used, _cached, _commit;
    private MemorySample? _memory;
    private string _figureText = "—", _unitText = "";
    private readonly DrawingCache<(string, string, double, double, string, string)> _text = new();
    private (string, string, double, double, string, string) _textKey;
    private double _textEndX;

    public MemoryBlock(MonitorColors colors, bool compact, double body, double caption, bool free = false, bool compactBar = false)
    {
        _colors = colors; _compact = compact; _body = body; _caption = caption; _free = free; _compactBar = compactBar;
        Height = compact ? ExpandedCards.LineHeight(body) : ExpandedCards.MemoryHeight(body);
    }

    // For screen readers: "物理内存 63% · 正常", the memory in use (or free) as its value.
    protected override AutomationPeer OnCreateAutomationPeer() => new DrawnPeer(this, AutomationControlType.ProgressBar, () => DrawnPeer.FirstLine(ToolTip),
        share: () => _memory?.Shown(_free));

    public void Set(Reading<MemorySample> reading, bool motion)
    {
        bool moving = false;
        if (reading.TryGet(out var memory))
        {
            moving |= _used.Set(memory.UsedFraction, motion); moving |= _cached.Set(memory.CachedFraction, motion); moving |= _commit.Set(memory.CommitFraction, motion);
            _memory = memory;
            _figureText = MonitorFormat.Gigabytes(_free ? memory.Free : memory.Used);
            _unitText = "/ " + MonitorFormat.GigabytesCompact(memory.Total) + " GB";
            ToolTip = (_free ? Loc.T("物理内存剩余 ", "Physical memory free ") + MonitorFormat.Percent(memory.FreeFraction)
                    : Loc.T("物理内存 ", "Physical memory ") + MonitorFormat.Percent(memory.UsedFraction)) + "% · " + Level(memory.Level)
                + "\n" + Loc.T("缓存 ", "Cached ") + MonitorFormat.Gigabytes(memory.Cached)
                + " GB\n" + Loc.T("已提交 ", "Committed ") + MonitorFormat.Gigabytes(memory.CommitUsed) + " / " + MonitorFormat.Gigabytes(memory.CommitLimit) + " GB" + Loc.T("（下方细线）", " (the thin line)");
        }
        else { _memory = null; _figureText = "—"; _unitText = ""; ToolTip = Loc.T("暂无读数：", "No reading: ") + reading.Reason; }
        if (moving) Motion.Start(this, Step); else InvalidateVisual();
    }
    private bool Step(double now) { InvalidateVisual(); return _used.Moving(now) || _cached.Moving(now) || _commit.Moving(now); }

    protected override Size MeasureOverride(Size availableSize) => new(0, Height);

    private static string Level(MemoryLevel level) => level switch
    { MemoryLevel.Critical => Loc.T("紧张", "Critical"), MemoryLevel.Elevated => Loc.T("偏高", "Elevated"), _ => Loc.T("正常", "Normal") };

    protected override void OnRender(DrawingContext drawing)
    {
        double w = ActualWidth, ppd = MonitorDraw.PixelsPerDip(this), now = Eased.Now, line = ExpandedCards.LineHeight(_body), badge = Math.Round(_body + 5);
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, ActualHeight));
        string color = _memory is null ? Look.Tertiary : _colors.Memory;
        MonitorDraw.Dial(drawing, new Point(badge / 2, line / 2), badge, FigureGauge.DialRing(badge), FigureGauge.DialLetter(badge), _memory is null ? null : Shown(_used.At(now)), color, "M", ppd, look: Look);
        double x = badge + Math.Round(_body * .5), baseline = Math.Round(line / 2 + _body * .38);
        var key = (_figureText, _unitText, line, ppd, Look.Primary, Look.Tertiary);
        Drawing textDrawing;
        if (key != _textKey)
        {
            var figure = MonitorDraw.Text(_figureText, _body + 1, Look.Primary, ppd, strong: true);
            double endX = x + figure.WidthIncludingTrailingWhitespace;
            FormattedText? unit = _unitText.Length > 0 ? MonitorDraw.Text(_unitText, _caption, Look.Tertiary, ppd) : null;
            if (unit is not null) endX += 3 + unit.WidthIncludingTrailingWhitespace;
            _textEndX = endX;
            _textKey = key;
            textDrawing = _text.Get(key, context =>
            {
                MonitorDraw.Baseline(context, figure, x, baseline);
                if (unit is not null) MonitorDraw.Baseline(context, unit, x + figure.WidthIncludingTrailingWhitespace + 3, baseline);
            });
        }
        else
        {
            textDrawing = _text.Get(key, static _ => { });
        }
        drawing.DrawDrawing(textDrawing);
        x = _textEndX;
        if (_compact)
        {
            // One line: the bar fills what the figures leave, with the commit charge as a thin line just under it, so it shows at
            // every size and not only where memory has a block of its own.
            double start = x + 10, available = w - start, width = available * (_compactBar ? .6 : 1);
            if (width > 16)
            {
                double top = Math.Round(line / 2 - 4);
                Bar(drawing, new Rect(start, top, width, 4), color, now);
                Commit(drawing, new Rect(start, top + 4 + 3, width, 2), now);
            }
            return;
        }
        double barTop = line + 6;
        double fullWidth = w * (_compactBar ? .6 : 1);
        Bar(drawing, new Rect(0, barTop, fullWidth, 5), color, now);
        Commit(drawing, new Rect(0, barTop + 5 + 5, fullWidth, 2), now);
    }

    // The commit charge as a thin line under the bar, as ftop draws swap.
    private void Commit(DrawingContext drawing, Rect r, double now)
    {
        if (_memory is null) return;
        drawing.DrawRoundedRectangle(UI.Brush(Look.Track), null, r, 1, 1);
        double share = Math.Clamp(_commit.At(now), 0, 1);
        if (share > 0) drawing.DrawRoundedRectangle(UI.Brush(Look.Secondary), null, new Rect(r.X, r.Y, Math.Max(2, r.Width * share), 2), 1, 1);
    }

    // The eased share in use as the dial shows it: in use, or free.
    private double Shown(double used) => _free ? 1 - Math.Clamp(used, 0, 1) : used;

    // The memory in use, then the cache in the same color, lighter, then the free rest. Showing what is free: the memory no app or
    // cache holds, then the cache, lighter, which together are the memory available.
    private void Bar(DrawingContext drawing, Rect r, string color, double now)
    {
        double radius = r.Height / 2;
        drawing.DrawRoundedRectangle(UI.Brush(Look.Track), null, r, radius, radius);
        if (_memory is null) return;
        if (_free)
        {
            double available = Shown(_used.At(now)) * r.Width, cache = Math.Min(available, Math.Clamp(_cached.At(now), 0, 1) * r.Width), open = available - cache;
            if (cache > 1) drawing.DrawRoundedRectangle(UI.Brush(MonitorDraw.Faint(color, .38)), null, new Rect(r.X, r.Y, Math.Max(r.Height, available), r.Height), radius, radius);
            if (open > 0) drawing.DrawRoundedRectangle(UI.Brush(color), null, new Rect(r.X, r.Y, Math.Max(r.Height, open), r.Height), radius, radius);
            return;
        }
        double used = Math.Clamp(_used.At(now), 0, 1) * r.Width, cached = Math.Clamp(_cached.At(now), 0, 1) * r.Width;
        if (cached > 1) drawing.DrawRoundedRectangle(UI.Brush(MonitorDraw.Faint(color, .38)), null, new Rect(r.X, r.Y, Math.Min(r.Width, used + cached), r.Height), radius, radius);
        if (used > 0) drawing.DrawRoundedRectangle(UI.Brush(color), null, new Rect(r.X, r.Y, Math.Max(r.Height, used), r.Height), radius, radius);
    }
}

// Download and upload: a badge with the arrow, the rate, and the last minute as a soft line, each scaled to its own highest
// reading: after the rate on a line (Lines, and Blocks too: a block of its own under the rate took twice the height for a line that
// says little more, and the core columns use it better), or not at all where both share a line with memory (Line).
internal sealed class NetworkBlock : RasterTextElement
{
    // The look of the panel this element is drawn in (PanelLook.Of); the main look outside a panel.
    private PanelLook Look => PanelLook.Of(this);
    private readonly MonitorColors _colors;
    private readonly MetricsMode _mode;
    private readonly double _body, _caption;
    // Which of the two rates the block shows (the table may choose one): one takes the whole width.
    private readonly bool _download, _upload;
    // With both shown: the upload at the left, as the table orders them.
    private readonly bool _uploadFirst;
    // A grid tile, which may be a quarter of the page wide: what it shows follows its width, not the rate of the moment (Half).
    private readonly bool _steady;
    private NetworkSample? _rates;
    private IReadOnlyList<double> _down = [], _up = [];
    private string _reason = "";
    private readonly DrawingCache<(IReadOnlyList<double>, double, double, string)> _downCurve = new(), _upCurve = new();
    private (double Ppd, string Primary, string Tertiary) _steadyKey;
    private double _steadyWidest;

    public NetworkBlock(MonitorColors colors, MetricsMode mode, double body, double caption, bool download = true, bool upload = true, bool uploadFirst = false, bool steady = false)
    {
        _colors = colors; _mode = mode == MetricsMode.Blocks ? MetricsMode.Lines : mode; _body = body; _caption = caption;
        _download = download || !upload; _upload = upload || !download; _uploadFirst = uploadFirst; _steady = steady;
        Height = ExpandedCards.LineHeight(body);
    }

    // For screen readers: "网络 · 下载 1.2 MB/s · 上传 85 KB/s".
    protected override AutomationPeer OnCreateAutomationPeer() => new DrawnPeer(this, AutomationControlType.Text, () => Loc.T("网络 · ", "Network · ") + DrawnPeer.FirstLine(ToolTip));

    public void Set(Reading<NetworkSample> reading, IReadOnlyList<double> down, IReadOnlyList<double> up)
    {
        _rates = reading.OrDefault; _reason = reading.HasValue ? "" : reading.Reason; _down = down; _up = up;
        // The traffic over the period chosen after each rate: "下载 1.2 MB/s，当天 2.31 GB".
        string Total(double? bytes, double estimate) => bytes is { } moved
            ? Loc.T("，", ", ") + TrafficPeriods.Name(_rates!.TotalPeriod) + " " + MonitorFormat.Traffic(moved, estimate > 0) : "";
        string? downText = _rates is { } d && _download ? Loc.T("下载 ", "Download ") + MonitorFormat.Rate(d.DownBytesPerSecond).Text + Total(d.DownTotalBytes, d.DownEstimateBytes) : null;
        string? upText = _rates is { } u && _upload ? Loc.T("上传 ", "Upload ") + MonitorFormat.Rate(u.UpBytesPerSecond).Text + Total(u.UpTotalBytes, u.UpEstimateBytes) : null;
        string tip = _rates is not null ? string.Join(" · ", (_uploadFirst ? new[] { upText, downText } : [downText, upText]).OfType<string>())
            : Loc.T("暂无读数：", "No reading: ") + _reason;
        if (_rates is { } n)
        {
            if (_download) tip += MonitorSpeech.Estimate(true, n.DownTotalBytes, n.DownEstimateBytes);
            if (_upload) tip += MonitorSpeech.Estimate(false, n.UpTotalBytes, n.UpEstimateBytes);
        }
        ToolTip = tip;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => new(0, Height);

    protected override void OnRender(DrawingContext drawing)
    {
        double w = ActualWidth, ppd = MonitorDraw.PixelsPerDip(this), line = ExpandedCards.LineHeight(_body), half = Math.Floor((w - 12) / 2);
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, ActualHeight));
        if (_download && _upload)
        {
            double downAt = _uploadFirst ? half + 12 : 0, upAt = _uploadFirst ? 0 : half + 12;
            Half(drawing, downAt, half, line, MonitorGlyph.Down, _rates?.DownBytesPerSecond, _rates?.DownTotalBytes, _down, _colors.Download, ppd, _downCurve);
            Half(drawing, upAt, half, line, MonitorGlyph.Up, _rates?.UpBytesPerSecond, _rates?.UpTotalBytes, _up, _colors.Upload, ppd, _upCurve);
        }
        else if (_download) Half(drawing, 0, w, line, MonitorGlyph.Down, _rates?.DownBytesPerSecond, _rates?.DownTotalBytes, _down, _colors.Download, ppd, _downCurve);
        else Half(drawing, 0, w, line, MonitorGlyph.Up, _rates?.UpBytesPerSecond, _rates?.UpTotalBytes, _up, _colors.Upload, ppd, _upCurve);
    }

    // total: the traffic over the period chosen (TrafficPeriods), at the end of the half in the caption's type where there is room for it (with
    // its label if that fits, else the figure alone), and the curve ends before it. Steady (a grid tile): the rate keeps the room of
    // its widest text and the curve comes before the total, which shows only where a curve still fits beside it, so a narrow tile
    // keeps its curve and nothing appears or goes as the rate changes.
    private void Half(DrawingContext drawing, double left, double width, double line, MonitorGlyph glyph, double? rate, double? total, IReadOnlyList<double> history, string color, double ppd,
        DrawingCache<(IReadOnlyList<double>, double, double, string)> cache)
    {
        double badge = Math.Round(_body + 5), baseline = Math.Round(line / 2 + _body * .38);
        // The arrow in the room a dial takes, as large against it as the collapsed strip draws it, so the figures line up with memory's.
        double arrow = Math.Round(badge * 9 / 16);
        MonitorDraw.Arrow(drawing, new Point(left + (badge - arrow) / 2, line / 2 - arrow / 2), arrow, Math.Max(1, arrow * .155), glyph, color);
        double x = left + badge + Math.Round(_body * .5);
        var q = rate is { } r ? MonitorFormat.Rate(r) : new MonitorFormat.Quantity("—", "");
        var number = MonitorDraw.Text(q.Number, _body + 1, Look.Primary, ppd, strong: true);
        MonitorDraw.BaselineKept(drawing, number, x, baseline);
        x += number.WidthIncludingTrailingWhitespace;
        if (q.Unit.Length > 0) { var unit = MonitorDraw.Text(q.Unit, _caption, Look.Tertiary, ppd); MonitorDraw.BaselineKept(drawing, unit, x + 3, baseline); x += 3 + unit.WidthIncludingTrailingWhitespace; }
        bool curve = _mode != MetricsMode.Line;
        if (_steady)
        {
            var skey = (ppd, Look.Primary, Look.Tertiary);
            if (skey != _steadyKey)
            {
                _steadyKey = skey;
                double w1 = MonitorDraw.Text("888", _body + 1, Look.Primary, ppd, strong: true).WidthIncludingTrailingWhitespace;
                double w2 = MonitorDraw.Text("88.8", _body + 1, Look.Primary, ppd, strong: true).WidthIncludingTrailingWhitespace;
                _steadyWidest = Math.Ceiling(Math.Max(w1, w2) + 3 + MonitorDraw.Text("MB/s", _caption, Look.Tertiary, ppd).WidthIncludingTrailingWhitespace);
            }
            x = Math.Max(x, left + badge + Math.Round(_body * .5) + _steadyWidest);
        }
        // Where the curve starts: after the rate, and no earlier than a set share of the half, so curves one above another line up.
        double start = Math.Max(x + 10, left + width * .45), reserved = 0;
        if (total is { } moved)
        {
            bool estimated = (glyph == MonitorGlyph.Down ? _rates?.DownEstimateBytes : _rates?.UpEstimateBytes) > 0;
            var figure = MonitorFormat.Traffic(moved, estimated);
            string prefix = TrafficPeriods.Name(_rates?.TotalPeriod ?? TrafficPeriod.Today) + " ";
            for (int pass = 0; pass < 2; pass++)
            {
                string label = pass == 0 ? prefix + figure : figure;
                var drawn = MonitorDraw.Text(label, _caption, Look.Tertiary, ppd);
                double drawnWidth = Math.Ceiling(drawn.WidthIncludingTrailingWhitespace);
                // Steady: the room is the widest figure's, so tiles of one width show the same parts and their curves end together.
                double room = _steady ? Math.Max(drawnWidth, Math.Ceiling(MonitorDraw.Text(pass == 0 ? prefix + "8.88 MB" : "8.88 MB", _caption, Look.Tertiary, ppd).WidthIncludingTrailingWhitespace)) : drawnWidth;
                if ((_steady && curve ? start + 24 : x) + 8 + room > left + width) continue;
                MonitorDraw.BaselineKept(drawing, drawn, left + width - drawnWidth, baseline);
                reserved = room + 8;
                break;
            }
        }
        if (!curve || history.Count < 3) return;
        // The sparkline takes the rest of the half after the rate, centred on the line and as tall as the power line's curve (a drive
        // line less 4), so the page's small curves are one size. Measured before a Rect is made: a Rect does not take a negative size,
        // and a narrow half leaves none.
        double areaWidth = left + width - reserved - start, areaHeight = Math.Min(line - 4, Math.Ceiling(_body * 1.5) - 4), areaTop = Math.Round((line - areaHeight) / 2);
        if (areaWidth >= 24 && areaHeight >= 6)
            MonitorDraw.Place(drawing, new Point(start, areaTop), cache.Get((history, areaWidth, areaHeight, color), context =>
                Sparkline(context, new Rect(0, 0, areaWidth, areaHeight), history, color)));
    }

    // The readings as a smooth line over a faint fill, newest at the right; scaled to the highest reading, at least 64 KB/s, so
    // an idle connection draws a flat line at the bottom rather than noise.
    private static void Sparkline(DrawingContext drawing, Rect area, IReadOnlyList<double> history, string color)
        => MonitorDraw.Sparkline(drawing, area, history, Math.Max(64_000, history.Max()), color, .16);


}

// The internal drives, an entry each (Storage.Rows) in lines tighter than the process list's rows (MonitorLayout.StorageRow), filled
// left to right in one or two columns, laid out as the network line above them: a box for each of the drive's letters in the room of
// a dial, its outline tracing the drive's busy share (MonitorDraw.DriveBox); what the drive reads and writes each second, each after
// an arrow on a line centred in a dial's room; a bar of its space in use (or free, DeckSettings.MonitorShowFree), a part for each
// volume as large as the volume; that share; and, where the page shows temperatures, the drive's temperature at the end. Shares and
// the temperature take their level's color at the warning and critical levels. The parts line up from entry to entry. A narrow cell
// leaves out, in turn, the wide spacing of the rates, the bar, the rates' long units ("110 MB/s" becomes "110M"), the temperature
// and the share: the temperature, a reading of its own, outlasts the bar, which only draws the share again; a cell too narrow for the rates even then (a grid tile a quarter of a small page wide) shows the share in their
// place, or the boxes alone. With more drives than places the last entry holds the others ("+2"), the busiest
// one's share and their rates summed, its bar a part for each drive. The tooltip lists each drive's space, temperature, rates and
// busy share (StorageTip). The bars ease to each reading, and the entries fade in when the first reading arrives; a rate not read
// yet shows a dash.
internal sealed class StorageBlock : RasterTextElement
{
    // The look of the panel this element is drawn in (PanelLook.Of); the main look outside a panel.
    private PanelLook Look => PanelLook.Of(this);
    // Between the columns.
    private const double ColumnGap = 20;
    private readonly MonitorColors _colors;
    private readonly double _body, _caption, _row, _baselineOffset;
    private readonly int _columns, _room;
    private readonly bool _free, _temperatures;
    private IReadOnlyList<StorageRow> _rows = [];
    // Each entry's bar, a part each.
    private Eased[][] _space = [];
    private Eased _shown;
    private readonly StorageTip _tip;

    // lines and columns: the places the page keeps for the drives; free: the entries show the space free in place of the space in use;
    // temperatures: the page shows temperatures, so an entry ends with its drive's where there is room.
    public StorageBlock(MonitorColors colors, double body, double caption, double row, int lines, int columns, bool free = false, bool alignCardBaseline = false, bool temperatures = false)
    {
        _colors = colors; _body = body; _caption = caption; _row = row; _columns = Math.Max(1, columns);
        _baselineOffset = body * (alignCardBaseline ? .38 : .36);
        _room = Math.Max(1, lines) * _columns; _free = free; _temperatures = temperatures;
        _tip = new StorageTip(free);
        Height = Math.Max(1, lines) * row;
        SnapsToDevicePixels = true;
        ToolTipOpening += (_, _) => _tip.EnsureBuilt();
    }

    // For screen readers: a list of the drives' entries, each read as its line shows it; the entries lie as OnRender places them,
    // filled left to right across the columns.
    protected override AutomationPeer OnCreateAutomationPeer() => new DrawnPeer(this, AutomationControlType.List, () => Loc.T("硬盘", "Drives"), parts: Parts);
    private IEnumerable<DrawnPart> Parts()
    {
        if (_shown.Target <= 0) yield break;
        double cell = Math.Floor((ActualWidth - ColumnGap * (_columns - 1)) / _columns);
        for (int i = 0; i < _rows.Count; i++)
            yield return new DrawnPart(i + " " + _rows[i].Label, Spoken(_rows[i]),
                new Rect(i % _columns * (cell + ColumnGap), i / _columns * _row, Math.Max(0, cell), _row));
    }
    // An entry as its line shows it: "C: D: · 利用率 12% · 读取 2.8 MB/s · 写入 1.0 MB/s · 已用 34% · 41°C", or "· 剩余 66%".
    private string Spoken(StorageRow row)
    {
        string text = row.Label;
        if (row.Activity is { } activity)
            text += $" · {Loc.T("利用率", "active")} {MonitorFormat.Percent(activity.Busy)}% · {Loc.T("读取", "read")} {MonitorFormat.Rate(activity.ReadBytesPerSecond).Text} · {Loc.T("写入", "write")} {MonitorFormat.Rate(activity.WriteBytesPerSecond).Text}";
        if (row.Total > 0) text += $" · {(_free ? Loc.T("剩余", "free") : Loc.T("已用", "used"))} {MonitorFormat.Percent(row.ShownFraction(_free))}%";
        if (_temperatures && Heat(row) is { } heat) text += $" · {Temperatures.Format(heat.Celsius)}°C";
        return text;
    }

    // An entry's boxes: one per letter of its drive ("C", "D"), or one for the others ("+2", "C +1").
    private static IEnumerable<string> Boxes(StorageRow row) =>
        row.Others ? [row.Label.Replace(":", "", StringComparison.Ordinal)] : row.Drives[0].Volumes.Select(volume => CompactSources.Tag(volume.Letter));
    // The parts of an entry's bar: its drive's volumes, or the drives it holds; each with its size and its share in use.
    private static IEnumerable<(ulong Total, double Used)> Segments(StorageRow row) =>
        row.Others ? row.Drives.Select(drive => (drive.Total, drive.UsedFraction)) : row.Drives[0].Volumes.Select(volume => (volume.Total, volume.UsedFraction));
    private static DiskTemperature? Heat(StorageRow row) => row.Temperature;

    public void Set(IReadOnlyList<StorageDrive> drives, bool motion)
    {
        var rows = Storage.Rows(drives, _room);
        // New entries start from an empty bar, so a first reading grows into place as the page's other values do.
        if (rows.Count != _space.Length) _space = new Eased[rows.Count][];
        bool moving = false;
        for (int i = 0; i < rows.Count; i++)
        {
            var parts = Segments(rows[i]).ToList();
            if (_space[i]?.Length != parts.Count) _space[i] = new Eased[parts.Count];
            for (int k = 0; k < parts.Count; k++) moving |= _space[i][k].Set(_free ? 1 - parts[k].Used : parts[k].Used, motion);
        }
        if (rows.Count > 0) _rows = rows;
        moving |= _shown.Set(rows.Count > 0 ? 1 : 0, motion);
        // One tooltip whose content follows the readings, so an open tooltip stays open and shows the new figures.
        _tip.Set(drives);
        ToolTip = rows.Count == 0 ? null : _tip.Tip;
        if (moving) Motion.Start(this, Step); else InvalidateVisual();
        // Once per reading, not per frame: the entries a screen reader lists are these.
        DrawnPeer.Refresh(this);
    }
    private bool Step(double now)
    {
        InvalidateVisual();
        if (_shown.Moving(now)) return true;
        foreach (var parts in _space) foreach (var part in parts ?? []) if (part.Moving(now)) return true;
        return false;
    }

    protected override Size MeasureOverride(Size availableSize) => new(0, Height);

    // What a line shows at its width (LineParts): the rates spaced as the network line's (Loose) or close to their arrows, with their long
    // units or one letter (Short), the bar, the share and the temperature; Rates off, no rates at all.
    private readonly record struct LineParts(bool Loose, bool Short, bool Bar, bool Share, bool Heat, bool Rates = true);

    private (double Ppd, string Primary) _metricsKey;
    private (double Full, double Brief, double Share, double Heat) _metrics;

    protected override void OnRender(DrawingContext drawing)
    {
        double now = Eased.Now, opacity = Math.Clamp(_shown.At(now), 0, 1);
        if (_rows.Count == 0 || opacity <= .001) return;
        double w = ActualWidth, ppd = MonitorDraw.PixelsPerDip(this);
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, ActualHeight));
        if (opacity < .999) drawing.PushOpacity(opacity);
        // As the network line: a dial's room (badge), the arrow in it, the figure half the type's size after it.
        double badge = Math.Round(_body + 5), arrow = Math.Round(badge * 9 / 16), after = Math.Round(_body * .5), figure = _body + 1;
        double boxHeight = Math.Round(_body * 1.25), stroke = _body * .135, letter = _body * .62, boxGap = Math.Round(_body / 4);
        double BoxesWidth(StorageRow row)
        {
            if (row.Others) return MonitorDraw.DriveBoxWidth(row.Label.Replace(":", "", StringComparison.Ordinal), boxHeight, stroke, letter, ppd);
            var vols = row.Drives[0].Volumes;
            double sum = 0;
            for (int k = 0; k < vols.Count; k++) sum += (k > 0 ? boxGap : 0) + MonitorDraw.DriveBoxWidth(CompactSources.Tag(vols[k].Letter), boxHeight, stroke, letter, ppd);
            return sum;
        }
        double maxBoxes = badge;
        bool anyHeat = false;
        for (int i = 0; i < _rows.Count; i++)
        {
            maxBoxes = Math.Max(maxBoxes, BoxesWidth(_rows[i]));
            if (_temperatures && Heat(_rows[i]) is not null) anyHeat = true;
        }
        double rates = maxBoxes + after;
        var mkey = (ppd, Look.Primary);
        if (mkey != _metricsKey)
        {
            double Wide(string text, bool strong = false, double? size = null) => MonitorDraw.Text(text, size ?? _caption, Look.Primary, ppd, strong).WidthIncludingTrailingWhitespace;
            double full = Math.Ceiling(Wide("999.9", true, figure) + 3 + Math.Max(Wide("KB/s"), Math.Max(Wide("MB/s"), Wide("GB/s"))));
            double brief = Math.Ceiling(Math.Max(Wide("999", true, figure), Math.Max(Wide("99.9", true, figure), Wide("9.99", true, figure))) + 1.5 + Math.Max(Wide("K"), Math.Max(Wide("M"), Wide("G"))));
            double shareW = Math.Ceiling(Wide("100%", true, _body)), heatW = Math.Ceiling(Wide("100", true, _body) + 2 + Wide("°C"));
            _metrics = (full, brief, shareW, heatW);
            _metricsKey = mkey;
        }
        var (fullWidth, briefWidth, share, heat) = _metrics;
        double Slot(LineParts layout) => (layout.Loose ? badge + after : arrow + 3) + (layout.Short ? briefWidth : fullWidth);
        double Between(LineParts layout) => layout.Loose ? Math.Round(_body) : Math.Round(_body * 2 / 3);
        double Need(LineParts layout) => rates + (layout.Rates ? 2 * Slot(layout) + Between(layout) : 0) + (layout.Bar ? Math.Round(_body) + BarLeast : 0)
            + (layout.Share ? after + share : 0) + (layout.Heat ? Math.Round(_body) + heat : 0);
        double cell = Math.Floor((w - ColumnGap * (_columns - 1)) / _columns);
        var shown = new LineParts(true, false, true, true, anyHeat);
        if (Need(shown) > cell) shown = shown with { Loose = false };
        if (Need(shown) > cell) shown = shown with { Bar = false };
        if (Need(shown) > cell) shown = shown with { Short = true };
        if (Need(shown) > cell) shown = shown with { Heat = false };
        if (Need(shown) > cell) shown = shown with { Share = false };
        if (Need(shown) > cell) shown = shown with { Rates = false, Share = true };
        if (Need(shown) > cell) shown = shown with { Share = false };
        for (int i = 0; i < _rows.Count; i++)
        {
            var row = _rows[i];
            double left = i % _columns * (cell + ColumnGap), top = i / _columns * _row, baseline = Math.Round(top + _row / 2 + _baselineOffset), middle = top + _row / 2;
            // The boxes: in the middle of a dial's room while every line has one box narrower than it; else every line's from its left,
            // so a line's first box stands under the line above's.
            double boxes = BoxesWidth(row), x = left + (maxBoxes <= badge ? (badge - boxes) / 2 : 0);
            var busy = row.Activity?.Busy;
            string busyColor = busy is { } b ? _colors.Level(ReadingLevels.OfShare(b), _colors.Storage) : Look.Tertiary;
            if (row.Others)
            {
                string text = row.Label.Replace(":", "", StringComparison.Ordinal);
                double width = MonitorDraw.DriveBoxWidth(text, boxHeight, stroke, letter, ppd);
                MonitorDraw.DriveBox(drawing, new Rect(x, middle - boxHeight / 2, width, boxHeight), stroke, letter, busy, busyColor, text, ppd, Look);
            }
            else
            {
                var vols = row.Drives[0].Volumes;
                for (int k = 0; k < vols.Count; k++)
                {
                    string text = CompactSources.Tag(vols[k].Letter);
                    double width = MonitorDraw.DriveBoxWidth(text, boxHeight, stroke, letter, ppd);
                    MonitorDraw.DriveBox(drawing, new Rect(x, middle - boxHeight / 2, width, boxHeight), stroke, letter, busy, busyColor, text, ppd, Look);
                    x += width + boxGap;
                }
            }
            double read = left + rates, write = read + Slot(shown) + Between(shown);
            if (shown.Rates)
            {
                Rate(drawing, read, middle, baseline, MonitorGlyph.DriveRead, _colors.Upload, row.Activity?.ReadBytesPerSecond, shown, badge, arrow, after, ppd);
                Rate(drawing, write, middle, baseline, MonitorGlyph.DriveWrite, _colors.Download, row.Activity?.WriteBytesPerSecond, shown, badge, arrow, after, ppd);
            }
            double end = left + cell;
            if (shown.Heat)
            {
                if (Heat(row) is { } disk)
                {
                    var unit = MonitorDraw.Text("°C", _caption, Look.Tertiary, ppd);
                    MonitorDraw.BaselineKept(drawing, unit, end - unit.WidthIncludingTrailingWhitespace, baseline);
                    var degrees = MonitorDraw.Text(Temperatures.Format(disk.Celsius), _body, _colors.Level(Temperatures.OfDisk(disk), Look.Primary), ppd, strong: true);
                    MonitorDraw.BaselineKept(drawing, degrees, end - unit.WidthIncludingTrailingWhitespace - 2 - degrees.WidthIncludingTrailingWhitespace, baseline);
                }
                end -= heat + Math.Round(_body);
            }
            if (shown.Share)
            {
                string text = row.Total > 0 ? MonitorFormat.Percent(row.ShownFraction(_free)) + "%" : "—";
                var drawn = MonitorDraw.Text(text, _body, _colors.Level(row.Level, Look.Primary), ppd, strong: true);
                MonitorDraw.BaselineKept(drawing, drawn, end - drawn.WidthIncludingTrailingWhitespace, baseline);
                end -= share + after;
            }
            if (shown.Bar)
            {
                double start = write + Slot(shown) + Math.Round(_body);
                Bar(drawing, new Rect(start, Math.Round(middle - 2), Math.Max(0, end - start), 4), row, i, now);
            }
        }
        if (opacity < .999) drawing.Pop();
    }
    // The bar's least length: shorter, it leaves the line.
    private const double BarLeast = 40;

    // A rate: its arrow in the room of a dial (or right before the figure on a narrow line), then the number as the page's figures and
    // the unit small and light on its baseline, "2.8 MB/s" or "110M"; a dash while there is no reading.
    private void Rate(DrawingContext drawing, double x, double middle, double baseline, MonitorGlyph glyph, string color, double? bytesPerSecond, LineParts layout,
        double badge, double arrow, double after, double ppd)
    {
        MonitorDraw.Arrow(drawing, new Point(layout.Loose ? x + (badge - arrow) / 2 : x, middle - arrow / 2), arrow, Math.Max(1, arrow * .155), glyph, color);
        x += layout.Loose ? badge + after : arrow + 3;
        if (bytesPerSecond is not { } value) { MonitorDraw.BaselineKept(drawing, MonitorDraw.Text("—", _body + 1, Look.Tertiary, ppd), x, baseline); return; }
        var quantity = layout.Short ? MonitorFormat.CompactRate(value) : MonitorFormat.Rate(value);
        var number = MonitorDraw.Text(quantity.Number, _body + 1, Look.Primary, ppd, strong: true);
        MonitorDraw.BaselineKept(drawing, number, x, baseline);
        MonitorDraw.BaselineKept(drawing, MonitorDraw.Text(quantity.Unit, _caption, Look.Tertiary, ppd), x + number.WidthIncludingTrailingWhitespace + (layout.Short ? 1.5 : 3), baseline);
    }

    // The space in use (or free), as memory's bar is drawn, a part for each volume (or drive), as long as its size, two apart.
    private void Bar(DrawingContext drawing, Rect r, StorageRow row, int index, double now)
    {
        int count = row.Others ? row.Drives.Count : row.Drives[0].Volumes.Count;
        if (count == 0 || r.Width <= 0) return;
        double total = 0;
        if (row.Others) for (int k = 0; k < count; k++) total += row.Drives[k].Total;
        else { var vols = row.Drives[0].Volumes; for (int k = 0; k < count; k++) total += vols[k].Total; }
        double radius = r.Height / 2, gap = 2, room = r.Width - gap * (count - 1), x = r.X;
        var trackBrush = UI.Brush(Look.Track);
        for (int k = 0; k < count; k++)
        {
            ulong partTotal; double partUsed;
            if (row.Others) { partTotal = row.Drives[k].Total; partUsed = row.Drives[k].UsedFraction; }
            else { var v = row.Drives[0].Volumes[k]; partTotal = v.Total; partUsed = v.UsedFraction; }
            double width = total > 0 ? room * partTotal / total : room / count;
            drawing.DrawRoundedRectangle(trackBrush, null, new Rect(x, r.Y, Math.Max(0, width), r.Height), radius, radius);
            var eased = index < _space.Length && _space[index] is { } shares && k < shares.Length ? shares[k].At(now) : _free ? 1 - partUsed : partUsed;
            double space = Math.Clamp(eased, 0, 1) * width;
            if (space > .5) drawing.DrawRoundedRectangle(UI.Brush(_colors.Level(ReadingLevels.OfShare(partUsed), _colors.Storage)), null, new Rect(x, r.Y, Math.Min(width, Math.Max(r.Height, space)), r.Height), radius, radius);
            x += width + gap;
        }
    }
}

// The storage block's tooltip: each drive in turn, its letters and model as a heading, then its figures in two aligned columns,
// a name in the secondary color and its value: the space in use (or free) with its share, each volume of a split drive under it,
// the temperature (with the level the drive warns at), what it reads and writes each second and its busy share. A figure the
// drive cannot have (a temperature from a hard disk, the rates of a volume spanning drives) is left out; one not read yet shows a
// dash. The content is made again only when a figure changes.
internal sealed class StorageTip
{
    private readonly bool _free;
    private string _key = "";
    private IReadOnlyList<StorageDrive> _drives = [];
    public ToolTip Tip { get; } = new();

    public StorageTip(bool free) => _free = free;

    private sealed record Line(string Name, string Value, bool Volume = false);

    public void Set(IReadOnlyList<StorageDrive> drives)
    {
        _drives = drives;
        if (Tip.IsOpen) EnsureBuilt();
    }

    public void EnsureBuilt()
    {
        var drives = _drives;
        var entries = drives.Select(drive => (Drive: drive, Lines: Lines(drive))).ToList();
        string key = string.Join("\n", entries.Select(entry => entry.Drive.Letters + entry.Drive.Model + string.Concat(entry.Lines.Select(line => "|" + line.Name + line.Value))));
        if (key == _key && Tip.Content is not null) return;
        _key = key;
        var stack = new StackPanel();
        for (int i = 0; i < entries.Count; i++)
        {
            var (drive, lines) = entries[i];
            var heading = new BrowserLabel { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, i == 0 ? 0 : 10, 0, 3) };
            heading.Inlines.Add(new System.Windows.Documents.Run(drive.Letters) { FontWeight = FontWeights.SemiBold });
            if (drive.Model.Length > 0)
            {
                var model = new System.Windows.Documents.Run("  " + drive.Model);
                model.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "PanelSecondary");
                heading.Inlines.Add(model);
            }
            stack.Children.Add(heading);
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            for (int k = 0; k < lines.Count; k++)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var line = lines[k];
                var name = new BrowserLabel { Text = line.Name, Margin = new Thickness(line.Volume ? 10 : 0, 0, 14, 0) };
                name.SetResourceReference(TextBlock.ForegroundProperty, line.Volume ? "PanelTertiary" : "PanelSecondary");
                var value = new BrowserLabel { Text = line.Value };
                if (line.Volume) value.SetResourceReference(TextBlock.ForegroundProperty, "PanelSecondary");
                Grid.SetRow(name, k); Grid.SetRow(value, k); Grid.SetColumn(value, 1);
                grid.Children.Add(name); grid.Children.Add(value);
            }
            stack.Children.Add(grid);
        }
        Tip.Content = stack;
    }

    private List<Line> Lines(StorageDrive drive)
    {
        var lines = new List<Line>(8);
        string spaceName = _free ? Loc.T("剩余空间", "Free") : Loc.T("已用空间", "Used");
        lines.Add(new Line(spaceName, Space(drive.Used, drive.Total, drive.UsedFraction)));
        if (drive.Volumes.Count > 1)
            foreach (var volume in drive.Volumes)
                lines.Add(new Line(volume.Letter + (volume.Label.Length > 0 ? " " + volume.Label : ""), Space(volume.Used, volume.Total, volume.UsedFraction), Volume: true));
        if (drive.Temperature is { } heat)
            lines.Add(new Line(Loc.T("温度", "Temperature"), Temperatures.Detail(heat.Celsius)
                + (heat.Warning is { } warning ? Loc.T($"（{Temperatures.Format(warning)}°C 时警告）", $" (warns at {Temperatures.Format(warning)}°C)") : "")));
        if (drive.Number >= 0)
        {
            var activity = drive.Activity;
            lines.Add(new Line(Loc.T("读取", "Read"), activity is null ? "—" : MonitorFormat.Rate(activity.ReadBytesPerSecond).Text));
            lines.Add(new Line(Loc.T("写入", "Write"), activity is null ? "—" : MonitorFormat.Rate(activity.WriteBytesPerSecond).Text));
            lines.Add(new Line(Loc.T("利用率", "Active time"), activity is null ? "—" : MonitorFormat.Percent(activity.Busy) + "%"));
        }
        return lines;
    }

    // "163 / 477 GB · 34%", or what is free: "314 / 477 GB · 66%".
    private string Space(ulong used, ulong total, double usedFraction)
    {
        var (shown, all, unit) = Storage.Sizes(_free ? total - Math.Min(used, total) : used, total);
        double share = total > 0 ? _free ? 1 - usedFraction : usedFraction : 0;
        return $"{shown} / {all} {unit} · {MonitorFormat.Percent(share)}%";
    }
}
