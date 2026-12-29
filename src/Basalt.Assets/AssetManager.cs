// src/Basalt.Assets/AssetManager.cs
using System.Collections.Concurrent;
using Basalt.Audio;
using Basalt.Graphics;

namespace Basalt.Assets;

public readonly struct AssetHandle<T> : IDisposable where T : class
{
    private readonly AssetManager _m;
    private readonly AssetId _id;
    public T Value { get; }
    internal AssetHandle(AssetManager m, AssetId id, T value) { _m = m; _id = id; Value = value; }
    public void Dispose() => _m.Release(_id);
}

public readonly record struct AssetStats(int Total, int Loaded, int Failed, long Bytes,
                                         int Textures, int Sounds, int Models);

public sealed class AssetManager : IDisposable
{
    private sealed class Entry
    {
        public AssetId Id;
        public string Path = "";
        public long SizeBytes;
        public object? Asset;
        public int RefCount;
        public bool Failed;
        public int MountPriority;
    }

    private sealed record MountRecord(string Root, int Priority)
    {
        public FileSystemWatcher? Watcher { get; set; }
    }

    private static readonly HashSet<string> TextExt = new(StringComparer.OrdinalIgnoreCase)
        { ".json", ".txt", ".xml", ".csv", ".md", ".ini", ".vert", ".frag", ".glsl", ".comp" };

    private readonly VulkanRenderer _renderer;
    private readonly AudioEngine? _audio;
    private readonly List<MountRecord> _mounts = [];
    private readonly Dictionary<AssetId, Entry> _catalog = new();
    private readonly ConcurrentQueue<string> _changed = new();
    private readonly List<FileSystemWatcher> _watchers = [];

    public bool IncludeFoldersInId { get; set; }
    public bool HotReload { get; set; } = true;
    public IReadOnlyCollection<AssetId> Ids => _catalog.Keys;
    public event Action<AssetId>? AssetReloaded;

    public AssetManager(VulkanRenderer renderer, AudioEngine? audio = null)
    {
        _renderer = renderer;
        _audio = audio;
    }

    public void Mount(string directory, int priority = 0)
    {
        var root = Path.GetFullPath(directory);
        Directory.CreateDirectory(root);
        _mounts.Add(new MountRecord(root, priority));
        _mounts.Sort((a, b) => a.Priority.CompareTo(b.Priority));
        Logs.Assets.Info($"Mounted '{root}' (priority {priority})");

        if (!HotReload) return;
        var w = new FileSystemWatcher(root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            EnableRaisingEvents = true,
        };
        w.Changed += (_, e) => _changed.Enqueue(e.FullPath);
        w.Created += (_, e) => _changed.Enqueue(e.FullPath);
        w.Deleted += (_, e) => _changed.Enqueue(e.FullPath);
        w.Renamed += (_, e) => { _changed.Enqueue(e.OldFullPath); _changed.Enqueue(e.FullPath); };
        _watchers.Add(w);
    }

    public void Scan()
    {
        var old = new Dictionary<AssetId, Entry>(_catalog);
        _catalog.Clear();

        foreach (var mount in _mounts)
            foreach (var path in Directory.EnumerateFiles(mount.Root, "*", SearchOption.AllDirectories))
            {
                var id = AssetId.FromPath(path, IncludeFoldersInId, mount.Root);
                old.TryGetValue(id, out var prev);
                if (_catalog.TryGetValue(id, out var cur))
                {
                    if (cur.MountPriority == mount.Priority)
                    {
                        Logs.Assets.Warning($"ID collision '{id}' — оставлен первый. Включи IncludeFoldersInId.");
                        continue;
                    }
                    Logs.Assets.Debug($"Override '{id}' ← {Path.GetFileName(path)} (priority {mount.Priority})");
                    if (cur.Asset is not null) DisposeAsset(cur);
                }

                _catalog[id] = new Entry
                {
                    Id = id,
                    Path = path,
                    SizeBytes = new FileInfo(path).Length,
                    MountPriority = mount.Priority,
                    Asset = prev?.Asset,
                    RefCount = prev?.RefCount ?? 0,
                };
                old.Remove(id);
            }

        foreach (var gone in old.Values) DisposeAsset(gone);
        Logs.Assets.Info($"Catalog: {_catalog.Count} assets from {_mounts.Count} mount(s)");
    }
    public void Unmount(string directory)
    {
        var root = Path.GetFullPath(directory);
        var mount = _mounts.FirstOrDefault(m => string.Equals(m.Root, root, StringComparison.OrdinalIgnoreCase));
        if (mount is null) return;
        mount.Watcher?.Dispose();
        _mounts.Remove(mount);
        Scan();
        Logs.Assets.Info($"Unmounted '{root}'");
    }
    public bool Contains(AssetId id) => _catalog.ContainsKey(id);
    public string? ResolvePath(AssetId id) => _catalog.TryGetValue(id, out var e) ? e.Path : null;
    public AssetType TypeOf(AssetId id) => _catalog.TryGetValue(id, out var e) ? e.Id.Type : AssetType.Unknown;
    public int RefCountOf(AssetId id) => _catalog.TryGetValue(id, out var e) ? e.RefCount : 0;
    public bool IsLoaded(AssetId id) => _catalog.TryGetValue(id, out var e) && e.Asset is not null;

    public T Get<T>(AssetId id) where T : class
    {
        var e = Require(id);
        if (e.Asset is null && !e.Failed) Load(e);
        if (e.Asset is T ok) return ok;
        if (e.Asset is null)
            throw new InvalidOperationException($"Asset '{id}' failed to load (see log).");
        throw new InvalidOperationException($"Asset '{id}' is {e.Asset.GetType().Name}, not {typeof(T).Name}.");
    }

    public bool TryGet<T>(AssetId id, out T? asset) where T : class
    {
        try { asset = Get<T>(id); return true; }
        catch (Exception ex) { Logs.Assets.Debug($"TryGet '{id}': {ex.Message}"); asset = null; return false; }
    }

    public AssetHandle<T> Acquire<T>(AssetId id) where T : class
    {
        var value = Get<T>(id);
        Require(id).RefCount++;
        return new AssetHandle<T>(this, id, value);
    }

    public void Release(AssetId id)
    {
        if (_catalog.TryGetValue(id, out var e) && e.RefCount > 0) e.RefCount--;
    }

    public void LoadAll()
    {
        foreach (var e in _catalog.Values)
            if (e.Asset is null && !e.Failed) Load(e);
    }

    private Entry Require(AssetId id) =>
        _catalog.TryGetValue(id, out var e) ? e : throw new KeyNotFoundException($"Unknown asset '{id}'.");

    private void Load(Entry e)
    {
        try
        {
            e.Asset = e.Id.Type switch
            {
                AssetType.Texture => Texture2D.FromFile(_renderer, e.Path),
                AssetType.Model => new GltfModel(_renderer, e.Path),
                AssetType.Sound => LoadSound(e.Path),
                _ => LoadRaw(e.Path),
            };
            e.Failed = false;
            Logs.Assets.Debug($"Loaded {e.Id} ({e.SizeBytes / 1024.0:F1} KB)");
        }
        catch (Exception ex)
        {
            e.Failed = true;
            e.Asset = null;
            Logs.Assets.Error($"Failed to load '{e.Id}' from '{e.Path}': {ex.Message}");
        }
    }

    private object LoadSound(string path)
    {
        if (_audio is null)
            throw new InvalidOperationException("AudioEngine не передан в AssetManager — звуки недоступны.");
        if (!string.Equals(Path.GetExtension(path), ".wav", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Пока поддержан только WAV (OGG/MP3 — позже).");
        return AudioClip.FromWav(path);
    }

    private static object LoadRaw(string path) =>
        TextExt.Contains(Path.GetExtension(path))
            ? new TextAsset { Path = path, Text = File.ReadAllText(path) }
            : new BinaryAsset { Path = path, Bytes = File.ReadAllBytes(path) };

    public void Unload(AssetId id)
    {
        if (!_catalog.TryGetValue(id, out var e)) return;
        if (e.RefCount > 0) Logs.Assets.Warning($"Unload '{id}' при RefCount={e.RefCount} — держатели получат мёртвый ресурс.");
        DisposeAsset(e);
    }

    public int UnloadUnused()
    {
        int n = 0;
        foreach (var e in _catalog.Values)
            if (e is { RefCount: 0, Asset: not null }) { DisposeAsset(e); n++; }
        if (n > 0) Logs.Assets.Info($"Unloaded {n} unused assets");
        return n;
    }

    private static void DisposeAsset(Entry e)
    {
        if (e.Asset is IDisposable d) d.Dispose();
        e.Asset = null;
        e.Failed = false;
    }

    public void Update()
    {
        if (_changed.IsEmpty) return;

        var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (_changed.TryDequeue(out var p)) touched.Add(p);

        bool catalogDirty = false;
        foreach (var path in touched)
        {
            if (!File.Exists(path))
            {
                var gone = _catalog.Values.FirstOrDefault(x =>
                    string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
                if (gone is null) continue;
                DisposeAsset(gone);
                _catalog.Remove(gone.Id);
                catalogDirty = true;
                Logs.Assets.Info($"Removed {gone.Id}");
                continue;
            }

            var entry = _catalog.Values.FirstOrDefault(x =>
                string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
            if (entry is null) { catalogDirty = true; continue; } 

            entry.SizeBytes = new FileInfo(path).Length;
            if (entry.Asset is null) continue;  

            DisposeAsset(entry);
            Load(entry);
            if (entry.Asset is not null)
            {
                Logs.Assets.Info($"Hot-reloaded {entry.Id}");
                AssetReloaded?.Invoke(entry.Id);
            }
        }

        if (catalogDirty) Scan();
    }

    public AssetStats Stats
    {
        get
        {
            int loaded = 0, failed = 0, tex = 0, snd = 0, mdl = 0;
            long bytes = 0;
            foreach (var e in _catalog.Values)
            {
                if (e.Asset is not null) { loaded++; bytes += e.SizeBytes; }
                if (e.Failed) failed++;
                switch (e.Id.Type)
                {
                    case AssetType.Texture: tex++; break;
                    case AssetType.Sound: snd++; break;
                    case AssetType.Model: mdl++; break;
                }
            }
            return new AssetStats(_catalog.Count, loaded, failed, bytes, tex, snd, mdl);
        }
    }

    public void Dispose()
    {
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
        foreach (var e in _catalog.Values) DisposeAsset(e);
        _catalog.Clear();
        Logs.Assets.Info("AssetManager disposed");
    }
}