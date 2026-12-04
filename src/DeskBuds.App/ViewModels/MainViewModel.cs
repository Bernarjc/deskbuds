using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeskBuds.App.Services;
using DeskBuds.Bluetooth;
using DeskBuds.Core;
using DeskBuds.Device;
using DeskBuds.Protocol;
using DeskBuds.Protocol.Capture;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace DeskBuds.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private const int MaxTraceLines = 500;

    private static readonly (string Label, ushort? Minutes)[] AutoPowerOffChoices =
    [
        ("Nunca", null), ("5 minutos", 5), ("10 minutos", 10), ("15 minutos", 15),
        ("30 minutos", 30), ("1 hora", 60), ("2 horas", 120),
    ];

    private readonly SettingsStore _store = new();
    private readonly AppSettings _settings;
    private readonly QcyConnectionManager _manager = new(new WindowsBluetoothTransport());
    private readonly WindowsStartupService _startup = new();
    private readonly BatteryAlertMonitor _batteryAlerts = new();
    private readonly AutoGameModeRule _gameRule = new();
    private readonly FindEarphoneService _finder = new();
    private DispatcherQueue? _dispatcher;
    private DispatcherQueueTimer? _batteryTimer;
    private DispatcherQueueTimer? _foregroundTimer;
    private IQcyDeviceClient? _client;
    private CancellationTokenSource? _balanceDebounce;
    private CancellationTokenSource? _gestureDebounce;
    private bool _syncing;
    private bool _started;
    private bool _windowsEstimate;

    public MainViewModel()
    {
        _settings = _store.Load();
        _syncing = true;
        try
        {
            AutoReconnect = _settings.AutoReconnect;
            ReapplyOnConnect = _settings.ReapplyOnConnect;
            AllowUnverifiedFeatures = _settings.AllowUnverifiedFeatures;
            LowBatteryAlerts = _settings.LowBatteryAlerts;
            LowBatteryThreshold = _settings.LowBatteryThreshold;
            AutoGameModeEnabled = _settings.AutoGameModeEnabled;
            HotkeyGameModeEnabled = _settings.ToggleGameModeHotkey.Enabled;
            HotkeyPresetEnabled = _settings.NextPresetHotkey.Enabled;
            LabAdvancedMode = _settings.LabAdvancedMode;
            StartMinimized = _settings.StartMinimized;
            try
            {
                _startup.MigrateLegacyEntry();
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or System.Security.SecurityException or InvalidOperationException)
            {
            }

            foreach (var process in _settings.GameProcesses) GameProcesses.Add(process);
            foreach (var curve in _settings.SavedCurves) SavedCurves.Add(curve);
            foreach (var action in _settings.CustomActions) CustomActions.Add(action);
            foreach (var choice in AutoPowerOffChoices) AutoPowerOffOptions.Add(choice.Label);
            DeviceTitle = _settings.Device?.Name ?? QcyProductCatalog.QcyBuds.Name;
            BuildEqualizerLayout(QcyProductCatalog.QcyBuds, null);
        }
        finally
        {
            _syncing = false;
        }

        _ = RefreshStartupStateAsync();
        _manager.Remembered = _settings.Device;
        _manager.StatusChanged += (_, message) => OnUi(() => StatusMessage = message);
        _manager.ClientChanged += (_, client) => OnUi(() => AttachClient(client));
        _manager.DeviceRemembered += (_, device) => OnUi(() => { _settings.Device = device; Persist(); });
        _manager.ProtocolTrace += (_, entry) => OnUi(() => AddTrace(entry));
        _manager.WindowsBatteryFound += (_, estimate) => OnUi(() => ApplyWindowsEstimate(estimate));
        _manager.CandidateSeen += (_, candidate) => OnUi(() => ApplyAdvertisement(candidate));
        _batteryAlerts.Threshold = _settings.LowBatteryThreshold;
        _gameRule.Processes = GameProcesses;
    }

    /// <summary>Pedido para mostrar um aviso do Windows (bandeja).</summary>
    public event EventHandler<(string Title, string Message)>? AlertRequested;

    /// <summary>As preferências de atalhos mudaram e a janela deve registrá-los de novo.</summary>
    public event EventHandler? HotkeysChanged;

    public AppSettings Settings => _settings;

    // ---------------- Conexão e visão geral ----------------

    [ObservableProperty] public partial bool IsConnected { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string DeviceTitle { get; set; } = "QCY Buds";
    [ObservableProperty] public partial string ProductName { get; set; } = "QCY Buds";
    [ObservableProperty] public partial string ConnectionText { get; set; } = "Desconectado";
    [ObservableProperty] public partial string StatusMessage { get; set; } = "Pronto para procurar o QCY Buds.";
    [ObservableProperty] public partial string FirmwareText { get; set; } = "—";
    [ObservableProperty] public partial double LeftBattery { get; set; }
    [ObservableProperty] public partial double RightBattery { get; set; }
    [ObservableProperty] public partial double CaseBattery { get; set; }
    [ObservableProperty] public partial string LeftBatteryText { get; set; } = "—";
    [ObservableProperty] public partial string RightBatteryText { get; set; } = "—";
    [ObservableProperty] public partial string CaseBatteryText { get; set; } = "—";
    [ObservableProperty] public partial string BatteryCaption { get; set; } = "Sem leitura ainda";
    [ObservableProperty] public partial string TrayToolTip { get; set; } = "DeskBuds";
    [ObservableProperty] public partial string CapabilitySummary { get; set; } = "Os recursos são detectados ao conectar.";
    [ObservableProperty] public partial bool NoticeOpen { get; set; }
    [ObservableProperty] public partial string NoticeTitle { get; set; } = string.Empty;
    [ObservableProperty] public partial string NoticeMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial InfoBarSeverity NoticeSeverity { get; set; }
    [ObservableProperty] public partial bool IsScanning { get; set; }

    public bool IsDisconnected => !IsConnected;

    public ObservableCollection<CandidateItem> Candidates { get; } = [];

    // ---------------- Som ----------------

    public ObservableCollection<string> PresetNames { get; } = [];
    public ObservableCollection<EqBandViewModel> EqBands { get; } = [];
    public ObservableCollection<SavedEqualizerCurve> SavedCurves { get; } = [];
    public IReadOnlyList<SavedEqualizerCurve> SuggestedCurves => Core.SuggestedCurves.All;

    [ObservableProperty] public partial int SelectedPresetIndex { get; set; } = -1;
    [ObservableProperty] public partial bool PresetsAvailable { get; set; }
    [ObservableProperty] public partial bool CustomEqAvailable { get; set; }
    [ObservableProperty] public partial bool CustomEqDirty { get; set; }
    [ObservableProperty] public partial string EqCaption { get; set; } = "Conecte o fone para ler o equalizador.";
    [ObservableProperty] public partial double Balance { get; set; } = 50;
    [ObservableProperty] public partial bool BalanceAvailable { get; set; }
    [ObservableProperty] public partial string BalanceText { get; set; } = "Centro";

    // ---------------- Controles ----------------

    public ObservableCollection<GestureRowViewModel> MusicGestures { get; } = [];
    public ObservableCollection<GestureRowViewModel> CallGestures { get; } = [];

    [ObservableProperty] public partial bool GesturesAvailable { get; set; }
    [ObservableProperty] public partial bool HasCallGestures { get; set; }
    [ObservableProperty] public partial string GestureCaption { get; set; } = "Os gestos aparecem aqui conforme o fone informa.";

    // ---------------- Dispositivo ----------------

    public ObservableCollection<string> AutoPowerOffOptions { get; } = [];

    [ObservableProperty] public partial bool GameMode { get; set; }
    [ObservableProperty] public partial bool GameModeAvailable { get; set; }
    [ObservableProperty] public partial bool SleepMode { get; set; }
    [ObservableProperty] public partial bool SleepModeAvailable { get; set; }
    [ObservableProperty] public partial int SelectedAutoPowerOffIndex { get; set; } = -1;
    [ObservableProperty] public partial bool AutoPowerOffAvailable { get; set; }
    [ObservableProperty] public partial string NewDeviceName { get; set; } = string.Empty;
    [ObservableProperty] public partial bool RenameAvailable { get; set; }
    [ObservableProperty] public partial bool ResetAvailable { get; set; }
    [ObservableProperty] public partial bool AutoReconnect { get; set; }
    [ObservableProperty] public partial bool ReapplyOnConnect { get; set; }
    [ObservableProperty] public partial bool AllowUnverifiedFeatures { get; set; }
    [ObservableProperty] public partial bool RunAtStartup { get; set; }
    [ObservableProperty] public partial bool StartMinimized { get; set; }

    // ---------------- Automação ----------------

    public ObservableCollection<string> GameProcesses { get; } = [];
    public ObservableCollection<string> RunningApps { get; } = [];

    [ObservableProperty] public partial bool LowBatteryAlerts { get; set; }
    [ObservableProperty] public partial double LowBatteryThreshold { get; set; }
    [ObservableProperty] public partial bool AutoGameModeEnabled { get; set; }
    [ObservableProperty] public partial string NewGameProcess { get; set; } = string.Empty;
    [ObservableProperty] public partial string ForegroundText { get; set; } = "—";
    [ObservableProperty] public partial bool HotkeyGameModeEnabled { get; set; }
    [ObservableProperty] public partial bool HotkeyPresetEnabled { get; set; }
    [ObservableProperty] public partial string HotkeyStatus { get; set; } = string.Empty;

    public string GameModeHotkeyLabel => HotkeyService.Describe(_settings.ToggleGameModeHotkey.Modifiers, _settings.ToggleGameModeHotkey.VirtualKey);
    public string PresetHotkeyLabel => HotkeyService.Describe(_settings.NextPresetHotkey.Modifiers, _settings.NextPresetHotkey.VirtualKey);

    // ---------------- Laboratório ----------------

    public ObservableCollection<TraceLine> Trace { get; } = [];
    public ObservableCollection<CustomAction> CustomActions { get; } = [];
    public ObservableCollection<string> CaptureLines { get; } = [];

    [ObservableProperty] public partial bool TracePaused { get; set; }
    [ObservableProperty] public partial bool LabAdvancedMode { get; set; }
    [ObservableProperty] public partial string QueryOpcodeText { get; set; } = "09";
    [ObservableProperty] public partial string RawFrameText { get; set; } = string.Empty;
    [ObservableProperty] public partial string LabResult { get; set; } = string.Empty;
    [ObservableProperty] public partial string CharacteristicsText { get; set; } = "Conecte o fone para listar as características do serviço A001.";
    [ObservableProperty] public partial string NewActionName { get; set; } = string.Empty;
    [ObservableProperty] public partial string NewActionFrame { get; set; } = string.Empty;
    [ObservableProperty] public partial string CaptureSummary { get; set; } = "Nenhuma captura carregada.";

    public string SafeQueryList => string.Join(" ", QcyOpcodes.SafeQueries.Order().Select(op => op.ToString("X2")));

    public string SettingsPath => _store.FilePath;

    // =====================================================================

    public async Task StartAsync(DispatcherQueue dispatcher)
    {
        if (_started)
        {
            return;
        }

        _started = true;
        _dispatcher = dispatcher;
        _batteryTimer = dispatcher.CreateTimer();
        _batteryTimer.Interval = TimeSpan.FromSeconds(60);
        _batteryTimer.Tick += async (_, _) => await RefreshBatteryQuietlyAsync();
        _batteryTimer.Start();

        _foregroundTimer = dispatcher.CreateTimer();
        _foregroundTimer.Interval = TimeSpan.FromSeconds(3);
        _foregroundTimer.Tick += async (_, _) => await EvaluateForegroundAsync();
        if (AutoGameModeEnabled)
        {
            _foregroundTimer.Start();
        }

        await ConnectAsync();
        if (AutoReconnect)
        {
            _manager.StartAutoReconnect();
        }
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ConnectionText = "Conectando…";
        try
        {
            await _manager.ConnectAutomaticallyAsync();
        }
        catch (Exception exception)
        {
            ConnectionText = "Desconectado";
            StatusMessage = Friendly(exception);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DisconnectAsync()
    {
        await _manager.DisconnectAsync();
        if (AutoReconnect)
        {
            // Desconectar manualmente pausa a reconexão até o próximo "Conectar".
            StatusMessage = "Desconectado. A reconexão automática volta quando você conectar de novo.";
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (_client is not { State.IsConnected: true } client)
        {
            await ConnectAsync();
            return;
        }

        IsBusy = true;
        try
        {
            await client.RefreshAsync();
            ShowNotice("Atualizado", "Estado relido do fone.", InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowNotice("Falha ao atualizar", Friendly(exception), InfoBarSeverity.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ScanDevicesAsync()
    {
        if (IsScanning)
        {
            return;
        }

        IsScanning = true;
        Candidates.Clear();
        try
        {
            StatusMessage = "Procurando fones QCY por 10 segundos… abra o estojo.";
            var found = await _manager.ScanAsync(TimeSpan.FromSeconds(10));
            foreach (var candidate in found)
            {
                Candidates.Add(new CandidateItem(candidate));
            }

            StatusMessage = found.Count == 0
                ? "Nenhum fone QCY anunciou. Abra o estojo perto do PC e tente de novo."
                : $"{found.Count} fone(s) QCY encontrado(s).";
        }
        catch (Exception exception)
        {
            StatusMessage = Friendly(exception);
        }
        finally
        {
            IsScanning = false;
        }
    }

    public async Task ConnectToCandidateAsync(CandidateItem item)
    {
        IsBusy = true;
        try
        {
            await _manager.ConnectToAsync(item.Candidate);
            if (AutoReconnect)
            {
                _manager.StartAutoReconnect();
            }
        }
        catch (Exception exception)
        {
            ShowNotice("Não conectou", Friendly(exception), InfoBarSeverity.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---------------- Estado do fone → tela ----------------

    private void AttachClient(IQcyDeviceClient? client)
    {
        if (_client is not null)
        {
            _client.StateChanged -= Client_StateChanged;
        }

        _client = client;
        if (client is null)
        {
            ApplyDisconnected();
            return;
        }

        client.StateChanged += Client_StateChanged;
        _batteryAlerts.Reset();
        BuildEqualizerLayout(client.State.Product, client.State.EqualizerCurve);
        ApplyState(client.State);
        CharacteristicsText = string.Join(Environment.NewLine, client.Characteristics.Select(info =>
            $"{QcyUuids.Describe(info.Uuid),-6} {(info.CanRead ? "leitura " : string.Empty)}{(info.CanWrite ? "escrita " : string.Empty)}{(info.CanNotify ? "notificação" : string.Empty)}"));

        if (ReapplyOnConnect)
        {
            _ = ReapplyProfileAsync(client);
        }
    }

    private void Client_StateChanged(object? sender, QcyDeviceState state) => OnUi(() =>
    {
        if (ReferenceEquals(sender, _client))
        {
            ApplyState(state);
        }
    });

    private void ApplyState(QcyDeviceState state)
    {
        var justConnected = state.IsConnected && !IsConnected;
        _syncing = true;
        try
        {
            IsConnected = state.IsConnected;
            if (justConnected && RatingPromptPolicy.RecordConnectedDay(_settings, DateOnly.FromDateTime(DateTime.Now)))
            {
                Persist();
            }

            OnPropertyChanged(nameof(IsDisconnected));
            ConnectionText = state.IsConnected ? "Conectado" : "Desconectado";
            ProductName = state.Product.Name;
            DeviceTitle = state.ReportedName ?? state.ConnectionName;
            FirmwareText = state.FirmwareVersion ?? "—";
            if (string.IsNullOrEmpty(NewDeviceName) && state.ReportedName is not null)
            {
                NewDeviceName = state.ReportedName;
            }

            if (state.Battery.HasAnyReading)
            {
                _windowsEstimate = false;
                ApplyBattery(state.Battery);
                BatteryCaption = state.BatteryUpdatedAt is DateTimeOffset at ? $"Lido do fone às {at:HH:mm}" : "Lido do fone";
                EvaluateBatteryAlerts(state.Battery);
            }

            var allowExpected = AllowUnverifiedFeatures;
            bool Available(QcyFeature feature) => state.Status(feature) switch
            {
                FeatureStatus.Confirmed => true,
                FeatureStatus.Expected => allowExpected,
                _ => false,
            };

            GameModeAvailable = Available(QcyFeature.GameMode);
            SleepModeAvailable = Available(QcyFeature.SleepMode);
            AutoPowerOffAvailable = Available(QcyFeature.AutoPowerOff);
            BalanceAvailable = Available(QcyFeature.SoundBalance);
            RenameAvailable = Available(QcyFeature.DeviceName);
            ResetAvailable = state.Status(QcyFeature.ResetDefaults) != FeatureStatus.Unavailable;
            GameMode = state.GameMode ?? GameMode;
            SleepMode = state.SleepMode ?? SleepMode;
            if (state.SoundBalance is byte balance)
            {
                Balance = balance;
                UpdateBalanceText();
            }

            if (state.AutoPowerOffMinutes is ushort minutes)
            {
                SelectedAutoPowerOffIndex = IndexForAutoPowerOff(state, minutes);
            }

            ApplyEqualizer(state);
            ApplyGestures(state);
            CapabilitySummary = BuildCapabilitySummary(state);
            UpdateTrayToolTip();
        }
        finally
        {
            _syncing = false;
        }
    }

    private void ApplyDisconnected()
    {
        _syncing = true;
        try
        {
            IsConnected = false;
            OnPropertyChanged(nameof(IsDisconnected));
            ConnectionText = "Desconectado";
            GameModeAvailable = SleepModeAvailable = AutoPowerOffAvailable = BalanceAvailable = false;
            RenameAvailable = ResetAvailable = PresetsAvailable = CustomEqAvailable = GesturesAvailable = false;
            EqCaption = "Conecte o fone para ler o equalizador.";
            CapabilitySummary = "Os recursos são detectados ao conectar.";
            if (!_windowsEstimate && LeftBattery + RightBattery + CaseBattery > 0)
            {
                BatteryCaption = $"Última leitura · {BatteryCaption}";
            }

            UpdateTrayToolTip();
        }
        finally
        {
            _syncing = false;
        }
    }

    private void ApplyBattery(QcyBattery battery)
    {
        static string Text(byte? level, bool charging) => level is null ? "—" : $"{level}%{(charging ? " ⚡" : string.Empty)}";
        LeftBattery = battery.Left ?? LeftBattery;
        RightBattery = battery.Right ?? RightBattery;
        CaseBattery = battery.Case ?? CaseBattery;
        LeftBatteryText = Text(battery.Left, battery.LeftCharging);
        RightBatteryText = Text(battery.Right, battery.RightCharging);
        CaseBatteryText = Text(battery.Case, battery.CaseCharging);
    }

    private void ApplyWindowsEstimate(WindowsBatteryEstimate estimate)
    {
        if (IsConnected)
        {
            return;
        }

        _windowsEstimate = true;
        LeftBattery = RightBattery = estimate.Percentage;
        LeftBatteryText = RightBatteryText = $"{estimate.Percentage}%*";
        CaseBatteryText = "—";
        BatteryCaption = "* Estimativa geral do Windows; conectando para ler cada lado";
        UpdateTrayToolTip();
    }

    private void ApplyAdvertisement(QcyDeviceCandidate candidate)
    {
        if (IsConnected || !candidate.Battery.HasAnyReading || candidate.Product == QcyProductCatalog.Generic)
        {
            return;
        }

        _windowsEstimate = false;
        ApplyBattery(candidate.Battery);
        BatteryCaption = $"Do anúncio BLE às {DateTime.Now:HH:mm}";
        UpdateTrayToolTip();
    }

    private void UpdateTrayToolTip() =>
        TrayToolTip = $"{DeviceTitle} · {(IsConnected ? "conectado" : "desconectado")}\nE {LeftBatteryText} · D {RightBatteryText} · Estojo {CaseBatteryText}";

    private static string BuildCapabilitySummary(QcyDeviceState state)
    {
        var features = new (QcyFeature Feature, string Label)[]
        {
            (QcyFeature.Equalizer, "Equalizador"), (QcyFeature.KeyFunctions, "Gestos"), (QcyFeature.GameMode, "Modo jogo"),
            (QcyFeature.SleepMode, "Modo sono"), (QcyFeature.AutoPowerOff, "Desligamento automático"),
            (QcyFeature.SoundBalance, "Balanço"), (QcyFeature.DeviceName, "Renomear"), (QcyFeature.ResetDefaults, "Reset"),
        };
        var confirmed = features.Where(item => state.Status(item.Feature) == FeatureStatus.Confirmed).Select(item => item.Label).ToArray();
        var expected = features.Where(item => state.Status(item.Feature) == FeatureStatus.Expected).Select(item => item.Label).ToArray();
        var text = confirmed.Length == 0 ? "Nenhum recurso confirmado ainda." : $"Confirmados pelo fone: {string.Join(", ", confirmed)}.";
        if (!state.Layout.Verified)
        {
            text = $"Conectado pelo serviço {state.Layout.Name}, cujo protocolo de comandos ainda não foi decifrado: " +
                   "os controles ficam bloqueados para não enviar comandos às cegas. Capture o app oficial (Laboratório › Captura) para destravá-los. " + text;
        }
        if (expected.Length > 0)
        {
            text += $" Listados no catálogo, sem leitura de confirmação: {string.Join(", ", expected)}.";
        }

        if (state.Product.Supports(QcyFeature.FindEarphone))
        {
            text += " Localizar fone: o app oficial toca o som pelo áudio, sem comando Bluetooth; use Dispositivo › Localizar fone.";
        }

        return text;
    }

    // ---------------- Equalizador ----------------

    private void BuildEqualizerLayout(QcyProduct product, QcyEqualizerCurve? curve)
    {
        var spec = product.Equalizer ?? QcyProductCatalog.QcyBuds.Equalizer!;
        var frequencies = curve?.Bands.Select(band => band.Frequency).ToArray() ?? spec.Frequencies.ToArray();
        var gains = curve?.Gains ?? _settings.CustomEqualizer;

        foreach (var band in EqBands)
        {
            band.GainEdited -= Band_GainEdited;
        }

        EqBands.Clear();
        for (var index = 0; index < frequencies.Length; index++)
        {
            var band = new EqBandViewModel(frequencies[index], spec.MinGain, spec.MaxGain)
            {
                Gain = index < gains.Count ? Math.Clamp(gains[index], spec.MinGain, spec.MaxGain) : 0,
            };
            band.GainEdited += Band_GainEdited;
            EqBands.Add(band);
        }

        PresetNames.Clear();
        foreach (var name in spec.Presets)
        {
            PresetNames.Add(name);
        }

        PresetNames.Add("Personalizado");
    }

    private void ApplyEqualizer(QcyDeviceState state)
    {
        var spec = state.Product.Equalizer;
        PresetsAvailable = state.CanSelectEqualizerPreset;
        CustomEqAvailable = state.CanWriteCustomEqualizer;

        if (state.EqualizerCurve is { } curve && !CustomEqDirty)
        {
            if (EqBands.Count != curve.Bands.Count)
            {
                BuildEqualizerLayout(state.Product, curve);
            }

            for (var index = 0; index < curve.Bands.Count; index++)
            {
                EqBands[index].Gain = curve.Bands[index].Gain;
            }
        }

        if (state.EqualizerPreset is byte preset && spec is not null)
        {
            SelectedPresetIndex = preset < spec.Presets.Count ? preset : PresetNames.Count - 1;
        }

        EqCaption = (PresetsAvailable, CustomEqAvailable) switch
        {
            (true, true) => $"Presets e curva personalizada de {EqBands.Count} bandas ({spec?.MinGain:+0;-0} a {spec?.MaxGain:+0} dB) disponíveis · gravação {Describe(state.EqualizerWritePath)}.",
            (true, false) => "Presets disponíveis. O firmware não devolveu a curva, então a edição por banda fica bloqueada para não gravar às cegas.",
            (false, true) => "Curva personalizada disponível; este firmware não expõe a troca direta de presets.",
            _ => state.IsConnected ? "Este firmware não expôs um canal de equalizador." : "Conecte o fone para ler o equalizador.",
        };

        static string Describe(EqualizerWritePath path) => path switch
        {
            EqualizerWritePath.DirectCharacteristic => "direta em 000B",
            EqualizerWritePath.CommandV1 => "pelo comando 0x20",
            EqualizerWritePath.CommandV2 => "pelo comando 0x22",
            _ => "indisponível",
        };
    }

    partial void OnSelectedPresetIndexChanged(int value)
    {
        if (_syncing || value < 0 || _client is null)
        {
            return;
        }

        var spec = _client.State.Product.Equalizer;
        if (spec is null || value >= spec.Presets.Count)
        {
            return; // "Personalizado" só é gravado por "Aplicar curva".
        }

        var preset = (byte)value;
        _settings.EqualizerPreset = preset;
        Persist();
        RunDevice(client => client.SetEqualizerPresetAsync(preset), $"Preset {spec.Presets[value]}");
    }

    private void Band_GainEdited(object? sender, EventArgs e)
    {
        if (_syncing)
        {
            return;
        }

        CustomEqDirty = true;
        _settings.CustomEqualizer = EqBands.Select(band => band.Gain).ToArray();
        Persist();
    }

    [RelayCommand]
    private void ApplyCustomEqualizer()
    {
        var gains = EqBands.Select(band => Math.Round(band.Gain, 1)).ToArray();
        _settings.CustomEqualizer = gains;
        _settings.EqualizerPreset = _client?.State.Product.Equalizer?.CustomPresetIndex;
        Persist();
        RunDevice(async client =>
        {
            var outcome = await client.SetCustomEqualizerAsync(gains);
            OnUi(() => CustomEqDirty = false);
            return outcome;
        }, "Curva personalizada");
    }

    [RelayCommand]
    private void ResetEqualizer() => LoadCurve(Core.SuggestedCurves.All[0]);

    public void LoadCurve(SavedEqualizerCurve curve)
    {
        for (var index = 0; index < EqBands.Count && index < curve.Gains.Length; index++)
        {
            EqBands[index].Gain = Math.Clamp(curve.Gains[index], EqBands[index].Minimum, EqBands[index].Maximum);
        }

        CustomEqDirty = true;
        ShowNotice("Curva carregada", $"\"{curve.Name}\" está nos controles. Clique em Aplicar para gravar no fone.", InfoBarSeverity.Informational);
    }

    public void SaveCurrentCurve(string name)
    {
        name = name.Trim();
        if (name.Length == 0)
        {
            return;
        }

        var curve = new SavedEqualizerCurve(name, EqBands.Select(band => Math.Round(band.Gain, 1)).ToArray());
        var existing = SavedCurves.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            SavedCurves[SavedCurves.IndexOf(existing)] = curve;
        }
        else
        {
            SavedCurves.Add(curve);
        }

        _settings.SavedCurves = [.. SavedCurves];
        Persist();
    }

    public void DeleteCurve(SavedEqualizerCurve curve)
    {
        SavedCurves.Remove(curve);
        _settings.SavedCurves = [.. SavedCurves];
        Persist();
    }

    partial void OnBalanceChanged(double value)
    {
        UpdateBalanceText();
        if (_syncing || !BalanceAvailable)
        {
            return;
        }

        _balanceDebounce?.Cancel();
        _balanceDebounce = new CancellationTokenSource();
        var token = _balanceDebounce.Token;
        var target = (int)Math.Round(value);
        _ = Task.Delay(400, token).ContinueWith(task =>
        {
            if (!task.IsCanceled)
            {
                OnUi(() =>
                {
                    _settings.SoundBalance = (byte)target;
                    Persist();
                    RunDevice(client => client.SetSoundBalanceAsync(target), "Balanço");
                });
            }
        }, TaskScheduler.Default);
    }

    [RelayCommand]
    private void CenterBalance() => Balance = 50;

    private void UpdateBalanceText()
    {
        var value = (int)Math.Round(Balance);
        BalanceText = value == 50 ? "Centro" : value < 50 ? $"Mais à esquerda ({50 - value})" : $"Mais à direita ({value - 50})";
    }

    // ---------------- Gestos ----------------

    private void ApplyGestures(QcyDeviceState state)
    {
        GesturesAvailable = state.Status(QcyFeature.KeyFunctions) == FeatureStatus.Confirmed;
        var keys = state.KeyFunctions;
        var current = MusicGestures.Concat(CallGestures).ToDictionary(row => row.KeyId);
        if (keys.Count == 0)
        {
            GestureCaption = state.IsConnected ? "Este firmware não informou o mapa de gestos (000D)." : "Os gestos aparecem aqui conforme o fone informa.";
            return;
        }

        if (!current.Keys.ToHashSet().SetEquals(keys.Keys))
        {
            foreach (var row in current.Values)
            {
                row.ActionEdited -= Gesture_ActionEdited;
            }

            MusicGestures.Clear();
            CallGestures.Clear();
            foreach (var pair in keys.OrderBy(pair => QcyGesture.FromKeyId(pair.Key)?.Kind).ThenBy(pair => pair.Key))
            {
                var row = new GestureRowViewModel(pair.Key, pair.Value);
                row.ActionEdited += Gesture_ActionEdited;
                (row.DuringCall ? CallGestures : MusicGestures).Add(row);
            }
        }
        else
        {
            foreach (var pair in keys)
            {
                var row = current[pair.Key];
                row.DeviceAction = pair.Value;
                row.ActionIndex = GestureRowViewModel.IndexOf(pair.Value);
            }
        }

        HasCallGestures = CallGestures.Count > 0;
        GestureCaption = $"{keys.Count} gestos lidos do fone. Gestos não exibidos aqui nunca são alterados.";
    }

    private void Gesture_ActionEdited(object? sender, EventArgs e)
    {
        if (_syncing)
        {
            return;
        }

        _gestureDebounce?.Cancel();
        _gestureDebounce = new CancellationTokenSource();
        var token = _gestureDebounce.Token;
        _ = Task.Delay(500, token).ContinueWith(task =>
        {
            if (task.IsCanceled)
            {
                return;
            }

            OnUi(() =>
            {
                var changes = MusicGestures.Concat(CallGestures)
                    .Where(row => row.SelectedAction != row.DeviceAction)
                    .ToDictionary(row => row.KeyId, row => row.SelectedAction);
                if (changes.Count == 0)
                {
                    return;
                }

                foreach (var pair in changes)
                {
                    _settings.KeyFunctions[pair.Key] = pair.Value;
                }

                Persist();
                RunDevice(client => client.SetKeyFunctionsAsync(changes), changes.Count == 1 ? "Gesto" : $"{changes.Count} gestos");
            });
        }, TaskScheduler.Default);
    }

    // ---------------- Dispositivo ----------------

    partial void OnGameModeChanged(bool value)
    {
        if (_syncing)
        {
            return;
        }

        _settings.GameMode = value;
        Persist();
        RunDevice(client => client.SetGameModeAsync(value), value ? "Modo jogo ligado" : "Modo jogo desligado");
    }

    partial void OnSleepModeChanged(bool value)
    {
        if (_syncing)
        {
            return;
        }

        _settings.SleepMode = value;
        Persist();
        RunDevice(client => client.SetSleepModeAsync(value), value ? "Modo sono ligado" : "Modo sono desligado");
    }

    partial void OnSelectedAutoPowerOffIndexChanged(int value)
    {
        if (_syncing || value < 0 || value >= AutoPowerOffChoices.Length)
        {
            return;
        }

        var minutes = AutoPowerOffChoices[value].Minutes;
        RunDevice(client => client.SetAutoPowerOffAsync(minutes), $"Desligamento automático: {AutoPowerOffChoices[value].Label}");
    }

    private int IndexForAutoPowerOff(QcyDeviceState state, ushort minutes)
    {
        if (QcyProductCatalog.IsAutoPowerOffNever(state.Product, minutes))
        {
            return 0;
        }

        var index = Array.FindIndex(AutoPowerOffChoices, choice => choice.Minutes == minutes);
        return index >= 0 ? index : -1;
    }

    [RelayCommand]
    private void Rename()
    {
        var name = NewDeviceName.Trim();
        if (name.Length == 0)
        {
            ShowNotice("Nome vazio", "Digite um nome para o fone.", InfoBarSeverity.Warning);
            return;
        }

        RunDevice(client => client.SetDeviceNameAsync(name), $"Nome \"{name}\"",
            extra: " O Windows e o celular podem mostrar o nome novo só depois de esquecer e parear o fone de novo.");
    }

    [RelayCommand]
    private void FindLeft() => Find(left: true, right: false, "esquerdo");

    [RelayCommand]
    private void FindRight() => Find(left: false, right: true, "direito");

    [RelayCommand]
    private void StopFind() => _finder.Stop();

    private void Find(bool left, bool right, string side)
    {
        try
        {
            _finder.Play(left, right);
            ShowNotice("Localizar fone", $"Tocando bipes no fone {side} pela saída de áudio do Windows por 6 s. O QCY Buds precisa estar como saída de áudio deste PC.", InfoBarSeverity.Informational);
        }
        catch (Exception exception)
        {
            ShowNotice("Localizar fone", Friendly(exception), InfoBarSeverity.Error);
        }
    }

    public void ResetDefaults() => RunDevice(async client =>
    {
        await client.ResetDefaultsAsync();
        return WriteOutcome.SentUnconfirmed;
    }, "Restaurar padrões", extra: " O fone pode reiniciar; o app reconecta sozinho.");

    public void ClearPairing() => RunDevice(async client =>
    {
        await client.ClearPairingAsync();
        return WriteOutcome.SentUnconfirmed;
    }, "Apagar pareamentos", extra: " Pareie o fone de novo no Windows e no celular.");

    partial void OnAutoReconnectChanged(bool value)
    {
        if (_syncing)
        {
            return;
        }

        _settings.AutoReconnect = value;
        Persist();
        if (value)
        {
            _manager.StartAutoReconnect();
        }
        else
        {
            _manager.StopAutoReconnect();
        }
    }

    partial void OnReapplyOnConnectChanged(bool value) => SaveSetting(() => _settings.ReapplyOnConnect = value);

    partial void OnAllowUnverifiedFeaturesChanged(bool value)
    {
        SaveSetting(() => _settings.AllowUnverifiedFeatures = value);
        if (_client is not null)
        {
            ApplyState(_client.State);
        }
    }

    partial void OnStartMinimizedChanged(bool value) => SaveSetting(() => _settings.StartMinimized = value);

    partial void OnRunAtStartupChanged(bool value)
    {
        if (_syncing)
        {
            return;
        }

        _ = ApplyStartupAsync(value);
    }

    private async Task ApplyStartupAsync(bool value)
    {
        bool actual;
        try
        {
            actual = await _startup.SetEnabledAsync(value);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            ShowNotice("Inicialização", $"Não foi possível alterar: {exception.Message}", InfoBarSeverity.Error);
            actual = !value;
        }

        if (actual != value)
        {
            OnUi(() =>
            {
                _syncing = true;
                RunAtStartup = actual;
                _syncing = false;
            });
        }
    }

    // ---------------- Automação ----------------

    partial void OnLowBatteryAlertsChanged(bool value) => SaveSetting(() => _settings.LowBatteryAlerts = value);

    partial void OnLowBatteryThresholdChanged(double value) => SaveSetting(() =>
    {
        _settings.LowBatteryThreshold = (int)Math.Round(value);
        _batteryAlerts.Threshold = _settings.LowBatteryThreshold;
    });

    partial void OnAutoGameModeEnabledChanged(bool value)
    {
        SaveSetting(() => _settings.AutoGameModeEnabled = value);
        if (value)
        {
            _foregroundTimer?.Start();
        }
        else
        {
            _foregroundTimer?.Stop();
        }
    }

    partial void OnHotkeyGameModeEnabledChanged(bool value) => SaveHotkeys();

    partial void OnHotkeyPresetEnabledChanged(bool value) => SaveHotkeys();

    private void SaveHotkeys()
    {
        if (_syncing)
        {
            return;
        }

        _settings.ToggleGameModeHotkey = _settings.ToggleGameModeHotkey with { Enabled = HotkeyGameModeEnabled };
        _settings.NextPresetHotkey = _settings.NextPresetHotkey with { Enabled = HotkeyPresetEnabled };
        Persist();
        HotkeysChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void AddGameProcess()
    {
        AddGameProcess(NewGameProcess);
        NewGameProcess = string.Empty;
    }

    public void AddGameProcess(string? name)
    {
        var normalized = (name ?? string.Empty).Trim();
        if (normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^4];
        }

        if (normalized.Length == 0 || GameProcesses.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        GameProcesses.Add(normalized);
        _settings.GameProcesses = [.. GameProcesses];
        Persist();
    }

    public void RemoveGameProcess(string name)
    {
        GameProcesses.Remove(name);
        _settings.GameProcesses = [.. GameProcesses];
        Persist();
    }

    [RelayCommand]
    private void RefreshRunningApps()
    {
        RunningApps.Clear();
        foreach (var name in Process.GetProcesses()
                     .Where(process => { try { return process.MainWindowHandle != 0; } catch { return false; } })
                     .Select(process => process.ProcessName)
                     .Where(name => !string.Equals(name, Environment.ProcessPath is null ? string.Empty : Path.GetFileNameWithoutExtension(Environment.ProcessPath), StringComparison.OrdinalIgnoreCase))
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .Order(StringComparer.OrdinalIgnoreCase))
        {
            RunningApps.Add(name);
        }
    }

    private async Task EvaluateForegroundAsync()
    {
        var name = ForegroundProcess.GetName();
        if (name is not null)
        {
            ForegroundText = name;
        }

        if (_client is not { State.IsConnected: true } client || client.State.Status(QcyFeature.GameMode) != FeatureStatus.Confirmed)
        {
            return;
        }

        var desired = _gameRule.Evaluate(name, client.State.GameMode);
        if (desired is bool enable)
        {
            try
            {
                await client.SetGameModeAsync(enable);
                ShowNotice("Modo jogo automático", enable ? $"Ligado para {name}." : "Restaurado ao sair do jogo.", InfoBarSeverity.Informational);
            }
            catch (Exception exception)
            {
                ShowNotice("Modo jogo automático", Friendly(exception), InfoBarSeverity.Warning);
            }
        }
    }

    public void ToggleGameModeFromHotkey()
    {
        if (GameModeAvailable)
        {
            GameMode = !GameMode;
            AlertRequested?.Invoke(this, ("Modo jogo", GameMode ? "Ligado" : "Desligado"));
        }
    }

    public void NextPresetFromHotkey()
    {
        var count = _client?.State.Product.Equalizer?.Presets.Count ?? 0;
        if (PresetsAvailable && count > 0)
        {
            SelectedPresetIndex = SelectedPresetIndex < 0 || SelectedPresetIndex >= count - 1 ? 0 : SelectedPresetIndex + 1;
            AlertRequested?.Invoke(this, ("Equalizador", PresetNames[SelectedPresetIndex]));
        }
    }

    public string ExportSettings() => _store.Export(_settings);

    public void ImportSettings(string json)
    {
        var imported = SettingsStore.Import(json);
        imported.Device ??= _settings.Device;
        _store.WriteNow(imported);
        ShowNotice("Preferências importadas", "Reinicie o app para carregar todas as preferências importadas.", InfoBarSeverity.Success);
    }

    // ---------------- Laboratório ----------------

    private void AddTrace(ProtocolTraceEntry entry)
    {
        if (TracePaused)
        {
            return;
        }

        Trace.Add(new TraceLine(entry));
        while (Trace.Count > MaxTraceLines)
        {
            Trace.RemoveAt(0);
        }
    }

    [RelayCommand]
    private void ClearTrace() => Trace.Clear();

    public string ExportTrace() =>
        $"DeskBuds · registro de protocolo · {DateTime.Now:yyyy-MM-dd HH:mm}\n" +
        $"Produto: {ProductName} · Firmware: {FirmwareText}\n" +
        "Endereços Bluetooth não são registrados.\n\n" +
        string.Join(Environment.NewLine, Trace.Select(line => line.Entry.ToString()));

    [RelayCommand]
    private async Task RunQueryAsync()
    {
        if (!TryParseByte(QueryOpcodeText, out var opcode))
        {
            LabResult = "Digite um opcode em hexadecimal, ex.: 09";
            return;
        }

        if (!QcyOpcodes.SafeQueries.Contains(opcode) && !LabAdvancedMode)
        {
            LabResult = $"0x{opcode:X2} não está na lista segura. Ligue o modo avançado para consultar outros opcodes.";
            return;
        }

        if (_client is not { State.IsConnected: true } client)
        {
            LabResult = "Conecte o fone primeiro.";
            return;
        }

        try
        {
            var response = await client.QueryAsync(opcode);
            LabResult = response is null
                ? $"0x{opcode:X2} ({QcyOpcodes.Name(opcode)}): sem resposta — o firmware provavelmente não implementa."
                : $"0x{opcode:X2} ({QcyOpcodes.Name(opcode)}): {Convert.ToHexString(response)}";
        }
        catch (Exception exception)
        {
            LabResult = Friendly(exception);
        }
    }

    [RelayCommand]
    private async Task SendRawFrameAsync() => await SendFrameAsync(RawFrameText, "Quadro manual");

    public async Task RunCustomActionAsync(CustomAction action) => await SendFrameAsync(action.FrameHex, action.Name);

    private async Task SendFrameAsync(string hex, string label)
    {
        if (!LabAdvancedMode)
        {
            LabResult = "Ligue o modo avançado para enviar quadros arbitrários.";
            return;
        }

        if (_client is not { State.IsConnected: true } client)
        {
            LabResult = "Conecte o fone primeiro.";
            return;
        }

        try
        {
            var frame = Convert.FromHexString(new string(hex.Where(Uri.IsHexDigit).ToArray()));
            var commands = QcyPacket.Parse(frame);
            var expect = commands.Count == 1 ? commands[0].Opcode == QcyOpcodes.RequestData && commands[0].Parameters.Length == 1
                ? commands[0].Parameters[0]
                : commands[0].Opcode : (byte?)null;
            var response = await client.SendRawFrameAsync(frame, expect);
            LabResult = $"{label}: enviado {Convert.ToHexString(frame)} · resposta {(response is null ? "nenhuma" : Convert.ToHexString(response))}";
        }
        catch (Exception exception)
        {
            LabResult = $"{label}: {Friendly(exception)}";
        }
    }

    [RelayCommand]
    private void AddCustomAction()
    {
        var name = NewActionName.Trim();
        var hex = new string(NewActionFrame.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        if (name.Length == 0 || hex.Length % 2 != 0 || !(QcyPacket.IsWellFormed(Convert.FromHexString(hex)) || DeskBuds.Protocol.Jieli.JlRcsp.IsWellFormed(Convert.FromHexString(hex))))
        {
            LabResult = "Informe um nome e um quadro válido no formato FF <tam> <opcode> <len> <params>.";
            return;
        }

        CustomActions.Add(new CustomAction(name, hex));
        _settings.CustomActions = [.. CustomActions];
        Persist();
        NewActionName = NewActionFrame = string.Empty;
    }

    public void RemoveCustomAction(CustomAction action)
    {
        CustomActions.Remove(action);
        _settings.CustomActions = [.. CustomActions];
        Persist();
    }

    partial void OnLabAdvancedModeChanged(bool value) => SaveSetting(() => _settings.LabAdvancedMode = value);

    public void LoadCapture(string path)
    {
        CaptureLines.Clear();
        try
        {
            var events = BtSnoopReader.Read(path);
            var relevant = events.Where(item => item.QcyCommands.Count > 0 ||
                item.CharacteristicUuid is Guid uuid && (uuid == QcyUuids.Equalizer || uuid == QcyUuids.KeyFunctions ||
                    uuid == QcyUuids.ResetV1 || uuid == QcyUuids.Battery)).ToArray();
            foreach (var item in relevant)
            {
                var direction = item.Direction == AttDirection.HostToDevice ? "app → fone" : "fone → app";
                var channel = item.CharacteristicUuid is Guid id ? QcyUuids.Describe(id) : $"h{item.AttributeHandle:X4}";
                var decoded = string.Join("; ", item.QcyCommands.Select(command =>
                    command.Opcode == QcyOpcodes.RequestData && command.Parameters.Length == 1
                        ? $"consulta {QcyOpcodes.Name(command.Parameters[0])}"
                        : command.ToString()));
                CaptureLines.Add($"{item.Timestamp:HH:mm:ss.fff}  {direction}  {channel,-6} {Convert.ToHexString(item.Value)}  {decoded}");
            }

            CaptureSummary = $"{relevant.Length} eventos QCY de {events.Count} eventos ATT. Copie um quadro \"app → fone\" para uma ação personalizada.";
        }
        catch (Exception exception)
        {
            CaptureSummary = $"Não foi possível ler a captura: {exception.Message}";
        }
    }

    // ---------------- Infra ----------------

    private void RunDevice(Func<IQcyDeviceClient, Task<WriteOutcome>> action, string label, string? extra = null)
    {
        if (_client is not { State.IsConnected: true } client)
        {
            ShowNotice("Fone desconectado", $"{label}: salvo nas preferências; conecte o fone para aplicar.", InfoBarSeverity.Warning);
            return;
        }

        _ = RunDeviceAsync(client, action, label, extra);
    }

    private async Task RunDeviceAsync(IQcyDeviceClient client, Func<IQcyDeviceClient, Task<WriteOutcome>> action, string label, string? extra)
    {
        try
        {
            var outcome = await action(client);
            OnUi(() => ShowNotice(
                label,
                (outcome == WriteOutcome.Confirmed ? "Confirmado pelo fone." : "Enviado. Este firmware não oferece leitura para confirmar.") + extra,
                outcome == WriteOutcome.Confirmed ? InfoBarSeverity.Success : InfoBarSeverity.Informational));
        }
        catch (Exception exception)
        {
            OnUi(() =>
            {
                ShowNotice($"{label}: não aplicado", Friendly(exception), InfoBarSeverity.Error);
                if (ReferenceEquals(client, _client))
                {
                    ApplyState(client.State); // volta a tela para o que o fone realmente tem
                }
            });
        }
    }

    private async Task ReapplyProfileAsync(IQcyDeviceClient client)
    {
        var state = client.State;
        var applied = new List<string>();
        try
        {
            if (_settings.GameMode is bool game && state.GameMode is bool currentGame && game != currentGame)
            {
                await client.SetGameModeAsync(game);
                applied.Add("modo jogo");
            }

            if (_settings.SleepMode is bool sleep && state.SleepMode is bool currentSleep && sleep != currentSleep)
            {
                await client.SetSleepModeAsync(sleep);
                applied.Add("modo sono");
            }

            if (_settings.SoundBalance is byte balance && state.SoundBalance is byte currentBalance && balance != currentBalance)
            {
                await client.SetSoundBalanceAsync(balance);
                applied.Add("balanço");
            }

            var custom = state.Product.Equalizer?.CustomPresetIndex;
            if (_settings.EqualizerPreset is byte preset && preset != state.EqualizerPreset)
            {
                if (preset == custom && state.CanWriteCustomEqualizer)
                {
                    await client.SetCustomEqualizerAsync(_settings.CustomEqualizer);
                    applied.Add("curva personalizada");
                }
                else if (preset != custom && state.CanSelectEqualizerPreset)
                {
                    await client.SetEqualizerPresetAsync(preset);
                    applied.Add("preset");
                }
            }

            var gestureChanges = _settings.KeyFunctions
                .Where(pair => state.KeyFunctions.TryGetValue(pair.Key, out var value) && value != pair.Value)
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            if (gestureChanges.Count > 0)
            {
                await client.SetKeyFunctionsAsync(gestureChanges);
                applied.Add("gestos");
            }

            if (applied.Count > 0)
            {
                OnUi(() => ShowNotice("Perfil reaplicado", string.Join(", ", applied), InfoBarSeverity.Success));
            }
        }
        catch (Exception exception)
        {
            OnUi(() => ShowNotice("Perfil não reaplicado por completo", Friendly(exception), InfoBarSeverity.Warning));
        }
    }

    private async Task RefreshBatteryQuietlyAsync()
    {
        if (_client is { State.IsConnected: true } client && !IsBusy)
        {
            try
            {
                await client.RefreshBatteryAsync();
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                BatteryCaption = "Leitura automática falhou; tentando de novo em breve";
            }
        }
    }

    private void EvaluateBatteryAlerts(QcyBattery battery)
    {
        if (!LowBatteryAlerts)
        {
            return;
        }

        var alerts = _batteryAlerts.Evaluate(battery);
        if (alerts.Count > 0)
        {
            AlertRequested?.Invoke(this, ($"Bateria baixa no {DeviceTitle}", string.Join(" · ", alerts)));
        }
    }

    public void ShowNotice(string title, string message, InfoBarSeverity severity)
    {
        NoticeTitle = title;
        NoticeMessage = message;
        NoticeSeverity = severity;
        NoticeOpen = true;
    }

    private void SaveSetting(Action apply)
    {
        if (_syncing)
        {
            return;
        }

        apply();
        Persist();
    }

    private void Persist() => _store.Save(_settings);

    public bool IsRatingPromptDue => IsConnected && RatingPromptPolicy.IsDue(_settings);

    public void MarkRatingPromptDone()
    {
        _settings.RatingPromptDone = true;
        Persist();
    }

    private async Task RefreshStartupStateAsync()
    {
        bool enabled;
        try
        {
            enabled = await _startup.IsEnabledAsync();
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or System.Security.SecurityException or System.Runtime.InteropServices.COMException)
        {
            enabled = false;
        }

        OnUi(() =>
        {
            _syncing = true;
            RunAtStartup = enabled;
            _syncing = false;
        });
    }

    private void OnUi(Action action)
    {
        if (_dispatcher is null || _dispatcher.HasThreadAccess)
        {
            action();
        }
        else
        {
            _dispatcher.TryEnqueue(() => action());
        }
    }

    private static bool TryParseByte(string text, out byte value) =>
        byte.TryParse(text.Trim().Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase),
            System.Globalization.NumberStyles.HexNumber, null, out value);

    private static string Friendly(Exception exception) => exception switch
    {
        UnauthorizedAccessException => "O Windows bloqueou o acesso ao Bluetooth. Verifique Configurações › Privacidade › Bluetooth.",
        OperationCanceledException => "Operação Bluetooth cancelada.",
        _ => exception.Message,
    };

    public async ValueTask DisposeAsync()
    {
        _batteryTimer?.Stop();
        _foregroundTimer?.Stop();
        _store.Dispose();
        await _manager.DisposeAsync();
    }
}
