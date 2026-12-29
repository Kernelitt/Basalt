// src/Basalt.Graphics/Vulkan/VulkanContext.cs
using System.Runtime.InteropServices;
using Brutal.GlfwApi;
using Brutal.Logging;
using Vulkan;

namespace Basalt.Graphics.Vulkan;

public sealed class VulkanContext : IDisposable
{
    private static readonly LogCategory Log = LogCategory.Make("Basalt.Vulkan");

    public VkInstance Instance { get; private set; }
    public uint ApiVersion { get; private set; }
    public string AppName { get; }
    public bool ValidationEnabled { get; }

    private VkDebugUtilsMessengerEXT _debugMessenger;
    private readonly bool _isDebug;

    public VulkanContext(string appName, bool enableValidation = true)
    {
        AppName = appName;
        _isDebug = enableValidation;
        ValidationEnabled = enableValidation;

        CreateInstance();
        if (enableValidation) SetupDebugMessenger();
    }

    private void CreateInstance()
    {
        var appNameBytes = System.Text.Encoding.UTF8.GetBytes(AppName + "\0");
        fixed (byte* appNamePtr = appNameBytes)
        {
            var appInfo = new VkApplicationInfo
            {
                sType = VkStructureType.ApplicationInfo,
                pApplicationName = (byte*)Marshal.StringToHGlobalAnsi(AppName),
                applicationVersion = Vk.MakeVersion(1, 0, 0),
                pEngineName = (byte*)Marshal.StringToHGlobalAnsi("Basalt"),
                engineVersion = Vk.MakeVersion(1, 0, 0),
                apiVersion = Vk.Version13,
            };

            ApiVersion = appInfo.apiVersion;

            var glfwExtensions = Glfw.GetRequiredInstanceExtensions(out uint glfwExtCount);
            var extensions = new List<nint>();
            for (uint i = 0; i < glfwExtCount; i++)
                extensions.Add(glfwExtensions[i]);

            var layers = new List<string>();
            if (_isDebug)
            {
                layers.Add("VK_LAYER_KHRONOS_validation");
                Log.Info("Vulkan validation layers enabled");
            }

            fixed (nint* extPtr = extensions.ToArray())
            {
                var layerBytes = layers.Select(l => Marshal.StringToHGlobalAnsi(l)).ToArray();
                try
                {
                    var createInfo = new VkInstanceCreateInfo
                    {
                        sType = VkStructureType.InstanceCreateInfo,
                        pApplicationInfo = &appInfo,
                        enabledExtensionCount = (uint)extensions.Count,
                        ppEnabledExtensionNames = extPtr,
                        enabledLayerCount = (uint)layers.Count,
                        ppEnabledLayerNames = layerBytes.Length > 0 ? (byte**)layerBytes[0] : null,
                    };

                    var result = vk.CreateInstance(createInfo, null, out var instance);
                    if (result != VkResult.Success)
                    {
                        Log.Critical($"Failed to create Vulkan instance: {result}");
                        throw new InvalidOperationException($"Vulkan instance creation failed: {result}");
                    }

                    Instance = instance;
                    Log.Info($"Vulkan {ApiVersion >> 22}.{(ApiVersion >> 12) & 0x3FF}.{ApiVersion & 0xFFF} instance created");
                }
                finally
                {
                    foreach (var ptr in layerBytes)
                        if (ptr != nint.Zero) Marshal.FreeHGlobal(ptr);
                    Marshal.FreeHGlobal((nint)appInfo.pApplicationName);
                    Marshal.FreeHGlobal((nint)appInfo.pEngineName);
                }
            }
        }
    }

    private void SetupDebugMessenger()
    {
        var createInfo = new VkDebugUtilsMessengerCreateInfoEXT
        {
            sType = VkStructureType.DebugUtilsMessengerCreateInfoExt,
            messageSeverity = VkDebugUtilsMessageSeverityFlagsEXT.Verbose |
                              VkDebugUtilsMessageSeverityFlagsEXT.Info |
                              VkDebugUtilsMessageSeverityFlagsEXT.Warning |
                              VkDebugUtilsMessageSeverityFlagsEXT.Error,
            messageType = VkDebugUtilsMessageTypeFlagsEXT.General |
                          VkDebugUtilsMessageTypeFlagsEXT.Validation |
                          VkDebugUtilsMessageTypeFlagsEXT.Performance,
            pfnUserCallback = &DebugCallback,
            pUserData = null,
        };

        var result = vk.CreateDebugUtilsMessengerEXT(Instance, createInfo, null, out _debugMessenger);
        if (result != VkResult.Success)
            Log.Warning($"Failed to set up debug messenger: {result}");
        else
            Log.Debug("Vulkan debug messenger active");
    }

    [UnmanagedCallersOnly]
    private static uint DebugCallback(
        VkDebugUtilsMessageSeverityFlagsEXT messageSeverity,
        VkDebugUtilsMessageTypeFlagsEXT messageTypes,
        VkDebugUtilsMessengerCallbackDataEXT* pCallbackData,
        void* pUserData)
    {
        if (pCallbackData->pMessage == null) return Vk.False;

        var message = Marshal.PtrToStringAnsi((nint)pCallbackData->pMessage) ?? "<null>";
        var level = messageSeverity switch
        {
            VkDebugUtilsMessageSeverityFlagsEXT.Error => LogLevel.Error,
            VkDebugUtilsMessageSeverityFlagsEXT.Warning => LogLevel.Warning,
            VkDebugUtilsMessageSeverityFlagsEXT.Info => LogLevel.Information,
            _ => LogLevel.Debug,
        };

        Log.Log(level, $"[{messageTypes}] {message}");
        return Vk.False;
    }

    public void Dispose()
    {
        if (_debugMessenger != default)
            vk.DestroyDebugUtilsMessengerEXT(Instance, _debugMessenger, null);

        if (Instance != default)
            vk.DestroyInstance(Instance, null);

        Log.Info("Vulkan instance destroyed");
    }
}