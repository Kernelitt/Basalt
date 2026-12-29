// src/Basalt.UI/UiController.cs
using Basalt.Graphics;
using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Backends;
using Brutal.ImPlotApi;
using Brutal.Logging;
using Brutal.Numerics;
using Brutal.VulkanApi;

namespace Basalt.Ui;

public sealed class UiController : IUiController, IDisposable
{
    private static readonly LogCategory Log = LogCategory.Make("Basalt.UI");

    private readonly GameApp _app;
    private readonly VulkanRenderer _renderer;
    private readonly GlfwBackend _platform;
    private readonly VulkanBackend _backend;
    private readonly ImGuiContextPtr _imguiContext;
    private readonly ImPlotContextPtr _implotContext;
    private bool _visible;

    private const int HistorySize = 240;
    private readonly float[] _frameTimes = new float[HistorySize];
    private int _historyIndex;
    private int _historyCount;

    public bool Visible { get => _visible; set => _visible = value; }

    public UiController(GameApp app, VulkanRenderer renderer)
    {
        _app = app;
        _renderer = renderer;

        _imguiContext = ImGui.CreateContext();
        _implotContext = ImPlot.CreateContext();
        ImPlot.SetImGuiContext(_imguiContext);

        _platform = new GlfwBackend(app.Window.Native, GlfwBackend.ClientApi.Vulkan);
        _backend = new VulkanBackend(new VulkanBackend.CreateInfo
        {
            Device = renderer.Device,
            GraphicsQueue = renderer.Queue,
            RenderPass = renderer.OverlayRenderPass,
            SubPass = 0,
            MinImageCount = 2,
            ImageCount = renderer.ImageCount,
            SampleCount = VkSampleCountFlags._1Bit,
            DescriptorPoolSize = 1000,
        });
        Log.Info("ImGui + ImPlot ready. F3 — debug menu");
    }

    private bool _frameOpen;

    public void Update()
    {
        if (_app.Input.WasKeyPressed(GlfwKey.F3))
            _visible = !_visible;

        var src = _app.FrameTimes;
        if (src.Count > 0)
        {
            _frameTimes[_historyIndex] = (float)src.Average(1);
            _historyIndex = (_historyIndex + 1) % HistorySize;
            if (_historyCount < HistorySize) _historyCount++;
        }

        _platform.NewFrame(); 

        var fb = _app.Window.FramebufferSize;
        _frameOpen = fb.X > 0 && fb.Y > 0;
        if (_frameOpen)
        {
            ImGui.NewFrame();
            ImString.SharedStorage.Reset();
        }
    }

    public void Render(in GameTime time)
    {
        if (!_frameOpen) return;
        _frameOpen = false;

        foreach (var layer in _app.Layers)
            if (layer.IsAttached) layer.OnImGui();
        if (_visible)
            DrawDebugMenu();

        ImGui.Render(); 

        var drawData = ImGui.GetDrawData();
        if (drawData.TotalVtxCount > 0 && _renderer.OverlayReady && _renderer.IsFrameOpen)
            _renderer.RenderOverlay(cmd => _backend.RenderDrawData(drawData, cmd));
    }

    private void DrawDebugMenu()
    {
        ImGui.SetNextWindowSize(new float2(560, 520), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Basalt Debug (F3)"u8))
        {
            ImGui.End();
            return;
        }

        var ft = _app.FrameTimes;
        double last = ft.Average(1);
        double avg60 = ft.Average(60);
        double avg240 = ft.Average(240);
        double cpuMs = GameApp.Profiler.LastFrameMs;

        // === Performance ===
        if (ImGui.CollapsingHeader("Performance"u8))
        {
            ImGui.Text($"frame: {last:F2} ms   avg(60): {avg60:F2} ms   avg(240): {avg240:F2} ms");
            ImGui.Text($"fps:   {(last > 0 ? 1000.0 / last : 0):F0}   CPU (last): {cpuMs:F2} ms");

            if (ImPlot.BeginPlot("Frame time"u8, new float2(-1, 140)))
            {
                ImPlot.SetupAxes("frame"u8, "ms"u8, ImPlotAxisFlags.AutoFit, ImPlotAxisFlags.None);
                ImPlot.SetupAxesLimits(0, HistorySize, 0, 33);

                Span<double> ref60X = [0, HistorySize];
                Span<double> ref60Y = [16.67, 16.67];
                Span<double> ref120X = [0, HistorySize];
                Span<double> ref120Y = [8.33, 8.33];
                ImPlot.PlotLine("120 fps"u8, ref120X, ref120Y);
                ImPlot.PlotLine("60 fps"u8, ref60X, ref60Y);

                Span<float> xs = stackalloc float[_historyCount];
                Span<float> ys = stackalloc float[_historyCount];
                for (int i = 0; i < _historyCount; i++)
                {
                    xs[i] = i;
                    ys[i] = _frameTimes[(_historyIndex - _historyCount + i + HistorySize) % HistorySize];
                }
                ImPlot.PlotLine("frame time"u8, xs, ys);
                ImPlot.EndPlot();
            }
        }

        // === Profiler ===
        if (ImGui.CollapsingHeader("Profiler (CPU breakdown)"u8))
        {
            var entries = GameApp.Profiler.LastFrame;
            ImGui.Text($"total: {cpuMs:F2} ms");

            if (ImGui.BeginTable("profTable"u8, 2, ImGuiTableFlags.Borders | ImGuiTableFlags.SizingFixedFit))
            {
                ImGui.TableSetupColumn("scope"u8);
                ImGui.TableSetupColumn("ms"u8, ImGuiTableColumnFlags.WidthFixed, 70);
                ImGui.TableHeadersRow();
                foreach (var e in entries)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn(); ImGui.Text(e.Name);
                    ImGui.TableNextColumn(); ImGui.Text($"{e.Ms:F2}");
                }
                ImGui.EndTable();
            }

            if (entries.Count > 0)
            {
                ImGui.Spacing();
                var dl = ImGui.GetWindowDrawList();
                var cursor = ImGui.GetCursorScreenPos();
                float r = 90f;
                var center = new float2(cursor.X + r + 10, cursor.Y + r);

                Span<uint> colors = [
                    0xFF5577FFu, 0xFF77DD55u, 0xFFFFCC44u, 0xFFFF7744u,
                    0xFFDD44BBu, 0xFF44CCCCu, 0xFFAAAA44u, 0xFF999999u,
                ];
                double total = 0;
                foreach (var e in entries) total += e.Ms;

                float a = -MathF.PI / 2f;
                int ci = 0;
                foreach (var e in entries)
                {
                    float fraction = (float)(e.Ms / total);
                    float a1 = a + fraction * MathF.Tau;
                    dl.PathClear();
                    dl.PathLineTo(center);
                    dl.PathArcTo(center, r, a, a1);
                    dl.PathFillConvex(colors[ci % colors.Length]);

                    if (fraction > 0.07f)
                    {
                        var mid = (a + a1) * 0.5f;
                        var tp = new float2(
                            center.X + MathF.Cos(mid) * r * 0.6f,
                            center.Y + MathF.Sin(mid) * r * 0.6f);
                        dl.AddText(tp, 0xFFFFFFFFu, $"{e.Name}\n{e.Ms:F1}ms");
                    }
                    a = a1;
                    ci++;
                }
                float legendX = cursor.X + 2 * r + 30;
                float legendY = cursor.Y;
                ci = 0;
                foreach (var e in entries)
                {
                    dl.AddRectFilled(new float2(legendX, legendY), new float2(legendX + 12, legendY + 12), colors[ci % colors.Length]);
                    ImGui.SetCursorScreenPos(new float2(legendX + 18, legendY - 2));
                    ImGui.Text($"{e.Name}: {e.Ms:F2} ms ({(e.Ms / total * 100):F0}%)");
                    legendY += 18;
                    ci++;
                }
                ImGui.Dummy(new float2(2 * r + 180, 2 * r));
            }
        }

        // === Renderer ===
        if (ImGui.CollapsingHeader("Renderer"u8))
        {
            ImGui.Text($"{_renderer.Extent.Width}x{_renderer.Extent.Height}   {_renderer.ImageCount} images   {_renderer.FramesInFlight} in flight");
            ImGui.Text($"format: {_renderer.ColorFormat}");
            bool vsync = _renderer.Vsync;
            if (ImGui.Checkbox("Vsync"u8, ref vsync)) _renderer.Vsync = vsync;
        }

        // === Logic ===
        if (ImGui.CollapsingHeader("Logic"u8))
        {
            ImGui.Text($"tick: {_app.Config.TickRate} Hz   ticks/frame: {_app.Config.MaxTicksPerFrame}");
            ImGui.Text($"clamped dt: {_app.Config.MaxFrameDelta * 1000:F0} ms");
        }

        ImGui.End();
    }

    public void Dispose()
    {
        _backend.Dispose();
        _platform.Dispose();
        ImPlot.DestroyContext(_implotContext);
        ImGui.DestroyContext(_imguiContext);
        Log.Info("ImGui + ImPlot disposed");
    }
}