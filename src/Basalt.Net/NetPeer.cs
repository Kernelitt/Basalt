// src/Basalt.Net/NetPeer.cs
using System.Text;
using Brutal.RakNetApi;

namespace Basalt.Net;

public enum NetRole { Offline, Server, Client }

public readonly record struct PeerId(ushort Index)
{
    public override string ToString() => $"#{Index}";
}

public unsafe delegate void NetMessageHandler(PeerId from, byte messageId, byte* payload, int payloadLength);

public sealed unsafe class NetPeer : IDisposable
{
    private RakPeerInstance? _peer;
    private readonly Dictionary<ushort, SystemAddress> _peers = [];
    private SystemAddress _server;

    public NetRole Role { get; private set; }
    public ushort Port { get; private set; }
    public int ConnectionCount => _peer is null ? 0 : _peer.Value.NumberOfConnections();
    public bool IsOnline => Role != NetRole.Offline;
    public IReadOnlyCollection<ushort> PeerIds => _peers.Keys;

    public event Action<PeerId>? Connected;
    public event Action<PeerId>? Disconnected;
    public event Action<NetError>? Failed;
    public event NetMessageHandler? Message;
    public NetRouter Router { get; } = new();
    public long PacketsIn { get; private set; }
    public long PacketsOut { get; private set; }
    public long BytesIn { get; private set; }
    public long BytesOut { get; private set; }

    public NetError Host(ushort port, int maxClients = 8, string? password = null)
    {
        Stop();
        _peer = RakNetLibrary.CreateInstance();
        var sock = new SocketDescriptor(port);
        var err = NetErrorText.From(_peer.Value.Startup((uint)(maxClients + 1), new Span<SocketDescriptor>(ref sock)));
        if (err != NetError.None) { Stop(); return err; }

        _peer.Value.SetMaximumIncomingConnections((ushort)maxClients);
        if (!string.IsNullOrEmpty(password)) _peer.Value.SetIncomingPassword(Encoding.UTF8.GetBytes(password));
        Role = NetRole.Server;
        Port = port;
        Logs.Net.Info($"Server listening on {port}, max {maxClients} clients");
        return NetError.None;
    }

    public NetError Join(string host, ushort port, string? password = null)
    {
        Stop();
        _peer = RakNetLibrary.CreateInstance();
        var sock = new SocketDescriptor(0);
        var err = NetErrorText.From(_peer.Value.Startup(1, new Span<SocketDescriptor>(ref sock)));
        if (err != NetError.None) { Stop(); return err; }

        Role = NetRole.Client;
        Port = port;

        var hostBytes = new byte[Encoding.UTF8.GetByteCount(host) + 1];
        Encoding.UTF8.GetBytes(host, hostBytes);
        var pwd = string.IsNullOrEmpty(password) ? default : Encoding.UTF8.GetBytes(password);

        var attempt = _peer.Value.Connect(hostBytes, port, pwd, null);
        err = NetErrorText.From(attempt);
        if (err != NetError.None) { Stop(); return err; }

        Logs.Net.Info($"Connecting to {host}:{port}…");
        return NetError.None;
    }

    public void Stop()
    {
        if (_peer is null) return;
        _peer.Value.Shutdown(300);
        _peer.Value.Dispose();
        _peer = null;
        _peers.Clear();
        _server = default;
        Role = NetRole.Offline;
    }

    public void Send<T>(PeerId to, T msg, bool reliable = true) where T : struct, INetMessage<T>
    {
        var w = new PacketWriter(T.Id);
        msg.Write(w);
        Send(to, w, reliable);
    }

    public void SendToServer<T>(T msg, bool reliable = true) where T : struct, INetMessage<T>
    {
        var w = new PacketWriter(T.Id);
        msg.Write(w);
        SendToServer(w, reliable);
    }

    public void Broadcast<T>(T msg, bool reliable = true, PeerId? except = null) where T : struct, INetMessage<T>
    {
        var w = new PacketWriter(T.Id);
        msg.Write(w);
        Broadcast(w, reliable, except);
    }


    public void Send(PeerId to, PacketWriter w, bool reliable = true)
    {
        if (_peer is null || !_peers.TryGetValue(to.Index, out var addr)) return;
        PacketsOut++; BytesOut += w.Length;
        _peer?.Send(w.Span, Prio(reliable), Reliability(reliable), 0, new AddressOrGUID(addr), false);
    }

    public void SendToServer(PacketWriter w, bool reliable = true)
    {
        if (_peer is null || Role != NetRole.Client) return;
        PacketsOut++; BytesOut += w.Length;
        _peer?.Send(w.Span, Prio(reliable), Reliability(reliable), 0, new AddressOrGUID(_server), false);
    }

    public void Broadcast(PacketWriter w, bool reliable = true, PeerId? except = null)
    {
        if (_peer is null) return;
        var skip = except.HasValue && _peers.TryGetValue(except.Value.Index, out var a) ? a : default;
        PacketsOut++; BytesOut += w.Length;
        _peer?.Send(w.Span, Prio(reliable), Reliability(reliable), 0, new AddressOrGUID(skip), true);
    }

    private static PacketPriority Prio(bool reliable) =>
        reliable ? PacketPriority.HighPriority : PacketPriority.MediumPriority;
    private static PacketReliability Reliability(bool reliable) =>
        reliable ? PacketReliability.ReliableOrdered : PacketReliability.UnreliableSequenced;

    public int Ping(PeerId id) =>   
        _peer is not null && _peers.TryGetValue(id.Index, out var a) ? _peer.Value.GetAveragePing(new AddressOrGUID(a)) : -1;

    public void Simulate(float packetLoss, ushort minExtraPing, ushort variance) =>
        _peer?.ApplyNetworkSimulator(packetLoss, minExtraPing, variance);

    public void Kick(PeerId id)
    {
        if (_peer is not null && _peers.TryGetValue(id.Index, out var a))
            _peer.Value.CloseConnection(new AddressOrGUID(a), true);
    }

    public void Update()
    {
        if (_peer is null) return;
        for (var p = _peer.Value.Receive(); p != null; p = _peer.Value.Receive())
        {
            try { Dispatch(p); }
            catch (Exception ex) { Logs.Net.Error($"Packet handler: {ex.Message}"); }
            finally { _peer.Value.DeallocatePacket(p); }
        }
    }

    private void Dispatch(Packet* p)
    {
        if (p->Length == 0) return;
        PacketsIn++; BytesIn += p->Length;
        var addr = p->SystemAddress;
        var id = new PeerId(addr.SystemIndex);

        switch ((DefaultMessageIDTypes)p->Data[0])
        {
            case DefaultMessageIDTypes.ConnectionRequestAccepted:
                _server = addr;
                _peers[addr.SystemIndex] = addr;
                Logs.Net.Info($"Connected to server (port {addr.DebugPort})");
                Connected?.Invoke(id);
                return;

            case DefaultMessageIDTypes.NewIncomingConnection:
                _peers[addr.SystemIndex] = addr;
                Logs.Net.Info($"Client {id} joined (port {addr.DebugPort})");
                Connected?.Invoke(id);
                return;

            case DefaultMessageIDTypes.DisconnectionNotification:
            case DefaultMessageIDTypes.ConnectionLost:
                _peers.Remove(addr.SystemIndex);
                Logs.Net.Info($"Peer {id} left ({(DefaultMessageIDTypes)p->Data[0]})");
                Disconnected?.Invoke(id);
                return;

            case DefaultMessageIDTypes.ConnectionAttemptFailed: Fail(NetError.ConnectionFailed); return;
            case DefaultMessageIDTypes.NoFreeIncomingConnections: Fail(NetError.ServerFull); return;
            case DefaultMessageIDTypes.AlreadyConnected: Fail(NetError.AlreadyConnected); return;
            case DefaultMessageIDTypes.ConnectionBanned: Fail(NetError.Banned); return;
            case DefaultMessageIDTypes.InvalidPassword: Fail(NetError.WrongPassword); return;
            case DefaultMessageIDTypes.IncompatibleProtocolVersion: Fail(NetError.ProtocolMismatch); return;
            case DefaultMessageIDTypes.IpRecentlyConnected: Fail(NetError.IpThrottled); return;
        }

        if (p->Data[0] >= (byte)DefaultMessageIDTypes.UserPacketEnum)
        {
            Router.Dispatch(id, p->Data[0], p->Data + 1, (int)p->Length - 1);
            Message?.Invoke(id, p->Data[0], p->Data + 1, (int)p->Length - 1);
        }
    }

    private void Fail(NetError e)
    {
        Logs.Net.Warning($"Net error: {e.Describe()}");
        Failed?.Invoke(e);
    }

    public void Dispose() => Stop();
}