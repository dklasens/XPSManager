using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace XpsManager.App;

public enum InfoSeverity { Info, Warning, Error }

/// <summary>
/// The one message area under the tabs: a severity icon, a title that starts with the severity word, one sentence
/// and optional actions. Its template lives in Themes/Controls.xaml. Text is always Ink; only the icon takes the
/// severity colour, so meaning never rests on colour alone.
/// </summary>
public sealed class InfoBar : Control
{
    public static readonly DependencyProperty SeverityProperty = DependencyProperty.Register(nameof(Severity), typeof(InfoSeverity), typeof(InfoBar),
        new PropertyMetadata(InfoSeverity.Info));
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(InfoBar),
        new PropertyMetadata(""));
    public static readonly DependencyProperty MessageProperty = DependencyProperty.Register(nameof(Message), typeof(string), typeof(InfoBar),
        new PropertyMetadata(""));
    public static readonly DependencyProperty ActionsProperty = DependencyProperty.Register(nameof(Actions), typeof(object), typeof(InfoBar),
        new PropertyMetadata(null));

    public InfoSeverity Severity { get => (InfoSeverity)GetValue(SeverityProperty); set => SetValue(SeverityProperty, value); }
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Message { get => (string)GetValue(MessageProperty); set => SetValue(MessageProperty, value); }
    public object? Actions { get => GetValue(ActionsProperty); set => SetValue(ActionsProperty, value); }
}

public readonly record struct TrendPoint(double SecondsAgo, double Value, bool BreakBefore);

/// <summary>A one-minute plot. Missing readings and pauses leave gaps.</summary>
public sealed class Sparkline : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(nameof(Values), typeof(IReadOnlyList<TrendPoint>), typeof(Sparkline),
        new FrameworkPropertyMetadata(Array.Empty<TrendPoint>(), FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(nameof(Stroke), typeof(Brush), typeof(Sparkline),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public const int WindowSeconds = 60;

    public Sparkline()
    {
        SetResourceReference(StrokeProperty, "Accent");
        SnapsToDevicePixels = true;
    }

    public IReadOnlyList<TrendPoint> Values { get => (IReadOnlyList<TrendPoint>)GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }
    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        var values = Values;
        if (values.Count < 2 || ActualWidth <= 0 || ActualHeight <= 0) return;
        double min = values.Min(v => v.Value), max = values.Max(v => v.Value);
        var span = max - min;
        if (span < 1e-6) { min -= 1; span = 2; }
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            for (var i = 0; i < values.Count; i++)
            {
                var sample = values[i];
                var p = new Point(ActualWidth * (1 - sample.SecondsAgo / WindowSeconds),
                    1 + (ActualHeight - 2) * (1 - (sample.Value - min) / span));
                if (i == 0 || sample.BreakBefore) g.BeginFigure(p, false, false); else g.LineTo(p, true, true);
            }
        }
        geometry.Freeze();
        dc.DrawGeometry(null, new Pen(Stroke, 1.5) { LineJoin = PenLineJoin.Round }, geometry);
    }
}

/// <summary>Minimal ICommand for InfoBar and flyout actions.</summary>
public sealed class RelayCommand(Action execute, Func<bool>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;
    public void Execute(object? parameter) => execute();
}

/// <summary>One InfoBar's worth of message, with up to two actions.</summary>
public sealed record Notice(InfoSeverity Severity, string Title, string Message,
    string? PrimaryText = null, ICommand? Primary = null, string? SecondaryText = null, ICommand? Secondary = null)
{
    public bool HasPrimary => Primary is not null;
    public bool HasSecondary => Secondary is not null;
}

/// <summary>The state line beside a section heading: "Writing…", "Verified in BIOS · 14:02", or a failure.</summary>
public sealed class SectionState : Observable
{
    string _text = "";
    SectionStateKind _kind;

    public string Text { get => _text; private set => Set(ref _text, value); }
    public SectionStateKind Kind { get => _kind; private set => Set(ref _kind, value); }

    public void Busy(string text = "Writing…") { Kind = SectionStateKind.Busy; Text = text; }
    public void Verified(string text = "Verified in BIOS") { Kind = SectionStateKind.Ok; Text = $"{text} · {DateTime.Now:HH:mm}"; }
    public void Show(string text) { Kind = SectionStateKind.Ok; Text = text; }
    public void Pending(string text) { Kind = SectionStateKind.Pending; Text = text; }
    public void Failed(string text = "Not changed") { Kind = SectionStateKind.Error; Text = text; }
    public void Clear() { Kind = SectionStateKind.Idle; Text = ""; }
}

public enum SectionStateKind { Idle, Busy, Ok, Pending, Error }

public sealed class InverseBoolToVisibilityConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        value is Visibility.Collapsed;
}

public sealed class NullToVisibilityConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        value is null || value is string { Length: 0 } ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}
