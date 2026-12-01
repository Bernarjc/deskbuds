namespace DeskBuds.Protocol;

public enum QcySide
{
    Left,
    Right,
}

public enum QcyGestureKind
{
    SingleTap,
    DoubleTap,
    TripleTap,
    QuadTap,
    LongPress,
}

/// <summary>Uma tecla do mapa 000D/0x2B (ex.: 0x03 = toque duplo esquerdo no modo música).</summary>
public sealed record QcyGesture(byte KeyId, QcySide Side, QcyGestureKind Kind, bool DuringCall)
{
    public static QcyGesture? FromKeyId(byte keyId)
    {
        var duringCall = keyId is >= 0x15 and <= 0x1E;
        var index = duringCall ? keyId - 0x15 : keyId - 0x01;
        if (!duringCall && keyId is < 0x01 or > 0x0A)
        {
            return null;
        }

        var side = index % 2 == 0 ? QcySide.Left : QcySide.Right;
        var kind = (index / 2) switch
        {
            0 => QcyGestureKind.SingleTap,
            1 => QcyGestureKind.DoubleTap,
            2 => QcyGestureKind.TripleTap,
            3 => QcyGestureKind.QuadTap,
            _ => QcyGestureKind.LongPress,
        };
        return new QcyGesture(keyId, side, kind, duringCall);
    }
}

/// <summary>Funções atribuíveis a um gesto, conforme a tabela pública do Quicky.</summary>
public enum QcyKeyAction : byte
{
    None = 0x00,
    PlayPause = 0x01,
    PreviousTrack = 0x02,
    NextTrack = 0x03,
    VoiceAssistant = 0x04,
    VolumeUp = 0x05,
    VolumeDown = 0x06,
    GameMode = 0x07,
    AnswerCall = 0x08,
    RejectCall = 0x09,
    HoldCall = 0x0A,
    Redial = 0x0B,
}

public static class QcyKeyFunctions
{
    /// <summary>Lê pares (tecla, função). Retorna vazio se o tamanho for ímpar.</summary>
    public static IReadOnlyDictionary<byte, byte> Parse(ReadOnlySpan<byte> value)
    {
        var result = new SortedDictionary<byte, byte>();
        if (value.Length % 2 != 0)
        {
            return result;
        }

        for (var offset = 0; offset < value.Length; offset += 2)
        {
            result[value[offset]] = value[offset + 1];
        }

        return result;
    }

    /// <summary>
    /// Codifica o mapa completo. Teclas lidas do fone e não editadas são preservadas para
    /// que a escrita nunca apague um gesto desconhecido.
    /// </summary>
    public static byte[] Encode(IReadOnlyDictionary<byte, byte> current, IReadOnlyDictionary<byte, byte> changes)
    {
        var merged = new SortedDictionary<byte, byte>();
        foreach (var pair in current)
        {
            merged[pair.Key] = pair.Value;
        }

        foreach (var pair in changes)
        {
            merged[pair.Key] = pair.Value;
        }

        var result = new byte[merged.Count * 2];
        var offset = 0;
        foreach (var pair in merged)
        {
            result[offset++] = pair.Key;
            result[offset++] = pair.Value;
        }

        return result;
    }

    public static bool IsCallAction(QcyKeyAction action) =>
        action is QcyKeyAction.AnswerCall or QcyKeyAction.RejectCall or QcyKeyAction.HoldCall or QcyKeyAction.Redial;
}
