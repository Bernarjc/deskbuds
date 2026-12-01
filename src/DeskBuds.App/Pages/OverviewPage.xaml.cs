using System.ComponentModel;
using DeskBuds.App.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace DeskBuds.App.Pages;

public sealed partial class OverviewPage : Page, INotifyPropertyChanged
{
    public OverviewPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required; // assina eventos uma única vez
        ViewModel.Candidates.CollectionChanged += (_, _) => PropertyChanged?.Invoke(this, new(nameof(HasCandidatesOrScanning)));
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.IsScanning))
            {
                PropertyChanged?.Invoke(this, new(nameof(HasCandidatesOrScanning)));
            }
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public MainViewModel ViewModel => App.ViewModel;

    public bool HasCandidatesOrScanning => ViewModel.IsScanning || ViewModel.Candidates.Count > 0;

    private async void Candidate_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CandidateItem item)
        {
            await ViewModel.ConnectToCandidateAsync(item);
        }
    }
}
