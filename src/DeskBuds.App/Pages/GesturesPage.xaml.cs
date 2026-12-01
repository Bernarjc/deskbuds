using System.ComponentModel;
using DeskBuds.App.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace DeskBuds.App.Pages;

public sealed partial class GesturesPage : Page, INotifyPropertyChanged
{
    public GesturesPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.GesturesAvailable))
            {
                PropertyChanged?.Invoke(this, new(nameof(GestureOpacity)));
            }
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public MainViewModel ViewModel => App.ViewModel;

    public double GestureOpacity => ViewModel.GesturesAvailable ? 1 : 0.5;
}
