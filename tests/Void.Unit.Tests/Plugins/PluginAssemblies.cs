using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Plugins.Containers;
using Void.Proxy.Plugins.Context;
using Void.Proxy.Plugins.Dependencies;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Plugins;

/// <summary>Puts a type into an assembly of its own, and loads that as the proxy loads a plugin or a library that a plugin brings.</summary>
internal static class PluginAssemblies
{
    private const string RegisterMethod = "RegisterServices";

    // The proxy holds the context of each plugin. A context that nobody holds unloads by itself.
    private static readonly ConcurrentBag<AssemblyLoadContext> Contexts = [];

    public static Type LoadPlugin(string name, Type baseType)
    {
        var resolver = new ManagedResolver(NullLogger<ManagedResolver>.Instance, StandIn.Create<INuGetDependencyResolver>((_, _) => null), StandIn.Create<IEmbeddedDependencyResolver>((_, _) => null), StandIn.Create<IFileDependencyResolver>((_, _) => null), new CopyOnWriteCollection<WeakPluginContainer>());

        using var stream = Build(name, baseType);
        var context = new PluginAssemblyLoadContext(NullLogger<PluginAssemblyLoadContext>.Instance, resolver, name, stream);
        Contexts.Add(context);

        return context.Assemblies.Single().GetTypes().Single();
    }

    public static Type LoadLibrary(Type plugin, string name, Type baseType)
    {
        using var stream = Build(name, baseType);
        return (AssemblyLoadContext.GetLoadContext(plugin.Assembly) ?? AssemblyLoadContext.Default).LoadFromStream(stream).GetTypes().Single();
    }

    /// <summary>Registers services with a method of the type's assembly. The proxy tells by that method who registers.</summary>
    public static void Register(IDependencyService dependencies, Type type, Action<ServiceCollection> configure)
    {
        dependencies.Register(type.GetMethods().Single(method => method.Name is RegisterMethod).CreateDelegate<Action<ServiceCollection>>(configure));
    }

    private static MemoryStream Build(string name, Type baseType)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        var type = assembly.DefineDynamicModule(name).DefineType(name, TypeAttributes.Public, baseType);

        var instructions = type.DefineMethod(RegisterMethod, MethodAttributes.Public | MethodAttributes.Static, typeof(void), [typeof(Action<ServiceCollection>), typeof(ServiceCollection)]).GetILGenerator();
        instructions.Emit(OpCodes.Ldarg_0);
        instructions.Emit(OpCodes.Ldarg_1);
        instructions.Emit(OpCodes.Callvirt, typeof(Action<ServiceCollection>).GetMethods().Single(method => method.Name is "Invoke"));
        instructions.Emit(OpCodes.Ret);
        type.CreateType();

        var stream = new MemoryStream();
        assembly.Save(stream);
        stream.Position = 0;

        return stream;
    }
}
