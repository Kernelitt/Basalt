// src/Basalt.Core/Platform/GameWindow.cs
using Brutal.GlfwApi;
using Brutal.Numerics;

namespace Basalt.Platform;

public sealed class GameWindow : IDisposable
{
    public GlfwWindow Native { get; }

    public event Action<int2>? FramebufferResized;
    public event Action? Closing;

    public GameWindow(AppConfig config)
    {
        Glfw.WindowHint(GlfwWindowHint.ClientApi, 0); // GLFW_NO_API

        Native = Glfw.CreateWindow(new GlfwWindow.CreateInfo
        {
            Title = config.Title,
            Size = new int2(config.Width, config.Height),
            Monitor = GlfwMonitor.Null, 
            Share = null,
        });

        Native.OnFramebufferSize += (_, size) =>
        {
            Logs.Window.Debug($"Framebuffer: {size.X}x{size.Y}");
            FramebufferResized?.Invoke(size);
        };
        Native.OnClose += _ =>
        {
            Logs.Window.Info("Close requested");
            Closing?.Invoke();
        };

        Logs.Window.Info($"Window created: {config.Width}x{config.Height}, content scale {Native.ContentScale.X:F2}");
    }

    public int2 FramebufferSize => Native.FramebufferSize;

    public bool ShouldClose
    {
        get => Native.ShouldClose;
        set => Native.ShouldClose = value;
    }

    public string Title
    {
        set => Native.Title = value;
    }

    public void Dispose() => Native.Dispose();
}