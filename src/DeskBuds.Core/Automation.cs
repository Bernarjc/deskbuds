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
        Check(Loc.T("Fone esquerdo", "Left earbud"), battery.Left, battery.LeftCharging, alerts);
        Check(Loc.T("Fone direito", "Right earbud"), battery.Right, battery.RightCharging, alerts);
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
        QcyKeyAction.None => Loc.T("Sem ação", "No action"),
        QcyKeyAction.PlayPause => Loc.T("Tocar / pausar", "Play / pause"),
        QcyKeyAction.PreviousTrack => Loc.T("Faixa anterior", "Previous track"),
        QcyKeyAction.NextTrack => Loc.T("Próxima faixa", "Next track"),
        QcyKeyAction.VoiceAssistant => Loc.T("Assistente de voz", "Voice assistant"),
        QcyKeyAction.VolumeUp => Loc.T("Aumentar volume", "Volume up"),
        QcyKeyAction.VolumeDown => Loc.T("Diminuir volume", "Volume down"),
        QcyKeyAction.GameMode => Loc.T("Modo jogo", "Game mode"),
        QcyKeyAction.AnswerCall => Loc.T("Atender chamada", "Answer call"),
        QcyKeyAction.RejectCall => Loc.T("Recusar chamada", "Reject call"),
        QcyKeyAction.HoldCall => Loc.T("Colocar em espera", "Hold call"),
        QcyKeyAction.Redial => Loc.T("Rediscar", "Redial"),
        _ => Loc.T($"Função 0x{(byte)action:X2}", $"Function 0x{(byte)action:X2}"),
    };

    public static string Action(byte id) =>
        Enum.IsDefined((QcyKeyAction)id) ? Action((QcyKeyAction)id) : Loc.T($"Função desconhecida 0x{id:X2}", $"Unknown function 0x{id:X2}");

    public static string Gesture(QcyGesture gesture)
    {
        var kind = gesture.Kind switch
        {
            QcyGestureKind.SingleTap => Loc.T("Toque único", "Single tap"),
            QcyGestureKind.DoubleTap => Loc.T("Toque duplo", "Double tap"),
            QcyGestureKind.TripleTap => Loc.T("Toque triplo", "Triple tap"),
            QcyGestureKind.QuadTap => Loc.T("Toque quádruplo", "Quadruple tap"),
            _ => Loc.T("Pressionar e segurar", "Press and hold"),
        };
        return kind;
    }

    public static string Side(QcySide side) => side == QcySide.Left ? Loc.T("Esquerdo", "Left") : Loc.T("Direito", "Right");

    public static string AutoPowerOff(ushort? minutes, QcyProduct product) => minutes switch
    {
        null => "—",
        ushort value when QcyProductCatalog.IsAutoPowerOffNever(product, value) => Loc.T("Nunca", "Never"),
        < 60 => Loc.T($"{minutes} minutos", $"{minutes} minutes"),
        ushort value when value % 60 == 0 => value == 60 ? Loc.T("1 hora", "1 hour") : Loc.T($"{value / 60} horas", $"{value / 60} hours"),
        _ => Loc.T($"{minutes} minutos", $"{minutes} minutes"),
    };
}

/// <summary>Curvas sugeridas para o EQ personalizado (±6 dB, 10 bandas de 31 Hz a 16 kHz).</summary>
public static class SuggestedCurves
{
    public static IReadOnlyList<SavedEqualizerCurve> All { get; } =
    [
        new(Loc.T("Plano", "Flat"), [0, 0, 0, 0, 0, 0, 0, 0, 0, 0]),
        new(Loc.T("Graves suaves", "Gentle bass"), [4, 3.5, 2.5, 1, 0, 0, 0, 0, 0.5, 1]),
        new(Loc.T("Voz e podcast", "Voice and podcast"), [-3, -2, -1, 0, 1.5, 3, 3.5, 2.5, 1, 0]),
        new(Loc.T("Clareza (agudos)", "Clarity (treble)"), [0, 0, 0, 0, 0, 0.5, 1.5, 3, 4, 4.5]),
        new(Loc.T("Jogos (passos)", "Games (footsteps)"), [-2, -1.5, -1, 0, 0, 1, 3, 4, 2.5, 1]),
        new(Loc.T("Noturno (volume baixo)", "Night (low volume)"), [3, 2.5, 1.5, 0.5, 0, 0, 0.5, 1.5, 2, 2]),
        new(Loc.T("Em V", "V-shape"), [4.5, 3.5, 2, 0, -1.5, -1.5, 0, 2, 3.5, 4.5]),
    ];
}
