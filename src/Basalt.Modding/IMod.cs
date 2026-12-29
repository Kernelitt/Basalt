// src/Basalt.Modding/IMod.cs
using Basalt.Assets;
using Basalt.Audio;
using Basalt.Graphics;
using Brutal.Logging;

namespace Basalt.Modding;

public interface IMod
{
    void OnLoad(ModContext context);
    void OnUnload();
}

public sealed class ModContext : IDisposable
{
    private readonly List<Layer> _layers = [];
    private readonly List<IDisposable> _subscriptions = [];

    public ModInfo Info { get; }
    public GameApp App { get; }
    public VulkanRenderer Renderer { get; }
    public AssetManager Assets { get; }
    public AudioEngine? Audio { get; }
    public EventBus Events { get; }
    public LogCategory Log { get; }
    public string Directory => Info.Directory;

    internal ModContext(ModInfo info, GameApp app, VulkanRenderer renderer,
                        AssetManager assets, AudioEngine? audio, EventBus events)
    {
        Info = info; App = app; Renderer = renderer;
        Assets = assets; Audio = audio; Events = events;
        Log = LogCategory.Make($"Mod.{info.Id}");
    }

    public void AddLayer(Layer layer)
    {
        _layers.Add(layer);
        App.PushLayer(layer);
    }

    public IDisposable Subscribe<T>(Action<T> handler)
    {
        var sub = Events.Subscribe(handler);
        _subscriptions.Add(sub);
        return sub;
    }

    public void Dispose()
    {
        foreach (var s in _subscriptions) s.Dispose();
        _subscriptions.Clear();
        foreach (var l in _layers) App.PopLayer(l);
        _layers.Clear();
    }
}