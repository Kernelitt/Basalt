// src/Basalt.Graphics/Texture2D.cs
using Brutal;
using Brutal.Numerics;
using Brutal.StbApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

namespace Basalt.Graphics;

public sealed unsafe class Texture2D : IDisposable
{
    private readonly VulkanRenderer _r;
    private VkImage _image;
    private VmaAllocation _alloc;
    private VkImageView _view;
    private bool _disposed;

    public int Width { get; }
    public int Height { get; }
    public VkDescriptorSet Set { get; private set; }
    private VkSampler _ownSampler;

    public Texture2D(VulkanRenderer renderer, int width, int height, ReadOnlySpan<byte4> pixels,
                     TextureSamplerOptions? options = null)
    {
        _r = renderer;
        Width = width;
        Height = height;

        var size = ByteSize.Of(pixels);
        renderer.Allocator.CreateBuffer(
            new VkBufferCreateInfo { Size = size, Usage = VkBufferUsageFlags.TransferSrcBit },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
            },
            out var staging, out var stagingAlloc, out var info);
        pixels.CopyTo(new Span<byte4>((void*)info.PMappedData, pixels.Length));
        renderer.Allocator.FlushAllocation(stagingAlloc, ByteSize.Zero, size);

        renderer.Allocator.CreateImage(
            new VkImageCreateInfo
            {
                ImageType = VkImageType._2D,
                Format = VkFormat.R8G8B8A8UNorm,
                Extent = new VkExtent3D { Width = width, Height = height, Depth = 1 },
                MipLevels = 1,
                ArrayLayers = 1,
                Samples = VkSampleCountFlags._1Bit,
                Tiling = VkImageTiling.Optimal,
                Usage = VkImageUsageFlags.TransferDstBit | VkImageUsageFlags.SampledBit,
                SharingMode = VkSharingMode.Exclusive,
                InitialLayout = VkImageLayout.Undefined,
            },
            new VmaAllocationCreateInfo { Usage = VmaMemoryUsage.Auto },
            out _image, out _alloc, out _);

        var range = new VkImageSubresourceRange { AspectMask = VkImageAspectFlags.ColorBit, LevelCount = 1, LayerCount = 1 };
        var image = _image;
        renderer.SubmitOneShot(cmd =>
        {
            cmd.PipelineBarrier(VkPipelineStageFlags.TopOfPipeBit, VkPipelineStageFlags.TransferBit, VkDependencyFlags.None, [], [],
            [
                new VkImageMemoryBarrier
                {
                    OldLayout = VkImageLayout.Undefined, NewLayout = VkImageLayout.TransferDstOptimal,
                    SrcAccessMask = 0, DstAccessMask = VkAccessFlags.TransferWriteBit,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED, DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = image, SubresourceRange = range,
                },
            ]);
            cmd.CopyBufferToImage(staging, image, VkImageLayout.TransferDstOptimal,
            [
                new VkBufferImageCopy
                {
                    BufferOffset = (ByteSize64)0, BufferRowLength = 0, BufferImageHeight = 0,
                    ImageSubresource = new VkImageSubresourceLayers { AspectMask = VkImageAspectFlags.ColorBit, LayerCount = 1 },
                    ImageExtent = new VkExtent3D { Width = width, Height = height, Depth = 1 },
                },
            ]);
            cmd.PipelineBarrier(VkPipelineStageFlags.TransferBit, VkPipelineStageFlags.FragmentShaderBit, VkDependencyFlags.None, [], [],
            [
                new VkImageMemoryBarrier
                {
                    OldLayout = VkImageLayout.TransferDstOptimal, NewLayout = VkImageLayout.ShaderReadOnlyOptimal,
                    SrcAccessMask = VkAccessFlags.TransferWriteBit, DstAccessMask = VkAccessFlags.ShaderReadBit,
                    SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED, DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                    Image = image, SubresourceRange = range,
                },
            ]);
        });
        renderer.Allocator.DestroyBuffer(staging, stagingAlloc);

        _view = renderer.Device.CreateImageView(new VkImageViewCreateInfo
        {
            Image = _image,
            ViewType = VkImageViewType._2D,
            Format = VkFormat.R8G8B8A8UNorm,
            SubresourceRange = range,
        }, null);

        VkSampler sampler;
        if (options is null)
        {
            sampler = renderer.TextureSampler;
        }
        else
        {
            _ownSampler = renderer.Device.CreateSampler(new VkSamplerCreateInfo
            {
                MagFilter = options.Mag,
                MinFilter = options.Min,
                AddressModeU = options.Address,
                AddressModeV = options.Address,
                AddressModeW = options.Address,
                MipmapMode = VkSamplerMipmapMode.Linear,
                MaxLod = 1f,
                AnisotropyEnable = options.Anisotropy > 1f,
                MaxAnisotropy = options.Anisotropy,
            }, null);
            sampler = _ownSampler;
        }

        Set = renderer.AllocateTextureSet();
        var imgInfo = new VkDescriptorImageInfo
        {
            Sampler = sampler,
            ImageView = _view,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        var write = new VkWriteDescriptorSet
        {
            DstSet = Set,
            DstBinding = 0,
            DstArrayElement = 0,
            DescriptorCount = 1,
            DescriptorType = VkDescriptorType.CombinedImageSampler,
            ImageInfo = &imgInfo,
        };
        renderer.Device.UpdateDescriptorSets([write], []);
    }

    public static Texture2D FromFile(VulkanRenderer renderer, string path)
    {
        using var img = Stb.Load(path);
        int w = (int)img.Width, h = (int)img.Height;
        if (img.Channels == 4)
            return new Texture2D(renderer, w, h, img.AsSpan<byte4>());
        if (img.Channels == 3)
        {
            var src = img.AsSpan<byte3>();
            var rgba = new byte4[src.Length];
            for (var i = 0; i < src.Length; i++)
                rgba[i] = new byte4(src[i].X, src[i].Y, src[i].Z, 255);
            return new Texture2D(renderer, w, h, rgba);
        }
        throw new NotSupportedException($"Unsupported channel count: {img.Channels} ({path})");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _r.Device.WaitIdle();
        _r.FreeTextureSet(Set);
        _r.Device.DestroyImageView(_view, null);
        _r.Allocator.DestroyImage(_image, _alloc);
    }
}