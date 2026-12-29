// src/Basalt.Graphics/Bloom.cs
using Brutal;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

namespace Basalt.Graphics;

public sealed unsafe class Bloom : IDisposable
{
    private struct Push
    {
        public float2 Texel;    
        public float Threshold; 
        public float Param;     
    }

    private readonly VulkanRenderer _r;
    private readonly DeviceEx _device;
    private readonly VkPipelineLayout _layout;
    private readonly VkPipeline _down;
    private readonly VkPipeline _up;
    private readonly ShaderStages _downStages;
    private readonly ShaderStages _upStages;
    private readonly VkSampler _sampler;

    private VkImage[] _images = [];
    private VmaAllocation[] _allocs = [];
    private VkImageView[][] _mipViews = [];   // [slot][mip]
    private VkDescriptorSet[][] _sets = [];   // [slot][mip]
    private (int W, int H)[] _mips = [];
    private bool _disposed;

    public float Threshold = 1.0f;
    public float Radius = 1.0f;
    public int MipCount => _mips.Length;

    public VkDescriptorSet ResultSet => _sets.Length > 0 ? _sets[_r.FrameIndex][0] : default;
    public bool Ready => _images.Length > 0;

    public Bloom(VulkanRenderer renderer)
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

        var pushRange = new VkPushConstantRange
        {
            StageFlags = VkShaderStageFlags.FragmentBit,
            Offset = (ByteSize32)0,
            Size = (ByteSize32)16,
        };
        var texLayout = renderer.TextureSetLayout;
        _layout = _device.CreatePipelineLayout([texLayout], [pushRange], null);

        ReadOnlySpan<byte> vs = """
            #version 450
            layout(location = 0) out vec2 vUv;
            void main() {
                vec2 p = vec2((gl_VertexIndex << 1) & 2, gl_VertexIndex & 2);
                vUv = p;
                gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
            }
            """u8;

        var downFrag = _r.CompileShader(System.Text.Encoding.UTF8.GetBytes($$"""
            #version 450
            layout(set = 0, binding = 0) uniform sampler2D src;
            layout(push_constant) uniform P { vec2 texel; float threshold; float param; } push;
            layout(location = 0) in vec2 vUv;
            layout(location = 0) out vec4 outColor;

            float Luma(vec3 c) { return dot(c, vec3(0.2126, 0.7152, 0.0722)); }

            vec3 Fetch(vec2 off) {
                vec3 c = texture(src, vUv + off * push.texel).rgb;
                if (push.param > 0.5) {
                    float l = Luma(c);
                    float knee = push.threshold * 0.5 + 1e-4;
                    float soft = clamp(l - push.threshold + knee, 0.0, 2.0 * knee);
                    soft = soft * soft / (4.0 * knee);
                    c *= max(soft, l - push.threshold) / max(l, 1e-4);
                }
                return c;
            }

            void main() {
                vec3 a = Fetch(vec2(-2, 2)), b = Fetch(vec2(0, 2)), c = Fetch(vec2(2, 2));
                vec3 d = Fetch(vec2(-2, 0)), e = Fetch(vec2(0, 0)), f = Fetch(vec2(2, 0));
                vec3 g = Fetch(vec2(-2,-2)), h = Fetch(vec2(0,-2)), i = Fetch(vec2(2,-2));
                vec3 j = Fetch(vec2(-1, 1)), k = Fetch(vec2(1, 1));
                vec3 l = Fetch(vec2(-1,-1)), m = Fetch(vec2(1,-1));

                vec3 res;
                if (push.param > 0.5) {
                    float w0 = 1.0 / (1.0 + Luma(e));
                    float w1 = 1.0 / (1.0 + Luma(j)), w2 = 1.0 / (1.0 + Luma(k));
                    float w3 = 1.0 / (1.0 + Luma(l)), w4 = 1.0 / (1.0 + Luma(m));
                    float wq = 1.0 / (1.0 + Luma(a)), wr = 1.0 / (1.0 + Luma(c));
                    float ws = 1.0 / (1.0 + Luma(g)), wt = 1.0 / (1.0 + Luma(i));
                    float wd = 1.0 / (1.0 + Luma(d)), wb = 1.0 / (1.0 + Luma(b));
                    float wf = 1.0 / (1.0 + Luma(f)), wh = 1.0 / (1.0 + Luma(h));
                    float sum = w0 * 0.5 + (w1 + w2 + w3 + w4) * 0.5
                              + (wq + wr + ws + wt) * 0.125 + (wd + wb + wf + wh) * 0.25;
                    res = e * (w0 * 0.5) + (j + k + l + m) * 0.0
                        + j * (w1 * 0.5) + k * (w2 * 0.5) + l * (w3 * 0.5) + m * (w4 * 0.5)
                        + (a * wq + c * wr + g * ws + i * wt) * 0.125
                        + (d * wd + b * wb + f * wf + h * wh) * 0.25;
                    res /= max(sum, 1e-4);
                } else {
                    res = e * 0.125;
                    res += (a + c + g + i) * 0.03125;
                    res += (b + d + f + h) * 0.0625;
                    res += (j + k + l + m) * 0.125;
                }
                outColor = vec4(res, 1.0);
            }
            """), ShaderKind.FragmentShader);
        _downStages = new ShaderStages(_device,
            [Presets.ShaderStage.Vertex(_r.CompileShader(vs, ShaderKind.VertexShader)),
             Presets.ShaderStage.Fragment(downFrag)], null);

        var upFrag = _r.CompileShader("""
            #version 450
            layout(set = 0, binding = 0) uniform sampler2D src;
            layout(push_constant) uniform P { vec2 texel; float threshold; float param; } push;
            layout(location = 0) in vec2 vUv;
            layout(location = 0) out vec4 outColor;
            void main() {
                vec2 t = push.texel * push.param;
                vec3 s = texture(src, vUv + vec2(-t.x,  t.y)).rgb;
                s += texture(src, vUv + vec2(0,  t.y)).rgb * 2.0;
                s += texture(src, vUv + vec2( t.x,  t.y)).rgb;
                s += texture(src, vUv + vec2(-t.x, 0)).rgb * 2.0;
                s += texture(src, vUv).rgb * 4.0;
                s += texture(src, vUv + vec2( t.x, 0)).rgb * 2.0;
                s += texture(src, vUv + vec2(-t.x, -t.y)).rgb;
                s += texture(src, vUv + vec2(0, -t.y)).rgb * 2.0;
                s += texture(src, vUv + vec2( t.x, -t.y)).rgb;
                outColor = vec4(s / 16.0, 1.0);
            }
            """u8, ShaderKind.FragmentShader);
        _upStages = new ShaderStages(_device,
            [Presets.ShaderStage.Vertex(_r.CompileShader(vs, ShaderKind.VertexShader)),
             Presets.ShaderStage.Fragment(upFrag)], null);

        var emptyInput = new VkPipelineVertexInputStateCreateInfo
        {
            VertexBindingDescriptionCount = 0,
            VertexAttributeDescriptionCount = 0,
        };
        var fmt = VkFormat.R16G16B16A16SFloat;
        var rendering = new VkPipelineRenderingCreateInfo { ColorAttachmentCount = 1, ColorAttachmentFormats = &fmt };
        var vpState = new VkPipelineViewportStateCreateInfo { ViewportCount = 1, ScissorCount = 1 };
        var dyn = stackalloc VkDynamicState[] { VkDynamicState.Viewport, VkDynamicState.Scissor };
        var dynState = new VkPipelineDynamicStateCreateInfo { DynamicStateCount = 2, DynamicStates = dyn };
        var raster = new VkPipelineRasterizationStateCreateInfo
        {
            PolygonMode = VkPolygonMode.Fill,
            CullMode = VkCullModeFlags.None,
            FrontFace = VkFrontFace.Clockwise,
            LineWidth = 1f,
        };
        var blendOff = new VkPipelineColorBlendAttachmentState
        {
            BlendEnable = false,
            ColorWriteMask = VkColorComponentFlags.RBit | VkColorComponentFlags.GBit | VkColorComponentFlags.BBit | VkColorComponentFlags.ABit,
        };
        var blendAdd = new VkPipelineColorBlendAttachmentState
        {
            BlendEnable = true,
            SrcColorBlendFactor = VkBlendFactor.One,
            DstColorBlendFactor = VkBlendFactor.One,
            ColorBlendOp = VkBlendOp.Add,
            SrcAlphaBlendFactor = VkBlendFactor.One,
            DstAlphaBlendFactor = VkBlendFactor.One,
            AlphaBlendOp = VkBlendOp.Add,
            ColorWriteMask = VkColorComponentFlags.RBit | VkColorComponentFlags.GBit | VkColorComponentFlags.BBit | VkColorComponentFlags.ABit,
        };
        var bsOff = new VkPipelineColorBlendStateCreateInfo { AttachmentCount = 1, Attachments = &blendOff };
        var bsAdd = new VkPipelineColorBlendStateCreateInfo { AttachmentCount = 1, Attachments = &blendAdd };

        _down = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, new VkGraphicsPipelineCreateInfo
        {
            Next = &rendering,
            StageCount = _downStages.Count,
            Stages = _downStages,
            VertexInputState = &emptyInput,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &vpState,
            DynamicState = &dynState,
            RasterizationState = &raster,
            MultisampleState = Presets.Multisample.None,
            ColorBlendState = &bsOff,
            Layout = _layout,
        }, null);
        _up = _device.CreateGraphicsPipeline(VkPipelineCache.NullHandle, new VkGraphicsPipelineCreateInfo
        {
            Next = &rendering,
            StageCount = _upStages.Count,
            Stages = _upStages,
            VertexInputState = &emptyInput,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &vpState,
            DynamicState = &dynState,
            RasterizationState = &raster,
            MultisampleState = Presets.Multisample.None,
            ColorBlendState = &bsAdd,
            Layout = _layout,
        }, null);

        _r.SwapchainRecreated += Rebuild;
        Rebuild();
    }

    public void Rebuild()
    {
        var e = _r.Extent;
        if (e.Width <= 0 || e.Height <= 0) return;

        DestroyTargets();

        int w = Math.Max(1, e.Width / 2), h = Math.Max(1, e.Height / 2);
        var mips = new List<(int, int)>();
        while (mips.Count < 8 && w >= 8 && h >= 8)
        {
            mips.Add((w, h));
            w = Math.Max(1, w / 2); h = Math.Max(1, h / 2);
        }
        _mips = [.. mips];

        int n = _r.FramesInFlight;
        _images = new VkImage[n];
        _allocs = new VmaAllocation[n];
        _mipViews = new VkImageView[n][];
        _sets = new VkDescriptorSet[n][];

        for (int s = 0; s < n; s++)
        {
            _r.Allocator.CreateImage(new VkImageCreateInfo
            {
                ImageType = VkImageType._2D,
                Format = VkFormat.R16G16B16A16SFloat,
                Extent = new VkExtent3D { Width = _mips[0].Item1, Height = _mips[0].Item2, Depth = 1 },
                MipLevels = _mips.Length,
                ArrayLayers = 1,
                Samples = VkSampleCountFlags._1Bit,
                Tiling = VkImageTiling.Optimal,
                Usage = VkImageUsageFlags.ColorAttachmentBit | VkImageUsageFlags.SampledBit,
                SharingMode = VkSharingMode.Exclusive,
                InitialLayout = VkImageLayout.Undefined,
            }, new VmaAllocationCreateInfo { Usage = VmaMemoryUsage.Auto },
            out _images[s], out _allocs[s], out _);

            _mipViews[s] = new VkImageView[_mips.Length];
            _sets[s] = new VkDescriptorSet[_mips.Length];
            for (int m = 0; m < _mips.Length; m++)
            {
                _mipViews[s][m] = _device.CreateImageView(new VkImageViewCreateInfo
                {
                    Image = _images[s],
                    ViewType = VkImageViewType._2D,
                    Format = VkFormat.R16G16B16A16SFloat,
                    SubresourceRange = new VkImageSubresourceRange
                    {
                        AspectMask = VkImageAspectFlags.ColorBit,
                        BaseMipLevel = m,
                        LevelCount = 1,
                        LayerCount = 1,
                    },
                }, null);

                _sets[s][m] = _r.AllocateTextureSet();
                var info = new VkDescriptorImageInfo
                {
                    Sampler = _sampler,
                    ImageView = _mipViews[s][m],
                    ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
                };
                var set = _sets[s][m];
                _device.UpdateDescriptorSets([
                    new VkWriteDescriptorSet
                    {
                        DstSet = set, DstBinding = 0, DescriptorCount = 1,
                        DescriptorType = VkDescriptorType.CombinedImageSampler, ImageInfo = &info,
                    },
                ], []);
            }
        }
        Logs.Render.Debug($"Bloom: {_mips[0].Item1}x{_mips[0].Item2}, {_mips.Length} mips × {n} slots");
    }

    private void DestroyTargets()
    {
        for (int s = 0; s < _images.Length; s++)
        {
            for (int m = 0; m < _mipViews[s].Length; m++)
            {
                _r.FreeTextureSet(_sets[s][m]);
                _device.DestroyImageView(_mipViews[s][m], null);
            }
            _r.Allocator.DestroyImage(_images[s], _allocs[s]);
        }
        _images = []; _allocs = []; _mipViews = []; _sets = []; _mips = [];
    }

    public void Process(CommandBuffer cmd, VkDescriptorSet hdrSet)
    {
        if (!Ready) return;
        int slot = _r.FrameIndex;
        int last = _mips.Length - 1;

        cmd.BindPipeline(VkPipelineBindPoint.Graphics, _down);
        for (int m = 0; m <= last; m++)
        {
            var srcSet = m == 0 ? hdrSet : _sets[slot][m - 1];
            var srcTexel = m == 0
                ? new float2(1f / _r.Extent.Width, 1f / _r.Extent.Height)
                : new float2(1f / _mips[m - 1].Item1, 1f / _mips[m - 1].Item2);

            ToAttachment(cmd, slot, m);
            BeginPass(cmd, m, VkAttachmentLoadOp.DontCare);
            cmd.BindDescriptorSets(VkPipelineBindPoint.Graphics, _layout, 0, [srcSet], []);
            var p = new Push { Texel = srcTexel, Threshold = Threshold, Param = m == 0 ? 1f : 0f };
            cmd.PushConstants(_layout, VkShaderStageFlags.FragmentBit, ByteSize.Zero, p);
            cmd.Draw(3, 1, 0, 0);
            cmd.EndRendering();
            ToShaderRead(cmd, slot, m);
        }

        cmd.BindPipeline(VkPipelineBindPoint.Graphics, _up);
        for (int m = last; m > 0; m--)
        {
            int dst = m - 1;
            Barrier(cmd, _images[slot], dst,
                VkImageLayout.ShaderReadOnlyOptimal, VkImageLayout.ColorAttachmentOptimal,
                VkPipelineStageFlags.FragmentShaderBit, VkPipelineStageFlags.ColorAttachmentOutputBit,
                VkAccessFlags.ShaderReadBit, VkAccessFlags.ColorAttachmentReadBit | VkAccessFlags.ColorAttachmentWriteBit);
            BeginPass(cmd, dst, VkAttachmentLoadOp.Load);
            cmd.BindDescriptorSets(VkPipelineBindPoint.Graphics, _layout, 0, [_sets[slot][m]], []);
            var p = new Push
            {
                Texel = new float2(1f / _mips[m].Item1, 1f / _mips[m].Item2),
                Threshold = 0f,
                Param = Radius,
            };
            cmd.PushConstants(_layout, VkShaderStageFlags.FragmentBit, ByteSize.Zero, p);
            cmd.Draw(3, 1, 0, 0);
            cmd.EndRendering();
            ToShaderRead(cmd, slot, dst);
        }
    }

    private void BeginPass(CommandBuffer cmd, int mip, VkAttachmentLoadOp load)
    {
        int slot = _r.FrameIndex;
        var att = new VkRenderingAttachmentInfo
        {
            ImageView = _mipViews[slot][mip],
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = load,
            StoreOp = VkAttachmentStoreOp.Store,
            ClearValue = new VkClearColorValue { Float32 = new float4(0, 0, 0, 1) },
        };
        var extent = new VkExtent2D(_mips[mip].Item1, _mips[mip].Item2);
        cmd.BeginRendering(new VkRenderingInfo
        {
            RenderArea = new VkRect2D(extent),
            LayerCount = 1,
            ColorAttachmentCount = 1,
            ColorAttachments = &att,
        });
        cmd.SetViewport(0, [new VkViewport { Width = extent.Width, Height = extent.Height, MaxDepth = 1 }]);
        cmd.SetScissor(0, [new VkRect2D(extent)]);
    }

    private void ToAttachment(CommandBuffer cmd, int slot, int mip) =>
        Barrier(cmd, _images[slot], mip, VkImageLayout.Undefined, VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags.ColorAttachmentOutputBit, VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkAccessFlags.None, VkAccessFlags.ColorAttachmentWriteBit);

    private void ToShaderRead(CommandBuffer cmd, int slot, int mip) =>
        Barrier(cmd, _images[slot], mip, VkImageLayout.ColorAttachmentOptimal, VkImageLayout.ShaderReadOnlyOptimal,
            VkPipelineStageFlags.ColorAttachmentOutputBit, VkPipelineStageFlags.FragmentShaderBit,
            VkAccessFlags.ColorAttachmentWriteBit, VkAccessFlags.ShaderReadBit);

    private static void Barrier(CommandBuffer cmd, VkImage image, int mip,
        VkImageLayout from, VkImageLayout to, VkPipelineStageFlags src, VkPipelineStageFlags dst,
        VkAccessFlags srcAcc, VkAccessFlags dstAcc)
    {
        cmd.PipelineBarrier(src, dst, VkDependencyFlags.None, [], [],
        [
            new VkImageMemoryBarrier
            {
                SrcAccessMask = srcAcc, DstAccessMask = dstAcc, OldLayout = from, NewLayout = to,
                SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED, DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                Image = image,
                SubresourceRange = new VkImageSubresourceRange
                {
                    AspectMask = VkImageAspectFlags.ColorBit, BaseMipLevel = mip, LevelCount = 1, LayerCount = 1,
                },
            },
        ]);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _r.SwapchainRecreated -= Rebuild;
        _device.WaitIdle();
        _device.DestroyPipeline(_down, null);
        _device.DestroyPipeline(_up, null);
        _device.DestroyPipelineLayout(_layout, null);
        _downStages.Dispose();
        _upStages.Dispose();
        DestroyTargets();
        _device.DestroySampler(_sampler, null);
    }
}