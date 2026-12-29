// src/Basalt.Graphics/SpriteBatcher.cs
using Brutal;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

namespace Basalt.Graphics;

public struct SpriteVertex(float2 position, float2 uv, float4 color)
{
    public float2 Position = position;
    public float2 Uv = uv;
    public float4 Color = color;
}

public sealed unsafe class SpriteBatcher : IDisposable
{
    private readonly VulkanRenderer _r;
    private readonly DeviceEx _device;
    private readonly int _maxVerts;
    private readonly VkBuffer[] _vbo;
    private readonly VmaAllocation[] _vboAlloc;
    private readonly SpriteVertex*[] _mapped;
    private readonly VkBuffer _ibo;
    private readonly VmaAllocation _iboAlloc;
    private readonly ShaderStages _shaders = null!;
    private readonly VkPipelineLayout _layout;
    private readonly VkPipeline _pipeline;

    private Texture2D? _tex;
    private SpriteVertex* _write;
    private int _batchStart;  
    private int _vertexOffset;
    private int _batchSprites;

    public int DrawCalls { get; private set; }
    public int SpritesDrawn { get; private set; }

    public SpriteBatcher(VulkanRenderer renderer, int maxSprites = 200_000)
    {
        _r = renderer;
        _device = renderer.Device;
        _maxVerts = maxSprites * 4;

        var frames = renderer.FramesInFlight;
        _vbo = new VkBuffer[frames];
        _vboAlloc = new VmaAllocation[frames];
        _mapped = new SpriteVertex*[frames];
        var vbSize = ByteSize.Of<SpriteVertex>(_maxVerts);
        for (var i = 0; i < frames; i++)
        {
            renderer.Allocator.CreateBuffer(
                new VkBufferCreateInfo { Size = vbSize, Usage = VkBufferUsageFlags.VertexBufferBit },
                new VmaAllocationCreateInfo
                {
                    Usage = VmaMemoryUsage.Auto,
                    Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
                },
                out _vbo[i], out _vboAlloc[i], out var info);
            _mapped[i] = (SpriteVertex*)(void*)info.PMappedData;
        }

        var indices = new uint[maxSprites * 6];
        for (var i = 0; i < maxSprites; i++)
        {
            uint b = (uint)(i * 4);
            var o = i * 6;
            indices[o] = b; indices[o + 1] = b + 1; indices[o + 2] = b + 2;
            indices[o + 3] = b + 2; indices[o + 4] = b + 3; indices[o + 5] = b;
        }
        var ibSize = ByteSize.Of(indices.AsSpan());
        renderer.Allocator.CreateBuffer(
            new VkBufferCreateInfo { Size = ibSize, Usage = VkBufferUsageFlags.IndexBufferBit },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
            },
            out _ibo, out _iboAlloc, out var ibInfo);
        indices.AsSpan().CopyTo(new Span<uint>((void*)ibInfo.PMappedData, indices.Length));
        renderer.Allocator.FlushAllocation(_iboAlloc, ByteSize.Zero, ibSize);

        var vert = renderer.CompileShader(
            """
            #version 450
            layout(location = 0) in vec2 position;
            layout(location = 1) in vec2 uv;
            layout(location = 2) in vec4 color;
            layout(location = 0) out vec2 vUv;
            layout(location = 1) out vec4 vColor;
            layout(push_constant) uniform Push { vec2 screenSize; } push;
            void main() {
                vec2 ndc = position / push.screenSize * 2.0 - 1.0;
                ndc.y = -ndc.y;
                gl_Position = vec4(ndc, 0.0, 1.0);
                vUv = uv; vColor = color;
            }
            """u8, ShaderKind.VertexShader);
        var frag = renderer.CompileShader(
            """
            #version 450
            layout(location = 0) in vec2 vUv;
            layout(location = 1) in vec4 vColor;
            layout(location = 0) out vec4 outColor;
            layout(set = 0, binding = 0) uniform sampler2D tex;
            void main() { outColor = texture(tex, vUv) * vColor; }
            """u8, ShaderKind.FragmentShader);
        _shaders = new ShaderStages(_device, [Presets.ShaderStage.Vertex(vert), Presets.ShaderStage.Fragment(frag)], null);

        var pushRange = new VkPushConstantRange { StageFlags = VkShaderStageFlags.VertexBit, Offset = (ByteSize32)0, Size = (ByteSize32)8 };
        var setLayout = renderer.TextureSetLayout;
        _layout = _device.CreatePipelineLayout([setLayout], [pushRange], null);

        var vertexInput = new VertexInput(1, 3).AddBindingWithAttributes<SpriteVertex>(0, 0, VkVertexInputRate.Vertex);
        var format = renderer.ColorFormat;
        var rendering = new VkPipelineRenderingCreateInfo { ColorAttachmentCount = 1, ColorAttachmentFormats = &format };
        var viewportState = new VkPipelineViewportStateCreateInfo { ViewportCount = 1, ScissorCount = 1 };
        var dynStates = stackalloc VkDynamicState[] { VkDynamicState.Viewport, VkDynamicState.Scissor };
        var dynamicState = new VkPipelineDynamicStateCreateInfo { DynamicStateCount = 2, DynamicStates = dynStates };
        var blendAtt = new VkPipelineColorBlendAttachmentState
        {
            BlendEnable = true,
            SrcColorBlendFactor = VkBlendFactor.SrcAlpha,
            DstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            ColorBlendOp = VkBlendOp.Add,
            SrcAlphaBlendFactor = VkBlendFactor.One,
            DstAlphaBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            AlphaBlendOp = VkBlendOp.Add,
            ColorWriteMask = VkColorComponentFlags.RBit | VkColorComponentFlags.GBit | VkColorComponentFlags.BBit | VkColorComponentFlags.ABit,
        };
        var blend = new VkPipelineColorBlendStateCreateInfo { AttachmentCount = 1, Attachments = &blendAtt };

        _pipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, new VkGraphicsPipelineCreateInfo
        {
            Next = &rendering,
            StageCount = _shaders.Count,
            Stages = _shaders,
            VertexInputState = vertexInput,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &viewportState,
            DynamicState = &dynamicState,
            RasterizationState = Presets.Rasterization.Fill.CullNone,
            MultisampleState = Presets.Multisample.None,
            ColorBlendState = &blend,
            Layout = _layout,
        }, null);

        Logs.Render.Info($"SpriteBatcher ready: capacity {maxSprites} sprites/frame");
    }

    public void Begin()
    {
        DrawCalls = 0;
        SpritesDrawn = 0;
        _tex = null;
        _batchStart = 0;
        _vertexOffset = 0;
        _batchSprites = 0;
        _write = _mapped[_r.FrameIndex];
    }

    public void Draw(Texture2D texture, float2 pos, float2 size, float4 color)
    {
        if (_vertexOffset + 4 > _maxVerts) return; 
        if (!ReferenceEquals(_tex, texture)) Flush();
        _tex = texture;

        float x1 = pos.X + size.X, y1 = pos.Y + size.Y;
        _write[0] = new SpriteVertex(pos, new float2(0, 0), color);
        _write[1] = new SpriteVertex(new float2(x1, pos.Y), new float2(1, 0), color);
        _write[2] = new SpriteVertex(new float2(x1, y1), new float2(1, 1), color);
        _write[3] = new SpriteVertex(new float2(pos.X, y1), new float2(0, 1), color);
        _write += 4;
        _vertexOffset += 4;
        _batchSprites++;
    }

    public void Draw(Texture2D texture, float2 pos, float2 size, float4 color, float rotation)
    {
        if (_vertexOffset + 4 > _maxVerts) return;
        if (!ReferenceEquals(_tex, texture)) Flush();
        _tex = texture;

        float cx = pos.X + size.X * 0.5f, cy = pos.Y + size.Y * 0.5f;
        float c = MathF.Cos(rotation), s = MathF.Sin(rotation);
        float hx = size.X * 0.5f, hy = size.Y * 0.5f;
        float2 Corner(float x, float y) => new(cx + x * c - y * s, cy + x * s + y * c);
        _write[0] = new SpriteVertex(Corner(-hx, -hy), new float2(0, 0), color);
        _write[1] = new SpriteVertex(Corner(hx, -hy), new float2(1, 0), color);
        _write[2] = new SpriteVertex(Corner(hx, hy), new float2(1, 1), color);
        _write[3] = new SpriteVertex(Corner(-hx, hy), new float2(0, 1), color);
        _write += 4;
        _vertexOffset += 4;
        _batchSprites++;
    }

    public void Flush()
    {
        if (_batchSprites == 0) return;
        var cmd = _r.CommandBuffer;
        cmd.BindPipeline(VkPipelineBindPoint.Graphics, _pipeline);
        var screen = new float2(_r.Extent.Width, _r.Extent.Height);
        cmd.PushConstants(_layout, VkShaderStageFlags.VertexBit, ByteSize.Zero, screen);
        cmd.BindDescriptorSets(VkPipelineBindPoint.Graphics, _layout, 0, [_tex!.Set], []);
        cmd.BindVertexBuffer(0, _vbo[_r.FrameIndex]);
        cmd.BindIndexBuffer(_ibo, ByteSize.Zero, VkIndexType.UInt32);
        cmd.DrawIndexed(_batchSprites * 6, 1, 0, _batchStart, 0);

        DrawCalls++;
        SpritesDrawn += _batchSprites;
        _batchStart = _vertexOffset; 
        _batchSprites = 0;
    }

    public void End() => Flush();

    public void Dispose()
    {
        _device.WaitIdle();
        for (var i = 0; i < _vbo.Length; i++)
            _r.Allocator.DestroyBuffer(_vbo[i], _vboAlloc[i]);
        _r.Allocator.DestroyBuffer(_ibo, _iboAlloc);
        _device.DestroyPipeline(_pipeline, null);
        _device.DestroyPipelineLayout(_layout, null);
        _shaders.Dispose();
    }
}