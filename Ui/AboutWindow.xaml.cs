// About dialog displaying app version and credit link.
using System.Diagnostics;
using System.Windows;
using System.Windows.Navigation;
using LocalAgenticHydra.Core;

namespace LocalAgenticHydra.Ui.Dialogs;

public partial class AboutWindow : Window
{
    public AboutWindow(Window owner)
    {
        InitializeComponent();
        Owner = owner;
        Icon = owner?.Icon;
        AboutVersion.Text = $"Version {AppPaths.AppVersion}";
    }

    private void CloseAbout_OnClick(object sender, RoutedEventArgs e) => Close();

    private void CreditLink_OnRequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }
}
