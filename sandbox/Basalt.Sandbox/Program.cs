// sandbox/Basalt.Sandbox/Program.cs
using Basalt;
using Basalt.Assets;
using Basalt.Audio;
using Basalt.Graphics;
using Basalt.Input;
using Basalt.Modding;
using Basalt.Physics;
using Basalt.Ui;
using Brutal.Concurrency.Jobs;
using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.Logging;
using Brutal.Numerics;
using Microsoft.Extensions.Logging;

LogBoot.Initialize(LogLevel.Debug);

var app = new GameApp(new AppConfig
{
    Title = "Basalt Sandbox",
    Width = 1280,
    Height = 720,
    TickRate = 100,
    MaxFps = 0,
});

VulkanRenderer? renderer = null;
UiController? ui = null;
AudioEngine? audio = null;
AssetManager? assets = null;
ModManager? mods = null;
var modsLayer = new ModsLayer();

app.Startup += () =>
{
    renderer = new VulkanRenderer(app.Window, new GraphicsConfig());
    app.Renderer = renderer;
    ui = new UiController(app, renderer);
    app.Ui = ui;

    audio = new AudioEngine(16);
    assets = new AssetManager(renderer, audio);
    assets.Mount(Path.Combine(AppContext.BaseDirectory, "assets"));
    assets.Scan();

    mods = new ModManager(app, renderer, assets, audio);
    mods.DiscoverAndLoad();

    modsLayer.ModMan = mods;
    modsLayer.Assets = assets;

    JoltWorld.Initialize();
};
app.Shutdown += () =>
{
    mods?.Dispose();     
    assets?.Dispose();
    audio?.Dispose();
    ui?.Dispose();
    JoltWorld.Shutdown();
    renderer?.Dispose();
};
app.DevMode = true;

var menu = new MenuLayer();
var spriteStress = new SpriteStressLayer();
var gltf = new GltfLayer();
var audioLayer = new AudioLayer();
var assetsLayer = new AssetsLayer();
var network = new NetworkLayer();
var particles = new ParticlesLayer();
var raytrace = new RayTraceLayer();

menu.Add("glTF Viewer", "PBR materials, PCSS shadows, bloom, animated point lights.", gltf);
menu.Add("Sprite Stress", "Up to millions of sprites with parallel job simulation.", spriteStress);
menu.Add("Audio", "3D positional audio and streamed music.", audioLayer);
menu.Add("Assets", "Asset manager: mount, scan, hot reload.", assetsLayer);
menu.Add("Mods", "Mod discovery and loading.", modsLayer);
menu.Add("Network", "Client/server peers and remote entities.", network);
menu.Add("GPU Particles", "Compute-shader particle simulation.", particles);
menu.Add("Ray Tracing", "Hardware ray tracing scene.", raytrace);

int demoArg = Array.FindIndex(args, a => a == "--demo");
if (demoArg >= 0 && demoArg + 1 < args.Length && int.TryParse(args[demoArg + 1], out int demoIndex))
    app.Startup += () => app.Queue(() =>
    {
        if (demoIndex >= 0 && demoIndex < app.Layers.Count) app.SetActiveLayer(app.Layers[demoIndex]);
    });

app.PushLayer(menu);
app.PushLayer(gltf);
app.PushLayer(spriteStress);
app.PushLayer(audioLayer);
app.PushLayer(assetsLayer);
app.PushLayer(modsLayer);
app.PushLayer(network);
app.PushLayer(particles);
app.PushLayer(raytrace);
app.Run();


internal sealed class SpriteStressLayer : Layer
{
    private static readonly LogCategory Log = LogCategory.Make("Sandbox");
    private readonly Random _rng = new(42);

    private VulkanRenderer _r = null!;
    private Texture2D _tex = null!;
    private SpriteBatcher _batcher = null!;
    private float2[] _pos = [];
    private float2[] _vel = [];
    private float4[] _color = [];
    private int _count = 50_000;
    private readonly List<MoveJob> _jobs = [];
    private bool _attached, _parallel = true;
    private const int ChunkSize = 32_768;
    private const int ParallelThreshold = 100_000;
    public override void OnAttach()
    {
        _r = (VulkanRenderer)App.Renderer!;

        var px = new byte4[64 * 64];
        for (var y = 0; y < 64; y++)
            for (var x = 0; x < 64; x++)
            {
                bool dark = ((x / 8 + y / 8) & 1) == 0;
                px[y * 64 + x] = dark ? new byte4(40, 40, 48, 255) : new byte4(220, 220, 230, 255);
            }
        _tex = new Texture2D(_r, 64, 64, px);
        _batcher = new SpriteBatcher(_r);
        InitSprites(_count);
        _attached = true;
        Log.Info($"Sprite stress: {_count} sprites. Up/Down — count, ESC — menu.");
    }

    private void InitSprites(int count)
    {
        _count = count;
        _pos = new float2[count];
        _vel = new float2[count];
        _color = new float4[count];
        var fb = App.Window.FramebufferSize;
        for (var i = 0; i < count; i++)
        {
            _pos[i] = new float2((float)(_rng.NextDouble() * fb.X), (float)(_rng.NextDouble() * fb.Y));
            _vel[i] = new float2((float)(_rng.NextDouble() * 400 - 200), (float)(_rng.NextDouble() * 400 - 200));
            _color[i] = new float4(0.3f + 0.7f * (float)_rng.NextDouble(), 0.3f + 0.7f * (float)_rng.NextDouble(), 0.3f + 0.7f * (float)_rng.NextDouble(), 1f);
        }
    }

    public override void OnInput(InputState input)
    {
        if (input.WasKeyPressed(GlfwKey.Escape)) App.SetActiveLayer(App.Layers[0]);
        if (input.WasKeyPressed(GlfwKey.Up))
        {
            InitSprites(Math.Min(_count * 2, 128_000_000));
            Log.Info($"Sprites: {_count}");
        }
        if (input.WasKeyPressed(GlfwKey.Down))
        {
            InitSprites(Math.Max(_count / 2, 1_000));
            Log.Info($"Sprites: {_count}");
        }
    }

    public override void OnUpdate(double dt)
    {
        var fb = App.Window.FramebufferSize;
        float w = fb.X, h = fb.Y;
        if (w <= 0 || h <= 0) return;
        float d = (float)dt;

        if (!_parallel || _count < ParallelThreshold)
        {
            MoveRange(_pos, _vel, 0, _count, d, w, h);
            return;
        }

        int chunks = (_count + ChunkSize - 1) / ChunkSize;
        while (_jobs.Count < chunks) _jobs.Add(new MoveJob()); 
        for (int c = 0; c < chunks; c++)
        {
            var j = _jobs[c];
            j.Pos = _pos; j.Vel = _vel;
            j.From = c * ChunkSize;
            j.To = Math.Min(_count, j.From + ChunkSize);
            j.Dt = d; j.W = w; j.H = h;
            Jobs.Scheduler.Queue(j, j.To - j.From);
        }
        Jobs.Scheduler.ExecuteJobs();
        Jobs.Scheduler.Wait();
    }

    private static void MoveRange(float2[] pos, float2[] vel, int from, int to, float d, float w, float h)
    {
        const float size = 12f;
        float maxX = w - size, maxY = h - size;
        for (int i = from; i < to; i++)
        {
            float x = pos[i].X + vel[i].X * d;
            float y = pos[i].Y + vel[i].Y * d;
            float vx = vel[i].X, vy = vel[i].Y;
            if (x < 0) { x = 0; vx = -vx; } else if (x > maxX) { x = maxX; vx = -vx; }
            if (y < 0) { y = 0; vy = -vy; } else if (y > maxY) { y = maxY; vy = -vy; }
            pos[i] = new float2(x, y);
            vel[i] = new float2(vx, vy);
        }
    }

    private sealed class MoveJob : IJob
    {
        public float2[] Pos = null!, Vel = null!;
        public int From, To;
        public float Dt, W, H;
        public void Run() => MoveRange(Pos, Vel, From, To, Dt, W, H);
    }

    public override void OnImGui()
    {
        if (!_attached) return;
        ImGui.Begin("Sprite Stress"u8);
        ImGui.Text($"sprites: {_count:N0}");
        ImGui.Checkbox("Parallel"u8, ref _parallel);
        ImGui.Text($"workers: {Jobs.WorkerCount}  chunk: {ChunkSize:N0}  threshold: {ParallelThreshold:N0}");
        foreach (var e in GameApp.Profiler.LastFrame)
            if (e.Name == "Update") ImGui.Text($"Update: {e.Ms:F2} ms");
        ImGui.End();
    }

    public override void OnRender(in GameTime time)
    {
        _r.BeginColorPass(new float4(0.24f, 0.25f, 0.28f, 1f));
        _batcher.Begin();
        var size = new float2(12, 12);
        for (var i = 0; i < _count; i++)
            _batcher.Draw(_tex, _pos[i], size, _color[i]);
        _batcher.End();
        _r.EndColorPass();
    }

    public override void OnDetach()
    {
        if (!_attached) return; 
        _attached = false;
        Log.Info($"Last frame: {_batcher.SpritesDrawn} sprites, {_batcher.DrawCalls} draw calls");
        _batcher.Dispose();
        _tex.Dispose();
    }
}

