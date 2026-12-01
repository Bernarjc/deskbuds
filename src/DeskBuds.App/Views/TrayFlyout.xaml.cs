using DeskBuds.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBuds.App.Views;

public sealed partial class TrayFlyout : UserControl
{
    public TrayFlyout()
    {
        InitializeComponent();
    }

    public MainViewModel ViewModel => App.ViewModel;

    private void Open_Click(object sender, RoutedEventArgs e) => App.ShowMainWindow();

    private void Exit_Click(object sender, RoutedEventArgs e) => App.ExitApplication();
}
