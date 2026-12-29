// src/Basalt.Core/IFrameRenderer.cs
namespace Basalt;

public interface IFrameRenderer
{
    bool BeginFrame(in GameTime time);
    void EndFrame(in GameTime time);
}