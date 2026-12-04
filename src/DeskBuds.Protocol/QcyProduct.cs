namespace DeskBuds.Protocol;

[Flags]
public enum QcyFeature
{
    None = 0,
    Equalizer = 1 << 0,
    KeyFunctions = 1 << 1,
    GameMode = 1 << 2,
    SleepMode = 1 << 3,
    AutoPowerOff = 1 << 4,
    SoundBalance = 1 << 5,
    DeviceName = 1 << 6,
    ResetDefaults = 1 << 7,
    ClearPairing = 1 << 8,
    FindEarphone = 1 << 9,
    ToneVolume = 1 << 10,
}

public sealed record QcyEqualizerSpec(
    IReadOnlyList<ushort> Frequencies,
    double MinGain,
    double MaxGain,
    IReadOnlyList<string> Presets)
{
    /// <summary>O índice personalizado vem logo após o último preset (N70: 8; QCY Buds: 6).</summary>
    public byte CustomPresetIndex => (byte)Presets.Count;
}

/// <summary>
/// Perfil de um modelo. Os recursos aqui são apenas a <em>expectativa</em> do catálogo oficial;
/// o cliente só habilita um controle depois que o fone responde ao recurso na conexão atual.
/// </summary>
public sealed record QcyProduct(
    string Name,
    IReadOnlySet<ushort> VendorIds,
    QcyFeature Features,
    QcyEqualizerSpec? Equalizer,
    ushort AutoPowerOffNeverValue,
    IReadOnlyList<string> BluetoothNameHints)
{
    public bool Supports(QcyFeature feature) => (Features & feature) == feature;

    public bool MatchesName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        BluetoothNameHints.Any(hint => name.Contains(hint, StringComparison.OrdinalIgnoreCase));
}

public static class QcyProductCatalog
{
    public const ushort QcyBudsVendorId = 6518;

    /// <summary>
    /// QCY Buds (vendor 6518, modelo 21020). Dados do catálogo público de produtos QCY,
    /// conforme o banco do projeto Quicky: EQ de 10 bandas ±6 dB pela característica 000B,
    /// 6 presets, localizar fone, balanço de canais, renomear, desligamento automático
    /// (valor "nunca" = 65000), modo sono (0x10), modo jogo (0x09) e reset no formato curto V1.
    /// </summary>
    public static QcyProduct QcyBuds { get; } = new(
        "QCY Buds",
        new HashSet<ushort> { QcyBudsVendorId },
        QcyFeature.Equalizer | QcyFeature.KeyFunctions | QcyFeature.GameMode | QcyFeature.SleepMode |
        QcyFeature.AutoPowerOff | QcyFeature.SoundBalance | QcyFeature.DeviceName |
        QcyFeature.ResetDefaults | QcyFeature.ClearPairing | QcyFeature.FindEarphone,
        new QcyEqualizerSpec(
            [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000],
            -6,
            6,
            [Loc.T("Padrão", "Default"), "Pop", Loc.T("Graves fortes", "Bass boost"), "Rock", Loc.T("Suave", "Soft"), Loc.T("Clássico", "Classical")]),
        65000,
        ["QCY Buds", "QCY-Buds", "QCYBuds"]);

    /// <summary>Qualquer outro fone QCY: tudo depende do que o próprio fone confirmar.</summary>
    public static QcyProduct Generic { get; } = new(
        Loc.T("Fone QCY", "QCY earbuds"),
        new HashSet<ushort>(),
        QcyFeature.Equalizer | QcyFeature.KeyFunctions | QcyFeature.GameMode | QcyFeature.SleepMode |
        QcyFeature.AutoPowerOff | QcyFeature.SoundBalance | QcyFeature.DeviceName | QcyFeature.ToneVolume,
        new QcyEqualizerSpec(
            [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000],
            -6,
            6,
            [Loc.T("Padrão", "Default")]),
        ushort.MaxValue,
        ["QCY"]);

    public static IReadOnlyList<QcyProduct> Known { get; } = [QcyBuds];

    public static QcyProduct? FindByVendor(ushort vendorId) =>
        Known.FirstOrDefault(product => product.VendorIds.Contains(vendorId));

    public static QcyProduct Resolve(ushort? vendorId, string? bluetoothName) =>
        (vendorId is ushort id ? FindByVendor(id) : null)
        ?? Known.FirstOrDefault(product => product.MatchesName(bluetoothName))
        ?? Generic;

    public static bool IsAutoPowerOffNever(QcyProduct product, ushort minutes) =>
        minutes == 0 || minutes >= Math.Min(product.AutoPowerOffNeverValue, (ushort)65000);
}
