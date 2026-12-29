// src/Basalt.Audio/AudioStream.cs
using System.Runtime.InteropServices;
using Brutal.OpenAlApi;

namespace Basalt.Audio;

public sealed class AudioStream : IDisposable
{
    private const int BufferCount = 4;
    private readonly AlBuffer[] _buffers = new AlBuffer[BufferCount];
    private readonly AlBuffer[] _tmp = new AlBuffer[1];
    private readonly AlSource _source;
    private readonly short[] _pcm;
    private readonly short[] _scratch;
    private readonly int _channels, _rate, _chunkSamples;
    private int _cursor;
    private bool _disposed;

    public bool Looping { get; set; } = true;
    public bool IsPlaying => _source.State == AlSourceState.Playing;
    public float Gain { get => _source.Gain; set => _source.Gain = value; }
    public float Seconds => _pcm.Length / (float)(_rate * _channels);

    public AudioStream(string wavPath, int chunkMs = 250)
    {
        (_pcm, _rate, _channels) = WavFile.Load(wavPath);
        _chunkSamples = Math.Max(1, _rate * chunkMs / 1000) * _channels;
        _scratch = new short[_chunkSamples];
        _source = Al.GenSource();
        _source.SourceRelative = true; 
        _source.Looping = false;  
        for (int i = 0; i < BufferCount; i++) _buffers[i] = Al.GenBuffer();
    }

    public void Play()
    {
        _source.Stop();
        Drain();
        _cursor = 0;
        foreach (var b in _buffers)
            if (Fill(b)) _source.QueueBuffers([b]);
        if (_source.BuffersQueued > 0) _source.Play();
    }

    public void Stop()
    {
        _source.Stop();
        Drain();
    }

    private void Drain()
    {
        while (_source.BuffersQueued > 0)
        {
            _source.UnqueueBuffers(_tmp);
            if (_tmp[0].Name == 0) break;
        }
    }

    private bool Fill(AlBuffer buffer)
    {
        int left = _pcm.Length - _cursor;
        if (left <= 0) return false;
        int n = Math.Min(_chunkSamples, left);
        _pcm.AsSpan(_cursor, n).CopyTo(_scratch);
        _cursor += n;
        buffer.SetData(_channels == 2 ? AlFormat.Stereo16 : AlFormat.Mono16,
                       MemoryMarshal.AsBytes(_scratch.AsSpan(0, n)), _rate);
        return true;
    }

    public void Update()
    {
        int processed = _source.BuffersProcessed;
        for (int i = 0; i < processed; i++)
        {
            _source.UnqueueBuffers(_tmp);
            var b = _tmp[0];
            if (b.Name == 0) break;
            if (!Fill(b))
            {
                if (!Looping) continue;
                _cursor = 0;
                if (!Fill(b)) continue;
            }
            _source.QueueBuffers([b]);
        }
        if (!IsPlaying && _source.BuffersQueued > 0) _source.Play();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _source.Stop();
        Drain();
        Al.DeleteSources([_source]);
        Al.DeleteBuffers(_buffers);
    }
}