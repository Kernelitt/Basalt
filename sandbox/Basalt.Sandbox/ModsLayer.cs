// sandbox/Basalt.Sandbox/ModsLayer.cs
using Basalt;
using Basalt.Assets;
using Basalt.Input;
using Basalt.Modding;
using Brutal.GlfwApi;
using Brutal.ImGuiApi;

internal sealed class ModsLayer : Layer
{
    public ModManager? Mods { get; set; }
    public AssetManager? Assets { get; set; }
    private bool _attached;

    public override void OnAttach() => _attached = true;
    public override void OnInput(InputState input) { if (input.WasKeyPressed(GlfwKey.Escape)) App.Exit(); }

    public override void OnRender(in GameTime time) { }

    public override void OnImGui()
    {
        if (!_attached || Mods is null) return;
        ImGui.Begin("Mods"u8);
        ImGui.Text($"{Mods.Mods.Count} loaded from {Mods.ModsDirectory}");
        ImGui.Separator();
        foreach (var m in Mods.Mods)
        {
            ImGui.PushID(m.Id);
            ImGui.Text($"{m.Name} v{m.Version}");
            ImGui.Text($"  {m.Id}{(m.ContentOnly ? " (content)" : "")}");
            if (!m.ContentOnly && ImGui.Button("Unload"u8)) { Mods.Unload(m.Id); ImGui.PopID(); break; }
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