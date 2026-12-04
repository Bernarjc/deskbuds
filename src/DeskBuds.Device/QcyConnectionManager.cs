using DeskBuds.Protocol;

namespace DeskBuds.Device;

/// <summary>Fone lembrado localmente para reconectar sem esperar um anúncio.</summary>
public sealed record RememberedDevice(
    string Name,
    ulong? BluetoothAddress,
    ulong? ControlAddress,
    ulong? OtherAddress,
    ushort? VendorId)
{
    public QcyDeviceCandidate ToCandidate() => new(
        Name,
        BluetoothAddress ?? ControlAddress ?? OtherAddress ?? 0,
        ControlAddress,
        OtherAddress,
        VendorId,
        null,
        QcyBattery.Empty,
        null,
        DateTimeOffset.UtcNow,
        QcyCandidateSource.Remembered);

    public static RememberedDevice From(QcyDeviceCandidate candidate, RememberedDevice? previous) => new(
        candidate.Name,
        candidate.BluetoothAddress != 0 ? candidate.BluetoothAddress : previous?.BluetoothAddress,
        candidate.ControlAddress ?? previous?.ControlAddress,
        candidate.OtherAddress ?? previous?.OtherAddress,
        candidate.VendorId ?? previous?.VendorId);
}

/// <summary>
/// Descobre, conecta e reconecta o fone. Ordem: endereços lembrados → cache do Windows →
/// anúncios BLE (com parada antecipada assim que o alvo aparece).
/// </summary>
public sealed class QcyConnectionManager : IAsyncDisposable
{
    private readonly IBluetoothTransport _transport;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private CancellationTokenSource? _reconnectLoop;
    private IQcyDeviceClient? _client;

    public QcyConnectionManager(IBluetoothTransport transport)
    {
        _transport = transport;
    }

    public IQcyDeviceClient? Client => _client;

    public RememberedDevice? Remembered { get; set; }

    public TimeSpan ScanDuration { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>Libera consultas automáticas em layouts cujo protocolo ainda não foi confirmado (A002).</summary>
    public bool AllowUnverifiedLayout { get; set; }

    public event EventHandler<IQcyDeviceClient?>? ClientChanged;
    public event EventHandler<string>? StatusChanged;
    public event EventHandler<QcyDeviceCandidate>? CandidateSeen;
    public event EventHandler<RememberedDevice>? DeviceRemembered;
    public event EventHandler<ProtocolTraceEntry>? ProtocolTrace;
    public event EventHandler<WindowsBatteryEstimate>? WindowsBatteryFound;

    public bool IsConnected => _client?.State.IsConnected == true;

    /// <summary>Conecta automaticamente ao fone lembrado ou ao primeiro QCY Buds encontrado.</summary>
    public async Task<IQcyDeviceClient> ConnectAutomaticallyAsync(CancellationToken cancellationToken = default)
    {
        await _connectLock.WaitAsync(cancellationToken);
        try
        {
            if (_client?.State.IsConnected == true)
            {
                return _client;
            }

            await DisconnectCoreAsync();
            if (!await _transport.IsRadioOnAsync(cancellationToken))
            {
                throw new InvalidOperationException(Loc.T("O Bluetooth do PC está desligado.", "The PC's Bluetooth is off."));
            }

            var nameFilter = NameFilter();
            try
            {
                var estimate = await _transport.FindWindowsBatteryAsync(nameFilter, cancellationToken);
                if (estimate is not null)
                {
                    WindowsBatteryFound?.Invoke(this, estimate);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Report(Loc.T($"Estimativa de bateria do Windows indisponível: {exception.Message}", $"Windows battery estimate unavailable: {exception.Message}"));
            }

            var candidates = new List<QcyDeviceCandidate>();
            if (Remembered is not null)
            {
                candidates.Add(Remembered.ToCandidate());
            }

            Report(Loc.T("Procurando o fone já conhecido pelo Windows…", "Looking for the earbuds Windows already knows…"));
            candidates.AddRange(await _transport.FindCachedQcyDevicesAsync(nameFilter, cancellationToken));

            var client = await ConnectFirstAsync(candidates, cancellationToken);
            if (client is not null)
            {
                return client;
            }

            Report(Loc.T("Procurando anúncios BLE do fone… abra o estojo ou tire um fone dele.", "Looking for BLE advertisements… open the case or take an earbud out."));
            var advertised = await _transport.ScanAsync(ScanDuration, IsPreferredTarget, cancellationToken);
            foreach (var candidate in advertised)
            {
                CandidateSeen?.Invoke(this, candidate);
            }

            client = await ConnectFirstAsync(advertised.Where(IsAutoConnectTarget), cancellationToken);
            return client ?? throw new InvalidOperationException(advertised.Count == 0
                ? Loc.T("Nenhum fone QCY anunciou o canal de controle. Abra o estojo ou tire um fone dele e tente de novo.", "No QCY earbuds advertised the control channel. Open the case or take an earbud out and try again.")
                : Loc.T("Fones QCY foram encontrados, mas nenhum aceitou a conexão de controle. Escolha um na lista de dispositivos.", "QCY earbuds were found, but none accepted the control connection. Pick one from the device list."));
        }
        finally
        {
            _connectLock.Release();
        }
    }

    /// <summary>Varredura manual para o seletor de dispositivos.</summary>
    public Task<IReadOnlyList<QcyDeviceCandidate>> ScanAsync(TimeSpan duration, CancellationToken cancellationToken = default) =>
        _transport.ScanAsync(duration, null, cancellationToken);

    public async Task<IQcyDeviceClient> ConnectToAsync(QcyDeviceCandidate candidate, CancellationToken cancellationToken = default)
    {
        await _connectLock.WaitAsync(cancellationToken);
        try
        {
            await DisconnectCoreAsync();
            return await ConnectCandidateAsync(candidate, cancellationToken);
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        StopAutoReconnect();
        await _connectLock.WaitAsync();
        try
        {
            await DisconnectCoreAsync();
            Report(Loc.T("Controle desconectado.", "Control disconnected."));
        }
        finally
        {
            _connectLock.Release();
        }
    }

    /// <summary>
    /// Mantém o fone conectado: quando a sessão cai, tenta de novo com espera crescente
    /// (15 s → 30 s → 60 s), sem varreduras pesadas a cada poucos segundos.
    /// </summary>
    public void StartAutoReconnect()
    {
        if (_reconnectLoop is not null)
        {
            return;
        }

        _reconnectLoop = new CancellationTokenSource();
        _ = ReconnectLoopAsync(_reconnectLoop.Token);
    }

    public void StopAutoReconnect()
    {
        _reconnectLoop?.Cancel();
        _reconnectLoop?.Dispose();
        _reconnectLoop = null;
    }

    public async ValueTask DisposeAsync()
    {
        StopAutoReconnect();
        await DisconnectCoreAsync();
    }

    private async Task ReconnectLoopAsync(CancellationToken cancellationToken)
    {
        var delay = TimeSpan.FromSeconds(15);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(IsConnected ? TimeSpan.FromSeconds(10) : delay, cancellationToken);
                if (IsConnected)
                {
                    delay = TimeSpan.FromSeconds(15);
                    continue;
                }

                await ConnectAutomaticallyAsync(cancellationToken);
                delay = TimeSpan.FromSeconds(15);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Report(Loc.T($"Reconexão: {exception.Message}", $"Reconnect: {exception.Message}"));
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 60));
            }
        }
    }

    private async Task<IQcyDeviceClient?> ConnectFirstAsync(IEnumerable<QcyDeviceCandidate> candidates, CancellationToken cancellationToken)
    {
        foreach (var candidate in candidates.DistinctBy(device => (device.BluetoothAddress, device.ControlAddress)))
        {
            try
            {
                return await ConnectCandidateAsync(candidate, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                Report($"{candidate.Name}: {exception.Message}");
                await DisconnectCoreAsync();
            }
        }

        return null;
    }

    private async Task<IQcyDeviceClient> ConnectCandidateAsync(QcyDeviceCandidate candidate, CancellationToken cancellationToken)
    {
        var product = ResolveProduct(candidate);
        Report(Loc.T($"Conectando ao serviço de controle do {product.Name}…", $"Connecting to the {product.Name} control service…"));
        var connection = await _transport.ConnectAsync(candidate, cancellationToken);
        Report(Loc.T("Lendo bateria e configurações…", "Reading battery and settings…"));
        IQcyDeviceClient client = QcyServiceLayout.ForService(connection.ServiceUuid).Protocol == QcyWireProtocol.JieliRcsp
            ? await JlRcspDeviceClient.CreateAsync(
                connection,
                product,
                cancellationToken,
                beforeRefresh: created => created.ProtocolTrace += Client_ProtocolTrace)
            : await QcyDeviceClient.CreateAsync(
                connection,
                product,
                cancellationToken,
                beforeRefresh: created => created.ProtocolTrace += Client_ProtocolTrace,
                allowUnverifiedLayout: AllowUnverifiedLayout);

        _client = client;
        var remembered = RememberedDevice.From(candidate, Remembered) with
        {
            VendorId = candidate.VendorId ?? Remembered?.VendorId ?? (product.VendorIds.Count > 0 ? product.VendorIds.First() : null),
        };
        Remembered = remembered;
        DeviceRemembered?.Invoke(this, remembered);
        ClientChanged?.Invoke(this, client);
        Report(Loc.T($"{product.Name} conectado.", $"{product.Name} connected."));
        return client;
    }

    private QcyProduct ResolveProduct(QcyDeviceCandidate candidate)
    {
        var vendor = candidate.VendorId ?? (SameDevice(candidate) ? Remembered?.VendorId : null);
        return QcyProductCatalog.Resolve(vendor, candidate.Name);
    }

    private bool SameDevice(QcyDeviceCandidate candidate) =>
        Remembered is not null &&
        (candidate.BluetoothAddress == Remembered.BluetoothAddress ||
         (candidate.ControlAddress is not null && candidate.ControlAddress == Remembered.ControlAddress) ||
         candidate.Source == QcyCandidateSource.Remembered);

    private bool IsPreferredTarget(QcyDeviceCandidate candidate) =>
        candidate.ControlAddress is not null && IsAutoConnectTarget(candidate);

    /// <summary>Conecta sozinho só ao QCY Buds ou ao fone lembrado; outros exigem escolha manual.</summary>
    private bool IsAutoConnectTarget(QcyDeviceCandidate candidate) =>
        candidate.Product != QcyProductCatalog.Generic ||
        (Remembered?.VendorId is ushort vendor && candidate.VendorId == vendor) ||
        SameDevice(candidate);

    private Func<string?, bool> NameFilter()
    {
        var rememberedName = Remembered?.Name;
        return name =>
            !string.IsNullOrWhiteSpace(name) &&
            (QcyProductCatalog.Known.Any(product => product.MatchesName(name)) ||
             (!string.IsNullOrWhiteSpace(rememberedName) && string.Equals(name, rememberedName, StringComparison.OrdinalIgnoreCase)));
    }

    private async Task DisconnectCoreAsync()
    {
        var client = Interlocked.Exchange(ref _client, null);
        if (client is null)
        {
            return;
        }

        client.ProtocolTrace -= Client_ProtocolTrace;
        await client.DisposeAsync();
        ClientChanged?.Invoke(this, null);
    }

    private void Client_ProtocolTrace(object? sender, ProtocolTraceEntry entry) => ProtocolTrace?.Invoke(this, entry);

    private void Report(string message) => StatusChanged?.Invoke(this, message);
}
