// src/Basalt.Audio/AudioClip.cs
using System.Runtime.InteropServices;
using Brutal.OpenAlApi;

namespace Basalt.Audio;

public sealed class AudioClip : IDisposable
{
    public AlBuffer Buffer { get; private set; }
    public int SampleRate { get; }
    public int Channels { get; }
    public float Seconds { get; }
    private bool _disposed;

    public AudioClip(ReadOnlySpan<short> pcm, int sampleRate, int channels)
    {
        SampleRate = sampleRate;
        Channels = channels;
        Seconds = pcm.Length / (float)(sampleRate * channels);
        Buffer = Al.GenBuffer();
        Buffer.SetData(channels == 2 ? AlFormat.Stereo16 : AlFormat.Mono16,
                       MemoryMarshal.AsBytes(pcm), sampleRate);
    }

    public static AudioClip FromWav(string path)
    {
        var (pcm, rate, ch) = WavFile.Load(path);
        return new AudioClip(pcm, rate, ch);
    }

    public static AudioClip Tone(float hz, float seconds, int sampleRate = 44100, float amp = 0.35f)
    {
        var pcm = new short[(int)(sampleRate * seconds)];
        for (int i = 0; i < pcm.Length; i++)
        {
            double t = (double)i / sampleRate;
            double env = Math.Min(1.0, Math.Min(t, seconds - t) * 40.0);
            pcm[i] = (short)(Math.Sin(2 * Math.PI * hz * t) * short.MaxValue * amp * env);
        }
        return new AudioClip(pcm, sampleRate, 1);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Al.DeleteBuffers([Buffer]);
        Buffer = default;
    }
}