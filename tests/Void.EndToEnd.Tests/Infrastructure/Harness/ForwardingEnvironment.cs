using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Void.EndToEnd.Tests.Infrastructure.Fixtures;
using Void.EndToEnd.Tests.Infrastructure.Harness.Sides;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Authentication;
using Void.Proxy.Api.Events.Encryption;
using Void.Proxy.Api.Events.Services;
using Xunit;

namespace Void.EndToEnd.Tests.Infrastructure.Harness;

/// <summary>
/// Gives a test its forwarding on the servers and the proxy of its collection. Tests of other forwardings play on them too, so the forwarding
/// is set up when the test begins and taken back when it ends. What a test does differently because of its forwarding is asked here, so the
/// steps of a test are the same with every forwarding.
/// </summary>
public sealed class ForwardingEnvironment(ConnectionsFixture fixture, Forwarding forwarding) : IAsyncDisposable
{
    private IEventService? _events;
    private OnlineForwarding? _onlineForwarding;

    /// <summary>What takes part in the forwarding besides the proxy and the servers, for a test to collect the logs of.</summary>
    public IReadOnlyList<IIntegrationSide> Sides => forwarding is Forwarding.Online ? [fixture.SessionServer] : [];

    /// <summary>
    /// Whether a player leaves the proxy and connects anew to move to another server. A server that logs players in itself logs in only a
    /// game that connects anew, so the proxy has the game do that.
    /// </summary>
    public bool ReconnectsToMove => forwarding is Forwarding.Online;

    /// <summary>The name a test keeps the steps of its games under, which differs for each forwarding the test plays with.</summary>
    public string Name(string testName)
    {
        return forwarding is Forwarding.None ? testName : $"{forwarding}{testName}";
    }

    /// <summary>Sets the forwarding up. Disposing the environment takes it back.</summary>
    public async Task<ForwardingEnvironment> BeginAsync(CancellationToken cancellationToken)
    {
        if (forwarding is not Forwarding.Online)
            return this;

        _events = fixture.VoidProxy.RunResult.Services.GetRequiredService<IEventService>();
        _onlineForwarding = new OnlineForwarding(fixture.Servers);
        _events.RegisterListeners(_onlineForwarding);

        try
        {
            await Task.WhenAll(fixture.Servers.Select(server => server.SetOnlineModeAsync(onlineMode: true, cancellationToken)));
        }
        catch
        {
            // Nothing disposes an environment that didn't begin, and a server that did switch would stay in online mode for the tests
            // after this one.
            await DisposeAsync();
            throw;
        }

        return this;
    }

    /// <summary>
    /// Waits until a player's Login Start has reached the proxy, when neither the proxy nor a server has logged the player in yet. A proxy
    /// that logs the player in itself names it from then on. One that leaves the login to the server passes the packet on without a name, so
    /// there the packet is waited for, of whichever game logs in.
    /// </summary>
    public Task WaitForLoginStartAsync(string username, CancellationToken cancellationToken)
    {
        return fixture.VoidProxy.LogWriter.WaitForLineAsync(line => line.Contains(forwarding is Forwarding.Online ? "LoginStartPacket to \"Server\"" : username, StringComparison.Ordinal), cancellationToken);
    }

    /// <summary>Checks that a player that has joined a server since a time was logged in the way of the forwarding.</summary>
    public void AssertLoggedIn(string username, DateTime since)
    {
        if (forwarding is not Forwarding.Online)
            return;

        Assert.True(fixture.SessionServer.HasVerified(username, since), $"The session server wasn't asked about {username}");

        // The server gets to this phase after it has encrypted the connection, so the proxy follows it there only when it reads with the key.
        // The plugin of the game's protocol writes the line, which no test reloads while its game logs in.
        Assert.Contains(fixture.VoidProxy.LogWriter.GetLinesSince(since), line => line.Contains("Setting \"Server\" phase to \"Play\"", StringComparison.Ordinal));
    }

    public async ValueTask DisposeAsync()
    {
        if (_events is null || _onlineForwarding is null)
            return;

        // The tests after this one play on servers in offline mode, through a proxy that logs their players in itself.
        _events.UnregisterListeners(_onlineForwarding);
        await Task.WhenAll(fixture.Servers.Select(server => server.SetOnlineModeAsync(onlineMode: false, Timeouts.StepTimeoutToken)));
    }

    private sealed class OnlineForwarding(IReadOnlyList<MinecraftServer> servers) : IEventListener
    {
        [Subscribe(PostOrder.Last)]
        public void OnAuthenticationStarting(AuthenticationStartingEvent @event)
        {
            @event.Result = AuthenticationSide.Server;
        }

        // Since Minecraft 26.4 a server may make its key anew as a player logs in. So the key is read when the proxy asks for it, which is
        // after the server has sent the player the public key it agrees with.
        [Subscribe]
        public async ValueTask OnSearchServerPrivateKey(SearchServerPrivateKeyEvent @event, CancellationToken cancellationToken)
        {
            @event.Result = await servers.Single(server => server.Port == @event.Server.Port).ReadPrivateKeyAsync(cancellationToken);
        }
    }
}
