namespace DeskBuds.Protocol;

public sealed record QcyCommand(byte Opcode, byte[] Parameters)
{
    public override string ToString() =>
        $"{QcyOpcodes.Name(Opcode)} [{Convert.ToHexString(Parameters)}]";
}

/// <summary>
/// Moldura do canal QCY: <c>FF &lt;tamanho do corpo&gt; (opcode len params...)+</c>.
/// </summary>
public static class QcyPacket
{
    public const byte StartOfFrame = 0xFF;
    public const int MaxBodyLength = byte.MaxValue;

    public static byte[] Pack(byte opcode, ReadOnlySpan<byte> parameters)
    {
        if (parameters.Length + 2 > MaxBodyLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(parameters),
                Loc.T($"Um quadro QCY comporta no máximo {MaxBodyLength - 2} bytes de parâmetros.", $"A QCY frame holds at most {MaxBodyLength - 2} parameter bytes."));
        }

        var packet = new byte[parameters.Length + 4];
        packet[0] = StartOfFrame;
        packet[1] = (byte)(parameters.Length + 2);
        packet[2] = opcode;
        packet[3] = (byte)parameters.Length;
        parameters.CopyTo(packet.AsSpan(4));
        return packet;
    }

    /// <summary>Empacota vários comandos em um único quadro.</summary>
    public static byte[] PackMany(IReadOnlyList<QcyCommand> commands)
    {
        var bodyLength = commands.Sum(command => command.Parameters.Length + 2);
        if (bodyLength > MaxBodyLength)
        {
            throw new ArgumentOutOfRangeException(nameof(commands), Loc.T("O quadro QCY ficaria grande demais.", "The QCY frame would be too large."));
        }

        var packet = new byte[bodyLength + 2];
        packet[0] = StartOfFrame;
        packet[1] = (byte)bodyLength;
        var offset = 2;
        foreach (var command in commands)
        {
            if (command.Parameters.Length > byte.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(commands));
            }

            packet[offset++] = command.Opcode;
            packet[offset++] = (byte)command.Parameters.Length;
            command.Parameters.CopyTo(packet.AsSpan(offset));
            offset += command.Parameters.Length;
        }

        return packet;
    }

    /// <summary>Analisa um quadro completo. Retorna lista vazia se o quadro for inválido.</summary>
    public static IReadOnlyList<QcyCommand> Parse(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 4 || packet[0] != StartOfFrame || packet[1] + 2 != packet.Length)
        {
            return [];
        }

        var commands = new List<QcyCommand>();
        var offset = 2;
        while (offset < packet.Length)
        {
            if (offset + 2 > packet.Length)
            {
                return [];
            }

            var opcode = packet[offset++];
            var length = packet[offset++];
            if (offset + length > packet.Length)
            {
                return [];
            }

            commands.Add(new QcyCommand(opcode, packet.Slice(offset, length).ToArray()));
            offset += length;
        }

        return commands;
    }

    /// <summary>Verifica se os bytes parecem um quadro QCY completo e bem formado.</summary>
    public static bool IsWellFormed(ReadOnlySpan<byte> packet) => Parse(packet).Count > 0;
}

/// <summary>
/// Remonta quadros QCY que chegam fragmentados em várias notificações GATT (MTU pequeno)
/// e separa quadros concatenados em uma única notificação. O upstream descartava
/// qualquer notificação cujo tamanho não batesse exatamente com o cabeçalho, perdendo
/// respostas longas como a curva de EQ.
/// </summary>
public sealed class QcyFrameAssembler
{
    private readonly List<byte> _buffer = [];
    private readonly TimeSpan _staleAfter;
    private DateTimeOffset _lastAppend = DateTimeOffset.MinValue;

    public QcyFrameAssembler(TimeSpan? staleAfter = null)
    {
        _staleAfter = staleAfter ?? TimeSpan.FromMilliseconds(800);
    }

    /// <summary>Bytes descartados por estarem fora de um quadro válido.</summary>
    public event Action<byte[]>? Discarded;

    public IReadOnlyList<byte[]> Append(ReadOnlySpan<byte> chunk, DateTimeOffset? now = null)
    {
        var timestamp = now ?? DateTimeOffset.UtcNow;
        if (_buffer.Count > 0 && timestamp - _lastAppend > _staleAfter)
        {
            Discard(_buffer.ToArray());
            _buffer.Clear();
        }

        _lastAppend = timestamp;
        _buffer.AddRange(chunk.ToArray());
        var frames = new List<byte[]>();

        while (_buffer.Count > 0)
        {
            var start = _buffer.IndexOf(QcyPacket.StartOfFrame);
            if (start < 0)
            {
                Discard(_buffer.ToArray());
                _buffer.Clear();
                break;
            }

            if (start > 0)
            {
                Discard(_buffer.GetRange(0, start).ToArray());
                _buffer.RemoveRange(0, start);
            }

            if (_buffer.Count < 2)
            {
                break;
            }

            var total = _buffer[1] + 2;
            if (_buffer.Count < total)
            {
                break;
            }

            var candidate = _buffer.GetRange(0, total).ToArray();
            if (QcyPacket.IsWellFormed(candidate))
            {
                frames.Add(candidate);
                _buffer.RemoveRange(0, total);
            }
            else
            {
                // Cabeçalho falso (um 0xFF dentro de dados): avança um byte e tenta de novo.
                Discard([_buffer[0]]);
                _buffer.RemoveAt(0);
            }
        }

        return frames;
    }

    public void Reset() => _buffer.Clear();

    private void Discard(byte[] bytes)
    {
        if (bytes.Length > 0)
        {
            Discarded?.Invoke(bytes);
        }
    }
}
