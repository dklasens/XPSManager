using System.Windows;
using System.Windows.Controls;

namespace XpsManager.App;

public partial class AutomationPanel : UserControl
{
    public AutomationPanel() => InitializeComponent();

    AutomationViewModel? Vm => DataContext as AutomationViewModel;

    void WindowsSettings_Click(object sender, RoutedEventArgs e) => AppTabViewModel.OpenUrl("ms-settings:powersleep");
    void NewCurve_Click(object sender, RoutedEventArgs e) => Vm?.NewCurve();
    void DeleteCurve_Click(object sender, RoutedEventArgs e) => Vm?.DeleteCurve();
    void SaveCurve_Click(object sender, RoutedEventArgs e) => Vm?.SaveCurve();
    void RevertCurve_Click(object sender, RoutedEventArgs e) => Vm?.RevertCurve();
    void ResetCurve_Click(object sender, RoutedEventArgs e) => Vm?.ResetCurve();
}
