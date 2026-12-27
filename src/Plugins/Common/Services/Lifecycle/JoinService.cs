namespace Void.Proxy.Plugins.Common.Services.Lifecycle;

/// <summary>
/// Remembers for one player whether its link came after another one, until the server's Join Game reaches the player.
/// </summary>
public class JoinService
{
    public bool IsRedirected { get; set; }
}
