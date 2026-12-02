using System.Windows;
using System.Windows.Controls;
using XpsManager.Core;

namespace XpsManager.App;

public partial class AppPanel : UserControl
{
    public AppPanel() => InitializeComponent();

    AppTabViewModel? Vm => DataContext as AppTabViewModel;

    void CheckUpdates_Click(object sender, RoutedEventArgs e) { if (Vm is { } vm) App.RunGuarded(() => vm.Updates.CheckAsync()); }

    void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window) App.RunGuarded(window.InstallUpdateAsync);
    }

    void ReleaseNotes_Click(object sender, RoutedEventArgs e)
    {
        if (Vm?.Updates.Available is { } update) AppTabViewModel.OpenUrl(update.Page.AbsoluteUri);
    }

    void Diagnostics_Click(object sender, RoutedEventArgs e) { if (Vm is { } vm) App.RunGuarded(vm.SaveDiagnosticsAsync); }
    void Logs_Click(object sender, RoutedEventArgs e) => Vm?.OpenLogFolder();
    void Issues_Click(object sender, RoutedEventArgs e) => AppTabViewModel.OpenUrl($"https://github.com/{Updater.Repository}/issues/new/choose");
}
