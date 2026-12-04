using DeskBuds.Protocol;

namespace DeskBuds.Device;

/// <summary>Quão confiável é um recurso na conexão atual.</summary>
public enum FeatureStatus
{
    /// <summary>Nem o catálogo nem o fone indicam suporte.</summary>
    Unavailable,

    /// <summary>O catálogo oficial lista o recurso, mas o fone não respondeu à leitura dele.</summary>
    Expected,

    /// <summary>O fone respondeu nesta conexão: escrita e leitura de confirmação disponíveis.</summary>
    Confirmed,
}

/// <summary>Como uma curva personalizada é gravada neste firmware.</summary>
public enum EqualizerWritePath
{
    None,
    CommandV2,
    CommandV1,
    DirectCharacteristic,
}

public enum WriteOutcome
{
    /// <summary>O fone devolveu exatamente o valor pedido.</summary>
    Confirmed,

    /// <summary>Enviado, mas este firmware não oferece leitura para confirmar.</summary>
    SentUnconfirmed,
}

public sealed record QcyDeviceState
{
    public bool IsConnected { get; init; }
    public string ConnectionName { get; init; } = Loc.T("Fone QCY", "QCY earbuds");
    public required QcyProduct Product { get; init; }
    public QcyBattery Battery { get; init; } = QcyBattery.Empty;
    public DateTimeOffset? BatteryUpdatedAt { get; init; }
    public string? FirmwareVersion { get; init; }
    public byte? EqualizerPreset { get; init; }
    public QcyEqualizerCurve? EqualizerCurve { get; init; }
    public EqualizerWritePath EqualizerWritePath { get; init; }
    public IReadOnlyDictionary<byte, byte> KeyFunctions { get; init; } = new Dictionary<byte, byte>();
    public bool? GameMode { get; init; }
    public bool? SleepMode { get; init; }
    public ushort? AutoPowerOffMinutes { get; init; }
    public byte? SoundBalance { get; init; }
    public string? ReportedName { get; init; }
    public byte? ToneVolume { get; init; }
    public byte ToneVolumeMaximum { get; init; } = 100;
    /// <summary>Canal de comandos disponível para uso automático (layout verificado ou liberado pelo usuário).</summary>
    public bool HasCommandChannel { get; init; }

    /// <summary>O serviço expõe um par comando/notificação, verificado ou não (o laboratório pode usá-lo).</summary>
    public bool CommandChannelPresent { get; init; }

    public QcyServiceLayout Layout { get; init; } = QcyServiceLayout.Standard;
    public IReadOnlySet<byte> RespondedOpcodes { get; init; } = new HashSet<byte>();
    public IReadOnlySet<Guid> Characteristics { get; init; } = new HashSet<Guid>();

    /// <summary>
    /// Quando definido, só estes recursos têm implementação neste protocolo; os demais ficam
    /// indisponíveis mesmo que o catálogo os liste (evita enviar comandos sem evidência).
    /// </summary>
    public IReadOnlySet<QcyFeature>? ImplementedFeatures { get; init; }

    /// <summary>Presets e gestos gravados por comando (RCSP), sem as características 000B/000D.</summary>
    public bool PresetCommandAvailable { get; init; }
    public bool KeyCommandAvailable { get; init; }

    /// <summary>Status de cada recurso, recalculado a cada atualização do estado.</summary>
    public FeatureStatus Status(QcyFeature feature)
    {
        if (!IsConnected || (ImplementedFeatures is not null && !ImplementedFeatures.Contains(feature)))
        {
            return FeatureStatus.Unavailable;
        }

        var confirmed = feature switch
        {
            QcyFeature.Equalizer => EqualizerPreset.HasValue || EqualizerCurve is not null,
            QcyFeature.KeyFunctions => KeyFunctions.Count > 0 && (Characteristics.Contains(QcyUuids.KeyFunctions) || KeyCommandAvailable),
            QcyFeature.GameMode => GameMode.HasValue,
            QcyFeature.SleepMode => SleepMode.HasValue,
            QcyFeature.AutoPowerOff => AutoPowerOffMinutes.HasValue,
            QcyFeature.SoundBalance => SoundBalance.HasValue,
            QcyFeature.DeviceName => ReportedName is not null,
            QcyFeature.ToneVolume => ToneVolume.HasValue,
            QcyFeature.ResetDefaults or QcyFeature.ClearPairing =>
                Characteristics.Contains(QcyUuids.ResetV1) || HasCommandChannel,
            _ => false,
        };

        if (confirmed)
        {
            return FeatureStatus.Confirmed;
        }

        // Um recurso só é "esperado" se existe um canal capaz de enviá-lo.
        var hasChannel = feature switch
        {
            QcyFeature.Equalizer => Characteristics.Contains(QcyUuids.Equalizer) || HasCommandChannel,
            QcyFeature.KeyFunctions => Characteristics.Contains(QcyUuids.KeyFunctions),
            QcyFeature.FindEarphone => false, // Comando ainda sem evidência pública: ver docs/captura.
            _ => HasCommandChannel,
        };

        return hasChannel && Product.Supports(feature) ? FeatureStatus.Expected : FeatureStatus.Unavailable;
    }

    public bool CanSelectEqualizerPreset => IsConnected && (Characteristics.Contains(QcyUuids.Equalizer) || PresetCommandAvailable);

    public bool CanWriteCustomEqualizer => IsConnected && EqualizerWritePath != EqualizerWritePath.None && EqualizerCurve is not null;

    public bool IsAutoPowerOffNever =>
        AutoPowerOffMinutes is ushort minutes && QcyProductCatalog.IsAutoPowerOffNever(Product, minutes);
}

public enum TraceDirection
{
    Tx,
    Rx,
    Info,
    Error,
}

public sealed record ProtocolTraceEntry(
    DateTimeOffset Timestamp,
    TraceDirection Direction,
    string Channel,
    byte[] Bytes,
    string Description)
{
    public string Hex => Convert.ToHexString(Bytes);

    public override string ToString() =>
        $"{Timestamp:HH:mm:ss.fff} {Direction,-5} {Channel,-5} {Hex} {Description}".TrimEnd();
}

public sealed class DeviceRejectedException(string message) : InvalidOperationException(message);

public sealed class DeviceNotConfirmedException(string message) : TimeoutException(message);
