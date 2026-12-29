// src/Basalt.Net/RemoteBody.cs
using Brutal.Numerics;

namespace Basalt.Net;

public sealed class RemoteBody
{
    private struct Snap { public double Time; public float3 Pos; public floatQuat Rot; }

    private const int Cap = 12;
    private const double MaxAhead = 0.1;
    private readonly Snap[] _buf = new Snap[Cap];
    private int _head, _count;

    public ushort Id { get; }
    public float3 Position { get; private set; }
    public floatQuat Rotation { get; private set; } = floatQuat.Identity;
    public bool Extrapolating { get; private set; }
    public int Buffered => _count;
    public uint LastTick { get; private set; }

    public RemoteBody(ushort id) => Id = id;

    private Snap At(int k) => _buf[(_head - _count + k + Cap * 2) % Cap];

    public void Push(double arrival, float3 p, floatQuat q, uint tick)
    {
        if (_count > 0 && tick <= LastTick) return;  
        _buf[_head] = new Snap { Time = arrival, Pos = p, Rot = q };
        _head = (_head + 1) % Cap;
        if (_count < Cap) _count++;
        LastTick = tick;
        if (_count == 1) { Position = p; Rotation = q; }
    }

    public void Sample(double renderTime)
    {
        if (_count == 0) return;
        var oldest = At(0);
        var newest = At(_count - 1);

        if (_count == 1 || renderTime <= oldest.Time)
        {
            Position = oldest.Pos; Rotation = oldest.Rot; Extrapolating = false; return;
        }

        if (renderTime >= newest.Time)
        {
            var prev = At(_count - 2);
            double span = newest.Time - prev.Time;
            float ahead = (float)Math.Min(renderTime - newest.Time, MaxAhead);
            float k = span > 1e-6 ? 1f + ahead / (float)span : 1f;
            Position = Lerp(prev.Pos, newest.Pos, k);
            Rotation = newest.Rot;
            Extrapolating = true;
            return;
        }

        for (int i = 0; i < _count - 1; i++)
        {
            var a = At(i);
            var b = At(i + 1);
            if (renderTime < a.Time || renderTime > b.Time) continue;
            float u = (float)((renderTime - a.Time) / (b.Time - a.Time));
            Position = Lerp(a.Pos, b.Pos, u);
            Rotation = Nlerp(a.Rot, b.Rot, u);
            Extrapolating = false;
            return;
        }
        Position = newest.Pos; Rotation = newest.Rot;
    }

    private static float3 Lerp(float3 a, float3 b, float t) =>
        new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t);

    private static floatQuat Nlerp(floatQuat a, floatQuat b, float t)
    {
        float dot = a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;
        float s = dot < 0 ? -1f : 1f;
        float x = a.X + (b.X * s - a.X) * t;
        float y = a.Y + (b.Y * s - a.Y) * t;
        float z = a.Z + (b.Z * s - a.Z) * t;
        float w = a.W + (b.W * s - a.W) * t;
        float len = MathF.Sqrt(x * x + y * y + z * z + w * w);
        return len > 1e-8f ? new floatQuat(x / len, y / len, z / len, w / len) : floatQuat.Identity;
    }
}