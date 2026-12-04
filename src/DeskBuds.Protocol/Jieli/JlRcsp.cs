using System.Buffers.Binary;

namespace DeskBuds.Protocol.Jieli;

/// <summary>
/// Quadro RCSP da Jieli, usado pelo QCY Buds no serviço A002:
/// <c>FE DC BA | flags | opcode | tamanho (2, big-endian) | corpo | EF</c>.
/// Comandos: corpo = sequência + parâmetros. Respostas: corpo = status + sequência + parâmetros.
/// Verificado em captura do app oficial (QCY Buds, firmware V0.2.0.5).
/// </summary>
public sealed record JlRcspFrame(byte Flags, byte Opcode, byte Sequence, byte Status, byte[] Payload)
{
    public const byte FlagCommandWithReply = 0xC0;
    public const byte FlagCommandNoReply = 0x80;
    public const byte FlagResponse = 0x00;

    /// <summary>Respostas têm o bit 7 das flags zerado.</summary>
    public bool IsResponse => (Flags & 0x80) == 0;

    public override string ToString() =>
        $"{(IsResponse ? "resp" : "cmd")} {JlRcsp.OpcodeName(Opcode)} seq {Sequence:X2}{(IsResponse ? $" st {Status:X2}" : string.Empty)} [{Convert.ToHexString(Payload)}]";
}

public static class JlRcsp
{
    public static readonly byte[] Header = [0xFE, 0xDC, 0xBA];
    public const byte Trailer = 0xEF;

    public const byte OpTargetInfo = 0x03;
    public const byte OpGetSysInfo = 0x07;
    public const byte OpSetSysInfo = 0x08;
    public const byte OpSysInfoNotify = 0x09;
    public const byte OpSetSettings = 0xC0;
    public const byte OpGetSettings = 0xC1;
    public const byte OpQcyPassthrough = 0xFF;

    public static string OpcodeName(byte opcode) => opcode switch
    {
        OpTargetInfo => Loc.T("info do alvo", "target info"),
        OpGetSysInfo => Loc.T("ler sistema", "read system"),
        OpSetSysInfo => Loc.T("gravar sistema", "write system"),
        OpSysInfoNotify => Loc.T("aviso de sistema", "system notice"),
        OpSetSettings => Loc.T("gravar ajustes", "write settings"),
        OpGetSettings => Loc.T("ler ajustes", "read settings"),
        OpQcyPassthrough => Loc.T("túnel QCY", "QCY tunnel"),
        _ => $"0x{opcode:X2}",
    };

    public static byte[] PackCommand(byte opcode, byte sequence, ReadOnlySpan<byte> payload, bool expectReply = true)
    {
        var bodyLength = payload.Length + 1;
        var frame = new byte[3 + 1 + 1 + 2 + bodyLength + 1];
        Header.CopyTo(frame, 0);
        frame[3] = expectReply ? JlRcspFrame.FlagCommandWithReply : JlRcspFrame.FlagCommandNoReply;
        frame[4] = opcode;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(5), (ushort)bodyLength);
        frame[7] = sequence;
        payload.CopyTo(frame.AsSpan(8));
        frame[^1] = Trailer;
        return frame;
    }

    public static JlRcspFrame? Parse(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 9 || !frame[..3].SequenceEqual(Header) || frame[^1] != Trailer)
        {
            return null;
        }

        var bodyLength = BinaryPrimitives.ReadUInt16BigEndian(frame[5..]);
        if (frame.Length != 8 + bodyLength || bodyLength < 1)
        {
            return null;
        }

        var flags = frame[3];
        var body = frame.Slice(7, bodyLength);
        if ((flags & 0x80) == 0)
        {
            return body.Length < 2 ? null : new JlRcspFrame(flags, frame[4], body[1], body[0], body[2..].ToArray());
        }

        return new JlRcspFrame(flags, frame[4], body[0], 0, body[1..].ToArray());
    }

    public static bool IsWellFormed(ReadOnlySpan<byte> frame) => Parse(frame) is not null;

    /// <summary>Lê blocos LTV: <c>tamanho (inclui o tipo) | tipo | valor</c>.</summary>
    public static IReadOnlyList<(byte Type, byte[] Value)> ParseLtv(ReadOnlySpan<byte> data)
    {
        var items = new List<(byte, byte[])>();
        var offset = 0;
        while (offset < data.Length)
        {
            var length = data[offset];
            if (length == 0 || offset + 1 + length > data.Length)
            {
                break;
            }

            items.Add((data[offset + 1], data.Slice(offset + 2, length - 1).ToArray()));
            offset += 1 + length;
        }

        return items;
    }

    public static byte[] Ltv(byte type, ReadOnlySpan<byte> value)
    {
        var result = new byte[value.Length + 2];
        result[0] = (byte)(value.Length + 1);
        result[1] = type;
        value.CopyTo(result.AsSpan(2));
        return result;
    }
}

/// <summary>Remonta quadros RCSP fragmentados em notificações de 20 bytes.</summary>
public sealed class JlRcspAssembler
{
    private readonly List<byte> _buffer = [];

    public IReadOnlyList<byte[]> Append(ReadOnlySpan<byte> chunk)
    {
        _buffer.AddRange(chunk.ToArray());
        var frames = new List<byte[]>();
        while (true)
        {
            var start = FindHeader();
            if (start < 0)
            {
                // Mantém até 2 bytes finais que podem ser o começo de um cabeçalho.
                if (_buffer.Count > 2)
                {
                    _buffer.RemoveRange(0, _buffer.Count - 2);
                }

                break;
            }

            if (start > 0)
            {
                _buffer.RemoveRange(0, start);
            }

            if (_buffer.Count < 7)
            {
                break;
            }

            var total = 8 + ((_buffer[5] << 8) | _buffer[6]);
            if (_buffer.Count < total)
            {
                break;
            }

            var candidate = _buffer.GetRange(0, total).ToArray();
            if (JlRcsp.IsWellFormed(candidate))
            {
                frames.Add(candidate);
                _buffer.RemoveRange(0, total);
            }
            else
            {
                _buffer.RemoveAt(0);
            }
        }

        return frames;
    }

    public void Reset() => _buffer.Clear();

    private int FindHeader()
    {
        for (var index = 0; index + 2 < _buffer.Count; index++)
        {
            if (_buffer[index] == 0xFE && _buffer[index + 1] == 0xDC && _buffer[index + 2] == 0xBA)
            {
                return index;
            }
        }

        return -1;
    }
}

/// <summary>Comandos e leituras do QCY Buds sobre RCSP, conforme a captura do app oficial.</summary>
public static class QcyBudsRcsp
{
    // Tipos LTV dos ajustes (opcodes C0/C1).
    public const byte SettingBattery = 0x00;
    public const byte SettingName = 0x01;
    public const byte SettingKeys = 0x02;
    public const byte SettingGameMode = 0x05;

    /// <summary>Atributo de sistema do equalizador (opcodes 07/08/09).</summary>
    public const byte SysAttributeEqualizer = 0x04;
    public const int EqualizerBands = 10;

    /// <summary>Máscara que o app oficial usa ao abrir: todos os ajustes.</summary>
    public const uint AllSettings = 0xFFFFFFFF;

    /// <summary>Máscara do sondagem periódica do app oficial (a cada 30 s).</summary>
    public const uint PollSettings = 0x00000D21;

    public static uint MaskFor(byte settingType) => 1u << settingType;

    public static byte[] GetSettingsPayload(uint mask)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(payload, mask);
        return payload;
    }

    public static byte[] SetSettingPayload(byte type, ReadOnlySpan<byte> value) => JlRcsp.Ltv(type, value);

    /// <summary>Modo jogo: 0x02 ligado, 0x01 desligado (visto na captura).</summary>
    public static byte[] SetGameModePayload(bool enabled) => SetSettingPayload(SettingGameMode, [enabled ? (byte)0x02 : (byte)0x01]);

    public static bool? ParseGameMode(byte[] value) => value.Length == 0 ? null : value[0] == 0x02;

    /// <summary>Um gesto: lado (1 = esquerdo, 2 = direito), gesto e função.</summary>
    public static byte[] SetGesturePayload(byte side, byte gesture, byte function) =>
        SetSettingPayload(SettingKeys, [side, gesture, function]);

    public static byte[] GetEqualizerPayload()
    {
        var payload = new byte[5];
        payload[0] = 0xFF;
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(1), 1u << SysAttributeEqualizer);
        return payload;
    }

    /// <summary>Seleciona um modo de EQ (1 = Padrão … 4 = Rock); 0x7F nas bandas = "use o preset".</summary>
    public static byte[] SetEqualizerModePayload(byte mode)
    {
        var payload = new byte[3 + 1 + EqualizerBands];
        payload[0] = 0xFF;
        payload[1] = (byte)(2 + EqualizerBands);
        payload[2] = SysAttributeEqualizer;
        payload[3] = mode;
        payload.AsSpan(4).Fill(0x7F);
        return payload;
    }

    /// <summary>Lê o modo de EQ em respostas de 07 e avisos 09 (<c>FF | LTV…</c>).</summary>
    public static (byte Mode, sbyte[] Gains)? ParseEqualizer(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty || payload[0] != 0xFF)
        {
            return null;
        }

        foreach (var (type, value) in JlRcsp.ParseLtv(payload[1..]))
        {
            if (type == SysAttributeEqualizer && value.Length >= 1)
            {
                return (value[0], value.Skip(1).Select(b => unchecked((sbyte)b)).ToArray());
            }
        }

        return null;
    }

    /// <summary>Comando QCY clássico dentro do túnel FF (ex.: consulta FE 01 14).</summary>
    public static byte[] PassthroughPayload(byte qcyOpcode, ReadOnlySpan<byte> parameters)
    {
        var payload = new byte[parameters.Length + 2];
        payload[0] = qcyOpcode;
        payload[1] = (byte)parameters.Length;
        parameters.CopyTo(payload.AsSpan(2));
        return payload;
    }

    /// <summary>Converte (lado, gesto) do RCSP para o ID de tecla da tabela QCY (0x01–0x0A).</summary>
    public static byte? ToKeyId(byte side, byte gesture) =>
        side is 1 or 2 && gesture is >= 1 and <= 5 ? (byte)((gesture - 1) * 2 + side) : null;

    public static (byte Side, byte Gesture) FromKeyId(byte keyId) =>
        ((byte)((keyId - 1) % 2 + 1), (byte)((keyId - 1) / 2 + 1));

    /// <summary>
    /// Gestos que o app oficial deixa editar no QCY Buds: clique único (1), duplo (2) e triplo (3).
    /// O fone também guarda os gestos 4 e 5 e os de chamada (0x81–0x85), mas o app oficial não os
    /// mostra nem altera, então o DeskBuds também não (confirmado pela tela do app em 2026-12-01).
    /// </summary>
    public const byte MaxEditableGesture = 3;

    /// <summary>Gestos do tipo 02: trincas (lado, gesto, função). Só os editáveis entram no mapa.</summary>
    public static IReadOnlyDictionary<byte, byte> ParseKeys(byte[] value)
    {
        var result = new SortedDictionary<byte, byte>();
        for (var offset = 0; offset + 3 <= value.Length; offset += 3)
        {
            if (value[offset + 1] <= MaxEditableGesture && ToKeyId(value[offset], value[offset + 1]) is byte keyId)
            {
                result[keyId] = value[offset + 2];
            }
        }

        return result;
    }
}
