using DeskBuds.Protocol;

namespace DeskBuds.Device;

public sealed record GattCharacteristicInfo(Guid Uuid, bool CanRead, bool CanWrite, bool CanNotify);

public sealed class GattValueChangedEventArgs(Guid characteristicUuid, byte[] value) : EventArgs
{
    public Guid CharacteristicUuid { get; } = characteristicUuid;
    public byte[] Value { get; } = value;
}

/// <summary>Um fone QCY encontrado por anúncio, cache do Windows ou memória local.</summary>
public sealed record QcyDeviceCandidate(
    string Name,
    ulong BluetoothAddress,
    ulong? ControlAddress,
    ulong? OtherAddress,
    ushort? VendorId,
    short? SignalStrength,
    QcyBattery Battery,
    byte? ColorIndex,
    DateTimeOffset LastSeen,
    QcyCandidateSource Source)
{
    public QcyProduct Product => QcyProductCatalog.Resolve(VendorId, Name);
}

public enum QcyCandidateSource
{
    Remembered,
    WindowsCache,
    Advertisement,
}

public sealed record WindowsBatteryEstimate(string DeviceName, byte Percentage, bool IsConnected);

public interface IBluetoothDeviceConnection : IAsyncDisposable
{
    string Name { get; }
    ulong BluetoothAddress { get; }

    /// <summary>UUID do serviço QCY aberto (A001 ou A002).</summary>
    Guid ServiceUuid { get; }
    bool IsConnected { get; }
    IReadOnlyCollection<GattCharacteristicInfo> Characteristics { get; }

    /// <summary>Maior valor aceito por uma escrita sem resposta (MTU − 3).</summary>
    int MaxWriteWithoutResponse { get; }

    event EventHandler? Disconnected;
    event EventHandler<GattValueChangedEventArgs>? ValueChanged;

    Task<byte[]> ReadAsync(Guid characteristicUuid, CancellationToken cancellationToken = default);
    Task WriteAsync(Guid characteristicUuid, ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default);
    Task SubscribeAsync(Guid characteristicUuid, CancellationToken cancellationToken = default);
}

public interface IBluetoothTransport
{
    Task<bool> IsRadioOnAsync(CancellationToken cancellationToken = default);

    Task<WindowsBatteryEstimate?> FindWindowsBatteryAsync(
        Func<string?, bool> nameFilter,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<QcyDeviceCandidate>> FindCachedQcyDevicesAsync(
        Func<string?, bool> nameFilter,
        CancellationToken cancellationToken = default);

    /// <summary>Varre anúncios BLE com dados de fabricante QCY (0x521C).</summary>
    Task<IReadOnlyList<QcyDeviceCandidate>> ScanAsync(
        TimeSpan duration,
        Func<QcyDeviceCandidate, bool>? stopWhen = null,
        CancellationToken cancellationToken = default);

    Task<IBluetoothDeviceConnection> ConnectAsync(
        QcyDeviceCandidate device,
        CancellationToken cancellationToken = default);
}
