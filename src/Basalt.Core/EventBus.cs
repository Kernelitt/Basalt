// src/Basalt.Core/EventBus.cs
namespace Basalt;

public sealed class EventBus
{
    private readonly Dictionary<Type, List<Delegate>> _handlers = new();

    public IDisposable Subscribe<T>(Action<T> handler)
    {
        if (!_handlers.TryGetValue(typeof(T), out var list))
            _handlers[typeof(T)] = list = [];
        list.Add(handler);
        return new Subscription(this, typeof(T), handler);
    }

    public void Publish<T>(T message)
    {
        if (!_handlers.TryGetValue(typeof(T), out var list) || list.Count == 0) return;
        foreach (var d in list.ToArray()) ((Action<T>)d)(message);
    }

    public void Clear() => _handlers.Clear();

    private sealed class Subscription(EventBus bus, Type type, Delegate handler) : IDisposable
    {
        public void Dispose()
        {
            if (bus._handlers.TryGetValue(type, out var list)) list.Remove(handler);
        }
    }
}