namespace Void.EndToEnd.Tests.Infrastructure.Harness;

/// <summary>Who logs the players of a test in.</summary>
public enum Forwarding
{
    /// <summary>The proxy logs the players in itself, and the servers, in offline mode, take the players as it names them.</summary>
    None,

    /// <summary>
    /// Online forwarding as the documentation sets it up: the servers are in online mode and log the players in themselves, at the collection's
    /// session server, and the proxy is given each server's private key to read what the server and the player say with.
    /// </summary>
    Online
}
