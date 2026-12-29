// src/Basalt.Core/GameTime.cs
namespace Basalt;

public readonly record struct GameTime(
    double DeltaTime, double TotalTime, float Alpha, long FrameIndex, long TickIndex);