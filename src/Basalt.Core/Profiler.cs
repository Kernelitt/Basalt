// src/Basalt.Core/Profiler.cs
using System.Diagnostics;

namespace Basalt;

public sealed class Profiler
{
    public struct Entry
    {
        public string Name;
        public double Ms;
    }

    private readonly Dictionary<string, double> _topLevelMs = new();
    private readonly Stack<(string Name, long Start)> _openScopes = new();
    private readonly List<Entry> _entries = [];
    private readonly double _tickToMs = 1000.0 / Stopwatch.Frequency;
    public static Profiler Global { get; } = new();
    private long _frameStart;

    public IReadOnlyList<Entry> LastFrame => _entries;
    public double LastFrameMs { get; private set; }

    public void BeginFrame()
    {
        _openScopes.Clear();
        _topLevelMs.Clear();
        _frameStart = Stopwatch.GetTimestamp();
    }

    public ScopeHandle Scope(string name)
    {
        _openScopes.Push((name, Stopwatch.GetTimestamp()));
        return new ScopeHandle(this);
    }

    private void CloseScope(long end)
    {
        if (_openScopes.Count == 0) return;
        var (name, start) = _openScopes.Pop();
        double ms = (end - start) * _tickToMs;
        if (_openScopes.Count == 0)
        {
            _topLevelMs.TryGetValue(name, out var acc);
            _topLevelMs[name] = acc + ms;
        }
    }

    public void EndFrame()
    {
        long end = Stopwatch.GetTimestamp();
        LastFrameMs = (end - _frameStart) * _tickToMs;
        _entries.Clear();
        double accounted = 0;
        foreach (var kv in _topLevelMs)
        {
            _entries.Add(new Entry { Name = kv.Key, Ms = kv.Value });
            accounted += kv.Value;
        }
        double other = LastFrameMs - accounted;
        if (other > 0.001)
            _entries.Add(new Entry { Name = "Other", Ms = other });
    }

    public readonly struct ScopeHandle : IDisposable
    {
        private readonly Profiler _profiler;
        internal ScopeHandle(Profiler profiler) => _profiler = profiler;
        public void Dispose() => _profiler.CloseScope(Stopwatch.GetTimestamp());
    }
}