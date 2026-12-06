using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Void.IntegrationTests.Infrastructure.Fixtures;
using Void.IntegrationTests.Infrastructure.Harness;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Console;
using Xunit;

namespace Void.IntegrationTests.Connections;

/// <summary>
/// Containers refuse operations that can't work, and stay usable afterwards. The refused operations are: unloading or loading a container
/// that doesn't exist, loading one that is loaded, unloading one that is unloaded, and unloading or loading the same one twice at the same
/// time (it happens once). The console's <c>/plugins</c> command answers each of these with the reason. It also suggests the containers
/// that each of its subcommands accepts.
/// </summary>
public abstract class PluginContainerConflictsTestBase(ConnectionsFixture fixture) : PluginReloadTestBase(fixture)
{
    protected Task RunAsync()
    {
        var unknown = $"missing-{Guid.NewGuid():N}.dll";

        return RunReloadingAsync(async () =>
        {
            var essentials = Assert.Single(StartupContainers, name => name.Contains("Essentials", StringComparison.Ordinal));

            await Assert.ThrowsAnyAsync<Exception>(async () => await Plugins.UnloadPluginAsync(unknown, Timeouts.StepTimeoutToken));
            await Assert.ThrowsAnyAsync<Exception>(async () => await Plugins.LoadPluginAsync(unknown, Timeouts.StepTimeoutToken));

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await Plugins.LoadPluginAsync(essentials, Timeouts.StepTimeoutToken));
            Assert.Single(Plugins.Names, name => name == essentials);

            await UnloadAsync(essentials, Timeouts.StepTimeoutToken);
            await Assert.ThrowsAnyAsync<Exception>(async () => await Plugins.UnloadPluginAsync(essentials, Timeouts.StepTimeoutToken));
            await LoadAsync(essentials, Timeouts.StepTimeoutToken);

            var context = TrackContext(essentials);
            bool[] unloads = await Task.WhenAll(TryAsync(Plugins.UnloadPluginAsync(essentials, Timeouts.StepTimeoutToken)), TryAsync(Plugins.UnloadPluginAsync(essentials, Timeouts.StepTimeoutToken)));
            Assert.Single(unloads, unloaded => unloaded);
            Assert.DoesNotContain(essentials, Plugins.Names);
            await AssertCollectedAsync(essentials, context, Timeouts.StepTimeoutToken);

            bool[] loads = await Task.WhenAll(TryAsync(Plugins.LoadPluginAsync(essentials, Timeouts.StepTimeoutToken)), TryAsync(Plugins.LoadPluginAsync(essentials, Timeouts.StepTimeoutToken)));
            Assert.Single(loads, loaded => loaded);
            Assert.Single(Plugins.Names, name => name == essentials);

            Assert.Contains(essentials, await SuggestAsync("plugins unload ess"));
            Assert.Contains(essentials, await SuggestAsync("plugins reload ESS"));
            Assert.DoesNotContain(essentials, await SuggestAsync("plugins load "));

            await UnloadAsync(essentials, Timeouts.StepTimeoutToken);
            Assert.Contains(essentials, await SuggestAsync("plugins load essentials"));
            Assert.DoesNotContain(essentials, await SuggestAsync("plugins unload "));
            await LoadAsync(essentials, Timeouts.StepTimeoutToken);

            await Proxy.RunConsoleCommandAsync($"plugins unload {unknown}", line => line.Contains($"No plugin matches {unknown}", StringComparison.Ordinal), Timeouts.StepTimeoutToken);
            await Proxy.RunConsoleCommandAsync("plugins load essentials", line => line.Contains($"Plugin {essentials} is already loaded", StringComparison.Ordinal), Timeouts.StepTimeoutToken);
            await Proxy.RunConsoleCommandAsync("plugins unload essentials", line => line.Contains($"Unloaded {essentials}", StringComparison.Ordinal), Timeouts.StepTimeoutToken);
            await Proxy.RunConsoleCommandAsync("plugins unload essentials", line => line.Contains("No plugin matches essentials", StringComparison.Ordinal), Timeouts.StepTimeoutToken);
            await Proxy.RunConsoleCommandAsync("plugins load essentials", line => line.Contains($"Loaded {essentials}", StringComparison.Ordinal), Timeouts.StepTimeoutToken);
            Assert.Single(Plugins.Names, name => name == essentials);

            await PlayAsync(nameof(PluginContainerConflictsTestBase));
        });
    }

    private async Task<string[]> SuggestAsync(string input)
    {
        var services = Proxy.RunResult.Services;
        var suggestions = await services.GetRequiredService<ICommandService>().SuggestAsync(input, services.GetRequiredService<IConsoleService>(), Timeouts.StepTimeoutToken);

        return [.. suggestions.Select(suggestion => suggestion.Text)];
    }

    private static async Task<bool> TryAsync(ValueTask operation)
    {
        try
        {
            await operation;
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Console.WriteLine($"[Void.IntegrationTests] Plugin container operation failed: {exception.Message}");
            return false;
        }
    }
}
