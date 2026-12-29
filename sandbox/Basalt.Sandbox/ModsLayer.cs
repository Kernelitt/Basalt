// sandbox/Basalt.Sandbox/ModsLayer.cs
using Basalt;
using Basalt.Assets;
using Basalt.Graphics;
using Basalt.Input;
using Basalt.Modding;
using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.Numerics;

internal sealed class ModsLayer : Layer
{
    public ModManager? ModMan { get; set; }
    public AssetManager? Assets { get; set; }
    private VulkanRenderer _r = null!;
    private bool _attached;

    public override void OnAttach()
    {
        _attached = true;
        _r = (VulkanRenderer)App.Renderer!;
    }
    public override void OnInput(InputState input) { if (input.WasKeyPressed(GlfwKey.Escape)) App.SetActiveLayer(App.Layers[0]); }

    public override void OnRender(in GameTime time)
    {
        _r.BeginColorPass(new float4(0.05f, 0.06f, 0.10f, 1f));
        _r.EndColorPass();
    }

    public override void OnImGui()
    {
        if (!_attached || ModMan is null) return;
        ImGui.Begin("Mods"u8);
        ImGui.Text($"{ModMan.Mods.Count} loaded from {ModMan.ModsDirectory}");
        ImGui.Separator();
        foreach (var m in ModMan.Mods)
        {
            ImGui.PushID(m.Id);
            ImGui.Text($"{m.Name} v{m.Version}");
            ImGui.Text($"  {m.Id}{(m.ContentOnly ? " (content)" : "")}");
            if (!m.ContentOnly && ImGui.Button("Unload"u8)) { ModMan.Unload(m.Id); ImGui.PopID(); break; }
            ImGui.PopID();
        }
        if (Assets is not null && Assets.TryGet<TextAsset>("DATA_LEVELS", out var t))
        {
            ImGui.Separator();
            ImGui.Text("DATA_LEVELS:");
            ImGui.TextWrapped(t!.Text);
        }
        ImGui.End();
    }

    public override void OnDetach() => _attached = false;
}