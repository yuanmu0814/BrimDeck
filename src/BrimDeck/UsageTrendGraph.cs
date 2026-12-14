using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using BrimDeck.Core;

namespace BrimDeck;

// One application's points (days or hours) in the usage trend, drawn in its colour.
internal sealed record UsageTrendSeries(string Name, string Color, IReadOnlyList<UsageTrendPoint> Points);

// Usage bars by day or by hour for the model-details page. Values are tokens or USD cost. With several applications each bar is
// their parts stacked in the order given, the first at the bottom; the tooltip names the day or hour and each application's amount.
internal sealed class UsageTrendGraph : RasterTextElement
{
    private PanelLook Look => PanelLook.Of(this);
    private readonly IReadOnlyList<UsageTrendSeries> _series;
    private readonly IReadOnlyList<UsageTrendPoint> _days;
    private readonly bool _cost, _hourly;
    private int _hot = -1;
    private readonly ToolTip _tip = new();
    private double _cachedWidth = -1, _cachedHeight = -1, _cachedPpd = -1;
    private int _cachedLook = -1;
    private Brush[] _cachedFills = [];
    private RectangleGeometry?[] _cachedClips = [];
    private List<(FormattedText Text, Point Position)> _cachedLabels = [];

    public UsageTrendGraph(IReadOnlyList<UsageTrendSeries> series, IReadOnlyList<UsageTrendPoint> totals, bool cost, bool hourly)
    {
        _series = series; _days = totals; _cost = cost; _hourly = hourly;
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        _tip.Placement = System.Windows.Controls.Primitives.PlacementMode.Mouse;
        _tip.PlacementTarget = this;
        Unloaded += (_, _) => _tip.IsOpen = false;
    }

    private string Amount(UsageTrendPoint day) => _cost
        ? UI.Cost(new CostSummary(day.Cost, day.Known ? 1 : 0, 0, day.Unpriced))
        : Loc.T($"{UI.Number(day.Tokens)} Token", $"{UI.Number(day.Tokens)} tokens");

    private UIElement TipContent(int index)
    {
        var day = _days[index];
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        void Line(string text, int column, int span = 1, TextAlignment alignment = TextAlignment.Left, double left = 0)
        {
            var block = new BrowserLabel { Text = text, TextAlignment = alignment, Margin = new Thickness(left, 0, 0, 0) };
            Grid.SetRow(block, grid.RowDefinitions.Count - 1); Grid.SetColumn(block, column); Grid.SetColumnSpan(block, span);
            grid.Children.Add(block);
        }
        void Row() => grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        string when = _hourly ? $"{day.Start.ToString("yyyy-MM-dd HH:00", CultureInfo.InvariantCulture)}–{day.Start.AddHours(1).ToString("HH:00", CultureInfo.InvariantCulture)}"
            : day.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        Row(); Line(when, 0, 3);
        if (_series.Count > 1)
        {
            // Listed top to bottom as the parts are stacked, the top part first.
            foreach (var series in _series.Reverse())
            {
                Row();
                var dot = new Ellipse { Width = 7, Height = 7, Fill = UI.Brush(series.Color), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
                Grid.SetRow(dot, grid.RowDefinitions.Count - 1); grid.Children.Add(dot);
                Line(series.Name, 1);
                Line(Amount(series.Points[index]), 2, alignment: TextAlignment.Right, left: 16);
            }
            Row(); Line(Loc.T("合计", "Total"), 0, 2); Line(Amount(day), 2, alignment: TextAlignment.Right, left: 16);
        }
        else { Row(); Line(Amount(day) + (_cost ? "" : $" ({day.Tokens:N0})"), 0, 3); }
        if (_cost && day.Unpriced > 0)
        {
            Row();
            Line(day.Cost == 0 ? Loc.T("未匹配到完整价格", "Prices could not be matched for every record")
                : Loc.T($"{day.Unpriced} 条记录未计价", Loc.Count(day.Unpriced, "record has", "records have") + " no price"), 0, 3);
        }
        return grid;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        int index = Hit(e.GetPosition(this).X);
        if (index == _hot) return;
        _hot = index;
        if (index < 0 || index >= _days.Count) { _tip.IsOpen = false; InvalidateVisual(); return; }
        _tip.Content = TipContent(index);
        _tip.IsOpen = true;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _hot = -1; _tip.IsOpen = false; InvalidateVisual();
    }

    private int Hit(double x)
    {
        if (_days.Count == 0 || ActualWidth <= 0) return -1;
        var (gap, bar) = Layout();
        if (bar <= 0) return -1;
        double at = Pad;
        for (int i = 0; i < _days.Count; i++)
        {
            if (x >= at && x < at + bar) return i;
            at += bar + gap;
        }
        return -1;
    }

    private const double Pad = UsageTrend.GraphPad, LabelBand = 16;
    private (double Gap, double Bar) Layout() => UsageTrend.Layout(_days.Count, ActualWidth);

    private void EnsureRenderCache(double width, double height, double gap, double bar, double pitch, double chartBottom, double chartHeight, double max)
    {
        double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        int lookGen = Look.Generation;
        if (_cachedWidth == width && _cachedHeight == height && _cachedPpd == ppd && _cachedLook == lookGen) return;
        _cachedWidth = width; _cachedHeight = height; _cachedPpd = ppd; _cachedLook = lookGen;

        _cachedFills = new Brush[_series.Count];
        for (int s = 0; s < _series.Count; s++) _cachedFills[s] = UI.Brush(_series[s].Color);

        _cachedClips = new RectangleGeometry?[_days.Count];
        for (int i = 0; i < _days.Count; i++)
        {
            double val = _cost ? (double)_days[i].Cost : _days[i].Tokens;
            if (_cost && _days[i].Unpriced > 0 && _days[i].Cost == 0 || val <= 0) continue;
            double h = Math.Max(2, chartHeight * (val / max));
            double top = Math.Round(chartBottom - h);
            var clip = new RectangleGeometry(new Rect(Pad + i * pitch, top, bar, chartBottom - top), 2, 2);
            clip.Freeze();
            _cachedClips[i] = clip;
        }

        _cachedLabels = [];
        var brush = UI.Brush(Look.Tertiary);
        var typeface = new Typeface(UI.PanelFont, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        bool severalDays = _days[^1].Start.Date > _days[0].Start.Date;
        int step = 1;
        string Text(int i)
        {
            var start = _days[i].Start;
            bool date = !_hourly || step >= 24 || severalDays && start.Hour == 0;
            return start.ToString(date ? "MM-dd" : "HH:00", CultureInfo.InvariantCulture);
        }
        FormattedText Label(int i) => new(Text(i), CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, 10, brush, ppd);
        step = UsageTrend.LabelStep(pitch, Label(_days.Count - 1).Width, _hourly);
        int first = _hourly ? (_days.Count - 1) / step * step : _days.Count - 1;
        double nextLeft = double.PositiveInfinity;
        for (int i = first; i >= 0; i -= step)
        {
            var text = Label(i);
            double left = Math.Round(Math.Clamp(Pad + i * pitch + (bar - text.Width) / 2, 0, Math.Max(0, width - text.Width)));
            if (left + text.Width + 4 > nextLeft) continue;
            _cachedLabels.Add((text, new Point(left, chartBottom + 2)));
            nextLeft = left;
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        // A transparent ground makes zero-height days and the gaps around the labels hit-testable.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (_days.Count == 0 || ActualWidth <= 0 || ActualHeight <= LabelBand) return;
        var (gap, bar) = Layout();
        double pitch = bar + gap;
        double chartTop = 2, chartBottom = ActualHeight - LabelBand, chartHeight = Math.Max(1, chartBottom - chartTop);
        double Value(UsageTrendPoint day) => _cost ? (double)day.Cost : day.Tokens;
        double max = 0;
        for (int i = 0; i < _days.Count; i++) { double v = Value(_days[i]); if (v > max) max = v; }
        if (max <= 0) max = 1;
        EnsureRenderCache(ActualWidth, ActualHeight, gap, bar, pitch, chartBottom, chartHeight, max);
        var fills = _cachedFills;
        for (int i = 0; i < _days.Count; i++)
        {
            var day = _days[i];
            double x = Pad + i * pitch;
            // While a day is under the pointer the others step back.
            bool faded = _hot >= 0 && i != _hot;
            if (faded) dc.PushOpacity(0.5);
            if (_cost && day.Unpriced > 0 && day.Cost == 0)
            {
                // No price for any record that day: a low mark in the colour of the first application with unpriced records.
                int first = 0;
                for (int s = 0; s < _series.Count; s++) if (_series[s].Points[i].Unpriced > 0) { first = s; break; }
                dc.PushOpacity(0.45);
                dc.DrawRoundedRectangle(fills[first], null, new Rect(x, Math.Round(chartBottom - 2), bar, 2), 1, 1);
                dc.Pop();
            }
            else if (Value(day) is var totalVal && totalVal > 0 && _cachedClips[i] is { } clip)
            {
                double height = Math.Max(2, chartHeight * (totalVal / max));
                double top = Math.Round(chartBottom - height);
                // The parts are cut from one rounded bar, each from the rounded edge of the sum below it, so they meet without seams.
                dc.PushClip(clip);
                double below = 0;
                for (int s = 0; s < _series.Count; s++)
                {
                    double value = Value(_series[s].Points[i]);
                    if (value <= 0) continue;
                    double lower = Math.Round(chartBottom - height * below / totalVal);
                    below += value;
                    double upper = s == _series.Count - 1 ? top : Math.Round(chartBottom - height * below / totalVal);
                    if (lower > upper) dc.DrawRectangle(fills[s], null, new Rect(x, upper, bar, lower - upper));
                }
                dc.Pop();
            }
            if (faded) dc.Pop();
        }
        for (int i = 0; i < _cachedLabels.Count; i++) GlyphPaint.Draw(dc, _cachedLabels[i].Text, _cachedLabels[i].Position, this);
    }
}
