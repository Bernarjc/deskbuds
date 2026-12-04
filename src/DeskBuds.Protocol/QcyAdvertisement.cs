namespace DeskBuds.Protocol;

public sealed record QcyBattery(
    byte? Left,
    byte? Right,
    byte? Case,
    bool LeftCharging = false,
    bool RightCharging = false,
    bool CaseCharging = false)
{
    public static QcyBattery Empty { get; } = new(null, null, null);

    public bool HasAnyReading => Left.HasValue || Right.HasValue || Case.HasValue;

    /// <summary>
    /// Formato comum ao anúncio, à característica 0008 e ao opcode 0x2F: um byte por item,
    /// bits 0–6 = porcentagem, bit 7 = carregando. Um byte 0x00 significa "sem leitura"
    /// (fone guardado sem sinal ou estojo fechado), não 0%.
    /// </summary>
    public static QcyBattery Parse(ReadOnlySpan<byte> data)
    {
        static byte? Level(ReadOnlySpan<byte> data, int index) =>
            data.Length > index && data[index] != 0 ? (byte)Math.Min(data[index] & 0x7F, 100) : null;

        static bool Charging(ReadOnlySpan<byte> data, int index) =>
            data.Length > index && (data[index] & 0x80) != 0;

        return new QcyBattery(
            Level(data, 0),
            Level(data, 1),
            Level(data, 2),
            Charging(data, 0),
            Charging(data, 1),
            Charging(data, 2));
    }

    /// <summary>Mantém valores anteriores para itens que a nova leitura não informou.</summary>
    public QcyBattery MergeOver(QcyBattery previous) => new(
        Left ?? previous.Left,
        Right ?? previous.Right,
        Case ?? previous.Case,
        Left.HasValue ? LeftCharging : previous.LeftCharging,
        Right.HasValue ? RightCharging : previous.RightCharging,
        Case.HasValue ? CaseCharging : previous.CaseCharging);
}

/// <summary>Dados de fabricante 0x521C anunciados pelos fones QCY.</summary>
public sealed record QcyAdvertisement(
    ushort VendorId,
    byte ColorIndex,
    QcyBattery Battery,
    ulong? ControlAddress,
    ulong? OtherAddress)
{
    public static QcyAdvertisement? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8)
        {
            return null;
        }

        var vendorId = (ushort)((data[0] << 8) | data[1]);
        var colorIndex = (byte)((data[3] & 0x18) >> 1);

        ulong? controlAddress = data.Length >= 17
            ? BuildAddress(data[12], data[11], data[13], data[16], data[15], data[14])
            : null;
        ulong? otherAddress = data.Length >= 24
            ? BuildAddress(data[19], data[18], data[20], data[23], data[22], data[21])
            : null;

        if (controlAddress == 0)
        {
            controlAddress = null;
        }

        if (otherAddress == 0 || otherAddress == controlAddress)
        {
            otherAddress = null;
        }

        return new QcyAdvertisement(
            vendorId,
            colorIndex,
            QcyBattery.Parse(data.Slice(5, 3)),
            controlAddress,
            otherAddress);
    }

    public static string FormatAddress(ulong address) =>
        string.Join(":", Enumerable.Range(0, 6)
            .Select(index => ((address >> ((5 - index) * 8)) & 0xFF).ToString("X2")));

    /// <summary>Mostra só o final do endereço, para telas e logs compartilháveis.</summary>
    public static string RedactAddress(ulong address)
    {
        var full = FormatAddress(address);
        return "••:••:••:••:" + full[^5..];
    }

    public static bool TryParseAddress(string text, out ulong address)
    {
        address = 0;
        var hex = text.Replace(":", string.Empty).Replace("-", string.Empty).Trim();
        return hex.Length == 12 && ulong.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out address);
    }

    private static ulong BuildAddress(params byte[] bytes)
    {
        ulong result = 0;
        foreach (var value in bytes)
        {
            result = (result << 8) | value;
        }

        return result;
    }
}

public static class QcyFirmwareVersion
{
    /// <summary>
    /// Formata a versão lida em 0007 ou 0x30. Aceita 3 bytes (a.b.c), 4 bytes (a.b.c.d — o
    /// app oficial mostra "V0.2.0.5" para o QCY Buds), 6 bytes (esquerdo/direito) e texto ASCII.
    /// </summary>
    public static string? Format(ReadOnlySpan<byte> value)
    {
        if (value.IsEmpty)
        {
            return null;
        }

        if (value.Length >= 3 && IsPrintableAscii(value))
        {
            return System.Text.Encoding.ASCII.GetString(value).Trim('\0', ' ');
        }

        return value.Length switch
        {
            6 when value[..3].SequenceEqual(value[3..]) => $"V{Join(value[..3])}",
            6 => Loc.T($"E V{Join(value[..3])} · D V{Join(value[3..])}", $"L V{Join(value[..3])} · R V{Join(value[3..])}"),
            >= 3 and <= 4 => $"V{Join(value)}",
            _ => Convert.ToHexString(value),
        };
    }

    private static string Join(ReadOnlySpan<byte> bytes)
    {
        var parts = new string[bytes.Length];
        for (var index = 0; index < bytes.Length; index++)
        {
            parts[index] = bytes[index].ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return string.Join('.', parts);
    }

    private static bool IsPrintableAscii(ReadOnlySpan<byte> value)
    {
        var hasDigit = false;
        foreach (var b in value)
        {
            if (b == 0)
            {
                continue;
            }

            if (b is < 0x20 or > 0x7E)
            {
                return false;
            }

            hasDigit |= b is >= (byte)'0' and <= (byte)'9';
        }

        return hasDigit;
    }
}
