using DeskBuds.Protocol;

namespace DeskBuds.Core;

/// <summary>
/// Decide quando avisar sobre bateria baixa: uma vez por ciclo de descarga, por fone,
/// com histerese de 5 pontos para não repetir o aviso quando a leitura oscila.
/// </summary>
public sealed class BatteryAlertMonitor
{
    private const int Hysteresis = 5;
    private readonly HashSet<string> _alerted = [];

    public int Threshold { get; set; } = 20;

    public IReadOnlyList<string> Evaluate(QcyBattery battery)
    {
        var alerts = new List<string>();
        Check("Fone esquerdo", battery.Left, battery.LeftCharging, alerts);
        Check("Fone direito", battery.Right, battery.RightCharging, alerts);
        return alerts;
    }

    public void Reset() => _alerted.Clear();

    private void Check(string label, byte? level, bool charging, List<string> alerts)
    {
        if (level is not byte value)
        {
            return;
        }

        if (charging || value > Threshold + Hysteresis)
        {
            _alerted.Remove(label);
            return;
        }

        if (value <= Threshold && _alerted.Add(label))
        {
            alerts.Add($"{label}: {value}%");
        }
    }
}

/// <summary>
/// Liga o modo jogo enquanto um processo da lista estiver em primeiro plano e devolve o
/// estado anterior ao sair — sem brigar com uma mudança manual feita no meio do caminho.
/// </summary>
public sealed class AutoGameModeRule
{
    private bool _active;
    private bool? _restoreTo;

    public IReadOnlyCollection<string> Processes { get; set; } = [];

    /// <returns>O estado que o modo jogo deve assumir, ou null para não mexer.</returns>
    public bool? Evaluate(string? foregroundProcess, bool? currentGameMode)
    {
        var matches = foregroundProcess is not null && Processes.Any(process =>
            string.Equals(Normalize(process), Normalize(foregroundProcess), StringComparison.OrdinalIgnoreCase));

        if (matches && !_active)
        {
            _active = true;
            _restoreTo = currentGameMode;
            return currentGameMode == true ? null : true;
        }

        if (!matches && _active)
        {
            _active = false;
            var restore = _restoreTo;
            _restoreTo = null;
            return restore == false && currentGameMode == true ? false : null;
        }

        return null;
    }

    private static string Normalize(string name)
    {
        var trimmed = name.Trim();
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? trimmed[..^4] : trimmed;
    }
}

public static class Labels
{
    public static string Action(QcyKeyAction action) => action switch
    {
        QcyKeyAction.None => "Sem ação",
        QcyKeyAction.PlayPause => "Tocar / pausar",
        QcyKeyAction.PreviousTrack => "Faixa anterior",
        QcyKeyAction.NextTrack => "Próxima faixa",
        QcyKeyAction.VoiceAssistant => "Assistente de voz",
        QcyKeyAction.VolumeUp => "Aumentar volume",
        QcyKeyAction.VolumeDown => "Diminuir volume",
        QcyKeyAction.GameMode => "Modo jogo",
        QcyKeyAction.AnswerCall => "Atender chamada",
        QcyKeyAction.RejectCall => "Recusar chamada",
        QcyKeyAction.HoldCall => "Colocar em espera",
        QcyKeyAction.Redial => "Rediscar",
        _ => $"Função 0x{(byte)action:X2}",
    };

    public static string Action(byte id) =>
        Enum.IsDefined((QcyKeyAction)id) ? Action((QcyKeyAction)id) : $"Função desconhecida 0x{id:X2}";

    public static string Gesture(QcyGesture gesture)
    {
        var kind = gesture.Kind switch
        {
            QcyGestureKind.SingleTap => "Toque único",
            QcyGestureKind.DoubleTap => "Toque duplo",
            QcyGestureKind.TripleTap => "Toque triplo",
            QcyGestureKind.QuadTap => "Toque quádruplo",
            _ => "Pressionar e segurar",
        };
        return kind;
    }

    public static string Side(QcySide side) => side == QcySide.Left ? "Esquerdo" : "Direito";

    public static string AutoPowerOff(ushort? minutes, QcyProduct product) => minutes switch
    {
        null => "—",
        ushort value when QcyProductCatalog.IsAutoPowerOffNever(product, value) => "Nunca",
        < 60 => $"{minutes} minutos",
        ushort value when value % 60 == 0 => value == 60 ? "1 hora" : $"{value / 60} horas",
        _ => $"{minutes} minutos",
    };
}

/// <summary>Curvas sugeridas para o EQ personalizado (±6 dB, 10 bandas de 31 Hz a 16 kHz).</summary>
public static class SuggestedCurves
{
    public static IReadOnlyList<SavedEqualizerCurve> All { get; } =
    [
        new("Plano", [0, 0, 0, 0, 0, 0, 0, 0, 0, 0]),
        new("Graves suaves", [4, 3.5, 2.5, 1, 0, 0, 0, 0, 0.5, 1]),
        new("Voz e podcast", [-3, -2, -1, 0, 1.5, 3, 3.5, 2.5, 1, 0]),
        new("Clareza (agudos)", [0, 0, 0, 0, 0, 0.5, 1.5, 3, 4, 4.5]),
        new("Jogos (passos)", [-2, -1.5, -1, 0, 0, 1, 3, 4, 2.5, 1]),
        new("Noturno (volume baixo)", [3, 2.5, 1.5, 0.5, 0, 0, 0.5, 1.5, 2, 2]),
        new("Em V", [4.5, 3.5, 2, 0, -1.5, -1.5, 0, 2, 3.5, 4.5]),
    ];
}
