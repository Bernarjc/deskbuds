using System.Buffers.Binary;

namespace DeskBuds.Protocol.Capture;

public enum AttDirection
{
    /// <summary>Do celular/PC para o fone.</summary>
    HostToDevice,

    /// <summary>Do fone para o celular/PC.</summary>
    DeviceToHost,
}

public enum AttEventKind
{
    WriteRequest,
    WriteCommand,
    LongWrite,
    Notification,
    Indication,
    ReadResponse,
}

public sealed record AttEvent(
    DateTimeOffset Timestamp,
    ushort ConnectionHandle,
    AttDirection Direction,
    AttEventKind Kind,
    ushort AttributeHandle,
    Guid? CharacteristicUuid,
    byte[] Value)
{
    /// <summary>Comandos QCY quando o valor é um quadro 0xFF válido.</summary>
    public IReadOnlyList<QcyCommand> QcyCommands => QcyPacket.Parse(Value);
}

/// <summary>
/// Lê arquivos btsnoop (o "Registro de rastreamento HCI Bluetooth" do Android) e extrai o
/// tráfego ATT: escritas, notificações e leituras, com reconstrução de fragmentos ACL e de
/// escritas longas (Prepare/Execute). Não interpreta nem guarda endereços Bluetooth.
/// </summary>
public static class BtSnoopReader
{
    private static readonly byte[] Magic = "btsnoop\0"u8.ToArray();
    private static readonly long EpochOffsetMicros = 0x00E03AB44A676000;

    public static IReadOnlyList<AttEvent> Read(string path) => Read(File.ReadAllBytes(path));

    public static IReadOnlyList<AttEvent> Read(ReadOnlySpan<byte> file)
    {
        if (file.Length < 16 || !file[..8].SequenceEqual(Magic))
        {
            throw new InvalidDataException(Loc.T("O arquivo não é um log btsnoop (cabeçalho ausente).", "The file is not a btsnoop log (missing header)."));
        }

        var datalink = BinaryPrimitives.ReadUInt32BigEndian(file.Slice(12, 4));
        if (datalink is not (1001 or 1002))
        {
            throw new InvalidDataException(Loc.T($"Tipo de enlace btsnoop {datalink} não suportado (esperado 1001 ou 1002).", $"Unsupported btsnoop link type {datalink} (expected 1001 or 1002)."));
        }

        var state = new ParserState();
        var offset = 16;
        while (offset + 24 <= file.Length)
        {
            var included = (int)BinaryPrimitives.ReadUInt32BigEndian(file.Slice(offset + 4, 4));
            var flags = BinaryPrimitives.ReadUInt32BigEndian(file.Slice(offset + 8, 4));
            var micros = BinaryPrimitives.ReadInt64BigEndian(file.Slice(offset + 16, 8));
            offset += 24;
            if (included < 0 || offset + included > file.Length)
            {
                break;
            }

            var record = file.Slice(offset, included);
            offset += included;

            var received = (flags & 0x01) != 0;
            var isCommandOrEvent = (flags & 0x02) != 0;
            ReadOnlySpan<byte> acl;
            if (datalink == 1002)
            {
                if (record.IsEmpty || record[0] != 0x02)
                {
                    continue;
                }

                acl = record[1..];
            }
            else
            {
                if (isCommandOrEvent)
                {
                    continue;
                }

                acl = record;
            }

            DateTimeOffset timestamp;
            try
            {
                timestamp = DateTimeOffset.FromUnixTimeMilliseconds((micros - EpochOffsetMicros) / 1000);
            }
            catch (ArgumentOutOfRangeException)
            {
                timestamp = DateTimeOffset.MinValue;
            }

            state.ProcessAcl(acl, received ? AttDirection.DeviceToHost : AttDirection.HostToDevice, timestamp);
        }

        return state.Events;
    }

    private sealed class ParserState
    {
        private readonly Dictionary<(ushort Connection, AttDirection Direction), List<byte>> _fragments = [];
        private readonly Dictionary<(ushort Connection, AttDirection Direction), int> _expected = [];
        private readonly Dictionary<(ushort Connection, ushort Handle), Guid> _uuids = [];
        private readonly Dictionary<ushort, ushort> _pendingReads = [];
        private readonly Dictionary<(ushort Connection, ushort Handle), List<byte>> _prepared = [];

        public List<AttEvent> Events { get; } = [];

        public void ProcessAcl(ReadOnlySpan<byte> acl, AttDirection direction, DateTimeOffset timestamp)
        {
            if (acl.Length < 4)
            {
                return;
            }

            var header = BinaryPrimitives.ReadUInt16LittleEndian(acl);
            var connection = (ushort)(header & 0x0FFF);
            var packetBoundary = (header >> 12) & 0x03;
            var dataLength = BinaryPrimitives.ReadUInt16LittleEndian(acl[2..]);
            var data = acl.Slice(4, Math.Min(dataLength, acl.Length - 4));
            var key = (connection, direction);

            if (packetBoundary == 0x01)
            {
                if (!_fragments.TryGetValue(key, out var pending))
                {
                    return;
                }

                pending.AddRange(data.ToArray());
            }
            else
            {
                if (data.Length < 4)
                {
                    return;
                }

                _fragments[key] = [.. data.ToArray()];
                _expected[key] = BinaryPrimitives.ReadUInt16LittleEndian(data) + 4;
            }

            var buffer = _fragments[key];
            if (buffer.Count < _expected[key])
            {
                return;
            }

            var l2cap = buffer.ToArray().AsSpan(0, _expected[key]);
            _fragments.Remove(key);
            var channel = BinaryPrimitives.ReadUInt16LittleEndian(l2cap[2..]);
            if (channel == 0x0004)
            {
                ProcessAtt(connection, direction, timestamp, l2cap[4..]);
            }
        }

        private void ProcessAtt(ushort connection, AttDirection direction, DateTimeOffset timestamp, ReadOnlySpan<byte> pdu)
        {
            if (pdu.IsEmpty)
            {
                return;
            }

            var opcode = pdu[0];
            switch (opcode)
            {
                case 0x09 when pdu.Length >= 2:
                    LearnCharacteristics(connection, pdu[1], pdu[2..]);
                    break;
                case 0x0A when pdu.Length >= 3:
                    _pendingReads[connection] = BinaryPrimitives.ReadUInt16LittleEndian(pdu[1..]);
                    break;
                case 0x0B:
                    if (_pendingReads.Remove(connection, out var readHandle))
                    {
                        Add(connection, direction, timestamp, AttEventKind.ReadResponse, readHandle, pdu[1..]);
                    }
                    break;
                case 0x12 or 0x52 or 0x1B or 0x1D when pdu.Length >= 3:
                    var kind = opcode switch
                    {
                        0x12 => AttEventKind.WriteRequest,
                        0x52 => AttEventKind.WriteCommand,
                        0x1B => AttEventKind.Notification,
                        _ => AttEventKind.Indication,
                    };
                    Add(connection, direction, timestamp, kind, BinaryPrimitives.ReadUInt16LittleEndian(pdu[1..]), pdu[3..]);
                    break;
                case 0x16 when pdu.Length >= 5:
                    var preparedHandle = BinaryPrimitives.ReadUInt16LittleEndian(pdu[1..]);
                    var preparedKey = (connection, preparedHandle);
                    if (!_prepared.TryGetValue(preparedKey, out var parts))
                    {
                        _prepared[preparedKey] = parts = [];
                    }

                    parts.AddRange(pdu[5..].ToArray());
                    break;
                case 0x18 when pdu.Length >= 2:
                    var toFlush = _prepared.Where(pair => pair.Key.Connection == connection).ToArray();
                    foreach (var pair in toFlush)
                    {
                        if (pdu[1] == 0x01)
                        {
                            Add(connection, direction, timestamp, AttEventKind.LongWrite, pair.Key.Handle, pair.Value.ToArray());
                        }

                        _prepared.Remove(pair.Key);
                    }
                    break;
            }
        }

        private void LearnCharacteristics(ushort connection, byte entryLength, ReadOnlySpan<byte> entries)
        {
            if (entryLength is not (7 or 21))
            {
                return;
            }

            for (var offset = 0; offset + entryLength <= entries.Length; offset += entryLength)
            {
                var entry = entries.Slice(offset, entryLength);
                var valueHandle = BinaryPrimitives.ReadUInt16LittleEndian(entry[3..]);
                Guid uuid;
                if (entryLength == 7)
                {
                    uuid = QcyUuids.Short(BinaryPrimitives.ReadUInt16LittleEndian(entry[5..]));
                }
                else
                {
                    var reversed = entry[5..].ToArray().AsSpan();
                    reversed.Reverse();
                    uuid = Guid.Parse(Convert.ToHexString(reversed).Insert(20, "-").Insert(16, "-").Insert(12, "-").Insert(8, "-"));
                }

                _uuids[(connection, valueHandle)] = uuid;
            }
        }

        private void Add(
            ushort connection,
            AttDirection direction,
            DateTimeOffset timestamp,
            AttEventKind kind,
            ushort handle,
            ReadOnlySpan<byte> value)
        {
            Events.Add(new AttEvent(
                timestamp,
                connection,
                direction,
                kind,
                handle,
                _uuids.TryGetValue((connection, handle), out var uuid) ? uuid : null,
                value.ToArray()));
        }
    }
}
