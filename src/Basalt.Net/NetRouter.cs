// src/Basalt.Net/NetRouter.cs
namespace Basalt.Net;

public unsafe delegate void NetRawHandler(PeerId from, byte* data, int len);

public sealed unsafe class NetRouter
{
    private readonly Dictionary<byte, NetRawHandler> _handlers = new();
    public int Malformed { get; private set; }
    public int Dispatched { get; private set; }

    public void On<T>(Action<PeerId, T> handler) where T : struct, INetMessage<T>
        => _handlers[T.Id] = new Slot<T>(handler).Invoke;

    public void Dispatch(PeerId from, byte id, byte* data, int len)
    {
        if (!_handlers.TryGetValue(id, out var h)) return;
        try { h(from, data, len); Dispatched++; }
        catch (Exception ex)
        {
            Malformed++;
            Logs.Net.Warning($"Malformed message {id} from {from}: {ex.Message}");
        }
    }

    private sealed class Slot<T> where T : struct, INetMessage<T>
    {
        private readonly Action<PeerId, T> _cb;
        public Slot(Action<PeerId, T> cb) => _cb = cb;
        public unsafe void Invoke(PeerId from, byte* data, int len)
        {
            var r = new PacketReader(data, len);
            _cb(from, T.Read(ref r));
        }
    }
}