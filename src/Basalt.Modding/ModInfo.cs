// src/Basalt.Modding/ModInfo.cs
using System.Text.Json.Nodes;

namespace Basalt.Modding;

public sealed class ModInfo
{
    public required string Id { get; init; }
    public string Name { get; init; } = "";
    public string Version { get; init; } = "0.0.0";
    public string? Entry { get; init; }
    public string? EntryType { get; init; }
    public string[] Dependencies { get; init; } = [];
    public string[] LoadAfter { get; init; } = [];
    public string? Content { get; init; }
    public int AssetsPriority { get; init; } = 100;

    public string Directory { get; internal set; } = "";
    public bool ContentOnly => string.IsNullOrWhiteSpace(Entry);

    public static ModInfo? Read(string manifestPath)
    {
        var node = JsonNode.Parse(File.ReadAllText(manifestPath),
            documentOptions: new System.Text.Json.JsonDocumentOptions
            { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (node is not JsonObject o) return null;

        string? Str(string k) => o[k]?.GetValue<string>();
        string[] Arr(string k) => o[k] is JsonArray a
            ? [.. a.Select(x => x?.GetValue<string>() ?? "").Where(s => s.Length > 0)]
            : [];

        var id = Str("id");
        if (string.IsNullOrWhiteSpace(id)) return null;

        return new ModInfo
        {
            Id = id,
            Name = Str("name") ?? id,
            Version = Str("version") ?? "0.0.0",
            Entry = Str("entry"),
            EntryType = Str("entryType"),
            Dependencies = Arr("dependencies"),
            LoadAfter = Arr("loadAfter"),
            Content = Str("content"),
            AssetsPriority = o["assetsPriority"]?.GetValue<int>() ?? 100,
            Directory = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!,
        };
    }
}