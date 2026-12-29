// src/Basalt.Net/Packet.cs
using System.Buffers.Binary;
using System.Text;
using Brutal.Numerics;

namespace Basalt.Net;

public sealed class PacketWriter
{
    private byte[] _buf;
    private int _len;

    public PacketWriter(byte messageId, int capacity = 128)
    {
        _buf = new byte[Math.Max(8, capacity)];
        _buf[0] = messageId;
        _len = 1;
    }

    public int Length => _len;
    public ReadOnlySpan<byte> Span => _buf.AsSpan(0, _len);

    private void Ensure(int n)
    {
        if (_len + n <= _buf.Length) return;
        Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _len + n));
    }

    public PacketWriter Byte(byte v) { Ensure(1); _buf[_len++] = v; return this; }
    public PacketWriter Bool(bool v) => Byte(v ? (byte)1 : (byte)0);
    public PacketWriter I16(short v) { Ensure(2); BinaryPrimitives.WriteInt16LittleEndian(_buf.AsSpan(_len), v); _len += 2; return this; }
    public PacketWriter U16(ushort v) { Ensure(2); BinaryPrimitives.WriteUInt16LittleEndian(_buf.AsSpan(_len), v); _len += 2; return this; }
    public PacketWriter I32(int v) { Ensure(4); BinaryPrimitives.WriteInt32LittleEndian(_buf.AsSpan(_len), v); _len += 4; return this; }
    public PacketWriter U32(uint v) { Ensure(4); BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(_len), v); _len += 4; return this; }
    public PacketWriter F32(float v) { Ensure(4); BinaryPrimitives.WriteSingleLittleEndian(_buf.AsSpan(_len), v); _len += 4; return this; }
    public PacketWriter Vec2(float2 v) => F32(v.X).F32(v.Y);
    public PacketWriter Bytes(ReadOnlySpan<byte> d) { Ensure(d.Length); d.CopyTo(_buf.AsSpan(_len)); _len += d.Length; return this; }

    public PacketWriter Str(string s)
    {
        int n = Encoding.UTF8.GetByteCount(s);
        U16((ushort)n);
        Ensure(n);
        Encoding.UTF8.GetBytes(s, _buf.AsSpan(_len));
        _len += n;
        return this;
    }
}

public unsafe struct PacketReader
{
    private readonly byte* _p;
    private readonly int _len;
    private int _pos;

    public PacketReader(byte* data, int length) { _p = data; _len = length; _pos = 0; }
    public readonly int Remaining => _len - _pos;

    private void Need(int n)
    {
        if (_pos + n > _len) throw new InvalidDataException("Malformed packet: truncated");
    }

    public byte Byte() { Need(1); return _p[_pos++]; }
    public bool Bool() => Byte() != 0;
    public short I16() { Need(2); var v = BinaryPrimitives.ReadInt16LittleEndian(new ReadOnlySpan<byte>(_p + _pos, 2)); _pos += 2; return v; }
    public ushort U16() { Need(2); var v = BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(_p + _pos, 2)); _pos += 2; return v; }
    public int I32() { Need(4); var v = BinaryPrimitives.ReadInt32LittleEndian(new ReadOnlySpan<byte>(_p + _pos, 4)); _pos += 4; return v; }
    public uint U32() { Need(4); var v = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(_p + _pos, 4)); _pos += 4; return v; }
    public float F32() { Need(4); var v = BinaryPrimitives.ReadSingleLittleEndian(new ReadOnlySpan<byte>(_p + _pos, 4)); _pos += 4; return v; }
    public float2 Vec2() { float x = F32(); float y = F32(); return new float2(x, y); }

    public string Str()
    {
        int n = U16();
        Need(n);
        var s = Encoding.UTF8.GetString(_p + _pos, n);
        _pos += n;
        return s;
    }
}