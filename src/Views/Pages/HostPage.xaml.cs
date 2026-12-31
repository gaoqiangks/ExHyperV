using System.Windows;
using System.Windows.Controls;
using ExHyperV.ViewModels;

namespace ExHyperV.Views
{
    public partial class HostPage : Page
    {
        public HostPage()
        {
            InitializeComponent();
            this.DataContext = new HostPageViewModel();
        }

        private async void OnAdvancedLoaded(object sender, RoutedEventArgs e)
        {
            if (DataContext is HostPageViewModel viewModel)
                await viewModel.RefreshHostStartupPolicyAsync();
        }

        private void OpenAutoConnectSettings(object sender, RoutedEventArgs e) =>
            new AutoConnectSettingsWindow { Owner = Window.GetWindow(this) }.ShowDialog();

        private void OpenEnhancedSessionDisplaySettings(object sender, RoutedEventArgs e) =>
            new EnhancedSessionDisplaySettingsWindow { Owner = Window.GetWindow(this) }.ShowDialog();

        private void OnPreferencesLoaded(object sender, System.Windows.RoutedEventArgs e)
        {
            if (DataContext is HostPageViewModel viewModel)
                viewModel.Preferences.Reload();
        }
    }
}
