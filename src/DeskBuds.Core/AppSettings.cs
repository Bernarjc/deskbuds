using System.Text.Json;
using System.Text.Json.Serialization;
using DeskBuds.Device;

namespace DeskBuds.Core;

/// <summary>Curva de EQ salva pelo usuário.</summary>
public sealed record SavedEqualizerCurve(string Name, double[] Gains);

/// <summary>
/// Botão personalizado que envia um quadro capturado do app oficial (ex.: "Localizar fone").
/// Só é executável com o modo avançado do laboratório ligado.
/// </summary>
public sealed record CustomAction(string Name, string FrameHex, string? Note = null);

public sealed record HotkeyBinding(bool Enabled, uint Modifiers, uint VirtualKey);

/// <summary>
/// Preferências locais. Tudo é guardado por identificador (índice de preset, ID de função,
/// minutos), nunca pelo texto exibido: trocar idioma ou rótulo não quebra o arquivo.
/// </summary>
public sealed class AppSettings
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    // Dispositivo
    public RememberedDevice? Device { get; set; }
    public bool AutoReconnect { get; set; } = true;

    /// <summary>Reaplica o perfil desejado ao conectar. Desligado por padrão: o fone já guarda
    /// as próprias configurações e o app não deve sobrescrever mudanças feitas pelo celular.</summary>
    public bool ReapplyOnConnect { get; set; }

    /// <summary>Permite usar recursos listados pelo catálogo que o fone não confirma por leitura.</summary>
    public bool AllowUnverifiedFeatures { get; set; }

    // Perfil desejado (usado só quando ReapplyOnConnect está ligado)
    public byte? EqualizerPreset { get; set; }
    public double[] CustomEqualizer { get; set; } = new double[10];
    public bool? GameMode { get; set; }
    public bool? SleepMode { get; set; }
    public byte? SoundBalance { get; set; }
    public Dictionary<byte, byte> KeyFunctions { get; set; } = [];

    // Biblioteca e laboratório
    public List<SavedEqualizerCurve> SavedCurves { get; set; } = [];
    public List<CustomAction> CustomActions { get; set; } = [];
    public bool LabAdvancedMode { get; set; }

    // Automação
    public int LowBatteryThreshold { get; set; } = 20;
    public bool LowBatteryAlerts { get; set; } = true;
    public bool AutoGameModeEnabled { get; set; }
    public List<string> GameProcesses { get; set; } = [];
    public HotkeyBinding ToggleGameModeHotkey { get; set; } = new(false, 0x0002 | 0x0001, 0x47); // Ctrl+Alt+G
    public HotkeyBinding NextPresetHotkey { get; set; } = new(false, 0x0002 | 0x0001, 0x45); // Ctrl+Alt+E
    public bool StartMinimized { get; set; } = true;

    /// <summary>Idioma da interface: auto (segue o Windows), pt ou en. Vale ao reiniciar o app.</summary>
    public string Language { get; set; } = Loc.Automatic;

    // Pedido de avaliação na Store (uma vez só, depois de alguns dias de uso real)
    public int ConnectedDays { get; set; }
    public string? LastConnectedDay { get; set; }
    public bool RatingPromptDone { get; set; }
}

/// <summary>
/// Quando pedir avaliação na Microsoft Store: só depois de o fone conectar em
/// <see cref="DaysBeforePrompt"/> dias diferentes, e uma única vez.
/// </summary>
public static class RatingPromptPolicy
{
    public const int DaysBeforePrompt = 5;

    /// <summary>Conta o dia de hoje como dia de uso. Devolve true se mudou algo (precisa salvar).</summary>
    public static bool RecordConnectedDay(AppSettings settings, DateOnly today)
    {
        var key = today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        if (settings.RatingPromptDone || settings.LastConnectedDay == key)
        {
            return false;
        }

        settings.LastConnectedDay = key;
        settings.ConnectedDays++;
        return true;
    }

    public static bool IsDue(AppSettings settings) =>
        !settings.RatingPromptDone && settings.ConnectedDays >= DaysBeforePrompt;
}

/// <summary>Guarda as preferências em JSON com gravação atômica e atraso para agrupar mudanças.</summary>
public sealed class SettingsStore : IDisposable
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;
    private readonly TimeSpan _debounce;
    private readonly Lock _gate = new();
    private Timer? _timer;
    private AppSettings? _pending;

    public SettingsStore(string? path = null, TimeSpan? debounce = null)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _path = path ?? Path.Combine(appData, "DeskBuds", "settings.json");
        _debounce = debounce ?? TimeSpan.FromMilliseconds(600);
        if (path is null)
        {
            MigrateFrom(Path.Combine(appData, "OpenQCY DeskBuds", "settings.json"));
        }
    }

    /// <summary>Copia as preferências da pasta usada antes da troca de nome do app.</summary>
    private void MigrateFrom(string legacyPath)
    {
        try
        {
            if (!File.Exists(_path) && File.Exists(legacyPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.Copy(legacyPath, _path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    public string FilePath => _path;

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return new AppSettings();
            }

            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_path), SerializerOptions);
            return Normalize(settings ?? new AppSettings());
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            TryBackupCorruptFile();
            return new AppSettings();
        }
    }

    /// <summary>Agenda a gravação; várias chamadas seguidas (ex.: arrastar um slider) viram uma.</summary>
    public void Save(AppSettings settings)
    {
        lock (_gate)
        {
            _pending = settings;
            _timer ??= new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
            _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
        }
    }

    public void Flush()
    {
        AppSettings? settings;
        lock (_gate)
        {
            settings = _pending;
            _pending = null;
        }

        if (settings is null)
        {
            return;
        }

        WriteNow(settings);
    }

    public void WriteNow(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(settings, SerializerOptions));
        File.Move(temporary, _path, overwrite: true);
    }

    public string Export(AppSettings settings) => JsonSerializer.Serialize(settings, SerializerOptions);

    public static AppSettings Import(string json) =>
        Normalize(JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions)
            ?? throw new JsonException(Loc.T("Arquivo vazio.", "Empty file.")));

    public void Dispose()
    {
        Flush();
        _timer?.Dispose();
    }

    internal static AppSettings Normalize(AppSettings settings)
    {
        settings.Version = AppSettings.CurrentVersion;
        settings.CustomEqualizer = settings.CustomEqualizer is { Length: 10 }
            ? settings.CustomEqualizer.Select(gain => Math.Clamp(double.IsFinite(gain) ? gain : 0, -6, 6)).ToArray()
            : new double[10];
        settings.LowBatteryThreshold = Math.Clamp(settings.LowBatteryThreshold, 5, 50);
        settings.SavedCurves = (settings.SavedCurves ?? [])
            .Where(curve => !string.IsNullOrWhiteSpace(curve.Name) && curve.Gains is { Length: 10 })
            .ToList();
        settings.CustomActions = (settings.CustomActions ?? [])
            .Where(action => !string.IsNullOrWhiteSpace(action.Name) && !string.IsNullOrWhiteSpace(action.FrameHex))
            .ToList();
        settings.GameProcesses = (settings.GameProcesses ?? [])
            .Select(name => name.Trim())
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        settings.KeyFunctions ??= [];
        settings.Language = settings.Language is Loc.Portuguese or Loc.English ? settings.Language : Loc.Automatic;
        return settings;
    }

    private void TryBackupCorruptFile()
    {
        try
        {
            if (File.Exists(_path))
            {
                File.Copy(_path, _path + $".corrompido-{DateTime.Now:yyyyMMddHHmmss}", overwrite: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
