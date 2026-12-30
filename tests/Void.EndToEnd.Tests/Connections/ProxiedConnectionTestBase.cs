using System;
using System.Net;
using System.Threading.Tasks;
using Void.EndToEnd.Tests.Infrastructure.Extensions;
using Void.EndToEnd.Tests.Infrastructure.Fixtures;
using Void.EndToEnd.Tests.Infrastructure.Harness;
using Void.EndToEnd.Tests.Infrastructure.Harness.Sides;
using Xunit;

namespace Void.EndToEnd.Tests.Connections;

public abstract class ProxiedConnectionTestBase(ConnectionsFixture fixture, Forwarding forwarding) : IntegrationUnitBase
{
    private const string ExpectedText = "hello proxied void!";

    private readonly ForwardingEnvironment _forwarding = new(fixture, forwarding);

    private EndPoint ProxyEndPoint => new IPEndPoint(IPAddress.Loopback, fixture.VoidProxy.Port);

    protected async Task RunAsync()
    {
        fixture.SkipIfUnavailable();

        var expectedText = $"{ExpectedText} test #{Random.Shared.Next()}";

        await LoggedExecutorAsync(async () =>
        {
            await using var environment = await _forwarding.BeginAsync(Timeouts.StepTimeoutToken);
            Task playerDisconnectionTask;

            await using (var game = await fixture.Game1.BeginSessionAsync(_forwarding.Name(nameof(ProxiedConnectionTestBase)), [fixture.VoidProxy, fixture.Server1, .. _forwarding.Sides], Timeouts.SetupTimeoutToken))
            {
                playerDisconnectionTask = fixture.VoidProxy.WaitForPlayerDisconnectionAsync(game.Username, Timeouts.SetupTimeoutToken);

                await game.JoinServerAsync(ProxyEndPoint, Timeouts.SetupTimeoutToken);
                await fixture.Server1.ExpectLoginAsync(game.Username, game.StartedAt, Timeouts.SetupTimeoutToken);
                await game.EnsureStableAsync(Timeouts.SetupTimeoutToken);
                _forwarding.AssertLoggedIn(game.Username, game.StartedAt);

                await game.SendTextMessageAsync(expectedText, Timeouts.StepTimeoutToken);
                await fixture.Server1.ExpectTextAsync(expectedText, lookupHistory: true, Timeouts.StepTimeoutToken);

                await game.EndAsync(fixture.Server1, Timeouts.StepTimeoutToken);
            }

            await playerDisconnectionTask;

            Assert.Contains(fixture.Server1.Logs, line => line.Contains(expectedText));
        }, [fixture.Game1, fixture.VoidProxy, fixture.Server1, .. _forwarding.Sides]);
    }
}
