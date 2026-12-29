// sandbox/Basalt.Sandbox/ParticlesLayer.cs
using Basalt;
using Basalt.Graphics;
using Basalt.Input;
using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.Numerics;

internal sealed class ParticlesLayer : Layer
{
    private VulkanRenderer _r = null!;
    private GpuParticles _particles = null!;
    private float2 _attractor;
    private bool _follow = true;

    public override void OnAttach()
    {
        _r = (VulkanRenderer)App.Renderer!;
        _particles = new GpuParticles(_r, 10_000_000)
        {
            Count = 1_000_000,
            Radius = 0.4f
        };
        _particles.Reset(Screen);
    }

    private float2 Screen => new(_r.Extent.Width, _r.Extent.Height);

    public override void OnInput(InputState input)
    {
        if (input.WasKeyPressed(GlfwKey.Escape)) App.SetActiveLayer(App.Layers[0]);
        if (input.WasKeyPressed(GlfwKey.R)) _particles.Reset(Screen);
        if (input.WasKeyPressed(GlfwKey.F)) _follow = !_follow;
        if (_follow || input.IsMouseDown((GlfwMouseButton)0))
            _attractor = new float2((float)input.MousePos.X, Screen.Y-(float)input.MousePos.Y);
    }

    public override void OnRender(in GameTime time)
    {
        var screen = Screen;
        if (!_follow && !App.Input.IsMouseDown((GlfwMouseButton)0))
            _attractor = new float2(screen.X * 0.5f, screen.Y * 0.5f);

        var cmd = _r.CommandBuffer;
        _particles.SetFrame(screen, _attractor);
        _particles.Simulate(cmd, (float)time.DeltaTime, (float)time.TotalTime, screen, _attractor);

        _r.BeginColorPass(new float4(0.02f, 0.02f, 0.04f, 1f));
        _particles.Draw(cmd);
        _r.EndColorPass();
    }

    public override void OnImGui()
    {
        if (!IsAttached) return;
        ImGui.Begin("GPU Particles"u8);
        ImGui.Text($"{_particles.Count:N0} particles — sim entirely on GPU");
        int count = _particles.Count;
        if (ImGui.SliderInt("Count"u8, ref count, 10_000, 10_000_000)) _particles.Count = count;
        ImGui.SliderFloat("Radius"u8, ref _particles.Radius, 0.1f, 6f);
        ImGui.SliderFloat("Gravity"u8, ref _particles.Gravity, -2000f, 2000f);
        ImGui.SliderFloat("Attract"u8, ref _particles.Attract, 0f, 2_000_000f);
        ImGui.SliderFloat("Damping"u8, ref _particles.Damping, 0.95f, 1f);
        ImGui.Checkbox("Follow mouse (F)"u8, ref _follow);
        if (ImGui.Button("Reset (R)"u8)) _particles.Reset(Screen);
        ImGui.End();
    }

    public override void OnDetach() => _particles.Dispose();
}