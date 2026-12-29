// mods/Basalt.SampleMod/SampleMod.cs
using System.Text.Json.Nodes;
using Basalt;
using Basalt.Assets;
using Basalt.Graphics;
using Basalt.Input;
using Basalt.Modding;
using Brutal.GlfwApi;
using Brutal.Numerics;

namespace SampleMod;

public sealed class SampleMod : IMod
{
    private ModContext _ctx = null!;
    private SampleLayer? _layer;

    public void OnLoad(ModContext ctx)
    {
        _ctx = ctx;
        ctx.Log.Info("Hello from a mod.");

        if (ctx.Assets.TryGet<TextAsset>("DATA_LEVELS", out var text))
            ctx.Log.Info($"DATA_LEVELS (overridden): {text!.Text}");

        var tint = new float4(1f, 0.55f, 0.25f, 1f);
        if (text is not null && JsonNode.Parse(text.Text)?["tint"] is JsonArray a && a.Count >= 3)
            tint = new float4(a[0]!.GetValue<float>(), a[1]!.GetValue<float>(), a[2]!.GetValue<float>(), 1f);

        _layer = new SampleLayer(ctx, tint);
        ctx.AddLayer(_layer);
        ctx.Subscribe<ModLoaded>(e => ctx.Log.Debug($"saw mod loaded: {e.Id}"));
    }

    public void OnUnload()
    {
        _ctx.Log.Info("Bye from the mod.");
        _layer = null;
    }
}

internal sealed class SampleLayer : Layer
{
    private readonly ModContext _ctx;
    private readonly float4 _tint;
    private SpriteBatcher? _batcher;
    private Texture2D? _tex;
    private float _t;
    private bool _attached;

    public SampleLayer(ModContext ctx, float4 tint) { _ctx = ctx; _tint = tint; }

    public override void OnAttach()
    {
        _batcher = new SpriteBatcher(_ctx.Renderer, 4096);
        _tex = _ctx.Assets.TryGet<Texture2D>("TEXTURE_BACKGROUND", out var t)
            ? t
            : new Texture2D(_ctx.Renderer, 8, 8, Enumerable.Repeat(new byte4(255, 255, 255, 255), 64).ToArray());
        _attached = true;
        _ctx.Log.Info("SampleLayer attached (PageUp/Down to reach it).");
    }

    public override void OnInput(InputState input)
    {
        if (input.WasKeyPressed(GlfwKey.Escape)) App.Exit();
    }

    public override void OnUpdate(double dt) => _t += (float)dt;

    public override void OnRender(in GameTime time)
    {
        var r = _ctx.Renderer;
        r.BeginColorPass(new float4(0.06f, 0.05f, 0.08f, 1f));
        _batcher!.Begin();
        for (int i = 0; i < 64; i++)
        {
            float a = _t * 0.6f + i * MathF.Tau / 64;
            var p = new float2(
                r.Extent.Width * 0.5f + MathF.Cos(a) * 200f - 16,
                r.Extent.Height * 0.5f + MathF.Sin(a) * 200f - 16);
            _batcher.Draw(_tex!, p, new float2(32, 32), _tint);
        }
        _batcher.End();
        r.EndColorPass();
    }

    public override void OnDetach()
    {
        if (!_attached) return;
        _attached = false;
        _batcher?.Dispose();
        _batcher = null;
        _ctx.Log.Info("SampleLayer detached.");
    }
}