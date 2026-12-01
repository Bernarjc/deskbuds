using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace DeskBuds.App.Services;

/// <summary>
/// "Localizar fone" do jeito que o app oficial faz no QCY Buds: sem comando Bluetooth, apenas um
/// bipe agudo tocado só no canal do fone procurado, pela saída de áudio padrão do Windows.
/// </summary>
public sealed class FindEarphoneService : IDisposable
{
    private const int SampleRate = 44100;
    private readonly MediaPlayer _player = new() { Volume = 1.0 };

    public void Play(bool left, bool right, double seconds = 6)
    {
        Stop();
        var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.ByteOrder = ByteOrder.LittleEndian;
            writer.WriteBytes(BuildWave(left, right, seconds));
            writer.StoreAsync().AsTask().GetAwaiter().GetResult();
            writer.DetachStream();
        }

        stream.Seek(0);
        _player.Source = MediaSource.CreateFromStream(stream, "audio/wav");
        _player.Play();
    }

    public void Stop()
    {
        _player.Pause();
        _player.Source = null;
    }

    public void Dispose() => _player.Dispose();

    internal static byte[] BuildWave(bool left, bool right, double seconds)
    {
        var frames = (int)(SampleRate * seconds);
        var data = new byte[frames * 4];
        for (var index = 0; index < frames; index++)
        {
            var time = (double)index / SampleRate;
            var cycle = time % 0.6;
            // Bipes de 2,7 kHz e 3,2 kHz alternados: fáceis de ouvir e localizar.
            var frequency = cycle < 0.15 ? 2700 : cycle < 0.3 ? 3200 : 0;
            var envelope = frequency == 0 ? 0 : Math.Min(1, Math.Min(cycle % 0.15, 0.15 - cycle % 0.15) * 200);
            var sample = (short)(Math.Sin(2 * Math.PI * frequency * time) * envelope * short.MaxValue * 0.9);
            BitConverter.TryWriteBytes(data.AsSpan(index * 4), left ? sample : (short)0);
            BitConverter.TryWriteBytes(data.AsSpan(index * 4 + 2), right ? sample : (short)0);
        }

        using var memory = new MemoryStream();
        using var output = new BinaryWriter(memory);
        output.Write("RIFF"u8);
        output.Write(36 + data.Length);
        output.Write("WAVEfmt "u8);
        output.Write(16);
        output.Write((short)1);
        output.Write((short)2);
        output.Write(SampleRate);
        output.Write(SampleRate * 4);
        output.Write((short)4);
        output.Write((short)16);
        output.Write("data"u8);
        output.Write(data.Length);
        output.Write(data);
        output.Flush();
        return memory.ToArray();
    }
}
