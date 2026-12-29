// src/Basalt.Graphics/Mesh3D.cs
using Brutal;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Vma;

namespace Basalt.Graphics;

public struct MeshVertex(float3 position, float3 normal, float2 uv)
{
    public float3 Position = position;
    public float3 Normal = normal;
    public float2 Uv = uv;
}

public sealed unsafe class Mesh3D : IDisposable
{
    private readonly VulkanRenderer _r;
    private readonly VkBuffer _vbo; private readonly VmaAllocation _vboAlloc;
    private readonly VkBuffer _ibo; private readonly VmaAllocation _iboAlloc;
    public int IndexCount { get; }
    public VkBuffer VertexBuffer => _vbo;
    public VkBuffer IndexBuffer => _ibo;
    public float3 BoundsCenter { get; }
    public float BoundsRadius { get; }

    public Mesh3D(VulkanRenderer r, ReadOnlySpan<MeshVertex> verts, ReadOnlySpan<uint> indices)
    {
        _r = r;
        IndexCount = indices.Length;
        var min = new float3(float.MaxValue, float.MaxValue, float.MaxValue);
        var max = new float3(float.MinValue, float.MinValue, float.MinValue);
        foreach (var v in verts)
        {
            min = new float3(MathF.Min(min.X, v.Position.X), MathF.Min(min.Y, v.Position.Y), MathF.Min(min.Z, v.Position.Z));
            max = new float3(MathF.Max(max.X, v.Position.X), MathF.Max(max.Y, v.Position.Y), MathF.Max(max.Z, v.Position.Z));
        }
        BoundsCenter = new float3((min.X + max.X) * 0.5f, (min.Y + max.Y) * 0.5f, (min.Z + max.Z) * 0.5f);
        float hx = (max.X - min.X) * 0.5f, hy = (max.Y - min.Y) * 0.5f, hz = (max.Z - min.Z) * 0.5f;
        BoundsRadius = verts.Length > 0 ? MathF.Sqrt(hx * hx + hy * hy + hz * hz) : 0f;
        Upload(verts, VkBufferUsageFlags.VertexBufferBit, out _vbo, out _vboAlloc);
        Upload(indices, VkBufferUsageFlags.IndexBufferBit, out _ibo, out _iboAlloc);
    }

    private void Upload<T>(ReadOnlySpan<T> data, VkBufferUsageFlags usage, out VkBuffer buf, out VmaAllocation alloc) where T : unmanaged
    {
        var size = ByteSize.Of(data);
        _r.Allocator.CreateBuffer(
            new VkBufferCreateInfo { Size = size, Usage = usage },
            new VmaAllocationCreateInfo { Usage = VmaMemoryUsage.Auto, Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit },
            out buf, out alloc, out var info);
        data.CopyTo(new Span<T>((void*)info.PMappedData, data.Length));
        _r.Allocator.FlushAllocation(alloc, ByteSize.Zero, size);
    }

    public static Mesh3D Cube(VulkanRenderer r)
    {
        var verts = new List<MeshVertex>(24);
        var idx = new List<uint>(36);
        void Face(float3 n, float3 u, float3 v)
        {
            uint b = (uint)verts.Count;
            float2[] uvs = [new(0, 0), new(1, 0), new(1, 1), new(0, 1)];
            float[] su = [-0.5f, 0.5f, 0.5f, -0.5f];
            float[] sv = [-0.5f, -0.5f, 0.5f, 0.5f];
            for (int i = 0; i < 4; i++)
                verts.Add(new MeshVertex(
                    new float3(n.X * 0.5f + u.X * su[i] + v.X * sv[i], n.Y * 0.5f + u.Y * su[i] + v.Y * sv[i], n.Z * 0.5f + u.Z * su[i] + v.Z * sv[i]),
                    n, uvs[i]));
            idx.AddRange([b, b + 1, b + 2, b + 2, b + 3, b]);
        }
        Face(new(0, 0, 1), new(1, 0, 0), new(0, 1, 0));
        Face(new(0, 0, -1), new(-1, 0, 0), new(0, 1, 0));
        Face(new(1, 0, 0), new(0, 0, -1), new(0, 1, 0));
        Face(new(-1, 0, 0), new(0, 0, 1), new(0, 1, 0));
        Face(new(0, 1, 0), new(1, 0, 0), new(0, 0, -1));
        Face(new(0, -1, 0), new(1, 0, 0), new(0, 0, 1));
        return new Mesh3D(r, verts.ToArray(), idx.ToArray());
    }

    public static Mesh3D Plane(VulkanRenderer r, float halfSize)
    {
        float s = halfSize;
        MeshVertex[] v =
        [
            new(new(-s, 0, s), new(0, 1, 0), new(0, 0)),
            new(new(s, 0, s), new(0, 1, 0), new(1, 0)),
            new(new(s, 0, -s), new(0, 1, 0), new(1, 1)),
            new(new(-s, 0, -s), new(0, 1, 0), new(0, 1)),
        ];
        return new Mesh3D(r, v, [0u, 1, 2, 2, 3, 0]);
    }

    public static Mesh3D Sphere(VulkanRenderer r, int rings = 24, int sectors = 48)
    {
        var verts = new List<MeshVertex>();
        var idx = new List<uint>();
        for (int i = 0; i <= rings; i++)
        {
            float theta = i * MathF.PI / rings;
            for (int j = 0; j <= sectors; j++)
            {
                float phi = j * 2f * MathF.PI / sectors;
                var n = new float3(MathF.Sin(theta) * MathF.Cos(phi), MathF.Cos(theta), MathF.Sin(theta) * MathF.Sin(phi));
                verts.Add(new MeshVertex(n, n, new float2((float)j / sectors, (float)i / rings)));
            }
        }
        for (int i = 0; i < rings; i++)
            for (int j = 0; j < sectors; j++)
            {
                uint a = (uint)(i * (sectors + 1) + j), b = (uint)(a + sectors + 1);
                idx.AddRange([a, a + 1, b, a + 1, b + 1, b]);
            }
        return new Mesh3D(r, verts.ToArray(), idx.ToArray());
    }

    public void Dispose()
    {
        _r.Device.WaitIdle();
        _r.Allocator.DestroyBuffer(_vbo, _vboAlloc);
        _r.Allocator.DestroyBuffer(_ibo, _iboAlloc);
    }
}

public sealed class Material
{
    public string Name = "";
    public float3 EmissiveColor = new(1f, 1f, 1f);   
    public float AlphaCutoff = 0f;                
    public bool DoubleSided = false;
    public float4 BaseColor = new(1, 1, 1, 1);
    public float Metallic = 0f;        // 0 = диэлектрик, 1 = металл
    public float Roughness = 0.45f;    // 0 = зеркало, 1 = матовый
    public float Emissive = 0f;        // самосвечение
    public bool CastShadows = true;
    public static float RoughnessFromShininess(float shininess) =>
    MathF.Sqrt(2f / (MathF.Max(shininess, 1f) + 2f));
    public Texture2D? Albedo;
}

public readonly record struct DrawItem(Mesh3D Mesh, Material Material, float4x4 Transform);