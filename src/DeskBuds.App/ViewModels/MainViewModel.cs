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
        (Loc.T("Nunca", "Never"), null), (Loc.T("5 minutos", "5 minutes"), 5), (Loc.T("10 minutos", "10 minutes"), 10),
        (Loc.T("15 minutos", "15 minutes"), 15), (Loc.T("30 minutos", "30 minutes"), 30), (Loc.T("1 hora", "1 hour"), 60),
        (Loc.T("2 horas", "2 hours"), 120),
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
    [ObservableProperty] public partial string ConnectionText { get; set; } = Loc.T("Desconectado", "Disconnected");
    [ObservableProperty] public partial string StatusMessage { get; set; } = Loc.T("Pronto para procurar o QCY Buds.", "Ready to look for the QCY Buds.");
    [ObservableProperty] public partial string FirmwareText { get; set; } = "—";
    [ObservableProperty] public partial double LeftBattery { get; set; }
    [ObservableProperty] public partial double RightBattery { get; set; }
    [ObservableProperty] public partial double CaseBattery { get; set; }
    [ObservableProperty] public partial string LeftBatteryText { get; set; } = "—";
    [ObservableProperty] public partial string RightBatteryText { get; set; } = "—";
    [ObservableProperty] public partial string CaseBatteryText { get; set; } = "—";
    [ObservableProperty] public partial string BatteryCaption { get; set; } = Loc.T("Sem leitura ainda", "No reading yet");
    [ObservableProperty] public partial string TrayToolTip { get; set; } = "DeskBuds";
    [ObservableProperty] public partial string CapabilitySummary { get; set; } = Loc.T("Os recursos são detectados ao conectar.", "Features are detected on connect.");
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
    [ObservableProperty] public partial string EqCaption { get; set; } = Loc.T("Conecte o fone para ler o equalizador.", "Connect the earbuds to read the equalizer.");
    [ObservableProperty] public partial double Balance { get; set; } = 50;
    [ObservableProperty] public partial bool BalanceAvailable { get; set; }
    [ObservableProperty] public partial string BalanceText { get; set; } = Loc.T("Centro", "Center");

    // ---------------- Controles ----------------

    public ObservableCollection<GestureRowViewModel> MusicGestures { get; } = [];
    public ObservableCollection<GestureRowViewModel> CallGestures { get; } = [];

    [ObservableProperty] public partial bool GesturesAvailable { get; set; }
    [ObservableProperty] public partial bool HasCallGestures { get; set; }
    [ObservableProperty] public partial string GestureCaption { get; set; } = Loc.T("Os gestos aparecem aqui conforme o fone informa.", "Gestures show up here as the earbuds report them.");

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
    [ObservableProperty] public partial string CharacteristicsText { get; set; } = Loc.T("Conecte o fone para listar as características do serviço A001.", "Connect the earbuds to list the A001 service characteristics.");
    [ObservableProperty] public partial string NewActionName { get; set; } = string.Empty;
    [ObservableProperty] public partial string NewActionFrame { get; set; } = string.Empty;
    [ObservableProperty] public partial string CaptureSummary { get; set; } = Loc.T("Nenhuma captura carregada.", "No capture loaded.");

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
        ConnectionText = Loc.T("Conectando…", "Connecting…");
        try
        {
            await _manager.ConnectAutomaticallyAsync();
        }
        catch (Exception exception)
        {
            ConnectionText = Loc.T("Desconectado", "Disconnected");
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
            StatusMessage = Loc.T("Desconectado. A reconexão automática volta quando você conectar de novo.", "Disconnected. Automatic reconnect resumes when you connect again.");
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
            ShowNotice(Loc.T("Atualizado", "Updated"), Loc.T("Estado relido do fone.", "State re-read from the earbuds."), InfoBarSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowNotice(Loc.T("Falha ao atualizar", "Update failed"), Friendly(exception), InfoBarSeverity.Error);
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
            StatusMessage = Loc.T("Procurando fones QCY por 10 segundos… abra o estojo.", "Looking for QCY earbuds for 10 seconds… open the case.");
            var found = await _manager.ScanAsync(TimeSpan.FromSeconds(10));
            foreach (var candidate in found)
            {
                Candidates.Add(new CandidateItem(candidate));
            }

            StatusMessage = found.Count == 0
                ? Loc.T("Nenhum fone QCY anunciou. Abra o estojo perto do PC e tente de novo.", "No QCY earbuds advertised. Open the case near the PC and try again.")
                : Loc.T($"{found.Count} fone(s) QCY encontrado(s).", $"{found.Count} QCY earbud(s) found.");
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
            ShowNotice(Loc.T("Não conectou", "Could not connect"), Friendly(exception), InfoBarSeverity.Error);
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
            $"{QcyUuids.Describe(info.Uuid),-6} {(info.CanRead ? Loc.T("leitura ", "read ") : string.Empty)}{(info.CanWrite ? Loc.T("escrita ", "write ") : string.Empty)}{(info.CanNotify ? Loc.T("notificação", "notify") : string.Empty)}"));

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
            ConnectionText = state.IsConnected ? Loc.T("Conectado", "Connected") : Loc.T("Desconectado", "Disconnected");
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
                BatteryCaption = state.BatteryUpdatedAt is DateTimeOffset at ? Loc.T($"Lido do fone às {at:HH:mm}", $"Read from the earbuds at {at:HH:mm}") : Loc.T("Lido do fone", "Read from the earbuds");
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
            ConnectionText = Loc.T("Desconectado", "Disconnected");
            GameModeAvailable = SleepModeAvailable = AutoPowerOffAvailable = BalanceAvailable = false;
            RenameAvailable = ResetAvailable = PresetsAvailable = CustomEqAvailable = GesturesAvailable = false;
            EqCaption = Loc.T("Conecte o fone para ler o equalizador.", "Connect the earbuds to read the equalizer.");
            CapabilitySummary = Loc.T("Os recursos são detectados ao conectar.", "Features are detected on connect.");
            if (!_windowsEstimate && LeftBattery + RightBattery + CaseBattery > 0)
            {
                BatteryCaption = Loc.T($"Última leitura · {BatteryCaption}", $"Last reading · {BatteryCaption}");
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
        BatteryCaption = Loc.T("* Estimativa geral do Windows; conectando para ler cada lado", "* Overall Windows estimate; connecting to read each side");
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
        BatteryCaption = Loc.T($"Do anúncio BLE às {DateTime.Now:HH:mm}", $"From the BLE advertisement at {DateTime.Now:HH:mm}");
        UpdateTrayToolTip();
    }

    private void UpdateTrayToolTip() =>
        TrayToolTip = $"{DeviceTitle} · {(IsConnected ? Loc.T("conectado", "connected") : Loc.T("desconectado", "disconnected"))}\n" +
        Loc.T($"E {LeftBatteryText} · D {RightBatteryText} · Estojo {CaseBatteryText}", $"L {LeftBatteryText} · R {RightBatteryText} · Case {CaseBatteryText}");

    private static string BuildCapabilitySummary(QcyDeviceState state)
    {
        var features = new (QcyFeature Feature, string Label)[]
        {
            (QcyFeature.Equalizer, Loc.T("Equalizador", "Equalizer")), (QcyFeature.KeyFunctions, Loc.T("Gestos", "Gestures")),
            (QcyFeature.GameMode, Loc.T("Modo jogo", "Game mode")), (QcyFeature.SleepMode, Loc.T("Modo sono", "Sleep mode")),
            (QcyFeature.AutoPowerOff, Loc.T("Desligamento automático", "Auto power-off")), (QcyFeature.SoundBalance, Loc.T("Balanço", "Balance")),
            (QcyFeature.DeviceName, Loc.T("Renomear", "Rename")), (QcyFeature.ResetDefaults, "Reset"),
        };
        var confirmed = features.Where(item => state.Status(item.Feature) == FeatureStatus.Confirmed).Select(item => item.Label).ToArray();
        var expected = features.Where(item => state.Status(item.Feature) == FeatureStatus.Expected).Select(item => item.Label).ToArray();
        var text = confirmed.Length == 0
            ? Loc.T("Nenhum recurso confirmado ainda.", "No features confirmed yet.")
            : Loc.T("Confirmados pelo fone: ", "Confirmed by the earbuds: ") + string.Join(", ", confirmed) + ".";
        if (!state.Layout.Verified)
        {
            text = Loc.T(
                $"Conectado pelo serviço {state.Layout.Name}, cujo protocolo de comandos ainda não foi decifrado: " +
                "os controles ficam bloqueados para não enviar comandos às cegas. Capture o app oficial (Laboratório › Captura) para destravá-los. ",
                $"Connected through service {state.Layout.Name}, whose command protocol has not been decoded yet: " +
                "controls stay locked so no commands are sent blindly. Capture the official app (Lab › Capture) to unlock them. ") + text;
        }
        if (expected.Length > 0)
        {
            text += Loc.T(" Listados no catálogo, sem leitura de confirmação: ", " Listed in the catalog, without a confirmation read: ") + string.Join(", ", expected) + ".";
        }

        if (state.Product.Supports(QcyFeature.FindEarphone))
        {
            text += Loc.T(" Localizar fone: o app oficial toca o som pelo áudio, sem comando Bluetooth; use Dispositivo › Localizar fone.", " Find earbud: the official app plays the sound through audio, with no Bluetooth command; use Device › Find earbud.");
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

        PresetNames.Add(Loc.T("Personalizado", "Custom"));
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
            (true, true) => Loc.T(
                $"Presets e curva personalizada de {EqBands.Count} bandas ({spec?.MinGain:+0;-0} a {spec?.MaxGain:+0} dB) disponíveis · gravação {Describe(state.EqualizerWritePath)}.",
                $"Presets and {EqBands.Count}-band custom curve ({spec?.MinGain:+0;-0} to {spec?.MaxGain:+0} dB) available · writing {Describe(state.EqualizerWritePath)}."),
            (true, false) => Loc.T("Presets disponíveis. O firmware não devolveu a curva, então a edição por banda fica bloqueada para não gravar às cegas.", "Presets available. The firmware did not return the curve, so per-band editing stays locked to avoid writing blindly."),
            (false, true) => Loc.T("Curva personalizada disponível; este firmware não expõe a troca direta de presets.", "Custom curve available; this firmware does not expose direct preset switching."),
            _ => state.IsConnected ? Loc.T("Este firmware não expôs um canal de equalizador.", "This firmware exposed no equalizer channel.") : Loc.T("Conecte o fone para ler o equalizador.", "Connect the earbuds to read the equalizer."),
        };

        static string Describe(EqualizerWritePath path) => path switch
        {
            EqualizerWritePath.DirectCharacteristic => Loc.T("direta em 000B", "direct on 000B"),
            EqualizerWritePath.CommandV1 => Loc.T("pelo comando 0x20", "via command 0x20"),
            EqualizerWritePath.CommandV2 => Loc.T("pelo comando 0x22", "via command 0x22"),
            _ => Loc.T("indisponível", "unavailable"),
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
        RunDevice(client => client.SetEqualizerPresetAsync(preset), Loc.T($"Preset {spec.Presets[value]}", $"Preset {spec.Presets[value]}"));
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
        }, Loc.T("Curva personalizada", "Custom curve"));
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
        ShowNotice(Loc.T("Curva carregada", "Curve loaded"), Loc.T($"\"{curve.Name}\" está nos controles. Clique em Aplicar para gravar no fone.", $"\"{curve.Name}\" is in the controls. Click Apply to write it to the earbuds."), InfoBarSeverity.Informational);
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
                    RunDevice(client => client.SetSoundBalanceAsync(target), Loc.T("Balanço", "Balance"));
                });
            }
        }, TaskScheduler.Default);
    }

    [RelayCommand]
    private void CenterBalance() => Balance = 50;

    private void UpdateBalanceText()
    {
        var value = (int)Math.Round(Balance);
        BalanceText = value == 50 ? Loc.T("Centro", "Center") : value < 50 ? Loc.T($"Mais à esquerda ({50 - value})", $"More to the left ({50 - value})") : Loc.T($"Mais à direita ({value - 50})", $"More to the right ({value - 50})");
    }

    // ---------------- Gestos ----------------

    private void ApplyGestures(QcyDeviceState state)
    {
        GesturesAvailable = state.Status(QcyFeature.KeyFunctions) == FeatureStatus.Confirmed;
        var keys = state.KeyFunctions;
        var current = MusicGestures.Concat(CallGestures).ToDictionary(row => row.KeyId);
        if (keys.Count == 0)
        {
            GestureCaption = state.IsConnected ? Loc.T("Este firmware não informou o mapa de gestos (000D).", "This firmware did not report the gesture map (000D).") : Loc.T("Os gestos aparecem aqui conforme o fone informa.", "Gestures show up here as the earbuds report them.");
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
        GestureCaption = Loc.T($"{keys.Count} gestos lidos do fone. Gestos não exibidos aqui nunca são alterados.", $"{keys.Count} gestures read from the earbuds. Gestures not shown here are never changed.");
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
                RunDevice(client => client.SetKeyFunctionsAsync(changes), changes.Count == 1 ? Loc.T("Gesto", "Gesture") : Loc.T($"{changes.Count} gestos", $"{changes.Count} gestures"));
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
        RunDevice(client => client.SetGameModeAsync(value), value ? Loc.T("Modo jogo ligado", "Game mode on") : Loc.T("Modo jogo desligado", "Game mode off"));
    }

    partial void OnSleepModeChanged(bool value)
    {
        if (_syncing)
        {
            return;
        }

        _settings.SleepMode = value;
        Persist();
        RunDevice(client => client.SetSleepModeAsync(value), value ? Loc.T("Modo sono ligado", "Sleep mode on") : Loc.T("Modo sono desligado", "Sleep mode off"));
    }

    partial void OnSelectedAutoPowerOffIndexChanged(int value)
    {
        if (_syncing || value < 0 || value >= AutoPowerOffChoices.Length)
        {
            return;
        }

        var minutes = AutoPowerOffChoices[value].Minutes;
        RunDevice(client => client.SetAutoPowerOffAsync(minutes), Loc.T($"Desligamento automático: {AutoPowerOffChoices[value].Label}", $"Auto power-off: {AutoPowerOffChoices[value].Label}"));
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
            ShowNotice(Loc.T("Nome vazio", "Empty name"), Loc.T("Digite um nome para o fone.", "Type a name for the earbuds."), InfoBarSeverity.Warning);
            return;
        }

        RunDevice(client => client.SetDeviceNameAsync(name), Loc.T($"Nome \"{name}\"", $"Name \"{name}\""),
            extra: Loc.T(" O Windows e o celular podem mostrar o nome novo só depois de esquecer e parear o fone de novo.", " Windows and your phone may show the new name only after forgetting and re-pairing the earbuds."));
    }

    [RelayCommand]
    private void FindLeft() => Find(left: true, right: false, Loc.T("esquerdo", "left"));

    [RelayCommand]
    private void FindRight() => Find(left: false, right: true, Loc.T("direito", "right"));

    [RelayCommand]
    private void StopFind() => _finder.Stop();

    private void Find(bool left, bool right, string side)
    {
        try
        {
            _finder.Play(left, right);
            ShowNotice(Loc.T("Localizar fone", "Find earbud"), Loc.T($"Tocando bipes no fone {side} pela saída de áudio do Windows por 6 s. O QCY Buds precisa estar como saída de áudio deste PC.", $"Beeping the {side} earbud through the Windows audio output for 6 s. The QCY Buds must be this PC's audio output."), InfoBarSeverity.Informational);
        }
        catch (Exception exception)
        {
            ShowNotice(Loc.T("Localizar fone", "Find earbud"), Friendly(exception), InfoBarSeverity.Error);
        }
    }

    public void ResetDefaults() => RunDevice(async client =>
    {
        await client.ResetDefaultsAsync();
        return WriteOutcome.SentUnconfirmed;
    }, Loc.T("Restaurar padrões", "Restore defaults"), extra: Loc.T(" O fone pode reiniciar; o app reconecta sozinho.", " The earbuds may restart; the app reconnects on its own."));

    public void ClearPairing() => RunDevice(async client =>
    {
        await client.ClearPairingAsync();
        return WriteOutcome.SentUnconfirmed;
    }, Loc.T("Apagar pareamentos", "Clear pairings"), extra: Loc.T(" Pareie o fone de novo no Windows e no celular.", " Pair the earbuds again on Windows and your phone."));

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
            ShowNotice(Loc.T("Inicialização", "Startup"), Loc.T($"Não foi possível alterar: {exception.Message}", $"Could not change it: {exception.Message}"), InfoBarSeverity.Error);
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
                ShowNotice(Loc.T("Modo jogo automático", "Automatic game mode"), enable ? Loc.T($"Ligado para {name}.", $"On for {name}.") : Loc.T("Restaurado ao sair do jogo.", "Restored after leaving the game."), InfoBarSeverity.Informational);
            }
            catch (Exception exception)
            {
                ShowNotice(Loc.T("Modo jogo automático", "Automatic game mode"), Friendly(exception), InfoBarSeverity.Warning);
            }
        }
    }

    public void ToggleGameModeFromHotkey()
    {
        if (GameModeAvailable)
        {
            GameMode = !GameMode;
            AlertRequested?.Invoke(this, (Loc.T("Modo jogo", "Game mode"), GameMode ? Loc.T("Ligado", "On") : Loc.T("Desligado", "Off")));
        }
    }

    public void NextPresetFromHotkey()
    {
        var count = _client?.State.Product.Equalizer?.Presets.Count ?? 0;
        if (PresetsAvailable && count > 0)
        {
            SelectedPresetIndex = SelectedPresetIndex < 0 || SelectedPresetIndex >= count - 1 ? 0 : SelectedPresetIndex + 1;
            AlertRequested?.Invoke(this, (Loc.T("Equalizador", "Equalizer"), PresetNames[SelectedPresetIndex]));
        }
    }

    public string ExportSettings() => _store.Export(_settings);

    public void ImportSettings(string json)
    {
        var imported = SettingsStore.Import(json);
        imported.Device ??= _settings.Device;
        _store.WriteNow(imported);
        ShowNotice(Loc.T("Preferências importadas", "Preferences imported"), Loc.T("Reinicie o app para carregar todas as preferências importadas.", "Restart the app to load all imported preferences."), InfoBarSeverity.Success);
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
        Loc.T($"DeskBuds · registro de protocolo · {DateTime.Now:yyyy-MM-dd HH:mm}\n", $"DeskBuds · protocol log · {DateTime.Now:yyyy-MM-dd HH:mm}\n") +
        Loc.T($"Produto: {ProductName} · Firmware: {FirmwareText}\n", $"Product: {ProductName} · Firmware: {FirmwareText}\n") +
        Loc.T("Endereços Bluetooth não são registrados.\n\n", "Bluetooth addresses are not logged.\n\n") +
        string.Join(Environment.NewLine, Trace.Select(line => line.Entry.ToString()));

    [RelayCommand]
    private async Task RunQueryAsync()
    {
        if (!TryParseByte(QueryOpcodeText, out var opcode))
        {
            LabResult = Loc.T("Digite um opcode em hexadecimal, ex.: 09", "Type an opcode in hexadecimal, e.g. 09");
            return;
        }

        if (!QcyOpcodes.SafeQueries.Contains(opcode) && !LabAdvancedMode)
        {
            LabResult = Loc.T($"0x{opcode:X2} não está na lista segura. Ligue o modo avançado para consultar outros opcodes.", $"0x{opcode:X2} is not on the safe list. Turn on advanced mode to query other opcodes.");
            return;
        }

        if (_client is not { State.IsConnected: true } client)
        {
            LabResult = Loc.T("Conecte o fone primeiro.", "Connect the earbuds first.");
            return;
        }

        try
        {
            var response = await client.QueryAsync(opcode);
            LabResult = response is null
                ? Loc.T($"0x{opcode:X2} ({QcyOpcodes.Name(opcode)}): sem resposta — o firmware provavelmente não implementa.", $"0x{opcode:X2} ({QcyOpcodes.Name(opcode)}): no response — the firmware probably does not implement it.")
                : $"0x{opcode:X2} ({QcyOpcodes.Name(opcode)}): {Convert.ToHexString(response)}";
        }
        catch (Exception exception)
        {
            LabResult = Friendly(exception);
        }
    }

    [RelayCommand]
    private async Task SendRawFrameAsync() => await SendFrameAsync(RawFrameText, Loc.T("Quadro manual", "Manual frame"));

    public async Task RunCustomActionAsync(CustomAction action) => await SendFrameAsync(action.FrameHex, action.Name);

    private async Task SendFrameAsync(string hex, string label)
    {
        if (!LabAdvancedMode)
        {
            LabResult = Loc.T("Ligue o modo avançado para enviar quadros arbitrários.", "Turn on advanced mode to send arbitrary frames.");
            return;
        }

        if (_client is not { State.IsConnected: true } client)
        {
            LabResult = Loc.T("Conecte o fone primeiro.", "Connect the earbuds first.");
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
            LabResult = Loc.T($"{label}: enviado {Convert.ToHexString(frame)} · resposta {(response is null ? "nenhuma" : Convert.ToHexString(response))}", $"{label}: sent {Convert.ToHexString(frame)} · response {(response is null ? "none" : Convert.ToHexString(response))}");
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
            LabResult = Loc.T("Informe um nome e um quadro válido no formato FF <tam> <opcode> <len> <params>.", "Enter a name and a valid frame in the FF <size> <opcode> <len> <params> format.");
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
                var direction = item.Direction == AttDirection.HostToDevice ? Loc.T("app → fone", "app → buds") : Loc.T("fone → app", "buds → app");
                var channel = item.CharacteristicUuid is Guid id ? QcyUuids.Describe(id) : $"h{item.AttributeHandle:X4}";
                var decoded = string.Join("; ", item.QcyCommands.Select(command =>
                    command.Opcode == QcyOpcodes.RequestData && command.Parameters.Length == 1
                        ? Loc.T($"consulta {QcyOpcodes.Name(command.Parameters[0])}", $"query {QcyOpcodes.Name(command.Parameters[0])}")
                        : command.ToString()));
                CaptureLines.Add($"{item.Timestamp:HH:mm:ss.fff}  {direction}  {channel,-6} {Convert.ToHexString(item.Value)}  {decoded}");
            }

            CaptureSummary = Loc.T($"{relevant.Length} eventos QCY de {events.Count} eventos ATT. Copie um quadro \"app → fone\" para uma ação personalizada.", $"{relevant.Length} QCY events out of {events.Count} ATT events. Copy an \"app → buds\" frame into a custom action.");
        }
        catch (Exception exception)
        {
            CaptureSummary = Loc.T($"Não foi possível ler a captura: {exception.Message}", $"Could not read the capture: {exception.Message}");
        }
    }

    // ---------------- Infra ----------------

    private void RunDevice(Func<IQcyDeviceClient, Task<WriteOutcome>> action, string label, string? extra = null)
    {
        if (_client is not { State.IsConnected: true } client)
        {
            ShowNotice(Loc.T("Fone desconectado", "Earbuds disconnected"), Loc.T($"{label}: salvo nas preferências; conecte o fone para aplicar.", $"{label}: saved to preferences; connect the earbuds to apply."), InfoBarSeverity.Warning);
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
                (outcome == WriteOutcome.Confirmed ? Loc.T("Confirmado pelo fone.", "Confirmed by the earbuds.") : Loc.T("Enviado. Este firmware não oferece leitura para confirmar.", "Sent. This firmware offers no read-back to confirm.")) + extra,
                outcome == WriteOutcome.Confirmed ? InfoBarSeverity.Success : InfoBarSeverity.Informational));
        }
        catch (Exception exception)
        {
            OnUi(() =>
            {
                ShowNotice(Loc.T($"{label}: não aplicado", $"{label}: not applied"), Friendly(exception), InfoBarSeverity.Error);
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
                applied.Add(Loc.T("modo jogo", "game mode"));
            }

            if (_settings.SleepMode is bool sleep && state.SleepMode is bool currentSleep && sleep != currentSleep)
            {
                await client.SetSleepModeAsync(sleep);
                applied.Add(Loc.T("modo sono", "sleep mode"));
            }

            if (_settings.SoundBalance is byte balance && state.SoundBalance is byte currentBalance && balance != currentBalance)
            {
                await client.SetSoundBalanceAsync(balance);
                applied.Add(Loc.T("balanço", "balance"));
            }

            var custom = state.Product.Equalizer?.CustomPresetIndex;
            if (_settings.EqualizerPreset is byte preset && preset != state.EqualizerPreset)
            {
                if (preset == custom && state.CanWriteCustomEqualizer)
                {
                    await client.SetCustomEqualizerAsync(_settings.CustomEqualizer);
                    applied.Add(Loc.T("curva personalizada", "custom curve"));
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
                applied.Add(Loc.T("gestos", "gestures"));
            }

            if (applied.Count > 0)
            {
                OnUi(() => ShowNotice(Loc.T("Perfil reaplicado", "Profile reapplied"), string.Join(", ", applied), InfoBarSeverity.Success));
            }
        }
        catch (Exception exception)
        {
            OnUi(() => ShowNotice(Loc.T("Perfil não reaplicado por completo", "Profile not fully reapplied"), Friendly(exception), InfoBarSeverity.Warning));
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
                BatteryCaption = Loc.T("Leitura automática falhou; tentando de novo em breve", "Automatic read failed; retrying soon");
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
            AlertRequested?.Invoke(this, (Loc.T($"Bateria baixa no {DeviceTitle}", $"Low battery on {DeviceTitle}"), string.Join(" · ", alerts)));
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

    public IReadOnlyList<string> LanguageOptions { get; } =
        [Loc.T("Automático (idioma do Windows)", "Automatic (Windows language)"), "Português", "English"];

    /// <summary>0 = automático, 1 = português, 2 = inglês. Vale ao reiniciar o app.</summary>
    public int LanguageIndex
    {
        get => _settings.Language switch { Loc.Portuguese => 1, Loc.English => 2, _ => 0 };
        set
        {
            var language = value switch { 1 => Loc.Portuguese, 2 => Loc.English, _ => Loc.Automatic };
            if (language == _settings.Language)
            {
                return;
            }

            _settings.Language = language;
            Persist();
            OnPropertyChanged();
            ShowNotice("Idioma · Language", "Reinicie o DeskBuds para aplicar. · Restart DeskBuds to apply.", InfoBarSeverity.Informational);
        }
    }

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
        UnauthorizedAccessException => Loc.T("O Windows bloqueou o acesso ao Bluetooth. Verifique Configurações › Privacidade › Bluetooth.", "Windows blocked Bluetooth access. Check Settings › Privacy › Bluetooth."),
        OperationCanceledException => Loc.T("Operação Bluetooth cancelada.", "Bluetooth operation canceled."),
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
