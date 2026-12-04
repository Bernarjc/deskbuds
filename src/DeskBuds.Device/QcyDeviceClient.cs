using DeskBuds.Protocol;

namespace DeskBuds.Device;

/// <summary>
/// Sessão com um fone QCY: serializa comandos, remonta notificações, mantém o estado e só
/// declara sucesso quando o fone devolve o valor pedido.
/// </summary>
public sealed class QcyDeviceClient : IQcyDeviceClient
{
    public static readonly TimeSpan DefaultResponseTimeout = TimeSpan.FromSeconds(2.5);
    public static readonly TimeSpan DiscoveryResponseTimeout = TimeSpan.FromSeconds(1.2);

    private readonly IBluetoothDeviceConnection _connection;
    private readonly QcyServiceLayout _layout;
    private readonly SemaphoreSlim _commandLock = new(1, 1);
    private readonly Lock _stateLock = new();
    private readonly QcyFrameAssembler _assembler = new();
    private readonly TimeSpan _responseTimeout;
    private readonly TimeSpan _discoveryTimeout;
    private readonly HashSet<byte> _responded = [];
    private (byte Opcode, TaskCompletionSource<byte[]> Completion)? _pending;
    private int _disposed;

    private QcyDeviceClient(
        IBluetoothDeviceConnection connection,
        QcyProduct product,
        TimeSpan responseTimeout,
        TimeSpan discoveryTimeout,
        bool allowUnverifiedLayout)
    {
        _connection = connection;
        _layout = QcyServiceLayout.ForService(connection.ServiceUuid);
        _responseTimeout = responseTimeout;
        _discoveryTimeout = discoveryTimeout;
        var characteristics = connection.Characteristics;
        var present =
            characteristics.Any(info => info.Uuid == _layout.Command && info.CanWrite) &&
            characteristics.Any(info => info.Uuid == _layout.Notification && info.CanNotify);
        State = new QcyDeviceState
        {
            Product = product,
            Layout = _layout,
            IsConnected = connection.IsConnected,
            ConnectionName = connection.Name,
            Characteristics = characteristics.Select(info => info.Uuid).ToHashSet(),
            CommandChannelPresent = present,
            HasCommandChannel = present && (_layout.Verified || allowUnverifiedLayout),
        };

        _assembler.Discarded += bytes => Trace(TraceDirection.Error, _layout.Notification, bytes, Loc.T("bytes fora de quadro descartados", "out-of-frame bytes discarded"));
        _connection.ValueChanged += Connection_ValueChanged;
        _connection.Disconnected += Connection_Disconnected;
    }

    public QcyDeviceState State { get; private set; }

    public event EventHandler<QcyDeviceState>? StateChanged;
    public event EventHandler<ProtocolTraceEntry>? ProtocolTrace;

    public IReadOnlyCollection<GattCharacteristicInfo> Characteristics => _connection.Characteristics;

    public static async Task<QcyDeviceClient> CreateAsync(
        IBluetoothDeviceConnection connection,
        QcyProduct product,
        CancellationToken cancellationToken = default,
        TimeSpan? responseTimeout = null,
        TimeSpan? discoveryTimeout = null,
        Action<QcyDeviceClient>? beforeRefresh = null,
        bool allowUnverifiedLayout = false)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var client = new QcyDeviceClient(
            connection,
            product,
            responseTimeout ?? DefaultResponseTimeout,
            discoveryTimeout ?? DiscoveryResponseTimeout,
            allowUnverifiedLayout);
        try
        {
            beforeRefresh?.Invoke(client);
            await client.InitializeAsync(cancellationToken);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        var characteristics = _connection.Characteristics;
        Trace(TraceDirection.Info, _layout.Service, [], Loc.T("serviço ", "service ") + _layout.Name + (_layout.Verified ? string.Empty : Loc.T(" · protocolo ainda não verificado neste layout", " · protocol not yet verified on this layout")));
        if (State.CommandChannelPresent)
        {
            // Inscrever-se é inofensivo e permite observar o que o fone envia por conta própria.
            await _connection.SubscribeAsync(_layout.Notification, cancellationToken);
            if (!State.HasCommandChannel)
            {
                Trace(TraceDirection.Info, _layout.Command, [], Loc.T("consultas automáticas desligadas até o protocolo deste layout ser confirmado", "automatic queries off until this layout's protocol is confirmed"));
            }
        }
        else
        {
            Trace(TraceDirection.Info, null, [], Loc.T("canal de comandos ausente: só características diretas", "no command channel: direct characteristics only"));
        }

        if (characteristics.Any(info => info.Uuid == QcyUuids.Battery && info.CanNotify))
        {
            try
            {
                await _connection.SubscribeAsync(QcyUuids.Battery, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Trace(TraceDirection.Error, QcyUuids.Battery, [], Loc.T($"inscrição falhou: {exception.Message}", $"subscription failed: {exception.Message}"));
            }
        }

        if (!State.CommandChannelPresent && !characteristics.Any(info => info.CanRead))
        {
            throw new NotSupportedException(Loc.T("O serviço A001 deste fone não expõe nenhum canal QCY utilizável.", "This model's A001 service exposes no usable QCY channel."));
        }

        await RefreshAsync(cancellationToken);
    }

    /// <summary>Relê tudo o que o fone expõe. Consultas 0xFE são somente leitura.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        var product = State.Product;
        await RefreshBatteryAsync(cancellationToken);

        var version = await TryReadAsync(QcyUuids.FirmwareVersion, cancellationToken);
        if (QcyFirmwareVersion.Format(version ?? []) is string formatted)
        {
            UpdateState(state => state with { FirmwareVersion = formatted });
        }

        await ReadEqualizerCharacteristicAsync(cancellationToken);
        await ReadKeyFunctionsAsync(cancellationToken);

        if (!State.HasCommandChannel)
        {
            return;
        }

        var queries = new List<byte>();
        void AddIf(QcyFeature feature, byte opcode)
        {
            if (product.Supports(feature))
            {
                queries.Add(opcode);
            }
        }

        AddIf(QcyFeature.GameMode, QcyOpcodes.GameMode);
        AddIf(QcyFeature.SleepMode, QcyOpcodes.SleepMode);
        AddIf(QcyFeature.AutoPowerOff, QcyOpcodes.AutoPowerOff);
        AddIf(QcyFeature.SoundBalance, QcyOpcodes.SoundBalance);
        AddIf(QcyFeature.DeviceName, QcyOpcodes.DeviceName);
        AddIf(QcyFeature.ToneVolume, QcyOpcodes.ToneVolume);

        foreach (var opcode in queries)
        {
            await QueryAsync(opcode, _discoveryTimeout, cancellationToken);
        }

        if (State.FirmwareVersion is null)
        {
            await QueryAsync(QcyOpcodes.Version, _discoveryTimeout, cancellationToken);
        }

        if (product.Supports(QcyFeature.Equalizer) && State.EqualizerCurve is null)
        {
            await QueryAsync(QcyOpcodes.EqualizerV2, _discoveryTimeout, cancellationToken);
            if (State.EqualizerCurve is null)
            {
                await QueryAsync(QcyOpcodes.EqualizerV1, _discoveryTimeout, cancellationToken);
            }
        }

        if (product.Supports(QcyFeature.KeyFunctions) && State.KeyFunctions.Count == 0)
        {
            await QueryAsync(QcyOpcodes.KeyFunctions, _discoveryTimeout, cancellationToken);
        }
    }

    public async Task RefreshBatteryAsync(CancellationToken cancellationToken = default)
    {
        var battery = await TryReadAsync(QcyUuids.Battery, cancellationToken);
        if (battery is { Length: >= 2 })
        {
            ApplyBattery(QcyBattery.Parse(battery));
            return;
        }

        if (State.HasCommandChannel)
        {
            await QueryAsync(QcyOpcodes.Battery, _discoveryTimeout, cancellationToken);
        }
    }

    public Task<WriteOutcome> SetGameModeAsync(bool enabled, CancellationToken cancellationToken = default) =>
        WriteAndVerifyAsync(
            QcyFeature.GameMode,
            QcyOpcodes.GameMode,
            QcyCommands.SetGameMode(enabled),
            response => QcyCommands.ParseToggle(response) == enabled,
            enabled ? Loc.T("modo jogo ligado", "game mode on") : Loc.T("modo jogo desligado", "game mode off"),
            cancellationToken);

    public Task<WriteOutcome> SetSleepModeAsync(bool enabled, CancellationToken cancellationToken = default) =>
        WriteAndVerifyAsync(
            QcyFeature.SleepMode,
            QcyOpcodes.SleepMode,
            QcyCommands.SetSleepMode(enabled),
            response => QcyCommands.ParseToggle(response) == enabled,
            enabled ? Loc.T("modo sono ligado", "sleep mode on") : Loc.T("modo sono desligado", "sleep mode off"),
            cancellationToken);

    /// <param name="minutes">null = nunca desligar.</param>
    public Task<WriteOutcome> SetAutoPowerOffAsync(ushort? minutes, CancellationToken cancellationToken = default)
    {
        var product = State.Product;
        var value = minutes ?? product.AutoPowerOffNeverValue;
        return WriteAndVerifyAsync(
            QcyFeature.AutoPowerOff,
            QcyOpcodes.AutoPowerOff,
            QcyCommands.SetAutoPowerOff(value),
            response => QcyCommands.ParseAutoPowerOff(response) is ushort reported &&
                (minutes is null ? QcyProductCatalog.IsAutoPowerOffNever(product, reported) : reported == value),
            minutes is null ? Loc.T("desligamento automático: nunca", "auto power-off: never") : Loc.T($"desligamento automático: {minutes} min", $"auto power-off: {minutes} min"),
            cancellationToken);
    }

    public Task<WriteOutcome> SetSoundBalanceAsync(int value, CancellationToken cancellationToken = default)
    {
        var clamped = (byte)Math.Clamp(value, 0, 100);
        return WriteAndVerifyAsync(
            QcyFeature.SoundBalance,
            QcyOpcodes.SoundBalance,
            QcyCommands.SetSoundBalance(clamped),
            response => QcyCommands.ParseSoundBalance(response) == clamped,
            Loc.T($"balanço {clamped}", $"balance {clamped}"),
            cancellationToken);
    }

    public Task<WriteOutcome> SetToneVolumeAsync(double percentage, CancellationToken cancellationToken = default)
    {
        var maximum = State.ToneVolumeMaximum;
        var value = (byte)Math.Clamp((int)Math.Round(percentage / 100 * maximum), 0, maximum);
        return WriteAndVerifyAsync(
            QcyFeature.ToneVolume,
            QcyOpcodes.ToneVolume,
            QcyPacket.Pack(QcyOpcodes.ToneVolume, [value]),
            response => response.Length >= 1 && response[0] == value,
            Loc.T($"volume dos avisos {value}/{maximum}", $"prompt volume {value}/{maximum}"),
            cancellationToken);
    }

    public Task<WriteOutcome> SetDeviceNameAsync(string name, CancellationToken cancellationToken = default)
    {
        var expected = System.Text.Encoding.UTF8.GetString(QcyCommands.EncodeDeviceName(name));
        return WriteAndVerifyAsync(
            QcyFeature.DeviceName,
            QcyOpcodes.DeviceName,
            QcyCommands.SetDeviceName(name),
            response => QcyCommands.ParseDeviceName(response) == expected,
            Loc.T($"nome \"{expected}\"", $"name \"{expected}\""),
            cancellationToken);
    }

    /// <summary>Seleciona um preset escrevendo o índice direto em 000B.</summary>
    public async Task<WriteOutcome> SetEqualizerPresetAsync(byte presetIndex, CancellationToken cancellationToken = default)
    {
        if (!State.CanSelectEqualizerPreset)
        {
            throw new NotSupportedException(Loc.T("Este firmware não expõe a característica de EQ 000B.", "This firmware does not expose the 000B EQ characteristic."));
        }

        await WriteCharacteristicAsync(QcyUuids.Equalizer, QcyCommands.SelectEqualizerPreset(presetIndex), cancellationToken);
        await Task.Delay(150, cancellationToken);
        var verified = await VerifyEqualizerAsync(curve => curve.PresetIndex == presetIndex, preset => preset == presetIndex, cancellationToken);
        return verified switch
        {
            true => WriteOutcome.Confirmed,
            null => WriteOutcome.SentUnconfirmed,
            false => throw new DeviceRejectedException(
                Loc.T($"O fone informou o preset {State.EqualizerPreset?.ToString() ?? "?"}, mas o app pediu {presetIndex}.", $"The earbuds reported preset {State.EqualizerPreset?.ToString() ?? "?"}, but the app asked for {presetIndex}.")),
        };
    }

    /// <summary>Grava uma curva personalizada preservando frequências, Q e tipos do firmware.</summary>
    public async Task<WriteOutcome> SetCustomEqualizerAsync(IReadOnlyList<double> gains, CancellationToken cancellationToken = default)
    {
        var state = State;
        if (!state.CanWriteCustomEqualizer || state.EqualizerCurve is null)
        {
            throw new NotSupportedException(Loc.T("Nenhum caminho de gravação de EQ personalizado foi detectado neste firmware.", "No custom EQ write path was detected on this firmware."));
        }

        var spec = state.Product.Equalizer;
        var customIndex = spec?.CustomPresetIndex ?? state.EqualizerCurve.PresetIndex;
        var curve = state.EqualizerCurve.WithGains(gains, customIndex, spec?.MinGain ?? -6, spec?.MaxGain ?? 6);

        if (state.EqualizerWritePath == EqualizerWritePath.DirectCharacteristic)
        {
            await WriteCharacteristicAsync(QcyUuids.Equalizer, curve.ToBytes(), cancellationToken);
            await Task.Delay(150, cancellationToken);
            var verified = await VerifyEqualizerAsync(read => read.GainsMatch(curve.Gains), null, cancellationToken);
            return verified switch
            {
                true => WriteOutcome.Confirmed,
                null => WriteOutcome.SentUnconfirmed,
                false => throw new DeviceRejectedException(Loc.T("O fone devolveu uma curva diferente da enviada.", "The earbuds returned a different curve from the one sent.")),
            };
        }

        var opcode = state.EqualizerWritePath == EqualizerWritePath.CommandV1 ? QcyOpcodes.EqualizerV1 : QcyOpcodes.EqualizerV2;
        return await WriteAndVerifyAsync(
            QcyFeature.Equalizer,
            opcode,
            curve.ToCommandFrame(),
            response => QcyEqualizerCurve.Parse(response, curve.Bands.Count, curve.Format)?.GainsMatch(curve.Gains) == true,
            Loc.T("curva personalizada", "custom curve"),
            cancellationToken);
    }

    /// <summary>Altera gestos preservando todas as teclas que não foram editadas.</summary>
    public async Task<WriteOutcome> SetKeyFunctionsAsync(IReadOnlyDictionary<byte, byte> changes, CancellationToken cancellationToken = default)
    {
        var current = State.KeyFunctions;
        if (current.Count == 0 || !State.Characteristics.Contains(QcyUuids.KeyFunctions))
        {
            throw new NotSupportedException(Loc.T("O mapa de gestos (000D) não foi lido nesta conexão.", "The gesture map (000D) was not read on this connection."));
        }

        var unknown = changes.Keys.Where(key => !current.ContainsKey(key)).ToArray();
        if (unknown.Length > 0)
        {
            throw new ArgumentException(Loc.T("O fone não informou as teclas ", "The earbuds did not report keys ") + string.Join(", ", unknown.Select(key => $"0x{key:X2}")) + ".");
        }

        await WriteCharacteristicAsync(QcyUuids.KeyFunctions, QcyKeyFunctions.Encode(current, changes), cancellationToken);
        await Task.Delay(100, cancellationToken);
        var read = await ReadKeyFunctionsAsync(cancellationToken);
        if (read is null)
        {
            return WriteOutcome.SentUnconfirmed;
        }

        foreach (var pair in changes)
        {
            if (!read.TryGetValue(pair.Key, out var value) || value != pair.Value)
            {
                throw new DeviceRejectedException(Loc.T($"A tecla 0x{pair.Key:X2} ficou com outra função após a gravação.", $"Key 0x{pair.Key:X2} has a different function after writing."));
            }
        }

        return WriteOutcome.Confirmed;
    }

    /// <summary>Restaura configurações de fábrica sem apagar pareamentos.</summary>
    public Task ResetDefaultsAsync(CancellationToken cancellationToken = default) =>
        SendResetAsync(0x01, QcyCommands.ResetDefaultsFrame(), cancellationToken);

    /// <summary>Apaga os registros de pareamento. O fone normalmente desconecta em seguida.</summary>
    public Task ClearPairingAsync(CancellationToken cancellationToken = default) =>
        SendResetAsync(0x02, QcyCommands.ClearPairingFrame(), cancellationToken);

    // ----- Laboratório de protocolo -----

    /// <summary>Envia uma consulta 0xFE e devolve os parâmetros da resposta (ou null).</summary>
    public Task<byte[]?> QueryAsync(byte opcode, CancellationToken cancellationToken = default) =>
        QueryAsync(opcode, _responseTimeout, cancellationToken, explicitRequest: true);

    /// <summary>Envia um quadro arbitrário pelo 1001 e espera a resposta de <paramref name="expectOpcode"/>.</summary>
    public async Task<byte[]?> SendRawFrameAsync(byte[] frame, byte? expectOpcode, CancellationToken cancellationToken = default)
    {
        if (!QcyPacket.IsWellFormed(frame))
        {
            throw new ArgumentException(Loc.T("O quadro não segue o formato FF <tam> <opcode> <len> <params>.", "The frame does not follow the FF <size> <opcode> <len> <params> format."), nameof(frame));
        }

        if (!State.CommandChannelPresent)
        {
            throw new NotSupportedException(Loc.T("Este fone não expõe um canal de comandos.", "These earbuds do not expose a command channel."));
        }

        if (expectOpcode is byte opcode)
        {
            return await SendAndAwaitAsync(opcode, frame, _responseTimeout, cancellationToken);
        }

        await _commandLock.WaitAsync(cancellationToken);
        try
        {
            await WriteCommandChannelAsync(frame, cancellationToken);
            return null;
        }
        finally
        {
            _commandLock.Release();
        }
    }

    public bool IsValidRawFrame(byte[] frame) => QcyPacket.IsWellFormed(frame);

    public async Task<byte[]> ReadCharacteristicAsync(Guid uuid, CancellationToken cancellationToken = default)
    {
        var value = await _connection.ReadAsync(uuid, cancellationToken);
        Trace(TraceDirection.Rx, uuid, value, Loc.T("leitura direta", "direct read"));
        return value;
    }

    public Task WriteCharacteristicRawAsync(Guid uuid, byte[] value, CancellationToken cancellationToken = default) =>
        WriteCharacteristicAsync(uuid, value, cancellationToken);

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

    // ----- Implementação -----

    private async Task SendResetAsync(byte v1Value, byte[] frame, CancellationToken cancellationToken)
    {
        if (State.Characteristics.Contains(QcyUuids.ResetV1) &&
            _connection.Characteristics.Any(info => info.Uuid == QcyUuids.ResetV1 && info.CanWrite))
        {
            await WriteCharacteristicAsync(QcyUuids.ResetV1, [v1Value], cancellationToken);
            return;
        }

        if (!State.HasCommandChannel)
        {
            throw new NotSupportedException(Loc.T("O fone não expõe 000A nem o canal de comandos.", "The earbuds expose neither 000A nor the command channel."));
        }

        await _commandLock.WaitAsync(cancellationToken);
        try
        {
            await WriteCommandChannelAsync(frame, cancellationToken);
        }
        finally
        {
            _commandLock.Release();
        }
    }

    private async Task<WriteOutcome> WriteAndVerifyAsync(
        QcyFeature feature,
        byte opcode,
        byte[] frame,
        Func<byte[], bool> matches,
        string description,
        CancellationToken cancellationToken)
    {
        var status = State.Status(feature);
        if (status == FeatureStatus.Unavailable)
        {
            throw new NotSupportedException(Loc.T($"Recurso indisponível nesta conexão ({description}).", $"Feature unavailable on this connection ({description})."));
        }

        var response = await SendAndAwaitAsync(opcode, frame, _responseTimeout, cancellationToken);
        if (response is null || !matches(response))
        {
            response = await QueryAsync(opcode, _responseTimeout, cancellationToken) ?? response;
        }

        if (response is null)
        {
            if (status == FeatureStatus.Expected)
            {
                Trace(TraceDirection.Info, _layout.Command, [], Loc.T($"{description}: enviado sem leitura de confirmação", $"{description}: sent without confirmation read"));
                return WriteOutcome.SentUnconfirmed;
            }

            throw new DeviceNotConfirmedException(Loc.T($"O fone não confirmou: {description}. A mudança não foi considerada aplicada.", $"The earbuds did not confirm: {description}. The change was not considered applied."));
        }

        if (!matches(response))
        {
            throw new DeviceRejectedException(Loc.T($"O fone respondeu {Convert.ToHexString(response)} em vez de {description}.", $"The earbuds replied {Convert.ToHexString(response)} instead of {description}."));
        }

        return WriteOutcome.Confirmed;
    }

    /// <returns>true = confere; false = diverge; null = sem como verificar.</returns>
    private async Task<bool?> VerifyEqualizerAsync(
        Func<QcyEqualizerCurve, bool> curveMatches,
        Func<byte, bool>? presetMatches,
        CancellationToken cancellationToken)
    {
        var direct = await ReadEqualizerCharacteristicAsync(cancellationToken);
        if (direct is { Length: > 0 })
        {
            var curve = QcyEqualizerCurve.Parse(direct, State.Product.Equalizer?.Frequencies.Count, State.EqualizerCurve?.Format);
            if (curve is not null)
            {
                return curveMatches(curve);
            }

            if (presetMatches is not null)
            {
                return presetMatches(direct[0]);
            }
        }

        if (State.HasCommandChannel && State.EqualizerWritePath is EqualizerWritePath.CommandV1 or EqualizerWritePath.CommandV2)
        {
            var opcode = State.EqualizerWritePath == EqualizerWritePath.CommandV1 ? QcyOpcodes.EqualizerV1 : QcyOpcodes.EqualizerV2;
            var response = await QueryAsync(opcode, _responseTimeout, cancellationToken);
            var curve = response is null ? null : QcyEqualizerCurve.Parse(response, State.EqualizerCurve?.Bands.Count, State.EqualizerCurve?.Format);
            if (curve is not null)
            {
                return curveMatches(curve);
            }
        }

        return null;
    }

    private async Task<byte[]?> ReadEqualizerCharacteristicAsync(CancellationToken cancellationToken)
    {
        var data = await TryReadAsync(QcyUuids.Equalizer, cancellationToken);
        if (data is not { Length: > 0 })
        {
            return data;
        }

        var expectedBands = State.Product.Equalizer?.Frequencies.Count;
        var curve = QcyEqualizerCurve.Parse(data, expectedBands, State.EqualizerCurve?.Format);
        var writable = _connection.Characteristics.Any(info => info.Uuid == QcyUuids.Equalizer && info.CanWrite);
        UpdateState(state => state with
        {
            EqualizerPreset = curve?.PresetIndex ?? data[0],
            EqualizerCurve = curve ?? state.EqualizerCurve,
            EqualizerWritePath = curve is not null && writable && state.EqualizerWritePath == EqualizerWritePath.None
                ? EqualizerWritePath.DirectCharacteristic
                : state.EqualizerWritePath,
        });
        return data;
    }

    private async Task<IReadOnlyDictionary<byte, byte>?> ReadKeyFunctionsAsync(CancellationToken cancellationToken)
    {
        var data = await TryReadAsync(QcyUuids.KeyFunctions, cancellationToken);
        if (data is null || data.Length == 0 || data.Length % 2 != 0)
        {
            return null;
        }

        var map = QcyKeyFunctions.Parse(data);
        UpdateState(state => state with { KeyFunctions = map });
        return map;
    }

    private async Task<byte[]?> TryReadAsync(Guid characteristic, CancellationToken cancellationToken)
    {
        if (!_connection.Characteristics.Any(info => info.Uuid == characteristic && info.CanRead))
        {
            return null;
        }

        try
        {
            var value = await _connection.ReadAsync(characteristic, cancellationToken);
            Trace(TraceDirection.Rx, characteristic, value, Loc.T("leitura", "read"));
            return value;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Trace(TraceDirection.Error, characteristic, [], Loc.T($"leitura falhou: {exception.Message}", $"read failed: {exception.Message}"));
            return null;
        }
    }

    private async Task WriteCharacteristicAsync(Guid uuid, byte[] value, CancellationToken cancellationToken)
    {
        await _commandLock.WaitAsync(cancellationToken);
        try
        {
            Trace(TraceDirection.Tx, uuid, value, Loc.T("escrita direta", "direct write"));
            await _connection.WriteAsync(uuid, value, cancellationToken);
        }
        finally
        {
            _commandLock.Release();
        }
    }

    private async Task<byte[]?> QueryAsync(byte opcode, TimeSpan timeout, CancellationToken cancellationToken, bool explicitRequest = false)
    {
        if (!(State.HasCommandChannel || (explicitRequest && State.CommandChannelPresent)))
        {
            return null;
        }

        var response = await SendAndAwaitAsync(opcode, QcyCommands.Request(opcode), timeout, cancellationToken);
        if (response is null)
        {
            Trace(TraceDirection.Info, _layout.Command, [], Loc.T($"consulta {QcyOpcodes.Name(opcode)}: sem resposta", $"query {QcyOpcodes.Name(opcode)}: no response"));
        }

        return response;
    }

    private async Task<byte[]?> SendAndAwaitAsync(byte expectedOpcode, byte[] frame, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _commandLock.WaitAsync(cancellationToken);
        var completion = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            lock (_stateLock)
            {
                _pending = (expectedOpcode, completion);
            }

            await WriteCommandChannelAsync(frame, cancellationToken);
            try
            {
                return await completion.Task.WaitAsync(timeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                return null;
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

    private async Task WriteCommandChannelAsync(byte[] frame, CancellationToken cancellationToken)
    {
        var commands = QcyPacket.Parse(frame);
        Trace(TraceDirection.Tx, _layout.Command, frame, string.Join("; ", commands));
        await _connection.WriteAsync(_layout.Command, frame, cancellationToken);
    }

    private void Connection_ValueChanged(object? sender, GattValueChangedEventArgs args)
    {
        if (args.CharacteristicUuid == QcyUuids.Battery)
        {
            Trace(TraceDirection.Rx, QcyUuids.Battery, args.Value, Loc.T("notificação de bateria", "battery notification"));
            if (args.Value.Length >= 2)
            {
                ApplyBattery(QcyBattery.Parse(args.Value));
            }

            return;
        }

        if (args.CharacteristicUuid != _layout.Notification)
        {
            Trace(TraceDirection.Rx, args.CharacteristicUuid, args.Value, Loc.T("notificação", "notification"));
            return;
        }

        if (!_layout.Verified && (args.Value.Length == 0 || args.Value[0] != QcyPacket.StartOfFrame))
        {
            // Layout ainda não verificado: registra o que chegar, mesmo fora do formato esperado.
            Trace(TraceDirection.Rx, _layout.Notification, args.Value, Loc.T("notificação fora do formato FF (layout não verificado)", "notification outside the FF format (unverified layout)"));
        }

        foreach (var frame in _assembler.Append(args.Value))
        {
            var commands = QcyPacket.Parse(frame);
            Trace(TraceDirection.Rx, _layout.Notification, frame, string.Join("; ", commands));
            foreach (var command in commands)
            {
                ApplyCommand(command);
                TaskCompletionSource<byte[]>? completion = null;
                lock (_stateLock)
                {
                    if (_pending is { } pending && pending.Opcode == command.Opcode)
                    {
                        completion = pending.Completion;
                    }
                }

                completion?.TrySetResult(command.Parameters);
            }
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
        TaskCompletionSource<byte[]>? completion;
        lock (_stateLock)
        {
            completion = _pending?.Completion;
            _pending = null;
        }

        completion?.TrySetException(exception);
    }

    private void ApplyCommand(QcyCommand command)
    {
        var parameters = command.Parameters;
        IReadOnlySet<byte> responded;
        lock (_stateLock)
        {
            _responded.Add(command.Opcode);
            responded = _responded.ToHashSet();
        }

        UpdateState(state => state with { RespondedOpcodes = responded });

        switch (command.Opcode)
        {
            case QcyOpcodes.GameMode when QcyCommands.ParseToggle(parameters) is bool game:
                UpdateState(state => state with { GameMode = game });
                break;
            case QcyOpcodes.SleepMode when QcyCommands.ParseToggle(parameters) is bool sleep:
                UpdateState(state => state with { SleepMode = sleep });
                break;
            case QcyOpcodes.AutoPowerOff when QcyCommands.ParseAutoPowerOff(parameters) is ushort minutes:
                UpdateState(state => state with { AutoPowerOffMinutes = minutes });
                break;
            case QcyOpcodes.SoundBalance when QcyCommands.ParseSoundBalance(parameters) is byte balance:
                UpdateState(state => state with { SoundBalance = balance });
                break;
            case QcyOpcodes.DeviceName when QcyCommands.ParseDeviceName(parameters) is string name:
                UpdateState(state => state with { ReportedName = name });
                break;
            case QcyOpcodes.ToneVolume when parameters.Length >= 1:
                UpdateState(state => state with
                {
                    ToneVolume = parameters[0],
                    ToneVolumeMaximum = parameters.Length >= 2 && parameters[1] > 0 ? parameters[1] : state.ToneVolumeMaximum,
                });
                break;
            case QcyOpcodes.Battery when parameters.Length >= 2:
                ApplyBattery(QcyBattery.Parse(parameters));
                break;
            case QcyOpcodes.Version when QcyFirmwareVersion.Format(parameters) is string version:
                UpdateState(state => state with { FirmwareVersion = version });
                break;
            case QcyOpcodes.EqualizerV1 or QcyOpcodes.EqualizerV2:
                var format = command.Opcode == QcyOpcodes.EqualizerV1 ? QcyEqualizerFormat.V1 : QcyEqualizerFormat.V2;
                var curve = QcyEqualizerCurve.TryParse(parameters, format);
                if (curve is not null)
                {
                    var path = format == QcyEqualizerFormat.V1 ? EqualizerWritePath.CommandV1 : EqualizerWritePath.CommandV2;
                    UpdateState(state => state with
                    {
                        EqualizerCurve = curve,
                        EqualizerPreset = curve.PresetIndex,
                        EqualizerWritePath = state.EqualizerWritePath == EqualizerWritePath.DirectCharacteristic ? state.EqualizerWritePath : path,
                    });
                }
                break;
            case QcyOpcodes.KeyFunctions when parameters.Length >= 2 && parameters.Length % 2 == 0:
                UpdateState(state => state with { KeyFunctions = QcyKeyFunctions.Parse(parameters) });
                break;
        }
    }

    private void ApplyBattery(QcyBattery battery) =>
        UpdateState(state => state with
        {
            Battery = battery.MergeOver(state.Battery),
            BatteryUpdatedAt = DateTimeOffset.Now,
        });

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

    private void Trace(TraceDirection direction, Guid? channel, byte[] bytes, string description) =>
        ProtocolTrace?.Invoke(this, new ProtocolTraceEntry(
            DateTimeOffset.Now,
            direction,
            channel is Guid uuid ? QcyUuids.Describe(uuid) : "—",
            bytes,
            description));
}
