// src/Basalt.Core/GameApp.cs
using Brutal.GlfwApi;
using Basalt.Input;
using Basalt.Platform;

namespace Basalt;

public sealed class GameApp
{
    private readonly AppConfig _config;
    private readonly List<Layer> _layers = [];
    private readonly Queue<Action> _pending = new();
    private GameWindow? _window;
    private InputState? _input;
    private bool _running;

    public GameApp(AppConfig config) => _config = config;

    public AppConfig Config => _config;
    public InputState Input => _input ?? throw new InvalidOperationException("App is not running.");
    public GameWindow Window => _window ?? throw new InvalidOperationException("App is not running.");

    public IFrameRenderer? Renderer { get; set; }

    public FrameTimeHistory FrameTimes { get; } = new(240);

    public event Action? Startup;
    public event Action? Shutdown;

    public IUiController? Ui { get; set; }
    public IReadOnlyList<Layer> Layers => _layers;
    public Layer? ActiveLayer => _layers.Count > 0 ? _layers[_activeLayerIndex] : null;
    public static Profiler Profiler => Basalt.Profiler.Global;
    private int _activeLayerIndex;

    public bool DevMode = false;
    private static void Attach(Layer l) { if (l.IsAttached) return; l.IsAttached = true; l.OnAttach(); }
    private static void Detach(Layer l) { if (!l.IsAttached) return; l.IsAttached = false; l.OnDetach(); }

    public void NextLayer()
    {
        if (_layers.Count == 0) return;
        Detach(_layers[_activeLayerIndex]);
        _activeLayerIndex = (_activeLayerIndex + 1) % _layers.Count;
        Attach(_layers[_activeLayerIndex]);
        Logs.Engine.Info($"Active layer: {_layers[_activeLayerIndex].GetType().Name}");
    }
    public void PrevLayer()
    {
        if (_layers.Count == 0) return;
        Detach(_layers[_activeLayerIndex]);
        _activeLayerIndex = (_activeLayerIndex - 1 + _layers.Count) % _layers.Count;
        Attach(_layers[_activeLayerIndex]);
        Logs.Engine.Info($"Active layer: {_layers[_activeLayerIndex].GetType().Name}");
    }

    public void SetActiveLayer(Layer layer)
    {
        int index = _layers.IndexOf(layer);
        if (index < 0) throw new ArgumentException("Layer is not in the stack.", nameof(layer));
        if (index == _activeLayerIndex) return;
        Detach(_layers[_activeLayerIndex]);
        _activeLayerIndex = index;
        Attach(_layers[index]);
        Logs.Engine.Info($"Active layer: {_layers[index].GetType().Name}");
    }

    public void PushLayer(Layer layer)
    {
        layer.App = this;
        _layers.Add(layer);
        if (_running) Attach(layer);
    }

    public void PopLayer(Layer layer)
    {
        if (!_layers.Remove(layer)) return;
        Detach(layer);
        if (_activeLayerIndex >= _layers.Count) _activeLayerIndex = Math.Max(0, _layers.Count - 1);
    }



    public void Queue(Action action) => _pending.Enqueue(action);

    public void Exit()
    {
        if (_window is not null) _window.ShouldClose = true;
    }

    public void Run()
    {
        if (!Glfw.Init())
        {
            var code = Glfw.GetError(out var description);
            Logs.Engine.Critical($"GLFW init failed: {code} ({description})");
            throw new InvalidOperationException("GLFW initialization failed.");
        }

        try
        {
            _window = new GameWindow(_config);
            _input = new InputState(_window.Native);
            _running = true;
            Startup?.Invoke();
            if (_layers.Count > 0)
            {
                Attach(_layers[0]);
                Logs.Engine.Info($"Active layer: {_layers[0].GetType().Name}");
            }
            Loop();
        }
        catch (Exception ex)
        {
            Logs.Engine.Critical(ex);
            throw;
        }
        finally
        {
            _running = false;
            for (int i = _layers.Count - 1; i >= 0; i--) Detach(_layers[i]);
            Shutdown?.Invoke();              
            _window?.Dispose();
            Glfw.Terminate();
            Logs.Engine.Info("Basalt stopped.");
        }
    }

    private void Loop()
    {
        var window = _window!;
        double tickDt = 1.0 / _config.TickRate;
        double accumulator = 0.0, last = Glfw.Time, statTime = 0.0;
        int frames = 0, ticks = 0;
        long frameIndex = 0, tickIndex = 0;
        Logs.Engine.Info($"Loop started: {_config.TickRate} Hz logic, limiter {(_config.MaxFps > 0 ? $"{_config.MaxFps} fps" : "off (vsync)")}");

        while (!window.ShouldClose)
        {
            Profiler.BeginFrame();

            using (Profiler.Scope("Input"))
            {
                _input!.BeginFrame();
                Glfw.PollEvents();
                if (_input!.WasKeyPressed(GlfwKey.PageUp) && DevMode) NextLayer();
                if (_input.WasKeyPressed(GlfwKey.PageDown) && DevMode) PrevLayer();

                Ui?.Update();
                while (_pending.Count > 0) _pending.Dequeue()();
            }

            double now = Glfw.Time;
            double dt = now - last;
            last = now;
            if (dt > _config.MaxFrameDelta)
            {
                Logs.Engine.Warning($"Frame took {dt * 1000:F1} ms — clamped");
                dt = _config.MaxFrameDelta;
            }
            FrameTimes.Push(dt * 1000.0);

            using (Profiler.Scope("Layers.Input"))
                if (_layers.Count > 0) _layers[_activeLayerIndex].OnInput(_input);

            accumulator += dt;
            int steps = 0;
            using (Profiler.Scope("Update"))
            {
                while (accumulator >= tickDt && steps < _config.MaxTicksPerFrame)
                {
                    if (_layers.Count > 0) _layers[_activeLayerIndex].OnUpdate(tickDt);
                    accumulator -= tickDt;
                    steps++; ticks++; tickIndex++;
                }
            }
            if (accumulator >= tickDt) accumulator = 0;

            var time = new GameTime(dt, now, (float)(accumulator / tickDt), frameIndex, tickIndex);

            if (window.FramebufferSize.X > 0 && window.FramebufferSize.Y > 0)
            {
                bool frameOpen = false;
                if (window.FramebufferSize.X > 0 && window.FramebufferSize.Y > 0)
                    frameOpen = Renderer is null || Renderer.BeginFrame(time);

                if (frameOpen)
                {
                    using (Profiler.Scope("Render"))
                        if (_layers.Count > 0) _layers[_activeLayerIndex].OnRender(time);
                }

                using (Profiler.Scope("UI"))
                    Ui?.Render(time);

                if (frameOpen)
                {
                    using (Profiler.Scope("Present"))
                        Renderer?.EndFrame(time);
                }
            }

            frames++; frameIndex++;
            statTime += dt;
            if (statTime >= 1.0)
            {
                if (_config.StatsInTitle)
                    window.Title = $"{_config.Title} | {frames} fps | {ticks} tps | {1000.0 / Math.Max(frames, 1):F2} ms";
                statTime -= 1.0;
                frames = 0; ticks = 0;
            }
            if (_config.MaxFps > 0)
            {
                double minFrameTime = 1.0 / _config.MaxFps;
                using (Profiler.Scope("Limiter"))
                    while (Glfw.Time - now < minFrameTime) Thread.Sleep(0);
            }

            Profiler.EndFrame();
        }
    }
}
