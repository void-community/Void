using System;
using System.Threading.Tasks;
using Void.EndToEnd.Tests.Infrastructure.Fixtures;
using Void.EndToEnd.Tests.Infrastructure.Harness;

namespace Void.EndToEnd.Tests.Connections;

/// <summary>
/// While a game joins through the proxy, every container except the one of the game's protocol reloads. The reloads start at the moment
/// the player's Login Start reaches the proxy. The game must join and play as on a proxy that didn't reload.
/// </summary>
public abstract class ProxiedLoginPluginReloadTestBase(ConnectionsFixture fixture, Forwarding forwarding) : PluginReloadTestBase(fixture)
{
    private readonly ForwardingEnvironment _forwarding = new(fixture, forwarding);

    protected Task RunAsync()
    {
        return RunReloadingAsync(async () =>
        {
            var containers = FindContainersBesidesProtocol();
            var message = $"joined-{Guid.NewGuid():N}";
            await using var environment = await _forwarding.BeginAsync(Timeouts.StepTimeoutToken);
            Task playerDisconnectionTask;

            await using (var game = await Fixture.Game1.BeginSessionAsync(_forwarding.Name(nameof(ProxiedLoginPluginReloadTestBase)), [Proxy, Fixture.Server1, Fixture.Server2, .. _forwarding.Sides], Timeouts.SetupTimeoutToken))
            {
                playerDisconnectionTask = Proxy.WaitForPlayerDisconnectionAsync(game.Username, Timeouts.SetupTimeoutToken);

                // At that point neither the proxy nor a server has logged the player in yet.
                var loginStartedTask = _forwarding.WaitForLoginStartAsync(game.Username, Timeouts.SetupTimeoutToken);
                var joinTask = game.JoinServerAsync(ProxyEndPoint, Timeouts.SetupTimeoutToken);

                // If the join fails before the Login Start reaches the proxy, fail the test at once. Don't wait for the timeout.
                if (await Task.WhenAny(loginStartedTask, joinTask) == joinTask)
                    await joinTask;

                await loginStartedTask;

                foreach (var name in containers)
                    await ReloadAsync(name, Timeouts.StepTimeoutToken);

                await joinTask;
                await Fixture.Server1.ExpectLoginAsync(game.Username, game.StartedAt, Timeouts.SetupTimeoutToken);
                await game.EnsureStableAsync(Timeouts.SetupTimeoutToken);
                _forwarding.AssertLoggedIn(game.Username, game.StartedAt);

                await game.SendTextMessageAsync(message, Timeouts.StepTimeoutToken);
                await Fixture.Server1.ExpectTextAsync(message, lookupHistory: true, Timeouts.StepTimeoutToken);

                await game.EndAsync(Fixture.Server1, Timeouts.StepTimeoutToken);
            }

            await playerDisconnectionTask;
        });
    }
}
