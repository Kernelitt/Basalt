// src/Basalt.Graphics/TextureSamplerOptions.cs
using Brutal.VulkanApi;

namespace Basalt.Graphics;

public sealed class TextureSamplerOptions
{
    public VkFilter Mag = VkFilter.Linear;
    public VkFilter Min = VkFilter.Linear;
    public VkSamplerAddressMode Address = VkSamplerAddressMode.Repeat;
    public float Anisotropy = 1f;

    public static TextureSamplerOptions Nearest => new() { Mag = VkFilter.Nearest, Min = VkFilter.Nearest };
    public static TextureSamplerOptions Smooth => new() { Anisotropy = 8f };
}