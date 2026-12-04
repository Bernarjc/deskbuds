using System.ComponentModel;
using DeskBuds.App.ViewModels;
using DeskBuds.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBuds.App.Pages;

public sealed partial class SoundPage : Page, INotifyPropertyChanged
{
    public SoundPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        ViewModel.SavedCurves.CollectionChanged += (_, _) => PropertyChanged?.Invoke(this, new(nameof(HasNoSavedCurves)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public MainViewModel ViewModel => App.ViewModel;

    public bool HasNoSavedCurves => ViewModel.SavedCurves.Count == 0;

    private void LoadCurve_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SavedEqualizerCurve curve })
        {
            ViewModel.LoadCurve(curve);
        }
    }

    private void DeleteCurve_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SavedEqualizerCurve curve })
        {
            ViewModel.DeleteCurve(curve);
        }
    }

    private async void SaveCurve_Click(object sender, RoutedEventArgs e)
    {
        var input = new TextBox { PlaceholderText = Loc.T("Ex.: Podcast no trabalho", "E.g. Podcast at work"), MaxLength = 40 };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Loc.T("Salvar curva atual", "Save current curve"),
            Content = input,
            PrimaryButtonText = Loc.T("Salvar", "Save"),
            CloseButtonText = Loc.T("Cancelar", "Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            ViewModel.SaveCurrentCurve(input.Text);
        }
    }
}
