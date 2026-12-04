namespace DeskBuds.Protocol;

/// <summary>Identificadores GATT e de anúncio usados pelos fones QCY.</summary>
public static class QcyUuids
{
    public static readonly Guid MainService = Short(0xA001);

    /// <summary>Canal de comandos com moldura 0xFF (escrita).</summary>
    public static readonly Guid Command = Short(0x1001);

    /// <summary>Canal de respostas/notificações com moldura 0xFF.</summary>
    public static readonly Guid Notification = Short(0x1002);

    public static readonly Guid FirmwareVersion = Short(0x0007);
    public static readonly Guid Battery = Short(0x0008);
    public static readonly Guid Language = Short(0x0009);

    /// <summary>Reset da geração V1: escrita direta de 0x01 (padrões) ou 0x02 (pareamentos).</summary>
    public static readonly Guid ResetV1 = Short(0x000A);

    /// <summary>EQ por escrita direta, sem moldura 0xFF.</summary>
    public static readonly Guid Equalizer = Short(0x000B);

    /// <summary>Mapa de gestos (pares tecla/função), sem moldura 0xFF.</summary>
    public static readonly Guid KeyFunctions = Short(0x000D);

    /// <summary>Serviço do periférico "&lt;nome&gt;-APP" do QCY Buds (vendor 6518), visto em hardware real.</summary>
    public static readonly Guid AppService = Short(0xA002);

    /// <summary>A002/0001: escrita sem resposta (provável canal de comandos).</summary>
    public static readonly Guid AppCommand = Short(0x0001);

    /// <summary>A002/0002: notificação (provável canal de respostas).</summary>
    public static readonly Guid AppNotification = Short(0x0002);

    /// <summary>ID de empresa QCY nos dados de fabricante do anúncio BLE.</summary>
    public const ushort CompanyId = 0x521C;

    public static Guid Short(ushort value) =>
        Guid.Parse($"0000{value:x4}-0000-1000-8000-00805f9b34fb");

    /// <summary>Retorna "1001", "000B" etc. para UUIDs da base Bluetooth; senão o GUID completo.</summary>
    public static string Describe(Guid uuid)
    {
        var text = uuid.ToString("D");
        return text.StartsWith("0000", StringComparison.Ordinal) &&
               text.EndsWith("-0000-1000-8000-00805f9b34fb", StringComparison.Ordinal)
            ? text[4..8].ToUpperInvariant()
            : text;
    }
}

/// <summary>Opcodes documentados do canal 0x1001/0x1002.</summary>
public static class QcyOpcodes
{
    public const byte ResetDefaults = 0x01;
    public const byte ClearPairing = 0x02;
    public const byte FactoryReset = 0x03;
    public const byte GameMode = 0x09;
    public const byte SleepMode = 0x10;
    public const byte AutoPowerOff = 0x14;
    public const byte SoundBalance = 0x16;
    public const byte DeviceName = 0x18;
    public const byte ToneVolume = 0x1D;
    public const byte EqualizerV1 = 0x20;
    public const byte EqualizerV2 = 0x22;
    public const byte KeyFunctions = 0x2B;
    public const byte Battery = 0x2F;
    public const byte Version = 0x30;
    public const byte RequestData = 0xFE;

    /// <summary>
    /// Opcodes cuja consulta (0xFE) é somente leitura e segura de enviar em qualquer momento.
    /// O laboratório de protocolo só permite consultas desta lista sem o modo avançado.
    /// </summary>
    public static readonly IReadOnlySet<byte> SafeQueries = new HashSet<byte>
    {
        0x06, 0x07, 0x08, 0x09, 0x0C, 0x10, 0x12, 0x14, 0x16, 0x17, 0x18, 0x1D,
        0x20, 0x22, 0x23, 0x24, 0x27, 0x2A, 0x2B, 0x2C, 0x2D, 0x2F, 0x30, 0x44,
    };

    public static string Name(byte opcode) => opcode switch
    {
        0x01 => Loc.T("Restaurar padrões", "Restore defaults"),
        0x02 => Loc.T("Apagar pareamentos", "Clear pairings"),
        0x03 => Loc.T("Reset de fábrica", "Factory reset"),
        0x04 => Loc.T("Controle de mídia", "Media control"),
        0x05 => Loc.T("Piscar LED", "Blink LED"),
        0x06 => Loc.T("Detecção no ouvido", "In-ear detection"),
        0x07 => Loc.T("Valor de ruído", "Noise value"),
        0x08 => "Volume",
        0x09 => Loc.T("Modo jogo", "Game mode"),
        0x0C => Loc.T("Modo de ruído", "Noise mode"),
        0x10 => Loc.T("Modo sono", "Sleep mode"),
        0x12 => "LED",
        0x14 => Loc.T("Desligamento automático", "Auto power-off"),
        0x16 => Loc.T("Balanço de canais", "Channel balance"),
        0x17 => Loc.T("ANC (cena)", "ANC (scene)"),
        0x18 => Loc.T("Nome do dispositivo", "Device name"),
        0x19 => Loc.T("Idioma de voz", "Voice language"),
        0x1D => Loc.T("Volume dos avisos", "Prompt volume"),
        0x20 => Loc.T("EQ paramétrico v1", "Parametric EQ v1"),
        0x22 => Loc.T("EQ paramétrico v2", "Parametric EQ v2"),
        0x23 => "LDAC",
        0x24 => Loc.T("Multiponto", "Multipoint"),
        0x2A => Loc.T("Detecção de vento", "Wind detection"),
        0x2B => Loc.T("Gestos", "Gestures"),
        0x2C => Loc.T("Detecção de uso", "Wear detection"),
        0x2D => Loc.T("Áudio espacial", "Spatial audio"),
        0x2F => Loc.T("Bateria", "Battery"),
        0x30 => Loc.T("Versão", "Version"),
        0x3D => Loc.T("Tocar som", "Play sound"),
        0xFE => Loc.T("Consulta", "Query"),
        _ => $"0x{opcode:X2}",
    };
}
