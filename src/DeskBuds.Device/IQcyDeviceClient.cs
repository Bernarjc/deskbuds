namespace DeskBuds.Device;

/// <summary>Sessão com um fone QCY, independente do protocolo (moldura FF ou RCSP da Jieli).</summary>
public interface IQcyDeviceClient : IAsyncDisposable
{
    QcyDeviceState State { get; }
    IReadOnlyCollection<GattCharacteristicInfo> Characteristics { get; }

    event EventHandler<QcyDeviceState>? StateChanged;
    event EventHandler<ProtocolTraceEntry>? ProtocolTrace;

    Task RefreshAsync(CancellationToken cancellationToken = default);
    Task RefreshBatteryAsync(CancellationToken cancellationToken = default);

    Task<WriteOutcome> SetGameModeAsync(bool enabled, CancellationToken cancellationToken = default);
    Task<WriteOutcome> SetSleepModeAsync(bool enabled, CancellationToken cancellationToken = default);
    Task<WriteOutcome> SetAutoPowerOffAsync(ushort? minutes, CancellationToken cancellationToken = default);
    Task<WriteOutcome> SetSoundBalanceAsync(int value, CancellationToken cancellationToken = default);
    Task<WriteOutcome> SetToneVolumeAsync(double percentage, CancellationToken cancellationToken = default);
    Task<WriteOutcome> SetDeviceNameAsync(string name, CancellationToken cancellationToken = default);
    Task<WriteOutcome> SetEqualizerPresetAsync(byte presetIndex, CancellationToken cancellationToken = default);
    Task<WriteOutcome> SetCustomEqualizerAsync(IReadOnlyList<double> gains, CancellationToken cancellationToken = default);
    Task<WriteOutcome> SetKeyFunctionsAsync(IReadOnlyDictionary<byte, byte> changes, CancellationToken cancellationToken = default);
    Task ResetDefaultsAsync(CancellationToken cancellationToken = default);
    Task ClearPairingAsync(CancellationToken cancellationToken = default);

    /// <summary>Consulta somente leitura de um opcode QCY (no RCSP, pelo túnel FF).</summary>
    Task<byte[]?> QueryAsync(byte opcode, CancellationToken cancellationToken = default);

    /// <summary>Envia um quadro bruto do protocolo deste fone (laboratório, modo avançado).</summary>
    Task<byte[]?> SendRawFrameAsync(byte[] frame, byte? expectOpcode, CancellationToken cancellationToken = default);

    /// <summary>Valida um quadro bruto no formato do protocolo deste fone.</summary>
    bool IsValidRawFrame(byte[] frame);
}
