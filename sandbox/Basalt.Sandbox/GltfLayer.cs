// sandbox/Basalt.Sandbox/GltfLayer.cs
using System.Runtime.InteropServices;
using Basalt;
using Basalt.Graphics;
using Basalt.Input;
using Brutal.GlfwApi;
using Brutal.GltfApi;
using Brutal.Logging;
using Brutal.Numerics;
using Brutal.ImGuiApi;
using Brutal.NativeFileDialogApi;
using Material = Basalt.Graphics.Material;

internal sealed class GltfLayer : Layer
{
    private static readonly LogCategory Log = LogCategory.Make("Sandbox");
    private VulkanRenderer _r = null!;
    private Forward3D _forward = null!;
    private GltfModel _model = null!;
    private Mesh3D _plane = null!;
    private Texture2D _checker = null!;
    private Material _floor = null!;
    private readonly CameraController _cam = new();
    private readonly List<DrawItem> _items = [];
    private float _time;
    private string _modelPath = "";
    private bool _attached, _openRequested, _rotate = true, _shadows = true;
    private float _lightAngle = 0.6f;
    private float _maxPenumbra = 0.5f;
    public string? ModelPath { get; init; }

    private HdrPipeline _hdr = null!;
    private float _exposure = 0.4f;

    private Bloom _bloom = null!;
    private float _bloomStrength = 0.04f, _bloomThreshold = 0.5f, _bloomRadius = 1.0f;
    private float _lightSize = 0.08f, _normalOffset = 1.5f, _minKernel = 1f, _biasTexels = 0.005f, _searchRadius = 3f;
    private Mesh3D _bulb = null!;
    private Material[] _bulbMats = [];
    private float _metallic = 0.9f, _roughness = 0.22f, _sun = 3f, _pointPower = 25f;
    private bool _animateLights = true;
    private bool _overrideMaterial;
    private Material? _matOverride;
    private static readonly float3[] LightColors =
    [
        new(1.0f, 0.25f, 0.65f),
        new(0.25f, 0.75f, 1.0f),
        new(1.0f, 0.70f, 0.20f),
    ];
    public override void OnAttach()
    {
        _r = (VulkanRenderer)App.Renderer!;
        _hdr = new HdrPipeline(_r);
        _bloom = new Bloom(_r);
        _forward = new Forward3D(_r, 4096, _hdr);
        _model = new GltfModel(_r, ModelPath ?? WriteSphereGlb(Path.Combine(Path.GetTempPath(), "basalt_sphere.glb")));
        _plane = Mesh3D.Plane(_r, 10f);
        _bulb = Mesh3D.Sphere(_r, 12, 24);
        _bulbMats = new Material[3];
        for (int i = 0; i < 3; i++)
            _bulbMats[i] = new Material
            {
                BaseColor = new float4(LightColors[i].X, LightColors[i].Y, LightColors[i].Z, 1),
                Metallic = 0f,
                Roughness = 1f,
                Emissive = 6f,
            };
        var px = new byte4[64 * 64];
        for (int y = 0; y < 64; y++)
            for (int x = 0; x < 64; x++)
                px[y * 64 + x] = ((x / 8 + y / 8) & 1) == 0 ? new byte4(70, 70, 78, 255) : new byte4(200, 200, 210, 255);
        _checker = new Texture2D(_r, 64, 64, px, TextureSamplerOptions.Nearest);
        _floor = new Material { Albedo = _checker, Metallic = 0f, Roughness = 0.55f };
        _cam.Camera.Position = new float3(0, 2.5f, 5);
        _attached = true;
        Log.Info("glTF layer");
    }

    public override void OnInput(InputState input)
    {
        if (input.WasKeyPressed(GlfwKey.Escape)) App.SetActiveLayer(App.Layers[0]);
        _cam.Look(input);
        if (_openRequested) OpenFileDialog();
    }
    private void OpenFileDialog()
    {
        _openRequested = false;
        var path = NativeFileDialog.OpenDialog(
            new FileDialogInfo { FilterList = [new FilterItem { Name = "glTF models", Spec = "glb,gltf" }] },
            out var result);
        if (result != NativeFileDialog.Result.Okay || string.IsNullOrEmpty(path)) return;
        try
        {
            var loaded = new GltfModel(_r, path);
            _model.Dispose();
            _model = loaded;
            _modelPath = path;
            Log.Info($"Loaded '{Path.GetFileName(path)}': {_model.TriangleCount} triangles");
        }
        catch (Exception ex)
        {
            Log.Error($"Failed to load '{path}': {ex.Message}");
        }
    }
    public override void OnUpdate(double dt)
    {
        _cam.Move(dt, App.Input);
        _time += (float)dt;
        _items.Clear();
        _items.Add(new DrawItem(_plane, _floor, float4x4.Identity));
        var spin = _rotate ? Mat4.RotationY(_time * 0.4f) : float4x4.Identity;

        _model.DefaultMaterial.Metallic = _metallic;
        _model.DefaultMaterial.Roughness = _roughness;
        if (_overrideMaterial)
        {
            _matOverride ??= new Material { BaseColor = new float4(0.9f, 0.9f, 0.95f, 1) };
            _matOverride.Metallic = _metallic;
            _matOverride.Roughness = _roughness;
            _model.OverrideMaterial = _matOverride;
        }
        else
        {
            _model.OverrideMaterial = null;  
        }

        _forward.PointLights.Clear();
        for (int i = 0; i < 3; i++)
        {
            float a = (_animateLights ? _time * 0.5f : 0f) + i * MathF.Tau / 3f;
            var p = new float3(MathF.Cos(a) * 4.5f, 2.2f + MathF.Sin(_time + i) * 0.8f, MathF.Sin(a) * 4.5f);
            _forward.PointLights.Add(new Forward3D.PointLight
            {
                Position = p,
                Range = 18f,
                Color = LightColors[i],
                Intensity = _pointPower,
            });
            _items.Add(new DrawItem(_bulb, _bulbMats[i],
                Mat4.Scale(0.14f) * Mat4.Translation(p.X, p.Y, p.Z)));
        }

        _model.AppendTo(_items, spin * Mat4.Translation(0, 4.2f, 0));
    }

    public override void OnRender(in GameTime time)
    {
        _forward.ShadowsEnabled = _shadows;
        _forward.LightSize = _lightSize;
        _forward.ShadowBiasTexels = _biasTexels;
        _forward.NormalOffsetTexels = _normalOffset;
        _forward.MinKernelTexels = _minKernel;
        _forward.SearchRadiusTexels = _searchRadius;
        _forward.MaxPenumbraWorld = _maxPenumbra;
        _forward.SunIntensity = _sun;
        _bloom.Threshold = _bloomThreshold;
        _bloom.Radius = _bloomRadius;
        
        _hdr.Exposure = _exposure;
        _hdr.BloomStrength = _bloomStrength;
        
        float aspect = (float)_r.Extent.Width / Math.Max(1, _r.Extent.Height);
        _forward.Render(_items, _cam.Camera, aspect, new float3(MathF.Cos(_lightAngle), -1.4f, MathF.Sin(_lightAngle)));
        _bloom.Process(_r.CommandBuffer, _hdr.SceneSet);
        _hdr.Tonemap(_bloom.ResultSet);

    }

    public override void OnImGui()
    {
        if (!_attached) return;
        ImGui.Begin("Scene"u8);
        ImGui.Text($"model: {Path.GetFileName(_modelPath)}");
        ImGui.Text($"triangles: {_model.TriangleCount}");
        ImGui.Text($"materials: {_model.MaterialCount}  textures: {_model.TextureCount}");
        if (ImGui.Button("Override material"u8))
            _model.OverrideMaterial = _model.OverrideMaterial is null
                ? new Material { BaseColor = new float4(0.9f, 0.9f, 0.95f, 1), Metallic = 0.9f, Roughness = 0.2f }
                : null;
        if (ImGui.Button("Open model..."u8)) _openRequested = true;
        ImGui.Separator();
        ImGui.Checkbox("Shadows"u8, ref _shadows);
        ImGui.SliderFloat("Light size"u8, ref _lightSize, 0.005f, 0.3f);
        ImGui.SliderFloat("Bias (texels)"u8, ref _biasTexels, 0f, 4f);
        ImGui.SliderFloat("Normal offset"u8, ref _normalOffset, 0f, 4f);
        ImGui.SliderFloat("Min kernel"u8, ref _minKernel, 0.25f, 3f);
        ImGui.SliderFloat("Search radius (texels)"u8, ref _searchRadius, 1f, 8f);
        ImGui.SliderFloat("Max penumbra (world)"u8, ref _maxPenumbra, 0.05f, 2f);
        ImGui.SliderFloat("Light angle"u8, ref _lightAngle, 0f, MathF.Tau);
        ImGui.SliderFloat("Exposure"u8, ref _exposure, 0.1f, 5f);
        ImGui.SliderFloat("Bloom strength"u8, ref _bloomStrength, 0f, 0.3f);
        ImGui.SliderFloat("Bloom threshold"u8, ref _bloomThreshold, 0f, 4f);
        ImGui.SliderFloat("Bloom radius"u8, ref _bloomRadius, 0.5f, 3f);
        ImGui.SliderFloat("Metallic"u8, ref _metallic, 0f, 1f);
        ImGui.SliderFloat("Roughness"u8, ref _roughness, 0.04f, 1f);
        ImGui.SliderFloat("Sun intensity"u8, ref _sun, 0f, 10f);
        ImGui.SliderFloat("Point power"u8, ref _pointPower, 0f, 120f);
        ImGui.Checkbox("Animate lights"u8, ref _animateLights);
        ImGui.Checkbox("Rotate model"u8, ref _rotate);
        ImGui.End();
    }

    public override void OnDetach()
    {
        _attached = false;
        _forward?.Dispose(); _hdr?.Dispose(); _model?.Dispose(); _plane?.Dispose(); _checker?.Dispose(); _bulb?.Dispose();
        Log.Info("glTF layer detached");
    }

    private static string WriteSphereGlb(string path)
    {
        const int rings = 24, sectors = 48;
        var pos = new List<float3>();
        var idx = new List<int>();
        for (int i = 0; i <= rings; i++)
        {
            float th = i * MathF.PI / rings;
            for (int j = 0; j <= sectors; j++)
            {
                float ph = j * 2f * MathF.PI / sectors;
                pos.Add(new float3(MathF.Sin(th) * MathF.Cos(ph), MathF.Cos(th), MathF.Sin(th) * MathF.Sin(ph)));
            }
        }
        for (int i = 0; i < rings; i++)
            for (int j = 0; j < sectors; j++)
            {
                int a = i * (sectors + 1) + j, b = a + sectors + 1;
                idx.AddRange([a, a + 1, b, a + 1, b + 1, b]);
            }
        var pb = MemoryMarshal.AsBytes(pos.ToArray().AsSpan()).ToArray();
        var ib = MemoryMarshal.AsBytes(idx.ToArray().AsSpan()).ToArray();
        var (min, max) = (pos.Aggregate(float3.Min), pos.Aggregate(float3.Max));
        var model = new Gltf
        {
            Asset = new Asset { Version = "2.0" },
            Buffers = [new Brutal.GltfApi.Buffer { ByteLength = pb.Length + ib.Length }],
            BufferViews = [
                new BufferView { Buffer = 0, ByteLength = pb.Length },
                new BufferView { Buffer = 0, ByteOffset = pb.Length, ByteLength = ib.Length },
            ],
            Accessors = [
                new Accessor { BufferView = 0, ComponentType = Accessor.ComponentTypeEnum.Float, Count = pos.Count, Type = Accessor.TypeEnum.Vec3, Min = [min.X, min.Y, min.Z], Max = [max.X, max.Y, max.Z] },
                new Accessor { BufferView = 1, ComponentType = Accessor.ComponentTypeEnum.UnsignedInt, Count = idx.Count, Type = Accessor.TypeEnum.Scalar },
            ],
            Meshes = [new Mesh { Primitives = [new MeshPrimitive { Attributes = new() { ["POSITION"] = 0 }, Indices = 1 }] }],
        };
        model.SaveBinaryModel([.. pb, .. ib], path);
        return path;
    }
}