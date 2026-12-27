using System.Reflection;
using System.Runtime.Loader;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Plugins.Containers;

namespace Void.Proxy.Plugins.Dependencies;

public class ManagedResolver(
    ILogger<ManagedResolver> logger,
    INuGetDependencyResolver nuget,
    IEmbeddedDependencyResolver embedded,
    IFileDependencyResolver file,
    CopyOnWriteCollection<WeakPluginContainer> containers)
{
    private static readonly string[] VoidDependencies = [nameof(Void)];
    private static readonly string[] SharedDependencies = [nameof(Microsoft)];
    private static readonly string[] SystemDependencies = [nameof(System), "netstandard"];

    public Assembly? Resolve(AssemblyLoadContext context, AssemblyName assemblyName)
    {
        var standardAssembly = ResolveStandardAssembly(assemblyName);

        if ((standardAssembly ?? ResolveContainerAssembly(assemblyName)) is not { } assembly)
            return file.Resolve(context, assemblyName) ?? nuget.Resolve(context, assemblyName);

        // The proxy's own assemblies and those of the system come in the version that the proxy runs on
        if (standardAssembly is not null && !SharedDependencies.Any(assemblyName.FullName.StartsWith))
            return assembly;

        var version = assembly.GetName().Version;

        if (version is not null && assemblyName.Version is not null && version != assemblyName.Version)
            logger.LogWarning("Already loaded assembly {AssemblyName} version {AssemblyVersion} does not match requested version {RequestedAssemblyVersion} in {ContextName}", assemblyName.Name, version, assemblyName.Version, context.Name);

        return assembly;
    }

    public string? ResolveUnmanagedDll(string unmanagedDllName)
    {
        return file.ResolveUnmanagedDllToPath(unmanagedDllName);
    }

    public Assembly? ResolveContainerAssembly(AssemblyName assemblyName)
    {
        // Other plugins may load meanwhile; the snapshot includes every container added so far and never changes during the lookup.
        foreach (var reference in containers.Snapshot)
        {
            var assembly = reference.Context.Assemblies.FirstOrDefault(loadedAssembly => loadedAssembly.GetName().Name == assemblyName.Name);

            if (assembly is not null)
                return assembly;
        }

        return null;
    }

    public Assembly? ResolveStandardAssembly(AssemblyName assemblyName)
    {
        Assembly? assembly = null;

        // Lookup void assemblies
        if (VoidDependencies.Any(assemblyName.FullName.StartsWith))
        {
            assembly = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(loadedAssembly => loadedAssembly.GetName().Name == assemblyName.Name);
            assembly ??= embedded.Resolve(AssemblyLoadContext.Default, assemblyName);
        }

        // Lookup shared assemblies
        if (SharedDependencies.Any(assemblyName.FullName.StartsWith) && assembly is null)
        {
            assembly = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(loadedAssembly => loadedAssembly.GetName().Name == assemblyName.Name);
            assembly ??= AssemblyLoadContext.Default.LoadFromAssemblyName(assemblyName);
        }

        // Force load system assemblies
        if (SystemDependencies.Any(assemblyName.FullName.StartsWith) && assembly is null)
            return AssemblyLoadContext.Default.Assemblies.FirstOrDefault(loadedAssembly => loadedAssembly.GetName().Name == assemblyName.Name) ?? AssemblyLoadContext.Default.LoadFromAssemblyName(assemblyName);

        return assembly;
    }
}
