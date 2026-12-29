// src/Basalt.Graphics/HdrPipeline.cs
using Brutal;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

namespace Basalt.Graphics;

public sealed unsafe class HdrPipeline : IDisposable
{
    public VkFormat Format => VkFormat.R16G16B16A16SFloat;
    public VkFormat DepthFormat => VkFormat.D32SFloat;
    public float Exposure = 1.0f;

    private readonly VulkanRenderer _r;
    private readonly DeviceEx _device;
    private int _w, _h;
    private VkImage[] _color = [], _depth = [];
    private VmaAllocation[] _colorAlloc = [], _depthAlloc = [];
    private VkImageView[] _colorView = [], _depthView = [];
    private readonly VkDescriptorSet[] _sets = [];
    private readonly VkSampler _sampler;
    private readonly VkPipelineLayout _layout;
    private readonly VkPipeline _pipeline;
    private readonly ShaderStages _stages;
    public VkDescriptorSet SceneSet => _sets[_r.FrameIndex];
    private bool _disposed;

    public HdrPipeline(VulkanRenderer renderer)
    {
        _r = renderer;
        _device = renderer.Device;

        _sampler = _device.CreateSampler(new VkSamplerCreateInfo
        {
            MagFilter = VkFilter.Linear,
            MinFilter = VkFilter.Linear,
            AddressModeU = VkSamplerAddressMode.ClampToEdge,
            AddressModeV = VkSamplerAddressMode.ClampToEdge,
            AddressModeW = VkSamplerAddressMode.ClampToEdge,
            MaxLod = 1f,
        }, null);

        var push = new VkPushConstantRange
        {
            StageFlags = VkShaderStageFlags.FragmentBit,
            Offset = (ByteSize32)0,
            Size = (ByteSize32)16,
        };
        var setLayout = renderer.TextureSetLayout;
        _layout = _device.CreatePipelineLayout([setLayout, setLayout], [push], null);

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
            layout(set = 0, binding = 0) uniform sampler2D hdr;
            layout(set = 1, binding = 0) uniform sampler2D bloom;
            layout(push_constant) uniform Push { vec4 params; } push;   // x=exposure, y=bloomStrength
            layout(location = 0) in vec2 vUv;
            layout(location = 0) out vec4 outColor;
            vec3 ACES(vec3 x) {
                const float a = 2.51, b = 0.03, c = 2.43, d = 0.59, e = 0.14;
                return clamp((x * (a * x + b)) / (x * (c * x + d) + e), 0.0, 1.0);
            }
            void main() {
                vec3 c = texture(hdr, vUv).rgb;
                c += push.params.y * texture(bloom, vUv).rgb;
                c *= push.params.x;
                c = ACES(c);
                c = pow(c, vec3(1.0 / 2.2));
                outColor = vec4(c, 1.0);
            }
            """u8, ShaderKind.FragmentShader);
        _stages = new ShaderStages(_device,
            [Presets.ShaderStage.Vertex(vert), Presets.ShaderStage.Fragment(frag)], null);

        var emptyInput = new VkPipelineVertexInputStateCreateInfo
        {
            VertexBindingDescriptionCount = 0,
            VertexAttributeDescriptionCount = 0,
        };
        var colorFormat = renderer.ColorFormat;
        var rendering = new VkPipelineRenderingCreateInfo
        {
            ColorAttachmentCount = 1,
            ColorAttachmentFormats = &colorFormat,
        };
        var vpState = new VkPipelineViewportStateCreateInfo { ViewportCount = 1, ScissorCount = 1 };
        var dyn = stackalloc VkDynamicState[] { VkDynamicState.Viewport, VkDynamicState.Scissor };
        var dynState = new VkPipelineDynamicStateCreateInfo { DynamicStateCount = 2, DynamicStates = dyn };
        var blendOff = new VkPipelineColorBlendAttachmentState
        {
            BlendEnable = false,
            ColorWriteMask = VkColorComponentFlags.RBit | VkColorComponentFlags.GBit | VkColorComponentFlags.BBit | VkColorComponentFlags.ABit,
        };
        var blend = new VkPipelineColorBlendStateCreateInfo { AttachmentCount = 1, Attachments = &blendOff };
        var raster = new VkPipelineRasterizationStateCreateInfo
        {
            PolygonMode = VkPolygonMode.Fill,
            CullMode = VkCullModeFlags.None,
            FrontFace = VkFrontFace.Clockwise,
            LineWidth = 1f,
        };
        _pipeline = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, new VkGraphicsPipelineCreateInfo
        {
            Next = &rendering,
            StageCount = _stages.Count,
            Stages = _stages,
            VertexInputState = &emptyInput,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &vpState,
            DynamicState = &dynState,
            RasterizationState = &raster,
            MultisampleState = Presets.Multisample.None,
            ColorBlendState = &blend,
            Layout = _layout,
        }, null);

        _sets = new VkDescriptorSet[renderer.FramesInFlight];
        for (int i = 0; i < _sets.Length; i++) _sets[i] = renderer.AllocateTextureSet();

        _r.SwapchainRecreated += Rebuild;
        Rebuild();
        Logs.Render.Info($"HDR target: {_w}x{_h} R16G16B16A16SFloat × {_sets.Length} slots");
    }

    public void Rebuild()
    {
        var e = _r.Extent;
        if (e.Width <= 0 || e.Height <= 0) return;
        DestroyTargets();                         
        _w = e.Width; _h = e.Height;
        int n = _r.FramesInFlight;
        _color = new VkImage[n]; _colorAlloc = new VmaAllocation[n]; _colorView = new VkImageView[n];
        _depth = new VkImage[n]; _depthAlloc = new VmaAllocation[n]; _depthView = new VkImageView[n];

        for (int i = 0; i < n; i++)
        {
            _r.Allocator.CreateImage(new VkImageCreateInfo
            {
                ImageType = VkImageType._2D,
                Format = Format,
                Extent = new VkExtent3D { Width = _w, Height = _h, Depth = 1 },
                MipLevels = 1,
                ArrayLayers = 1,
                Samples = VkSampleCountFlags._1Bit,
                Tiling = VkImageTiling.Optimal,
                Usage = VkImageUsageFlags.ColorAttachmentBit | VkImageUsageFlags.SampledBit,
                SharingMode = VkSharingMode.Exclusive,
                InitialLayout = VkImageLayout.Undefined,
            }, new VmaAllocationCreateInfo { Usage = VmaMemoryUsage.Auto },
            out _color[i], out _colorAlloc[i], out _);

            _r.Allocator.CreateImage(new VkImageCreateInfo
            {
                ImageType = VkImageType._2D,
                Format = DepthFormat,
                Extent = new VkExtent3D { Width = _w, Height = _h, Depth = 1 },
                MipLevels = 1,
                ArrayLayers = 1,
                Samples = VkSampleCountFlags._1Bit,
                Tiling = VkImageTiling.Optimal,
                Usage = VkImageUsageFlags.DepthStencilAttachmentBit,
                SharingMode = VkSharingMode.Exclusive,
                InitialLayout = VkImageLayout.Undefined,
            }, new VmaAllocationCreateInfo { Usage = VmaMemoryUsage.Auto },
            out _depth[i], out _depthAlloc[i], out _);

            _colorView[i] = _device.CreateImageView(new VkImageViewCreateInfo
            {
                Image = _color[i],
                ViewType = VkImageViewType._2D,
                Format = Format,
                SubresourceRange = new VkImageSubresourceRange { AspectMask = VkImageAspectFlags.ColorBit, LevelCount = 1, LayerCount = 1 },
            }, null);
            _depthView[i] = _device.CreateImageView(new VkImageViewCreateInfo
            {
                Image = _depth[i],
                ViewType = VkImageViewType._2D,
                Format = DepthFormat,
                SubresourceRange = new VkImageSubresourceRange { AspectMask = VkImageAspectFlags.DepthBit, LevelCount = 1, LayerCount = 1 },
            }, null);

            var imgInfo = new VkDescriptorImageInfo
            {
                Sampler = _sampler,
                ImageView = _colorView[i],
                ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
            };
            var set = _sets[i];
            _device.UpdateDescriptorSets([
                new VkWriteDescriptorSet
                {
                    DstSet = set, DstBinding = 0, DescriptorCount = 1,
                    DescriptorType = VkDescriptorType.CombinedImageSampler, ImageInfo = &imgInfo,
                },
            ], []);
        }
        Logs.Render.Debug($"HDR targets resized: {_w}x{_h}");
    }

    private void DestroyTargets()
    {
        for (int i = 0; i < _color.Length; i++)
        {
            if (!_colorView[i].IsNull()) _device.DestroyImageView(_colorView[i], null);
            if (!_depthView[i].IsNull()) _device.DestroyImageView(_depthView[i], null);
            if (!_color[i].IsNull()) _r.Allocator.DestroyImage(_color[i], _colorAlloc[i]);
            if (!_depth[i].IsNull()) _r.Allocator.DestroyImage(_depth[i], _depthAlloc[i]);
        }
        _color = []; _colorAlloc = []; _colorView = [];
        _depth = []; _depthAlloc = []; _depthView = [];
    }

    public void BeginScene(float4 clearLinear)
    {
        if (_color.Length == 0) Rebuild();
        int slot = _r.FrameIndex;
        var cmd = _r.CommandBuffer;
        var colorRange = new VkImageSubresourceRange { AspectMask = VkImageAspectFlags.ColorBit, LevelCount = 1, LayerCount = 1 };
        var depthRange = new VkImageSubresourceRange { AspectMask = VkImageAspectFlags.DepthBit, LevelCount = 1, LayerCount = 1 };

        Barrier(cmd, _color[slot], colorRange, VkImageLayout.Undefined, VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags.ColorAttachmentOutputBit, VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkAccessFlags.None, VkAccessFlags.ColorAttachmentWriteBit);
        Barrier(cmd, _depth[slot], depthRange, VkImageLayout.Undefined, VkImageLayout.DepthAttachmentOptimal,
            VkPipelineStageFlags.EarlyFragmentTestsBit, VkPipelineStageFlags.EarlyFragmentTestsBit,
            VkAccessFlags.None, VkAccessFlags.DepthStencilAttachmentWriteBit);

        var colorAtt = new VkRenderingAttachmentInfo
        {
            ImageView = _colorView[slot],
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            ClearValue = new VkClearColorValue { Float32 = clearLinear },
        };
        var depthAtt = new VkRenderingAttachmentInfo
        {
            ImageView = _depthView[slot],
            ImageLayout = VkImageLayout.DepthAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.DontCare,
            ClearValue = new VkClearDepthStencilValue { Depth = 1f, Stencil = 0 },
        };
        cmd.BeginRendering(new VkRenderingInfo
        {
            RenderArea = new VkRect2D(new VkExtent2D(_w, _h)),
            LayerCount = 1,
            ColorAttachmentCount = 1,
            ColorAttachments = &colorAtt,
            DepthAttachment = &depthAtt,
        });
        var vp = new VkViewport { Width = _w, Height = _h, MaxDepth = 1 };
        cmd.SetViewport(0, [vp]);
        cmd.SetScissor(0, [new VkRect2D(new VkExtent2D(_w, _h))]);
    }

    public void EndScene()
    {
        int slot = _r.FrameIndex;
        var cmd = _r.CommandBuffer;
        cmd.EndRendering();
        var range = new VkImageSubresourceRange { AspectMask = VkImageAspectFlags.ColorBit, LevelCount = 1, LayerCount = 1 };
        Barrier(cmd, _color[slot], range, VkImageLayout.ColorAttachmentOptimal, VkImageLayout.ShaderReadOnlyOptimal,
            VkPipelineStageFlags.ColorAttachmentOutputBit, VkPipelineStageFlags.FragmentShaderBit,
            VkAccessFlags.ColorAttachmentWriteBit, VkAccessFlags.ShaderReadBit);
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

    public float BloomStrength = 0.04f;

    public void Tonemap(VkDescriptorSet bloomSet)
    {
        int slot = _r.FrameIndex;
        var cmd = _r.CommandBuffer;
        _r.BeginColorPass(new float4(0, 0, 0, 1));
        cmd.BindPipeline(VkPipelineBindPoint.Graphics, _pipeline);
        cmd.BindDescriptorSets(VkPipelineBindPoint.Graphics, _layout, 0, [_sets[slot]], []);
        cmd.BindDescriptorSets(VkPipelineBindPoint.Graphics, _layout, 1, [bloomSet], []);
        var p = new float4(Exposure, BloomStrength, 0, 0);
        cmd.PushConstants(_layout, VkShaderStageFlags.FragmentBit, ByteSize.Zero, p);
        cmd.Draw(3, 1, 0, 0);
        _r.EndColorPass();
    }

    public void Tonemap() => Tonemap(SceneSet);
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _r.SwapchainRecreated -= Rebuild;
        _device.WaitIdle();
        _device.DestroyPipeline(_pipeline, null);
        _device.DestroyPipelineLayout(_layout, null);
        _stages.Dispose();
        DestroyTargets();
        foreach (var s in _sets) _r.FreeTextureSet(s);
        _device.DestroySampler(_sampler, null);
    }
}