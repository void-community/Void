using System;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Void.EndToEnd.Tests.Infrastructure.Fixtures;
using Void.EndToEnd.Tests.Infrastructure.Harness;
using Void.EndToEnd.Tests.Infrastructure.Harness.Sides;
using Void.Minecraft.Network;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Authentication;
using Void.Proxy.Api.Events.Encryption;
using Void.Proxy.Api.Events.Services;
using Xunit;

namespace Void.EndToEnd.Tests.Connections;

/// <summary>
/// A game plays on a server in online mode through a proxy started only for this test, with online forwarding as the documentation sets it
/// up: the proxy leaves logging the player in to the server, and is given the server's private key. The server logs the player in at the
/// session server, the proxy reads what the two say with the key, and what the game says reaches the server.
/// </summary>
public abstract class ProxiedOnlineForwardingTestBase(ConnectionsFixture fixture) : IntegrationUnitBase
{
    private const string ExpectedText = "hello online void!";

    protected async Task RunAsync()
    {
        fixture.SkipIfUnavailable();

        var expectedText = $"{ExpectedText} test #{Random.Shared.Next()}";
        var workingDirectory = Path.Combine(Path.GetTempPath(), nameof(ProxiedOnlineForwardingTestBase), Path.GetRandomFileName());

        var server = fixture.OnlineServer;
        var proxyStartedAt = DateTime.UtcNow;
        var proxy = await VoidProxy.CreateAsync(workingDirectory, $"localhost:{server.Port}", offlineMode: false, cancellationToken: Timeouts.SetupTimeoutToken);

        await using (proxy)
        {
            await LoggedExecutorAsync(async () =>
            {
                // Since Minecraft 26.4 a game and a server agree on their secret with keys the server makes anew for each login. So the server
                // keeps no key that reads the connection, and the proxy passes on what it can't read.
                var privateKey = fixture.ProtocolVersion < ProtocolVersion.MINECRAFT_26_4 ? await server.ReadPrivateKeyAsync(Timeouts.StepTimeoutToken) : null;
                proxy.RunResult.Services.GetRequiredService<IEventService>().RegisterListeners(new OnlineForwarding(privateKey));

                Task playerDisconnectionTask;

                await using (var game = await fixture.Game1.BeginSessionAsync(nameof(ProxiedOnlineForwardingTestBase), [proxy, server, fixture.SessionServer], Timeouts.SetupTimeoutToken))
                {
                    // A proxy that reads the login learns the player's name from the server. One that can't read it logs the player by its address.
                    playerDisconnectionTask = privateKey is not null
                        ? proxy.WaitForPlayerDisconnectionAsync(game.Username, Timeouts.SetupTimeoutToken)
                        : proxy.LogWriter.WaitForLineAsync(line => line.Contains("Player ", StringComparison.Ordinal) && line.EndsWith(" disconnected", StringComparison.Ordinal), Timeouts.SetupTimeoutToken);

                    await game.JoinServerAsync(new IPEndPoint(IPAddress.Loopback, proxy.Port), Timeouts.SetupTimeoutToken);
                    await server.ExpectLoginAsync(game.Username, game.StartedAt, Timeouts.SetupTimeoutToken);
                    await game.EnsureStableAsync(Timeouts.SetupTimeoutToken);

                    Assert.Contains(game.Username, fixture.SessionServer.VerifiedPlayers);

                    // The server sends this packet after it has encrypted the connection, so the proxy names it only when it reads with the key.
                    if (privateKey is not null)
                        Assert.Contains(proxy.LogWriter.GetLinesSince(game.StartedAt), line => line.Contains("JoinGamePacket from \"Server\"", StringComparison.Ordinal));

                    await game.SendTextMessageAsync(expectedText, Timeouts.StepTimeoutToken);
                    await server.ExpectTextAsync(expectedText, lookupHistory: true, Timeouts.StepTimeoutToken);

                    await game.EndAsync(server, Timeouts.StepTimeoutToken);
                }

                await playerDisconnectionTask;
            }, fixture.Game1, proxy, server, fixture.SessionServer);
        }

        // What the proxy logs while the game plays is checked above. This proxy is the test's own, so its start and its stop are checked too.
        proxy.AssertNoWarningOrHigherLogsSince(proxyStartedAt);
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
