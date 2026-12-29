// src/Basalt.Assets/AssetId.cs
using System.Text;

namespace Basalt.Assets;

public enum AssetType { Unknown, Texture, Sound, Model, Shader, Font, Data }

public readonly struct AssetId : IEquatable<AssetId>
{
    public string Value { get; }
    public AssetType Type { get; }
    public string Name { get; }

    private AssetId(string value, AssetType type, string name)
    {
        Value = value; Type = type; Name = name;
    }

    public static AssetId FromPath(string path, bool includeFolders = false, string? root = null)
    {
        var type = Classify(Path.GetExtension(path));
        var name = Normalize(Path.GetFileNameWithoutExtension(path));

        if (includeFolders && root is not null)
        {
            var rel = Path.GetRelativePath(root, Path.GetDirectoryName(path) ?? root);
            if (rel is not "." and not "")
                name = Normalize(rel.Replace(Path.DirectorySeparatorChar, '_')) + "_" + name;
        }

        return new AssetId($"{Prefix(type)}_{name}", type, name);
    }

    public static AssetId Parse(string id)
    {
        int us = id.IndexOf('_');
        var prefix = us < 0 ? id : id[..us];
        var name = us < 0 ? "" : id[(us + 1)..];
        return new AssetId(id, TypeFromPrefix(prefix), name);
    }

    public static AssetType Classify(string ext) => ext.ToLowerInvariant() switch
    {
        ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tga" or ".gif" or ".hdr" => AssetType.Texture,
        ".wav" or ".ogg" or ".mp3" or ".flac" => AssetType.Sound,
        ".gltf" or ".glb" => AssetType.Model,
        ".vert" or ".frag" or ".glsl" or ".comp" or ".spv" => AssetType.Shader,
        ".ttf" or ".otf" => AssetType.Font,
        _ => AssetType.Data,
    };

    public static string Prefix(AssetType t) => t switch
    {
        AssetType.Texture => "TEXTURE",
        AssetType.Sound => "SOUND",
        AssetType.Model => "3DMODEL",
        AssetType.Shader => "SHADER",
        AssetType.Font => "FONT",
        _ => "DATA",
    };

    private static AssetType TypeFromPrefix(string p) => p switch
    {
        "TEXTURE" => AssetType.Texture,
        "SOUND" => AssetType.Sound,
        "3DMODEL" => AssetType.Model,
        "SHADER" => AssetType.Shader,
        "FONT" => AssetType.Font,
        _ => AssetType.Data,
    };

    private static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        bool prevUs = false;
        foreach (var ch in s.ToUpperInvariant())
        {
            bool ok = ch is >= 'A' and <= 'Z' or >= '0' and <= '9';
            if (ok) { sb.Append(ch); prevUs = false; }
            else if (!prevUs && sb.Length > 0) { sb.Append('_'); prevUs = true; }
        }
        while (sb.Length > 0 && sb[^1] == '_') sb.Length--;
        return sb.Length == 0 ? "UNNAMED" : sb.ToString();
    }

    public bool Equals(AssetId other) => string.Equals(Value, other.Value, StringComparison.Ordinal);
    public override bool Equals(object? o) => o is AssetId a && Equals(a);
    public override int GetHashCode() => Value?.GetHashCode() ?? 0;
    public override string ToString() => Value ?? "";

    public static implicit operator AssetId(string s) => Parse(s);
    public static implicit operator string(AssetId id) => id.Value;
    public static bool operator ==(AssetId a, AssetId b) => a.Equals(b);
    public static bool operator !=(AssetId a, AssetId b) => !a.Equals(b);
}