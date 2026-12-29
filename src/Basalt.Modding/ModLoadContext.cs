// src/Basalt.Modding/ModLoadContext.cs
using System.Reflection;
using System.Runtime.Loader;

namespace Basalt.Modding;

internal sealed class ModLoadContext : AssemblyLoadContext
{
    private static readonly string[] Shared =
        ["Basalt", "Brutal", "System", "Microsoft", "netstandard", "mscorlib", "WindowsBase"];

    private readonly AssemblyDependencyResolver _resolver;

    public ModLoadContext(string name, string entryPath) : base(name, isCollectible: true)
        => _resolver = new AssemblyDependencyResolver(entryPath);


    protected override Assembly? Load(AssemblyName assemblyName)
    {
        var n = assemblyName.Name ?? "";
        foreach (var s in Shared)
            if (n.Equals(s, StringComparison.Ordinal) || n.StartsWith(s + ".", StringComparison.Ordinal))
                return null; 

        var path = _resolver.ResolveAssemblyToPath(assemblyName);
        return path is not null ? LoadFromAssemblyPath(path) : null;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path is not null ? LoadUnmanagedDllFromPath(path) : IntPtr.Zero;
    }
}