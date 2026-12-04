using CommunityToolkit.Mvvm.ComponentModel;
using DeskBuds.Core;
using DeskBuds.Device;
using DeskBuds.Protocol;

namespace DeskBuds.App.ViewModels;

public sealed partial class EqBandViewModel : ObservableObject
{
    public EqBandViewModel(ushort frequency, double minimum, double maximum)
    {
        Frequency = frequency;
        Minimum = minimum;
        Maximum = maximum;
    }

    public ushort Frequency { get; }
    public double Minimum { get; }
    public double Maximum { get; }

    public string FrequencyLabel => Frequency >= 1000 ? $"{Frequency / 1000d:0.#}k" : Frequency.ToString();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GainLabel))]
    public partial double Gain { get; set; }

    public string GainLabel => Gain switch
    {
        > 0.04 => $"+{Gain:0.0}",
        < -0.04 => $"{Gain:0.0}",
        _ => "0",
    };

    public event EventHandler? GainEdited;

    partial void OnGainChanged(double value) => GainEdited?.Invoke(this, EventArgs.Empty);
}

public sealed partial class GestureRowViewModel : ObservableObject
{
    public static IReadOnlyList<QcyKeyAction> AllActions { get; } = Enum.GetValues<QcyKeyAction>();

    public static IReadOnlyList<string> ActionLabels { get; } = AllActions.Select(Labels.Action).ToArray();

    public GestureRowViewModel(byte keyId, byte action)
    {
        KeyId = keyId;
        var gesture = QcyGesture.FromKeyId(keyId);
        Title = gesture is null ? Loc.T($"Tecla 0x{keyId:X2}", $"Key 0x{keyId:X2}") : Labels.Gesture(gesture);
        Side = gesture is null ? "—" : Labels.Side(gesture.Side);
        DuringCall = gesture?.DuringCall ?? false;
        Icon = gesture?.Side == QcySide.Right ? Loc.T("D", "R") : Loc.T("E", "L");
        DeviceAction = action;
        ActionIndex = IndexOf(action);
    }

    public byte KeyId { get; }
    public string Title { get; }
    public string Side { get; }
    public string Icon { get; }
    public bool DuringCall { get; }
    public byte DeviceAction { get; set; }

    public IReadOnlyList<string> Options => ActionLabels;

    [ObservableProperty]
    public partial int ActionIndex { get; set; }

    public byte SelectedAction => ActionIndex >= 0 && ActionIndex < AllActions.Count ? (byte)AllActions[ActionIndex] : DeviceAction;

    public event EventHandler? ActionEdited;

    public static int IndexOf(byte action)
    {
        for (var index = 0; index < AllActions.Count; index++)
        {
            if ((byte)AllActions[index] == action)
            {
                return index;
            }
        }

        return -1;
    }

    partial void OnActionIndexChanged(int value) => ActionEdited?.Invoke(this, EventArgs.Empty);
}

public sealed record CandidateItem(QcyDeviceCandidate Candidate)
{
    public string Title => Candidate.Name;

    public string Detail
    {
        get
        {
            var battery = Candidate.Battery;
            var parts = new List<string> { Candidate.Product.Name };
            if (Candidate.VendorId is ushort vendor)
            {
                parts.Add($"ID {vendor}");
            }

            if (Candidate.SignalStrength is short signal)
            {
                parts.Add($"{signal} dBm");
            }

            if (battery.HasAnyReading)
            {
                parts.Add(Loc.T("E ", "L ") + $"{battery.Left?.ToString() ?? "—"}% · " + Loc.T("D ", "R ") + $"{battery.Right?.ToString() ?? "—"}%");
            }

            return string.Join(" · ", parts);
        }
    }
}

public sealed record TraceLine(ProtocolTraceEntry Entry)
{
    public string Time => Entry.Timestamp.ToString("HH:mm:ss.fff");
    public string Direction => Entry.Direction switch
    {
        TraceDirection.Tx => "TX",
        TraceDirection.Rx => "RX",
        TraceDirection.Error => Loc.T("ERRO", "ERR"),
        _ => "INFO",
    };
    public string Channel => Entry.Channel;
    public string Hex => Entry.Hex;
    public string Description => Entry.Description;
}
