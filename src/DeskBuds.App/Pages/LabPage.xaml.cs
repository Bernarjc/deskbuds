using DeskBuds.App.ViewModels;
using DeskBuds.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace DeskBuds.App.Pages;

public sealed partial class LabPage : Page
{
    public LabPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        ViewModel.Trace.CollectionChanged += (_, _) =>
        {
            if (ViewModel.Trace.Count > 0 && !ViewModel.TracePaused)
            {
                TraceList.ScrollIntoView(ViewModel.Trace[^1]);
            }
        };
    }

    public MainViewModel ViewModel => App.ViewModel;

    private static nint WindowHandle => WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);

    private async void RunAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: CustomAction action })
        {
            await ViewModel.RunCustomActionAsync(action);
        }
    }

    private void RemoveAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: CustomAction action })
        {
            ViewModel.RemoveCustomAction(action);
        }
    }

    private async void ExportTrace_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileSavePicker { SuggestedFileName = Loc.T($"deskbuds-protocolo-{DateTime.Now:yyyyMMdd-HHmm}", $"deskbuds-protocol-{DateTime.Now:yyyyMMdd-HHmm}") };
        picker.FileTypeChoices.Add(Loc.T("Texto", "Text"), [".txt"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
        var file = await picker.PickSaveFileAsync();
        if (file is not null)
        {
            await FileIO.WriteTextAsync(file, ViewModel.ExportTrace());
            ViewModel.ShowNotice(Loc.T("Registro exportado", "Log exported"), file.Path, InfoBarSeverity.Success);
        }
    }

    private async void LoadCapture_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
        var file = await picker.PickSingleFileAsync();
        if (file is not null)
        {
            ViewModel.LoadCapture(file.Path);
        }
    }
}
