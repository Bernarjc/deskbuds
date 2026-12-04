using System.Reflection;
using Microsoft.UI.Xaml.Controls;

namespace DeskBuds.App.Pages;

public sealed partial class AboutPage : Page
{
    public AboutPage()
    {
        InitializeComponent();
    }

    /// <summary>Pix só existe no Brasil: em inglês o card mostra apenas as outras formas de apoio.</summary>
    public Microsoft.UI.Xaml.Visibility PixVisibility =>
        Loc.IsEnglish ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

    public string PixKey => "0252801f-b2cf-42b2-8a3b-722af75f9b57";

    private async void CopyPix_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(PixKey);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        CopyPixLabel.Text = Loc.T("Copiada!", "Copied!");
        await Task.Delay(2000);
        CopyPixLabel.Text = Loc.T("Copiar", "Copy");
    }

    public string StoreText => Services.AppPackage.IsPackaged
        ? Loc.T("Instalado pela Microsoft Store: as atualizações chegam sozinhas. Gostou? Uma avaliação na Store ajuda outras pessoas a encontrar o app.",
            "Installed from the Microsoft Store: updates arrive on their own. Like it? A Store rating helps other people find the app.")
        : Loc.T("Você está usando a versão portátil (ZIP). Instale pela Microsoft Store para receber as atualizações automaticamente e ter o atalho no menu Iniciar.",
            "You are using the portable version (ZIP). Install from the Microsoft Store to get automatic updates and a Start menu shortcut.");

    public string StoreLinkText => Services.AppPackage.IsPackaged ? Loc.T("Abrir na Store", "Open in the Store") : Loc.T("Baixar na Microsoft Store", "Get it from the Microsoft Store");

    public string VersionText =>
        Loc.T("Versão ", "Version ") + $"{Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.1.0"} · .NET {Environment.Version}";
}
