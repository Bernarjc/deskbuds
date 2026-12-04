using System.Collections.Concurrent;
using DeskBuds.Protocol;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Storage.Streams;

using DeskBuds.Device;

namespace DeskBuds.Bluetooth;

public sealed class WindowsBluetoothTransport : IBluetoothTransport
{
    private const string BatteryLifeProperty = "System.Devices.BatteryLife";
    private const string IsConnectedProperty = "System.Devices.Aep.IsConnected";

    public async Task<bool> IsRadioOnAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var radios = await Radio.GetRadiosAsync().AsTask(cancellationToken);
            return radios.Any(radio => radio.Kind == RadioKind.Bluetooth && radio.State == RadioState.On);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Sem permissão para listar rádios: não bloqueia a tentativa de conexão.
            return true;
        }
    }

    public async Task<WindowsBatteryEstimate?> FindWindowsBatteryAsync(
        Func<string?, bool> nameFilter,
        CancellationToken cancellationToken = default)
    {
        var selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
        var devices = await DeviceInformation
            .FindAllAsync(selector, [BatteryLifeProperty, IsConnectedProperty])
            .AsTask(cancellationToken);

        return devices
            .Where(device => nameFilter(device.Name))
            .Select(device => new
            {
                device.Name,
                Battery = ReadByteProperty(device, BatteryLifeProperty),
                IsConnected = device.Properties.TryGetValue(IsConnectedProperty, out var value) && value is true,
            })
            .Where(device => device.Battery is <= 100)
            .OrderByDescending(device => device.IsConnected)
            .Select(device => new WindowsBatteryEstimate(device.Name, device.Battery!.Value, device.IsConnected))
            .FirstOrDefault();
    }

    public async Task<IReadOnlyList<QcyDeviceCandidate>> FindCachedQcyDevicesAsync(
        Func<string?, bool> nameFilter,
        CancellationToken cancellationToken = default)
    {
        var devices = new List<QcyDeviceCandidate>();

        // 1. Instâncias do serviço A001 que o Windows já conhece.
        var serviceSelector = GattDeviceService.GetDeviceSelectorFromUuid(QcyUuids.MainService);
        foreach (var known in await DeviceInformation.FindAllAsync(serviceSelector).AsTask(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var service = await GattDeviceService.FromIdAsync(known.Id).AsTask(cancellationToken);
                if (service is null)
                {
                    continue;
                }

                var candidate = await CreateCachedCandidateAsync(service.Session.DeviceId.Id, known.Name, cancellationToken);
                if (candidate is not null)
                {
                    devices.Add(candidate);
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Entrada de cache antiga: as outras ainda podem servir.
            }
        }

        // 2. Dispositivos BLE pareados cujo nome indica um fone QCY.
        var pairedSelector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
        foreach (var paired in await DeviceInformation.FindAllAsync(pairedSelector).AsTask(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!nameFilter(paired.Name))
            {
                continue;
            }

            try
            {
                var candidate = await CreateCachedCandidateAsync(paired.Id, paired.Name, cancellationToken);
                if (candidate is not null)
                {
                    devices.Add(candidate);
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        return devices.DistinctBy(device => device.BluetoothAddress).ToArray();
    }

    public async Task<IReadOnlyList<QcyDeviceCandidate>> ScanAsync(
        TimeSpan duration,
        Func<QcyDeviceCandidate, bool>? stopWhen = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);

        var devices = new ConcurrentDictionary<ulong, QcyDeviceCandidate>();
        using var earlyStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var watcher = new BluetoothLEAdvertisementWatcher
        {
            ScanningMode = BluetoothLEScanningMode.Active,
            AllowExtendedAdvertisements = true,
        };

        void OnReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
        {
            foreach (var manufacturerData in args.Advertisement.ManufacturerData)
            {
                if (manufacturerData.CompanyId != QcyUuids.CompanyId)
                {
                    continue;
                }

                var advertisement = QcyAdvertisement.Parse(ReadBuffer(manufacturerData.Data));
                if (advertisement is null)
                {
                    continue;
                }

                var name = args.Advertisement.LocalName;
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = QcyProductCatalog.FindByVendor(advertisement.VendorId)?.Name
                        ?? Loc.T($"Fone QCY ({advertisement.VendorId})", $"QCY earbuds ({advertisement.VendorId})");
                }

                var candidate = new QcyDeviceCandidate(
                    name,
                    args.BluetoothAddress,
                    advertisement.ControlAddress,
                    advertisement.OtherAddress,
                    advertisement.VendorId,
                    args.RawSignalStrengthInDBm,
                    advertisement.Battery,
                    advertisement.ColorIndex,
                    args.Timestamp,
                    QcyCandidateSource.Advertisement);

                var merged = devices.AddOrUpdate(args.BluetoothAddress, candidate, (_, previous) => candidate with
                {
                    Name = string.IsNullOrWhiteSpace(args.Advertisement.LocalName) ? previous.Name : candidate.Name,
                    ControlAddress = candidate.ControlAddress ?? previous.ControlAddress,
                    OtherAddress = candidate.OtherAddress ?? previous.OtherAddress,
                    Battery = candidate.Battery.MergeOver(previous.Battery),
                });

                if (stopWhen?.Invoke(merged) == true)
                {
                    earlyStop.Cancel();
                }
            }
        }

        watcher.Received += OnReceived;
        try
        {
            watcher.Start();
            if (watcher.Status == BluetoothLEAdvertisementWatcherStatus.Aborted)
            {
                throw new InvalidOperationException(Loc.T("O Windows recusou a varredura BLE. Verifique se o Bluetooth está ligado.", "Windows refused the BLE scan. Check that Bluetooth is on."));
            }

            await Task.Delay(duration, earlyStop.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Parada antecipada: o alvo já foi encontrado.
        }
        finally
        {
            watcher.Stop();
            watcher.Received -= OnReceived;
        }

        return devices.Values
            .OrderByDescending(device => device.Product != QcyProductCatalog.Generic)
            .ThenByDescending(device => device.SignalStrength ?? short.MinValue)
            .ToArray();
    }

    public async Task<IBluetoothDeviceConnection> ConnectAsync(
        QcyDeviceCandidate device,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        var candidates = new[] { device.ControlAddress, device.BluetoothAddress, device.OtherAddress }
            .Where(address => address is > 0)
            .Select(address => address!.Value)
            .Distinct()
            .ToArray();

        var diagnostics = new List<string>();
        var poked = false;
        foreach (var address in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attempt = await TryOpenWithTimeoutAsync(address, cancellationToken);
            if (attempt.Connection is not null)
            {
                return attempt.Connection;
            }

            poked |= attempt.ReachedGatt;
            diagnostics.Add(attempt.Diagnostic);
        }

        // Fones QCY de geração antiga (como o QCY Buds) só abrem o endereço de controle depois que
        // um dos lados recebe uma conexão seguida de desconexão (documentado pelo Quicky). A tentativa
        // acima no endereço que anuncia já serviu de "cutucada"; agora o controle tem mais chances.
        if (poked && device.ControlAddress is ulong control)
        {
            for (var retry = 1; retry <= 3; retry++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1.5 * retry), cancellationToken);
                var attempt = await TryOpenWithTimeoutAsync(control, cancellationToken);
                if (attempt.Connection is not null)
                {
                    return attempt.Connection;
                }

                diagnostics.Add(Loc.T($"nova tentativa {retry} · {attempt.Diagnostic}", $"retry {retry} · {attempt.Diagnostic}"));
            }
        }

        throw new InvalidOperationException(diagnostics.Count == 0
            ? Loc.T("Nenhum endereço de controle QCY foi anunciado.", "No QCY control address was advertised.")
            : string.Join(Environment.NewLine, diagnostics));
    }

    private readonly record struct OpenAttempt(IBluetoothDeviceConnection? Connection, bool ReachedGatt, string Diagnostic);

    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Correção: sem limite, um endereço que não responde prendia a conexão por minutos
    /// (o Windows espera muito antes de desistir do GATT), e o app parecia travado.
    /// </summary>
    private static async Task<OpenAttempt> TryOpenWithTimeoutAsync(ulong address, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(AttemptTimeout);
        try
        {
            return await TryOpenAsync(address, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(null, false, Loc.T($"{QcyAdvertisement.RedactAddress(address)}: sem resposta em {AttemptTimeout.TotalSeconds:0} s", $"{QcyAdvertisement.RedactAddress(address)}: no response in {AttemptTimeout.TotalSeconds:0} s"));
        }
    }

    private static async Task<OpenAttempt> TryOpenAsync(ulong address, CancellationToken cancellationToken)
    {
        var label = QcyAdvertisement.RedactAddress(address);
        BluetoothLEDevice? bluetoothDevice = null;
        try
        {
            bluetoothDevice = await BluetoothLEDevice.FromBluetoothAddressAsync(address).AsTask(cancellationToken);

            // Sem anúncio recente o Windows devolve null; com o tipo "público" explícito ele cria o
            // objeto mesmo assim e tenta a conexão no primeiro acesso GATT.
            bluetoothDevice ??= await BluetoothLEDevice
                .FromBluetoothAddressAsync(address, BluetoothAddressType.Public)
                .AsTask(cancellationToken);
            if (bluetoothDevice is null)
            {
                return new(null, false, Loc.T($"{label}: dispositivo BLE indisponível", $"{label}: BLE device unavailable"));
            }

            GattDeviceServicesResult? services = null;
            var reached = false;
            foreach (var layout in QcyServiceLayout.All)
            {
                foreach (var mode in new[] { BluetoothCacheMode.Uncached, BluetoothCacheMode.Cached })
                {
                    services = await bluetoothDevice.GetGattServicesForUuidAsync(layout.Service, mode).AsTask(cancellationToken);
                    reached |= services.Status == GattCommunicationStatus.Success;
                    if (services.Status == GattCommunicationStatus.Success && services.Services.Count > 0)
                    {
                        break;
                    }
                }

                if (services is { Status: GattCommunicationStatus.Success, Services.Count: > 0 })
                {
                    break;
                }
            }

            if (services is not { Status: GattCommunicationStatus.Success, Services.Count: > 0 })
            {
                var available = await DescribeServicesAsync(bluetoothDevice, cancellationToken);
                bluetoothDevice.Dispose();
                return new(null, reached, Loc.T($"{label}: nenhum serviço QCY (A001/A002) encontrado ({services?.Status}){available}", $"{label}: no QCY service (A001/A002) found ({services?.Status}){available}"));
            }

            for (var index = 1; index < services.Services.Count; index++)
            {
                services.Services[index].Dispose();
            }

            var connection = await WindowsBluetoothDeviceConnection.CreateAsync(bluetoothDevice, services.Services[0], cancellationToken);
            return new(connection, true, Loc.T($"{label}: conectado", $"{label}: connected"));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            bluetoothDevice?.Dispose();
            return new(null, false, $"{label}: {exception.Message}");
        }
    }

    private static async Task<string> DescribeServicesAsync(BluetoothLEDevice device, CancellationToken cancellationToken)
    {
        try
        {
            var all = await device.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask(cancellationToken);
            var names = all.Services.Select(service => QcyUuids.Describe(service.Uuid)).ToArray();
            foreach (var service in all.Services)
            {
                service.Dispose();
            }

            return names.Length == 0 ? Loc.T(" · nenhum serviço GATT", " · no GATT services") : Loc.T(" · serviços: ", " · services: ") + string.Join(", ", names);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return string.Empty;
        }
    }

    internal static byte[] ReadBuffer(IBuffer buffer)
    {
        using var reader = DataReader.FromBuffer(buffer);
        var value = new byte[reader.UnconsumedBufferLength];
        reader.ReadBytes(value);
        return value;
    }

    private static async Task<QcyDeviceCandidate?> CreateCachedCandidateAsync(
        string deviceId,
        string? fallbackName,
        CancellationToken cancellationToken)
    {
        using var device = await BluetoothLEDevice.FromIdAsync(deviceId).AsTask(cancellationToken);
        if (device is null)
        {
            return null;
        }

        // Correção: o upstream atribuía o vendor ID do N70 a qualquer entrada de cache. Aqui o
        // vendor fica desconhecido (null) e o produto é resolvido pelo nome ou pela memória local.
        return new QcyDeviceCandidate(
            string.IsNullOrWhiteSpace(device.Name) ? fallbackName ?? Loc.T("Fone QCY", "QCY earbuds") : device.Name,
            device.BluetoothAddress,
            null,
            null,
            null,
            null,
            QcyBattery.Empty,
            null,
            DateTimeOffset.UtcNow,
            QcyCandidateSource.WindowsCache);
    }

    private static byte? ReadByteProperty(DeviceInformation device, string propertyName) =>
        device.Properties.TryGetValue(propertyName, out var value) ? value switch
        {
            byte b => b,
            ushort u when u <= byte.MaxValue => (byte)u,
            uint u when u <= byte.MaxValue => (byte)u,
            int i when i is >= 0 and <= byte.MaxValue => (byte)i,
            _ => null,
        } : null;
}
