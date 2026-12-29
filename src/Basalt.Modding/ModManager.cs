// src/Basalt.Modding/ModManager.cs
using System.Reflection;
using Basalt.Assets;
using Basalt.Audio;
using Basalt.Graphics;

namespace Basalt.Modding;

public sealed class ModManager : IDisposable
{
    private sealed record Loaded(ModInfo Info, ModLoadContext? Alc, IMod? Instance, ModContext? Context, string? ContentDir);

    private readonly GameApp _app;
    private readonly VulkanRenderer _renderer;
    private readonly AssetManager _assets;
    private readonly AudioEngine? _audio;
    private readonly List<Loaded> _loaded = [];

    public EventBus Events { get; } = new();
    public string ModsDirectory { get; set; } = Path.Combine(AppContext.BaseDirectory, "mods");
    public IReadOnlyList<ModInfo> Mods => [.. _loaded.Select(l => l.Info)];

    public ModManager(GameApp app, VulkanRenderer renderer, AssetManager assets, AudioEngine? audio = null)
    {
        _app = app; _renderer = renderer; _assets = assets; _audio = audio;
    }

    public void DiscoverAndLoad()
    {
        if (!Directory.Exists(ModsDirectory))
        {
            Directory.CreateDirectory(ModsDirectory);
            Logs.Engine.Info($"Mods directory created: {ModsDirectory}");
            return;
        }

        var found = new List<ModInfo>();
        foreach (var dir in Directory.EnumerateDirectories(ModsDirectory))
        {
            var manifest = Path.Combine(dir, "mod.json");
            if (!File.Exists(manifest)) continue;
            try
            {
                if (ModInfo.Read(manifest) is { } info) found.Add(info);
                else Logs.Engine.Warning($"Bad manifest: {manifest}");
            }
            catch (Exception ex) { Logs.Engine.Error($"Manifest '{manifest}': {ex.Message}"); }
        }

        var order = Resolve(found);

        var staged = new List<Loaded>();
        foreach (var info in order)
        {
            try
            {
                ModLoadContext? alc = null;
                IMod? instance = null;
                if (!info.ContentOnly)
                {
                    var entryPath = Path.Combine(info.Directory, info.Entry!);
                    if (!File.Exists(entryPath))
                    { Logs.Engine.Error($"Mod '{info.Id}': entry '{info.Entry}' not found"); continue; }

                    alc = new ModLoadContext(info.Id, entryPath);
                    var asm = alc.LoadFromAssemblyPath(entryPath);
                    var type = info.EntryType is not null
                        ? asm.GetType(info.EntryType)
                        : asm.GetTypes().FirstOrDefault(static t =>
                            typeof(IMod).IsAssignableFrom(t) && !t.IsAbstract &&
                            t.GetConstructor(Type.EmptyTypes) is not null);

                    if (type is null)
                    { Logs.Engine.Error($"Mod '{info.Id}': no public IMod with parameterless ctor"); alc.Unload(); continue; }

                    instance = Activator.CreateInstance(type)! as IMod;
                }

                string? contentDir = null;
                if (info.Content is not null)
                {
                    var cd = Path.Combine(info.Directory, info.Content);
                    if (Directory.Exists(cd))
                    {
                        _assets.Mount(cd, info.AssetsPriority);
                        contentDir = cd;
                    }
                    else Logs.Engine.Warning($"Mod '{info.Id}': content dir '{cd}' missing");
                }

                var ctx = new ModContext(info, _app, _renderer, _assets, _audio, Events);
                staged.Add(new Loaded(info, alc, instance, ctx, contentDir));
            }
            catch (Exception ex) { Logs.Engine.Error($"Mod '{info.Id}' load failed: {ex}"); }
        }

        _assets.Scan();

        foreach (var l in staged)
        {
            try
            {
                l.Instance?.OnLoad(l.Context!);
                _loaded.Add(l);
                Logs.Engine.Info($"Mod loaded: {l.Info.Id} v{l.Info.Version}{(l.Info.ContentOnly ? " (content-only)" : "")}");
                Events.Publish(new ModLoaded(l.Info.Id));
            }
            catch (Exception ex)
            {
                Logs.Engine.Error($"Mod '{l.Info.Id}' OnLoad threw: {ex}");
                l.Context?.Dispose();
                if (l.ContentDir is not null) _assets.Unmount(l.ContentDir);
                l.Alc?.Unload();
            }
        }

        Logs.Engine.Info($"Mods: {_loaded.Count}/{found.Count} loaded");
    }

    public bool Unload(string id)
    {
        var l = _loaded.FirstOrDefault(x => x.Info.Id == id);
        if (l is null) return false;

        try { l.Instance?.OnUnload(); }
        catch (Exception ex) { Logs.Engine.Error($"Mod '{id}' OnUnload threw: {ex.Message}"); }

        l.Context?.Dispose();  
        if (l.ContentDir is not null) _assets.Unmount(l.ContentDir);
        _loaded.Remove(l);
        l.Alc?.Unload();

        for (int i = 0; i < 2; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Logs.Engine.Info($"Mod unloaded: {id}");
        return true;
    }

    private static List<ModInfo> Resolve(List<ModInfo> mods)
    {
        var byId = mods.GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First());

        while (true)
        {
            var bad = byId.Values.Where(m => m.Dependencies.Any(d => !byId.ContainsKey(d))).ToList();
            if (bad.Count == 0) break;
            foreach (var m in bad)
            {
                Logs.Engine.Error($"Mod '{m.Id}' skipped: missing dependency '{m.Dependencies.First(d => !byId.ContainsKey(d))}'");
                byId.Remove(m.Id);
            }
        }

        var result = new List<ModInfo>();
        var state = new Dictionary<string, int>();  // 1 = in process, 2 = ready
        foreach (var m in byId.Values) Visit(m);
        return result;

        void Visit(ModInfo m)
        {
            if (state.TryGetValue(m.Id, out var s))
            {
                if (s == 1) Logs.Engine.Error($"Dependency cycle at '{m.Id}' — порядок может быть неверным");
                return;
            }
            state[m.Id] = 1;
            foreach (var dep in m.Dependencies.Concat(m.LoadAfter))
                if (byId.TryGetValue(dep, out var d)) Visit(d);
            state[m.Id] = 2;
            result.Add(m);
        }
    }

    public void Dispose()
    {
        for (int i = _loaded.Count - 1; i >= 0; i--) Unload(_loaded[i].Info.Id);
        Events.Clear();
    }
}

public readonly record struct ModLoaded(string Id);