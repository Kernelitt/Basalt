// src/Basalt.Audio/AudioEngine.cs
using System.Diagnostics;
using Brutal.Numerics;
using Brutal.OpenAlApi;

namespace Basalt.Audio;

public sealed class AudioVoice
{
    internal AlSource Source;
    internal long StartedAt;
    private float3 _position;

    public bool IsPlaying => Source.State == AlSourceState.Playing;
    public float Gain { get => Source.Gain; set => Source.Gain = value; }
    public float Pitch { get => Source.Pitch; set => Source.Pitch = Math.Clamp(value, 0.5f, 2f); }
    public bool Looping { get => Source.Looping; set => Source.Looping = value; }
    public bool Relative { get => Source.SourceRelative; set => Source.SourceRelative = value; }
    public float Seconds => Source.SecLength;

    public float3 Position
    {
        get => _position;
        set { _position = value; Source.Position = AudioEngine.ToAl(value); }
    }

    public void Stop() => Source.Stop();
    public void Pause() => Source.Pause();
    public void Resume() => Source.Play();
}

public sealed class AudioEngine : IDisposable
{
    private readonly Device _device;
    private readonly Context _context;
    private readonly AudioVoice[] _voices;
    private int _next;

    public string DeviceName { get; }
    public int VoiceCount => _voices.Length;
    public float MasterGain { get => Al.Listener.Gain; set => Al.Listener.Gain = Math.Max(0, value); }

    public int ActiveVoices
    {
        get
        {
            int n = 0;
            foreach (var v in _voices) if (v.IsPlaying) n++;
            return n;
        }
    }

    public AudioEngine(int voices = 32)
    {
        _device = Alc.OpenDevice();
        _context = _device.CreateContext();
        _context.MakeCurrent();
        DeviceName = _device.Specifier ?? "default";

        _voices = new AudioVoice[voices];
        for (int i = 0; i < voices; i++)
            _voices[i] = new AudioVoice { Source = Al.GenSource() };

        Al.Listener.Gain = 1f;
        Logs.Audio.Info($"OpenAL ready: '{DeviceName}', {voices} voices");
    }

    internal static float3 ToAl(float3 v) => new(v.X, v.Y, -v.Z);

    public static void SetListener(float3 position, float3 front, float3 up, float3 velocity = default)
    {
        Al.Listener.Position = ToAl(position);
        Al.Listener.Velocity = ToAl(velocity);
        Al.Listener.Orientation = (ToAl(front), ToAl(up));
    }

    public void SetListener(Camera3D camera)
        => SetListener(camera.Position, camera.Front, new float3(0, 1, 0));

    public AudioVoice Play(AudioClip clip, float gain = 1f, float pitch = 1f, bool loop = false)
        => PlayAt(clip, default, gain, pitch, loop, relative: true);

    public AudioVoice PlayAt(AudioClip clip, float3 position, float gain = 1f, float pitch = 1f,
                             bool loop = false, bool relative = false,
                             float refDistance = 2f, float maxDistance = 60f)
    {
        var v = Acquire();
        var s = v.Source;
        s.Stop();
        s.Buffer = clip.Buffer;
        s.Looping = loop;
        s.Gain = gain;
        s.Pitch = Math.Clamp(pitch, 0.5f, 2f);
        s.SourceRelative = relative;
        s.ReferenceDistance = refDistance;
        s.MaxDistance = maxDistance;
        s.RolloffFactor = 1f;
        s.Velocity = default;
        v.Position = position;
        v.StartedAt = Stopwatch.GetTimestamp();
        s.Play();
        return v;
    }

    private AudioVoice Acquire()
    {
        for (int i = 0; i < _voices.Length; i++)
        {
            int idx = (_next + i) % _voices.Length;
            if (!_voices[idx].IsPlaying)
            {
                _next = (idx + 1) % _voices.Length;
                return _voices[idx];
            }
        }

        int oldest = 0;
        for (int i = 1; i < _voices.Length; i++)
            if (_voices[i].StartedAt < _voices[oldest].StartedAt) oldest = i;
        _next = (oldest + 1) % _voices.Length;
        return _voices[oldest];
    }

    public void StopAll()
    {
        foreach (var v in _voices) v.Source.Stop();
    }

    public void Dispose()
    {
        var sources = new AlSource[_voices.Length];
        for (int i = 0; i < _voices.Length; i++)
        {
            _voices[i].Source.Stop();
            sources[i] = _voices[i].Source;
        }
        Al.DeleteSources(sources);
        Context.MakeCurrent(null);
        _context.Dispose();
        _device.Dispose();
        Logs.Audio.Info("OpenAL disposed");
    }
}