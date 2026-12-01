using System.Windows;
using System.Windows.Controls;

namespace XpsManager.App;

public partial class AutomaticPanel : UserControl
{
    public AutomaticPanel() => InitializeComponent();
    AutomaticViewModel Model => (AutomaticViewModel)DataContext;
    void Toggle_Click(object sender, RoutedEventArgs e) => App.RunGuarded(() => Model.ToggleAsync(((CheckBox)sender).IsChecked == true));
    void Save_Click(object sender, RoutedEventArgs e) => App.RunGuarded(Model.SaveAsync);
    void Remove_Click(object sender, RoutedEventArgs e) => App.RunGuarded(Model.RemoveAsync);
    void Update_Click(object sender, RoutedEventArgs e) => App.RunGuarded(Model.UpdateAsync);
}
