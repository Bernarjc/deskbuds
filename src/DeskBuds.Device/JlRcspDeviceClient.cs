using DeskBuds.Protocol;
using DeskBuds.Protocol.Jieli;

namespace DeskBuds.Device;

/// <summary>
/// Cliente do QCY Buds (serviço A002, RCSP da Jieli). Só implementa o que foi observado no app
/// oficial: leitura de ajustes, presets de EQ, gestos, modo jogo e consultas QCY pelo túnel FF.
/// Toda escrita é conferida relendo o valor no fone.
/// </summary>
public sealed class JlRcspDeviceClient : IQcyDeviceClient
{
    private static readonly IReadOnlySet<QcyFeature> Implemented = new HashSet<QcyFeature>
    {
        QcyFeature.Equalizer, QcyFeature.KeyFunctions, QcyFeature.GameMode, QcyFeature.AutoPowerOff, QcyFeature.ToneVolume,
    };

    private readonly IBluetoothDeviceConnection _connection;
    private readonly QcyServiceLayout _layout;
    private readonly SemaphoreSlim _commandLock = new(1, 1);
    private readonly Lock _stateLock = new();
    private readonly JlRcspAssembler _assembler = new();
    private readonly TimeSpan _timeout;
    private (byte Sequence, TaskCompletionSource<JlRcspFrame> Completion)? _pending;
    private byte _sequence;
    private int _disposed;

    private JlRcspDeviceClient(IBluetoothDeviceConnection connection, QcyProduct product, TimeSpan timeout)
    {
        _connection = connection;
        _layout = QcyServiceLayout.ForService(connection.ServiceUuid);
        _timeout = timeout;
        State = new QcyDeviceState
        {
            Product = product,
            Layout = _layout,
            IsConnected = connection.IsConnected,
            ConnectionName = connection.Name,
            Characteristics = connection.Characteristics.Select(info => info.Uuid).ToHashSet(),
            CommandChannelPresent = true,
            HasCommandChannel = true,
            ImplementedFeatures = Implemented,
            PresetCommandAvailable = true,
            KeyCommandAvailable = true,
        };

        _connection.ValueChanged += Connection_ValueChanged;
        _connection.Disconnected += Connection_Disconnected;
    }

    public QcyDeviceState State { get; private set; }
    public IReadOnlyCollection<GattCharacteristicInfo> Characteristics => _connection.Characteristics;

    public event EventHandler<QcyDeviceState>? StateChanged;
    public event EventHandler<ProtocolTraceEntry>? ProtocolTrace;

    public static async Task<JlRcspDeviceClient> CreateAsync(
        IBluetoothDeviceConnection connection,
        QcyProduct product,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null,
        Action<JlRcspDeviceClient>? beforeRefresh = null)
    {
        var client = new JlRcspDeviceClient(connection, product, timeout ?? TimeSpan.FromSeconds(2.5));
        try
        {
            beforeRefresh?.Invoke(client);
            client.Trace(TraceDirection.Info, client._layout.Service, [], Loc.T($"serviço {client._layout.Name}", $"service {client._layout.Name}"));
            await connection.SubscribeAsync(client._layout.Notification, cancellationToken);
            await client.RefreshAsync(cancellationToken);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        // Mesma sequência de leituras que o app oficial faz ao abrir.
        await ReadSettingsAsync(QcyBudsRcsp.AllSettings, cancellationToken);
        await ReadEqualizerAsync(cancellationToken);
        await QueryAsync(QcyOpcodes.AutoPowerOff, cancellationToken);
        await QueryAsync(QcyOpcodes.ToneVolume, cancellationToken);
    }

    public Task RefreshBatteryAsync(CancellationToken cancellationToken = default) =>
        ReadSettingsAsync(QcyBudsRcsp.PollSettings, cancellationToken);

    public async Task<WriteOutcome> SetGameModeAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await SetSettingAsync(QcyBudsRcsp.SetGameModePayload(enabled), cancellationToken);
        var applied = await WaitUntilAsync(
            () => ReadSettingsAsync(QcyBudsRcsp.MaskFor(QcyBudsRcsp.SettingGameMode), cancellationToken),
            () => State.GameMode == enabled,
            cancellationToken);
        return applied
            ? WriteOutcome.Confirmed
            : throw new DeviceRejectedException((State.GameMode == true ? Loc.T("O fone continua com o modo jogo ligado.", "The earbuds still have game mode on.") : Loc.T("O fone continua com o modo jogo desligado.", "The earbuds still have game mode off.")));
    }

    public async Task<WriteOutcome> SetEqualizerPresetAsync(byte presetIndex, CancellationToken cancellationToken = default)
    {
        var mode = (byte)(presetIndex + 1);
        var response = await SendAsync(JlRcsp.OpSetSysInfo, QcyBudsRcsp.SetEqualizerModePayload(mode), cancellationToken);
        EnsureOk(response, Loc.T("preset de EQ", "EQ preset"));
        var applied = await WaitUntilAsync(
            () => ReadEqualizerAsync(cancellationToken),
            () => State.EqualizerPreset == presetIndex,
            cancellationToken);
        return applied
            ? WriteOutcome.Confirmed
            : throw new DeviceRejectedException(Loc.T($"O fone informou o preset {State.EqualizerPreset}, mas o app pediu {presetIndex}.", $"The earbuds reported preset {State.EqualizerPreset}, but the app asked for {presetIndex}."));
    }

    public async Task<WriteOutcome> SetKeyFunctionsAsync(IReadOnlyDictionary<byte, byte> changes, CancellationToken cancellationToken = default)
    {
        var current = State.KeyFunctions;
        foreach (var key in changes.Keys.Where(key => !current.ContainsKey(key)))
        {
            throw new ArgumentException(Loc.T($"O fone não informou a tecla 0x{key:X2}.", $"The earbuds did not report key 0x{key:X2}."));
        }

        foreach (var (keyId, function) in changes)
        {
            var (side, gesture) = QcyBudsRcsp.FromKeyId(keyId);
            await SetSettingAsync(QcyBudsRcsp.SetGesturePayload(side, gesture, function), cancellationToken);
        }

        await WaitUntilAsync(
            () => ReadSettingsAsync(QcyBudsRcsp.MaskFor(QcyBudsRcsp.SettingKeys), cancellationToken),
            () => changes.All(pair => State.KeyFunctions.TryGetValue(pair.Key, out var value) && value == pair.Value),
            cancellationToken);
        foreach (var (keyId, function) in changes)
        {
            if (!State.KeyFunctions.TryGetValue(keyId, out var read) || read != function)
            {
                throw new DeviceRejectedException(Loc.T($"A tecla 0x{keyId:X2} ficou com outra função após a gravação.", $"Key 0x{keyId:X2} has a different function after writing."));
            }
        }

        return WriteOutcome.Confirmed;
    }

    /// <summary>
    /// Desligamento automático pelo túnel QCY (comando 0x14). A leitura foi vista na captura; a
    /// escrita segue o mesmo formato e só é aceita se a releitura devolver o valor pedido.
    /// </summary>
    public async Task<WriteOutcome> SetAutoPowerOffAsync(ushort? minutes, CancellationToken cancellationToken = default)
    {
        var value = minutes ?? ushort.MaxValue;
        var parameters = new byte[] { (byte)(value & 0xFF), (byte)(value >> 8), 0, 0 };
        await SendAsync(JlRcsp.OpQcyPassthrough, QcyBudsRcsp.PassthroughPayload(QcyOpcodes.AutoPowerOff, parameters), cancellationToken);
        await QueryAsync(QcyOpcodes.AutoPowerOff, cancellationToken);
        var read = State.AutoPowerOffMinutes;
        var ok = minutes is null
            ? read is ushort r && QcyProductCatalog.IsAutoPowerOffNever(State.Product, r)
            : read == value;
        return ok ? WriteOutcome.Confirmed : throw new DeviceRejectedException(Loc.T($"O fone continua com {read?.ToString() ?? "?"} min.", $"The earbuds still have {read?.ToString() ?? "?"} min."));
    }

    public Task<WriteOutcome> SetSleepModeAsync(bool enabled, CancellationToken cancellationToken = default) => NotCaptured(Loc.T("modo sono", "sleep mode"));
    public Task<WriteOutcome> SetSoundBalanceAsync(int value, CancellationToken cancellationToken = default) => NotCaptured(Loc.T("balanço", "balance"));
    public Task<WriteOutcome> SetToneVolumeAsync(double percentage, CancellationToken cancellationToken = default) => NotCaptured(Loc.T("volume dos avisos", "prompt volume"));
    public Task<WriteOutcome> SetDeviceNameAsync(string name, CancellationToken cancellationToken = default) => NotCaptured(Loc.T("renomear", "rename"));
    public Task<WriteOutcome> SetCustomEqualizerAsync(IReadOnlyList<double> gains, CancellationToken cancellationToken = default) => NotCaptured(Loc.T("EQ personalizado", "custom EQ"));
    public Task ResetDefaultsAsync(CancellationToken cancellationToken = default) => NotCaptured(Loc.T("restaurar padrões", "restore defaults"));
    public Task ClearPairingAsync(CancellationToken cancellationToken = default) => NotCaptured(Loc.T("apagar pareamentos", "clear pairings"));

    public async Task<byte[]?> QueryAsync(byte opcode, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            JlRcsp.OpQcyPassthrough,
            QcyBudsRcsp.PassthroughPayload(QcyOpcodes.RequestData, [opcode]),
            cancellationToken,
            throwOnTimeout: false);
        if (response is null || response.Payload.Length < 2 || response.Payload[0] != opcode)
        {
            Trace(TraceDirection.Info, _layout.Command, [], Loc.T($"consulta {QcyOpcodes.Name(opcode)}: sem dados", $"query {QcyOpcodes.Name(opcode)}: no data"));
            return null;
        }

        var parameters = response.Payload.AsSpan(2, Math.Min(response.Payload[1], response.Payload.Length - 2)).ToArray();
        ApplyQcyCommand(opcode, parameters);
        return parameters;
    }

    public bool IsValidRawFrame(byte[] frame) => JlRcsp.IsWellFormed(frame);

    public async Task<byte[]?> SendRawFrameAsync(byte[] frame, byte? expectOpcode, CancellationToken cancellationToken = default)
    {
        var parsed = JlRcsp.Parse(frame) ?? throw new ArgumentException(Loc.T("O quadro não segue o formato FE DC BA … EF.", "The frame does not follow the FE DC BA … EF format."), nameof(frame));
        if (parsed.IsResponse)
        {
            throw new ArgumentException(Loc.T("Envie um comando (flags C0 ou 80), não uma resposta.", "Send a command (flags C0 or 80), not a response."), nameof(frame));
        }

        // Regrava a sequência para não colidir com a sessão atual.
        var response = await SendAsync(parsed.Opcode, parsed.Payload, cancellationToken, throwOnTimeout: false, expectReply: parsed.Flags == JlRcspFrame.FlagCommandWithReply);
        return response is null ? null : [response.Status, .. response.Payload];
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _connection.ValueChanged -= Connection_ValueChanged;
        _connection.Disconnected -= Connection_Disconnected;
        FailPending(new OperationCanceledException(Loc.T("Conexão encerrada.", "Connection closed.")));
        await _connection.DisposeAsync();
    }

    // ---------------- implementação ----------------

    /// <summary>
    /// O QCY Buds aceita o comando (status 00) mas aplica um instante depois: uma releitura
    /// imediata devolvia o valor antigo e o app acusava recusa. Relê até 6 vezes (~1,5 s).
    /// Observado em hardware real em 2026-12-01.
    /// </summary>
    private static async Task<bool> WaitUntilAsync(Func<Task> read, Func<bool> matches, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            await Task.Delay(attempt == 0 ? 150 : 250, cancellationToken);
            await read();
            if (matches())
            {
                return true;
            }
        }

        return false;
    }

    private static Task<WriteOutcome> NotCaptured(string feature) =>
        throw new NotSupportedException(Loc.T($"{feature}: comando ainda não observado no app oficial deste fone.", $"{feature}: command not yet observed in this model's official app."));

    private async Task SetSettingAsync(byte[] payload, CancellationToken cancellationToken)
    {
        var response = await SendAsync(JlRcsp.OpSetSettings, payload, cancellationToken);
        EnsureOk(response, Loc.T("ajuste", "setting"));
        if (response!.Payload is [var result, ..] && result != 0)
        {
            throw new DeviceRejectedException(Loc.T($"O fone recusou o ajuste (código {result:X2}).", $"The earbuds rejected the setting (code {result:X2})."));
        }
    }

    private async Task ReadSettingsAsync(uint mask, CancellationToken cancellationToken)
    {
        var response = await SendAsync(JlRcsp.OpGetSettings, QcyBudsRcsp.GetSettingsPayload(mask), cancellationToken, throwOnTimeout: mask != QcyBudsRcsp.PollSettings);
        if (response is { Status: 0 })
        {
            ApplySettings(response.Payload);
        }
    }

    private async Task ReadEqualizerAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync(JlRcsp.OpGetSysInfo, QcyBudsRcsp.GetEqualizerPayload(), cancellationToken, throwOnTimeout: false);
        if (response is { Status: 0 })
        {
            ApplyEqualizer(response.Payload);
        }
    }

    private static void EnsureOk(JlRcspFrame? response, string what)
    {
        if (response is null)
        {
            throw new DeviceNotConfirmedException(Loc.T($"O fone não respondeu ao {what}.", $"The earbuds did not respond to the {what}."));
        }

        if (response.Status != 0)
        {
            throw new DeviceRejectedException(Loc.T($"O fone recusou o {what} (status {response.Status:X2}).", $"The earbuds rejected the {what} (status {response.Status:X2})."));
        }
    }

    private async Task<JlRcspFrame?> SendAsync(
        byte opcode,
        byte[] payload,
        CancellationToken cancellationToken,
        bool throwOnTimeout = true,
        bool expectReply = true)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _commandLock.WaitAsync(cancellationToken);
        var completion = new TaskCompletionSource<JlRcspFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var sequence = _sequence++;
            var frame = JlRcsp.PackCommand(opcode, sequence, payload, expectReply);
            if (expectReply)
            {
                lock (_stateLock)
                {
                    _pending = (sequence, completion);
                }
            }

            Trace(TraceDirection.Tx, _layout.Command, frame, JlRcsp.Parse(frame)!.ToString());
            await _connection.WriteAsync(_layout.Command, frame, cancellationToken);
            if (!expectReply)
            {
                return null;
            }

            try
            {
                return await completion.Task.WaitAsync(_timeout, cancellationToken);
            }
            catch (TimeoutException) when (!throwOnTimeout)
            {
                return null;
            }
            catch (TimeoutException)
            {
                throw new DeviceNotConfirmedException(Loc.T($"O fone não respondeu a {JlRcsp.OpcodeName(opcode)}.", $"The earbuds did not respond to {JlRcsp.OpcodeName(opcode)}."));
            }
        }
        finally
        {
            lock (_stateLock)
            {
                if (_pending?.Completion == completion)
                {
                    _pending = null;
                }
            }

            _commandLock.Release();
        }
    }

    private void Connection_ValueChanged(object? sender, GattValueChangedEventArgs args)
    {
        if (args.CharacteristicUuid != _layout.Notification)
        {
            return;
        }

        foreach (var bytes in _assembler.Append(args.Value))
        {
            var frame = JlRcsp.Parse(bytes);
            if (frame is null)
            {
                continue;
            }

            Trace(TraceDirection.Rx, _layout.Notification, bytes, frame.ToString());
            if (!frame.IsResponse)
            {
                if (frame.Opcode == JlRcsp.OpSysInfoNotify)
                {
                    ApplyEqualizer(frame.Payload);
                }

                continue;
            }

            TaskCompletionSource<JlRcspFrame>? completion = null;
            lock (_stateLock)
            {
                if (_pending is { } pending && pending.Sequence == frame.Sequence)
                {
                    completion = pending.Completion;
                }
            }

            completion?.TrySetResult(frame);
        }
    }

    private void Connection_Disconnected(object? sender, EventArgs args)
    {
        _assembler.Reset();
        UpdateState(state => state with { IsConnected = false });
        FailPending(new InvalidOperationException(Loc.T("O fone desconectou durante o comando.", "The earbuds disconnected during the command.")));
    }

    private void FailPending(Exception exception)
    {
        TaskCompletionSource<JlRcspFrame>? completion;
        lock (_stateLock)
        {
            completion = _pending?.Completion;
            _pending = null;
        }

        completion?.TrySetException(exception);
    }

    private void ApplySettings(byte[] payload)
    {
        foreach (var (type, value) in JlRcsp.ParseLtv(payload))
        {
            switch (type)
            {
                case QcyBudsRcsp.SettingBattery when value.Length >= 2:
                    var battery = QcyBattery.Parse(value);
                    UpdateState(state => state with { Battery = battery.MergeOver(state.Battery), BatteryUpdatedAt = DateTimeOffset.Now });
                    break;
                case QcyBudsRcsp.SettingName when value.Length > 0:
                    var name = System.Text.Encoding.UTF8.GetString(value).TrimEnd('\0').Trim();
                    UpdateState(state => state with { ReportedName = name.Length == 0 ? state.ReportedName : name });
                    break;
                case QcyBudsRcsp.SettingKeys:
                    var keys = QcyBudsRcsp.ParseKeys(value);
                    if (keys.Count > 0)
                    {
                        UpdateState(state => state with { KeyFunctions = keys });
                    }
                    break;
                case QcyBudsRcsp.SettingGameMode when QcyBudsRcsp.ParseGameMode(value) is bool game:
                    UpdateState(state => state with { GameMode = game });
                    break;
            }
        }
    }

    private void ApplyEqualizer(byte[] payload)
    {
        if (QcyBudsRcsp.ParseEqualizer(payload) is not { } equalizer)
        {
            return;
        }

        var presets = State.Product.Equalizer?.Presets.Count ?? 6;
        var logical = equalizer.Mode is >= 1 && equalizer.Mode <= presets
            ? (byte)(equalizer.Mode - 1)
            : (byte)presets; // fora da lista: mostrado como "Personalizado"
        UpdateState(state => state with { EqualizerPreset = logical });
    }

    private void ApplyQcyCommand(byte opcode, byte[] parameters)
    {
        switch (opcode)
        {
            case QcyOpcodes.AutoPowerOff when QcyCommands.ParseAutoPowerOff(parameters) is ushort minutes:
                UpdateState(state => state with { AutoPowerOffMinutes = minutes });
                break;
            case QcyOpcodes.ToneVolume when parameters.Length >= 1:
                UpdateState(state => state with
                {
                    ToneVolume = parameters[0],
                    ToneVolumeMaximum = parameters.Length >= 2 && parameters[1] > 0 ? parameters[1] : state.ToneVolumeMaximum,
                });
                break;
        }
    }

    private void UpdateState(Func<QcyDeviceState, QcyDeviceState> update)
    {
        QcyDeviceState state;
        lock (_stateLock)
        {
            State = update(State);
            state = State;
        }

        StateChanged?.Invoke(this, state);
    }

    private void Trace(TraceDirection direction, Guid channel, byte[] bytes, string description) =>
        ProtocolTrace?.Invoke(this, new ProtocolTraceEntry(DateTimeOffset.Now, direction, QcyUuids.Describe(channel), bytes, description));
}
