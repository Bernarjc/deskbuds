using DeskBuds.App.Services;
using DeskBuds.App.ViewModels;
using Microsoft.UI.Xaml;

namespace DeskBuds.App;

public partial class App : Application
{
    private static Mutex? _singleInstance;

    public App()
    {
        // Correção: iniciado pelo Windows (Run) ou por atalho, a pasta de trabalho não é a do app e
        // os ícones relativos não eram encontrados, deixando a janela invisível.
        Environment.CurrentDirectory = AppContext.BaseDirectory;
        InitializeComponent();
        UnhandledException += (_, args) =>
        {
            args.Handled = true;
            ViewModel.ShowNotice("Erro inesperado", args.Exception.Message, Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error);
        };
    }

    public static MainViewModel ViewModel { get; } = new();
    public static MainWindow MainWindow { get; private set; } = null!;
    public static bool IsExiting { get; private set; }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _singleInstance = new Mutex(true, @"Local\DeskBuds.App", out var createdNew);
        if (!createdNew)
        {
            // Já existe uma instância na bandeja: não abre uma segunda sessão Bluetooth.
            Exit();
            return;
        }

        MainWindow = new MainWindow();
        var startup = WindowsStartupService.IsStartupLaunch(Environment.GetCommandLineArgs());
        if (startup && ViewModel.Settings.StartMinimized)
        {
            MainWindow.StartHidden();
        }
        else
        {
            MainWindow.Activate();
        }

        _ = ViewModel.StartAsync(MainWindow.DispatcherQueue);
    }

    public static void ShowMainWindow() => MainWindow.ShowFromTray();

    public static async void ExitApplication()
    {
        IsExiting = true;
        MainWindow.DisposeTray();
        await ViewModel.DisposeAsync();
        MainWindow.Close();
        _singleInstance?.ReleaseMutex();
        Current.Exit();
    }
}
