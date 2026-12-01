using System.Text;
using DeskBuds.Bluetooth;
using DeskBuds.Core;
using DeskBuds.Device;
using DeskBuds.Protocol;
using DeskBuds.Protocol.Capture;

Console.OutputEncoding = Encoding.UTF8;
var arguments = args.ToList();
var showAddresses = arguments.Remove("--mostrar-enderecos");
var verbose = arguments.Remove("--verbose");
var experimental = arguments.Remove("--experimental");
var command = arguments.FirstOrDefault()?.ToLowerInvariant() ?? "ajuda";

try
{
    return command switch
    {
        "scan" or "varrer" => await ScanAsync(arguments.Skip(1).FirstOrDefault()),
        "info" or "ler" => await InfoAsync(),
        "query" or "consultar" => await QueryAsync(arguments.Skip(1).ToArray()),
        "btsnoop" => DecodeCapture(arguments.Skip(1).ToArray()),
        "gatt" => await GattDump.RunAsync(showAddresses),
        "escutar" or "listen" => await GattDump.ListenAsync(int.TryParse(arguments.Skip(1).FirstOrDefault(), out var s) ? s : 20),
        _ => Help(),
    };
}
catch (Exception exception)
{
    Console.Error.WriteLine($"Erro: {exception.Message}");
    return 1;
}

int Help()
{
    Console.WriteLine("""
        deskbuds-probe — diagnóstico somente leitura para o QCY Buds

          scan [segundos]          lista fones QCY anunciando por BLE (padrão 10 s)
          info                     conecta, lê tudo o que o fone expõe e mostra as capacidades
          query <op> [<op>...]     envia consultas 0xFE seguras (ex.: query 09 10 14)
          gatt                     lista serviços/características de cada endereço anunciado (só leitura)
          btsnoop <arquivo> [--todos]
                                   decodifica um log HCI do Android e mostra o tráfego QCY

        Opções: --mostrar-enderecos (exibe MACs completos)  --verbose (TX/RX do protocolo)
                --experimental (consultas automáticas no layout A002 ainda não verificado)
        Nenhum comando aqui altera configurações do fone.
        """);
    return 0;
}

async Task<int> ScanAsync(string? secondsText)
{
    var seconds = int.TryParse(secondsText, out var parsed) ? Math.Clamp(parsed, 2, 60) : 10;
    Console.WriteLine($"Varrendo anúncios QCY por {seconds} s… abra o estojo ou tire um fone dele.");
    var transport = new WindowsBluetoothTransport();
    var devices = await transport.ScanAsync(TimeSpan.FromSeconds(seconds));
    if (devices.Count == 0)
    {
        Console.WriteLine("Nenhum anúncio com o ID de empresa QCY (0x521C) foi recebido.");
        return 2;
    }

    foreach (var device in devices)
    {
        Console.WriteLine($"""

            {device.Name}  ({device.Product.Name})
              vendor ID     {device.VendorId}
              sinal         {device.SignalStrength} dBm
              bateria       E {Fmt(device.Battery.Left, device.Battery.LeftCharging)} · D {Fmt(device.Battery.Right, device.Battery.RightCharging)} · estojo {Fmt(device.Battery.Case, device.Battery.CaseCharging)}
              anúncio       {Addr(device.BluetoothAddress)}
              controle      {(device.ControlAddress is ulong control ? Addr(control) : "—")}
              outro fone    {(device.OtherAddress is ulong other ? Addr(other) : "—")}
            """);
    }

    return 0;
}

async Task<int> InfoAsync()
{
    await using var manager = new QcyConnectionManager(new WindowsBluetoothTransport()) { AllowUnverifiedLayout = experimental };
    manager.StatusChanged += (_, message) => Console.WriteLine($"· {message}");
    if (verbose)
    {
        manager.ProtocolTrace += (_, entry) => Console.WriteLine($"  {entry}");
    }

    var client = await manager.ConnectAutomaticallyAsync();
    var state = client.State;
    Console.WriteLine($"""

        Produto        {state.Product.Name}
        Nome BLE       {state.ConnectionName}
        Nome relatado  {state.ReportedName ?? "—"}
        Firmware       {state.FirmwareVersion ?? "—"}
        Bateria        E {Fmt(state.Battery.Left, state.Battery.LeftCharging)} · D {Fmt(state.Battery.Right, state.Battery.RightCharging)} · estojo {Fmt(state.Battery.Case, state.Battery.CaseCharging)}
        Serviço        {state.Layout.Name}
        Comandos       {(state.HasCommandChannel ? "ativos" : state.CommandChannelPresent ? "presentes, consultas automáticas desligadas (use --experimental)" : "ausentes")}
        EQ             preset {state.EqualizerPreset?.ToString() ?? "—"} · gravação {state.EqualizerWritePath} · formato {state.EqualizerCurve?.Format.ToString() ?? "—"}
        Modo jogo      {Bool(state.GameMode)}
        Modo sono      {Bool(state.SleepMode)}
        Auto-desligar  {Labels.AutoPowerOff(state.AutoPowerOffMinutes, state.Product)}
        Balanço        {state.SoundBalance?.ToString() ?? "—"}
        """);

    if (state.EqualizerCurve is { } curve)
    {
        Console.WriteLine("Curva:          " + string.Join("  ", curve.Bands.Select(band => $"{band.Frequency}Hz {band.Gain:+0.0;-0.0;0} (Q {band.Q:0.00})")));
    }

    Console.WriteLine("\nGestos:");
    foreach (var pair in state.KeyFunctions)
    {
        var gesture = QcyGesture.FromKeyId(pair.Key);
        var label = gesture is null ? $"tecla 0x{pair.Key:X2}" : $"{Labels.Side(gesture.Side)} · {Labels.Gesture(gesture)}{(gesture.DuringCall ? " (em chamada)" : string.Empty)}";
        Console.WriteLine($"  {label,-45} {Labels.Action(pair.Value)}");
    }

    Console.WriteLine($"\nCaracterísticas do serviço {state.Layout.Name}:");
    foreach (var info in client.Characteristics)
    {
        Console.WriteLine($"  {QcyUuids.Describe(info.Uuid),-6} {(info.CanRead ? "leitura " : string.Empty)}{(info.CanWrite ? "escrita " : string.Empty)}{(info.CanNotify ? "notificação" : string.Empty)}");
    }

    Console.WriteLine("\nRecursos nesta conexão:");
    foreach (var feature in Enum.GetValues<QcyFeature>().Where(feature => feature != QcyFeature.None))
    {
        Console.WriteLine($"  {feature,-15} {state.Status(feature)}");
    }

    Console.WriteLine($"\nOpcodes que responderam: {string.Join(" ", state.RespondedOpcodes.Order().Select(op => $"0x{op:X2}"))}");
    return 0;
}

async Task<int> QueryAsync(string[] opcodes)
{
    var parsed = opcodes.Select(text => Convert.ToByte(text.Replace("0x", string.Empty), 16)).ToArray();
    var unsafeOps = parsed.Where(op => !QcyOpcodes.SafeQueries.Contains(op)).ToArray();
    if (parsed.Length == 0 || unsafeOps.Length > 0)
    {
        Console.Error.WriteLine($"Informe opcodes da lista segura: {string.Join(" ", QcyOpcodes.SafeQueries.Order().Select(op => op.ToString("X2")))}");
        return 1;
    }

    await using var manager = new QcyConnectionManager(new WindowsBluetoothTransport()) { AllowUnverifiedLayout = experimental };
    manager.ProtocolTrace += (_, entry) => { if (verbose) Console.WriteLine($"  {entry}"); };
    var client = await manager.ConnectAutomaticallyAsync();
    foreach (var opcode in parsed)
    {
        var response = await client.QueryAsync(opcode);
        Console.WriteLine($"0x{opcode:X2} {QcyOpcodes.Name(opcode),-26} {(response is null ? "sem resposta" : Convert.ToHexString(response))}");
    }

    return 0;
}

int DecodeCapture(string[] options)
{
    var path = options.FirstOrDefault(option => !option.StartsWith("--", StringComparison.Ordinal))
        ?? throw new ArgumentException("Informe o caminho do arquivo btsnoop_hci.log.");
    var all = options.Contains("--todos");
    var events = BtSnoopReader.Read(path);
    var qcyHandles = events
        .Where(item => item.CharacteristicUuid is Guid uuid && IsQcy(uuid) || item.QcyCommands.Count > 0)
        .Select(item => (item.ConnectionHandle, item.AttributeHandle))
        .ToHashSet();

    var shown = 0;
    foreach (var item in events)
    {
        var relevant = all || qcyHandles.Contains((item.ConnectionHandle, item.AttributeHandle));
        if (!relevant)
        {
            continue;
        }

        shown++;
        var arrow = item.Direction == AttDirection.HostToDevice ? "app → fone" : "fone → app";
        var channel = item.CharacteristicUuid is Guid id ? QcyUuids.Describe(id) : $"h0x{item.AttributeHandle:X4}";
        var decoded = item.QcyCommands.Count > 0
            ? string.Join("; ", item.QcyCommands.Select(cmd => cmd.Opcode == QcyOpcodes.RequestData && cmd.Parameters.Length == 1
                ? $"consulta {QcyOpcodes.Name(cmd.Parameters[0])}"
                : cmd.ToString()))
            : string.Empty;
        Console.WriteLine($"{item.Timestamp:HH:mm:ss.fff}  {arrow}  {item.Kind,-13} {channel,-7} {Convert.ToHexString(item.Value),-40} {decoded}");
    }

    Console.WriteLine($"\n{shown} de {events.Count} eventos ATT exibidos. Use --todos para ver o restante.");
    Console.WriteLine("Dica: faça uma ação por vez no app oficial e anote o horário para achar o quadro correspondente.");
    return 0;
}

static bool IsQcy(Guid uuid) =>
    uuid == QcyUuids.Command || uuid == QcyUuids.Notification || uuid == QcyUuids.Equalizer ||
    uuid == QcyUuids.KeyFunctions || uuid == QcyUuids.Battery || uuid == QcyUuids.ResetV1 ||
    uuid == QcyUuids.FirmwareVersion;

string Addr(ulong address) => showAddresses ? QcyAdvertisement.FormatAddress(address) : QcyAdvertisement.RedactAddress(address);

static string Fmt(byte? level, bool charging) => level is null ? "—" : $"{level}%{(charging ? "⚡" : string.Empty)}";

static string Bool(bool? value) => value switch { true => "ligado", false => "desligado", null => "—" };
