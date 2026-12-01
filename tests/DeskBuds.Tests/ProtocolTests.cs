using DeskBuds.Protocol;

namespace DeskBuds.Tests;

[TestClass]
public sealed class PacketTests
{
    [TestMethod]
    public void PackBuildsFramedCommand() =>
        CollectionAssert.AreEqual(Convert.FromHexString("FF03FE0109"), QcyCommands.Request(0x09));

    [TestMethod]
    public void ParseReadsMultipleBlocks()
    {
        var commands = QcyPacket.Parse(Convert.FromHexString("FF0809010110010014020A00"));
        Assert.AreEqual(0, commands.Count, "Tamanho declarado divergente deve invalidar o quadro.");

        var frame = QcyPacket.PackMany([new(0x09, [0x01]), new(0x10, [0x02])]);
        commands = QcyPacket.Parse(frame);
        Assert.AreEqual(2, commands.Count);
        Assert.AreEqual(0x10, commands[1].Opcode);
        CollectionAssert.AreEqual(new byte[] { 0x02 }, commands[1].Parameters);
    }

    [TestMethod]
    public void ParseRejectsTruncatedParameters() =>
        Assert.AreEqual(0, QcyPacket.Parse(Convert.FromHexString("FF0309050101")).Count);

    [TestMethod]
    public void AssemblerJoinsFragmentsAndSplitsConcatenatedFrames()
    {
        var assembler = new QcyFrameAssembler();
        var curve = QcyEqualizerCurve.CreateFlat([31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000], 6, QcyEqualizerFormat.V2);
        var big = curve.ToCommandFrame();
        Assert.IsTrue(big.Length > 20);

        var now = DateTimeOffset.UtcNow;
        Assert.AreEqual(0, assembler.Append(big.AsSpan(0, 20), now).Count);
        Assert.AreEqual(0, assembler.Append(big.AsSpan(20, 20), now).Count);
        var small = QcyPacket.Pack(0x09, [0x01]);
        var frames = assembler.Append([.. big.AsSpan(40), .. small], now);

        Assert.AreEqual(2, frames.Count);
        CollectionAssert.AreEqual(big, frames[0]);
        CollectionAssert.AreEqual(small, frames[1]);
    }

    [TestMethod]
    public void AssemblerDropsGarbageAndStaleFragments()
    {
        var assembler = new QcyFrameAssembler(TimeSpan.FromMilliseconds(100));
        var discarded = 0;
        assembler.Discarded += bytes => discarded += bytes.Length;
        var start = DateTimeOffset.UtcNow;

        Assert.AreEqual(0, assembler.Append([0x01, 0x02, 0xFF, 0x10], start).Count);
        var frames = assembler.Append(QcyPacket.Pack(0x09, [0x02]), start.AddSeconds(1));

        Assert.AreEqual(1, frames.Count);
        Assert.IsTrue(discarded >= 4);
    }
}

[TestClass]
public sealed class AdvertisementTests
{
    [TestMethod]
    public void ParsesQcyBudsVendorBatteryAndControlAddress()
    {
        var data = new byte[24];
        data[0] = 0x19; // 6518 = 0x1976
        data[1] = 0x76;
        data[3] = 0x08;
        data[5] = 0x50;            // esquerdo 80%
        data[6] = 0x80 | 0x4B;     // direito 75% carregando
        data[7] = 0x00;            // estojo sem leitura
        // Endereço de controle 1A:2B:3C:4D:5E:6F em ordem embaralhada [12]:[11]:[13]:[16]:[15]:[14]
        data[12] = 0x1A; data[11] = 0x2B; data[13] = 0x3C; data[16] = 0x4D; data[15] = 0x5E; data[14] = 0x6F;

        var advertisement = QcyAdvertisement.Parse(data)!;

        Assert.AreEqual(QcyProductCatalog.QcyBudsVendorId, advertisement.VendorId);
        Assert.AreEqual((byte)80, advertisement.Battery.Left);
        Assert.AreEqual((byte)75, advertisement.Battery.Right);
        Assert.IsTrue(advertisement.Battery.RightCharging);
        Assert.IsNull(advertisement.Battery.Case, "0x00 é ausência de leitura, não 0%.");
        Assert.AreEqual("1A:2B:3C:4D:5E:6F", QcyAdvertisement.FormatAddress(advertisement.ControlAddress!.Value));
        Assert.IsNull(advertisement.OtherAddress);
        Assert.AreEqual("QCY Buds", QcyProductCatalog.Resolve(advertisement.VendorId, null).Name);
    }

    [TestMethod]
    public void RedactsAddress() =>
        Assert.AreEqual("••:••:••:••:5E:6F", QcyAdvertisement.RedactAddress(0x1A2B3C4D5E6F));

    [TestMethod]
    public void BatteryMergeKeepsPreviousValues()
    {
        var merged = QcyBattery.Parse([0, 70, 0]).MergeOver(new QcyBattery(90, 60, 40, CaseCharging: true));
        Assert.AreEqual((byte)90, merged.Left);
        Assert.AreEqual((byte)70, merged.Right);
        Assert.AreEqual((byte)40, merged.Case);
        Assert.IsTrue(merged.CaseCharging);
    }

    [TestMethod]
    [DataRow("00020005", "V0.2.0.5")]
    [DataRow("03000D", "V3.0.13")]
    [DataRow("03000D03000D", "V3.0.13")]
    [DataRow("03000D03000E", "E V3.0.13 · D V3.0.14")]
    [DataRow("56302E322E302E35", "V0.2.0.5")]
    public void FormatsFirmwareVersions(string hex, string expected) =>
        Assert.AreEqual(expected, QcyFirmwareVersion.Format(Convert.FromHexString(hex)));
}

[TestClass]
public sealed class EqualizerTests
{
    private static readonly ushort[] Frequencies = [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];

    [TestMethod]
    public void ParsesV1AndV2ByExpectedBandCount()
    {
        var v1 = QcyEqualizerCurve.CreateFlat(Frequencies, 2, QcyEqualizerFormat.V1).ToBytes();
        var v2 = QcyEqualizerCurve.CreateFlat(Frequencies, 2, QcyEqualizerFormat.V2).ToBytes();
        Assert.AreEqual(63, v1.Length);
        Assert.AreEqual(73, v2.Length);

        Assert.AreEqual(QcyEqualizerFormat.V1, QcyEqualizerCurve.Parse(v1, 10)!.Format);
        Assert.AreEqual(QcyEqualizerFormat.V2, QcyEqualizerCurve.Parse(v2, 10)!.Format);
        Assert.AreEqual(10, QcyEqualizerCurve.Parse(v1, 10)!.Bands.Count);
    }

    [TestMethod]
    public void RejectsImplausibleCurves()
    {
        var bytes = QcyEqualizerCurve.CreateFlat(Frequencies, 0, QcyEqualizerFormat.V1).ToBytes();
        bytes[3] = 0; // primeira frequência 0 Hz
        bytes[4] = 0;
        Assert.IsNull(QcyEqualizerCurve.TryParse(bytes, QcyEqualizerFormat.V1));
    }

    [TestMethod]
    public void WithGainsPreservesQAndTypeAndClampsToProductRange()
    {
        var original = new QcyEqualizerCurve(
            1,
            0,
            Frequencies.Select((frequency, index) => new QcyEqualizerBand(frequency, 0, 0.71, (byte)(index == 0 ? 1 : 0))).ToArray(),
            QcyEqualizerFormat.V2);

        var updated = original.WithGains([9, -9, 1.234, 0, 0, 0, 0, 0, 0, 0], 6, -6, 6);

        Assert.AreEqual((byte)6, updated.PresetIndex);
        Assert.AreEqual(6, updated.Bands[0].Gain);
        Assert.AreEqual(-6, updated.Bands[1].Gain);
        Assert.AreEqual(1.23, updated.Bands[2].Gain);
        Assert.AreEqual(0.71, updated.Bands[5].Q);
        Assert.AreEqual((byte)1, updated.Bands[0].Type);

        var roundTrip = QcyEqualizerCurve.Parse(updated.ToBytes(), 10)!;
        Assert.IsTrue(roundTrip.GainsMatch(updated.Gains));
        Assert.AreEqual(0.71, roundTrip.Bands[9].Q);
    }

    [TestMethod]
    public void CommandFrameUsesOpcodeMatchingFormat()
    {
        Assert.AreEqual(QcyOpcodes.EqualizerV1, QcyEqualizerCurve.CreateFlat(Frequencies, 0, QcyEqualizerFormat.V1).ToCommandFrame()[2]);
        Assert.AreEqual(QcyOpcodes.EqualizerV2, QcyEqualizerCurve.CreateFlat(Frequencies, 0, QcyEqualizerFormat.V2).ToCommandFrame()[2]);
    }

    [TestMethod]
    public void QcyBudsCustomPresetFollowsPresetList()
    {
        var spec = QcyProductCatalog.QcyBuds.Equalizer!;
        Assert.AreEqual(6, spec.Presets.Count);
        Assert.AreEqual((byte)6, spec.CustomPresetIndex);
        Assert.AreEqual(-6, spec.MinGain);
        Assert.AreEqual(6, spec.MaxGain);
    }
}

[TestClass]
public sealed class CommandTests
{
    [TestMethod]
    [DataRow((byte)0x03, QcySide.Left, QcyGestureKind.DoubleTap, false)]
    [DataRow((byte)0x0A, QcySide.Right, QcyGestureKind.LongPress, false)]
    [DataRow((byte)0x16, QcySide.Right, QcyGestureKind.SingleTap, true)]
    public void MapsKeyIdsToGestures(byte keyId, QcySide side, QcyGestureKind kind, bool duringCall)
    {
        var gesture = QcyGesture.FromKeyId(keyId)!;
        Assert.AreEqual(side, gesture.Side);
        Assert.AreEqual(kind, gesture.Kind);
        Assert.AreEqual(duringCall, gesture.DuringCall);
    }

    [TestMethod]
    public void KeyFunctionEncodingPreservesUnknownKeys()
    {
        var current = QcyKeyFunctions.Parse([0x03, 0x01, 0x04, 0x03, 0x7F, 0x05]);
        var encoded = QcyKeyFunctions.Encode(current, new Dictionary<byte, byte> { [0x03] = (byte)QcyKeyAction.VolumeUp });
        CollectionAssert.AreEqual(new byte[] { 0x03, 0x05, 0x04, 0x03, 0x7F, 0x05 }, encoded);
    }

    [TestMethod]
    public void UpstreamNoiseControlIdIsActuallyAnswerCall() =>
        // O upstream mapeava "Noise control" para 0x08, que a tabela pública define como "Atender chamada".
        Assert.AreEqual(QcyKeyAction.AnswerCall, (QcyKeyAction)0x08);

    [TestMethod]
    public void TogglesUseQcyOnOffBytes()
    {
        CollectionAssert.AreEqual(Convert.FromHexString("FF03090101"), QcyCommands.SetGameMode(true));
        CollectionAssert.AreEqual(Convert.FromHexString("FF03100102"), QcyCommands.SetSleepMode(false));
        Assert.IsFalse(QcyCommands.ParseToggle([0x00]));
        Assert.IsFalse(QcyCommands.ParseToggle([0x02]));
        Assert.IsTrue(QcyCommands.ParseToggle([0x01]));
    }

    [TestMethod]
    public void AutoPowerOffEncodesLittleEndianMinutes()
    {
        CollectionAssert.AreEqual(Convert.FromHexString("FF061404E8FD0000"), QcyCommands.SetAutoPowerOff(65000));
        Assert.AreEqual((ushort)65000, QcyCommands.ParseAutoPowerOff(Convert.FromHexString("E8FD0000")));
        Assert.IsTrue(QcyProductCatalog.IsAutoPowerOffNever(QcyProductCatalog.QcyBuds, 65000));
        Assert.IsTrue(QcyProductCatalog.IsAutoPowerOffNever(QcyProductCatalog.QcyBuds, 0xFFFF));
        Assert.IsFalse(QcyProductCatalog.IsAutoPowerOffNever(QcyProductCatalog.QcyBuds, 30));
    }

    [TestMethod]
    public void DeviceNameIsTruncatedOnCharacterBoundary()
    {
        var bytes = QcyCommands.EncodeDeviceName("Fones do Bernardino ção ção");
        Assert.IsTrue(bytes.Length <= QcyCommands.MaxDeviceNameBytes);
        Assert.IsTrue(System.Text.Encoding.UTF8.GetString(bytes).All(c => c != '�'));
        Assert.AreEqual("QCY Buds", QcyCommands.ParseDeviceName([.. "QCY Buds"u8, 0, 0x41]));
        Assert.ThrowsExactly<ArgumentException>(() => QcyCommands.SetDeviceName("   "));
    }

    [TestMethod]
    public void SoundBalanceIsClamped() =>
        CollectionAssert.AreEqual(Convert.FromHexString("FF03160164"), QcyCommands.SetSoundBalance(150));

    [TestMethod]
    public void CatalogResolvesByVendorThenNameThenGeneric()
    {
        Assert.AreSame(QcyProductCatalog.QcyBuds, QcyProductCatalog.Resolve(6518, null));
        Assert.AreSame(QcyProductCatalog.QcyBuds, QcyProductCatalog.Resolve(null, "QCY Buds"));
        Assert.AreSame(QcyProductCatalog.Generic, QcyProductCatalog.Resolve(23877, "QCY MeloBuds N70"));
    }
}
