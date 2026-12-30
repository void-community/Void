using System;
using System.Net;
using System.Threading.Tasks;
using Void.EndToEnd.Tests.Infrastructure.Fixtures;
using Void.EndToEnd.Tests.Infrastructure.Harness;

namespace Void.EndToEnd.Tests.Connections;

/// <summary>
/// The reasons a server gives for removing a player reach the game through the proxy: a kick of a player that plays, which moves the player to
/// the other server, where the game shows the reason in its chat, and the refusal of a player that joins, which the proxy turns into a kick of
/// its own.
/// </summary>
public abstract class ProxiedKickTestBase(ConnectionsFixture fixture, Forwarding forwarding) : IntegrationUnitBase
{
    private readonly ForwardingEnvironment _forwarding = new(fixture, forwarding);

    private EndPoint ProxyEndPoint => new IPEndPoint(IPAddress.Loopback, fixture.VoidProxy.Port);

    protected async Task RunAsync()
    {
        fixture.SkipIfUnavailable();

        // Commands take a reason as their last words, which a GUID's hex digits keep to one.
        var kickReason = $"kicked-{Guid.NewGuid():N}";
        var banReason = $"banned-{Guid.NewGuid():N}";

        await LoggedExecutorAsync(async () =>
        {
            await using var environment = await _forwarding.BeginAsync(Timeouts.StepTimeoutToken);
            await using var game = await fixture.Game1.BeginSessionAsync(_forwarding.Name(nameof(ProxiedKickTestBase)), [fixture.VoidProxy, fixture.Server1, fixture.Server2, .. _forwarding.Sides], Timeouts.SetupTimeoutToken);

            await game.JoinServerAsync(ProxyEndPoint, Timeouts.SetupTimeoutToken);
            await fixture.Server1.ExpectLoginAsync(game.Username, game.StartedAt, Timeouts.SetupTimeoutToken);
            await game.EnsureStableAsync(Timeouts.SetupTimeoutToken);
            _forwarding.AssertLoggedIn(game.Username, game.StartedAt);

            var kickedAt = DateTime.UtcNow;
            var secondServerReadyTask = fixture.VoidProxy.WaitForServerConnectionAndKeepAliveAsync(game.Username, "args-server-2", _forwarding.ReconnectsToMove, Timeouts.StepTimeoutToken);
            await fixture.Server1.RunCommandAsync($"kick {game.Username} {kickReason}", Timeouts.StepTimeoutToken);
            await secondServerReadyTask;
            _forwarding.AssertLoggedIn(game.Username, kickedAt);
            await game.ExpectChatAsync(kickReason, Timeouts.StepTimeoutToken);
            await game.EnsureStableAsync(Timeouts.SetupTimeoutToken);

            // A player that connects anew to move left the proxy on its way, so only from here on it leaves because the game does.
            var playerDisconnectionTask = fixture.VoidProxy.WaitForPlayerDisconnectionAsync(game.Username, Timeouts.SetupTimeoutToken);

            await game.LeaveAsync(fixture.Server2, Timeouts.StepTimeoutToken);
            await playerDisconnectionTask;

            // A server bans a player by the name it saw join, as the player did.
            await fixture.Server1.RunCommandAsync($"ban {game.Username} {banReason}", Timeouts.StepTimeoutToken);

            try
            {
                await game.JoinServerExpectingFailureAsync(ProxyEndPoint, banReason, Timeouts.StepTimeoutToken);
            }
            finally
            {
                await fixture.Server1.RunCommandAsync($"pardon {game.Username}", Timeouts.StepTimeoutToken);
            }

            await game.EndAsync(joinedServer: null, Timeouts.StepTimeoutToken);
        }, [fixture.Game1, fixture.VoidProxy, fixture.Server1, fixture.Server2, .. _forwarding.Sides]);
    }
}
