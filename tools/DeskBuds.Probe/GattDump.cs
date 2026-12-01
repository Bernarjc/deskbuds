using DeskBuds.Bluetooth;
using DeskBuds.Protocol;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

/// <summary>Inventário GATT somente leitura: nenhuma escrita e nenhuma inscrição.</summary>
internal static class GattDump
{
    public static async Task<int> RunAsync(bool showAddresses)
    {
        Console.WriteLine("Varrendo 10 s para achar o fone…");
        var devices = await new WindowsBluetoothTransport().ScanAsync(TimeSpan.FromSeconds(10), candidate => candidate.ControlAddress is not null);
        var target = devices.FirstOrDefault(device => device.Product != QcyProductCatalog.Generic) ?? devices.FirstOrDefault();
        if (target is null)
        {
            Console.WriteLine("Nenhum fone QCY anunciou.");
            return 2;
        }

        var addresses = new[] { ("anúncio", (ulong?)target.BluetoothAddress), ("controle", target.ControlAddress), ("outro fone", target.OtherAddress) };
        foreach (var (role, address) in addresses)
        {
            if (address is not ulong value)
            {
                continue;
            }

            var label = showAddresses ? QcyAdvertisement.FormatAddress(value) : QcyAdvertisement.RedactAddress(value);
            Console.WriteLine($"\n=== {role} {label}");
            using var device = await BluetoothLEDevice.FromBluetoothAddressAsync(value)
                ?? await BluetoothLEDevice.FromBluetoothAddressAsync(value, BluetoothAddressType.Public);
            if (device is null)
            {
                Console.WriteLine("  indisponível");
                continue;
            }

            Console.WriteLine($"  nome: {device.Name} · tipo: {device.BluetoothAddressType} · status: {device.ConnectionStatus}");
            var services = await device.GetGattServicesAsync(BluetoothCacheMode.Uncached);
            Console.WriteLine($"  serviços: {services.Status} ({services.Services.Count})");
            foreach (var service in services.Services)
            {
                using (service)
                {
                    Console.WriteLine($"  [{QcyUuids.Describe(service.Uuid)}]");
                    var characteristics = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached);
                    if (characteristics.Status != GattCommunicationStatus.Success)
                    {
                        Console.WriteLine($"    características: {characteristics.Status}");
                        continue;
                    }

                    foreach (var characteristic in characteristics.Characteristics)
                    {
                        var properties = characteristic.CharacteristicProperties;
                        var shown = string.Empty;
                        if (properties.HasFlag(GattCharacteristicProperties.Read))
                        {
                            var read = await characteristic.ReadValueAsync(BluetoothCacheMode.Uncached);
                            shown = read.Status == GattCommunicationStatus.Success
                                ? $" = {Hex(read.Value)}"
                                : $" (leitura: {read.Status})";
                        }

                        Console.WriteLine($"    {QcyUuids.Describe(characteristic.Uuid),-6} {properties}{shown}");
                    }
                }
            }
        }

        return 0;
    }

    /// <summary>Inscreve-se nas notificações de A002/0002 e só escuta. Nenhum comando é enviado.</summary>
    public static async Task<int> ListenAsync(int seconds)
    {
        Console.WriteLine("Varrendo 10 s para achar o fone…");
        var devices = await new WindowsBluetoothTransport().ScanAsync(TimeSpan.FromSeconds(10), candidate => candidate.ControlAddress is not null);
        var target = devices.FirstOrDefault(device => device.Product != QcyProductCatalog.Generic);
        if (target is null)
        {
            Console.WriteLine("QCY Buds não anunciou.");
            return 2;
        }

        using var device = await BluetoothLEDevice.FromBluetoothAddressAsync(target.BluetoothAddress);
        var services = await device.GetGattServicesForUuidAsync(QcyUuids.Short(0xA002), BluetoothCacheMode.Uncached);
        if (services.Status != GattCommunicationStatus.Success || services.Services.Count == 0)
        {
            Console.WriteLine($"A002 indisponível agora ({services.Status}). Tente de novo.");
            return 3;
        }

        using var service = services.Services[0];
        var characteristics = await service.GetCharacteristicsForUuidAsync(QcyUuids.Short(0x0002), BluetoothCacheMode.Uncached);
        var notify = characteristics.Characteristics.FirstOrDefault();
        if (notify is null)
        {
            Console.WriteLine("Característica 0002 indisponível.");
            return 3;
        }

        var count = 0;
        notify.ValueChanged += (_, args) =>
        {
            count++;
            using var reader = DataReader.FromBuffer(args.CharacteristicValue);
            var bytes = new byte[reader.UnconsumedBufferLength];
            reader.ReadBytes(bytes);
            var frames = QcyPacket.Parse(bytes);
            Console.WriteLine($"  {DateTime.Now:HH:mm:ss.fff} RX {Convert.ToHexString(bytes)} {(frames.Count > 0 ? "→ " + string.Join("; ", frames) : "(não é quadro FF)")}");
        };

        var status = await notify.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify);
        Console.WriteLine($"Inscrição em 0002: {status}. Escutando {seconds} s — mexa nos fones (tire do ouvido, toque) para provocar eventos.");
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        Console.WriteLine($"{count} notificação(ões) recebida(s).");
        return 0;
    }

    private static string Hex(IBuffer buffer)
    {
        using var reader = DataReader.FromBuffer(buffer);
        var bytes = new byte[reader.UnconsumedBufferLength];
        reader.ReadBytes(bytes);
        var ascii = bytes.Length > 0 && bytes.All(b => b is >= 0x20 and < 0x7F) ? $" \"{System.Text.Encoding.ASCII.GetString(bytes)}\"" : string.Empty;
        return Convert.ToHexString(bytes) + ascii;
    }
}
