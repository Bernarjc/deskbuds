using CommunityToolkit.Mvvm.Input;
using DeskBuds.App.Pages;
using DeskBuds.App.Services;
using DeskBuds.App.ViewModels;
using H.NotifyIcon;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace DeskBuds.App;

public sealed partial class MainWindow : Window
{
    private static readonly Dictionary<string, Type> Pages = new()
    {
        ["overview"] = typeof(OverviewPage),
        ["sound"] = typeof(SoundPage),
        ["gestures"] = typeof(GesturesPage),
        ["device"] = typeof(DevicePage),
        ["automation"] = typeof(AutomationPage),
        ["lab"] = typeof(LabPage),
        ["about"] = typeof(AboutPage),
    };

    private readonly HotkeyService _hotkeys;
    private TrayFlyoutWindow? _trayFlyout;

    public MainWindow()
    {
        ToggleTrayFlyoutCommand = new RelayCommand(ToggleTrayFlyout);
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        // Correção: o upstream usava pixels físicos fixos; em telas com escala > 100% a janela ficava pequena.
        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96d;
        AppWindow.Resize(new SizeInt32((int)(1220 * Math.Max(1, scale)), (int)(820 * Math.Max(1, scale))));
        CenterOnScreen();
        AppWindow.Closing += AppWindow_Closing;

        ContentFrame.Navigate(typeof(OverviewPage));
        TrayIcon.ForceCreate(enablesEfficiencyMode: false);

        _hotkeys = new HotkeyService(WinRT.Interop.WindowNative.GetWindowHandle(this));
        ViewModel.HotkeysChanged += (_, _) => RegisterHotkeys();
        ViewModel.AlertRequested += (_, alert) => ShowTrayNotification(alert.Title, alert.Message);
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsConnected))
            {
                TryAskForRating();
            }
        };
        RegisterHotkeys();
    }

    public MainViewModel ViewModel => App.ViewModel;

    public IRelayCommand ToggleTrayFlyoutCommand { get; }

    public void NavigateTo(string tag)
    {
        var item = Navigation.MenuItems.Concat(Navigation.FooterMenuItems)
            .OfType<NavigationViewItem>()
            .FirstOrDefault(candidate => candidate.Tag as string == tag);
        if (item is not null)
        {
            Navigation.SelectedItem = item;
        }
    }

    public void ShowFromTray()
    {
        _trayFlyout?.Hide();
        AppWindow.IsShownInSwitchers = true;
        WindowExtensions.Show(this, disableEfficiencyMode: true);
        Activate();
        TryAskForRating();
    }

    private bool _ratingInProgress;

    /// <summary>
    /// Pede avaliação na Store uma única vez, depois de alguns dias de uso, e só com a janela
    /// aberta e o fone conectado: nunca interrompe quem está só na bandeja.
    /// </summary>
    private async void TryAskForRating()
    {
        if (_ratingInProgress || !AppPackage.IsPackaged || !ViewModel.IsRatingPromptDue || !AppWindow.IsVisible)
        {
            return;
        }

        _ratingInProgress = true;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4));
            if (ViewModel.IsRatingPromptDue && AppWindow.IsVisible &&
                await StoreRating.RequestAsync(WinRT.Interop.WindowNative.GetWindowHandle(this)))
            {
                ViewModel.MarkRatingPromptDone();
            }
        }
        finally
        {
            _ratingInProgress = false;
        }
    }

    public void StartHidden()
    {
        AppWindow.IsShownInSwitchers = false;
        WindowExtensions.Hide(this, enableEfficiencyMode: true);
    }

    public void DisposeTray()
    {
        _hotkeys.Dispose();
        _trayFlyout?.CloseForExit();
        TrayIcon.Dispose();
    }

    public void HideTrayFlyout() => _trayFlyout?.Hide();

    private void ShowTrayNotification(string title, string message)
    {
        try
        {
            TrayIcon.ShowNotification(title, message);
        }
        catch (Exception)
        {
            // Notificações desativadas no Windows: o aviso continua visível na barra do app.
            ViewModel.ShowNotice(title, message, InfoBarSeverity.Warning);
        }
    }

    private void RegisterHotkeys()
    {
        _hotkeys.UnregisterAll();
        var settings = ViewModel.Settings;
        var failures = new List<string>();
        if (settings.ToggleGameModeHotkey.Enabled &&
            !_hotkeys.Register(settings.ToggleGameModeHotkey.Modifiers, settings.ToggleGameModeHotkey.VirtualKey, ViewModel.ToggleGameModeFromHotkey))
        {
            failures.Add(ViewModel.GameModeHotkeyLabel);
        }

        if (settings.NextPresetHotkey.Enabled &&
            !_hotkeys.Register(settings.NextPresetHotkey.Modifiers, settings.NextPresetHotkey.VirtualKey, ViewModel.NextPresetFromHotkey))
        {
            failures.Add(ViewModel.PresetHotkeyLabel);
        }

        ViewModel.HotkeyStatus = failures.Count == 0
            ? Loc.T("Atalhos ativos funcionam mesmo com o app na bandeja.", "Active shortcuts work even with the app in the tray.")
            : Loc.T($"Outro programa já usa: {string.Join(", ", failures)}.", $"Another program already uses: {string.Join(", ", failures)}.");
    }

    private void Navigation_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem { Tag: string tag } && Pages.TryGetValue(tag, out var page) &&
            ContentFrame.CurrentSourcePageType != page)
        {
            ContentFrame.Navigate(page);
        }
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (App.IsExiting)
        {
            return;
        }

        // Fechar a janela mantém o app na bandeja, conectado ao fone.
        args.Cancel = true;
        AppWindow.IsShownInSwitchers = false;
        WindowExtensions.Hide(this, enableEfficiencyMode: true);
    }

    private void ToggleTrayFlyout()
    {
        _trayFlyout ??= new TrayFlyoutWindow();
        if (_trayFlyout.IsVisible)
        {
            _trayFlyout.Hide();
        }
        else
        {
            _trayFlyout.ShowNearNotificationArea();
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    private void CenterOnScreen()
    {
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        if (area is not null)
        {
            AppWindow.Move(new PointInt32(
                area.WorkArea.X + (area.WorkArea.Width - AppWindow.Size.Width) / 2,
                area.WorkArea.Y + (area.WorkArea.Height - AppWindow.Size.Height) / 2));
        }
    }
}
