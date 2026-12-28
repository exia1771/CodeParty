using System.IO;
using System.Media;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Views.Chat;

/// <summary>One explicit audition at a time. No sound is played when changing a draft.</summary>
internal sealed class EffortTonePlayer : IDisposable
{
    private SoundPlayer? player;
    private MemoryStream? stream;

    internal void Play(EffortTone tone)
    {
        Dispose();
        stream = Render(tone);
        player = new SoundPlayer(stream);
        player.Play();
    }

    public void Dispose()
    {
        player?.Stop();
        player?.Dispose();
        stream?.Dispose();
        player = null;
        stream = null;
    }

    internal static MemoryStream Render(EffortTone tone)
    {
        const int rate = 48000;
        var length = (int)Math.Round(rate * (.66 + 32.0 / tone.Bpm));
        var duration = (length - 1.0) / rate;
        var wav = new MemoryStream(44 + 2 * length);
        using var writer = new BinaryWriter(wav, System.Text.Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(36 + 2 * length);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(2 * length);
        for (var k = 0; k < length; k++)
        {
            var t = (double)k / rate;
            var phase = Math.Tau * tone.Frequency * t;
            var attack = Math.Sin(Math.PI * .5 * Math.Min(t / .026, 1));
            var release = Math.Sin(Math.PI * .5 * Math.Min((duration - t) / .16, 1));
            var body = Math.Sin(phase) + .105 * Math.Sin(2 * phase) * Math.Exp(-7 * t)
                + .022 * Math.Sin(3 * phase) * Math.Exp(-14 * t);
            var sample = .146 * body * attack * attack * release * release * Math.Exp(-4.55 * Math.Max(0, t - .026) / duration);
            writer.Write((short)Math.Round(sample * short.MaxValue));
        }
        wav.Position = 0;
        return wav;
    }
}
