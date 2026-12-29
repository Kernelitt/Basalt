// src/Basalt.Graphics/GpuParticles.cs
using Brutal;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

namespace Basalt.Graphics;

public struct Particle
{
    public float2 Position;
    public float2 Velocity;
    public float4 Color;
}   // 32

public sealed unsafe class GpuParticles : IDisposable
{
    private struct Push
    {
        public float2 ScreenSize;   // 0
        public float2 Attractor;    // 8
        public float Dt;            // 16
        public float Time;          // 20
        public uint Count;          // 24
        public float Radius;        // 28
        public float Gravity;       // 32
        public float Attract;       // 36
        public float Damping;       // 40
        public float Pad;           // 44
    }                               // 48

    private const string PushBlock = """
        layout(push_constant) uniform Push {
            vec2 screenSize; vec2 attractor; float dt; float time; uint count; float radius;
            float gravity; float attract; float damping; float pad;
        } push;
        """;

    private readonly VulkanRenderer _r;
    private readonly DeviceEx _device;
    private readonly VkBuffer _buffer;
    private readonly VmaAllocation _alloc;
    private readonly ByteSize _bufferSize;
    private readonly VkDescriptorSetLayout _setLayout;
    private readonly VkDescriptorPool _pool;
    private readonly VkDescriptorSet _set;
    private readonly VkPipelineLayout _layout;
    private readonly VkPipeline _compute;
    private readonly VkPipeline _draw;
    private readonly ShaderStages _drawStages;
    private readonly int _capacity;
    private readonly Random _rng = new(1234);
    private bool _disposed;

    public int Count { get; set; }
    public float Radius = 1.0f;
    public float Gravity = 0f;
    public float Attract = 300000f;
    public float Damping = 0.999f;

    public GpuParticles(VulkanRenderer renderer, int capacity = 1_000_000)
    {
        _r = renderer;
        _device = renderer.Device;
        _capacity = capacity;
        Count = capacity;
        _bufferSize = ByteSize.Of<Particle>(capacity);

        renderer.Allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = _bufferSize,
                Usage = VkBufferUsageFlags.StorageBufferBit | VkBufferUsageFlags.TransferDstBit,
                SharingMode = VkSharingMode.Exclusive,
            },
            new VmaAllocationCreateInfo { Usage = VmaMemoryUsage.Auto }, 
            out _buffer, out _alloc, out _);
        

        var binding = new VkDescriptorSetLayoutBinding
        {
            Binding = 0,
            DescriptorType = VkDescriptorType.StorageBuffer,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.VertexBit | VkShaderStageFlags.ComputeBit,
        };
        _setLayout = _device.CreateDescriptorSetLayout(
            new VkDescriptorSetLayoutCreateInfo { BindingCount = 1, Bindings = &binding }, null);

        var poolSize = new VkDescriptorPoolSize { Type = VkDescriptorType.StorageBuffer, DescriptorCount = 1 };
        _pool = _device.CreateDescriptorPool(
            new VkDescriptorPoolCreateInfo { MaxSets = 1, PoolSizeCount = 1, PoolSizes = &poolSize }, null);

        var layout = _setLayout;
        var allocInfo = new VkDescriptorSetAllocateInfo { DescriptorPool = _pool, DescriptorSetCount = 1, SetLayouts = &layout };
        VkDescriptorSet set = default;
        _device.AllocateDescriptorSets(allocInfo, new Span<VkDescriptorSet>(&set, 1));
        _set = set;

        var bufInfo = new VkDescriptorBufferInfo { Buffer = _buffer, Offset = new ByteSize64(0), Range = new ByteSize64(_bufferSize.Bytes) };
        _device.UpdateDescriptorSets([
            new VkWriteDescriptorSet
            {
                DstSet = _set, DstBinding = 0, DescriptorCount = 1,
                DescriptorType = VkDescriptorType.StorageBuffer, BufferInfo = &bufInfo,
            },
        ], []);

        var pushRange = new VkPushConstantRange
        {
            StageFlags = VkShaderStageFlags.VertexBit | VkShaderStageFlags.ComputeBit,
            Offset = (ByteSize32)0,
            Size = (ByteSize32)48,
        };
        _layout = _device.CreatePipelineLayout([_setLayout], [pushRange], null);

        var compModule = renderer.CompileShader(System.Text.Encoding.UTF8.GetBytes($$"""
            #version 450
            layout(local_size_x = 64) in;
            struct Particle { vec2 pos; vec2 vel; vec4 color; };
            layout(set = 0, binding = 0) buffer Particles { Particle p[]; } buf;
            {{PushBlock}}
            void main() {
                uint i = gl_GlobalInvocationID.x;
                if (i >= push.count) return;
                Particle pt = buf.p[i];
                vec2 d = push.attractor - pt.pos;
                float r2 = max(dot(d, d), 900.0);
                pt.vel += (d / sqrt(r2)) * (push.attract / r2) * push.dt;
                pt.vel.y += push.gravity * push.dt;
                pt.vel *= push.damping;
                pt.pos += pt.vel * push.dt;
                if (pt.pos.x < 0.0)               { pt.pos.x = 0.0;               pt.vel.x =  abs(pt.vel.x) * 0.75; }
                if (pt.pos.x > push.screenSize.x) { pt.pos.x = push.screenSize.x; pt.vel.x = -abs(pt.vel.x) * 0.75; }
                if (pt.pos.y < 0.0)               { pt.pos.y = 0.0;               pt.vel.y =  abs(pt.vel.y) * 0.75; }
                if (pt.pos.y > push.screenSize.y) { pt.pos.y = push.screenSize.y; pt.vel.y = -abs(pt.vel.y) * 0.75; }
                float s = clamp(length(pt.vel) / 700.0, 0.0, 1.0);
                pt.color = vec4(mix(vec3(0.15, 0.35, 0.95), vec3(1.0, 0.6, 0.15), s), 0.5);
                buf.p[i] = pt;
            }
            """), ShaderKind.ComputeShader);

        var name = "main"u8;
        fixed (byte* pName = name)
        {
            var stage = new VkPipelineShaderStageCreateInfo
            {
                Stage = VkShaderStageFlags.ComputeBit,
                Module = compModule,
                Name = pName,
            };
            _compute = _device.CreateComputePipeline(VkPipelineCache.NullHandle,
                new VkComputePipelineCreateInfo { Stage = stage, Layout = _layout }, null);
        }
        _device.DestroyShaderModule(compModule, null);

        var vert = renderer.CompileShader(System.Text.Encoding.UTF8.GetBytes($$"""
            #version 450
            struct Particle { vec2 pos; vec2 vel; vec4 color; };
            layout(set = 0, binding = 0) readonly buffer Particles { Particle p[]; } buf;
            {{PushBlock}}
            layout(location = 0) out vec4 vColor;
            void main() {
                vec2 corners[6] = vec2[6](
                    vec2(-1,-1), vec2(1,-1), vec2(1,1),
                    vec2(-1,-1), vec2(1,1), vec2(-1,1));
                Particle pt = buf.p[gl_InstanceIndex];
                vec2 p = pt.pos + corners[gl_VertexIndex] * push.radius;
                vec2 ndc = p / push.screenSize * 2.0 - 1.0;
                ndc.y = -ndc.y;
                gl_Position = vec4(ndc, 0.0, 1.0);
                vColor = pt.color;
            }
            """), ShaderKind.VertexShader);
        var frag = renderer.CompileShader("""
            #version 450
            layout(location = 0) in vec4 vColor;
            layout(location = 0) out vec4 outColor;
            void main() { outColor = vColor; }
            """u8, ShaderKind.FragmentShader);
        _drawStages = new ShaderStages(_device,
            [Presets.ShaderStage.Vertex(vert), Presets.ShaderStage.Fragment(frag)], null);

        var emptyInput = new VkPipelineVertexInputStateCreateInfo
        {
            VertexBindingDescriptionCount = 0,
            VertexAttributeDescriptionCount = 0,
        };
        var colorFormat = renderer.ColorFormat;
        var rendering = new VkPipelineRenderingCreateInfo { ColorAttachmentCount = 1, ColorAttachmentFormats = &colorFormat };
        var viewportState = new VkPipelineViewportStateCreateInfo { ViewportCount = 1, ScissorCount = 1 };
        var dynStates = stackalloc VkDynamicState[] { VkDynamicState.Viewport, VkDynamicState.Scissor };
        var dynamicState = new VkPipelineDynamicStateCreateInfo { DynamicStateCount = 2, DynamicStates = dynStates };
        var additive = new VkPipelineColorBlendAttachmentState
        {
            BlendEnable = true,
            SrcColorBlendFactor = VkBlendFactor.SrcAlpha,
            DstColorBlendFactor = VkBlendFactor.One,
            ColorBlendOp = VkBlendOp.Add,
            SrcAlphaBlendFactor = VkBlendFactor.One,
            DstAlphaBlendFactor = VkBlendFactor.One,
            AlphaBlendOp = VkBlendOp.Add,
            ColorWriteMask = VkColorComponentFlags.RBit | VkColorComponentFlags.GBit | VkColorComponentFlags.BBit | VkColorComponentFlags.ABit,
        };
        var blend = new VkPipelineColorBlendStateCreateInfo { AttachmentCount = 1, Attachments = &additive };
        var raster = new VkPipelineRasterizationStateCreateInfo
        {
            PolygonMode = VkPolygonMode.Fill,
            CullMode = VkCullModeFlags.None,
            FrontFace = VkFrontFace.Clockwise,
            LineWidth = 1f,
        };
        _draw = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, new VkGraphicsPipelineCreateInfo
        {
            Next = &rendering,
            StageCount = _drawStages.Count,
            Stages = _drawStages,
            VertexInputState = &emptyInput,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &viewportState,
            DynamicState = &dynamicState,
            RasterizationState = &raster,
            MultisampleState = Presets.Multisample.None,
            ColorBlendState = &blend,
            Layout = _layout,
        }, null);

        Logs.Render.Info($"GpuParticles: capacity {capacity}, {(_bufferSize.Bytes / (1024.0 * 1024.0)):F1} MB storage buffer");
    }

    public void Reset(float2 screen)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        _r.Allocator.CreateBuffer(
            new VkBufferCreateInfo { Size = _bufferSize, Usage = VkBufferUsageFlags.TransferSrcBit },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
            },
            out var staging, out var stagingAlloc, out var info);

        var ptr = (Particle*)(void*)info.PMappedData;
        for (int i = 0; i < _capacity; i++) ptr[i] = MakeParticle(screen);
        _r.Allocator.FlushAllocation(stagingAlloc, ByteSize.Zero, _bufferSize);

        var dst = _buffer;
        var size = _bufferSize;
        _r.SubmitOneShot(cmd =>
        {
            cmd.CopyBuffer(staging, dst,
            [
                new VkBufferCopy
            {
                SrcOffset = new ByteSize64(0),
                DstOffset = new ByteSize64(0),
                Size = new ByteSize64(size.Bytes),
            },
        ]);
            cmd.PipelineBarrier(
                VkPipelineStageFlags.TransferBit,
                VkPipelineStageFlags.ComputeShaderBit | VkPipelineStageFlags.VertexShaderBit,
                VkDependencyFlags.None,
                [],
                [
                    new VkBufferMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.TransferWriteBit,
                    DstAccessMask = VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Buffer = dst, Offset = ByteSize.Zero, Size = size,
                },
                ],
                []);
        });

        _r.Allocator.DestroyBuffer(staging, stagingAlloc);
        Logs.Render.Info($"Particles reset: {_capacity:N0} in {sw.ElapsedMilliseconds} ms");
    }

    private Particle MakeParticle(float2 screen)
    {
        double a = _rng.NextDouble() * MathF.Tau;
        double r = Math.Sqrt(_rng.NextDouble()) * MathF.Min(screen.X, screen.Y) * 0.35;
        return new Particle
        {
            Position = new float2(
                screen.X * 0.5f + (float)(Math.Cos(a) * r),
                screen.Y * 0.4f + (float)(Math.Sin(a) * r)),
            Velocity = new float2((float)(_rng.NextDouble() * 200 - 100), (float)(_rng.NextDouble() * 200 - 100)),
            Color = new float4(0.2f, 0.4f, 0.9f, 0.5f),
        };
    }

    private Push MakePush(float dt, float time, float2 screen, float2 attractor) => new()
    {
        ScreenSize = screen,
        Attractor = attractor,
        Dt = MathF.Min(dt, 1f / 30f),
        Time = time,
        Count = (uint)Math.Clamp(Count, 0, _capacity),
        Radius = Radius,
        Gravity = Gravity,
        Attract = Attract,
        Damping = Damping,
    };

    public void Simulate(CommandBuffer cmd, float dt, float time, float2 screen, float2 attractor)
    {
        var push = MakePush(dt, time, screen, attractor);
        cmd.BindPipeline(VkPipelineBindPoint.Compute, _compute);
        cmd.BindDescriptorSets(VkPipelineBindPoint.Compute, _layout, 0, [_set], []);
        cmd.PushConstants(_layout, VkShaderStageFlags.ComputeBit, ByteSize.Zero, push);
        cmd.Dispatch((Count + 63) / 64, 1, 1);

        cmd.PipelineBarrier(
            VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.VertexShaderBit,
            VkDependencyFlags.None,
            [],
            [
                new VkBufferMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                    DstAccessMask = VkAccessFlags.ShaderReadBit,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Buffer = _buffer, Offset = ByteSize.Zero, Size = _bufferSize,
                },
            ],
            []);
    }

    public void Draw(CommandBuffer cmd)
    {
        cmd.BindPipeline(VkPipelineBindPoint.Graphics, _draw);
        cmd.BindDescriptorSets(VkPipelineBindPoint.Graphics, _layout, 0, [_set], []);
        cmd.PushConstants(_layout, VkShaderStageFlags.VertexBit, ByteSize.Zero,
            MakePush(0, 0, _lastScreen, _lastAttractor));
        cmd.Draw(6, Math.Clamp(Count, 0, _capacity), 0, 0);
    }

    private float2 _lastScreen, _lastAttractor;
    public void SetFrame(float2 screen, float2 attractor) { _lastScreen = screen; _lastAttractor = attractor; }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _device.WaitIdle();
        _device.DestroyPipeline(_draw, null);
        _device.DestroyPipeline(_compute, null);
        _device.DestroyPipelineLayout(_layout, null);
        _drawStages.Dispose();
        _device.DestroyDescriptorPool(_pool, null);
        _device.DestroyDescriptorSetLayout(_setLayout, null);
        _r.Allocator.DestroyBuffer(_buffer, _alloc);
    }
}