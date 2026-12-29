// src/Basalt.Graphics/RtBvh.cs
using Brutal.Numerics;

namespace Basalt.Graphics;

public static class RtBvh
{
    public static (RtBvhNode[] Nodes, uint[] Indices, uint[] TriMaterial) Build(RtScene scene)
    {
        int triCount = scene.TriangleCount;
        var order = Enumerable.Range(0, triCount).ToArray();
        var centroids = new float3[triCount];
        var boundsMin = new float3[triCount];
        var boundsMax = new float3[triCount];
        var v = scene.Vertices;
        var idx = scene.Indices;

        for (int t = 0; t < triCount; t++)
        {
            var a = v[(int)idx[t * 3]].Position;
            var b = v[(int)idx[t * 3 + 1]].Position;
            var c = v[(int)idx[t * 3 + 2]].Position;
            centroids[t] = new float3((a.X + b.X + c.X) / 3f, (a.Y + b.Y + c.Y) / 3f, (a.Z + b.Z + c.Z) / 3f);
            boundsMin[t] = new float3(MathF.Min(a.X, MathF.Min(b.X, c.X)), MathF.Min(a.Y, MathF.Min(b.Y, c.Y)), MathF.Min(a.Z, MathF.Min(b.Z, c.Z)));
            boundsMax[t] = new float3(MathF.Max(a.X, MathF.Max(b.X, c.X)), MathF.Max(a.Y, MathF.Max(b.Y, c.Y)), MathF.Max(a.Z, MathF.Max(b.Z, c.Z)));
        }

        var comparers = new IComparer<int>[]
        {
            Comparer<int>.Create((x, y) => centroids[x].X.CompareTo(centroids[y].X)),
            Comparer<int>.Create((x, y) => centroids[x].Y.CompareTo(centroids[y].Y)),
            Comparer<int>.Create((x, y) => centroids[x].Z.CompareTo(centroids[y].Z)),
        };

        var nodes = new List<RtBvhNode>(triCount * 2 + 1);
        if (triCount > 0) Build(0, triCount);

        var outIdx = new uint[triCount * 3];
        var outMat = new uint[triCount];
        for (int t = 0; t < triCount; t++)
        {
            int src = order[t];
            outIdx[t * 3] = idx[src * 3];
            outIdx[t * 3 + 1] = idx[src * 3 + 1];
            outIdx[t * 3 + 2] = idx[src * 3 + 2];
            outMat[t] = scene.TriMaterial[src];
        }
        Logs.Render.Info($"BVH: {triCount} triangles → {nodes.Count} nodes");
        return ([.. nodes], outIdx, outMat);

        int Build(int start, int count)
        {
            int self = nodes.Count;
            nodes.Add(default);

            var mn = new float3(float.MaxValue, float.MaxValue, float.MaxValue);
            var mx = new float3(float.MinValue, float.MinValue, float.MinValue);
            var cmn = mn; var cmx = mx;
            for (int i = start; i < start + count; i++)
            {
                int t = order[i];
                mn = new float3(MathF.Min(mn.X, boundsMin[t].X), MathF.Min(mn.Y, boundsMin[t].Y), MathF.Min(mn.Z, boundsMin[t].Z));
                mx = new float3(MathF.Max(mx.X, boundsMax[t].X), MathF.Max(mx.Y, boundsMax[t].Y), MathF.Max(mx.Z, boundsMax[t].Z));
                cmn = new float3(MathF.Min(cmn.X, centroids[t].X), MathF.Min(cmn.Y, centroids[t].Y), MathF.Min(cmn.Z, centroids[t].Z));
                cmx = new float3(MathF.Max(cmx.X, centroids[t].X), MathF.Max(cmx.Y, centroids[t].Y), MathF.Max(cmx.Z, centroids[t].Z));
            }
            const float eps = 1e-4f;
            mn = new float3(mn.X - eps, mn.Y - eps, mn.Z - eps);
            mx = new float3(mx.X + eps, mx.Y + eps, mx.Z + eps);

            if (count <= 4)
            {
                nodes[self] = new RtBvhNode
                {
                    Min = new float4(mn.X, mn.Y, mn.Z, 0),
                    Max = new float4(mx.X, mx.Y, mx.Z, 0),
                    Left = -1,
                    First = start,
                    Count = count,
                };
                return self;
            }

            float ex = cmx.X - cmn.X, ey = cmx.Y - cmn.Y, ez = cmx.Z - cmn.Z;
            int axis = ex >= ey && ex >= ez ? 0 : ey >= ez ? 1 : 2;
            Array.Sort(order, start, count, comparers[axis]);
            int mid = count / 2;
            int left = Build(start, mid);
            int right = Build(start + mid, count - mid);
            nodes[self] = new RtBvhNode
            {
                Min = new float4(mn.X, mn.Y, mn.Z, 0),
                Max = new float4(mx.X, mx.Y, mx.Z, 0),
                Left = left,
                Right = right,
                First = 0,
                Count = 0,
            };
            return self;
        }
    }
}