// src/Basalt.Core/IUiController.cs
namespace Basalt;

public interface IUiController
{
    void Update();
    void Render(in GameTime time);
}