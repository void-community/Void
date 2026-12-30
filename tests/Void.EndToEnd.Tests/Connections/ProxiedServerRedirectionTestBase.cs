using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Void.EndToEnd.Tests.Infrastructure.Extensions;
using Void.EndToEnd.Tests.Infrastructure.Fixtures;
using Void.EndToEnd.Tests.Infrastructure.Harness;
using Void.EndToEnd.Tests.Infrastructure.Harness.Sides;
using Xunit;

namespace Void.EndToEnd.Tests.Connections;

public abstract class ProxiedServerRedirectionTestBase(ConnectionsFixture fixture, Forwarding forwarding) : IntegrationUnitBase
{
    private readonly ForwardingEnvironment _forwarding = new(fixture, forwarding);

    private EndPoint ProxyEndPoint => new IPEndPoint(IPAddress.Loopback, fixture.VoidProxy.Port);

    protected async Task RunAsync()
    {
        fixture.SkipIfUnavailable();

        var firstMessage = $"server1-{Guid.NewGuid()}";
        var secondMessage = $"server2-{Guid.NewGuid()}";
        var thirdMessage = $"server1-{Guid.NewGuid()}";

        await LoggedExecutorAsync(async () =>
        {
            await using var environment = await _forwarding.BeginAsync(Timeouts.StepTimeoutToken);
            Task playerDisconnectionTask;
            string username;
            DateTime startedAt;

            await using (var game = await fixture.Game1.BeginSessionAsync(_forwarding.Name(nameof(ProxiedServerRedirectionTestBase)), [fixture.VoidProxy, fixture.Server1, fixture.Server2, .. _forwarding.Sides], Timeouts.SetupTimeoutToken))
            {
                username = game.Username;
                startedAt = game.StartedAt;

                await game.JoinServerAsync(ProxyEndPoint, Timeouts.SetupTimeoutToken);
                await fixture.Server1.ExpectLoginAsync(game.Username, game.StartedAt, Timeouts.SetupTimeoutToken);
                await game.EnsureStableAsync(Timeouts.SetupTimeoutToken);
                _forwarding.AssertLoggedIn(game.Username, game.StartedAt);

                await game.SendTextMessageAsync(firstMessage, Timeouts.StepTimeoutToken);
                await fixture.Server1.ExpectTextAsync(firstMessage, lookupHistory: true, Timeouts.StepTimeoutToken);

                var movedAt = DateTime.UtcNow;
                var secondServerReadyTask = fixture.VoidProxy.WaitForServerConnectionAndKeepAliveAsync(game.Username, "args-server-2", _forwarding.ReconnectsToMove, Timeouts.StepTimeoutToken);
                await game.SendTextMessageAsync("/server args-server-2", Timeouts.StepTimeoutToken);
                await secondServerReadyTask;
                _forwarding.AssertLoggedIn(game.Username, movedAt);

                await game.SendTextMessageAsync(secondMessage, Timeouts.StepTimeoutToken);
                await fixture.Server2.ExpectTextAsync(secondMessage, lookupHistory: true, Timeouts.StepTimeoutToken);

                movedAt = DateTime.UtcNow;
                var firstServerReadyTask = fixture.VoidProxy.WaitForServerConnectionAndKeepAliveAsync(game.Username, "args-server-1", _forwarding.ReconnectsToMove, Timeouts.StepTimeoutToken);
                await game.SendTextMessageAsync("/server args-server-1", Timeouts.StepTimeoutToken);
                await firstServerReadyTask;
                _forwarding.AssertLoggedIn(game.Username, movedAt);

                await game.SendTextMessageAsync(thirdMessage, Timeouts.StepTimeoutToken);
                await fixture.Server1.ExpectTextAsync(thirdMessage, lookupHistory: true, Timeouts.StepTimeoutToken);

                // A player that connects anew to move leaves the proxy each time, so only from here on it leaves because the test ends.
                playerDisconnectionTask = fixture.VoidProxy.WaitForPlayerDisconnectionAsync(game.Username, Timeouts.SetupTimeoutToken);

                await game.EndAsync(fixture.Server1, Timeouts.StepTimeoutToken);
            }

            await playerDisconnectionTask;

            Assert.Contains(fixture.Server1.Logs, line => line.Contains(firstMessage));
            Assert.Contains(fixture.Server2.Logs, line => line.Contains(secondMessage));
            Assert.Contains(fixture.Server1.Logs, line => line.Contains(thirdMessage));

            // The proxy and the player outlive the test, so only what the player did in it counts.
            var proxyLogs = fixture.VoidProxy.LogWriter.GetLinesSince(startedAt).Where(line => line.Contains(username, StringComparison.Ordinal)).ToArray();

            Assert.Contains(proxyLogs, line => line.Contains("connected to args-server-2"));
            Assert.True(proxyLogs.Count(line => line.Contains("connected to args-server-1")) is >= 2); // TODO: sometimes, proxy prints multiple times "connected to" message
        }, [fixture.Game1, fixture.VoidProxy, fixture.Server1, fixture.Server2, .. _forwarding.Sides]);
    }
}
