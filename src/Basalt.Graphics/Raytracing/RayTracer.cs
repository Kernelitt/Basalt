// src/Basalt.Graphics/RayTracer.cs
using Brutal;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

namespace Basalt.Graphics;

public sealed unsafe class RayTracer : IDisposable
{
    private struct Push
    {
        public float4 P0; // camPos, tanHalfFov
        public float4 P1; // front, aspect
        public float4 P2; // right, samplesBefore
        public float4 P3; // up, frameIndex
        public float4 P4; // sunDir, sunIntensity
        public float4 P5; // sunColor, sunAngularSize
        public float4 P6; // skyTop, bounces
        public float4 P7; // skyBottom, nodeCount
    }

    private readonly VulkanRenderer _r;
    private readonly DeviceEx _device;
    private readonly VkFormat _format = VkFormat.R32G32B32A32SFloat;

    private VkImage[] _accum = [], _gbuf = [];
    private VmaAllocation[] _accumAlloc = [], _gbufAlloc = [];
    private VkImageView[] _accumView = [], _gbufView = [];
    private VkDescriptorSet[] _traceSets = [], _accumSampled = [], _gbufSampled = [];
    private int[] _samples = [];
    private bool[] _everTraced = [];
    private int _w, _h;

    private readonly DescriptorSetLayoutEx _traceLayout;
    private readonly DescriptorPoolEx _tracePool;
    private readonly VkPipelineLayout _computeLayout;
    private readonly VkPipeline _compute;
    private readonly VkPipelineLayout _displayLayout;
    private readonly VkPipeline _display;
    private readonly ShaderStages _displayStages;
    private readonly VkSampler _sampler;

    private VkBuffer _vBuf, _iBuf, _mBuf, _tBuf, _nBuf;
    private VmaAllocation _vAlloc, _iAlloc, _mAlloc, _tAlloc, _nAlloc;
    private int _nodeCount, _triCount;
    private bool _sceneUploaded;

    private uint _frame;
    private bool _disposed;

    public int Bounces = 4;
    public float3 SunDirection = new(0.5f, 0.8f, 0.3f);
    public float3 SunColor = new(1f, 0.95f, 0.85f);
    public float SunIntensity = 4f;
    public float SunAngularSize = 0.03f;
    public float3 SkyTop = new(0.35f, 0.55f, 0.9f);
    public float3 SkyBottom = new(0.12f, 0.11f, 0.10f);
    public int DenoiseSamples = 32;   
    public int TriangleCount => _triCount;
    public int MaxSamples => _samples.Length > 0 ? _samples.Max() : 0;

    public RayTracer(VulkanRenderer renderer, HdrPipeline? hdr = null)
    {
        _r = renderer;
        _device = renderer.Device;
        int n = renderer.FramesInFlight;

        _sampler = _device.CreateSampler(new VkSamplerCreateInfo
        {
            MagFilter = VkFilter.Nearest,
            MinFilter = VkFilter.Nearest,
            AddressModeU = VkSamplerAddressMode.ClampToEdge,
            AddressModeV = VkSamplerAddressMode.ClampToEdge,
            AddressModeW = VkSamplerAddressMode.ClampToEdge,
            MaxLod = 1f,
        }, null);

        Span<VkDescriptorSetLayoutBinding> tb =
        [
            new() { Binding = 0, DescriptorType = VkDescriptorType.StorageImage, DescriptorCount = 1, StageFlags = VkShaderStageFlags.ComputeBit },
            new() { Binding = 1, DescriptorType = VkDescriptorType.StorageImage, DescriptorCount = 1, StageFlags = VkShaderStageFlags.ComputeBit },
            new() { Binding = 2, DescriptorType = VkDescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = VkShaderStageFlags.ComputeBit },
            new() { Binding = 3, DescriptorType = VkDescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = VkShaderStageFlags.ComputeBit },
            new() { Binding = 4, DescriptorType = VkDescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = VkShaderStageFlags.ComputeBit },
            new() { Binding = 5, DescriptorType = VkDescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = VkShaderStageFlags.ComputeBit },
            new() { Binding = 6, DescriptorType = VkDescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = VkShaderStageFlags.ComputeBit },
        ];
        _traceLayout = _device.CreateDescriptorSetLayout(
            new DescriptorSetLayoutEx.CreateInfo { Bindings = tb }, null);

        Span<VkDescriptorPoolSize> ps =
        [
            new() { Type = VkDescriptorType.StorageImage, DescriptorCount = n * 2 },
            new() { Type = VkDescriptorType.StorageBuffer, DescriptorCount = n * 5 },
        ];
        _tracePool = _device.CreateDescriptorPool(
            new DescriptorPoolEx.CreateInfo
            {
                Flags = VkDescriptorPoolCreateFlags.FreeDescriptorSetBit,
                MaxSets = n,
                PoolSizes = ps,
            }, null);

        var computePush = new VkPushConstantRange
        { StageFlags = VkShaderStageFlags.ComputeBit, Offset = (ByteSize32)0, Size = (ByteSize32)128 };
        _computeLayout = _device.CreatePipelineLayout([_traceLayout.Handle], [computePush], null);

        var compModule = renderer.CompileShader(System.Text.Encoding.UTF8.GetBytes("""
            #version 450
            layout(local_size_x = 8, local_size_y = 8) in;
            layout(set = 0, binding = 0, rgba32f) uniform image2D accum;
            layout(set = 0, binding = 1, rgba32f) uniform image2D gbuf;
            struct Vertex { vec3 pos; vec3 nrm; vec2 uv; };
            struct Material { vec4 albedo; vec4 emissive; vec4 flags; };
            struct Node { vec4 mn; vec4 mx; int left; int right; int first; int count; };
            layout(set = 0, binding = 2) readonly buffer Verts { Vertex v[]; } verts;
            layout(set = 0, binding = 3) readonly buffer Idx { uint i[]; } idx;
            layout(set = 0, binding = 4) readonly buffer Mats { Material m[]; } mats;
            layout(set = 0, binding = 5) readonly buffer TriMat { uint m[]; } triMat;
            layout(set = 0, binding = 6) readonly buffer Nodes { Node n[]; } nodes;
            layout(push_constant) uniform Push {
                vec4 p0; vec4 p1; vec4 p2; vec4 p3; vec4 p4; vec4 p5; vec4 p6; vec4 p7;
            } push;

            uint rngState;
            float Rand() {
                rngState = rngState * 747796405u + 2891336453u;
                uint w = ((rngState >> ((rngState >> 28u) + 4u)) ^ rngState) * 277803737u;
                w = (w >> 22u) ^ w;
                return float(w) * (1.0 / 4294967296.0);
            }
            uint Pcg(uint v) {
                uint s = v * 747796405u + 2891336453u;
                uint w = ((s >> ((s >> 28u) + 4u)) ^ s) * 277803737u;
                return (w >> 22u) ^ w;
            }

            vec3 Hemisphere(vec3 n) {
                float u1 = Rand(), u2 = Rand();
                float r = sqrt(u1), phi = 6.2831853 * u2;
                vec3 t = abs(n.x) > 0.9 ? vec3(0, 0, 1) : vec3(1, 0, 0);
                vec3 b = normalize(cross(n, t));
                vec3 u = cross(b, n);
                return normalize(b * (r * cos(phi)) + u * (r * sin(phi)) + n * sqrt(max(0.0, 1.0 - u1)));
            }

            bool HitAabb(vec3 ro, vec3 inv, vec3 mn, vec3 mx, float tMax) {
                vec3 t0 = (mn - ro) * inv, t1 = (mx - ro) * inv;
                vec3 sm = min(t0, t1), bg = max(t0, t1);
                float tn = max(max(sm.x, sm.y), sm.z);
                float tf = min(min(bg.x, bg.y), bg.z);
                return tf >= max(tn, 0.0) && tn < tMax;
            }

            vec3 gNormal; float gDepth;

            bool Trace(vec3 ro, vec3 rd, out float bestT, out vec3 bestN, out int bestMat) {
                bestT = 1e30; bestMat = -1; bestN = vec3(0, 1, 0);
                vec3 inv = 1.0 / rd;
                int stack[32]; int sp = 0;
                int visits = 0;
                stack[sp++] = 0;
                while (sp > 0 && visits < 256) {
                    visits++;
                    Node nd = nodes.n[stack[--sp]];
                    if (!HitAabb(ro, inv, nd.mn.xyz, nd.mx.xyz, bestT)) continue;
                    if (nd.count > 0) {
                        for (int k = 0; k < nd.count; k++) {
                            uint t = uint(nd.first + k);
                            Vertex a = verts.v[idx.i[t * 3]];
                            Vertex b = verts.v[idx.i[t * 3 + 1]];
                            Vertex c = verts.v[idx.i[t * 3 + 2]];
                            vec3 e1 = b.pos - a.pos, e2 = c.pos - a.pos;
                            vec3 pv = cross(rd, e2);
                            float det = dot(e1, pv);
                            if (abs(det) < 1e-9) continue;
                            float invDet = 1.0 / det;
                            vec3 tv = ro - a.pos;
                            float u = dot(tv, pv) * invDet;
                            if (u < 0.0 || u > 1.0) continue;
                            vec3 qv = cross(tv, e1);
                            float v = dot(rd, qv) * invDet;
                            if (v < 0.0 || u + v > 1.0) continue;
                            float tt = dot(e2, qv) * invDet;
                            if (tt < 1e-3 || tt >= bestT) continue;
                            float w = 1.0 - u - v;
                            bestT = tt;
                            bestN = normalize(a.nrm * w + b.nrm * u + c.nrm * v);
                            bestMat = int(triMat.m[t]);
                        }
                    } else if (sp < 30) {
                        stack[sp++] = nd.left;
                        stack[sp++] = nd.right;
                    }
                }
                return bestMat >= 0;
            }

            vec3 Sky(vec3 rd) {
                float h = clamp(rd.y * 0.5 + 0.5, 0.0, 1.0);
                vec3 c = mix(push.p7.rgb, push.p6.rgb, h);
                float s = max(dot(rd, normalize(push.p4.xyz)), 0.0);
                c += push.p5.rgb * push.p4.w * pow(s, 900.0);
                return c;
            }

            vec3 Radiance(vec3 ro, vec3 rd) {
                vec3 acc = vec3(0.0), thr = vec3(1.0);
                gNormal = vec3(0.0); gDepth = 1e30;
                int bounces = int(push.p6.w);
                for (int b = 0; b < bounces; b++) {
                    float t; vec3 n; int mi;
                    if (!Trace(ro, rd, t, n, mi)) { acc += thr * Sky(rd); break; }
                    if (b == 0) { gNormal = n; gDepth = t; }
                    Material mat = mats.m[mi];
                    vec3 p = ro + rd * t;
                    vec3 albedo = mat.albedo.rgb;
                    if (mat.flags.x > 0.5) {
                        vec2 g = floor(p.xz * 0.5);
                        albedo = mix(vec3(0.16), vec3(0.72), mod(g.x + g.y, 2.0));
                    }
                    float metal = clamp(mat.albedo.w, 0.0, 1.0);
                    float rough = clamp(mat.emissive.w, 0.02, 1.0);
                    acc += thr * mat.emissive.rgb;

                    vec3 L = normalize(push.p4.xyz);
                    vec3 sd = normalize(mix(L, Hemisphere(L), push.p5.w));
                    float ndl = max(dot(n, sd), 0.0);
                    if (ndl > 0.0) {
                        float st; vec3 sn; int sm;
                        if (!Trace(p + n * 1e-3, sd, st, sn, sm))
                            acc += thr * albedo * (1.0 - metal) * push.p5.rgb * push.p4.w * ndl / 3.14159265;
                    }

                    float specProb = mix(0.04, 1.0, metal);
                    if (Rand() < specProb) {
                        rd = normalize(mix(reflect(rd, n), Hemisphere(n), rough * rough));
                        thr *= mix(vec3(1.0), albedo, metal);
                    } else {
                        rd = Hemisphere(n);
                        thr *= albedo;
                    }
                    ro = p + n * 1e-3;
                    if (max(max(thr.x, thr.y), thr.z) < 0.01) break;
                }
                return acc;
            }

            void main() {
                ivec2 px = ivec2(gl_GlobalInvocationID.xy);
                ivec2 size = imageSize(accum);
                if (px.x >= size.x || px.y >= size.y) return;
                if (int(push.p7.w) == 0) { imageStore(accum, px, vec4(0.0)); return; }
                rngState = Pcg(uint(px.x) * 1973u + uint(px.y) * 9277u + uint(push.p3.w) * 26699u) | 1u;

                vec2 jitter = vec2(Rand(), Rand());
                vec2 uv = (vec2(px) + jitter) / vec2(size) * 2.0 - 1.0;
                uv.y = -uv.y;
                vec3 dir = normalize(push.p1.xyz
                    + push.p2.xyz * (uv.x * push.p1.w * push.p0.w)
                    + push.p3.xyz * (uv.y * push.p0.w));

                vec3 col = min(Radiance(push.p0.xyz, dir), vec3(24.0));
                vec3 prev = push.p2.w > 0.5 ? imageLoad(accum, px).rgb : vec3(0.0);
                imageStore(accum, px, vec4(prev + col, 0.0));
                imageStore(gbuf, px, vec4(gNormal, gDepth));
            }
            """), ShaderKind.ComputeShader);

        var name = "main"u8;
        fixed (byte* pName = name)
        {
            var stage = new VkPipelineShaderStageCreateInfo
            { Stage = VkShaderStageFlags.ComputeBit, Module = compModule, Name = pName };
            _compute = _device.CreateComputePipeline(VkPipelineCache.NullHandle,
                new VkComputePipelineCreateInfo { Stage = stage, Layout = _computeLayout }, null);
        }
        _device.DestroyShaderModule(compModule, null);

        var texLayout = renderer.TextureSetLayout;
        var dispPush = new VkPushConstantRange
        { StageFlags = VkShaderStageFlags.FragmentBit, Offset = (ByteSize32)0, Size = (ByteSize32)16 };
        _displayLayout = _device.CreatePipelineLayout([texLayout, texLayout], [dispPush], null);

        var vert = renderer.CompileShader("""
            #version 450
            layout(location = 0) out vec2 vUv;
            void main() {
                vec2 p = vec2((gl_VertexIndex << 1) & 2, gl_VertexIndex & 2);
                vUv = p;
                gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
            }
            """u8, ShaderKind.VertexShader);
        var frag = renderer.CompileShader("""
            #version 450
            layout(set = 0, binding = 0) uniform sampler2D accumTex;
            layout(set = 1, binding = 0) uniform sampler2D gbufTex;
            layout(push_constant) uniform P { vec4 p; } push;  // x=samples, y=denoiseUntil
            layout(location = 0) in vec2 vUv;
            layout(location = 0) out vec4 outColor;
            void main() {
                ivec2 px = ivec2(gl_FragCoord.xy);
                float samples = max(push.p.x, 1.0);
                float strength = clamp(1.0 - samples / max(push.p.y, 1.0), 0.0, 1.0);
                int r = int(floor(strength * 2.0 + 0.5));
                vec4 g0 = texelFetch(gbufTex, px, 0);
                vec3 sum = vec3(0.0); float wsum = 0.0;
                for (int x = -2; x <= 2; x++)
                    for (int y = -2; y <= 2; y++) {
                        if (abs(x) > r || abs(y) > r) continue;
                        ivec2 q = clamp(px + ivec2(x, y), ivec2(0), textureSize(accumTex, 0) - 1);
                        vec4 g = texelFetch(gbufTex, q, 0);
                        float wn = pow(max(dot(g.xyz, g0.xyz), 0.0), 32.0);
                        float wd = exp(-abs(g.w - g0.w) * 8.0 / max(g0.w, 0.1));
                        float w = wn * wd;
                        sum += texelFetch(accumTex, q, 0).rgb * w;
                        wsum += w;
                    }
                vec3 c = wsum > 0.0 ? sum / wsum : texelFetch(accumTex, px, 0).rgb;
                outColor = vec4(c / samples, 1.0);
            }
            """u8, ShaderKind.FragmentShader);
        _displayStages = new ShaderStages(_device,
            [Presets.ShaderStage.Vertex(vert), Presets.ShaderStage.Fragment(frag)], null);

        var emptyInput = new VkPipelineVertexInputStateCreateInfo
        { VertexBindingDescriptionCount = 0, VertexAttributeDescriptionCount = 0 };
        var colorFormat = hdr?.Format ?? renderer.ColorFormat;
        var depthFormat = hdr?.DepthFormat ?? renderer.DepthFormat;
        var rendering = new VkPipelineRenderingCreateInfo
        { ColorAttachmentCount = 1, ColorAttachmentFormats = &colorFormat, DepthAttachmentFormat = depthFormat };
        var vpState = new VkPipelineViewportStateCreateInfo { ViewportCount = 1, ScissorCount = 1 };
        var dyn = stackalloc VkDynamicState[] { VkDynamicState.Viewport, VkDynamicState.Scissor };
        var dynState = new VkPipelineDynamicStateCreateInfo { DynamicStateCount = 2, DynamicStates = dyn };
        var noDepth = new VkPipelineDepthStencilStateCreateInfo { DepthTestEnable = false, DepthWriteEnable = false };
        var blendOff = new VkPipelineColorBlendAttachmentState
        {
            BlendEnable = false,
            ColorWriteMask = VkColorComponentFlags.RBit | VkColorComponentFlags.GBit | VkColorComponentFlags.BBit | VkColorComponentFlags.ABit,
        };
        var blend = new VkPipelineColorBlendStateCreateInfo { AttachmentCount = 1, Attachments = &blendOff };
        var raster = new VkPipelineRasterizationStateCreateInfo
        { PolygonMode = VkPolygonMode.Fill, CullMode = VkCullModeFlags.None, FrontFace = VkFrontFace.Clockwise, LineWidth = 1f };
        _display = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, new VkGraphicsPipelineCreateInfo
        {
            Next = &rendering,
            StageCount = _displayStages.Count,
            Stages = _displayStages,
            VertexInputState = &emptyInput,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &vpState,
            DynamicState = &dynState,
            RasterizationState = &raster,
            MultisampleState = Presets.Multisample.None,
            DepthStencilState = &noDepth,
            ColorBlendState = &blend,
            Layout = _displayLayout,
        }, null);

        Rebuild();
        _r.SwapchainRecreated += Rebuild;
        Logs.Render.Info("RayTracer: triangle BVH path tracer + bilateral denoise");
    }

    public void SetScene(RtScene scene)
    {
        _device.WaitIdle();
        FreeSceneBuffers();

        var (nodes, indices, triMat) = RtBvh.Build(scene);
        _nodeCount = nodes.Length;
        _triCount = indices.Length / 3;

        Upload(scene.Vertices.ToArray(), VkBufferUsageFlags.StorageBufferBit, out _vBuf, out _vAlloc);
        Upload(indices, VkBufferUsageFlags.StorageBufferBit, out _iBuf, out _iAlloc);
        Upload(scene.Materials.ToArray(), VkBufferUsageFlags.StorageBufferBit, out _mBuf, out _mAlloc);
        Upload(triMat, VkBufferUsageFlags.StorageBufferBit, out _tBuf, out _tAlloc);
        Upload(nodes, VkBufferUsageFlags.StorageBufferBit, out _nBuf, out _nAlloc);
        _sceneUploaded = true;

        for (int i = 0; i < _traceSets.Length; i++) UpdateTraceSet(i);
        Reset();
    }

    private void Upload<T>(T[] data, VkBufferUsageFlags usage, out VkBuffer buf, out VmaAllocation alloc) where T : unmanaged
    {
        var size = ByteSize.Of<T>(Math.Max(data.Length, 1));
        _r.Allocator.CreateBuffer(
            new VkBufferCreateInfo { Size = size, Usage = usage | VkBufferUsageFlags.TransferDstBit },
            new VmaAllocationCreateInfo { Usage = VmaMemoryUsage.Auto },
            out buf, out alloc, out _);
        if (data.Length == 0) return;

        _r.Allocator.CreateBuffer(
            new VkBufferCreateInfo { Size = size, Usage = VkBufferUsageFlags.TransferSrcBit },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
            },
            out var staging, out var stagingAlloc, out var info);
        data.CopyTo(new Span<T>((void*)info.PMappedData, data.Length));
        _r.Allocator.FlushAllocation(stagingAlloc, ByteSize.Zero, size);
        var dst = buf;
        var bytes = new ByteSize64(size.Bytes);
        _r.SubmitOneShot(cmd => cmd.CopyBuffer(staging, dst,
            [new VkBufferCopy { SrcOffset = new ByteSize64(0), DstOffset = new ByteSize64(0), Size = bytes }]));
        _r.Allocator.DestroyBuffer(staging, stagingAlloc);
    }

    private void FreeSceneBuffers()
    {
        if (!_vBuf.IsNull()) _r.Allocator.DestroyBuffer(_vBuf, _vAlloc);
        if (!_iBuf.IsNull()) _r.Allocator.DestroyBuffer(_iBuf, _iAlloc);
        if (!_mBuf.IsNull()) _r.Allocator.DestroyBuffer(_mBuf, _mAlloc);
        if (!_tBuf.IsNull()) _r.Allocator.DestroyBuffer(_tBuf, _tAlloc);
        if (!_nBuf.IsNull()) _r.Allocator.DestroyBuffer(_nBuf, _nAlloc);
        _vBuf = _iBuf = _mBuf = _tBuf = _nBuf = default;
        _sceneUploaded = false;
    }

    private void UpdateTraceSet(int i)
    {
        if (!_sceneUploaded || _accumView.Length <= i) return;
        var aInfo = new VkDescriptorImageInfo { ImageView = _accumView[i], ImageLayout = VkImageLayout.General };
        var gInfo = new VkDescriptorImageInfo { ImageView = _gbufView[i], ImageLayout = VkImageLayout.General };
        var vb = new VkDescriptorBufferInfo { Buffer = _vBuf, Offset = new ByteSize64(0), Range = VK.WHOLE_SIZE };
        var ib = new VkDescriptorBufferInfo { Buffer = _iBuf, Offset = new ByteSize64(0), Range = VK.WHOLE_SIZE };
        var mb = new VkDescriptorBufferInfo { Buffer = _mBuf, Offset = new ByteSize64(0), Range = VK.WHOLE_SIZE };
        var tb = new VkDescriptorBufferInfo { Buffer = _tBuf, Offset = new ByteSize64(0), Range = VK.WHOLE_SIZE };
        var nb = new VkDescriptorBufferInfo { Buffer = _nBuf, Offset = new ByteSize64(0), Range = VK.WHOLE_SIZE };
        var set = _traceSets[i];
        _device.UpdateDescriptorSets(
        [
            new VkWriteDescriptorSet { DstSet = set, DstBinding = 0, DescriptorCount = 1, DescriptorType = VkDescriptorType.StorageImage, ImageInfo = &aInfo },
            new VkWriteDescriptorSet { DstSet = set, DstBinding = 1, DescriptorCount = 1, DescriptorType = VkDescriptorType.StorageImage, ImageInfo = &gInfo },
            new VkWriteDescriptorSet { DstSet = set, DstBinding = 2, DescriptorCount = 1, DescriptorType = VkDescriptorType.StorageBuffer, BufferInfo = &vb },
            new VkWriteDescriptorSet { DstSet = set, DstBinding = 3, DescriptorCount = 1, DescriptorType = VkDescriptorType.StorageBuffer, BufferInfo = &ib },
            new VkWriteDescriptorSet { DstSet = set, DstBinding = 4, DescriptorCount = 1, DescriptorType = VkDescriptorType.StorageBuffer, BufferInfo = &mb },
            new VkWriteDescriptorSet { DstSet = set, DstBinding = 5, DescriptorCount = 1, DescriptorType = VkDescriptorType.StorageBuffer, BufferInfo = &tb },
            new VkWriteDescriptorSet { DstSet = set, DstBinding = 6, DescriptorCount = 1, DescriptorType = VkDescriptorType.StorageBuffer, BufferInfo = &nb },
        ], []);
    }

    public void Rebuild()
    {
        var e = _r.Extent;
        if (e.Width <= 0 || e.Height <= 0) return;
        if (e.Width == _w && e.Height == _h && _accum.Length > 0) return;

        _device.WaitIdle();
        DestroyTargets();
        _w = e.Width; _h = e.Height;
        int n = _r.FramesInFlight;
        _accum = new VkImage[n]; _gbuf = new VkImage[n];
        _accumAlloc = new VmaAllocation[n]; _gbufAlloc = new VmaAllocation[n];
        _accumView = new VkImageView[n]; _gbufView = new VkImageView[n];
        _traceSets = new VkDescriptorSet[n];
        _accumSampled = new VkDescriptorSet[n]; _gbufSampled = new VkDescriptorSet[n];
        _samples = new int[n]; _everTraced = new bool[n];

        var range = new VkImageSubresourceRange
        { AspectMask = VkImageAspectFlags.ColorBit, LevelCount = 1, LayerCount = 1 };

        for (int i = 0; i < n; i++)
        {
            CreateTarget(out _accum[i], out _accumAlloc[i], out _accumView[i], range);
            CreateTarget(out _gbuf[i], out _gbufAlloc[i], out _gbufView[i], range);

            var layout = _traceLayout.Handle;
            _traceSets[i] = _device.AllocateDescriptorSet(_tracePool, _traceLayout);

            _accumSampled[i] = SampledSet(_accumView[i]);
            _gbufSampled[i] = SampledSet(_gbufView[i]);
            UpdateTraceSet(i);
        }
        Logs.Render.Debug($"RayTracer targets: {_w}x{_h} × {n} slots");
    }

    private void CreateTarget(out VkImage img, out VmaAllocation alloc, out VkImageView view, VkImageSubresourceRange range)
    {
        _r.Allocator.CreateImage(new VkImageCreateInfo
        {
            ImageType = VkImageType._2D,
            Format = _format,
            Extent = new VkExtent3D { Width = _w, Height = _h, Depth = 1 },
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = VkSampleCountFlags._1Bit,
            Tiling = VkImageTiling.Optimal,
            Usage = VkImageUsageFlags.StorageBit | VkImageUsageFlags.SampledBit,
            SharingMode = VkSharingMode.Exclusive,
            InitialLayout = VkImageLayout.Undefined,
        }, new VmaAllocationCreateInfo { Usage = VmaMemoryUsage.Auto }, out img, out alloc, out _);
        view = _device.CreateImageView(new VkImageViewCreateInfo
        { Image = img, ViewType = VkImageViewType._2D, Format = _format, SubresourceRange = range }, null);
    }

    private VkDescriptorSet SampledSet(VkImageView view)
    {
        var set = _r.AllocateTextureSet();
        var info = new VkDescriptorImageInfo
        { Sampler = _sampler, ImageView = view, ImageLayout = VkImageLayout.ShaderReadOnlyOptimal };
        _device.UpdateDescriptorSets(
        [new VkWriteDescriptorSet { DstSet = set, DstBinding = 0, DescriptorCount = 1, DescriptorType = VkDescriptorType.CombinedImageSampler, ImageInfo = &info }], []);
        return set;
    }

    private void DestroyTargets()
    {
        for (int i = 0; i < _accum.Length; i++)
        {
            if (i < _accumSampled.Length) _r.FreeTextureSet(_accumSampled[i]);
            if (i < _gbufSampled.Length) _r.FreeTextureSet(_gbufSampled[i]);
            if (!_accumView[i].IsNull()) _device.DestroyImageView(_accumView[i], null);
            if (!_gbufView[i].IsNull()) _device.DestroyImageView(_gbufView[i], null);
            if (!_accum[i].IsNull()) _r.Allocator.DestroyImage(_accum[i], _accumAlloc[i]);
            if (!_gbuf[i].IsNull()) _r.Allocator.DestroyImage(_gbuf[i], _gbufAlloc[i]);
        }
        foreach (var s in _traceSets)
            if (!s.IsNull()) _device.FreeDescriptorSet(_tracePool, s);

        _accum = []; _gbuf = []; _accumAlloc = []; _gbufAlloc = [];
        _accumView = []; _gbufView = []; _traceSets = []; _accumSampled = []; _gbufSampled = [];
        _samples = []; _everTraced = [];
    }

    public void Reset()
    {
        for (int i = 0; i < _samples.Length; i++) _samples[i] = 0;
    }

    public void Trace(CommandBuffer cmd, Camera3D camera, float aspect)
    {
        if (_accum.Length == 0) { Rebuild(); if (_accum.Length == 0) return; }
        int slot = _r.FrameIndex;
        var range = new VkImageSubresourceRange
        { AspectMask = VkImageAspectFlags.ColorBit, LevelCount = 1, LayerCount = 1 };

        for (int k = 0; k < 2; k++)
        {
            var img = k == 0 ? _accum[slot] : _gbuf[slot];
            Barrier(cmd, img, range,
                _everTraced[slot] ? VkImageLayout.ShaderReadOnlyOptimal : VkImageLayout.Undefined,
                VkImageLayout.General,
                VkPipelineStageFlags.FragmentShaderBit, VkPipelineStageFlags.ComputeShaderBit,
                VkAccessFlags.ShaderReadBit, VkAccessFlags.ShaderWriteBit | VkAccessFlags.ShaderReadBit);
        }
        _everTraced[slot] = true;

        var f = camera.Front;
        var right = Mat4.Norm(Mat4.Cross(new float3(0, 1, 0), f));
        var up = Mat4.Cross(f, right);
        var sd = Mat4.Norm(SunDirection);
        var push = new Push
        {
            P0 = new float4(camera.Position.X, camera.Position.Y, camera.Position.Z, MathF.Tan(camera.FovY * 0.5f)),
            P1 = new float4(f.X, f.Y, f.Z, aspect),
            P2 = new float4(right.X, right.Y, right.Z, _samples[slot]),
            P3 = new float4(up.X, up.Y, up.Z, _frame),
            P4 = new float4(sd.X, sd.Y, sd.Z, SunIntensity),
            P5 = new float4(SunColor.X, SunColor.Y, SunColor.Z, SunAngularSize),
            P6 = new float4(SkyTop.X, SkyTop.Y, SkyTop.Z, Math.Clamp(Bounces, 1, 8)),
            P7 = new float4(SkyBottom.X, SkyBottom.Y, SkyBottom.Z, _sceneUploaded ? _nodeCount : 0),
        };

        cmd.BindPipeline(VkPipelineBindPoint.Compute, _compute);
        cmd.BindDescriptorSets(VkPipelineBindPoint.Compute, _computeLayout, 0, [_traceSets[slot]], []);
        cmd.PushConstants(_computeLayout, VkShaderStageFlags.ComputeBit, ByteSize.Zero, push);
        cmd.Dispatch((_w + 7) / 8, (_h + 7) / 8, 1);

        for (int k = 0; k < 2; k++)
        {
            var img = k == 0 ? _accum[slot] : _gbuf[slot];
            Barrier(cmd, img, range, VkImageLayout.General, VkImageLayout.ShaderReadOnlyOptimal,
                VkPipelineStageFlags.ComputeShaderBit, VkPipelineStageFlags.FragmentShaderBit,
                VkAccessFlags.ShaderWriteBit, VkAccessFlags.ShaderReadBit);
        }
        _samples[slot]++;
        _frame++;
    }

    public void Display(CommandBuffer cmd)
    {
        if (_accum.Length == 0) return;
        int slot = _r.FrameIndex;
        cmd.BindPipeline(VkPipelineBindPoint.Graphics, _display);
        cmd.BindDescriptorSets(VkPipelineBindPoint.Graphics, _displayLayout, 0, [_accumSampled[slot]], []);
        cmd.BindDescriptorSets(VkPipelineBindPoint.Graphics, _displayLayout, 1, [_gbufSampled[slot]], []);
        var p = new float4(Math.Max(_samples[slot], 1), DenoiseSamples, 0, 0);
        cmd.PushConstants(_displayLayout, VkShaderStageFlags.FragmentBit, ByteSize.Zero, p);
        cmd.Draw(3, 1, 0, 0);
    }

    private static void Barrier(CommandBuffer cmd, VkImage image, VkImageSubresourceRange range,
        VkImageLayout from, VkImageLayout to, VkPipelineStageFlags src, VkPipelineStageFlags dst,
        VkAccessFlags srcAcc, VkAccessFlags dstAcc)
    {
        cmd.PipelineBarrier(src, dst, VkDependencyFlags.None, [], [],
        [
            new VkImageMemoryBarrier
            {
                SrcAccessMask = srcAcc, DstAccessMask = dstAcc, OldLayout = from, NewLayout = to,
                SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED, DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                Image = image, SubresourceRange = range,
            },
        ]);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _r.SwapchainRecreated -= Rebuild;
        _device.WaitIdle();
        _device.DestroyPipeline(_compute, null);
        _device.DestroyPipeline(_display, null);
        _device.DestroyPipelineLayout(_computeLayout, null);
        _device.DestroyPipelineLayout(_displayLayout, null);
        _displayStages.Dispose();
        DestroyTargets();
        FreeSceneBuffers();
        _tracePool.Dispose();
        _traceLayout.Dispose();
        _device.DestroySampler(_sampler, null);
    }
}
