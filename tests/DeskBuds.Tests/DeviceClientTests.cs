using DeskBuds.Device;
using DeskBuds.Protocol;

namespace DeskBuds.Tests;

[TestClass]
public sealed class DeviceClientTests
{
    private static Task<QcyDeviceClient> Connect(FakeQcyBuds fake) =>
        QcyDeviceClient.CreateAsync(
            fake,
            QcyProductCatalog.QcyBuds,
            responseTimeout: TimeSpan.FromMilliseconds(150),
            discoveryTimeout: TimeSpan.FromMilliseconds(100));

    [TestMethod]
    public async Task InitialRefreshReadsQcyBudsState()
    {
        var fake = new FakeQcyBuds();
        await using var client = await Connect(fake);
        var state = client.State;

        Assert.AreEqual("V0.2.0.5", state.FirmwareVersion);
        Assert.AreEqual((byte)80, state.Battery.Left);
        Assert.AreEqual((byte)60, state.Battery.Case);
        Assert.IsTrue(state.Battery.CaseCharging);
        Assert.AreEqual(false, state.GameMode);
        Assert.AreEqual(false, state.SleepMode);
        Assert.IsTrue(state.IsAutoPowerOffNever);
        Assert.AreEqual((byte)50, state.SoundBalance);
        Assert.AreEqual("QCY Buds", state.ReportedName);
        Assert.AreEqual(EqualizerWritePath.DirectCharacteristic, state.EqualizerWritePath);
        Assert.AreEqual(QcyEqualizerFormat.V1, state.EqualizerCurve!.Format);
        Assert.AreEqual(6, state.KeyFunctions.Count);
        Assert.AreEqual(FeatureStatus.Confirmed, state.Status(QcyFeature.GameMode));
        Assert.AreEqual(FeatureStatus.Unavailable, state.Status(QcyFeature.FindEarphone));
    }

    [TestMethod]
    public async Task ToggleIsConfirmedByEcho()
    {
        var fake = new FakeQcyBuds();
        await using var client = await Connect(fake);

        Assert.AreEqual(WriteOutcome.Confirmed, await client.SetGameModeAsync(true));
        Assert.AreEqual(true, client.State.GameMode);
    }

    [TestMethod]
    public async Task ToggleIsConfirmedByFollowUpQueryWhenFirmwareDoesNotEcho()
    {
        var fake = new FakeQcyBuds { EchoWrites = false };
        await using var client = await Connect(fake);

        Assert.AreEqual(WriteOutcome.Confirmed, await client.SetSleepModeAsync(true));
        Assert.AreEqual(true, client.State.SleepMode);
    }

    [TestMethod]
    public async Task RejectedWriteIsReportedInsteadOfSuccess()
    {
        // Regressão do upstream: qualquer resposta do opcode era tratada como sucesso.
        var fake = new FakeQcyBuds();
        fake.RejectWrites.Add(QcyOpcodes.GameMode);
        await using var client = await Connect(fake);

        await Assert.ThrowsExactlyAsync<DeviceRejectedException>(() => client.SetGameModeAsync(true));
        Assert.AreEqual(false, client.State.GameMode);
    }

    [TestMethod]
    public async Task ConfirmedFeatureWithoutAnswerThrows()
    {
        var fake = new FakeQcyBuds();
        await using var client = await Connect(fake);
        fake.Silent.Add(QcyOpcodes.SoundBalance);

        await Assert.ThrowsExactlyAsync<DeviceNotConfirmedException>(() => client.SetSoundBalanceAsync(30));
    }

    [TestMethod]
    public async Task ExpectedFeatureWithoutReadbackIsSentUnconfirmed()
    {
        var fake = new FakeQcyBuds();
        fake.Silent.Add(QcyOpcodes.DeviceName);
        await using var client = await Connect(fake);

        Assert.AreEqual(FeatureStatus.Expected, client.State.Status(QcyFeature.DeviceName));
        Assert.AreEqual(WriteOutcome.SentUnconfirmed, await client.SetDeviceNameAsync("Meu QCY"));
        Assert.IsTrue(fake.Writes.Any(write => write.Value.Length > 2 && write.Value[2] == QcyOpcodes.DeviceName));
    }

    [TestMethod]
    public async Task NeverAutoPowerOffUsesProductSentinel()
    {
        var fake = new FakeQcyBuds();
        await using var client = await Connect(fake);

        Assert.AreEqual(WriteOutcome.Confirmed, await client.SetAutoPowerOffAsync(30));
        Assert.AreEqual((ushort)30, client.State.AutoPowerOffMinutes);
        Assert.AreEqual(WriteOutcome.Confirmed, await client.SetAutoPowerOffAsync(null));
        CollectionAssert.AreEqual(Convert.FromHexString("E8FD0000"), fake.Registers[QcyOpcodes.AutoPowerOff]);
    }

    [TestMethod]
    public async Task PresetIsWrittenDirectlyAndVerifiedByReadback()
    {
        var fake = new FakeQcyBuds();
        await using var client = await Connect(fake);

        Assert.AreEqual(WriteOutcome.Confirmed, await client.SetEqualizerPresetAsync(3));
        Assert.AreEqual((byte)3, client.State.EqualizerPreset);
        var write = fake.Writes.Last(item => item.Uuid == QcyUuids.Equalizer);
        CollectionAssert.AreEqual(new byte[] { 3 }, write.Value);
    }

    [TestMethod]
    public async Task CustomCurveUsesDirectCharacteristicAndPreservesFirmwareQ()
    {
        var fake = new FakeQcyBuds();
        await using var client = await Connect(fake);
        double[] gains = [5, 4, 3, 0, 0, 0, 0, 2, 9, -9];

        Assert.AreEqual(WriteOutcome.Confirmed, await client.SetCustomEqualizerAsync(gains));

        var written = QcyEqualizerCurve.Parse(fake.Value(QcyUuids.Equalizer), 10)!;
        Assert.AreEqual((byte)6, written.PresetIndex, "QCY Buds: personalizado logo após os 6 presets.");
        Assert.AreEqual(6, written.Bands[8].Gain, "Ganhos limitados a ±6 dB.");
        Assert.AreEqual(-6, written.Bands[9].Gain);
        Assert.AreEqual(0.71, written.Bands[0].Q, "O Q de fábrica deve ser preservado.");
    }

    [TestMethod]
    public async Task CustomCurveFallsBackToCommandV2WithFragmentedResponses()
    {
        var fake = new FakeQcyBuds { NotificationChunkSize = 20 };
        fake.SetValue(QcyUuids.Equalizer, [0x01]); // 000B só com o preset
        fake.Registers[QcyOpcodes.EqualizerV2] = QcyEqualizerCurve
            .CreateFlat([31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000], 1, QcyEqualizerFormat.V2)
            .ToBytes();
        await using var client = await Connect(fake);

        Assert.AreEqual(EqualizerWritePath.CommandV2, client.State.EqualizerWritePath);
        Assert.AreEqual(WriteOutcome.Confirmed, await client.SetCustomEqualizerAsync([1, 1, 1, 1, 1, 1, 1, 1, 1, 1]));
    }

    [TestMethod]
    public async Task KeyFunctionsPreserveUntouchedKeys()
    {
        var fake = new FakeQcyBuds();
        await using var client = await Connect(fake);

        var outcome = await client.SetKeyFunctionsAsync(new Dictionary<byte, byte> { [0x03] = (byte)QcyKeyAction.VolumeDown });

        Assert.AreEqual(WriteOutcome.Confirmed, outcome);
        var map = QcyKeyFunctions.Parse(fake.Value(QcyUuids.KeyFunctions));
        Assert.AreEqual(6, map.Count);
        Assert.AreEqual((byte)QcyKeyAction.VolumeDown, map[0x03]);
        Assert.AreEqual((byte)QcyKeyAction.VoiceAssistant, map[0x09]);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            client.SetKeyFunctionsAsync(new Dictionary<byte, byte> { [0x05] = 1 }));
    }

    [TestMethod]
    public async Task ResetUsesV1CharacteristicWhenPresent()
    {
        var fake = new FakeQcyBuds();
        await using var client = await Connect(fake);

        await client.ResetDefaultsAsync();
        await client.ClearPairingAsync();

        var resets = fake.Writes.Where(write => write.Uuid == QcyUuids.ResetV1).ToArray();
        CollectionAssert.AreEqual(new byte[] { 0x01 }, resets[0].Value);
        CollectionAssert.AreEqual(new byte[] { 0x02 }, resets[1].Value);
    }

    [TestMethod]
    public async Task ResetFallsBackToFramedCommand()
    {
        var fake = new FakeQcyBuds();
        fake.Remove(QcyUuids.ResetV1);
        await using var client = await Connect(fake);

        await client.ResetDefaultsAsync();

        CollectionAssert.AreEqual(Convert.FromHexString("FF020100"), fake.Writes.Last().Value);
    }

    [TestMethod]
    public async Task WorksWithoutCommandChannel()
    {
        var fake = new FakeQcyBuds(commandChannel: false);
        await using var client = await Connect(fake);

        Assert.IsFalse(client.State.HasCommandChannel);
        Assert.AreEqual((byte)75, client.State.Battery.Right);
        Assert.AreEqual(FeatureStatus.Unavailable, client.State.Status(QcyFeature.GameMode));
        Assert.IsTrue(client.State.CanWriteCustomEqualizer);
    }

    [TestMethod]
    public async Task UnsolicitedNotificationsUpdateState()
    {
        var fake = new FakeQcyBuds();
        await using var client = await Connect(fake);
        QcyDeviceState? last = null;
        client.StateChanged += (_, state) => last = state;

        fake.Notify(QcyOpcodes.Battery, [0x0A, 0x09, 0x00]);

        Assert.AreEqual((byte)10, last!.Battery.Left);
        Assert.AreEqual((byte)60, last.Battery.Case, "Estojo sem leitura mantém o valor anterior.");
    }

    [TestMethod]
    public async Task DisconnectFailsPendingCommandAndMarksState()
    {
        var fake = new FakeQcyBuds();
        await using var client = await Connect(fake);

        fake.SimulateDisconnect();

        Assert.IsFalse(client.State.IsConnected);
        Assert.AreEqual(FeatureStatus.Unavailable, client.State.Status(QcyFeature.GameMode));
    }

    [TestMethod]
    public async Task RawFrameMustBeWellFormed()
    {
        var fake = new FakeQcyBuds();
        await using var client = await Connect(fake);

        await Assert.ThrowsExactlyAsync<ArgumentException>(() => client.SendRawFrameAsync([0xFF, 0x09], null));
        var response = await client.SendRawFrameAsync(QcyCommands.Request(0x16), 0x16);
        CollectionAssert.AreEqual(new byte[] { 50 }, response);
    }
}
