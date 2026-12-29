// sandbox/Basalt.Sandbox/Scene3DLayer.cs
using Basalt;
using Basalt.Graphics;
using Basalt.Input;
using Basalt.Ui;
using Brutal.GlfwApi;
using Brutal.Logging;
using Brutal.Numerics;

internal sealed class Scene3DLayer : Layer
{
    private static readonly LogCategory Log = LogCategory.Make("Sandbox");

    private VulkanRenderer _r = null!;
    private Forward3D _forward = null!;
    private readonly CameraController _cam = new();
    private Mesh3D _cube = null!, _sphere = null!, _plane = null!;
    private Texture2D _checker = null!;
    private Material _floorMat = null!, _cubeMat = null!, _sphereMat = null!;
    private readonly List<DrawItem> _items = [];
    private float _time;

    public override void OnAttach()
    {
        _r = (VulkanRenderer)App.Renderer!;
        _forward = new Forward3D(_r);
        _cube = Mesh3D.Cube(_r);
        _sphere = Mesh3D.Sphere(_r);
        _plane = Mesh3D.Plane(_r, 10f);

        var px = new byte4[64 * 64];
        for (int y = 0; y < 64; y++)
            for (int x = 0; x < 64; x++)
                px[y * 64 + x] = ((x / 8 + y / 8) & 1) == 0 ? new byte4(70, 70, 78, 255) : new byte4(200, 200, 210, 255);
        _checker = new Texture2D(_r, 64, 64, px, TextureSamplerOptions.Nearest);

        _floorMat = new Material { Albedo = _checker, Metallic = 0, Roughness = 0.1f };
        _cubeMat = new Material { BaseColor = new float4(0.85f, 0.35f, 0.25f, 1), Metallic = 0, Roughness = 0.35f };
        _sphereMat = new Material { BaseColor = new float4(0.3f, 0.55f, 0.9f, 1), Metallic = 0, Roughness = 1.0f };

        Log.Info("Scene3D: WASD+Space/Ctrl — move, hold RMB — look, wheel — speed. PageUp/Down — layers.");
    }

    public override void OnInput(InputState input)
    {
        if (input.WasKeyPressed(GlfwKey.Escape)) App.Exit();
        _cam.Look(input);
    }

    public override void OnUpdate(double dt)
    {
        _cam.Move(dt, App.Input);
        _time += (float)dt;

        _items.Clear();
        _items.Add(new DrawItem(_plane, _floorMat, float4x4.Identity));
        _items.Add(new DrawItem(_cube, _cubeMat,
            Mat4.RotationY(_time * 0.7f) * Mat4.Translation(-2f, 0.5f, 0f)));
        _items.Add(new DrawItem(_cube, _cubeMat,
            Mat4.Scale(0.7f) * Mat4.RotationY(-_time * 0.4f) * Mat4.Translation(2.2f, 0.35f, -1.2f)));
        float a = _time * 0.5f;
        _items.Add(new DrawItem(_sphere, _sphereMat,
            Mat4.Scale(0.6f) * Mat4.Translation(MathF.Cos(a) * 3f, 1.1f + 0.3f * MathF.Sin(_time * 2f), MathF.Sin(a) * 3f)));
    }

    public override void OnRender(in GameTime time)
    {
        float aspect = (float)_r.Extent.Width / Math.Max(1, _r.Extent.Height);
        float la = _time * 0.15f;
        var lightDir = new float3(MathF.Cos(la), -1.4f, MathF.Sin(la));
        _forward.Render(_items, _cam.Camera, aspect, lightDir);
    }

    public override void OnDetach()
    {
        _forward?.Dispose();
        _cube?.Dispose(); _sphere?.Dispose(); _plane?.Dispose();
        _checker?.Dispose();
        Log.Info("Scene3D detached");
    }
}