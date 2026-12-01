using DeskBuds.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace DeskBuds.App.Pages;

public sealed partial class DevicePage : Page
{
    public DevicePage()
    {
        InitializeComponent();
    }

    public MainViewModel ViewModel => App.ViewModel;

    private async void ResetDefaults_Click(object sender, RoutedEventArgs e)
    {
        if (await Confirm(
                "Restaurar configurações de fábrica?",
                "EQ, gestos e modos voltam ao padrão da QCY. Os pareamentos continuam. O fone pode reiniciar.",
                "Restaurar"))
        {
            ViewModel.ResetDefaults();
        }
    }

    private async void ClearPairing_Click(object sender, RoutedEventArgs e)
    {
        if (await Confirm(
                "Apagar todos os pareamentos?",
                "O fone esquece este PC, o celular e qualquer outro aparelho. Você precisará parear tudo de novo, inclusive o áudio no Windows.",
                "Apagar pareamentos"))
        {
            ViewModel.ClearPairing();
        }
    }

    private async Task<bool> Confirm(string title, string message, string action)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = action,
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileSavePicker { SuggestedFileName = "deskbuds-preferencias" };
        picker.FileTypeChoices.Add("JSON", [".json"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
        var file = await picker.PickSaveFileAsync();
        if (file is not null)
        {
            await FileIO.WriteTextAsync(file, ViewModel.ExportSettings());
            ViewModel.ShowNotice("Preferências exportadas", file.Path, InfoBarSeverity.Success);
        }
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".json");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
        var file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            return;
        }

        try
        {
            ViewModel.ImportSettings(await FileIO.ReadTextAsync(file));
        }
        catch (Exception exception)
        {
            ViewModel.ShowNotice("Importação falhou", exception.Message, InfoBarSeverity.Error);
        }
    }
}
