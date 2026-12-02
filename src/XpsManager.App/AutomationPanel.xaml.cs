using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using XpsManager.Core;

namespace XpsManager.App;

public partial class AutomationPanel : UserControl
{
    public AutomationPanel() => InitializeComponent();

    int _shownIndex = -1;
    FanCurvePoint? _shownPoint;

    AutomationViewModel? Vm => DataContext as AutomationViewModel;

    void WindowsSettings_Click(object sender, RoutedEventArgs e) => AppTabViewModel.OpenUrl("ms-settings:powersleep");
    void NewCurve_Click(object sender, RoutedEventArgs e) => Vm?.NewCurve();
    void DeleteCurve_Click(object sender, RoutedEventArgs e) => Vm?.DeleteCurve();
    void SaveCurve_Click(object sender, RoutedEventArgs e) => Vm?.SaveCurve();
    void RevertCurve_Click(object sender, RoutedEventArgs e) => Vm?.RevertCurve();
    void ResetCurve_Click(object sender, RoutedEventArgs e) => Vm?.ResetCurve();

    // ---- The selected point's number fields

    void Editor_SelectionChanged(object? sender, EventArgs e)
    {
        if (PointLabel is null || PointTemp is null || PointRpm is null) return; // still loading
        var index = Editor.SelectedIndex;
        var has = index >= 0;
        PointLabel.Text = has ? $"POINT {index + 1}" : "POINT";
        PointTemp.IsEnabled = PointRpm.IsEnabled = has;
        if (!has) { PointTemp.Text = PointRpm.Text = ""; return; }
        var point = Editor.Points[index];
        // A different point (or one moved by the plot) always refreshes the fields, even mid-edit.
        var changed = index != _shownIndex || point != _shownPoint;
        _shownIndex = index;
        _shownPoint = point;
        if (changed || !PointTemp.IsKeyboardFocused) PointTemp.Text = point.TempC.ToString(CultureInfo.CurrentCulture);
        if (changed || !PointRpm.IsKeyboardFocused) PointRpm.Text = point.Rpm.ToString("N0", CultureInfo.CurrentCulture);
    }

    void PointField_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        CommitPoint();
        e.Handled = true;
    }

    void PointField_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => CommitPoint();

    void CommitPoint()
    {
        var index = Editor.SelectedIndex;
        if (index < 0 || index != _shownIndex) return;
        var point = Editor.Points[index];
        var temp = int.TryParse(PointTemp.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var t) ? t : point.TempC;
        var rpm = int.TryParse(PointRpm.Text, NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out var r) ? r : point.Rpm;
        if (temp == point.TempC && rpm == point.Rpm) return; // untouched: don't mark the curve edited
        Editor.MoveSelected(temp, rpm);
        // Show what the curve accepted: points stay ordered, non-decreasing and inside the fan's range.
        var applied = Editor.Points[Editor.SelectedIndex];
        PointTemp.Text = applied.TempC.ToString(CultureInfo.CurrentCulture);
        PointRpm.Text = applied.Rpm.ToString("N0", CultureInfo.CurrentCulture);
    }
}
