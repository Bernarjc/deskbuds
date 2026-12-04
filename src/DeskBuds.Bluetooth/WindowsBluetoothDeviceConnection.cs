using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;
using WinGattValueChangedEventArgs = Windows.Devices.Bluetooth.GenericAttributeProfile.GattValueChangedEventArgs;

using DeskBuds.Device;
using GattValueChangedEventArgs = DeskBuds.Device.GattValueChangedEventArgs;

namespace DeskBuds.Bluetooth;

internal sealed class WindowsBluetoothDeviceConnection : IBluetoothDeviceConnection
{
    private readonly BluetoothLEDevice _device;
    private readonly GattDeviceService _service;
    private readonly GattSession _session;
    private readonly Dictionary<Guid, GattCharacteristic> _characteristics;
    private readonly GattCharacteristicInfo[] _characteristicInfo;
    private readonly HashSet<Guid> _subscriptions = [];
    private readonly Lock _gate = new();
    private int _disposed;

    private WindowsBluetoothDeviceConnection(
        BluetoothLEDevice device,
        GattDeviceService service,
        Dictionary<Guid, GattCharacteristic> characteristics)
    {
        _device = device;
        _service = service;
        _session = service.Session;
        _characteristics = characteristics;
        _characteristicInfo = characteristics.Values
            .Select(characteristic =>
            {
                var properties = characteristic.CharacteristicProperties;
                return new GattCharacteristicInfo(
                    characteristic.Uuid,
                    properties.HasFlag(GattCharacteristicProperties.Read),
                    properties.HasFlag(GattCharacteristicProperties.Write) ||
                        properties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse),
                    properties.HasFlag(GattCharacteristicProperties.Notify) ||
                        properties.HasFlag(GattCharacteristicProperties.Indicate));
            })
            .OrderBy(info => info.Uuid)
            .ToArray();

        _session.MaintainConnection = true;
        _device.ConnectionStatusChanged += Device_ConnectionStatusChanged;
    }

    public string Name => string.IsNullOrWhiteSpace(_device.Name) ? Loc.T("Fone QCY", "QCY earbuds") : _device.Name;
    public ulong BluetoothAddress => _device.BluetoothAddress;
    public Guid ServiceUuid => _service.Uuid;
    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _device.ConnectionStatus == BluetoothConnectionStatus.Connected;
    public IReadOnlyCollection<GattCharacteristicInfo> Characteristics => _characteristicInfo;
    public int MaxWriteWithoutResponse => Math.Max(20, _session.MaxPduSize - 3);

    public event EventHandler? Disconnected;
    public event EventHandler<GattValueChangedEventArgs>? ValueChanged;

    public static async Task<WindowsBluetoothDeviceConnection> CreateAsync(
        BluetoothLEDevice device,
        GattDeviceService service,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(cancellationToken);
            if (result.Status != GattCommunicationStatus.Success)
            {
                result = await service.GetCharacteristicsAsync(BluetoothCacheMode.Cached).AsTask(cancellationToken);
            }

            if (result.Status != GattCommunicationStatus.Success)
            {
                throw new InvalidOperationException(Loc.T($"Não foi possível listar as características QCY ({result.Status}).", $"Could not list the QCY characteristics ({result.Status})."));
            }

            var characteristics = new Dictionary<Guid, GattCharacteristic>();
            foreach (var characteristic in result.Characteristics)
            {
                characteristics.TryAdd(characteristic.Uuid, characteristic);
            }

            return new WindowsBluetoothDeviceConnection(device, service, characteristics);
        }
        catch
        {
            service.Dispose();
            device.Dispose();
            throw;
        }
    }

    public async Task<byte[]> ReadAsync(Guid characteristicUuid, CancellationToken cancellationToken = default)
    {
        var characteristic = GetCharacteristic(characteristicUuid);
        var result = await characteristic.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(cancellationToken);
        if (result.Status != GattCommunicationStatus.Success)
        {
            throw new InvalidOperationException(Loc.T($"Leitura GATT {Describe(characteristicUuid)} falhou: {result.Status}.", $"GATT read {Describe(characteristicUuid)} failed: {result.Status}."));
        }

        return WindowsBluetoothTransport.ReadBuffer(result.Value);
    }

    public async Task WriteAsync(Guid characteristicUuid, ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default)
    {
        var characteristic = GetCharacteristic(characteristicUuid);
        var properties = characteristic.CharacteristicProperties;
        var canWithResponse = properties.HasFlag(GattCharacteristicProperties.Write);
        var canWithoutResponse = properties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse);

        // Correção: o upstream sempre preferia "sem resposta", que falha silenciosamente quando o
        // valor passa do MTU (ex.: curva de EQ de 77 bytes). Valores grandes usam escrita com
        // resposta, que o Windows divide em escrita longa automaticamente.
        var option = canWithoutResponse && (!canWithResponse || value.Length <= MaxWriteWithoutResponse)
            ? GattWriteOption.WriteWithoutResponse
            : GattWriteOption.WriteWithResponse;

        if (option == GattWriteOption.WriteWithoutResponse && value.Length > MaxWriteWithoutResponse)
        {
            throw new InvalidOperationException(
                Loc.T($"O valor ({value.Length} bytes) excede o MTU atual ({MaxWriteWithoutResponse} bytes) e {Describe(characteristicUuid)} não aceita escrita longa.", $"The value ({value.Length} bytes) exceeds the current MTU ({MaxWriteWithoutResponse} bytes) and {Describe(characteristicUuid)} does not accept long writes."));
        }

        using var writer = new DataWriter();
        writer.WriteBytes(value.ToArray());
        var result = await characteristic.WriteValueWithResultAsync(writer.DetachBuffer(), option).AsTask(cancellationToken);
        if (result.Status != GattCommunicationStatus.Success)
        {
            var detail = result.ProtocolError is byte error ? Loc.T($" (erro ATT 0x{error:X2})", $" (ATT error 0x{error:X2})") : string.Empty;
            throw new InvalidOperationException(Loc.T($"Escrita GATT {Describe(characteristicUuid)} falhou: {result.Status}{detail}.", $"GATT write {Describe(characteristicUuid)} failed: {result.Status}{detail}."));
        }
    }

    public async Task SubscribeAsync(Guid characteristicUuid, CancellationToken cancellationToken = default)
    {
        var characteristic = GetCharacteristic(characteristicUuid);
        lock (_gate)
        {
            if (!_subscriptions.Add(characteristicUuid))
            {
                return;
            }
        }

        characteristic.ValueChanged += Characteristic_ValueChanged;
        var descriptor = characteristic.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify)
            ? GattClientCharacteristicConfigurationDescriptorValue.Notify
            : GattClientCharacteristicConfigurationDescriptorValue.Indicate;

        var status = await characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(descriptor).AsTask(cancellationToken);
        if (status != GattCommunicationStatus.Success)
        {
            characteristic.ValueChanged -= Characteristic_ValueChanged;
            lock (_gate)
            {
                _subscriptions.Remove(characteristicUuid);
            }

            throw new InvalidOperationException(Loc.T($"Inscrição em {Describe(characteristicUuid)} falhou: {status}.", $"Subscription to {Describe(characteristicUuid)} failed: {status}."));
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        _device.ConnectionStatusChanged -= Device_ConnectionStatusChanged;
        Guid[] subscriptions;
        lock (_gate)
        {
            subscriptions = [.. _subscriptions];
            _subscriptions.Clear();
        }

        foreach (var uuid in subscriptions)
        {
            if (_characteristics.TryGetValue(uuid, out var characteristic))
            {
                characteristic.ValueChanged -= Characteristic_ValueChanged;
            }
        }

        try
        {
            _session.MaintainConnection = false;
        }
        catch (ObjectDisposedException)
        {
        }

        _session.Dispose();
        _service.Dispose();
        _device.Dispose();
        return ValueTask.CompletedTask;
    }

    private GattCharacteristic GetCharacteristic(Guid uuid)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _characteristics.TryGetValue(uuid, out var characteristic)
            ? characteristic
            : throw new NotSupportedException(Loc.T($"O fone não expõe a característica {Describe(uuid)}.", $"The earbuds do not expose characteristic {Describe(uuid)}."));
    }

    private void Characteristic_ValueChanged(GattCharacteristic sender, WinGattValueChangedEventArgs args)
    {
        ValueChanged?.Invoke(this, new GattValueChangedEventArgs(
            sender.Uuid,
            WindowsBluetoothTransport.ReadBuffer(args.CharacteristicValue)));
    }

    private void Device_ConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
        {
            Disconnected?.Invoke(this, EventArgs.Empty);
        }
    }

    private static string Describe(Guid uuid) => Protocol.QcyUuids.Describe(uuid);
}
