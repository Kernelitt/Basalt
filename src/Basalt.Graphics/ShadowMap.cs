// src/Basalt.Graphics/ShadowMap.cs
using Brutal;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

namespace Basalt.Graphics;

public sealed unsafe class ShadowMap : IDisposable
{
    public const int Cascades = 4;
    public int Resolution { get; }
    public VkFormat Format => VkFormat.D32SFloat;

    private readonly VulkanRenderer _r;
    private readonly VkImage[] _images;
    private readonly VmaAllocation[] _allocs;
    private readonly VkImageView[] _arrayViews;
    private readonly VkImageView[,] _layerViews;
    private bool _disposed;

    public VkSampler Sampler { get; }
    public VkSampler DepthSampler { get; }

    public VkImageView ArrayView(int slot) => _arrayViews[slot];

    public ShadowMap(VulkanRenderer renderer, int resolution = 2048)
    {
        _r = renderer;
        Resolution = resolution;
        int n = renderer.FramesInFlight;
        _images = new VkImage[n];
        _allocs = new VmaAllocation[n];
        _arrayViews = new VkImageView[n];
        _layerViews = new VkImageView[n, Cascades];

        for (int i = 0; i < n; i++)
        {
            renderer.Allocator.CreateImage(
                new VkImageCreateInfo
                {
                    ImageType = VkImageType._2D,
                    Format = Format,
                    Extent = new VkExtent3D { Width = resolution, Height = resolution, Depth = 1 },
                    MipLevels = 1,
                    ArrayLayers = Cascades,
                    Samples = VkSampleCountFlags._1Bit,
                    Tiling = VkImageTiling.Optimal,
                    Usage = VkImageUsageFlags.DepthStencilAttachmentBit | VkImageUsageFlags.SampledBit,
                    SharingMode = VkSharingMode.Exclusive,
                    InitialLayout = VkImageLayout.Undefined,
                },
                new VmaAllocationCreateInfo { Usage = VmaMemoryUsage.Auto },
                out _images[i], out _allocs[i], out _);

            _arrayViews[i] = renderer.Device.CreateImageView(new VkImageViewCreateInfo
            {
                Image = _images[i],
                ViewType = VkImageViewType._2DArray,
                Format = Format,
                SubresourceRange = new VkImageSubresourceRange
                { AspectMask = VkImageAspectFlags.DepthBit, LevelCount = 1, LayerCount = Cascades },
            }, null);

            for (int c = 0; c < Cascades; c++)
                _layerViews[i, c] = renderer.Device.CreateImageView(new VkImageViewCreateInfo
                {
                    Image = _images[i],
                    ViewType = VkImageViewType._2D,
                    Format = Format,
                    SubresourceRange = new VkImageSubresourceRange
                    {
                        AspectMask = VkImageAspectFlags.DepthBit,
                        LevelCount = 1,
                        BaseArrayLayer = c,
                        LayerCount = 1,
                    },
                }, null);
        }

        Sampler = renderer.Device.CreateSampler(new VkSamplerCreateInfo
        {
            MagFilter = VkFilter.Linear,
            MinFilter = VkFilter.Linear,
            AddressModeU = VkSamplerAddressMode.ClampToEdge,
            AddressModeV = VkSamplerAddressMode.ClampToEdge,
            AddressModeW = VkSamplerAddressMode.ClampToEdge,
            CompareEnable = true,
            CompareOp = VkCompareOp.LessOrEqual,
            MaxLod = 1f,
        }, null);

        DepthSampler = renderer.Device.CreateSampler(new VkSamplerCreateInfo
        {
            MagFilter = VkFilter.Linear,
            MinFilter = VkFilter.Linear,
            AddressModeU = VkSamplerAddressMode.ClampToEdge,
            AddressModeV = VkSamplerAddressMode.ClampToEdge,
            AddressModeW = VkSamplerAddressMode.ClampToEdge,
            CompareEnable = false,
            MaxLod = 1f,
        }, null);
    }

    private static VkImageSubresourceRange Range => new()
    { AspectMask = VkImageAspectFlags.DepthBit, LevelCount = 1, LayerCount = Cascades };

    public void BeginAll(CommandBuffer cmd, int slot) =>
        Barrier(cmd, _images[slot], VkImageLayout.Undefined, VkImageLayout.DepthAttachmentOptimal,
            VkPipelineStageFlags.TopOfPipeBit, VkPipelineStageFlags.EarlyFragmentTestsBit,
            VkAccessFlags.None, VkAccessFlags.DepthStencilAttachmentWriteBit);

    public void BeginCascade(CommandBuffer cmd, int slot, int cascade)
    {
        var att = new VkRenderingAttachmentInfo
        {
            ImageView = _layerViews[slot, cascade],
            ImageLayout = VkImageLayout.DepthAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            ClearValue = new VkClearDepthStencilValue { Depth = 1f, Stencil = 0 },
        };
        cmd.BeginRendering(new VkRenderingInfo
        {
            RenderArea = new VkRect2D(new VkExtent2D(Resolution, Resolution)),
            LayerCount = 1,
            ColorAttachmentCount = 0,
            DepthAttachment = &att,
        });
        var vp = new VkViewport { Width = Resolution, Height = Resolution, MaxDepth = 1 };
        cmd.SetViewport(0, [vp]);
        cmd.SetScissor(0, [new VkRect2D(new VkExtent2D(Resolution, Resolution))]);
    }

    public static void EndCascade(CommandBuffer cmd) => cmd.EndRendering();

    public void EndAll(CommandBuffer cmd, int slot) =>
        Barrier(cmd, _images[slot], VkImageLayout.DepthAttachmentOptimal, VkImageLayout.ShaderReadOnlyOptimal,
            VkPipelineStageFlags.LateFragmentTestsBit, VkPipelineStageFlags.FragmentShaderBit,
            VkAccessFlags.DepthStencilAttachmentWriteBit, VkAccessFlags.ShaderReadBit);

    private static void Barrier(CommandBuffer cmd, VkImage image, VkImageLayout from, VkImageLayout to,
        VkPipelineStageFlags src, VkPipelineStageFlags dst, VkAccessFlags srcAcc, VkAccessFlags dstAcc)
    {
        var range = Range;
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
        _r.Device.WaitIdle();
        for (int i = 0; i < _images.Length; i++)
        {
            for (int c = 0; c < Cascades; c++) _r.Device.DestroyImageView(_layerViews[i, c], null);
            _r.Device.DestroyImageView(_arrayViews[i], null);
            _r.Allocator.DestroyImage(_images[i], _allocs[i]);
        }
        _r.Device.DestroySampler(Sampler, null);
        _r.Device.DestroySampler(DepthSampler, null);
    }
}