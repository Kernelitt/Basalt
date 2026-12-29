// src/Basalt.Graphics/GraphicsConfig.cs
namespace Basalt.Graphics;

public sealed class GraphicsConfig
{
    public bool Vsync { get; init; } = true;
    public int FramesInFlight { get; init; } = 2;

#if DEBUG
    public bool EnableValidation { get; init; } = true;
#else
    public bool EnableValidation { get; init; } = false;
#endif
}