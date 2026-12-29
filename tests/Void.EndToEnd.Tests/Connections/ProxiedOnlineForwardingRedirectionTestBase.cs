using Void.EndToEnd.Tests.Infrastructure.Fixtures;

namespace Void.EndToEnd.Tests.Connections;

/// <summary>
/// A game that plays on a server in online mode through the proxy moves to the other server and back with the proxy's command. Each server
/// logs the player in itself, at the session server, and the proxy reads what they say on each with that server's private key.
/// </summary>
public abstract class ProxiedOnlineForwardingRedirectionTestBase(ConnectionsFixture fixture) : ProxiedOnlineForwardingTestBase(fixture, movesBetweenServers: true);
