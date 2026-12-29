// src/Basalt.Core/FrameTimeHistory.cs
namespace Basalt;

public sealed class FrameTimeHistory
{
    private readonly double[] _samples;
    private int _index;

    public int Capacity { get; }
    public int Count { get; private set; }

    public FrameTimeHistory(int capacity = 240)
    {
        Capacity = capacity;
        _samples = new double[capacity];
    }

    public void Push(double milliseconds)
    {
        _samples[_index] = milliseconds;
        _index = (_index + 1) % Capacity;
        if (Count < Capacity) Count++;
    }

    public double Average(int last = 0)
    {
        int n = last <= 0 ? Count : Math.Min(last, Count);
        if (n == 0) return 0;
        double sum = 0;
        for (int i = 0; i < n; i++)
            sum += _samples[(_index - 1 - i + Capacity * 2) % Capacity];
        return sum / n;
    }

    public void CopyTo(double[] destination)
    {
        for (int i = 0; i < Count; i++)
            destination[i] = _samples[(_index - Count + i + Capacity * 2) % Capacity];
    }

    public void Clear() { _index = 0; Count = 0; }
}