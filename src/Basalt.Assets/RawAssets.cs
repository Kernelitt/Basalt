// src/Basalt.Assets/RawAssets.cs
namespace Basalt.Assets;

public sealed class TextAsset
{
    public required string Path { get; init; }
    public required string Text { get; init; }
}

public sealed class BinaryAsset
{
    public required string Path { get; init; }
    public required byte[] Bytes { get; init; }
}