using System.Buffers.Binary;
using System.Text;

namespace DeskBuds.Protocol;

/// <summary>Codificadores e decodificadores dos comandos usados pelo QCY Buds.</summary>
public static class QcyCommands
{
    public const int MaxDeviceNameBytes = 24;

    public static byte[] Request(byte opcode) => QcyPacket.Pack(QcyOpcodes.RequestData, [opcode]);

    /// <summary>Liga/desliga no padrão QCY: 0x01 = ligado, 0x02 = desligado.</summary>
    public static byte[] Toggle(byte opcode, bool enabled) =>
        QcyPacket.Pack(opcode, [enabled ? (byte)0x01 : (byte)0x02]);

    /// <summary>Na leitura, só 0x01 significa ligado; o firmware devolve 0x00 ou 0x02 para desligado.</summary>
    public static bool? ParseToggle(ReadOnlySpan<byte> parameters) =>
        parameters.IsEmpty ? null : parameters[0] == 0x01;

    public static byte[] SetGameMode(bool enabled) => Toggle(QcyOpcodes.GameMode, enabled);

    public static byte[] SetSleepMode(bool enabled) => Toggle(QcyOpcodes.SleepMode, enabled);

    /// <summary>0x14: minutos (uint16 LE) + 2 bytes reservados.</summary>
    public static byte[] SetAutoPowerOff(ushort minutes)
    {
        Span<byte> parameters = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(parameters, minutes);
        return QcyPacket.Pack(QcyOpcodes.AutoPowerOff, parameters);
    }

    public static ushort? ParseAutoPowerOff(ReadOnlySpan<byte> parameters) =>
        parameters.Length >= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(parameters) : null;

    /// <summary>0x16: 0 = só esquerdo, 50 = centro, 100 = só direito.</summary>
    public static byte[] SetSoundBalance(int value) =>
        QcyPacket.Pack(QcyOpcodes.SoundBalance, [(byte)Math.Clamp(value, 0, 100)]);

    public static byte? ParseSoundBalance(ReadOnlySpan<byte> parameters) =>
        parameters.IsEmpty || parameters[0] > 100 ? null : parameters[0];

    /// <summary>0x18: nome em UTF-8, truncado sem quebrar caracteres multibyte.</summary>
    public static byte[] SetDeviceName(string name)
    {
        var bytes = EncodeDeviceName(name);
        if (bytes.Length == 0)
        {
            throw new ArgumentException(Loc.T("O nome não pode ficar vazio.", "The name cannot be empty."), nameof(name));
        }

        return QcyPacket.Pack(QcyOpcodes.DeviceName, bytes);
    }

    public static byte[] EncodeDeviceName(string name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        var builder = new StringBuilder();
        var length = 0;
        foreach (var rune in trimmed.EnumerateRunes())
        {
            if (Rune.IsControl(rune))
            {
                continue;
            }

            var size = rune.Utf8SequenceLength;
            if (length + size > MaxDeviceNameBytes)
            {
                break;
            }

            builder.Append(rune.ToString());
            length += size;
        }

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    public static string? ParseDeviceName(ReadOnlySpan<byte> parameters)
    {
        var end = parameters.IndexOf((byte)0);
        var text = Encoding.UTF8.GetString(end >= 0 ? parameters[..end] : parameters).Trim();
        return text.Length == 0 ? null : text;
    }

    /// <summary>Equivalente em quadro do reset V1 (para firmwares sem a característica 000A).</summary>
    public static byte[] ResetDefaultsFrame() => QcyPacket.Pack(QcyOpcodes.ResetDefaults, []);

    public static byte[] ClearPairingFrame() => QcyPacket.Pack(QcyOpcodes.ClearPairing, []);

    /// <summary>Escrita direta em 000B que seleciona um preset.</summary>
    public static byte[] SelectEqualizerPreset(byte presetIndex) => [presetIndex];
}
