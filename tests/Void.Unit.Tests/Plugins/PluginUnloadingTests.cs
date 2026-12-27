using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Void.Proxy;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Plugins.ModsSupport.SlowJoin;
using Xunit;

namespace Void.Unit.Tests.Plugins;

public class PluginUnloadingTests
{
    // Any embedded plugin does, as long as it has a class to read from JSON.
    private const string ContainerName = "Void.Proxy.Plugins.ModsSupport.SlowJoin.dll";

    [Fact]
    public async Task PluginThatUsedJsonUnloads()
    {
        // Issue #2020: the JSON serializer is shared with the proxy, and kept the types of the plugins that used it.
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var proxy = await VoidEntryPoint.RunAsync(new VoidEntryPoint.RunOptions
        {
            Arguments = ["--port", "0", "--ignore-file-servers"],
            LogWriter = TextWriter.Null,
            WorkingDirectory = nameof(PluginThatUsedJsonUnloads)
        }, stopping.Token);

        try
        {
            var plugins = proxy.Services.GetRequiredService<IPluginService>();
            UseJson(plugins);

            // When something keeps the plugin alive, this throws and tells what.
            await plugins.UnloadPluginAsync(ContainerName, TestContext.Current.CancellationToken);
            Assert.DoesNotContain(ContainerName, plugins.Names);
        }
        finally
        {
            await stopping.CancelAsync();
            await proxy.CompletionTask;
        }
    }

    // A separate method, so that the test itself holds nothing of the plugin while it unloads.
    // The default options are the strictest case: they are never collected, and neither are the types they have read.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UseJson(IPluginService plugins)
    {
        // The plugin has its own copy of the type, in its own load context.
        var settingsType = plugins.All
            .SelectMany(plugin => plugin.GetType().Assembly.GetTypes())
            .Single(type => type.FullName == typeof(Settings).FullName);

        Assert.NotEqual(typeof(Settings), settingsType);

        var settings = JsonSerializer.Deserialize("""{"PromptAnswers":3}""", settingsType);
        Assert.Contains("\"PromptAnswers\":3", JsonSerializer.Serialize(settings, settingsType));
    }
}
