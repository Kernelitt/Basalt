// src/Basalt.Graphics/GltfModel.cs
using System.Runtime.InteropServices;
using Brutal;
using Brutal.GltfApi;
using Brutal.MeshOptimizer;
using Brutal.Numerics;
using Brutal.VulkanApi;

namespace Basalt.Graphics;

public sealed unsafe class GltfModel : IDisposable
{
    private readonly VulkanRenderer _r;
    private readonly string _dir;
    private readonly List<Mesh3D> _meshes = [];
    private readonly List<(Mesh3D Mesh, Material Material, float4x4 World)> _draws = [];
    private readonly Dictionary<int, Material> _materials = [];
    private readonly Dictionary<int, Texture2D> _textures = [];

    public Material DefaultMaterial { get; set; } = new()
    {
        Name = "default",
        BaseColor = new float4(0.8f, 0.8f, 0.85f, 1),
        Metallic = 0.4f,
        Roughness = 0.6f,
    };

    public Material? OverrideMaterial { get; set; }

    public int TriangleCount { get; private set; }
    public int MaterialCount => _materials.Count;
    public int TextureCount => _textures.Count;
    public float AcmrBefore { get; private set; }
    public float AcmrAfter { get; private set; }

    public GltfModel(VulkanRenderer renderer, string path)
    {
        _r = renderer;
        _dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";

        using var loader = new GltfLoader(path);
        var gltf = loader.GltfJson;
        var cache = new Dictionary<int, List<(Mesh3D, Material)>>();
        float before = 0, after = 0;
        int triangles = 0;

        if ((gltf.Scene ?? (gltf.Scenes?.Length > 0 ? 0 : null)) is { } scene)
            foreach (var root in gltf.Scenes![scene].Nodes ?? [])
                AddNode(root, float4x4.Identity);
        else
            for (var m = 0; m < (gltf.Meshes?.Length ?? 0); m++)
                foreach (var (mesh, mat) in LoadMesh(m))
                    _draws.Add((mesh, mat, float4x4.Identity));

        TriangleCount = triangles;
        AcmrBefore = triangles > 0 ? before / triangles : 0;
        AcmrAfter = triangles > 0 ? after / triangles : 0;
        Logs.Render.Info(
            $"glTF '{Path.GetFileName(path)}': {_draws.Count} draws, {triangles} tris, " +
            $"{_materials.Count} materials, {_textures.Count} textures, ACMR {AcmrBefore:F2} → {AcmrAfter:F2}");

        void AddNode(int nodeIndex, float4x4 parentWorld)
        {
            var node = gltf.Nodes[nodeIndex];
            var trs = float4x4.CreateScale(node.Scale)
                    * float4x4.CreateFromQuaternion(node.Rotation)
                    * float4x4.CreateTranslation(node.Translation);
            var world = node.Matrix * trs * parentWorld;
            if (node.Mesh is { } mi)
                foreach (var (mesh, mat) in LoadMesh(mi))
                    _draws.Add((mesh, mat, world));
            foreach (var child in node.Children ?? [])
                AddNode(child, world);
        }

        List<(Mesh3D, Material)> LoadMesh(int meshIndex)
        {
            if (cache.TryGetValue(meshIndex, out var loaded)) return loaded;
            cache[meshIndex] = loaded = [];
            foreach (var prim in gltf.Meshes![meshIndex].Primitives)
            {
                if (prim.Mode != MeshPrimitive.ModeEnum.Triangles) continue;

                var positions = ReadVec3(loader, prim.Attributes["POSITION"]);
                int[] ids = prim.Indices is { } ix ? ReadIndices(loader, ix) : [.. Enumerable.Range(0, positions.Length)];
                var normals = prim.Attributes.TryGetValue("NORMAL", out var na) ? ReadVec3(loader, na) : SmoothNormals(positions, ids);
                var uvs = prim.Attributes.TryGetValue("TEXCOORD_0", out var ta) ? ReadVec2(loader, ta) : new float2[positions.Length];

                var verts = new MeshVertex[positions.Length];
                for (var i = 0; i < verts.Length; i++) verts[i] = new MeshVertex(positions[i], normals[i], uvs[i]);

                fixed (int* p = ids)
                fixed (MeshVertex* v = verts)
                {
                    before += MeshOptimizer.AnalyzeVertexCache(p, ids.Length, verts.Length, 16, 0, 0).Acmr * ids.Length / 3f;
                    MeshOptimizer.OptimizeVertexCache(p, p, ids.Length, verts.Length);
                    MeshOptimizer.OptimizeVertexFetch(v, p, ids.Length, v, verts.Length, ByteSize.Of<MeshVertex>());
                    after += MeshOptimizer.AnalyzeVertexCache(p, ids.Length, verts.Length, 16, 0, 0).Acmr * ids.Length / 3f;
                }

                var mesh3D = new Mesh3D(renderer, verts, MemoryMarshal.Cast<int, uint>(ids));
                _meshes.Add(mesh3D);
                loaded.Add((mesh3D, LoadMaterial(prim.Material)));
                triangles += ids.Length / 3;
            }
            return loaded;
        }

        Material LoadMaterial(int? index)
        {
            if (index is not { } mi || gltf.Materials is null || mi >= gltf.Materials.Length)
                return DefaultMaterial;
            if (_materials.TryGetValue(mi, out var cached)) return cached;

            var gm = gltf.Materials[mi];
            var pbr = gm.PbrMetallicRoughness;
            var emissive = gm.EmissiveFactor;

            var m = new Material
            {
                Name = gm.Name ?? $"material_{mi}",
                BaseColor = pbr?.BaseColorFactor ?? new float4(1, 1, 1, 1),
                Metallic = pbr?.MetallicFactor ?? 1f,
                Roughness = pbr?.RoughnessFactor ?? 1f,
                EmissiveColor = new float3(emissive.X, emissive.Y, emissive.Z),
                Emissive = MathF.Max(MathF.Max(emissive.X, emissive.Y), emissive.Z) > 0f ? 1f : 0f,
                Albedo = pbr?.BaseColorTexture is { } bct ? LoadTexture(bct.Index) : null,
                DoubleSided = gm.DoubleSided,
                AlphaCutoff = gm.AlphaMode == Brutal.GltfApi.Material.AlphaModeEnum.Mask ? gm.AlphaCutoff : 0f,
            };

            float peak = MathF.Max(MathF.Max(emissive.X, emissive.Y), emissive.Z);
            if (peak > 0f)
                m.EmissiveColor = new float3(emissive.X / peak, emissive.Y / peak, emissive.Z / peak);
            m.Emissive = peak;

            _materials[mi] = m;
            return m;
        }

        Texture2D? LoadTexture(int textureIndex)
        {
            if (_textures.TryGetValue(textureIndex, out var cached)) return cached;
            if (gltf.Textures is null || textureIndex >= gltf.Textures.Length) return null;
            var tex = gltf.Textures[textureIndex];
            if (tex.Source is not { } src || gltf.Images is null || src >= gltf.Images.Length) return null;
            var img = gltf.Images[src];

            string file;
            bool temp = false;
            if (!string.IsNullOrEmpty(img.Uri))
            {
                if (img.Uri.StartsWith("data:", StringComparison.Ordinal))
                {
                    int comma = img.Uri.IndexOf(',');
                    if (comma < 0) return null;
                    file = WriteTemp(Convert.FromBase64String(img.Uri[(comma + 1)..]), ExtFromMime(img.Uri));
                    temp = true;
                }
                else
                {
                    file = Path.Combine(_dir, Uri.UnescapeDataString(img.Uri));
                    if (!File.Exists(file))
                    {
                        Logs.Render.Warning($"glTF texture missing: {file}");
                        return null;
                    }
                }
            }
            else if (img.BufferView is { } bv)
            {
                file = WriteTemp(loader.GetBufferView(bv).ToArray(), ExtFromMime(img.MimeType));
                temp = true;
            }
            else return null;

            try
            {
                var result = Texture2D.FromFile(_r, file);
                _textures[textureIndex] = result;
                return result;
            }
            catch (Exception ex)
            {
                Logs.Render.Warning($"glTF texture {textureIndex} failed: {ex.Message}");
                return null;
            }
            finally
            {
                if (temp) try { File.Delete(file); } catch { /* не критично */ }
            }
        }


    }

    private static VkSamplerAddressMode WrapMode(int? wrap) => wrap switch
    {
        33071 => VkSamplerAddressMode.ClampToEdge,
        33648 => VkSamplerAddressMode.MirroredRepeat,
        _ => VkSamplerAddressMode.Repeat,
    };

    private static string ExtFromMime(string? mime) =>
        mime?.Contains("jpeg") == true || mime?.Contains("jpg") == true ? ".jpg" : ".png";

    private static string WriteTemp(byte[] bytes, string ext)
    {
        var path = Path.Combine(Path.GetTempPath(), $"basalt_gltf_{Guid.NewGuid():N}{ext}");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public void AppendTo(List<DrawItem> items, float4x4 transform)
    {
        foreach (var (mesh, mat, world) in _draws)
            items.Add(new DrawItem(mesh, OverrideMaterial ?? mat, world * transform));
    }

    private static float3[] ReadVec3(GltfLoader loader, int accessorIndex)
    {
        var acc = loader.GltfJson.Accessors[accessorIndex];
        if (acc.ComponentType != Accessor.ComponentTypeEnum.Float || acc.Type != Accessor.TypeEnum.Vec3)
            throw new NotSupportedException($"Expected float VEC3, got {acc.ComponentType} {acc.Type}");
        var bytes = loader.GetBufferView(acc.BufferView!.Value)[acc.ByteOffset..];
        var stride = loader.GltfJson.BufferViews[acc.BufferView.Value].ByteStride ?? 3 * sizeof(float);
        var result = new float3[acc.Count];
        for (var i = 0; i < result.Length; i++) result[i] = MemoryMarshal.Read<float3>(bytes[(i * stride)..]);
        return result;
    }

    private static float2[] ReadVec2(GltfLoader loader, int accessorIndex)
    {
        var acc = loader.GltfJson.Accessors[accessorIndex];
        var bytes = loader.GetBufferView(acc.BufferView!.Value)[acc.ByteOffset..];
        var stride = loader.GltfJson.BufferViews[acc.BufferView.Value].ByteStride ?? 2 * sizeof(float);
        var result = new float2[acc.Count];
        for (var i = 0; i < result.Length; i++) result[i] = MemoryMarshal.Read<float2>(bytes[(i * stride)..]);
        return result;
    }

    private static int[] ReadIndices(GltfLoader loader, int accessorIndex)
    {
        var acc = loader.GltfJson.Accessors[accessorIndex];
        var bytes = loader.GetBufferView(acc.BufferView!.Value)[acc.ByteOffset..];
        return acc.ComponentType switch
        {
            Accessor.ComponentTypeEnum.UnsignedByte => [.. bytes[..acc.Count].ToArray().Select(b => (int)b)],
            Accessor.ComponentTypeEnum.UnsignedShort => [.. MemoryMarshal.Cast<byte, ushort>(bytes)[..acc.Count].ToArray().Select(s => (int)s)],
            _ => MemoryMarshal.Cast<byte, int>(bytes)[..acc.Count].ToArray(),
        };
    }

    private static float3[] SmoothNormals(float3[] positions, int[] indices)
    {
        var normals = new float3[positions.Length];
        foreach (var t in indices.Chunk(3))
        {
            var n = float3.Cross(positions[t[1]] - positions[t[0]], positions[t[2]] - positions[t[0]]);
            foreach (var i in t) normals[i] += n;
        }
        return [.. normals.Select(float3.NormalizeOrZero)];
    }

    public void Dispose()
    {
        _r.Device.WaitIdle();
        foreach (var t in _textures.Values) t.Dispose();
        _textures.Clear();
        foreach (var m in _meshes) m.Dispose();
        _meshes.Clear();
        _draws.Clear();
        _materials.Clear();
    }
}