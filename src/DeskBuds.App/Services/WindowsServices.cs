using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Windows.AppLifecycle;
using Windows.ApplicationModel;

namespace DeskBuds.App.Services;

/// <summary>Diz se o app roda como pacote MSIX (versão da Microsoft Store).</summary>
public static partial class AppPackage
{
    private const int AppModelErrorNoPackage = 15700;

    public static bool IsPackaged { get; } = DetectPackaged();

    private static bool DetectPackaged()
    {
        var length = 0;
        return GetCurrentPackageFullName(ref length, null) != AppModelErrorNoPackage;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, char[]? packageFullName);
}

/// <summary>
/// Início com o Windows: chave Run do usuário na versão portátil (sem administrador) e
/// StartupTask do pacote na versão da Store, onde a chave Run não vale.
/// </summary>
public sealed class WindowsStartupService
{
    public const string StartupArgument = "--startup";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "DeskBuds";
    private const string StartupTaskId = "DeskBudsStartup";

    /// <summary>Nome usado antes da troca de marca; a entrada antiga aponta para um .exe que não existe mais.</summary>
    private const string LegacyRunValueName = "OpenQCY DeskBuds";

    /// <summary>Remove a entrada de inicialização antiga e, se ela existia, recria com o nome novo.</summary>
    public void MigrateLegacyEntry()
    {
        if (AppPackage.IsPackaged)
        {
            return;
        }

        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        if (key?.GetValue(LegacyRunValueName) is null)
        {
            return;
        }

        key.DeleteValue(LegacyRunValueName, throwOnMissingValue: false);
        key.SetValue(RunValueName, BuildCommand(), RegistryValueKind.String);
    }

    public async Task<bool> IsEnabledAsync()
    {
        if (AppPackage.IsPackaged)
        {
            var task = await StartupTask.GetAsync(StartupTaskId);
            return task.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
        }

        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return string.Equals(key?.GetValue(RunValueName) as string, BuildCommand(), StringComparison.OrdinalIgnoreCase);
    }

    /// <returns>O estado final (pode diferir do pedido se o usuário ou uma política bloquearem).</returns>
    public async Task<bool> SetEnabledAsync(bool enabled)
    {
        if (AppPackage.IsPackaged)
        {
            var task = await StartupTask.GetAsync(StartupTaskId);
            if (!enabled)
            {
                task.Disable();
                return false;
            }

            var state = await task.RequestEnableAsync();
            return state switch
            {
                StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy => true,
                StartupTaskState.DisabledByUser => throw new InvalidOperationException(
                    Loc.T("o início automático foi desligado em Configurações > Aplicativos > Inicialização; ative por lá.", "startup was turned off in Settings > Apps > Startup; turn it on there.")),
                StartupTaskState.DisabledByPolicy => throw new InvalidOperationException(
                    Loc.T("bloqueado por uma política do Windows.", "blocked by a Windows policy.")),
                _ => false,
            };
        }

        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
            ?? throw new InvalidOperationException(Loc.T("Não foi possível abrir as configurações de inicialização do Windows.", "Could not open the Windows startup settings."));
        if (enabled)
        {
            key.SetValue(RunValueName, BuildCommand(), RegistryValueKind.String);
        }
        else
        {
            key.DeleteValue(RunValueName, throwOnMissingValue: false);
        }

        return enabled;
    }

    /// <summary>Versão portátil: argumento --startup. Versão da Store: ativação pelo StartupTask.</summary>
    public static bool IsStartupLaunch(IEnumerable<string> arguments)
    {
        if (arguments.Skip(1).Any(argument => string.Equals(argument, StartupArgument, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (!AppPackage.IsPackaged)
        {
            return false;
        }

        try
        {
            var activation = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
            return activation.Kind == ExtendedActivationKind.StartupTask;
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException)
        {
            return false;
        }
    }

    private static string BuildCommand()
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException(Loc.T("Caminho do executável indisponível.", "Executable path unavailable."));
        if (path.Contains('"'))
        {
            throw new InvalidOperationException(Loc.T("O caminho do app contém aspas.", "The app path contains quotes."));
        }

        return $"\"{path}\" {StartupArgument}";
    }
}

/// <summary>
/// Atalhos globais (RegisterHotKey) recebidos pela janela principal, mesmo oculta na bandeja.
/// </summary>
public sealed partial class HotkeyService : IDisposable
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;
    private const uint WmHotkey = 0x0312;
    private const nuint SubclassId = 0xDE5B;

    private readonly nint _window;
    private readonly Dictionary<int, Action> _handlers = [];
    private readonly SubclassProc _procedure;
    private int _nextId = 0x5100;
    private bool _installed;

    public HotkeyService(nint window)
    {
        _window = window;
        _procedure = WindowProcedure;
    }

    /// <returns>false se outro programa já usa a combinação.</returns>
    public bool Register(uint modifiers, uint virtualKey, Action handler)
    {
        if (!_installed)
        {
            _installed = SetWindowSubclass(_window, _procedure, SubclassId, 0);
        }

        var id = _nextId++;
        if (!RegisterHotKey(_window, id, modifiers | ModNoRepeat, virtualKey))
        {
            return false;
        }

        _handlers[id] = handler;
        return true;
    }

    public void UnregisterAll()
    {
        foreach (var id in _handlers.Keys)
        {
            UnregisterHotKey(_window, id);
        }

        _handlers.Clear();
    }

    public static string Describe(uint modifiers, uint virtualKey)
    {
        var parts = new List<string>();
        if ((modifiers & ModControl) != 0) parts.Add("Ctrl");
        if ((modifiers & ModAlt) != 0) parts.Add("Alt");
        if ((modifiers & ModShift) != 0) parts.Add("Shift");
        if ((modifiers & ModWin) != 0) parts.Add("Win");
        parts.Add(((char)virtualKey).ToString());
        return string.Join(" + ", parts);
    }

    public void Dispose()
    {
        UnregisterAll();
        if (_installed)
        {
            RemoveWindowSubclass(_window, _procedure, SubclassId);
            _installed = false;
        }
    }

    private nint WindowProcedure(nint window, uint message, nint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == WmHotkey && _handlers.TryGetValue((int)wParam, out var handler))
        {
            handler();
            return 0;
        }

        return DefSubclassProc(window, message, wParam, lParam);
    }

    private delegate nint SubclassProc(nint window, uint message, nint wParam, nint lParam, nuint id, nuint data);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint window, int id);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint window, SubclassProc procedure, nuint id, nuint data);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint window, SubclassProc procedure, nuint id);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint window, uint message, nint wParam, nint lParam);
}

/// <summary>Nome do processo da janela em primeiro plano (para o modo jogo automático).</summary>
public static partial class ForegroundProcess
{
    public static string? GetName()
    {
        var window = GetForegroundWindow();
        if (window == 0)
        {
            return null;
        }

        _ = GetWindowThreadProcessId(window, out var processId);
        if (processId == 0 || processId == Environment.ProcessId)
        {
            return null;
        }

        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
}

/// <summary>Janela de avaliação da própria Microsoft Store (só na versão empacotada).</summary>
public static class StoreRating
{
    /// <returns>true se o pedido terminou (avaliou ou dispensou) e não deve ser repetido.</returns>
    public static async Task<bool> RequestAsync(nint window)
    {
        try
        {
            var context = Windows.Services.Store.StoreContext.GetDefault();
            WinRT.Interop.InitializeWithWindow.Initialize(context, window);
            var result = await context.RequestRateAndReviewAppAsync();
            // Sem rede: tenta de novo numa próxima conexão. Qualquer outro resultado encerra.
            return result.Status != Windows.Services.Store.StoreRateAndReviewStatus.NetworkError;
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
