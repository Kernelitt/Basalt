// src/Basalt.Graphics/VulkanRenderer.cs
using Basalt.Platform;
using Brutal;
using Brutal.GlfwApi;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.Strings;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

namespace Basalt.Graphics;

/// <summary>
/// Vulkan 1.3 + dynamic rendering.
/// </summary>
public sealed unsafe class VulkanRenderer : IFrameRenderer, IDisposable
{
    private readonly GameWindow _window;
    private readonly GraphicsConfig _config;
    private readonly int _framesInFlight;

    private Instance _instance = null!;
    private PhysicalDevice _physicalDevice = null!;
    private DeviceEx _device = null!;
    private Queue _queue = null!;
    private VmaAllocator _allocator;

    public DeviceEx Device => _device;
    public VmaAllocator Allocator => _allocator;
    public VkFormat ColorFormat => _format;
    public VkExtent2D Extent => _extent;
    public CommandBuffer CommandBuffer => _frames[_frameIndex].Cmd;
    private VkSurfaceKHR _surface;

    private VkSwapchainKHR _swapchain;
    private VkImage[] _images = [];
    private VkImageView[] _imageViews = [];
    private VkSemaphore[] _renderFinished = [];
    private VkExtent2D _extent;
    private VkFormat _format;
    private DescriptorSetLayoutEx _textureSetLayout = null!;
    private DescriptorPoolEx _texturePool = null!;
    private VkSampler _textureSampler;

    public int FrameIndex => _frameIndex;
    public int FramesInFlight => _framesInFlight;
    public VkDescriptorSetLayout TextureSetLayout => _textureSetLayout.Handle;
    public VkSampler TextureSampler => _textureSampler;

    private VkRenderPass _overlayRenderPass;
    private VkFramebuffer[] _overlayFramebuffers = [];
    private bool _sceneDrawn;
    private VkFormat _depthFormat;
    private VkImage[] _depthImages = [];
    private VkImageView[] _depthViews = [];
    private VkImageSubresourceRange _depthRange;
    public VkFormat DepthFormat => _depthFormat;
    public VkImageView CurrentDepthView => _depthViews[_imageIndex];
    public Queue Queue => _queue;
    public int ImageCount => _images.Length;
    public VkRenderPass OverlayRenderPass => _overlayRenderPass;
    public bool OverlayReady => !_overlayRenderPass.IsNull() && _overlayFramebuffers.Length > 0;
    private bool _vsync;

    public bool Vsync
    {
        get => _vsync;
        set { if (_vsync == value) return; _vsync = value; _recreateRequested = true; }
    }
    private sealed class Frame
    {
        public VkCommandPool Pool;
        public CommandBuffer Cmd;
        public VkFence Fence;
        public VkSemaphore ImageAvailable;
    }
    private readonly Frame[] _frames;
    private int _frameIndex;
    private int _imageIndex;
    private bool _recreateRequested;
    public bool IsFrameOpen { get; private set; }

    public VulkanRenderer(GameWindow window, GraphicsConfig config)
    {
        _window = window;
        _config = config;
        _vsync = config.Vsync;
        _framesInFlight = Math.Max(1, config.FramesInFlight);
        _frames = new Frame[_framesInFlight];

        CreateInstance();
        CreateSurface();
        PickPhysicalDevice();
        CreateDevice();
        CreateAllocator();
        CreateSwapchain();
        CreateFrames();
        CreateTextureResources();

        _window.FramebufferResized += _ => _recreateRequested = true;
        Logs.Render.Info($"Vulkan ready: {_extent.Width}x{_extent.Height}, {_images.Length} images, {_framesInFlight} frames in flight");
    }

    // --- init ---

    private void CreateInstance()
    {
        var extensions = new HashSet<string>();
        VulkanHelpers.AddPlatformRequiredExtensions(extensions);

        var glfwExtensions = Glfw.GetRequiredInstanceExtensions(out var count);
        for (var i = 0; i < count; i++)
            extensions.Add(Utf8.GetString(glfwExtensions[i]));

        var layers = new HashSet<string>();
        if (_config.EnableValidation && VulkanHelpers.Validation.IsSupported)
        {
            VulkanHelpers.AddValidationLayers(layers);
            VulkanHelpers.AddDebugExtensions(extensions);
            VulkanHelpers.VerboseLoggingEnabled = true;
            Logs.Render.Info("Validation layers enabled");
        }
        else if (_config.EnableValidation)
        {
            Logs.Render.Warning("Validation requested but VK_LAYER_KHRONOS_validation not installed (Vulkan SDK)");
        }

        _instance = Vulkan.CreateInstance(new Instance.CreateInfo
        {
            AppInfo = new VkApplicationInfo { ApiVersion = (int)VulkanHelpers.Api.VERSION_1_3 },
            Flags = VulkanHelpers.GetPlatformRequiredInstanceCreateFlags(),
            EnabledExtensions = extensions,
            EnabledLayers = layers,
        });
    }

    private void CreateSurface()
    {
        if (Glfw.CreateWindowSurface(_instance.VkHandle, _window.Native, out var handle) != (int)VkResult.Success)
            throw new InvalidOperationException("Failed to create Vulkan surface.");
        _surface = new VkSurfaceKHR((nint)handle);
    }

    private void PickPhysicalDevice()
    {
        PhysicalDevice? best = null;
        var bestScore = -1;
        var bestFamily = -1;

        foreach (var candidate in _instance.PhysicalDevices)
        {
            var props = candidate.GetProperties();
            var score = props.DeviceType switch
            {
                VkPhysicalDeviceType.DiscreteGpu => 100,
                VkPhysicalDeviceType.IntegratedGpu => 50,
                _ => 10,
            };

            var families = new VkQueueFamilyProperties[candidate.GetQueueFamilyProperties_Count()];
            candidate.GetQueueFamilyProperties_Write(families);
            for (var i = 0; i < families.Length; i++)
            {
                if ((families[i].QueueFlags & VkQueueFlags.GraphicsBit) != 0 && candidate.GetSurfaceSupportKHR(i, _surface))
                {
                    if (score > bestScore)
                    {
                        best = candidate;
                        bestScore = score;
                        bestFamily = i;
                    }
                    break;
                }
            }
        }

        _physicalDevice = best ?? throw new InvalidOperationException("No GPU with graphics+present queue.");
        _queueFamily = bestFamily;

        var dprops = _physicalDevice.GetProperties();  
        Logs.Render.Info($"GPU: {Utf8.GetString(dprops.DeviceName)} ({dprops.DeviceType})");
    }
    private int _queueFamily;

    private void CreateDevice()
    {
        var extensions = new HashSet<string>();
        VulkanHelpers.AddSwapchainExtensions(extensions);
        VulkanHelpers.AddMandatoryIfSupportedDeviceExtensions(extensions, _physicalDevice);

        var priority = 1.0f;
        var features13 = new VkPhysicalDeviceVulkan13Features { DynamicRendering = true };
        var features2 = new VkPhysicalDeviceFeatures2
        {
            Features = new VkPhysicalDeviceFeatures { SamplerAnisotropy = true },
            Next = &features13,
        };
        _device = _physicalDevice.CreateDevice(new DeviceEx.CreateInfo
        {
            Extensions = extensions,
            QueueCreateInfos = [new VkDeviceQueueCreateInfo { QueueFamilyIndex = _queueFamily, QueueCount = 1, QueuePriorities = &priority }],
            Next = &features2,
        });
        _queue = _device.GetQueue(_queueFamily, 0);
    }
    private void CreateAllocator()
    {
        _allocator = _device.CreateVmaAllocator(new VmaAllocatorCreateInfo
        {
            Instance = _instance,
            PhysicalDevice = _physicalDevice,
            Device = _device,
            VulkanApiVersion = (uint)VulkanHelpers.Api.VERSION_1_3,
        });
    }
    private void CreateFrames()
    {
        for (var i = 0; i < _framesInFlight; i++)
        {
            var pool = _device.CreateCommandPool(new VkCommandPoolCreateInfo
            {
                QueueFamilyIndex = _queueFamily,
                Flags = VkCommandPoolCreateFlags.ResetCommandBufferBit,
            }, null);

            _frames[i] = new Frame
            {
                Pool = pool,
                Cmd = _device.AllocateCommandBuffer(new VkCommandBufferAllocateInfo
                {
                    CommandPool = pool,
                    Level = VkCommandBufferLevel.Primary,
                }),
                Fence = _device.CreateFence(VkFenceCreateFlags.SignaledBit, null),
                ImageAvailable = _device.CreateSemaphore(new VkSemaphoreCreateInfo(), null),
            };
        }
    }
    private VkFormat FindDepthFormat()
    {
        return _physicalDevice.FindSupportedFormat(
            [VkFormat.D32SFloat, VkFormat.D24UNormS8UInt, VkFormat.D16UNorm],
            VkImageTiling.Optimal,
            VkFormatFeatureFlags.DepthStencilAttachmentBit
        );
    }
    private void CreateTextureResources()
    {
        Span<VkDescriptorSetLayoutBinding> bindings =
        [
            new VkDescriptorSetLayoutBinding
        {
            Binding = 0,
            DescriptorType = VkDescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.FragmentBit,
            ImmutableSamplers = null,
        },
    ];
        _textureSetLayout = _device.CreateDescriptorSetLayout(
            new DescriptorSetLayoutEx.CreateInfo { Bindings = bindings }, null);

        Span<VkDescriptorPoolSize> poolSizes =
        [
            new VkDescriptorPoolSize { Type = VkDescriptorType.CombinedImageSampler, DescriptorCount = 256 },
    ];
        _texturePool = _device.CreateDescriptorPool(
            new DescriptorPoolEx.CreateInfo
            {
                Flags = VkDescriptorPoolCreateFlags.FreeDescriptorSetBit,
                MaxSets = 256,
                PoolSizes = poolSizes,
            }, null);

        _textureSampler = _device.CreateSampler(new VkSamplerCreateInfo
        {
            MagFilter = VkFilter.Linear,
            MinFilter = VkFilter.Linear,
            AddressModeU = VkSamplerAddressMode.ClampToEdge,
            AddressModeV = VkSamplerAddressMode.ClampToEdge,
            AddressModeW = VkSamplerAddressMode.ClampToEdge,
            MipmapMode = VkSamplerMipmapMode.Linear,
            MaxLod = 1f,
        }, null);
    }

    public VkDescriptorSet AllocateTextureSet() => _device.AllocateDescriptorSet(_texturePool, _textureSetLayout);

    public void FreeTextureSet(VkDescriptorSet set)
    {
        if (!set.IsNull()) _device.FreeDescriptorSet(_texturePool, set);
    }

    // --- swapchain ---

    private void CreateSwapchain()
    {
        var caps = _physicalDevice.GetSurfaceCapabilitiesKHR(_surface);

        var extent = caps.CurrentExtent;
        if (extent.Width == -1 && extent.Height == -1)
            extent = new VkExtent2D(
                Math.Clamp(_window.FramebufferSize.X, caps.MinImageExtent.Width, caps.MaxImageExtent.Width),
                Math.Clamp(_window.FramebufferSize.Y, caps.MinImageExtent.Height, caps.MaxImageExtent.Height));

        if (extent.Width == 0 || extent.Height == 0)
        {
            _extent = extent;
            _swapchain = default;
            _images = [];
            _imageViews = [];
            _renderFinished = [];
            return; 
        }

        Span<VkSurfaceFormatKHR> formats = stackalloc VkSurfaceFormatKHR[_physicalDevice.GetSurfaceFormatsKHR_Count(_surface)];
        _physicalDevice.GetSurfaceFormatsKHR_Write(_surface, formats);
        var chosen = formats[0];
        foreach (var f in formats)
        {
            if (f.Format is VkFormat.B8G8R8A8UNorm or VkFormat.R8G8B8A8UNorm)
            {
                chosen = f;
                break;
            }
        }
        _format = chosen.Format;

        var presentMode = VkPresentModeKHR.FifoKHR;
        if (!_vsync)
        {
            Span<VkPresentModeKHR> modes = stackalloc VkPresentModeKHR[_physicalDevice.GetSurfacePresentModesKHR_Count(_surface)];
            _physicalDevice.GetSurfacePresentModesKHR_Write(_surface, modes);
            presentMode = VkPresentModeKHR.FifoKHR;
            foreach (var m in modes)
                if (m == VkPresentModeKHR.ImmediateKHR) { presentMode = m; break; }
            if (presentMode == VkPresentModeKHR.FifoKHR)
                foreach (var m in modes)
                    if (m == VkPresentModeKHR.MailboxKHR) { presentMode = m; break; }
        }

        var imageCount = caps.MinImageCount + 1;
        if (caps.MaxImageCount > 0) imageCount = Math.Min(imageCount, caps.MaxImageCount);

        VkCompositeAlphaFlagsKHR[] alphaModes =
        [
            VkCompositeAlphaFlagsKHR.OpaqueBitKHR,
            VkCompositeAlphaFlagsKHR.PreMultipliedBitKHR,
            VkCompositeAlphaFlagsKHR.PostMultipliedBitKHR,
            VkCompositeAlphaFlagsKHR.InheritBitKHR,
        ];
        var alpha = alphaModes.First(m => (caps.SupportedCompositeAlpha & m) != 0);

        var old = _swapchain;
        _swapchain = _device.CreateSwapchainKHR(new VkSwapchainCreateInfoKHR
        {
            Surface = _surface,
            MinImageCount = imageCount,
            ImageFormat = _format,
            ImageColorSpace = chosen.ColorSpace,
            ImageExtent = extent,
            ImageArrayLayers = 1,
            ImageUsage = VkImageUsageFlags.ColorAttachmentBit,
            ImageSharingMode = VkSharingMode.Exclusive,
            PreTransform = caps.CurrentTransform,
            CompositeAlpha = alpha,
            PresentMode = presentMode,
            Clipped = true,
            OldSwapchain = old,
        }, null);
        if (!old.IsNull()) _device.DestroySwapchainKHR(old, null);

        _extent = extent;
        _images = new VkImage[_device.GetSwapchainImagesKHR_Count(_swapchain)];
        _device.GetSwapchainImagesKHR_Write(_swapchain, _images);
        _depthFormat = FindDepthFormat();
        _depthImages = new VkImage[_images.Length];
        _depthViews = new VkImageView[_images.Length];
        _depthRange = new VkImageSubresourceRange { AspectMask = VkImageAspectFlags.DepthBit, LevelCount = 1, LayerCount = 1 };
        _depthMemories = new VkDeviceMemory[_images.Length];
        for (var i = 0; i < _images.Length; i++)
        {
            _depthImages[i] = CreateDepthImage(out _depthMemories[i]);
            _depthViews[i] = _device.CreateImageView(new VkImageViewCreateInfo
            {
                Image = _depthImages[i],
                ViewType = VkImageViewType._2D,
                Format = _depthFormat,
                SubresourceRange = new VkImageSubresourceRange
                {
                    AspectMask = VkImageAspectFlags.DepthBit,
                    LevelCount = 1,
                    LayerCount = 1,
                },
            }, null);
        }
        var range = new VkImageSubresourceRange { AspectMask = VkImageAspectFlags.ColorBit, LevelCount = 1, LayerCount = 1 };
        _imageViews = new VkImageView[_images.Length];
        _renderFinished = new VkSemaphore[_images.Length];
        for (var i = 0; i < _images.Length; i++)
        {
            _imageViews[i] = _device.CreateImageView(new VkImageViewCreateInfo
            {
                Image = _images[i],
                ViewType = VkImageViewType._2D,
                Format = _format,
                SubresourceRange = range,
            }, null);
            _renderFinished[i] = _device.CreateSemaphore(new VkSemaphoreCreateInfo(), null);
        }
        CreateOverlayResources();
    }

    private VkDeviceMemory[] _depthMemories = [];
    private VkImage CreateDepthImage(out VkDeviceMemory memory)
    {
        var image = _device.CreateImage(new VkImageCreateInfo
        {
            ImageType = VkImageType._2D,
            Format = _depthFormat,
            Extent = new VkExtent3D { Width = _extent.Width, Height = _extent.Height, Depth = 1 },
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = VkSampleCountFlags._1Bit,
            Tiling = VkImageTiling.Optimal,
            Usage = VkImageUsageFlags.DepthStencilAttachmentBit,
            SharingMode = VkSharingMode.Exclusive,
            InitialLayout = VkImageLayout.Undefined,
        }, null);

        var req = _device.GetImageMemoryRequirements(image);
        var memoryType = _physicalDevice.FindMemoryType((int)req.MemoryTypeBits, VkMemoryPropertyFlags.DeviceLocalBit);
        memory = _device.AllocateMemory(new VkMemoryAllocateInfo
        {
            AllocationSize = req.Size,
            MemoryTypeIndex = memoryType,
        }, null);
        _device.BindImageMemory(image, memory, ByteSize.Zero);
        return image;
    }
    private void DestroySwapchain()
    {
        foreach (var fb in _overlayFramebuffers) if (!fb.IsNull()) _device.DestroyFramebuffer(fb, null);
        _overlayFramebuffers = [];
        if (!_overlayRenderPass.IsNull()) _device.DestroyRenderPass(_overlayRenderPass, null);
        _overlayRenderPass = default;
        for (var i = 0; i < _depthImages.Length; i++)
        {
            if (!_depthViews[i].IsNull()) _device.DestroyImageView(_depthViews[i], null);
            if (!_depthImages[i].IsNull()) _device.DestroyImage(_depthImages[i], null);
        }
        foreach (var s in _renderFinished) if (!s.IsNull()) _device.DestroySemaphore(s, null);
        foreach (var v in _imageViews) if (!v.IsNull()) _device.DestroyImageView(v, null);
        if (!_swapchain.IsNull()) _device.DestroySwapchainKHR(_swapchain, null);
        _swapchain = default;
        _images = []; _imageViews = []; _renderFinished = []; _depthImages = []; _depthViews = [];
    }
    private void CreateOverlayResources()
    {
        var attachment = new VkAttachmentDescription
        {
            Format = _format,
            Samples = VkSampleCountFlags._1Bit,
            LoadOp = VkAttachmentLoadOp.Load,
            StoreOp = VkAttachmentStoreOp.Store,
            StencilLoadOp = VkAttachmentLoadOp.DontCare,
            StencilStoreOp = VkAttachmentStoreOp.DontCare,
            InitialLayout = VkImageLayout.ColorAttachmentOptimal,
            FinalLayout = VkImageLayout.ColorAttachmentOptimal,
        };
        var colorRef = new VkAttachmentReference { Attachment = 0, Layout = VkImageLayout.ColorAttachmentOptimal };
        var subpass = new VkSubpassDescription
        {
            PipelineBindPoint = VkPipelineBindPoint.Graphics,
            ColorAttachmentCount = 1,
            ColorAttachments = &colorRef,
        };
        var dependency = new VkSubpassDependency
        {
            SrcSubpass = VK.SUBPASS_EXTERNAL,
            DstSubpass = 0,
            SrcStageMask = VkPipelineStageFlags.ColorAttachmentOutputBit,
            DstStageMask = VkPipelineStageFlags.ColorAttachmentOutputBit,
            SrcAccessMask = VkAccessFlags.ColorAttachmentWriteBit,
            DstAccessMask = VkAccessFlags.ColorAttachmentReadBit | VkAccessFlags.ColorAttachmentWriteBit,
        };
        _overlayRenderPass = _device.CreateRenderPass(new VkRenderPassCreateInfo
        {
            AttachmentCount = 1,
            Attachments = &attachment,
            SubpassCount = 1,
            Subpasses = &subpass,
            DependencyCount = 1,
            Dependencies = &dependency,
        }, null);

        _overlayFramebuffers = new VkFramebuffer[_images.Length];
        for (var i = 0; i < _images.Length; i++)
        {
            var view = _imageViews[i];
            _overlayFramebuffers[i] = _device.CreateFramebuffer(new VkFramebufferCreateInfo
            {
                RenderPass = _overlayRenderPass,
                AttachmentCount = 1,
                Attachments = &view,
                Width = _extent.Width,
                Height = _extent.Height,
                Layers = 1,
            }, null);
        }
    }

    public void RenderOverlay(Action<CommandBuffer> record)
    {
        if (_overlayRenderPass.IsNull()) return;
        var cmd = _frames[_frameIndex].Cmd;
        cmd.BeginRenderPass(new VkRenderPassBeginInfo
        {
            RenderPass = _overlayRenderPass,
            Framebuffer = _overlayFramebuffers[_imageIndex],
            RenderArea = new VkRect2D(_extent),
            ClearValueCount = 0,
        }, VkSubpassContents.Inline);
        record(cmd);
        cmd.EndRenderPass();
    }
    public event Action? SwapchainRecreated;

    private void Recreate()
    {
        _device.WaitIdle();
        DestroySwapchain();
        CreateSwapchain();
        _recreateRequested = false;
        SwapchainRecreated?.Invoke();
        if (_extent.Width > 0)
            Logs.Render.Debug($"Swapchain recreated: {_extent.Width}x{_extent.Height}");
    }

    // --- frame ---

    public bool BeginFrame(in GameTime time)
    {
        if (_recreateRequested)
        {
            using (Basalt.Profiler.Global.Scope("Swapchain Recreate")) Recreate();
        }
        IsFrameOpen = false;
        _sceneDrawn = false;
        if (_swapchain.IsNull()) return false;

        var frame = _frames[_frameIndex];
        using (Basalt.Profiler.Global.Scope("Fence Wait"))
            _device.WaitForFence(frame.Fence, -1);

        try
        {
            using (Basalt.Profiler.Global.Scope("Acquire Image"))
                _device.AcquireNextImageKHR(_swapchain, -1, frame.ImageAvailable, VkFence.NullHandle, out _imageIndex);
        }
        catch (Exception ex)
        {
            Logs.Render.Debug($"Acquire failed ({ex.GetType().Name}) — recreating swapchain");
            _recreateRequested = true;
            return false;
        }

        using (Basalt.Profiler.Global.Scope("Frame Setup"))
        {
            _device.ResetFences([frame.Fence]);
            frame.Cmd.Reset();
            frame.Cmd.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);
        }
        IsFrameOpen = true;
        return true;
    }

    public void EndFrame(in GameTime time)
    {
        IsFrameOpen = false;
        var frame = _frames[_frameIndex];
        var cmd = frame.Cmd;
        var range = new VkImageSubresourceRange { AspectMask = VkImageAspectFlags.ColorBit, LevelCount = 1, LayerCount = 1 };
        Transition(cmd, _images[_imageIndex], range,
            _sceneDrawn ? VkImageLayout.ColorAttachmentOptimal : VkImageLayout.Undefined,
            VkImageLayout.PresentSrcKHR,
            VkPipelineStageFlags.ColorAttachmentOutputBit, VkPipelineStageFlags.BottomOfPipeBit,
            VkAccessFlags.ColorAttachmentWriteBit, VkAccessFlags.None);
        cmd.End();

        var signal = _renderFinished[_imageIndex];
        _queue.Submit(
            [frame.ImageAvailable],
            [VkPipelineStageFlags.ColorAttachmentOutputBit],
            [frame.Cmd],
            [signal],
            frame.Fence);

        var swapchain = _swapchain;
        var imageIndex = _imageIndex;

        _queue.PresentKHR(new VkPresentInfoKHR
        {
            WaitSemaphoreCount = 1,
            WaitSemaphores = &signal,
            SwapchainCount = 1,
            Swapchains = &swapchain,
            ImageIndices = &imageIndex,
        });
        _frameIndex = (_frameIndex + 1) % _framesInFlight;
    }

    public void BeginRender(float4 clearColor, bool depth = true)
    {
        _sceneDrawn = true;
        var cmd = _frames[_frameIndex].Cmd;
        var range = new VkImageSubresourceRange { AspectMask = VkImageAspectFlags.ColorBit, LevelCount = 1, LayerCount = 1 };
        Transition(cmd, _images[_imageIndex], range, VkImageLayout.Undefined, VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags.ColorAttachmentOutputBit, VkPipelineStageFlags.ColorAttachmentOutputBit,
            VkAccessFlags.None, VkAccessFlags.ColorAttachmentWriteBit);

        var colorAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = _imageViews[_imageIndex],
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            ClearValue = new VkClearColorValue { Float32 = clearColor },
        };
        var info = new VkRenderingInfo
        {
            RenderArea = new VkRect2D(_extent),
            LayerCount = 1,
            ColorAttachmentCount = 1,
            ColorAttachments = &colorAttachment,
        };

        VkRenderingAttachmentInfo depthAttachment = default;
        if (depth)
        {
            Transition(cmd, _depthImages[_imageIndex], _depthRange, VkImageLayout.Undefined, VkImageLayout.DepthAttachmentOptimal,
                VkPipelineStageFlags.EarlyFragmentTestsBit, VkPipelineStageFlags.EarlyFragmentTestsBit,
                VkAccessFlags.None, VkAccessFlags.DepthStencilAttachmentWriteBit);
            depthAttachment = new VkRenderingAttachmentInfo
            {
                ImageView = _depthViews[_imageIndex],
                ImageLayout = VkImageLayout.DepthAttachmentOptimal,
                LoadOp = VkAttachmentLoadOp.Clear,
                StoreOp = VkAttachmentStoreOp.DontCare,
                ClearValue = new VkClearDepthStencilValue { Depth = 1f, Stencil = 0 },
            };
            info.DepthAttachment = &depthAttachment;
        }

        cmd.BeginRendering(info);
        var viewport = new VkViewport { Width = _extent.Width, Height = _extent.Height, MaxDepth = 1 };
        var scissor = new VkRect2D(_extent);
        cmd.SetViewport(0, [viewport]);
        cmd.SetScissor(0, [scissor]);
    }
    public void BeginColorPass(float4 clearColor) => BeginRender(clearColor, depth: false);

    public void EndColorPass()
    {
        _frames[_frameIndex].Cmd.EndRendering();
    }

    public void ClearColor(float4 color)
    {
        BeginRender(color);
        EndColorPass();
    }

    private static void Transition(CommandBuffer cmd, VkImage image, VkImageSubresourceRange range,
        VkImageLayout from, VkImageLayout to,
        VkPipelineStageFlags srcStage, VkPipelineStageFlags dstStage,
        VkAccessFlags srcAccess, VkAccessFlags dstAccess)
    {
        cmd.PipelineBarrier(srcStage, dstStage, VkDependencyFlags.None, [], [],
        [
            new VkImageMemoryBarrier
            {
                SrcAccessMask = srcAccess,
                DstAccessMask = dstAccess,
                OldLayout = from,
                NewLayout = to,
                SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                Image = image,
                SubresourceRange = range,
            },
        ]);
    }

    public VkShaderModule CompileShader(ReadOnlySpan<byte> glsl, ShaderKind kind)
    {
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();
        using var spirv = compiler.Compile(glsl, kind, "shader"u8, "main"u8, options);
        return ShaderModuleExtensions.FromSpirv(
            _device,
            new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()),
            null);
    }

    public void SubmitOneShot(Action<CommandBuffer> record)
    {
        var pool = _device.CreateCommandPool(new VkCommandPoolCreateInfo
        {
            QueueFamilyIndex = _queueFamily,
            Flags = VkCommandPoolCreateFlags.TransientBit,
        }, null);
        var cmd = _device.AllocateCommandBuffer(new VkCommandBufferAllocateInfo
        {
            CommandPool = pool,
            Level = VkCommandBufferLevel.Primary,
        });
        cmd.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);
        record(cmd);
        cmd.End();
        var handle = cmd.Handle;
        _queue.Submit([new VkSubmitInfo { CommandBufferCount = 1, CommandBuffers = &handle }], VkFence.NullHandle);
        _device.WaitIdle();
        _device.DestroyCommandPool(pool, null);
    }

    public void Dispose()
    {
        _device.WaitIdle();
        foreach (var f in _frames)
        {
            if (f is null) continue;
            if (!f.Fence.IsNull()) _device.DestroyFence(f.Fence, null);
            if (!f.ImageAvailable.IsNull()) _device.DestroySemaphore(f.ImageAvailable, null);
            if (!f.Pool.IsNull()) _device.DestroyCommandPool(f.Pool, null);
        }
        DestroySwapchain();
        _texturePool.Dispose();
        _textureSetLayout.Dispose(); 
        if (!_textureSampler.IsNull()) _device.DestroySampler(_textureSampler, null);
        _device.DestroyVmaAllocator(_allocator);
        if (!_surface.IsNull()) _instance.DestroySurfaceKHR(_surface, null);
        _device.Dispose();
        _instance.Dispose();
        Logs.Render.Info("Vulkan disposed");
    }
}