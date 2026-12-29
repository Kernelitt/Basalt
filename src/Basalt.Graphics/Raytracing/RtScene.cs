// src/Basalt.Graphics/RtScene.cs
using System.Runtime.InteropServices;
using Brutal.GltfApi;
using Brutal.Numerics;

namespace Basalt.Graphics;

public struct RtVertex
{
    public float3 Position;   // 12
    private readonly float _pad0;      // 16
    public float3 Normal;     // 28
    private readonly float _pad1;      // 32
    public float2 Uv;         // 40
    private readonly float2 _pad2;     // 48 
}

public struct RtMaterial
{
    public float4 Albedo;    
    public float4 Emissive;  
    public float4 Flags;     
}   // 48

public struct RtBvhNode
{
    public float4 Min;
    public float4 Max;
    public int Left;
    public int Right; 
    public int First;
    public int Count;
}

public sealed class RtScene
{
    public readonly List<RtVertex> Vertices = [];
    public readonly List<uint> Indices = []; 
    public readonly List<uint> TriMaterial = [];
    public readonly List<RtMaterial> Materials = [];

    public int TriangleCount => Indices.Count / 3;

    public int AddMaterial(float3 albedo, float metallic, float roughness,
                           float3 emissive = default, bool checker = false)
    {
        Materials.Add(new RtMaterial
        {
            Albedo = new float4(albedo.X, albedo.Y, albedo.Z, metallic),
            Emissive = new float4(emissive.X, emissive.Y, emissive.Z, Math.Clamp(roughness, 0.02f, 1f)),
            Flags = new float4(checker ? 1f : 0f, 0, 0, 0),
        });
        return Materials.Count - 1;
    }

    public void AddMesh(ReadOnlySpan<RtVertex> verts, ReadOnlySpan<uint> idx, int material)
    {
        uint baseIndex = (uint)Vertices.Count;
        foreach (var v in verts) Vertices.Add(v);
        for (int i = 0; i + 2 < idx.Length; i += 3)
        {
            Indices.Add(baseIndex + idx[i]);
            Indices.Add(baseIndex + idx[i + 1]);
            Indices.Add(baseIndex + idx[i + 2]);
            TriMaterial.Add((uint)material);
        }
    }

    public void AddQuad(float3 a, float3 b, float3 c, float3 d, float3 n, int material)
    {
        uint b0 = (uint)Vertices.Count;
        Vertices.Add(new RtVertex { Position = a, Normal = n, Uv = new float2(0, 0) });
        Vertices.Add(new RtVertex { Position = b, Normal = n, Uv = new float2(1, 0) });
        Vertices.Add(new RtVertex { Position = c, Normal = n, Uv = new float2(1, 1) });
        Vertices.Add(new RtVertex { Position = d, Normal = n, Uv = new float2(0, 1) });
        Indices.AddRange([b0, b0 + 1, b0 + 2, b0 + 2, b0 + 3, b0]);
        TriMaterial.Add((uint)material);
        TriMaterial.Add((uint)material);
    }

    public void AddPlane(float y, float half, int material)
    {
        var n = new float3(0, 1, 0);
        AddQuad(new float3(-half, y, half), new float3(half, y, half),
                new float3(half, y, -half), new float3(-half, y, -half), n, material);
    }

    public void AddSphere(float3 c, float r, int material, int rings = 24, int sectors = 48)
    {
        var verts = new RtVertex[(rings + 1) * (sectors + 1)];
        int k = 0;
        for (int i = 0; i <= rings; i++)
        {
            float th = i * MathF.PI / rings;
            for (int j = 0; j <= sectors; j++)
            {
                float ph = j * MathF.Tau / sectors;
                var n = new float3(MathF.Sin(th) * MathF.Cos(ph), MathF.Cos(th), MathF.Sin(th) * MathF.Sin(ph));
                verts[k++] = new RtVertex
                {
                    Position = new float3(c.X + n.X * r, c.Y + n.Y * r, c.Z + n.Z * r),
                    Normal = n,
                    Uv = new float2((float)j / sectors, (float)i / rings),
                };
            }
        }
        var idx = new List<uint>(rings * sectors * 6);
        for (int i = 0; i < rings; i++)
            for (int j = 0; j < sectors; j++)
            {
                uint a = (uint)(i * (sectors + 1) + j), b = (uint)(a + sectors + 1);
                idx.AddRange([a, a + 1, b, a + 1, b + 1, b]);
            }
        AddMesh(verts, idx.ToArray(), material);
    }

    public void AddBox(float3 c, float3 h, int material)
    {
        void Face(float3 n, float3 u, float3 v)
        {
            float3 P(float su, float sv) => new(
                c.X + n.X * h.X + u.X * h.X * su + v.X * h.X * sv,
                c.Y + n.Y * h.Y + u.Y * h.Y * su + v.Y * h.Y * sv,
                c.Z + n.Z * h.Z + u.Z * h.Z * su + v.Z * h.Z * sv);
            AddQuad(P(-1, -1), P(1, -1), P(1, 1), P(-1, 1), n, material);
        }
        Face(new(0, 0, 1), new(1, 0, 0), new(0, 1, 0));
        Face(new(0, 0, -1), new(-1, 0, 0), new(0, 1, 0));
        Face(new(1, 0, 0), new(0, 0, -1), new(0, 1, 0));
        Face(new(-1, 0, 0), new(0, 0, 1), new(0, 1, 0));
        Face(new(0, 1, 0), new(1, 0, 0), new(0, 0, -1));
        Face(new(0, -1, 0), new(1, 0, 0), new(0, 0, 1));
    }

    public static RtScene FromGltf(string path, float3 offset = default, float scale = 1f)
    {
        using var loader = new GltfLoader(path);
        var gltf = loader.GltfJson;
        var scene = new RtScene();
        var matCache = new Dictionary<int, int>();
        var meshCache = new Dictionary<int, List<(RtVertex[] V, uint[] I, int M)>>();

        if ((gltf.Scene ?? (gltf.Scenes?.Length > 0 ? 0 : null)) is { } s)
            foreach (var root in gltf.Scenes![s].Nodes ?? []) AddNode(root, float4x4.Identity);
        else
            for (int m = 0; m < (gltf.Meshes?.Length ?? 0); m++) Place(m, float4x4.Identity);

        Logs.Render.Info($"RT scene from '{Path.GetFileName(path)}': {scene.TriangleCount} tris, {scene.Materials.Count} materials");
        return scene;

        void AddNode(int ni, float4x4 parent)
        {
            var node = gltf.Nodes[ni];
            var trs = float4x4.CreateScale(node.Scale)
                    * float4x4.CreateFromQuaternion(node.Rotation)
                    * float4x4.CreateTranslation(node.Translation);
            var world = node.Matrix * trs * parent;
            if (node.Mesh is { } mi) Place(mi, world);
            foreach (var ch in node.Children ?? []) AddNode(ch, world);
        }

        void Place(int meshIndex, float4x4 world)
        {
            var xform = float4x4.CreateScale(scale) * world
                      * float4x4.CreateTranslation(offset.X, offset.Y, offset.Z);
            foreach (var (v, i, m) in Load(meshIndex))
            {
                var tv = new RtVertex[v.Length];
                for (int k = 0; k < v.Length; k++)
                {
                    var p = float3.Transform(v[k].Position, xform);
                    var n = v[k].Normal;
                    var d = new float3(
                        n.X * xform.M11 + n.Y * xform.M21 + n.Z * xform.M31,
                        n.X * xform.M12 + n.Y * xform.M22 + n.Z * xform.M32,
                        n.X * xform.M13 + n.Y * xform.M23 + n.Z * xform.M33);
                    tv[k] = new RtVertex { Position = p, Normal = Norm(d), Uv = v[k].Uv };
                }
                scene.AddMesh(tv, i, m);
            }
        }

        List<(RtVertex[], uint[], int)> Load(int meshIndex)
        {
            if (meshCache.TryGetValue(meshIndex, out var cached)) return cached;
            meshCache[meshIndex] = cached = [];
            foreach (var prim in gltf.Meshes![meshIndex].Primitives)
            {
                if (prim.Mode != MeshPrimitive.ModeEnum.Triangles) continue;
                var pos = ReadVec3(loader, prim.Attributes["POSITION"]);
                var idx = prim.Indices is { } ix ? ReadIndices(loader, ix) : [.. Enumerable.Range(0, pos.Length)];
                var nrm = prim.Attributes.TryGetValue("NORMAL", out var na) ? ReadVec3(loader, na) : Smooth(pos, idx);
                var uv = prim.Attributes.TryGetValue("TEXCOORD_0", out var ta) ? ReadVec2(loader, ta) : new float2[pos.Length];
                var verts = new RtVertex[pos.Length];
                for (int k = 0; k < verts.Length; k++)
                    verts[k] = new RtVertex { Position = pos[k], Normal = nrm[k], Uv = uv[k] };
                cached.Add((verts, [.. idx.Select(x => (uint)x)], Mat(prim.Material)));
            }
            return cached;
        }

        int Mat(int? index)
        {
            if (index is not { } mi || gltf.Materials is null || mi >= gltf.Materials.Length)
                return scene.AddMaterial(new float3(0.8f), 0f, 0.5f);
            if (matCache.TryGetValue(mi, out var c)) return c;
            var gm = gltf.Materials[mi];
            var pbr = gm.PbrMetallicRoughness;
            var bc = pbr?.BaseColorFactor ?? new float4(1, 1, 1, 1);
            var em = gm.EmissiveFactor;
            int id = scene.AddMaterial(
                new float3(bc.X, bc.Y, bc.Z),
                pbr?.MetallicFactor ?? 1f,
                pbr?.RoughnessFactor ?? 1f,
                new float3(em.X, em.Y, em.Z));
            matCache[mi] = id;
            return id;
        }
    }

    private static float3 Norm(float3 v)
    {
        float l = MathF.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
        return l > 1e-8f ? new float3(v.X / l, v.Y / l, v.Z / l) : new float3(0, 1, 0);
    }

    private static float3[] ReadVec3(GltfLoader l, int a)
    {
        var acc = l.GltfJson.Accessors[a];
        var bytes = l.GetBufferView(acc.BufferView!.Value)[acc.ByteOffset..];
        int stride = l.GltfJson.BufferViews[acc.BufferView.Value].ByteStride ?? 12;
        var r = new float3[acc.Count];
        for (int i = 0; i < r.Length; i++) r[i] = MemoryMarshal.Read<float3>(bytes[(i * stride)..]);
        return r;
    }

    private static float2[] ReadVec2(GltfLoader l, int a)
    {
        var acc = l.GltfJson.Accessors[a];
        var bytes = l.GetBufferView(acc.BufferView!.Value)[acc.ByteOffset..];
        int stride = l.GltfJson.BufferViews[acc.BufferView.Value].ByteStride ?? 8;
        var r = new float2[acc.Count];
        for (int i = 0; i < r.Length; i++) r[i] = MemoryMarshal.Read<float2>(bytes[(i * stride)..]);
        return r;
    }

    private static int[] ReadIndices(GltfLoader l, int a)
    {
        var acc = l.GltfJson.Accessors[a];
        var bytes = l.GetBufferView(acc.BufferView!.Value)[acc.ByteOffset..];
        return acc.ComponentType switch
        {
            Accessor.ComponentTypeEnum.UnsignedByte => [.. bytes[..acc.Count].ToArray().Select(b => (int)b)],
            Accessor.ComponentTypeEnum.UnsignedShort => [.. MemoryMarshal.Cast<byte, ushort>(bytes)[..acc.Count].ToArray().Select(x => (int)x)],
            _ => MemoryMarshal.Cast<byte, int>(bytes)[..acc.Count].ToArray(),
        };
    }

    private static float3[] Smooth(float3[] p, int[] idx)
    {
        var n = new float3[p.Length];
        foreach (var t in idx.Chunk(3))
        {
            var f = float3.Cross(p[t[1]] - p[t[0]], p[t[2]] - p[t[0]]);
            foreach (var i in t) n[i] += f;
        }
        return [.. n.Select(Norm)];
    }
}