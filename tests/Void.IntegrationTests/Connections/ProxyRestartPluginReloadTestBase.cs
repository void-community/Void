using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Void.IntegrationTests.Infrastructure.Fixtures;
using Void.IntegrationTests.Infrastructure.Harness;
using Void.IntegrationTests.Infrastructure.Harness.Sides;
using Xunit;

namespace Void.IntegrationTests.Connections;

/// <summary>
/// A proxy started only for this test reloads every container and then stops. Stopping unloads all containers and exits cleanly. Then a
/// proxy is started again in the same working directory, with the settings the reloaded containers left there. A game plays through it.
/// </summary>
public abstract class ProxyRestartPluginReloadTestBase(ConnectionsFixture fixture) : PluginReloadTestBase(fixture)
{
    protected async Task RunAsync()
    {
        Fixture.SkipIfUnavailable();

        var workingDirectory = Path.Combine(Path.GetTempPath(), nameof(ProxyRestartPluginReloadTestBase), Path.GetRandomFileName());
        string[] targetServers = [.. Fixture.Servers.Select(server => $"localhost:{server.Port}")];

        await using (var reloadedProxy = await VoidProxy.CreateAsync(workingDirectory, targetServers, cancellationToken: Timeouts.SetupTimeoutToken))
        {
            await LoggedExecutorAsync(async () =>
            {
                foreach (var name in reloadedProxy.StartupContainers)
                {
                    await reloadedProxy.Plugins.UnloadPluginAsync(name, Timeouts.StepTimeoutToken);
                    await reloadedProxy.Plugins.LoadPluginAsync(name, Timeouts.StepTimeoutToken);
                }

                Assert.Equal(reloadedProxy.StartupContainers.Order(), reloadedProxy.Plugins.Names.Order());

                await reloadedProxy.LogWriter.WriteLineAsync($"Stopping {nameof(VoidProxy)} after its plugins reloaded");
                await reloadedProxy.DisposeAsync().AsTask().WaitAsync(Timeouts.StepTimeoutToken);

                Assert.Equal(0, reloadedProxy.RunResult.ExitCode);
            }, reloadedProxy);
        }

        await using var restartedProxy = await VoidProxy.CreateAsync(workingDirectory, targetServers, cancellationToken: Timeouts.SetupTimeoutToken);

        await LoggedExecutorAsync(async () =>
        {
            Assert.Equal(restartedProxy.StartupContainers.Order(), Fixture.VoidProxy.StartupContainers.Order());
            await PlayAsync(nameof(ProxyRestartPluginReloadTestBase), restartedProxy);
        }, Fixture.Game1, restartedProxy, Fixture.Server1, Fixture.Server2);
    }
}
