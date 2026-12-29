// src/Basalt.Core/Layer.cs
using Basalt.Input;

namespace Basalt;

public abstract class Layer
{
    public GameApp App { get; internal set; } = null!;
    public bool IsAttached { get; internal set; }

    public virtual void OnAttach() { }
    public virtual void OnDetach() { }

    public virtual void OnInput(InputState input) { }
    public virtual void OnUpdate(double dt) { }
    public virtual void OnRender(in GameTime time) { }
    public virtual void OnImGui() { }
}