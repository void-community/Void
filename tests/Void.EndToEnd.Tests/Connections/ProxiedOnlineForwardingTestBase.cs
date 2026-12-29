using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Void.EndToEnd.Tests.Infrastructure.Fixtures;
using Void.EndToEnd.Tests.Infrastructure.Harness;
using Void.Minecraft.Network;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Authentication;
using Void.Proxy.Api.Events.Encryption;
using Void.Proxy.Api.Events.Services;
using Xunit;

namespace Void.EndToEnd.Tests.Connections;

/// <summary>
/// A game plays on a server in online mode through the proxy, with online forwarding as the documentation sets it up: the proxy leaves
/// logging the player in to the server, and is given the server's private key. The server logs the player in at the session server, the proxy
/// reads what the two say with the key, and what the game says reaches the server. The servers are in online mode only while the test plays.
/// </summary>
public abstract class ProxiedOnlineForwardingTestBase(ConnectionsFixture fixture) : IntegrationUnitBase
{
    private const string ExpectedText = "hello online void!";

    private EndPoint ProxyEndPoint => new IPEndPoint(IPAddress.Loopback, fixture.VoidProxy.Port);

    protected async Task RunAsync()
    {
        fixture.SkipIfUnavailable();

        var expectedText = $"{ExpectedText} test #{Random.Shared.Next()}";
        var events = fixture.VoidProxy.RunResult.Services.GetRequiredService<IEventService>();

        await LoggedExecutorAsync(async () =>
        {
            // Since Minecraft 26.4 a game and a server agree on their secret with keys the server makes anew for each login. So the server
            // keeps no key that reads the connection, and the proxy passes on what it can't read.
            var privateKey = fixture.ProtocolVersion < ProtocolVersion.MINECRAFT_26_4 ? await fixture.Server1.ReadPrivateKeyAsync(Timeouts.StepTimeoutToken) : null;
            var onlineForwarding = new OnlineForwarding(privateKey);

            try
            {
                await Task.WhenAll(fixture.Servers.Select(server => server.SetOnlineModeAsync(onlineMode: true, Timeouts.StepTimeoutToken)));
                events.RegisterListeners(onlineForwarding);

                Task playerDisconnectionTask;

                await using (var game = await fixture.Game1.BeginSessionAsync(nameof(ProxiedOnlineForwardingTestBase), [fixture.VoidProxy, fixture.Server1, fixture.SessionServer], Timeouts.SetupTimeoutToken))
                {
                    // A proxy that leaves the login to the server isn't told the player's name, and logs the player by its address.
                    playerDisconnectionTask = fixture.VoidProxy.LogWriter.WaitForLineAsync(line => line.Contains("Player ", StringComparison.Ordinal) && line.EndsWith(" disconnected", StringComparison.Ordinal), Timeouts.SetupTimeoutToken);

                    await game.JoinServerAsync(ProxyEndPoint, Timeouts.SetupTimeoutToken);
                    await fixture.Server1.ExpectLoginAsync(game.Username, game.StartedAt, Timeouts.SetupTimeoutToken);
                    await game.EnsureStableAsync(Timeouts.SetupTimeoutToken);

                    Assert.Contains(game.Username, fixture.SessionServer.VerifiedPlayers);

                    // The server sends this packet after it has encrypted the connection, so the proxy names it only when it reads with the key.
                    if (privateKey is not null)
                        Assert.Contains(fixture.VoidProxy.LogWriter.GetLinesSince(game.StartedAt), line => line.Contains("JoinGamePacket from \"Server\"", StringComparison.Ordinal));

                    await game.SendTextMessageAsync(expectedText, Timeouts.StepTimeoutToken);
                    await fixture.Server1.ExpectTextAsync(expectedText, lookupHistory: true, Timeouts.StepTimeoutToken);

                    await game.EndAsync(fixture.Server1, Timeouts.StepTimeoutToken);
                }

                await playerDisconnectionTask;
            }
            finally
            {
                // The tests after this one play on servers in offline mode, through a proxy that logs their players in itself.
                events.UnregisterListeners(onlineForwarding);
                await Task.WhenAll(fixture.Servers.Select(server => server.SetOnlineModeAsync(onlineMode: false, Timeouts.StepTimeoutToken)));
            }
        }, fixture.Game1, fixture.VoidProxy, fixture.Server1, fixture.SessionServer);
    }

    private sealed class OnlineForwarding(byte[]? privateKey) : IEventListener
    {
        [Subscribe(PostOrder.Last)]
        public void OnAuthenticationStarting(AuthenticationStartingEvent @event)
        {
            @event.Result = AuthenticationSide.Server;
        }

        [Subscribe]
        public void OnSearchServerPrivateKey(SearchServerPrivateKeyEvent @event)
        {
            @event.Result = privateKey;
        }
    }
}
