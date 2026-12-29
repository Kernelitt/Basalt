// sandbox/Basalt.Sandbox/AssetsLayer.cs
using System.Runtime.InteropServices;
using Basalt;
using Basalt.Assets;
using Basalt.Audio;
using Basalt.Graphics;
using Basalt.Input;
using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.Logging;
using Brutal.Numerics;
using Brutal.StbApi;

internal sealed class AssetsLayer : Layer
{
    private static readonly LogCategory Log = LogCategory.Make("Sandbox");

    private VulkanRenderer _r = null!;
    private AudioEngine _audio = null!;
    private AssetManager _assets = null!;
    private SpriteBatcher _batcher = null!;
    private bool _attached;
    private string _root = "";

    public override void OnAttach()
    {
        _r = (VulkanRenderer)App.Renderer!;
        _audio = new AudioEngine(16);
        _assets = new AssetManager(_r, _audio);
        _batcher = new SpriteBatcher(_r, 4096);

        _root = Path.Combine(AppContext.BaseDirectory, "assets");
        SeedDemoAssets(_root);
        _assets.Mount(_root);
        _assets.Scan();
        _assets.AssetReloaded += id => Log.Info($"reloaded: {id}");

        foreach (var id in _assets.Ids.OrderBy(x => x.Value))
            Log.Info($"  {id}");

        _attached = true;
        Log.Info("Assets layer");
    }

    private static void SeedDemoAssets(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "textures"));
        Directory.CreateDirectory(Path.Combine(root, "sounds"));
        Directory.CreateDirectory(Path.Combine(root, "data"));

        var png = Path.Combine(root, "textures", "background.png");
        if (!File.Exists(png))
        {
            var px = new byte4[64 * 64];
            for (int y = 0; y < 64; y++)
                for (int x = 0; x < 64; x++)
                    px[y * 64 + x] = ((x / 8 + y / 8) & 1) == 0
                        ? new byte4(45, 48, 58, 255) : new byte4(205, 210, 220, 255);
            Stb.WritePng(png, 64, 64, 4, MemoryMarshal.AsBytes(px.AsSpan()));
        }

        var wav = Path.Combine(root, "sounds", "music.wav");
        if (!File.Exists(wav))
        {
            const int rate = 44100;
            var pcm = new short[rate * 2];
            for (int i = 0; i < pcm.Length; i++)
            {
                double t = (double)i / rate;
                double env = Math.Min(1.0, Math.Min(t, 2.0 - t) * 20.0);
                pcm[i] = (short)(Math.Sin(2 * Math.PI * 330 * t) * short.MaxValue * 0.3 * env);
            }
            WavFile.Save(wav, pcm, rate, 1);
        }

        var json = Path.Combine(root, "data", "levels.json");
        if (!File.Exists(json)) File.WriteAllText(json, """{ "levels": [ "intro", "cave", "boss" ] }""");
    }

    public override void OnInput(InputState input)
    {
        if (input.WasKeyPressed(GlfwKey.Escape)) App.SetActiveLayer(App.Layers[0]);
        _assets.Update();  
    }

    public override void OnRender(in GameTime time)
    {
        _r.BeginColorPass(new float4(0.05f, 0.06f, 0.09f, 1f));
        _batcher.Begin();

        float x = 24, y = 24;
        foreach (var id in _assets.Ids.OrderBy(i => i.Value))
        {
            if (id.Type != AssetType.Texture || !_assets.IsLoaded(id)) continue;
            var tex = _assets.Get<Texture2D>(id);
            _batcher.Draw(tex, new float2(x, y), new float2(96, 96), new float4(1, 1, 1, 1));
            x += 112;
            if (x > _r.Extent.Width - 120) { x = 24; y += 112; }
        }
        _batcher.End();
        _r.EndColorPass();
    }

    public override void OnImGui()
    {
        if (!_attached) return;
        var s = _assets.Stats;
        ImGui.Begin("Assets"u8);
        ImGui.Text($"{s.Total} assets | loaded {s.Loaded} | failed {s.Failed} | {s.Bytes / 1024.0:F0} KB");
        ImGui.Text($"textures {s.Textures}  sounds {s.Sounds}  models {s.Models}");
        if (ImGui.Button("Unload unused"u8)) _assets.UnloadUnused();
        ImGui.SameLine();
        if (ImGui.Button("Rescan"u8)) _assets.Scan();
        ImGui.Separator();

        foreach (var id in _assets.Ids.OrderBy(i => i.Value))
        {
            ImGui.PushID(id.Value);
            bool loaded = _assets.IsLoaded(id);
            ImGui.Text($"{(loaded ? "*" : " ")} {id.Value}");
            ImGui.SameLine(320);
            if (loaded)
            {
                if (ImGui.Button("Unload"u8)) _assets.Unload(id);
                if (id.Type == AssetType.Sound)
                {
                    ImGui.SameLine();
                    if (ImGui.Button("Play"u8))
                        _audio.Play(_assets.Get<AudioClip>(id));
                }
            }
            else if (ImGui.Button("Load"u8))
            {
                if (!_assets.TryGet<object>(id, out _)) { /* лог уже записан */ }
            }
            ImGui.PopID();
        }
        ImGui.End();
    }

    public override void OnDetach()
    {
        if (!_attached) return;
        _attached = false;
        _assets.Dispose();     
        _batcher.Dispose();
        _audio.Dispose();
        Log.Info("Assets layer detached");
    }
}