using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using XpsManager.Core;

namespace XpsManager.App;

/// <summary>
/// Draws a fan curve (EC CPU °C against RPM) and lets the user drag its points. Double-click adds a point,
/// right-click removes one. Keyboard: Page Up/Down selects a point, arrows move it by 1 °C / 100 RPM.
/// Points stay ordered and non-decreasing, so whatever the user does the curve remains valid.
/// </summary>
public sealed class FanCurveEditor : FrameworkElement
{
    const double PadLeft = 44, PadRight = 12, PadTop = 10, PadBottom = 26, Hit = 9;
    const int TempMin = 30, TempMax = 95;
    const int RpmMin = 2500, RpmMax = 8500;

    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(nameof(Points),
        typeof(IReadOnlyList<FanCurvePoint>), typeof(FanCurveEditor),
        new FrameworkPropertyMetadata(Array.Empty<FanCurvePoint>(), FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty LiveTempProperty = DependencyProperty.Register(nameof(LiveTemp), typeof(int?), typeof(FanCurveEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LiveRpmProperty = DependencyProperty.Register(nameof(LiveRpm), typeof(int?), typeof(FanCurveEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<FanCurvePoint> Points { get => (IReadOnlyList<FanCurvePoint>)GetValue(PointsProperty); set => SetValue(PointsProperty, value); }
    public int? LiveTemp { get => (int?)GetValue(LiveTempProperty); set => SetValue(LiveTempProperty, value); }
    public int? LiveRpm { get => (int?)GetValue(LiveRpmProperty); set => SetValue(LiveRpmProperty, value); }

    int _selected = -1;
    int _dragging = -1;

    public FanCurveEditor()
    {
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
        Cursor = Cursors.Cross;
        AutomationProperties.SetName(this, "Fan curve editor");
        AutomationProperties.SetHelpText(this, "Page Up and Page Down select a point; arrow keys move it. Double-click adds a point; right-click removes one.");
        // Colours are read at render time, so repaint when the palette changes.
        Loaded += (_, _) => ThemeManager.Changed += InvalidateVisual;
        Unloaded += (_, _) => ThemeManager.Changed -= InvalidateVisual;
    }

    /// <summary>The selected point, or -1. The number fields under the plot follow it.</summary>
    public int SelectedIndex => _selected >= 0 && _selected < Points.Count ? _selected : -1;

    /// <summary>Raised when the selected point changes or moves.</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>Moves the selected point, keeping the curve ordered and non-decreasing.</summary>
    public void MoveSelected(int temp, int rpm)
    {
        if (SelectedIndex >= 0) Move(SelectedIndex, temp, rpm);
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property != PointsProperty) return;
        if (_selected >= Points.Count || (_selected < 0 && Points.Count > 0)) _selected = Points.Count > 0 ? 0 : -1;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    void Select(int index)
    {
        _selected = index;
        InvalidateVisual();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public string SelectedText => _selected >= 0 && _selected < Points.Count
        ? $"{Points[_selected].TempC} °C → {Points[_selected].Rpm:N0} RPM" : "";

    Rect Plot => new(PadLeft, PadTop, Math.Max(1, ActualWidth - PadLeft - PadRight), Math.Max(1, ActualHeight - PadTop - PadBottom));

    Point ToScreen(double temp, double rpm)
    {
        var r = Plot;
        return new Point(r.Left + (temp - TempMin) / (TempMax - TempMin) * r.Width,
                         r.Bottom - (rpm - RpmMin) / (RpmMax - RpmMin) * r.Height);
    }

    (int Temp, int Rpm) FromScreen(Point p)
    {
        var r = Plot;
        var temp = TempMin + (p.X - r.Left) / r.Width * (TempMax - TempMin);
        var rpm = RpmMin + (r.Bottom - p.Y) / r.Height * (RpmMax - RpmMin);
        return ((int)Math.Round(temp), FanCurve.Snap(rpm));
    }

    Brush Res(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    protected override void OnRender(DrawingContext dc)
    {
        var r = Plot;
        var rule = Res("Rule", Brushes.LightGray);
        var muted = Res("Muted", Brushes.Gray);
        var ink = Res("Ink", Brushes.Black);
        var accent = Res("Accent", Brushes.RoyalBlue);
        var warn = Res("Warn", Brushes.DarkOrange);
        var paper = Res("Paper", Brushes.White);
        var mono = TryFindResource("FontMono") as FontFamily ?? new FontFamily("Consolas");
        var typeface = new Typeface(mono, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var rulePen = new Pen(rule, 1);

        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // hit-testable background

        // Grid and axis labels.
        for (var t = 40; t <= 90; t += 10)
        {
            var x = ToScreen(t, RpmMin).X;
            dc.DrawLine(rulePen, new Point(x, r.Top), new Point(x, r.Bottom));
            Label(dc, $"{t}°", x, r.Bottom + 6, typeface, muted, dpi, center: true);
        }
        for (var rpm = 3000; rpm <= 8000; rpm += 1000)
        {
            var y = ToScreen(TempMin, rpm).Y;
            dc.DrawLine(rulePen, new Point(r.Left, y), new Point(r.Right, y));
            Label(dc, $"{rpm / 1000.0:0.#}k", r.Left - 8, y - 7, typeface, muted, dpi, rightAlign: true);
        }

        // BIOS-controlled region below the first point, and the critical band where the fans always run at full speed.
        var critical = ToScreen(FanCurveEngine.CriticalC, RpmMax).X;
        var fullY = ToScreen(FanCurveEngine.CriticalC, FanController.MaxTargetRpm).Y;
        var warnFill = warn.Clone(); warnFill.Opacity = 0.12; warnFill.Freeze();
        dc.DrawRectangle(warnFill, null, new Rect(critical, r.Top, Math.Max(0, r.Right - critical), r.Height));
        Label(dc, "MAX", critical + 4, fullY + 5, typeface, warn, dpi);

        var points = Points;
        if (points.Count > 0)
        {
            var start = ToScreen(points[0].TempC, RpmMin).X;
            var biosFill = muted.Clone(); biosFill.Opacity = 0.08; biosFill.Freeze();
            dc.DrawRectangle(biosFill, null, new Rect(r.Left, r.Top, Math.Max(0, start - r.Left), r.Height));
            if (start - r.Left > 60) Label(dc, "BIOS auto", r.Left + 6, r.Top + 2, typeface, muted, dpi);

            var geometry = new StreamGeometry();
            using (var g = geometry.Open())
            {
                g.BeginFigure(ToScreen(points[0].TempC, points[0].Rpm), false, false);
                foreach (var p in points.Skip(1)) g.LineTo(ToScreen(p.TempC, p.Rpm), true, false);
                g.LineTo(ToScreen(FanCurveEngine.CriticalC, points[^1].Rpm), true, false);
                // At the critical temperature the fans jump to full speed.
                var full = ToScreen(FanCurveEngine.CriticalC, FanController.MaxTargetRpm);
                g.LineTo(full, true, false);
                g.LineTo(new Point(r.Right, full.Y), true, false);
            }
            geometry.Freeze();
            dc.DrawGeometry(null, new Pen(ink, 1.5) { LineJoin = PenLineJoin.Round }, geometry);

            // Points are ruler squares, like the slider knob; the selected one fills with the accent.
            for (var i = 0; i < points.Count; i++)
            {
                var c = ToScreen(points[i].TempC, points[i].Rpm);
                var selected = i == _selected;
                var half = selected ? 5 : 4;
                dc.DrawRectangle(selected ? accent : paper, new Pen(selected ? accent : ink, 1.5), new Rect(c.X - half, c.Y - half, half * 2, half * 2));
            }
        }

        if (LiveTemp is { } liveTemp && liveTemp is > TempMin and < TempMax)
        {
            var x = ToScreen(liveTemp, RpmMin).X;
            dc.DrawLine(new Pen(accent, 1) { DashStyle = DashStyles.Dash }, new Point(x, r.Top), new Point(x, r.Bottom));
            if (LiveRpm is { } liveRpm && liveRpm >= RpmMin)
                dc.DrawEllipse(accent, null, ToScreen(liveTemp, Math.Min(liveRpm, RpmMax)), 4, 4);
            Label(dc, $"{liveTemp} °C", x + 4, r.Bottom - 16, typeface, accent, dpi);
        }

        if (IsKeyboardFocused)
            dc.DrawRectangle(null, new Pen(accent, 2), new Rect(1, 1, Math.Max(0, ActualWidth - 2), Math.Max(0, ActualHeight - 2)));
    }

    static void Label(DrawingContext dc, string text, double x, double y, Typeface typeface, Brush brush, double dpi,
        bool center = false, bool rightAlign = false)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 10, brush, dpi);
        if (center) x -= ft.Width / 2;
        if (rightAlign) x -= ft.Width;
        dc.DrawText(ft, new Point(x, y));
    }

    int HitTest(Point p)
    {
        var points = Points;
        for (var i = 0; i < points.Count; i++)
            if ((ToScreen(points[i].TempC, points[i].Rpm) - p).Length <= Hit) return i;
        return -1;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        var p = e.GetPosition(this);
        var hit = HitTest(p);
        if (e.ClickCount == 2 && hit < 0)
        {
            AddPoint(p);
        }
        else if (hit >= 0)
        {
            _dragging = hit;
            Select(hit);
            CaptureMouse();
        }
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        Cursor = _dragging >= 0 || HitTest(p) >= 0 ? Cursors.SizeAll : Cursors.Cross;
        if (_dragging < 0) return;
        var (temp, rpm) = FromScreen(p);
        Move(_dragging, temp, rpm);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        _dragging = -1;
        ReleaseMouseCapture();
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        Focus(); // commit any number field first, before the points change under it
        var hit = HitTest(e.GetPosition(this));
        if (hit >= 0 && Points.Count > FanCurve.MinPoints)
        {
            var list = Points.ToList();
            list.RemoveAt(hit);
            _selected = Math.Min(_selected, list.Count - 1);
            Commit(list);
        }
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (Points.Count == 0) return;
        if (_selected < 0) _selected = 0;
        var p = Points[_selected];
        switch (e.Key)
        {
            case Key.PageDown: Select((_selected + 1) % Points.Count); break;
            case Key.PageUp: Select((_selected - 1 + Points.Count) % Points.Count); break;
            case Key.Left: Move(_selected, p.TempC - 1, p.Rpm); break;
            case Key.Right: Move(_selected, p.TempC + 1, p.Rpm); break;
            case Key.Up: Move(_selected, p.TempC, p.Rpm + FanController.TargetRpmStep); break;
            case Key.Down: Move(_selected, p.TempC, p.Rpm - FanController.TargetRpmStep); break;
            case Key.Delete when Points.Count > FanCurve.MinPoints:
                var list = Points.ToList();
                list.RemoveAt(_selected);
                _selected = Math.Min(_selected, list.Count - 1);
                Commit(list);
                break;
            default: return;
        }
        e.Handled = true;
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnGotKeyboardFocus(e); InvalidateVisual(); }
    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnLostKeyboardFocus(e); InvalidateVisual(); }

    void AddPoint(Point p)
    {
        if (Points.Count >= FanCurve.MaxPoints) return;
        var (temp, rpm) = FromScreen(p);
        temp = Math.Clamp(temp, FanCurve.MinTempC, FanCurve.MaxTempC);
        if (Points.Any(x => x.TempC == temp)) return;
        var list = Points.Append(new FanCurvePoint(temp, rpm)).OrderBy(x => x.TempC).ToList();
        _selected = list.FindIndex(x => x.TempC == temp);
        // Keep RPM non-decreasing around the new point.
        var prev = _selected > 0 ? list[_selected - 1].Rpm : FanController.MinTargetRpm;
        var next = _selected < list.Count - 1 ? list[_selected + 1].Rpm : FanController.MaxTargetRpm;
        list[_selected] = list[_selected] with { Rpm = Math.Clamp(rpm, prev, next) };
        Commit(list);
    }

    void Move(int index, int temp, int rpm)
    {
        var list = Points.ToList();
        var minTemp = index > 0 ? list[index - 1].TempC + 1 : FanCurve.MinTempC;
        var maxTemp = index < list.Count - 1 ? list[index + 1].TempC - 1 : FanCurve.MaxTempC;
        var minRpm = index > 0 ? list[index - 1].Rpm : FanController.MinTargetRpm;
        var maxRpm = index < list.Count - 1 ? list[index + 1].Rpm : FanController.MaxTargetRpm;
        var moved = new FanCurvePoint(Math.Clamp(temp, minTemp, Math.Max(minTemp, maxTemp)), Math.Clamp(FanCurve.Snap(rpm), minRpm, Math.Max(minRpm, maxRpm)));
        if (moved == list[index]) return;
        list[index] = moved;
        Commit(list);
    }

    void Commit(List<FanCurvePoint> list)
    {
        SetCurrentValue(PointsProperty, list.ToArray());
        RaiseEvent(new RoutedEventArgs(EditedEvent, this));
        InvalidateVisual();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public static readonly RoutedEvent EditedEvent = EventManager.RegisterRoutedEvent(nameof(Edited), RoutingStrategy.Bubble,
        typeof(RoutedEventHandler), typeof(FanCurveEditor));

    public event RoutedEventHandler Edited { add => AddHandler(EditedEvent, value); remove => RemoveHandler(EditedEvent, value); }
}
