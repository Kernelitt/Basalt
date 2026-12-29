// src/Basalt.Net/Messages.cs
using Brutal.Numerics;
using Brutal.RakNetApi;

namespace Basalt.Net;

public interface INetMessage<TSelf> where TSelf : struct, INetMessage<TSelf>
{
    static abstract byte Id { get; }
    void Write(PacketWriter w);
    static abstract TSelf Read(ref PacketReader r);
}

internal static class MsgId
{
    private const byte B = (byte)DefaultMessageIDTypes.UserPacketEnum;
    public const byte Welcome = B;
    public const byte Join = (byte)(B + 1);
    public const byte Leave = (byte)(B + 2);
    public const byte State = (byte)(B + 3);
    public const byte Chat = (byte)(B + 4);
}

public readonly record struct Welcome(ushort YourEntity) : INetMessage<Welcome>
{
    public static byte Id => MsgId.Welcome;
    public void Write(PacketWriter w) => w.U16(YourEntity);
    public static Welcome Read(ref PacketReader r) => new(r.U16());
}

public readonly record struct PlayerJoin(ushort Entity) : INetMessage<PlayerJoin>
{
    public static byte Id => MsgId.Join;
    public void Write(PacketWriter w) => w.U16(Entity);
    public static PlayerJoin Read(ref PacketReader r) => new(r.U16());
}

public readonly record struct PlayerLeave(ushort Entity) : INetMessage<PlayerLeave>
{
    public static byte Id => MsgId.Leave;
    public void Write(PacketWriter w) => w.U16(Entity);
    public static PlayerLeave Read(ref PacketReader r) => new(r.U16());
}

public readonly record struct PlayerState(ushort Entity, float2 Pos, uint Seq) : INetMessage<PlayerState>
{
    public static byte Id => MsgId.State;
    public void Write(PacketWriter w) { w.U16(Entity); w.Vec2(Pos); w.U32(Seq); }
    public static PlayerState Read(ref PacketReader r) => new(r.U16(), r.Vec2(), r.U32());
}

public readonly record struct ChatMessage(ushort Entity, string Text) : INetMessage<ChatMessage>
{
    public static byte Id => MsgId.Chat;
    public void Write(PacketWriter w) { w.U16(Entity); w.Str(Text); }
    public static ChatMessage Read(ref PacketReader r) => new(r.U16(), r.Str());
}