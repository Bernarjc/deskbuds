using DeskBuds.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBuds.App.Pages;

public sealed partial class AutomationPage : Page
{
    public AutomationPage()
    {
        InitializeComponent();
    }

    public MainViewModel ViewModel => App.ViewModel;

    private void RunningApps_Opening(object sender, object e) => ViewModel.RefreshRunningAppsCommand.Execute(null);

    private void RunningApp_ItemClick(object sender, ItemClickEventArgs e) => ViewModel.AddGameProcess(e.ClickedItem as string);

    private void RemoveProcess_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string name })
        {
            ViewModel.RemoveGameProcess(name);
        }
    }
}
