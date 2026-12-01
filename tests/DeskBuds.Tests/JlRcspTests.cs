using DeskBuds.Device;
using DeskBuds.Protocol;
using DeskBuds.Protocol.Jieli;

namespace DeskBuds.Tests;

/// <summary>Bytes reais da captura do app oficial com o QCY Buds (endereços MAC removidos).</summary>
[TestClass]
public sealed class JlRcspCaptureTests
{
    private static byte[] Hex(string value) => Convert.FromHexString(value);

    [TestMethod]
    public void EncodersReproduceOfficialAppFrames()
    {
        CollectionAssert.AreEqual(Hex("FEDCBAC0C100050200000D21EF"),
            JlRcsp.PackCommand(JlRcsp.OpGetSettings, 0x02, QcyBudsRcsp.GetSettingsPayload(QcyBudsRcsp.PollSettings)));
        CollectionAssert.AreEqual(Hex("FEDCBAC008000F0EFF0C04047F7F7F7F7F7F7F7F7F7FEF"),
            JlRcsp.PackCommand(JlRcsp.OpSetSysInfo, 0x0E, QcyBudsRcsp.SetEqualizerModePayload(4)));
        CollectionAssert.AreEqual(Hex("FEDCBAC0C0000416020502EF"),
            JlRcsp.PackCommand(JlRcsp.OpSetSettings, 0x16, QcyBudsRcsp.SetGameModePayload(true)));
        CollectionAssert.AreEqual(Hex("FEDCBAC0C00006260402010102EF"),
            JlRcsp.PackCommand(JlRcsp.OpSetSettings, 0x26, QcyBudsRcsp.SetGesturePayload(1, 1, 2)));
        CollectionAssert.AreEqual(Hex("FEDCBAC0FF000405FE0114EF"),
            JlRcsp.PackCommand(JlRcsp.OpQcyPassthrough, 0x05, QcyBudsRcsp.PassthroughPayload(QcyOpcodes.RequestData, [QcyOpcodes.AutoPowerOff])));
        CollectionAssert.AreEqual(Hex("FEDCBAC007000603FF00000010EF"),
            JlRcsp.PackCommand(JlRcsp.OpGetSysInfo, 0x03, QcyBudsRcsp.GetEqualizerPayload()));
    }

    [TestMethod]
    public void ParsesPollResponse()
    {
        var frame = JlRcsp.Parse(Hex("FEDCBA00C1001000020400646400020501020A02020800EF"))!;
        Assert.IsTrue(frame.IsResponse);
        Assert.AreEqual(0x02, frame.Sequence);
        var items = JlRcsp.ParseLtv(frame.Payload);
        Assert.AreEqual(4, items.Count);
        var battery = QcyBattery.Parse(items[0].Value);
        Assert.AreEqual((byte)100, battery.Left);
        Assert.AreEqual((byte)100, battery.Right);
        Assert.IsNull(battery.Case);
        Assert.AreEqual(false, QcyBudsRcsp.ParseGameMode(items[1].Value));
    }

    [TestMethod]
    public void ParsesFullSettingsNameAndGestures()
    {
        var frame = JlRcsp.Parse(Hex(FullSettings))!;
        var items = JlRcsp.ParseLtv(frame.Payload).ToDictionary(item => item.Type, item => item.Value);
        Assert.AreEqual("QCY Buds", System.Text.Encoding.UTF8.GetString(items[QcyBudsRcsp.SettingName]));
        var keys = QcyBudsRcsp.ParseKeys(items[QcyBudsRcsp.SettingKeys]);
        Assert.AreEqual(6, keys.Count, "Só clique único, duplo e triplo, como no app oficial.");
        Assert.AreEqual((byte)QcyKeyAction.PlayPause, keys[0x03]);
        Assert.AreEqual((byte)QcyKeyAction.VoiceAssistant, keys[0x05]);
        Assert.AreEqual((byte)QcyKeyAction.GameMode, keys[0x06]);
        Assert.IsFalse(keys.ContainsKey(0x07) || keys.ContainsKey(0x09), "Gestos 4 e 5 não são editáveis no app oficial.");
    }

    [TestMethod]
    public void ParsesEqualizerNotificationAndPassthrough()
    {
        var notify = JlRcsp.Parse(Hex("FEDCBA8009000F01FF0C0404FD00F6FE020406F70100EF"))!;
        Assert.IsFalse(notify.IsResponse);
        Assert.AreEqual((byte)4, QcyBudsRcsp.ParseEqualizer(notify.Payload)!.Value.Mode);

        var passthrough = JlRcsp.Parse(Hex("FEDCBA00FF000800051404FFFF0000EF"))!;
        CollectionAssert.AreEqual(Hex("1404FFFF0000"), passthrough.Payload);
    }

    [TestMethod]
    public void AssemblerJoinsFragmentedResponse()
    {
        var assembler = new JlRcspAssembler();
        Assert.AreEqual(0, assembler.Append(Hex("FEDCBA00C1001000030400646400020501020A02")).Count);
        var frames = assembler.Append(Hex("020800EFFEDCBA00C00003000100EF"));
        Assert.AreEqual(2, frames.Count);
        Assert.AreEqual(JlRcsp.OpGetSettings, JlRcsp.Parse(frames[0])!.Opcode);
        Assert.AreEqual(JlRcsp.OpSetSettings, JlRcsp.Parse(frames[1])!.Opcode);
    }

    [TestMethod]
    public void KeyIdMappingRoundTrips()
    {
        Assert.AreEqual((byte)0x01, QcyBudsRcsp.ToKeyId(1, 1));
        Assert.AreEqual((byte)0x0A, QcyBudsRcsp.ToKeyId(2, 5));
        Assert.IsNull(QcyBudsRcsp.ToKeyId(1, 0x81));
        Assert.AreEqual(((byte)2, (byte)3), QcyBudsRcsp.FromKeyId(0x06));
    }

    internal const string FullSettings =
        "FEDCBA00C100610004040064640009015143592042756473020501020C32020A023D0201010002010001020102020101030402030701040002040001050202050301818002818001828002828001838002838001848002848001858002858002080005094A4C3030EF";
}

[TestClass]
public sealed class JlRcspClientTests
{
    private static Task<JlRcspDeviceClient> Connect(FakeJlBuds fake) =>
        JlRcspDeviceClient.CreateAsync(fake, QcyProductCatalog.QcyBuds, timeout: TimeSpan.FromMilliseconds(200));

    [TestMethod]
    public async Task RefreshReadsEverythingTheOfficialAppReads()
    {
        var fake = new FakeJlBuds();
        await using var client = await Connect(fake);
        var state = client.State;

        Assert.AreEqual("QCY Buds", state.ReportedName);
        Assert.AreEqual((byte)100, state.Battery.Left);
        Assert.AreEqual(false, state.GameMode);
        Assert.AreEqual((byte)0, state.EqualizerPreset, "Modo 1 do RCSP = preset 0 (Padrão).");
        Assert.IsTrue(state.IsAutoPowerOffNever);
        Assert.AreEqual((byte)8, state.ToneVolume);
        Assert.AreEqual(6, state.KeyFunctions.Count);
        Assert.AreEqual(FeatureStatus.Confirmed, state.Status(QcyFeature.GameMode));
        Assert.AreEqual(FeatureStatus.Confirmed, state.Status(QcyFeature.KeyFunctions));
        Assert.IsTrue(state.CanSelectEqualizerPreset);
        Assert.IsFalse(state.CanWriteCustomEqualizer);
        Assert.AreEqual(FeatureStatus.Unavailable, state.Status(QcyFeature.SleepMode), "Sem captura, sem comando.");
        Assert.AreEqual(FeatureStatus.Unavailable, state.Status(QcyFeature.ResetDefaults));
    }

    [TestMethod]
    public async Task GameModeIsWrittenAndConfirmed()
    {
        var fake = new FakeJlBuds();
        await using var client = await Connect(fake);

        Assert.AreEqual(WriteOutcome.Confirmed, await client.SetGameModeAsync(true));
        Assert.AreEqual(true, client.State.GameMode);
        Assert.IsTrue(fake.Sent.Any(frame => frame.Opcode == JlRcsp.OpSetSettings && frame.Payload.SequenceEqual(new byte[] { 0x02, 0x05, 0x02 })));
    }

    [TestMethod]
    public async Task GameModeIsConfirmedWhenDeviceAppliesLate()
    {
        // Regressão vista em hardware: a releitura imediata devolvia o valor antigo.
        var fake = new FakeJlBuds { ApplyAfterReads = 3 };
        await using var client = await Connect(fake);

        Assert.AreEqual(WriteOutcome.Confirmed, await client.SetGameModeAsync(true));
        Assert.AreEqual(true, client.State.GameMode);
    }

    [TestMethod]
    public async Task PresetUsesOneBasedModeAndIsConfirmed()
    {
        var fake = new FakeJlBuds();
        await using var client = await Connect(fake);

        Assert.AreEqual(WriteOutcome.Confirmed, await client.SetEqualizerPresetAsync(3)); // Rock
        Assert.AreEqual((byte)4, fake.EqualizerMode);
        Assert.AreEqual((byte)3, client.State.EqualizerPreset);
    }

    [TestMethod]
    public async Task RejectedGameModeIsReported()
    {
        var fake = new FakeJlBuds { IgnoreSettingWrites = true };
        await using var client = await Connect(fake);

        await Assert.ThrowsExactlyAsync<DeviceRejectedException>(() => client.SetGameModeAsync(true));
    }

    [TestMethod]
    public async Task GestureChangeKeepsOtherGestures()
    {
        var fake = new FakeJlBuds();
        await using var client = await Connect(fake);

        Assert.AreEqual(WriteOutcome.Confirmed, await client.SetKeyFunctionsAsync(new Dictionary<byte, byte> { [0x01] = 0x02 }));
        Assert.AreEqual((byte)0x02, client.State.KeyFunctions[0x01]);
        Assert.AreEqual((byte)QcyKeyAction.GameMode, client.State.KeyFunctions[0x06]);
        await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => client.SetKeyFunctionsAsync(new Dictionary<byte, byte> { [0x09] = 0x01 }),
            "Gesto que o app oficial não expõe não pode ser gravado.");
    }

    [TestMethod]
    public async Task UncapturedFeaturesNeverSendBytes()
    {
        var fake = new FakeJlBuds();
        await using var client = await Connect(fake);
        var before = fake.Sent.Count;

        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => client.SetSleepModeAsync(true));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => client.ResetDefaultsAsync());
        Assert.AreEqual(before, fake.Sent.Count);
    }

    [TestMethod]
    public async Task QueryGoesThroughPassthrough()
    {
        var fake = new FakeJlBuds();
        await using var client = await Connect(fake);

        CollectionAssert.AreEqual(Convert.FromHexString("FFFF0000"), await client.QueryAsync(QcyOpcodes.AutoPowerOff));
        Assert.IsNull(await client.QueryAsync(QcyOpcodes.SleepMode), "O firmware devolve resposta vazia para 0x10.");
    }
}

/// <summary>QCY Buds simulado no serviço A002, respondendo como na captura.</summary>
internal sealed class FakeJlBuds : IBluetoothDeviceConnection
{
    private byte[] _keys = Convert.FromHexString("01010002010001020102020101030402030701040002040001050202050301818002818001828002828001838002838001848002848001858002858002");
    private byte _gameMode = 0x01;

    public byte EqualizerMode { get; private set; } = 1;
    public bool IgnoreSettingWrites { get; init; }

    /// <summary>Como o hardware real: o modo jogo só muda depois de algumas leituras.</summary>
    public int ApplyAfterReads { get; init; }

    private byte? _pendingGameMode;
    private int _readsUntilApply;
    public List<JlRcspFrame> Sent { get; } = [];

    public string Name => "QCY Buds-APP";
    public ulong BluetoothAddress => 1;
    public Guid ServiceUuid => QcyUuids.AppService;
    public bool IsConnected => true;
    public int MaxWriteWithoutResponse => 244;

    public IReadOnlyCollection<GattCharacteristicInfo> Characteristics { get; } =
    [
        new(QcyUuids.AppCommand, false, true, false),
        new(QcyUuids.AppNotification, false, false, true),
    ];

    public event EventHandler? Disconnected;
    public event EventHandler<GattValueChangedEventArgs>? ValueChanged;

    public Task<byte[]> ReadAsync(Guid characteristicUuid, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task SubscribeAsync(Guid characteristicUuid, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public Task WriteAsync(Guid characteristicUuid, ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default)
    {
        var frame = JlRcsp.Parse(value.Span) ?? throw new InvalidOperationException("Quadro inválido.");
        Sent.Add(frame);
        var payload = frame.Payload;
        switch (frame.Opcode)
        {
            case JlRcsp.OpGetSettings:
                var mask = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(payload);
                if (_pendingGameMode is byte pending && --_readsUntilApply <= 0)
                {
                    _gameMode = pending;
                    _pendingGameMode = null;
                }

                var items = new List<byte>();
                if ((mask & 1u << 0) != 0) items.AddRange(JlRcsp.Ltv(0x00, [100, 100, 0]));
                if ((mask & 1u << 1) != 0) items.AddRange(JlRcsp.Ltv(0x01, "QCY Buds"u8));
                if ((mask & 1u << 2) != 0) items.AddRange(JlRcsp.Ltv(0x02, _keys));
                if ((mask & 1u << 5) != 0) items.AddRange(JlRcsp.Ltv(0x05, [_gameMode]));
                Respond(frame, [.. items]);
                break;
            case JlRcsp.OpSetSettings:
                var ltv = JlRcsp.ParseLtv(payload)[0];
                if (!IgnoreSettingWrites)
                {
                    if (ltv.Type == 0x05 && ApplyAfterReads > 0)
                    {
                        _pendingGameMode = ltv.Value[0];
                        _readsUntilApply = ApplyAfterReads;
                    }
                    else if (ltv.Type == 0x05)
                    {
                        _gameMode = ltv.Value[0];
                    }
                    if (ltv.Type == 0x02)
                    {
                        for (var offset = 0; offset + 3 <= _keys.Length; offset += 3)
                        {
                            if (_keys[offset] == ltv.Value[0] && _keys[offset + 1] == ltv.Value[1]) _keys[offset + 2] = ltv.Value[2];
                        }
                    }
                }

                Respond(frame, [0x00]);
                break;
            case JlRcsp.OpGetSysInfo:
                Respond(frame, [0xFF, .. JlRcsp.Ltv(0x04, [EqualizerMode, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0])]);
                break;
            case JlRcsp.OpSetSysInfo:
                EqualizerMode = payload[3];
                Respond(frame, []);
                break;
            case JlRcsp.OpQcyPassthrough when payload[0] == QcyOpcodes.RequestData:
                Respond(frame, payload[2] switch
                {
                    QcyOpcodes.AutoPowerOff => Convert.FromHexString("1404FFFF0000"),
                    QcyOpcodes.ToneVolume => Convert.FromHexString("1D020810"),
                    _ => [],
                });
                break;
        }

        return Task.CompletedTask;
    }

    private void Respond(JlRcspFrame command, byte[] payload)
    {
        var body = new byte[payload.Length + 2];
        body[0] = 0x00;
        body[1] = command.Sequence;
        payload.CopyTo(body, 2);
        var frame = new byte[8 + body.Length];
        JlRcsp.Header.CopyTo(frame, 0);
        frame[4] = command.Opcode;
        frame[5] = (byte)(body.Length >> 8);
        frame[6] = (byte)body.Length;
        body.CopyTo(frame, 7);
        frame[^1] = JlRcsp.Trailer;
        for (var offset = 0; offset < frame.Length; offset += 20)
        {
            ValueChanged?.Invoke(this, new GattValueChangedEventArgs(QcyUuids.AppNotification, frame[offset..Math.Min(frame.Length, offset + 20)]));
        }
    }
}
