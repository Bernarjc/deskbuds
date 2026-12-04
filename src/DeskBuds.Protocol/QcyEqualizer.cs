using System.Buffers.Binary;

namespace DeskBuds.Protocol;

/// <summary>Formato binário de uma curva de EQ.</summary>
public enum QcyEqualizerFormat
{
    /// <summary>6 bytes por banda: freq, ganho, Q (opcode 0x20).</summary>
    V1,

    /// <summary>7 bytes por banda: freq, ganho, Q, tipo (opcode 0x22).</summary>
    V2,
}

public sealed record QcyEqualizerBand(ushort Frequency, double Gain, double Q, byte Type);

/// <summary>
/// Curva paramétrica: <c>preset, ganho mestre (int16 LE /100), banda×N</c>.
/// </summary>
public sealed record QcyEqualizerCurve(
    byte PresetIndex,
    double MasterGain,
    IReadOnlyList<QcyEqualizerBand> Bands,
    QcyEqualizerFormat Format)
{
    public IReadOnlyList<double> Gains => Bands.Select(band => band.Gain).ToArray();

    /// <summary>
    /// Decide entre V1 e V2 pelo tamanho. Quando os dois formatos são possíveis, prefere o que
    /// resulta em <paramref name="expectedBands"/> bandas com frequências plausíveis e crescentes
    /// (o Kiwi tentava V2 primeiro às cegas e podia ler uma curva V1 de 63 bytes errado).
    /// </summary>
    public static QcyEqualizerCurve? Parse(ReadOnlySpan<byte> data, int? expectedBands = null, QcyEqualizerFormat? hint = null)
    {
        if (data.Length < 3 + 6)
        {
            return null;
        }

        var v1 = TryParse(data, QcyEqualizerFormat.V1);
        var v2 = TryParse(data, QcyEqualizerFormat.V2);
        QcyEqualizerCurve?[] ordered = hint == QcyEqualizerFormat.V1 ? [v1, v2] : [v2, v1];

        if (expectedBands is int expected)
        {
            var exact = ordered.FirstOrDefault(curve => curve is not null && curve.Bands.Count == expected);
            if (exact is not null)
            {
                return exact;
            }
        }

        return ordered.FirstOrDefault(curve => curve is not null);
    }

    public static QcyEqualizerCurve? TryParse(ReadOnlySpan<byte> data, QcyEqualizerFormat format)
    {
        var stride = format == QcyEqualizerFormat.V1 ? 6 : 7;
        if (data.Length < 3 + stride || (data.Length - 3) % stride != 0)
        {
            return null;
        }

        var bands = new List<QcyEqualizerBand>((data.Length - 3) / stride);
        ushort previousFrequency = 0;
        for (var offset = 3; offset < data.Length; offset += stride)
        {
            var frequency = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
            var gain = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(offset + 2, 2)) / 100d;
            var q = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset + 4, 2)) / 100d;
            if (frequency is < 16 or > 24000 || frequency <= previousFrequency || Math.Abs(gain) > 24 || q is <= 0 or > 50)
            {
                return null;
            }

            previousFrequency = frequency;
            bands.Add(new QcyEqualizerBand(
                frequency,
                gain,
                q,
                format == QcyEqualizerFormat.V2 ? data[offset + 6] : (byte)0));
        }

        return new QcyEqualizerCurve(
            data[0],
            BinaryPrimitives.ReadInt16LittleEndian(data.Slice(1, 2)) / 100d,
            bands,
            format);
    }

    /// <summary>
    /// Cria uma nova curva preservando frequência, Q e tipo lidos do fone; só os ganhos mudam.
    /// O upstream reescrevia tudo com Q=1,00 e tipo 0, alterando o filtro de fábrica.
    /// </summary>
    public QcyEqualizerCurve WithGains(IReadOnlyList<double> gains, byte presetIndex, double minGain, double maxGain)
    {
        if (gains.Count != Bands.Count)
        {
            throw new ArgumentException(Loc.T($"Esta curva tem {Bands.Count} bandas; recebi {gains.Count}.", $"This curve has {Bands.Count} bands; got {gains.Count}."), nameof(gains));
        }

        return this with
        {
            PresetIndex = presetIndex,
            Bands = Bands
                .Select((band, index) => band with { Gain = Math.Round(Math.Clamp(gains[index], minGain, maxGain), 2) })
                .ToArray(),
        };
    }

    public static QcyEqualizerCurve CreateFlat(
        IReadOnlyList<ushort> frequencies,
        byte presetIndex,
        QcyEqualizerFormat format,
        double q = 1.0) =>
        new(presetIndex, 0, frequencies.Select(frequency => new QcyEqualizerBand(frequency, 0, q, 0)).ToArray(), format);

    public byte[] ToBytes()
    {
        var stride = Format == QcyEqualizerFormat.V1 ? 6 : 7;
        var data = new byte[3 + Bands.Count * stride];
        data[0] = PresetIndex;
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(1, 2), ToCentiDb(MasterGain));
        var offset = 3;
        foreach (var band in Bands)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset, 2), band.Frequency);
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(offset + 2, 2), ToCentiDb(band.Gain));
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset + 4, 2), (ushort)Math.Clamp(Math.Round(band.Q * 100), 1, ushort.MaxValue));
            if (Format == QcyEqualizerFormat.V2)
            {
                data[offset + 6] = band.Type;
            }

            offset += stride;
        }

        return data;
    }

    public byte[] ToCommandFrame() =>
        QcyPacket.Pack(Format == QcyEqualizerFormat.V1 ? QcyOpcodes.EqualizerV1 : QcyOpcodes.EqualizerV2, ToBytes());

    /// <summary>Compara ganhos com tolerância de arredondamento do firmware (0,01 dB).</summary>
    public bool GainsMatch(IReadOnlyList<double> gains, double tolerance = 0.06) =>
        gains.Count == Bands.Count &&
        Bands.Select((band, index) => Math.Abs(band.Gain - gains[index]) <= tolerance).All(match => match);

    private static short ToCentiDb(double value) =>
        (short)Math.Clamp(Math.Round(value * 100), -1270, 1270);
}
