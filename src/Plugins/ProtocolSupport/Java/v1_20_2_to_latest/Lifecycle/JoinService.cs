using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Links;
using Void.Proxy.Plugins.Common.Services;

namespace Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Lifecycle;

/// <summary>
/// Remembers for one player whether its link came after another one, until the server's Join Game reaches the player.
/// </summary>
public class JoinService : IPluginCommonService
{
    public bool IsRedirected { get; private set; }

    [Subscribe]
    public void OnLinkStarted(LinkStartedEvent @event)
    {
        IsRedirected = !@event.IsFirstLink;
    }
}
