using DeskBuds.Device;
using DeskBuds.Protocol;

namespace DeskBuds.Tests;

/// <summary>
/// Fone simulado com o perfil esperado do QCY Buds: característica 000B com curva V1,
/// 000D com gestos, 000A para reset e canal 1001/1002 com notificações fragmentadas.
/// </summary>
internal sealed class FakeQcyBuds : IBluetoothDeviceConnection
{
    private readonly Dictionary<Guid, GattCharacteristicInfo> _characteristics = [];
    private readonly Dictionary<Guid, byte[]> _values = [];

    private readonly QcyServiceLayout _layout;

    public FakeQcyBuds(bool commandChannel = true, QcyServiceLayout? layout = null)
    {
        _layout = layout ?? QcyServiceLayout.Standard;
        ServiceUuid = _layout.Service;
        Add(QcyUuids.FirmwareVersion, read: true);
        Add(QcyUuids.Battery, read: true, notify: true);
        Add(QcyUuids.ResetV1, write: true);
        Add(QcyUuids.Equalizer, read: true, write: true);
        Add(QcyUuids.KeyFunctions, read: true, write: true);
        if (commandChannel)
        {
            Add(_layout.Command, write: true);
            Add(_layout.Notification, read: true, notify: true);
        }

        _values[QcyUuids.FirmwareVersion] = [0, 2, 0, 5];
        _values[QcyUuids.Battery] = [80, 75, 0x80 | 60];
        _values[QcyUuids.Equalizer] = QcyEqualizerCurve
            .CreateFlat([31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000], 0, QcyEqualizerFormat.V1, q: 0.71)
            .ToBytes();
        _values[QcyUuids.KeyFunctions] = [0x01, 0x01, 0x02, 0x01, 0x03, 0x02, 0x04, 0x03, 0x09, 0x04, 0x0A, 0x04];

        Registers[QcyOpcodes.GameMode] = [0x02];
        Registers[QcyOpcodes.SleepMode] = [0x00];
        Registers[QcyOpcodes.AutoPowerOff] = [0xE8, 0xFD, 0x00, 0x00]; // 65000 = nunca
        Registers[QcyOpcodes.SoundBalance] = [50];
        Registers[QcyOpcodes.DeviceName] = [.. "QCY Buds"u8, 0x00];
    }

    /// <summary>Respostas por opcode do canal 1001 (consulta 0xFE devolve estes parâmetros).</summary>
    public Dictionary<byte, byte[]> Registers { get; } = [];

    /// <summary>Opcodes que o firmware ignora (nunca responde).</summary>
    public HashSet<byte> Silent { get; } = [];

    /// <summary>Opcodes cuja escrita o firmware recusa, mantendo o valor antigo.</summary>
    public HashSet<byte> RejectWrites { get; } = [];

    /// <summary>Se verdadeiro, escritas não geram eco (só a consulta responde).</summary>
    public bool EchoWrites { get; set; } = true;

    public int NotificationChunkSize { get; set; } = 20;

    public List<(Guid Uuid, byte[] Value)> Writes { get; } = [];

    public string Name => "QCY Buds";
    public Guid ServiceUuid { get; }
    public ulong BluetoothAddress => 0x1A2B3C4D5E6F;
    public bool IsConnected { get; private set; } = true;
    public IReadOnlyCollection<GattCharacteristicInfo> Characteristics => _characteristics.Values;
    public int MaxWriteWithoutResponse => 20;

    public event EventHandler? Disconnected;
    public event EventHandler<GattValueChangedEventArgs>? ValueChanged;

    public byte[] Value(Guid uuid) => _values[uuid];

    public void SetValue(Guid uuid, byte[] value) => _values[uuid] = value;

    public void Remove(Guid uuid) => _characteristics.Remove(uuid);

    public Task<byte[]> ReadAsync(Guid characteristicUuid, CancellationToken cancellationToken = default) =>
        _values.TryGetValue(characteristicUuid, out var value)
            ? Task.FromResult(value.ToArray())
            : throw new InvalidOperationException("Sem valor.");

    public Task SubscribeAsync(Guid characteristicUuid, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task WriteAsync(Guid characteristicUuid, ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default)
    {
        var bytes = value.ToArray();
        Writes.Add((characteristicUuid, bytes));
        if (characteristicUuid == QcyUuids.Equalizer)
        {
            var current = _values[QcyUuids.Equalizer];
            if (bytes.Length == 1)
            {
                current = [.. current];
                current[0] = bytes[0];
                _values[QcyUuids.Equalizer] = current;
            }
            else
            {
                _values[QcyUuids.Equalizer] = bytes;
            }
        }
        else if (characteristicUuid == QcyUuids.KeyFunctions)
        {
            _values[QcyUuids.KeyFunctions] = bytes;
        }
        else if (characteristicUuid == _layout.Command)
        {
            foreach (var command in QcyPacket.Parse(bytes))
            {
                HandleCommand(command);
            }
        }

        return Task.CompletedTask;
    }

    public void SimulateDisconnect()
    {
        IsConnected = false;
        Disconnected?.Invoke(this, EventArgs.Empty);
    }

    public void Notify(byte opcode, byte[] parameters)
    {
        var frame = QcyPacket.Pack(opcode, parameters);
        for (var offset = 0; offset < frame.Length; offset += NotificationChunkSize)
        {
            var chunk = frame.AsSpan(offset, Math.Min(NotificationChunkSize, frame.Length - offset)).ToArray();
            ValueChanged?.Invoke(this, new GattValueChangedEventArgs(_layout.Notification, chunk));
        }
    }

    public ValueTask DisposeAsync()
    {
        IsConnected = false;
        return ValueTask.CompletedTask;
    }

    private void HandleCommand(QcyCommand command)
    {
        if (command.Opcode == QcyOpcodes.RequestData && command.Parameters.Length == 1)
        {
            var queried = command.Parameters[0];
            if (!Silent.Contains(queried) && Registers.TryGetValue(queried, out var value))
            {
                Notify(queried, value);
            }

            return;
        }

        if (Silent.Contains(command.Opcode))
        {
            return;
        }

        if (!RejectWrites.Contains(command.Opcode))
        {
            Registers[command.Opcode] = command.Opcode == QcyOpcodes.DeviceName
                ? [.. command.Parameters, 0x00]
                : command.Parameters;
        }

        if (EchoWrites && Registers.TryGetValue(command.Opcode, out var echo))
        {
            Notify(command.Opcode, echo);
        }
    }

    private void Add(Guid uuid, bool read = false, bool write = false, bool notify = false) =>
        _characteristics[uuid] = new GattCharacteristicInfo(uuid, read, write, notify);
}
