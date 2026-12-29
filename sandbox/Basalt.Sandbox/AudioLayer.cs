// sandbox/Basalt.Sandbox/AudioLayer.cs
using Basalt;
using Basalt.Audio;
using Basalt.Graphics;
using Basalt.Input;
using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.Logging;
using Brutal.Numerics;
using System.Formats.Tar;

internal sealed class AudioLayer : Layer
{
    private static readonly LogCategory Log = LogCategory.Make("Sandbox");

    private VulkanRenderer _r = null!;
    private Forward3D _forward = null!;
    private AudioEngine _audio = null!;
    private AudioClip _toneA = null!, _toneB = null!, _click = null!;
    private AudioStream? _music;
    private Mesh3D _sphere = null!, _plane = null!;
    private Material _matA = null!, _matB = null!, _floor = null!;
    private readonly CameraController _cam = new();
    private readonly List<DrawItem> _items = [];
    private AudioVoice? _voiceA, _voiceB;
    private float _time, _master = 1f, _pitch = 1f;
    private bool _attached, _emitA = true, _emitB = true, _musicOn;
    private float3 _posA, _posB;

    public override void OnAttach()
    {
        _r = (VulkanRenderer)App.Renderer!;
        _forward = new Forward3D(_r);
        _audio = new AudioEngine(32);
        _toneA = AudioClip.Tone(330f, 2f);
        _toneB = AudioClip.Tone(494f, 2f);
        _click = AudioClip.Tone(1200f, 0.06f, amp: 0.5f);
         
        _sphere = Mesh3D.Sphere(_r);
        _plane = Mesh3D.Plane(_r, 12f);
        _matA = new Material { BaseColor = new float4(0.9f, 0.4f, 0.3f, 1),    Metallic = 0.6f, Roughness  = 0.6f };
        _matB = new Material { BaseColor = new float4(0.3f, 0.6f, 0.95f, 1),   Metallic = 0.6f, Roughness  = 0.6f };
        _floor = new Material { BaseColor = new float4(0.35f, 0.36f, 0.4f, 1), Metallic = 0.1f, Roughness = 0.1f };

        _cam.Camera.Position = new float3(0, 2.5f, 8);
        _voiceA = _audio.PlayAt(_toneA, default, 0.9f, 1f, loop: true);
        _voiceB = _audio.PlayAt(_toneB, default, 0.9f, 1f, loop: true);

        var path = Path.Combine(Path.GetTempPath(), "basalt_music.wav");
        WavFile.Save(path, MakeArpeggio(12f), 44100, 1);
        _music = new AudioStream(path);

        _attached = true;
        Log.Info("Audio layer: WASD+RMB — listener, Space — click, M — music.");
    }

    private static short[] MakeArpeggio(float seconds)
    {
        const int rate = 44100;
        float[] notes = [220f, 277f, 330f, 440f, 330f, 277f];
        var pcm = new short[(int)(rate * seconds)];
        for (int i = 0; i < pcm.Length; i++)
        {
            double t = (double)i / rate;
            int step = (int)(t * 4) % notes.Length;
            double local = t * 4 - Math.Floor(t * 4);
            double env = Math.Exp(-local * 3.0);
            pcm[i] = (short)(Math.Sin(2 * Math.PI * notes[step] * t) * short.MaxValue * 0.25 * env);
        }
        return pcm;
    }

    public override void OnInput(InputState input)
    {
        if (input.WasKeyPressed(GlfwKey.Escape)) App.SetActiveLayer(App.Layers[0]);
        _cam.Look(input);
        if (input.WasKeyPressed(GlfwKey.Space))
            _audio.Play(_click, 0.8f, 1f + (float)Random.Shared.NextDouble() * 0.2f);
        if (input.WasKeyPressed(GlfwKey.M)) ToggleMusic();
    }

    private void ToggleMusic()
    {
        _musicOn = !_musicOn;
        if (_music is null) return;
        if (_musicOn) _music.Play(); else _music.Stop();
    }

    public override void OnUpdate(double dt)
    {
        _cam.Move(dt, App.Input);
        _time += (float)dt;

        float a = _time * 0.6f;
        _posA = new float3(MathF.Cos(a) * 5f, 1.2f, MathF.Sin(a) * 5f);
        _posB = new float3(MathF.Cos(a + MathF.PI) * 5f, 1.2f, MathF.Sin(a + MathF.PI) * 5f);

        if (_voiceA is not null) { _voiceA.Position = _posA; _voiceA.Gain = _emitA ? 0.9f : 0f; _voiceA.Pitch = _pitch; }
        if (_voiceB is not null) { _voiceB.Position = _posB; _voiceB.Gain = _emitB ? 0.9f : 0f; _voiceB.Pitch = _pitch; }

        _audio.SetListener(_cam.Camera);
        _audio.MasterGain = _master;

        _items.Clear();
        _items.Add(new DrawItem(_plane, _floor, float4x4.Identity));
        _items.Add(new DrawItem(_sphere, _matA, Mat4.Scale(0.5f) * Mat4.Translation(_posA.X, _posA.Y, _posA.Z)));
        _items.Add(new DrawItem(_sphere, _matB, Mat4.Scale(0.5f) * Mat4.Translation(_posB.X, _posB.Y, _posB.Z)));
    }

    public override void OnRender(in GameTime time)
    {
        _music?.Update();
        float aspect = (float)_r.Extent.Width / Math.Max(1, _r.Extent.Height);
        _forward.Render(_items, _cam.Camera, aspect, new float3(0.6f, -1.4f, 0.4f));
    }

    public override void OnImGui()
    {
        if (!_attached) return;
        ImGui.Begin("Audio"u8);
        ImGui.Text($"device: {_audio.DeviceName}");
        ImGui.Text($"voices: {_audio.ActiveVoices}/{_audio.VoiceCount}");
        ImGui.SliderFloat("Master"u8, ref _master, 0f, 2f);
        ImGui.SliderFloat("Pitch"u8, ref _pitch, 0.5f, 2f);
        ImGui.Checkbox("Emitter A (330 Hz)"u8, ref _emitA);
        ImGui.Checkbox("Emitter B (494 Hz)"u8, ref _emitB);
        if (ImGui.Button("Click"u8)) _audio.Play(_click);
        ImGui.SameLine();
        if (ImGui.Button(_musicOn ? "Stop music"u8 : "Play music"u8)) ToggleMusic();
        if (_music is not null) ImGui.Text($"stream: {(_music.IsPlaying ? "playing" : "stopped")}, {_music.Seconds:F1}s");
        ImGui.End();
    }

    public override void OnDetach()
    {
        if (!_attached) return;
        _attached = false;
        _audio.StopAll();
        _music?.Dispose();
        _toneA.Dispose(); _toneB.Dispose(); _click.Dispose();
        _audio.Dispose();
        _forward.Dispose(); _sphere.Dispose(); _plane.Dispose();
        Log.Info("Audio layer detached");
    }
}