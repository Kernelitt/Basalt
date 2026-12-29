// src/Basalt.Net/RemoteEntity.cs
using Brutal.Numerics;

namespace Basalt.Net;

public sealed class RemoteEntity
{
    private struct Snap { public double Time; public float2 Pos; }

    private const int Cap = 16;
    private const double MaxAhead = 0.1; 

    private readonly Snap[] _buf = new Snap[Cap];
    private int _head, _count;

    public ushort Id { get; }
    public float2 Rendered { get; private set; }
    public bool Extrapolating { get; private set; }
    public int Buffered => _count;
    public uint LastSeq { get; private set; }

    public RemoteEntity(ushort id) => Id = id;

    private Snap At(int k) => _buf[(_head - _count + k + Cap * 2) % Cap];

    public void Push(double arrivalTime, float2 pos, uint seq)
    {
        if (_count > 0 && arrivalTime <= At(_count - 1).Time) return; 
        _buf[_head] = new Snap { Time = arrivalTime, Pos = pos };
        _head = (_head + 1) % Cap;
        if (_count < Cap) _count++;
        LastSeq = seq;
    }

    public float2 Sample(double renderTime)
    {
        if (_count == 0) return Rendered;
        var oldest = At(0);
        var newest = At(_count - 1);

        if (_count == 1 || renderTime <= oldest.Time)
        {
            Extrapolating = false;
            return Rendered = oldest.Pos;
        }

        if (renderTime >= newest.Time)
        {
            var prev = At(_count - 2);
            double span = newest.Time - prev.Time;
            float ahead = (float)Math.Min(renderTime - newest.Time, MaxAhead);
            if (span > 1e-6)
            {
                float k = ahead / (float)span;
                Rendered = new float2(
                    newest.Pos.X + (newest.Pos.X - prev.Pos.X) * k,
                    newest.Pos.Y + (newest.Pos.Y - prev.Pos.Y) * k);
            }
            else Rendered = newest.Pos;
            Extrapolating = true;
            return Rendered;
        }

        for (int k = 0; k < _count - 1; k++)
        {
            var a = At(k);
            var b = At(k + 1);
            if (renderTime < a.Time || renderTime > b.Time) continue;
            float u = (float)((renderTime - a.Time) / (b.Time - a.Time));
            Extrapolating = false;
            return Rendered = new float2(
                a.Pos.X + (b.Pos.X - a.Pos.X) * u,
                a.Pos.Y + (b.Pos.Y - a.Pos.Y) * u);
        }
        return Rendered = newest.Pos;
    }
}