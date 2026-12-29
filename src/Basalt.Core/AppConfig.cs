// src/Basalt.Core/AppConfig.cs
using Microsoft.Extensions.Logging;

namespace Basalt;

public sealed class AppConfig
{
    public string Title { get; init; } = "Basalt App";
    public int Width { get; init; } = 1280;
    public int Height { get; init; } = 720;
    public int TickRate { get; init; } = 100;
    public double MaxFrameDelta { get; init; } = 0.25;
    public int MaxTicksPerFrame { get; init; } = 10;
    public int MaxFps { get; init; } = 0;
    public bool StatsInTitle { get; init; } = true;
}