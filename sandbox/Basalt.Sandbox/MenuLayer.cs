// sandbox/Basalt.Sandbox/MenuLayer.cs
using Basalt;
using Basalt.Graphics;
using Basalt.Input;
using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.Numerics;

internal sealed class MenuLayer : Layer
{
    public readonly record struct Entry(string Title, string Description, Layer Target);

    private readonly List<Entry> _entries = [];
    private VulkanRenderer _r = null!;
    private SpriteBatcher _batcher = null!;
    private Texture2D _glow = null!;
    private float2[] _pos = [];
    private float2[] _vel = [];
    private float[] _size = [];
    private float _time;
    private bool _attached;

    public void Add(string title, string description, Layer target) =>
        _entries.Add(new Entry(title, description, target));

    public override void OnAttach()
    {
        _r = (VulkanRenderer)App.Renderer!;
        _batcher = new SpriteBatcher(_r);
        var rng = new Random(7);
        var fb = App.Window.FramebufferSize;
        _pos = new float2[48];
        _vel = new float2[48];
        _size = new float[48];
        for (int i = 0; i < _pos.Length; i++)
        {
            _pos[i] = new float2((float)(rng.NextDouble() * fb.X), (float)(rng.NextDouble() * fb.Y));
            _vel[i] = new float2((float)(rng.NextDouble() * 30 - 15), (float)(rng.NextDouble() * 20 - 10));
            _size[i] = 40f + (float)rng.NextDouble() * 160f;
        }
        _attached = true;
    }

    public override void OnInput(InputState input)
    {
        if (input.WasKeyPressed(GlfwKey.Escape)) App.Exit();
        for (int i = 0; i < Math.Min(_entries.Count, 9); i++)
            if (input.WasKeyPressed((GlfwKey)('1' + i))) Open(i);
    }

    private void Open(int i) => App.SetActiveLayer(_entries[i].Target);

    public override void OnUpdate(double dt)
    {
        _time += (float)dt;
        var fb = App.Window.FramebufferSize;
        for (int i = 0; i < _pos.Length; i++)
        {
            var p = _pos[i] + new float2(_vel[i].X * (float)dt, _vel[i].Y * (float)dt);
            if (p.X < -_size[i]) p.X = fb.X; else if (p.X > fb.X) p.X = -_size[i];
            if (p.Y < -_size[i]) p.Y = fb.Y; else if (p.Y > fb.Y) p.Y = -_size[i];
            _pos[i] = p;
        }
    }

    public override void OnRender(in GameTime time)
    {
        _r.BeginColorPass(new float4(0.05f, 0.06f, 0.10f, 1f));
        _r.EndColorPass();
    }

    public override void OnImGui()
    {
        if (!_attached) return;
        var fb = App.Window.FramebufferSize;
        var pos = new float2(fb.X * 0.5f, fb.Y * 0.5f);
        ImGui.SetNextWindowPos(pos, ImGuiCond.Always, new float2(0.5f, 0.5f));
        ImGui.SetNextWindowSize(new float2(520, 0), ImGuiCond.Always);
        ImGui.Begin("Basalt — Demo Menu"u8, ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoCollapse);
        ImGui.Text("Basalt framework demos"u8);
        ImGui.Separator();
        for (int i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            if (ImGui.Button($"{i + 1}. {e.Title}")) Open(i);
            ImGui.TextWrapped(e.Description);
            ImGui.Spacing();
        }
        ImGui.Separator();
        ImGui.TextDisabled("1-9 — open demo | PageUp/PageDown — cycle | ESC — exit"u8);
        ImGui.TextDisabled("In a demo: ESC - back to this menu"u8);
        ImGui.End();
    }

    public override void OnDetach()
    {
        if (!_attached) return;
        _attached = false;
        _batcher.Dispose();
    }
}
