using System.Buffers.Binary;
using DeskBuds.Core;
using DeskBuds.Device;
using DeskBuds.Protocol;
using DeskBuds.Protocol.Capture;

namespace DeskBuds.Tests;

[TestClass]
public sealed class LocTests
{
    [TestMethod]
    [DataRow(null, "pt-BR", "pt")]
    [DataRow("auto", "pt-PT", "pt")]
    [DataRow("auto", "en-US", "en")]
    [DataRow("auto", "es-ES", "en")]
    [DataRow("pt", "en-US", "pt")]
    [DataRow("en", "pt-BR", "en")]
    [DataRow("xx", "pt-BR", "pt")]
    public void FollowsWindowsUnlessChosen(string? setting, string windows, string expected) =>
        Assert.AreEqual(expected, Loc.Resolve(setting, new System.Globalization.CultureInfo(windows)));

    [TestMethod]
    public void UnknownLanguageSettingFallsBackToAutomatic()
    {
        var path = Path.Combine(Path.GetTempPath(), $"deskbuds-{Guid.NewGuid():N}", "settings.json");
        using (var store = new SettingsStore(path, TimeSpan.FromMilliseconds(10)))
        {
            store.WriteNow(new AppSettings { Language = "klingon" });
        }

        Assert.AreEqual(Loc.Automatic, new SettingsStore(path).Load().Language);
    }
}

[TestClass]
public sealed class RatingPromptTests
{
    [TestMethod]
    public void CountsEachDayOnceAndAsksAfterFiveDays()
    {
        var settings = new AppSettings();
        var day = new DateOnly(2026, 12, 4);
        for (var i = 0; i < RatingPromptPolicy.DaysBeforePrompt - 1; i++)
        {
            Assert.IsTrue(RatingPromptPolicy.RecordConnectedDay(settings, day.AddDays(i)));
            Assert.IsFalse(RatingPromptPolicy.RecordConnectedDay(settings, day.AddDays(i)));
        }

        Assert.IsFalse(RatingPromptPolicy.IsDue(settings));
        RatingPromptPolicy.RecordConnectedDay(settings, day.AddDays(10));
        Assert.IsTrue(RatingPromptPolicy.IsDue(settings));

        settings.RatingPromptDone = true;
        Assert.IsFalse(RatingPromptPolicy.IsDue(settings));
        Assert.IsFalse(RatingPromptPolicy.RecordConnectedDay(settings, day.AddDays(11)));
    }
}

[TestClass]
public sealed class SettingsTests
{
    [TestMethod]
    public void RoundTripsAndNormalizes()
    {
        var path = Path.Combine(Path.GetTempPath(), $"deskbuds-{Guid.NewGuid():N}", "settings.json");
        using (var store = new SettingsStore(path, TimeSpan.FromMilliseconds(10)))
        {
            store.WriteNow(new AppSettings
            {
                Device = new RememberedDevice("QCY Buds", 1, 0x1A2B3C4D5E6F, null, 6518),
                EqualizerPreset = 3,
                CustomEqualizer = [9, 0, 0, 0, 0, 0, 0, 0, 0, -9],
                KeyFunctions = new() { [0x03] = 0x05 },
                GameProcesses = ["cs2.exe", " CS2.exe ", ""],
                LowBatteryThreshold = 99,
            });
        }

        var loaded = new SettingsStore(path).Load();
        Assert.AreEqual((ushort)6518, loaded.Device!.VendorId);
        Assert.AreEqual((byte)3, loaded.EqualizerPreset);
        Assert.AreEqual(6, loaded.CustomEqualizer[0]);
        Assert.AreEqual(-6, loaded.CustomEqualizer[9]);
        Assert.AreEqual((byte)0x05, loaded.KeyFunctions[0x03]);
        Assert.AreEqual(1, loaded.GameProcesses.Count);
        Assert.AreEqual(50, loaded.LowBatteryThreshold);
    }

    [TestMethod]
    public void CorruptFileFallsBackToDefaultsAndKeepsBackup()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"deskbuds-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "settings.json");
        File.WriteAllText(path, "{ isto não é json");

        var loaded = new SettingsStore(path).Load();

        Assert.IsTrue(loaded.AutoReconnect);
        Assert.IsTrue(Directory.GetFiles(directory, "settings.json.corrompido-*").Length == 1);
    }

    [TestMethod]
    public void DebouncedSavesCollapseIntoOneWrite()
    {
        var path = Path.Combine(Path.GetTempPath(), $"deskbuds-{Guid.NewGuid():N}", "settings.json");
        using var store = new SettingsStore(path, TimeSpan.FromSeconds(30));
        for (var index = 0; index < 50; index++)
        {
            store.Save(new AppSettings { LowBatteryThreshold = index });
        }

        Assert.IsFalse(File.Exists(path), "Nada deve ser gravado antes do atraso.");
        store.Flush();
        Assert.AreEqual(49, new SettingsStore(path).Load().LowBatteryThreshold);
    }
}

[TestClass]
public sealed class AutomationTests
{
    [TestMethod]
    public void BatteryAlertFiresOncePerDischargeCycle()
    {
        var monitor = new BatteryAlertMonitor { Threshold = 20 };

        Assert.AreEqual(0, monitor.Evaluate(new QcyBattery(50, 50, null)).Count);
        Assert.AreEqual(1, monitor.Evaluate(new QcyBattery(20, 50, null)).Count);
        Assert.AreEqual(0, monitor.Evaluate(new QcyBattery(19, 50, null)).Count);
        Assert.AreEqual(0, monitor.Evaluate(new QcyBattery(22, 50, null)).Count, "Oscilação dentro da histerese.");
        Assert.AreEqual(0, monitor.Evaluate(new QcyBattery(30, 50, null, LeftCharging: true)).Count);
        Assert.AreEqual(2, monitor.Evaluate(new QcyBattery(18, 15, null)).Count, "Novo ciclo após carregar + fone direito.");
    }

    [TestMethod]
    public void AutoGameModeRestoresPreviousState()
    {
        var rule = new AutoGameModeRule { Processes = ["cs2.exe", "valorant"] };

        Assert.IsNull(rule.Evaluate("explorer", false));
        Assert.AreEqual(true, rule.Evaluate("cs2", false));
        Assert.IsNull(rule.Evaluate("cs2", true));
        Assert.AreEqual(false, rule.Evaluate("explorer", true));
    }

    [TestMethod]
    public void AutoGameModeDoesNotFightManualChanges()
    {
        var rule = new AutoGameModeRule { Processes = ["VALORANT.exe"] };

        Assert.IsNull(rule.Evaluate("valorant", true), "Já estava ligado.");
        Assert.IsNull(rule.Evaluate("explorer", true), "Estava ligado antes: não desliga.");

        Assert.AreEqual(true, rule.Evaluate("valorant", false));
        Assert.IsNull(rule.Evaluate("explorer", false), "Usuário desligou manualmente durante o jogo.");
    }

    [TestMethod]
    public void LabelsCoverAutoPowerOff()
    {
        Assert.AreEqual("Nunca", Labels.AutoPowerOff(65000, QcyProductCatalog.QcyBuds));
        Assert.AreEqual("1 hora", Labels.AutoPowerOff(60, QcyProductCatalog.QcyBuds));
        Assert.AreEqual("30 minutos", Labels.AutoPowerOff(30, QcyProductCatalog.QcyBuds));
    }

    [TestMethod]
    public void SuggestedCurvesFitQcyBudsRange() =>
        Assert.IsTrue(SuggestedCurves.All.All(curve => curve.Gains.Length == 10 && curve.Gains.All(gain => gain is >= -6 and <= 6)));
}

[TestClass]
public sealed class BtSnoopTests
{
    [TestMethod]
    public void DecodesCharacteristicDiscoveryWritesAndNotifications()
    {
        var file = new BtSnoopBuilder();
        // Resposta "Read By Type" com a declaração da característica 1001 (handle de valor 0x0012).
        file.Att(received: true, [0x09, 0x07, 0x11, 0x00, 0x0C, 0x12, 0x00, 0x01, 0x10]);
        file.Att(received: true, [0x09, 0x07, 0x14, 0x00, 0x12, 0x15, 0x00, 0x02, 0x10]);
        // Escrita sem resposta do app oficial: consulta do modo jogo.
        file.Att(received: false, [0x52, 0x12, 0x00, .. QcyCommands.Request(0x09)]);
        // Notificação do fone, fragmentada em dois pacotes ACL.
        file.AttFragmented(received: true, [0x1B, 0x15, 0x00, .. QcyPacket.Pack(0x09, [0x02])], firstChunk: 5);
        // Escrita longa (Prepare + Execute) em 000B sem descoberta: UUID desconhecido.
        file.Att(received: false, [0x16, 0x30, 0x00, 0x00, 0x00, 0x06, 0x00]);
        file.Att(received: false, [0x16, 0x30, 0x00, 0x02, 0x00, 0x00, 0x00]);
        file.Att(received: false, [0x18, 0x01]);

        var events = BtSnoopReader.Read(file.ToArray());

        Assert.AreEqual(3, events.Count);
        Assert.AreEqual(AttEventKind.WriteCommand, events[0].Kind);
        Assert.AreEqual(QcyUuids.Command, events[0].CharacteristicUuid);
        Assert.AreEqual(0xFE, events[0].QcyCommands[0].Opcode);
        Assert.AreEqual(AttDirection.DeviceToHost, events[1].Direction);
        Assert.AreEqual(QcyUuids.Notification, events[1].CharacteristicUuid);
        CollectionAssert.AreEqual(new byte[] { 0x02 }, events[1].QcyCommands[0].Parameters);
        Assert.AreEqual(AttEventKind.LongWrite, events[2].Kind);
        CollectionAssert.AreEqual(new byte[] { 0x06, 0x00, 0x00, 0x00 }, events[2].Value);
        Assert.IsNull(events[2].CharacteristicUuid);
    }

    [TestMethod]
    public void RejectsNonBtSnoopFiles() =>
        Assert.ThrowsExactly<InvalidDataException>(() => BtSnoopReader.Read("not a capture"u8));

    private sealed class BtSnoopBuilder
    {
        private readonly List<byte> _bytes = [.. "btsnoop\0"u8, 0, 0, 0, 1, 0, 0, 0x03, 0xEA];

        public void Att(bool received, byte[] attPdu)
        {
            var l2cap = new byte[4 + attPdu.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(l2cap, (ushort)attPdu.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(l2cap.AsSpan(2), 0x0004);
            attPdu.CopyTo(l2cap, 4);
            Acl(received, 0x2, l2cap);
        }

        public void AttFragmented(bool received, byte[] attPdu, int firstChunk)
        {
            var l2cap = new byte[4 + attPdu.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(l2cap, (ushort)attPdu.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(l2cap.AsSpan(2), 0x0004);
            attPdu.CopyTo(l2cap, 4);
            Acl(received, 0x2, l2cap[..firstChunk]);
            Acl(received, 0x1, l2cap[firstChunk..]);
        }

        public byte[] ToArray() => [.. _bytes];

        private void Acl(bool received, int boundary, byte[] payload)
        {
            var packet = new byte[1 + 4 + payload.Length];
            packet[0] = 0x02;
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(1), (ushort)(0x0040 | (boundary << 12)));
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(3), (ushort)payload.Length);
            payload.CopyTo(packet, 5);

            var header = new byte[24];
            BinaryPrimitives.WriteUInt32BigEndian(header, (uint)packet.Length);
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)packet.Length);
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8), received ? 1u : 0u);
            BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(16), 0x00E03AB44A676000 + 1_700_000_000_000_000);
            _bytes.AddRange(header);
            _bytes.AddRange(packet);
        }
    }
}
