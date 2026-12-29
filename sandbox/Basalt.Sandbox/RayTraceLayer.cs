// sandbox/Basalt.Sandbox/RayTraceLayer.cs
using Basalt;
using Basalt.Graphics;
using Basalt.Input;
using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.NativeFileDialogApi;
using Brutal.Numerics;

internal sealed class RayTraceLayer : Layer
{
    private VulkanRenderer _r = null!;
    private HdrPipeline _hdr = null!;
    private Bloom _bloom = null!;
    private RayTracer _rt = null!;
    private readonly CameraController _cam = new();

    private float3 _lastPos;
    private float _lastYaw, _lastPitch;
    private float _exposure = 1.0f, _bloomStrength = 0.03f, _sunAngle = 0.9f;
    private bool _animateSun, _loadRequested;
    private string _modelPath = "(procedural)";

    public override void OnAttach()
    {
        _r = (VulkanRenderer)App.Renderer!;
        _hdr = new HdrPipeline(_r);
        _bloom = new Bloom(_r);
        _rt = new RayTracer(_r, _hdr);
        _cam.Camera.Position = new float3(0, 2.2f, 7);
        _cam.Camera.Pitch = -0.15f;
        _cam.MoveSpeed = 3f;
        BuildProcedural();
        _lastPos = _cam.Camera.Position;
        _lastYaw = _cam.Camera.Yaw;
        _lastPitch = _cam.Camera.Pitch;
    }

    private void BuildProcedural()
    {
        var s = new RtScene();
        s.AddPlane(0, 40, s.AddMaterial(new float3(0.7f), 0f, 0.6f, default, checker: true));
        s.AddSphere(new float3(-2.2f, 1.1f, 0), 1.1f, s.AddMaterial(new float3(0.95f), 1f, 0.02f));
        s.AddSphere(new float3(0, 1.0f, 0), 1.0f, s.AddMaterial(new float3(0.85f, 0.25f, 0.30f), 0f, 0.9f));
        s.AddSphere(new float3(2.3f, 1.0f, 0.4f), 1.0f, s.AddMaterial(new float3(0.95f, 0.75f, 0.35f), 1f, 0.25f));
        s.AddSphere(new float3(0, 0.35f, 2.6f), 0.35f, s.AddMaterial(new float3(0.4f, 0.8f, 1f), 0f, 0.5f, new float3(2.4f, 4.8f, 6f)));
        s.AddBox(new float3(-4.5f, 0.75f, -2.5f), new float3(0.75f), s.AddMaterial(new float3(0.3f, 0.6f, 0.9f), 0f, 0.4f));
        s.AddBox(new float3(4.2f, 1.5f, -3.0f), new float3(0.6f, 1.5f, 0.6f), s.AddMaterial(new float3(0.9f), 1f, 0.1f));
        _rt.SetScene(s);
        _modelPath = "(procedural)";
    }

    public override void OnInput(InputState input)
    {
        if (input.WasKeyPressed(GlfwKey.Escape)) App.SetActiveLayer(App.Layers[0]);
        _cam.Look(input);
        if (input.WasKeyPressed(GlfwKey.R)) BuildProcedural();
        if (_loadRequested)
        {
            _loadRequested = false;
            var path = NativeFileDialog.OpenDialog(
                new FileDialogInfo { FilterList = [new FilterItem { Name = "glTF", Spec = "glb,gltf" }] },
                out var result);
            if (result == NativeFileDialog.Result.Okay && !string.IsNullOrEmpty(path))
            {
                try
                {
                    var s = RtScene.FromGltf(path, new float3(0, 5.05f, 0));
                    s.AddPlane(0, 40, s.AddMaterial(new float3(0.7f), 0f, 0.6f, default, checker: true));
                    _rt.SetScene(s);
                    _modelPath = Path.GetFileName(path);
                }
                catch (Exception ex) { Logs.Engine.Error($"RT load failed: {ex.Message}"); }
            }
        }
    }

    public override void OnUpdate(double dt)
    {
        _cam.Move(dt, App.Input);
        if (_animateSun)
        {
            _sunAngle += (float)dt * 0.3f;
            _rt.SunDirection = new float3(MathF.Cos(_sunAngle), 0.8f, MathF.Sin(_sunAngle));
            _rt.Reset();
        }
        var c = _cam.Camera;
        if (c.Position.X != _lastPos.X || c.Position.Y != _lastPos.Y || c.Position.Z != _lastPos.Z
            || c.Yaw != _lastYaw || c.Pitch != _lastPitch)
        {
            _rt.Reset();
            _lastPos = c.Position; _lastYaw = c.Yaw; _lastPitch = c.Pitch;
        }
    }

    public override void OnRender(in GameTime time)
    {
        float aspect = (float)_r.Extent.Width / Math.Max(1, _r.Extent.Height);
        var cmd = _r.CommandBuffer;
        _rt.Trace(cmd, _cam.Camera, aspect);
        _hdr.BeginScene(new float4(0, 0, 0, 1));
        _rt.Display(cmd);
        _hdr.EndScene();
        _bloom.Threshold = 1.0f;
        _bloom.Radius = 1.0f;
        _bloom.Process(cmd, _hdr.SceneSet);
        _hdr.Exposure = _exposure;
        _hdr.BloomStrength = _bloomStrength;
        _hdr.Tonemap(_bloom.ResultSet);
    }

    public override void OnImGui()
    {
        if (!IsAttached) return;
        ImGui.Begin("Ray Tracing"u8);
        ImGui.Text($"samples: {_rt.MaxSamples}   triangles: {_rt.TriangleCount}");
        ImGui.Text($"scene: {_modelPath}");
        if (ImGui.Button("Load glTF..."u8)) _loadRequested = true;
        ImGui.SameLine();
        if (ImGui.Button("Procedural (R)"u8)) BuildProcedural();
        if (ImGui.SliderInt("Bounces"u8, ref _rt.Bounces, 1, 8)) _rt.Reset();
        if (ImGui.SliderInt("Denoise until"u8, ref _rt.DenoiseSamples, 0, 256)) { }
        if (ImGui.SliderFloat("Sun intensity"u8, ref _rt.SunIntensity, 0f, 20f)) _rt.Reset();
        if (ImGui.SliderFloat("Sun size"u8, ref _rt.SunAngularSize, 0.001f, 0.3f)) _rt.Reset();
        if (ImGui.SliderFloat("Sun angle"u8, ref _sunAngle, 0f, MathF.Tau))
        {
            _rt.SunDirection = new float3(MathF.Cos(_sunAngle), 0.8f, MathF.Sin(_sunAngle));
            _rt.Reset();
        }
        ImGui.Checkbox("Animate sun"u8, ref _animateSun);
        ImGui.SliderFloat("Exposure"u8, ref _exposure, 0.1f, 4f);
        ImGui.SliderFloat("Bloom"u8, ref _bloomStrength, 0f, 0.2f);
        ImGui.End();
    }

    public override void OnDetach()
    {
        _rt?.Dispose();
        _bloom?.Dispose();
        _hdr?.Dispose();
    }
}