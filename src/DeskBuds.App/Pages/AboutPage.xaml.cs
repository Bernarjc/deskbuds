using System.Reflection;
using Microsoft.UI.Xaml.Controls;

namespace DeskBuds.App.Pages;

public sealed partial class AboutPage : Page
{
    public AboutPage()
    {
        InitializeComponent();
    }

    public string PixKey => "0252801f-b2cf-42b2-8a3b-722af75f9b57";

    private async void CopyPix_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(PixKey);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        CopyPixLabel.Text = "Copiada!";
        await Task.Delay(2000);
        CopyPixLabel.Text = "Copiar";
    }

    public string StoreText => Services.AppPackage.IsPackaged
        ? "Instalado pela Microsoft Store: as atualizações chegam sozinhas. Gostou? Uma avaliação na Store ajuda outras pessoas a encontrar o app."
        : "Você está usando a versão portátil (ZIP). Instale pela Microsoft Store para receber as atualizações automaticamente e ter o atalho no menu Iniciar.";

    public string StoreLinkText => Services.AppPackage.IsPackaged ? "Abrir na Store" : "Baixar na Microsoft Store";

    public string VersionText =>
        $"Versão {Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.1.0"} · .NET {Environment.Version}";
}
