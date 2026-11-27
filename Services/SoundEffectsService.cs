using System;
using System.IO;
using System.Media;
using System.Threading.Tasks;

namespace Kala.Services;

public enum ChimeKind
{
    Gentle,  // Pengingat 15 menit agenda / 10 menit sholat
    Alert,   // Agenda jatuh tempo / Baterai lemah
    Prayer   // Masuk waktu sholat / Pomodoro selesai
}

/// <summary>
/// Menghasilkan suara notifikasi (chime) polifonik 44.1kHz 16-bit langsung di memori (tanpa bergantung pada
/// Windows Sound Scheme yang sering bisu), sehingga selalu terdengar jernih saat alert muncul di Notch.
/// </summary>
public static class SoundEffectsService
{
    private static readonly byte[] GentleWav = BuildChimeWav(new[]
    {
        new Note(587.33, 0.00, 0.24, 0.34), // D5
        new Note(880.00, 0.11, 0.38, 0.38), // A5
    }, totalSeconds: 0.55);

    private static readonly byte[] AlertWav = BuildChimeWav(new[]
    {
        new Note(659.25, 0.00, 0.18, 0.42), // E5
        new Note(987.77, 0.09, 0.20, 0.45), // B5
        new Note(1318.51, 0.19, 0.42, 0.48), // E6
    }, totalSeconds: 0.68);

    private static readonly byte[] PrayerWav = BuildChimeWav(new[]
    {
        new Note(523.25, 0.00, 0.35, 0.36), // C5
        new Note(659.25, 0.14, 0.38, 0.38), // E5
        new Note(783.99, 0.28, 0.45, 0.40), // G5
        new Note(1046.50, 0.42, 0.55, 0.42), // C6
    }, totalSeconds: 1.02);

    private readonly record struct Note(double FreqHz, double StartSec, double DurationSec, double Volume);

    public static void Play(ChimeKind kind)
    {
        Task.Run(() =>
        {
            try
            {
                byte[] wav = kind switch
                {
                    ChimeKind.Gentle => GentleWav,
                    ChimeKind.Prayer => PrayerWav,
                    _ => AlertWav
                };
                using var ms = new MemoryStream(wav, writable: false);
                using var player = new SoundPlayer(ms);
                player.PlaySync();
            }
            catch
            {
                try { SystemSounds.Asterisk.Play(); } catch { }
            }
        });
    }

    private static byte[] BuildChimeWav(Note[] notes, double totalSeconds)
    {
        const int sampleRate = 44100;
        const short channels = 2;
        const short bitsPerSample = 16;

        int numSamples = (int)(sampleRate * totalSeconds);
        int dataBytes = numSamples * channels * (bitsPerSample / 8);

        using var ms = new MemoryStream(44 + dataBytes);
        using var bw = new BinaryWriter(ms);

        // Header RIFF WAV
        bw.Write(new[] { 'R', 'I', 'F', 'F' });
        bw.Write(36 + dataBytes);
        bw.Write(new[] { 'W', 'A', 'V', 'E' });
        bw.Write(new[] { 'f', 'm', 't', ' ' });
        bw.Write(16); // PCM chunk size
        bw.Write((short)1); // AudioFormat = 1 (PCM)
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * (bitsPerSample / 8)); // ByteRate
        bw.Write((short)(channels * (bitsPerSample / 8))); // BlockAlign
        bw.Write(bitsPerSample);

        bw.Write(new[] { 'd', 'a', 't', 'a' });
        bw.Write(dataBytes);

        for (int i = 0; i < numSamples; i++)
        {
            double t = (double)i / sampleRate;
            double mixL = 0;
            double mixR = 0;

            for (int n = 0; n < notes.Length; n++)
            {
                var note = notes[n];
                double nt = t - note.StartSec;
                if (nt < 0 || nt > note.DurationSec) continue;

                // Envelope lembut: attack 7ms + exponential decay seperti lonceng kaca/marimba
                double attack = Math.Min(1.0, nt / 0.007);
                double decay = Math.Exp(-nt * 6.5 / note.DurationSec);
                double env = attack * decay * note.Volume;

                // Fundamental + harmonik ke-2 & ke-3 lembut agar terdengar hangat dan jernih
                double w1 = Math.Sin(2.0 * Math.PI * note.FreqHz * nt);
                double w2 = 0.22 * Math.Sin(2.0 * Math.PI * (note.FreqHz * 2.0) * nt) * Math.Exp(-nt * 10.0);
                double w3 = 0.06 * Math.Sin(2.0 * Math.PI * (note.FreqHz * 3.0) * nt) * Math.Exp(-nt * 16.0);
                double sig = (w1 + w2 + w3) * env;

                // Sedikit stereo spread antara kanal kiri & kanan
                double pan = (n % 2 == 0) ? -0.12 : 0.12;
                mixL += sig * (1.0 - pan);
                mixR += sig * (1.0 + pan);
            }

            short sL = (short)(Math.Clamp(mixL, -0.95, 0.95) * short.MaxValue);
            short sR = (short)(Math.Clamp(mixR, -0.95, 0.95) * short.MaxValue);
            bw.Write(sL);
            bw.Write(sR);
        }

        bw.Flush();
        return ms.ToArray();
    }
}
